namespace UplinkAutoSwitch.Testing

open System
open UplinkAutoSwitch

/// Names of the members of IPorts, as they appear in the trace.
module PortNames =
    [<Literal>]
    let Uptime = "Uptime"

    [<Literal>]
    let AdapterState = "AdapterState"

    [<Literal>]
    let HasIPv4Gateway = "HasIPv4Gateway"

    [<Literal>]
    let WifiDeviceState = "WifiDeviceState"

    [<Literal>]
    let EnableWifiDevice = "EnableWifiDevice"

    [<Literal>]
    let DisableWifiDevice = "DisableWifiDevice"

    [<Literal>]
    let EnableAdapter = "EnableAdapter"

    [<Literal>]
    let RestartAdapter = "RestartAdapter"

    [<Literal>]
    let WlanServiceRunning = "WlanServiceRunning"

    [<Literal>]
    let StartWlanService = "StartWlanService"

    [<Literal>]
    let WlanSsid = "WlanSsid"

    [<Literal>]
    let WlanConnect = "WlanConnect"

    [<Literal>]
    let ReadIcs = "ReadIcs"

    [<Literal>]
    let EnableIcsRaw = "EnableIcsRaw"

    [<Literal>]
    let DisableIcsRaw = "DisableIcsRaw"

    [<Literal>]
    let Probe = "Probe"

    [<Literal>]
    let ShareIPv4Subnet = "ShareIPv4Subnet"

    [<Literal>]
    let ReadInterfaceMetric = "ReadInterfaceMetric"

    [<Literal>]
    let SetInterfaceMetric = "SetInterfaceMetric"

    [<Literal>]
    let LegacyControllerActive = "LegacyControllerActive"

    [<Literal>]
    let GetMarker = "GetMarker"

    [<Literal>]
    let SetMarker = "SetMarker"

    [<Literal>]
    let RemoveMarker = "RemoveMarker"

    [<Literal>]
    let Log = "Log"

    /// Every port, in the order of the interface.
    let all: string list =
        [ Uptime
          AdapterState
          HasIPv4Gateway
          WifiDeviceState
          EnableWifiDevice
          DisableWifiDevice
          EnableAdapter
          RestartAdapter
          WlanServiceRunning
          StartWlanService
          WlanSsid
          WlanConnect
          ReadIcs
          EnableIcsRaw
          DisableIcsRaw
          Probe
          ShareIPv4Subnet
          ReadInterfaceMetric
          SetInterfaceMetric
          LegacyControllerActive
          GetMarker
          SetMarker
          RemoveMarker
          Log ]

    /// Ports that return a Result: only these can be told to return Error.
    let returningResult: string list =
        [ WifiDeviceState
          EnableWifiDevice
          DisableWifiDevice
          EnableAdapter
          RestartAdapter
          StartWlanService
          ReadIcs
          EnableIcsRaw
          DisableIcsRaw
          ReadInterfaceMetric
          SetInterfaceMetric
          GetMarker
          SetMarker
          RemoveMarker ]

    /// Ports that change ICS, Plug and Play, an adapter or the Wi-Fi.
    let systemActions: string list =
        [ EnableIcsRaw
          DisableIcsRaw
          EnableWifiDevice
          DisableWifiDevice
          EnableAdapter
          RestartAdapter
          StartWlanService
          WlanConnect
          SetInterfaceMetric ]

    /// Ports that write or remove a marker.
    let markerWrites: string list = [ SetMarker; RemoveMarker ]

    /// The three operations on ICS: one read and two changes.
    let icsOperations: string list = [ ReadIcs; EnableIcsRaw; DisableIcsRaw ]

/// What a port call does to the simulated PC.
type CallKind =
    /// Reads only.
    | Observation
    /// Changes ICS, Plug and Play, an adapter or the Wi-Fi.
    | SystemAction
    /// Writes or removes a marker.
    | MarkerWrite

module CallKind =
    let ofPort (name: string) : CallKind =
        if List.contains name PortNames.systemActions then SystemAction
        elif List.contains name PortNames.markerWrites then MarkerWrite
        else Observation

/// How a port call ended.
type CallResult =
    /// A value, or Ok.
    | Returned
    /// Result.Error.
    | ReturnedError
    /// An exception.
    | Threw

/// What a port call gave back, when it gave something back.
type PortValue =
    | NoValue
    | Flag of bool
    | Text of string
    | Number of float
    | Adapter of AdapterState
    | Device of DeviceState
    /// A successful ReadIcs.
    | Roles of IcsState
    /// The connections a successful DisableIcsRaw says it changed.
    | Names of string list
    /// A successful GetMarker.
    | MarkerValue of string option
    /// The outcomes of one round of probes, by connection.
    | Probes of (string * ProbeOutcome) list
    /// A successful ReadInterfaceMetric.
    | Metric of InterfaceMetric

/// One call of a member of IPorts.
type PortCall =
    { Name: string
      Args: string list
      Kind: CallKind
      Result: CallResult
      /// "Ok", "Ok [a, b]", "Error: ...", "Throw: ...", or the value returned, as text.
      Outcome: string
      Value: PortValue }

    /// The state a successful ReadIcs returned.
    member call.Ics: IcsState option =
        match call.Value with
        | Roles state -> Some state
        | _ -> None

    member call.Succeeded: bool = call.Result = Returned

