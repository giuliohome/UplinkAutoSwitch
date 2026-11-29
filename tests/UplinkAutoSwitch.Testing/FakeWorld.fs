namespace UplinkAutoSwitch.Testing

open System
open System.Collections.Generic
open UplinkAutoSwitch

/// Raised by a port that was told to throw.
type SimulatedFaultException(message: string) =
    inherit Exception(message)

/// How a port misbehaves while a fault is set on it.
type Fault =
    /// Returns Error with this message. Only for the ports that return a Result.
    | FailWith of message: string
    /// Raises SimulatedFaultException with this message. For every port.
    | ThrowWith of message: string

/// For how long a fault stays set.
type FaultSpan =
    /// Until ClearFault.
    | WhileSet
    /// For the next calls of that port; then the fault clears itself.
    | ForCalls of count: int
    /// For the calls made while uptime is below this value.
    | UntilUptime of uptime: float
    /// Lets (first - 1) calls of that port through, hits the next count calls, then clears itself.
    | FromCall of first: int * count: int

/// What EnableIcsRaw and DisableIcsRaw do when no fault is set on them.
type IcsWriteMode =
    | Works
    /// Reports success and changes nothing.
    | NoEffect
    /// EnableIcsRaw only: switches the old sharing off and makes the public side, not the
    /// private one.
    | PublicOnly
    /// Changes the roles and then returns Error: a call that timed out but went through.
    | AppliedThenError of message: string

type internal FaultEntry =
    { Port: string
      /// When Some, the fault applies only to calls whose first argument is this.
      Only: string option
      Fault: Fault
      mutable Skip: int
      /// Calls still to hit; -1 when not limited.
      mutable Left: int
      Until: float }

type internal ScheduledChange =
    { At: float
      Order: int
      Description: string
      Apply: unit -> unit }