/// Which call into the engine was running when something happened. Set by the driver.
type Scope =
    /// No call into the engine: the test or the world itself.
    | Outside
    /// The constructor of the engine with this number.
    | Constructing of engine: int
    | InTick of engine: int * tick: int
    | InRequest of engine: int * request: int
    | InSessionClosed of engine: int * session: int
    | InSystemShutdown of engine: int

module Scope =
    /// Number of the engine that was running; 0 when none was.
    let engine (scope: Scope) : int =
        match scope with
        | Outside -> 0
        | Constructing engine
        | InTick(engine, _)
        | InRequest(engine, _)
        | InSessionClosed(engine, _)
        | InSystemShutdown engine -> engine

    let isTick (scope: Scope) : bool =
        match scope with
        | InTick _ -> true
        | _ -> false

    let text (scope: Scope) : string =
        match scope with
        | Outside -> "-"
        | Constructing engine -> sprintf "start#%d" engine
        | InTick(_, tick) -> sprintf "tick %d" tick
        | InRequest(_, request) -> sprintf "req %d" request
        | InSessionClosed(_, session) -> sprintf "close %d" session
        | InSystemShutdown _ -> "shutdown"

/// The real state of the simulated PC at one instant: what is true, not what a port reports.
type Truth =
    { UsbState: AdapterState
      UsbGateway: bool
      WifiDevice: DeviceState
      WifiAdapter: AdapterState
      /// SSID the Wi-Fi is associated with; "" when it is not associated.
      Ssid: string
      WifiGateway: bool
      WlanService: bool
      PrivateState: AdapterState
      /// The true ICS roles, also of connections that the enumeration does not list.
      IcsPublic: string list
      IcsPrivate: string list
      /// Connections of the topology that ReadIcs does not list at this instant.
      NotListed: string list
      LegacyActive: bool
      Markers: Map<string, string>
      /// Whether the Internet answers through the cable and through the Wi-Fi, link and
      /// gateway apart.
      UsbInternet: bool
      WifiInternet: bool
      /// The interface metric of the cable.
      UsbMetric: InterfaceMetric
      /// Cable and Wi-Fi are in the same IPv4 subnet.
      SameSubnet: bool }

    member truth.IcsOn: bool =
        not (List.isEmpty truth.IcsPublic && List.isEmpty truth.IcsPrivate)

/// What the trace holds besides port calls: what the driver did, and what changed in the world.
type TraceBody =
    | Port of PortCall
    /// A line written through IPorts.Log.
    | LogLine of string
    /// A new engine is about to be constructed (a start or a restart of the service).
    | EngineStarting of engine: int * version: string
    | EngineStarted of engine: int
    /// The constructor of the engine threw.
    | EngineStartFailed of engine: int * message: string
    | TickStart of engine: int * tick: int
    /// error: the message of the exception Tick threw, if it did.
    | TickEnd of engine: int * tick: int * error: string option
    | RequestStart of engine: int * request: int * session: int * identity: ClientIdentity * body: Request
    /// response: None when Handle threw.
    | RequestEnd of
        engine: int *
        request: int *
        session: int *
        identity: ClientIdentity *
        body: Request *
        response: Response option
    | SessionClosedStart of engine: int * session: int
    | SessionClosedEnd of engine: int * session: int * error: string option
    | SystemShutdownStart of engine: int
    | SystemShutdownEnd of engine: int * error: string option
    /// Windows restarted: markers gone, uptime back to a small value.
    | Rebooted
    /// Something changed in the world from outside the engine (a cable, an SSID, a knob).
    | WorldChange of description: string

/// One entry of the trace.
type TraceEvent =
    { /// Position in the trace, from 0.
      Seq: int
      /// Uptime when the event started.
      Uptime: float
      Scope: Scope
      /// The world right before the event took effect.
      Truth: Truth
      Body: TraceBody }