/// A simulated PC behind IPorts: deterministic, with a virtual uptime clock, knobs that make
/// every port fail, and a trace of everything the engine asked or did.
///
/// The true ICS roles are kept apart from what ReadIcs reports: a connection hidden from the
/// enumeration keeps its role, and the role is simply not visible.
///
/// Thread-safe: one lock around every member, so an engine thread and a control thread that
/// changes the world can share it. Hooks and scheduled changes run inside that lock.
type FakeWorld(settings: Settings, startUptime: float) =
    let sync = obj ()
    let usbName = settings.UsbAdapter
    let wifiName = settings.WifiAdapter
    let privateName = settings.PrivateAdapter

    // ---- clock ---------------------------------------------------------------------------
    let mutable clock = startUptime

    // ---- cable ---------------------------------------------------------------------------
    let mutable usbState = Up
    let mutable usbGateway = true
    let mutable usbInternet = true
    let mutable usbMetric = AutomaticMetric
    let mutable sameSubnet = false

    // ---- private side (towards the second router) -----------------------------------------------
    let mutable privateLink = true
    let mutable privateOverride: AdapterState option = None
    let mutable privateDownUntil = Double.NegativeInfinity
    let mutable privateRestartSeconds = 4.0

    // ---- Wi-Fi ---------------------------------------------------------------------------
    let mutable wifiDevice = Disabled
    let mutable wifiAdminDisabled = false
    let mutable wifiOverride: AdapterState option = None
    let mutable driverReadyAt = Double.NegativeInfinity
    let mutable driverStartDelay = 0.0
    let mutable ssid = ""
    let mutable linkUpAt = Double.NegativeInfinity
    let mutable linkUpDelay = 0.0
    let mutable inRange: Set<string> = Set.singleton settings.HomeSsid
    let mutable pendingAssociation: (string * float) option = None
    let mutable associationDelay = 4.0
    let mutable autoAssociate: string option = None
    let mutable wifiGateway = true
    let mutable wifiInternet = true
    let mutable wlanService = true
    let mutable wlanConnectOutcome: string option = None

    // ---- ICS -----------------------------------------------------------------------------
    let mutable truePublic: string list = []
    let mutable truePrivate: string list = []
    let mutable hidden: Set<string> = Set.empty
    let mutable listWifiWhenAbsent = false
    let mutable privateNotEnumerated = false
    let mutable readOmitsPrivate = false
    let mutable enableMode = Works
    let mutable disableMode = Works

    // ---- the rest ------------------------------------------------------------------------
    let mutable legacyActive = false
    let markers = Dictionary<string, string>(StringComparer.Ordinal)
    let mutable markerSnapshot: Map<string, string> = Map.empty
    let logLines = ResizeArray<float * string>()
    let events = ResizeArray<TraceEvent>()
    let mutable scope = Outside
    let mutable traceUptime = false
    let faults = ResizeArray<FaultEntry>()
    let costs = Dictionary<string, float>(StringComparer.Ordinal)
    let counts = Dictionary<string, int>(StringComparer.Ordinal)
    let hooks = ResizeArray<TraceEvent -> unit>()
    let schedule = ResizeArray<ScheduledChange>()
    let mutable scheduleOrder = 0
    let mutable truthCache: Truth option = None

    let touch () = truthCache <- None

    let normalise (names: string seq) : string list =
        names |> Seq.distinct |> Seq.sort |> List.ofSeq

    let wifiAdapterState () : AdapterState =
        match wifiOverride with
        | Some state -> state
        | None ->
            if wifiDevice <> Enabled || clock < driverReadyAt then Absent
            elif wifiAdminDisabled then AdminDisabled
            elif ssid <> "" && clock >= linkUpAt then Up
            else Disconnected

    let privateState () : AdapterState =
        match privateOverride with
        | Some state -> state
        | None -> if privateLink && clock >= privateDownUntil then Up else Disconnected

    /// Connections of the topology that Windows enumerates right now.
    let enumerated () : string list =
        [ if not (hidden.Contains usbName) then
              yield usbName
          if
              not (hidden.Contains wifiName)
              && (listWifiWhenAbsent || wifiAdapterState () <> Absent)
          then
              yield wifiName
          if not (hidden.Contains privateName) && not privateNotEnumerated then
              yield privateName ]

    let truth () : Truth =
        match truthCache with
        | Some known -> known
        | None ->
            let listed = enumerated ()

            let fresh =
                { UsbState = usbState
                  UsbGateway = usbGateway
                  WifiDevice = wifiDevice
                  WifiAdapter = wifiAdapterState ()
                  Ssid = ssid
                  WifiGateway = wifiGateway
                  WlanService = wlanService
                  PrivateState = privateState ()
                  IcsPublic = truePublic
                  IcsPrivate = truePrivate
                  NotListed =
                    [ usbName; wifiName; privateName ]
                    |> List.filter (fun name -> not (List.contains name listed))
                  LegacyActive = legacyActive
                  Markers = markerSnapshot
                  UsbInternet = usbInternet
                  WifiInternet = wifiInternet
                  UsbMetric = usbMetric
                  SameSubnet = sameSubnet }

            truthCache <- Some fresh
            fresh

    let record (body: TraceBody) : TraceEvent =
        let event =
            { Seq = events.Count
              Uptime = clock
              Scope = scope
              Truth = truth ()
              Body = body }

        events.Add event
        event

    /// Something changed from outside the engine: written down before it takes effect.
    let change (description: string) =
        record (WorldChange description) |> ignore
        touch ()

    let refreshMarkers () =
        markerSnapshot <- markers |> Seq.map (fun pair -> pair.Key, pair.Value) |> Map.ofSeq
        touch ()

    // ---- Wi-Fi association ----------------------------------------------------------------

    /// The WLAN service starts associating with this SSID; it completes after the delay, if
    /// the radio is still usable and the SSID still in range then.
    let requestAssociation (target: string) =
        if wifiDevice = Enabled && ssid <> target then
            match pendingAssociation with
            | Some(current, _) when current = target -> ()
            | _ -> pendingAssociation <- Some(target, (max clock driverReadyAt) + associationDelay)

    let dropAssociation () =
        ssid <- ""
        pendingAssociation <- None
        touch ()

    /// Things that happen because time passed: scheduled changes, an association completing.
    let settle () =
        while schedule.Count > 0 && schedule.[0].At <= clock do
            let due = schedule.[0]
            schedule.RemoveAt 0
            change due.Description
            due.Apply()
            touch ()

        match pendingAssociation with
        | Some(target, at) when clock >= at ->
            pendingAssociation <- None

            if
                wifiDevice = Enabled
                && clock >= driverReadyAt
                && not wifiAdminDisabled
                && wlanService
                && inRange.Contains target
            then
                ssid <- target
                linkUpAt <- at + linkUpDelay
                touch ()
        | _ -> ()

    // ---- faults ---------------------------------------------------------------------------

    let takeFault (name: string) (args: string list) : Fault option =
        let mutable found = None
        let mutable index = 0

        while found.IsNone && index < faults.Count do
            let entry = faults.[index]

            let applies =
                entry.Port = name
                && (match entry.Only, args with
                    | Some value, first :: _ -> first = value
                    | Some _, [] -> false
                    | None, _ -> true)

            if not applies then
                index <- index + 1
            elif clock >= entry.Until || entry.Left = 0 then
                faults.RemoveAt index
            elif entry.Skip > 0 then
                entry.Skip <- entry.Skip - 1
                index <- index + 1
            else
                if entry.Left > 0 then
                    entry.Left <- entry.Left - 1

                found <- Some entry.Fault

                if entry.Left = 0 then
                    faults.RemoveAt index

        found

    let addFault (port: string) (only: string option) (fault: Fault) (span: FaultSpan) =
        if not (List.contains port PortNames.all) then
            invalidArg "port" (sprintf "unknown port %s" port)

        match fault with
        | FailWith _ when not (List.contains port PortNames.returningResult) ->
            invalidArg "fault" (sprintf "%s does not return a Result: it can only be told to throw" port)
        | _ -> ()

        let skip, left, until =
            match span with
            | WhileSet -> 0, -1, Double.PositiveInfinity
            | ForCalls count -> 0, count, Double.PositiveInfinity
            | UntilUptime uptime -> 0, -1, uptime
            | FromCall(first, count) -> (max 0 (first - 1)), count, Double.PositiveInfinity

        faults.Add
            { Port = port
              Only = only
              Fault = fault
              Skip = skip
              Left = left
              Until = until }

    // ---- one port call ----------------------------------------------------------------------

    /// Runs a port call: what time brought first, then a fault if one is set, else the work;
    /// counts it, records it with the world as it was before, and runs the hooks.
    let invoke
        (name: string)
        (args: string list)
        (onError: (string -> 'T) option)
        (describe: 'T -> CallResult * string * PortValue)
        (work: unit -> 'T)
        : 'T =
        lock sync (fun () ->
            settle ()

            counts.[name] <-
                (match counts.TryGetValue name with
                 | true, known -> known + 1
                 | _ -> 1)

            let at = clock
            let before = truth ()
            let callScope = scope

            match costs.TryGetValue name with
            | true, cost when cost > 0.0 ->
                clock <- clock + cost
                touch ()
            | _ -> ()

            let outcome: Choice<'T, exn> =
                match takeFault name args with
                | Some(ThrowWith message) -> Choice2Of2(SimulatedFaultException message :> exn)
                | Some(FailWith message) ->
                    match onError with
                    | Some make -> Choice1Of2(make message)
                    | None -> Choice2Of2(SimulatedFaultException message :> exn)
                | None -> Choice1Of2(work ())

            let result, text, value =
                match outcome with
                | Choice1Of2 returned -> describe returned
                | Choice2Of2 ex -> Threw, "Throw: " + ex.Message, NoValue

            if name <> PortNames.Uptime || traceUptime then
                let event =
                    { Seq = events.Count
                      Uptime = at
                      Scope = callScope
                      Truth = before
                      Body =
                        Port
                            { Name = name
                              Args = args
                              Kind = CallKind.ofPort name
                              Result = result
                              Outcome = text
                              Value = value } }

                events.Add event

                if hooks.Count > 0 then
                    for hook in hooks.ToArray() do
                        hook event

            match outcome with
            | Choice1Of2 returned -> returned
            | Choice2Of2 ex -> raise ex)

    let unitResult (result: Result<unit, string>) : CallResult * string * PortValue =
        match result with
        | Ok() -> Returned, "Ok", NoValue
        | Error message -> ReturnedError, "Error: " + message, NoValue

    let flagResult (value: bool) : CallResult * string * PortValue =
        Returned, (if value then "true" else "false"), Flag value

    let failed (message: string) : Result<'T, string> = Error message

    // ---- ICS writes -------------------------------------------------------------------------

    let clearVisibleSharing (visible: string list) : string list =
        let isVisible (name: string) = List.contains name visible
        let changed = normalise (List.filter isVisible (truePublic @ truePrivate))
        truePublic <- truePublic |> List.filter (isVisible >> not)
        truePrivate <- truePrivate |> List.filter (isVisible >> not)
        touch ()
        changed

    let enableIcs (publicName: string) (privateSide: string) : Result<unit, string> =
        let visible = enumerated ()

        let apply (withPrivate: bool) =
            clearVisibleSharing visible |> ignore
            truePublic <- normalise (publicName :: truePublic)

            if withPrivate then
                truePrivate <- normalise (privateSide :: truePrivate)

            touch ()

        if not (List.contains publicName visible) then
            Error(sprintf "connection %s not found among the network connections" publicName)
        elif not (List.contains privateSide visible) then
            Error(sprintf "connection %s not found among the network connections" privateSide)
        else
            match enableMode with
            | Works ->
                apply true
                Ok()
            | NoEffect -> Ok()
            | PublicOnly ->
                apply false
                Ok()
            | AppliedThenError message ->
                apply true
                Error message

    let disableIcs () : Result<string list, string> =
        let visible = enumerated ()

        match disableMode with
        | Works
        | PublicOnly -> Ok(clearVisibleSharing visible)
        | NoEffect ->
            Ok(normalise (List.filter (fun name -> List.contains name visible) (truePublic @ truePrivate)))
        | AppliedThenError message ->
            clearVisibleSharing visible |> ignore
            Error message

    let readIcs () : Result<IcsState, string> =
        if privateNotEnumerated || hidden.Contains privateName then
            Error(sprintf "connection %s is not among the enumerated network connections" privateName)
        else
            let listed =
                enumerated ()
                |> List.filter (fun name -> not (readOmitsPrivate && name = privateName))

            let shown (names: string list) =
                names |> List.filter (fun name -> List.contains name listed)

            Ok(IcsState.createListed (shown truePublic) (shown truePrivate) listed)

    new(settings: Settings) = FakeWorld(settings, 5000.0)

    member _.Settings: Settings = settings

    // ---- clock ---------------------------------------------------------------------------

    /// Seconds since the simulated Windows started.
    member _.Now: float = lock sync (fun () -> clock)

    member _.SetUptime(value: float) : unit =
        lock sync (fun () ->
            clock <- value
            touch ())

    member _.Advance(seconds: float) : unit =
        lock sync (fun () ->
            clock <- clock + seconds
            touch ())

    /// Applies what time brought (scheduled changes, a completed association) without a port call.
    member _.Settle() : unit = lock sync settle

    /// A change of the world that happens by itself at this uptime: an external actor.
    member this.Schedule(at: float, description: string, action: FakeWorld -> unit) : unit =
        lock sync (fun () ->
            scheduleOrder <- scheduleOrder + 1

            let entry =
                { At = at
                  Order = scheduleOrder
                  Description = description
                  Apply = fun () -> action this }

            let index = schedule.FindIndex(fun other -> other.At > at)

            if index < 0 then
                schedule.Add entry
            else
                schedule.Insert(index, entry))

    /// The port calls of this name advance the clock by this many seconds each.
    member _.SetCallCost(port: string, seconds: float) : unit =
        lock sync (fun () -> costs.[port] <- seconds)

    // ---- cable ---------------------------------------------------------------------------

    member _.UsbState
        with get (): AdapterState = lock sync (fun () -> usbState)
        and set (value: AdapterState) =
            lock sync (fun () ->
                if value <> usbState then
                    change (sprintf "%s %s" usbName (AdapterState.text value))
                    usbState <- value)

    /// True when the link of the cable is Up.
    member this.CableUp
        with get (): bool = this.UsbState = Up
        and set (value: bool) = this.UsbState <- (if value then Up else Disconnected)

    member _.UsbGateway
        with get (): bool = lock sync (fun () -> usbGateway)
        and set (value: bool) =
            lock sync (fun () ->
                if value <> usbGateway then
                    change (sprintf "%s gateway %b" usbName value)
                    usbGateway <- value)

    /// Whether the Internet answers through the cable: apart from link and gateway, as when the
    /// router behind the cable has lost its own access.
    member _.UsbInternet
        with get (): bool = lock sync (fun () -> usbInternet)
        and set (value: bool) =
            lock sync (fun () ->
                if value <> usbInternet then
                    change (sprintf "%s Internet access %b" usbName value)
                    usbInternet <- value)

    /// Cable and Wi-Fi are in the same IPv4 subnet, as when both go to the same home router.
    /// False by default: the Wi-Fi is an independent uplink.
    member _.SameSubnet
        with get (): bool = lock sync (fun () -> sameSubnet)
        and set (value: bool) =
            lock sync (fun () ->
                if value <> sameSubnet then
                    change (sprintf "cable and Wi-Fi in the same subnet: %b" value)
                    sameSubnet <- value)

    /// The interface metric of the cable. Setting it here is somebody else's hand.
    member _.UsbMetric
        with get (): InterfaceMetric = lock sync (fun () -> usbMetric)
        and set (value: InterfaceMetric) =
            lock sync (fun () ->
                if value <> usbMetric then
                    change (sprintf "%s metric %s" usbName (InterfaceMetric.text value))
                    usbMetric <- value)

    // ---- private side ----------------------------------------------------------------------

    /// True while the second router is plugged into the private adapter.
    member _.PrivateLink
        with get (): bool = lock sync (fun () -> privateLink)
        and set (value: bool) =
            lock sync (fun () ->
                if value <> privateLink then
                    change (sprintf "%s cable %s" privateName (if value then "plugged" else "unplugged"))
                    privateLink <- value)

    /// Forces the state of the private adapter, whatever the cable; None gives it back to the cable.
    member _.PrivateStateOverride
        with get (): AdapterState option = lock sync (fun () -> privateOverride)
        and set (value: AdapterState option) =
            lock sync (fun () ->
                change (sprintf "%s forced to %A" privateName value)
                privateOverride <- value)

    member _.PrivateState: AdapterState = lock sync privateState

    /// How long the private adapter stays down after RestartAdapter.
    member _.PrivateRestartSeconds
        with get (): float = lock sync (fun () -> privateRestartSeconds)
        and set (value: float) = lock sync (fun () -> privateRestartSeconds <- value)

    // ---- Wi-Fi -----------------------------------------------------------------------------

    member _.WifiDevice
        with get (): DeviceState = lock sync (fun () -> wifiDevice)
        and set (value: DeviceState) =
            lock sync (fun () ->
                if value <> wifiDevice then
                    change (sprintf "Wi-Fi device %s" (DeviceState.text value))
                    wifiDevice <- value

                    if value <> Enabled then
                        dropAssociation ()
                    else
                        driverReadyAt <- clock + driverStartDelay

                        match autoAssociate with
                        | Some target -> requestAssociation target
                        | None -> ())

    member _.WifiAdapter: AdapterState = lock sync wifiAdapterState

    /// Forces the state of the Wi-Fi adapter, whatever the device and the association.
    member _.WifiAdapterOverride
        with get (): AdapterState option = lock sync (fun () -> wifiOverride)
        and set (value: AdapterState option) =
            lock sync (fun () ->
                change (sprintf "%s forced to %A" wifiName value)
                wifiOverride <- value)

    member _.WifiAdminDisabled
        with get (): bool = lock sync (fun () -> wifiAdminDisabled)
        and set (value: bool) =
            lock sync (fun () ->
                change (sprintf "%s administratively %s" wifiName (if value then "disabled" else "enabled"))
                wifiAdminDisabled <- value

                if value then
                    dropAssociation ())

    /// SSID the Wi-Fi is associated with; "" when it is not.
    member _.Ssid: string = lock sync (fun () -> ssid)

    /// The Wi-Fi is on this SSID from now on (a roam). The device must be enabled.
    member _.Associate(target: string) : unit =
        lock sync (fun () ->
            change (sprintf "Wi-Fi associated with '%s'" target)

            if wifiDevice = Enabled then
                ssid <- target
                linkUpAt <- clock + linkUpDelay
                pendingAssociation <- None)

    /// The Wi-Fi loses its association.
    member _.Disassociate() : unit =
        lock sync (fun () ->
            change "Wi-Fi lost its association"
            dropAssociation ())

    /// Whether an SSID can be reached. Leaving the range of the associated one drops it.
    member _.SetInRange(target: string, reachable: bool) : unit =
        lock sync (fun () ->
            change (sprintf "SSID '%s' %s" target (if reachable then "in range" else "out of range"))

            if reachable then
                inRange <- inRange.Add target
            else
                inRange <- inRange.Remove target

                if ssid = target then
                    dropAssociation ())

    member _.InRange: string list = lock sync (fun () -> Set.toList inRange)

    /// Seconds between a connect request (or the device coming up) and the association.
    member _.AssociationDelay
        with get (): float = lock sync (fun () -> associationDelay)
        and set (value: float) = lock sync (fun () -> associationDelay <- value)

    /// SSID that Windows joins by itself when the device comes up; None: it waits for a request.
    member _.AutoAssociate
        with get (): string option = lock sync (fun () -> autoAssociate)
        and set (value: string option) = lock sync (fun () -> autoAssociate <- value)

    /// How long the adapter stays absent after the device was enabled.
    member _.DriverStartDelay
        with get (): float = lock sync (fun () -> driverStartDelay)
        and set (value: float) = lock sync (fun () -> driverStartDelay <- value)

    /// How long the adapter stays Disconnected after the SSID is already readable.
    member _.LinkUpDelay
        with get (): float = lock sync (fun () -> linkUpDelay)
        and set (value: float) = lock sync (fun () -> linkUpDelay <- value)

    member _.WifiGateway
        with get (): bool = lock sync (fun () -> wifiGateway)
        and set (value: bool) =
            lock sync (fun () ->
                if value <> wifiGateway then
                    change (sprintf "%s gateway %b" wifiName value)
                    wifiGateway <- value)

    /// Whether the Internet answers through the Wi-Fi, apart from association and gateway.
    member _.WifiInternet
        with get (): bool = lock sync (fun () -> wifiInternet)
        and set (value: bool) =
            lock sync (fun () ->
                if value <> wifiInternet then
                    change (sprintf "%s Internet access %b" wifiName value)
                    wifiInternet <- value)

    member _.WlanService
        with get (): bool = lock sync (fun () -> wlanService)
        and set (value: bool) =
            lock sync (fun () ->
                if value <> wlanService then
                    change (sprintf "WLAN service %s" (if value then "running" else "stopped"))
                    wlanService <- value

                    if not value then
                        dropAssociation ())

    /// The text WlanConnect returns; None: what netsh would say for the current state.
    member _.WlanConnectOutcome
        with get (): string option = lock sync (fun () -> wlanConnectOutcome)
        and set (value: string option) = lock sync (fun () -> wlanConnectOutcome <- value)

    // ---- ICS -------------------------------------------------------------------------------

    /// The true public sides, whatever the enumeration lists.
    member _.TruePublic: string list = lock sync (fun () -> truePublic)

    member _.TruePrivate: string list = lock sync (fun () -> truePrivate)

    /// The true roles as a state that lists the whole topology.
    member _.TrueIcs: IcsState =
        lock sync (fun () -> IcsState.createListed truePublic truePrivate [ usbName; wifiName; privateName ])

    /// Someone other than the engine changes the ICS roles.
    member _.SetIcs(publicNames: string list, privateNames: string list) : unit =
        lock sync (fun () ->
            change (
                sprintf
                    "ICS set from outside: public=[%s] private=[%s]"
                    (String.Join(",", publicNames))
                    (String.Join(",", privateNames))
            )

            truePublic <- normalise publicNames
            truePrivate <- normalise privateNames)

    /// The enumeration no longer lists this connection; its true role stays. Hiding the private
    /// connection makes ReadIcs return Error, as the contract of the port asks.
    member _.Hide(name: string) : unit =
        lock sync (fun () ->
            change (sprintf "%s hidden from the ICS enumeration" name)
            hidden <- hidden.Add name)

    member _.Unhide(name: string) : unit =
        lock sync (fun () ->
            change (sprintf "%s listed again by the ICS enumeration" name)
            hidden <- hidden.Remove name)

    /// Whether the enumeration lists the Wi-Fi connection while its adapter is absent (device
    /// disabled, driver starting). Windows' real behaviour is not known: false by default.
    member _.ListWifiWhenAbsent
        with get (): bool = lock sync (fun () -> listWifiWhenAbsent)
        and set (value: bool) =
            lock sync (fun () ->
                change (sprintf "Wi-Fi listed while absent: %b" value)
                listWifiWhenAbsent <- value)

    /// ReadIcs returns Error because the private connection is not enumerated.
    member _.PrivateNotEnumerated
        with get (): bool = lock sync (fun () -> privateNotEnumerated)
        and set (value: bool) =
            lock sync (fun () ->
                change (sprintf "%s not enumerated: %b" privateName value)
                privateNotEnumerated <- value)

    /// ReadIcs breaks its contract: it returns Ok without listing the private connection.
    member _.ReadOmitsPrivate
        with get (): bool = lock sync (fun () -> readOmitsPrivate)
        and set (value: bool) =
            lock sync (fun () ->
                change (sprintf "ReadIcs omits %s: %b" privateName value)
                readOmitsPrivate <- value)

    member _.EnableIcsMode
        with get (): IcsWriteMode = lock sync (fun () -> enableMode)
        and set (value: IcsWriteMode) =
            lock sync (fun () ->
                change (sprintf "EnableIcsRaw mode %A" value)
                enableMode <- value)

    member _.DisableIcsMode
        with get (): IcsWriteMode = lock sync (fun () -> disableMode)
        and set (value: IcsWriteMode) =
            lock sync (fun () ->
                change (sprintf "DisableIcsRaw mode %A" value)
                disableMode <- value)

    // ---- legacy controller -----------------------------------------------------------------

    member _.LegacyActive
        with get (): bool = lock sync (fun () -> legacyActive)
        and set (value: bool) =
            lock sync (fun () ->
                if value <> legacyActive then
                    change (sprintf "PowerShell controller active: %b" value)
                    legacyActive <- value)

    // ---- markers ---------------------------------------------------------------------------

    /// The markers as they really are, whatever the ports report.
    member _.Markers: Map<string, string> = lock sync (fun () -> markerSnapshot)

    member _.HasMarker(name: string) : bool =
        lock sync (fun () -> markers.ContainsKey name)

    /// Writes a marker behind the engine's back.
    member _.PutMarker(name: string, value: string) : unit =
        lock sync (fun () ->
            change (sprintf "marker %s set to '%s' from outside" name value)
            markers.[name] <- value
            refreshMarkers ())

    member _.DropMarker(name: string) : unit =
        lock sync (fun () ->
            change (sprintf "marker %s removed from outside" name)
            markers.Remove name |> ignore
            refreshMarkers ())

    // ---- faults ----------------------------------------------------------------------------

    /// Makes a port fail. Several faults can be set on one port: the oldest that applies wins.
    member _.SetFault(port: string, fault: Fault, span: FaultSpan) : unit =
        lock sync (fun () ->
            change (sprintf "fault on %s: %A, %A" port fault span)
            addFault port None fault span)

    /// Like SetFault, for the calls whose first argument is this (a marker, an adapter).
    member _.SetFaultFor(port: string, firstArgument: string, fault: Fault, span: FaultSpan) : unit =
        lock sync (fun () ->
            change (sprintf "fault on %s(%s): %A, %A" port firstArgument fault span)
            addFault port (Some firstArgument) fault span)

    member _.ClearFault(port: string) : unit =
        lock sync (fun () ->
            change (sprintf "fault on %s cleared" port)
            faults.RemoveAll(fun entry -> entry.Port = port) |> ignore)

    member _.ClearFaults() : unit =
        lock sync (fun () ->
            change "all faults cleared"
            faults.Clear())

    // ---- trace and log -----------------------------------------------------------------------

    /// Which call into the engine is running; the driver sets it around every call.
    member _.Scope
        with get (): Scope = lock sync (fun () -> scope)
        and set (value: Scope) = lock sync (fun () -> scope <- value)

    /// Appends a driver event to the trace and returns it.
    member _.Record(body: TraceBody) : TraceEvent = lock sync (fun () -> record body)

    /// Uptime is read many times per tick: it is counted always and traced only on request.
    member _.TraceUptimeCalls
        with get (): bool = lock sync (fun () -> traceUptime)
        and set (value: bool) = lock sync (fun () -> traceUptime <- value)

    /// Everything that happened so far.
    member _.Trace: TraceEvent array = lock sync (fun () -> events.ToArray())

    member _.TraceCount: int = lock sync (fun () -> events.Count)

    /// The events from this position on.
    member _.TraceFrom(seq: int) : TraceEvent array =
        lock sync (fun () ->
            if seq >= events.Count then
                [||]
            else
                events.GetRange(seq, events.Count - seq).ToArray())

    /// Runs after every traced port call, inside the lock of the world: it may change the world.
    member _.AddHook(hook: TraceEvent -> unit) : unit = lock sync (fun () -> hooks.Add hook)

    member _.ClearHooks() : unit = lock sync (fun () -> hooks.Clear())

    /// The lines written through IPorts.Log, with the uptime of each.
    member _.LogLines: (float * string) list = lock sync (fun () -> List.ofSeq logLines)

    member _.LogCount: int = lock sync (fun () -> logLines.Count)

    /// The lines written from this position on.
    member _.LogFrom(index: int) : string list =
        lock sync (fun () ->
            if index >= logLines.Count then
                []
            else
                logLines.GetRange(index, logLines.Count - index) |> Seq.map snd |> List.ofSeq)

    /// How many times a port was called, traced or not.
    member _.CallCount(port: string) : int =
        lock sync (fun () ->
            match counts.TryGetValue port with
            | true, known -> known
            | _ -> 0)

    // ---- reboot ----------------------------------------------------------------------------

    /// Windows restarts: the markers vanish, uptime starts again from the given value, the Wi-Fi
    /// loses its association, a metric set in the active store is gone. The ICS roles and the
    /// state of the Wi-Fi device stay as they were.
    member _.Reboot(uptime: float) : unit =
        lock sync (fun () ->
            record Rebooted |> ignore
            markers.Clear()
            refreshMarkers ()
            clock <- uptime
            schedule.Clear()
            privateDownUntil <- Double.NegativeInfinity
            driverReadyAt <- Double.NegativeInfinity
            linkUpAt <- Double.NegativeInfinity
            wlanService <- true
            usbMetric <- AutomaticMetric
            dropAssociation ()

            match autoAssociate with
            | Some target -> requestAssociation target
            | None -> ())

    // ---- the ports -------------------------------------------------------------------------

    interface IPorts with
        member _.Uptime() : float =
            invoke PortNames.Uptime [] None (fun value -> Returned, string value, Number value) (fun () -> clock)

        member _.AdapterState(name: string) : AdapterState =
            invoke
                PortNames.AdapterState
                [ name ]
                None
                (fun state -> Returned, AdapterState.text state, Adapter state)
                (fun () ->
                    if name = usbName then usbState
                    elif name = wifiName then wifiAdapterState ()
                    elif name = privateName then privateState ()
                    else Absent)

        member _.HasIPv4Gateway(name: string) : bool =
            invoke PortNames.HasIPv4Gateway [ name ] None flagResult (fun () ->
                if name = usbName then usbState = Up && usbGateway
                elif name = wifiName then wifiAdapterState () = Up && wifiGateway
                else false)

        member _.WifiDeviceState() : Result<DeviceState, string> =
            invoke
                PortNames.WifiDeviceState
                []
                (Some failed)
                (fun result ->
                    match result with
                    | Ok device -> Returned, "Ok " + DeviceState.text device, Device device
                    | Error message -> ReturnedError, "Error: " + message, NoValue)
                (fun () -> Ok wifiDevice)

        member _.EnableWifiDevice() : Result<unit, string> =
            invoke PortNames.EnableWifiDevice [] (Some failed) unitResult (fun () ->
                match wifiDevice with
                | NotPresent -> Error "the Wi-Fi device is not present"
                | Disabled ->
                    wifiDevice <- Enabled
                    driverReadyAt <- clock + driverStartDelay
                    touch ()

                    match autoAssociate with
                    | Some target -> requestAssociation target
                    | None -> ()

                    Ok()
                | Enabled
                | OtherProblem _ -> Ok())

        member _.DisableWifiDevice() : Result<unit, string> =
            invoke PortNames.DisableWifiDevice [] (Some failed) unitResult (fun () ->
                match wifiDevice with
                | NotPresent -> Error "the Wi-Fi device is not present"
                | Disabled
                | Enabled
                | OtherProblem _ ->
                    wifiDevice <- Disabled
                    dropAssociation ()
                    Ok())

        member _.EnableAdapter(name: string) : Result<unit, string> =
            invoke PortNames.EnableAdapter [ name ] (Some failed) unitResult (fun () ->
                if name = wifiName then
                    wifiAdminDisabled <- false
                    touch ()

                Ok())

        member _.RestartAdapter(name: string) : Result<unit, string> =
            invoke PortNames.RestartAdapter [ name ] (Some failed) unitResult (fun () ->
                if name = privateName then
                    privateDownUntil <- clock + privateRestartSeconds
                    touch ()

                Ok())

        member _.WlanServiceRunning() : bool =
            invoke PortNames.WlanServiceRunning [] None flagResult (fun () -> wlanService)

        member _.StartWlanService() : Result<unit, string> =
            invoke PortNames.StartWlanService [] (Some failed) unitResult (fun () ->
                wlanService <- true
                touch ()

                match autoAssociate with
                | Some target -> requestAssociation target
                | None -> ()

                Ok())

        member _.WlanSsid(interfaceName: string) : string =
            invoke PortNames.WlanSsid [ interfaceName ] None (fun text -> Returned, "'" + text + "'", Text text) (fun () ->
                if interfaceName = wifiName && wifiDevice = Enabled then ssid else "")

        member _.WlanConnect(profile: string, interfaceName: string) : string =
            invoke PortNames.WlanConnect [ profile; interfaceName ] None (fun text -> Returned, text, Text text) (fun () ->
                let usable =
                    interfaceName = wifiName
                    && wifiDevice = Enabled
                    && clock >= driverReadyAt
                    && not wifiAdminDisabled
                    && wlanService

                if usable && inRange.Contains profile then
                    requestAssociation profile

                match wlanConnectOutcome with
                | Some text -> text
                | None when usable -> "exit=0; Connection request was completed successfully."
                | None -> "exit=0; There is no wireless interface on the system.")

        member _.ReadIcs() : Result<IcsState, string> =
            invoke
                PortNames.ReadIcs
                []
                (Some failed)
                (fun result ->
                    match result with
                    | Ok state ->
                        let missing =
                            [ usbName; wifiName; privateName ]
                            |> List.filter (fun name -> not (List.contains name state.Listed))

                        let suffix =
                            if List.isEmpty missing then
                                ""
                            else
                                sprintf " not-listed=[%s]" (String.Join(",", missing))

                        Returned, "Ok " + IcsState.describe state + suffix, Roles state
                    | Error message -> ReturnedError, "Error: " + message, NoValue)
                readIcs

        member _.EnableIcsRaw(publicName: string, privateSide: string) : Result<unit, string> =
            invoke PortNames.EnableIcsRaw [ publicName; privateSide ] (Some failed) unitResult (fun () ->
                enableIcs publicName privateSide)

        member _.DisableIcsRaw() : Result<string list, string> =
            invoke
                PortNames.DisableIcsRaw
                []
                (Some failed)
                (fun result ->
                    match result with
                    | Ok names -> Returned, sprintf "Ok [%s]" (String.Join(", ", names)), Names names
                    | Error message -> ReturnedError, "Error: " + message, NoValue)
                disableIcs

        member _.Probe(names: string list) : (string * ProbeOutcome) list =
            invoke
                PortNames.Probe
                names
                None
                (fun outcomes ->
                    let text =
                        outcomes
                        |> List.map (fun (name, outcome) ->
                            match outcome with
                            | ProbePassed -> sprintf "%s pass" name
                            | ProbeFailed -> sprintf "%s fail" name
                            | ProbeNotSent reason -> sprintf "%s not sent (%s)" name reason)

                    Returned, String.Join("; ", text), Probes outcomes)
                (fun () ->
                    names
                    |> List.map (fun name ->
                        let reaches (state: AdapterState) (gateway: bool) (internet: bool) =
                            if state <> Up then ProbeNotSent "the connection is not up"
                            elif gateway && internet then ProbePassed
                            else ProbeFailed

                        // What a real PC showed: while ICS shares a cable whose metric is not the
                        // automatic one, what is sent through the cable leaves by the route
                        // Windows prefers, the Wi-Fi. In the same subnet the Wi-Fi answers for
                        // the cable; from another subnet nobody answers. With ICS off, or on
                        // another connection, the cable is used as asked.
                        let leaks =
                            usbMetric <> AutomaticMetric
                            && List.contains usbName truePublic
                            && wifiAdapterState () = Up

                        if name = usbName && leaks then
                            name, (if sameSubnet && wifiGateway && wifiInternet then ProbePassed else ProbeFailed)
                        elif name = usbName then
                            name, reaches usbState usbGateway usbInternet
                        elif name = wifiName then name, reaches (wifiAdapterState ()) wifiGateway wifiInternet
                        else name, ProbeNotSent "no such connection"))

        member _.ShareIPv4Subnet(first: string, second: string) : bool =
            invoke PortNames.ShareIPv4Subnet [ first; second ] None flagResult (fun () ->
                sameSubnet && Set.ofList [ first; second ] = Set.ofList [ usbName; wifiName ])

        member _.ReadInterfaceMetric(name: string) : Result<InterfaceMetric, string> =
            invoke
                PortNames.ReadInterfaceMetric
                [ name ]
                (Some failed)
                (fun result ->
                    match result with
                    | Ok metric -> Returned, "Ok " + InterfaceMetric.text metric, Metric metric
                    | Error message -> ReturnedError, "Error: " + message, NoValue)
                (fun () ->
                    if name = usbName then
                        Ok usbMetric
                    else
                        Error(sprintf "the metric of %s is not simulated" name))

        member _.SetInterfaceMetric(name: string, metric: InterfaceMetric) : Result<unit, string> =
            invoke PortNames.SetInterfaceMetric [ name; InterfaceMetric.text metric ] (Some failed) unitResult (fun () ->
                if name = usbName then
                    usbMetric <- metric
                    touch ()
                    Ok()
                else
                    Error(sprintf "the metric of %s is not simulated" name))

        member _.LegacyControllerActive() : bool =
            invoke PortNames.LegacyControllerActive [] None flagResult (fun () -> legacyActive)

        member _.GetMarker(name: string) : Result<string option, string> =
            invoke
                PortNames.GetMarker
                [ name ]
                (Some failed)
                (fun result ->
                    match result with
                    | Ok(Some value) -> Returned, sprintf "Ok '%s'" value, MarkerValue(Some value)
                    | Ok None -> Returned, "Ok (not set)", MarkerValue None
                    | Error message -> ReturnedError, "Error: " + message, NoValue)
                (fun () ->
                    match markers.TryGetValue name with
                    | true, value -> Ok(Some value)
                    | _ -> Ok None)

        member _.SetMarker(name: string, value: string) : Result<unit, string> =
            invoke PortNames.SetMarker [ name; value ] (Some failed) unitResult (fun () ->
                markers.[name] <- value
                refreshMarkers ()
                Ok())

        member _.RemoveMarker(name: string) : Result<unit, string> =
            invoke PortNames.RemoveMarker [ name ] (Some failed) unitResult (fun () ->
                markers.Remove name |> ignore
                refreshMarkers ()
                Ok())

        member _.Log(line: string) : unit =
            lock sync (fun () ->
                settle ()

                counts.[PortNames.Log] <-
                    (match counts.TryGetValue PortNames.Log with
                     | true, known -> known + 1
                     | _ -> 1)

                match takeFault PortNames.Log [ line ] with
                | Some(ThrowWith message)
                | Some(FailWith message) ->
                    record (
                        Port
                            { Name = PortNames.Log
                              Args = [ line ]
                              Kind = Observation
                              Result = Threw
                              Outcome = "Throw: " + message
                              Value = NoValue }
                    )
                    |> ignore

                    raise (SimulatedFaultException message)
                | None ->
                    logLines.Add((clock, line))
                    record (LogLine line) |> ignore)