module Trace =
    let portCall (event: TraceEvent) : PortCall option =
        match event.Body with
        | Port call -> Some call
        | _ -> None

    /// The port call of this event when it has the given name.
    let call (name: string) (event: TraceEvent) : PortCall option =
        match event.Body with
        | Port call when call.Name = name -> Some call
        | _ -> None

    let isCall (name: string) (event: TraceEvent) : bool = (call name event).IsSome

    /// Events that are calls of this port.
    let calls (name: string) (events: TraceEvent seq) : TraceEvent list =
        events |> Seq.filter (isCall name) |> List.ofSeq

    let count (name: string) (events: TraceEvent seq) : int =
        events |> Seq.filter (isCall name) |> Seq.length

    /// True for a port call that changes something: a system action or a marker write.
    let isMutation (event: TraceEvent) : bool =
        match event.Body with
        | Port call -> call.Kind <> Observation
        | _ -> false

    let isSystemAction (event: TraceEvent) : bool =
        match event.Body with
        | Port call -> call.Kind = SystemAction
        | _ -> false

    let isIcsOperation (event: TraceEvent) : bool =
        match event.Body with
        | Port call -> List.contains call.Name PortNames.icsOperations
        | _ -> false

    let isIcsChange (event: TraceEvent) : bool =
        match event.Body with
        | Port call -> call.Name = PortNames.EnableIcsRaw || call.Name = PortNames.DisableIcsRaw
        | _ -> false

    /// Events from this position on.
    let from (seq: int) (events: TraceEvent seq) : TraceEvent list =
        events |> Seq.filter (fun event -> event.Seq >= seq) |> List.ofSeq

    /// Events that started at or after this uptime.
    let since (uptime: float) (events: TraceEvent seq) : TraceEvent list =
        events |> Seq.filter (fun event -> event.Uptime >= uptime) |> List.ofSeq

    /// Events between two uptimes, the first included and the second not.
    let between (first: float) (last: float) (events: TraceEvent seq) : TraceEvent list =
        events
        |> Seq.filter (fun event -> event.Uptime >= first && event.Uptime < last)
        |> List.ofSeq

    /// "Name(arg, arg)" for a port call.
    let callText (call: PortCall) : string =
        if List.isEmpty call.Args then
            call.Name
        else
            sprintf "%s(%s)" call.Name (String.Join(", ", call.Args))

    /// The system actions among the events, as "Name(args)", in order.
    let systemActions (events: TraceEvent seq) : string list =
        events
        |> Seq.choose (fun event ->
            match event.Body with
            | Port call when call.Kind = SystemAction -> Some(callText call)
            | _ -> None)
        |> List.ofSeq

    /// The ICS operations and system actions among the events, by name only, in order. This is
    /// the sequence the proofs about the order of calls look at.
    let operations (events: TraceEvent seq) : string list =
        events
        |> Seq.choose (fun event ->
            match event.Body with
            | Port call when call.Kind = SystemAction || call.Name = PortNames.ReadIcs -> Some call.Name
            | _ -> None)
        |> List.ofSeq

    /// The log lines among the events, in order.
    let logLines (events: TraceEvent seq) : string list =
        events
        |> Seq.choose (fun event ->
            match event.Body with
            | LogLine line -> Some line
            | _ -> None)
        |> List.ofSeq

    let private identityText (identity: ClientIdentity) : string =
        if identity.IsSystem then "system"
        elif identity.IsElevatedAdmin then "admin"
        else "user"

    let private requestText (request: Request) : string =
        match request with
        | ShutdownCancel true -> "shutdown-cancel confirmed"
        | other -> Protocol.commandName other

    let private responseText (response: Response option) : string =
        match response with
        | None -> "THREW"
        | Some answer ->
            let ics =
                match answer.Ics with
                | Some state -> " " + IcsState.describe state
                | None -> ""

            let changed =
                if List.isEmpty answer.Changed then
                    ""
                else
                    sprintf " changed=[%s]" (String.Join(",", answer.Changed))

            let warnings =
                if List.isEmpty answer.Warnings then
                    ""
                else
                    sprintf " warnings=%d" answer.Warnings.Length

            sprintf "%s (%s)%s%s%s" answer.Code answer.Message ics changed warnings

    /// One line for one event, for a human reading a replay.
    let describe (event: TraceEvent) : string =
        let body =
            match event.Body with
            | Port call -> sprintf "%-40s -> %s" (callText call) call.Outcome
            | LogLine line -> sprintf "LOG  %s" line
            | EngineStarting(engine, version) -> sprintf "==== engine #%d (%s) starting" engine version
            | EngineStarted engine -> sprintf "==== engine #%d started" engine
            | EngineStartFailed(engine, message) -> sprintf "==== engine #%d FAILED TO START: %s" engine message
            | TickStart _ -> "---- tick"
            | TickEnd(_, _, Some message) -> sprintf "---- tick THREW: %s" message
            | TickEnd _ -> "---- tick end"
            | RequestStart(_, _, session, identity, request) ->
                sprintf ">>>> %s from %s on session %d" (requestText request) (identityText identity) session
            | RequestEnd(_, _, session, _, request, response) ->
                sprintf "<<<< %s on session %d: %s" (requestText request) session (responseText response)
            | SessionClosedStart(_, session) -> sprintf ">>>> session %d closed" session
            | SessionClosedEnd(_, session, Some message) -> sprintf "<<<< session %d closed THREW: %s" session message
            | SessionClosedEnd(_, session, None) -> sprintf "<<<< session %d closed" session
            | SystemShutdownStart _ -> ">>>> Windows is shutting down"
            | SystemShutdownEnd(_, Some message) -> sprintf "<<<< Windows is shutting down THREW: %s" message
            | SystemShutdownEnd _ -> "<<<< Windows is shutting down"
            | Rebooted -> "==== REBOOT"
            | WorldChange description -> sprintf "WORLD %s" description

        sprintf "%6d t=%9.1f %-9s %s" event.Seq event.Uptime (Scope.text event.Scope) body

    /// The whole trace as text, without the tick delimiters of ticks in which nothing happened.
    let render (events: TraceEvent seq) : string list =
        events |> Seq.map describe |> List.ofSeq
