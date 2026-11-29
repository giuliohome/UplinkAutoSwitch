namespace UplinkAutoSwitch.Testing

open System
open UplinkAutoSwitch

/// One place of a trace where an invariant of DESIGN.md, section 14, does not hold.
type Violation =
    { /// "I1" .. "I14", or the name of one of the extra checks.
      Invariant: string
      /// Position in the trace of the event that breaks it.
      Seq: int
      Uptime: float
      Message: string }

module Violation =
    let text (violation: Violation) : string =
        sprintf "%s at #%d (t=%.1f): %s" violation.Invariant violation.Seq violation.Uptime violation.Message

/// The invariants of DESIGN.md, section 14, as checks over a trace: one function each, returning
/// the places where it does not hold. They look at port calls, at the requests and answers the
/// driver recorded, at the true state of the simulated world and at the virtual clock; they know
/// nothing of the engine's variables or of its log texts.
module Invariants =
    let private violation (name: string) (event: TraceEvent) (message: string) : Violation =
        { Invariant = name
          Seq = event.Seq
          Uptime = event.Uptime
          Message = message }

    let private firstArgument (call: PortCall) : string =
        match call.Args with
        | first :: _ -> first
        | [] -> ""

    /// A read the engine may rely on: it returned a state that lists the private connection (6.1).
    let private usableRead (settings: Settings) (call: PortCall) : IcsState option =
        match call.Ics with
        | Some state when call.Succeeded && List.contains settings.PrivateAdapter state.Listed -> Some state
        | _ -> None

    // ---- I1 (P2) ------------------------------------------------------------------------------

    /// What is wrong with the proof that precedes the DisableWifiDevice at this position, if
    /// anything: the last ICS operation before it in the same tick must be a successful read that
    /// lists the Wi-Fi and shows it not public, with no other action in between.
    let private missingProof (settings: Settings) (events: TraceEvent array) (index: int) : string option =
        let scope = events.[index].Scope
        let wifi = settings.WifiAdapter
        let mutable position = index - 1
        let mutable verdict: string option option = None

        while verdict.IsNone && position >= 0 && events.[position].Scope = scope do
            match events.[position].Body with
            | Port call when call.Name = PortNames.ReadIcs ->
                verdict <-
                    Some(
                        match usableRead settings call with
                        | None -> Some(sprintf "the ICS read before it did not succeed (%s)" call.Outcome)
                        | Some state when not (List.contains wifi state.Listed) ->
                            Some(sprintf "the ICS read before it does not list %s" wifi)
                        | Some state when List.contains wifi state.Public ->
                            Some(sprintf "the ICS read before it shows %s as public side" wifi)
                        | Some _ -> None
                    )
            | Port call when call.Kind <> Observation ->
                verdict <- Some(Some(sprintf "%s comes between the last ICS read and the disable" (Trace.callText call)))
            | _ -> ()

            position <- position - 1

        match verdict with
        | Some problem -> problem
        | None -> Some "there is no ICS read before it in the same tick"

    /// I1 (P2): every DisableWifiDevice follows, in the same tick and with nothing in between, a
    /// successful read that lists the Wi-Fi and shows it not public; and at that instant the true
    /// public side is not the Wi-Fi.
    let i1 (settings: Settings) (events: TraceEvent array) : Violation list =
        let found = ResizeArray<Violation>()

        for index in 0 .. events.Length - 1 do
            let event = events.[index]

            if Trace.isCall PortNames.DisableWifiDevice event then
                if List.contains settings.WifiAdapter event.Truth.IcsPublic then
                    found.Add(
                        violation
                            "I1"
                            event
                            (sprintf
                                "DisableWifiDevice while %s is the true public side of ICS (true public=[%s])"
                                settings.WifiAdapter
                                (String.Join(",", event.Truth.IcsPublic)))
                    )

                if not (Scope.isTick event.Scope) then
                    found.Add(violation "I1" event "DisableWifiDevice outside a tick")
                else
                    match missingProof settings events index with
                    | Some problem -> found.Add(violation "I1" event (sprintf "DisableWifiDevice without proof: %s" problem))
                    | None -> ()

        List.ofSeq found

    // ---- I2, I3 (P1) --------------------------------------------------------------------------

    let private holdViolations (settings: Settings) (events: TraceEvent array) (states: ModelState array) : Violation list =
        let found = ResizeArray<Violation>()

        for index in 0 .. events.Length - 1 do
            let event = events.[index]
            let state = states.[index]

            match event.Body with
            | Port call when call.Name = PortNames.EnableIcsRaw ->
                let now = event.Uptime

                match state.ConfirmedAt with
                | Some at when now - at < settings.ConfirmedHoldSeconds ->
                    found.Add(
                        violation
                            "I2"
                            event
                            (sprintf
                                "%s %.0f s after a confirmed shutdown (at t=%.0f) that still holds for %.0f s"
                                (Trace.callText call)
                                (now - at)
                                at
                                (settings.ConfirmedHoldSeconds - (now - at)))
                    )
                | _ -> ()

                if not state.SessionHolds.IsEmpty then
                    found.Add(
                        violation
                            "I3"
                            event
                            (sprintf
                                "%s while connection(s) %s hold a shutdown"
                                (Trace.callText call)
                                (String.Join(",", state.SessionHolds)))
                    )

                if state.ManualOff && Scope.isTick event.Scope then
                    found.Add(
                        violation "I3" event (sprintf "%s from a tick during a manual 'ics off'" (Trace.callText call))
                    )
            | RequestEnd(_, _, _, _, IcsOn, Some answer) when answer.Ok ->
                if Model.shutdownHoldActive settings state state.RequestStartedAt then
                    found.Add(violation "I3" event "ics-on answered ok during a shutdown hold")

                if state.Unread.Contains MarkerNames.ShutdownConfirmedAt then
                    found.Add(
                        violation
                            "I3"
                            event
                            "ics-on answered ok while it is not known yet whether a shutdown was confirmed (marker unread)"
                    )
            | _ -> ()

        List.ofSeq found

    /// I2 (P1): after a successful shutdown-confirm no ICS activation is issued until a cancel
    /// that withdraws it, the expiry of ConfirmedHoldSeconds, or a new boot; also across a restart
    /// of the engine, and whatever happens to the connection.
    let i2 (settings: Settings) (events: TraceEvent array) : Violation list =
        holdViolations settings events (Model.states settings events)
        |> List.filter (fun found -> found.Invariant = "I2")

    /// I3: during a shutdown hold no ICS activation is issued, not even on request; during a
    /// manual 'ics off' none starts from a tick.
    let i3 (settings: Settings) (events: TraceEvent array) : Violation list =
        holdViolations settings events (Model.states settings events)
        |> List.filter (fun found -> found.Invariant = "I3")

    // ---- I4 -----------------------------------------------------------------------------------

    /// I4: an ok answer to shutdown-prepare or shutdown-confirm always follows a successful read
    /// that shows ICS off, with no ICS change in between.
    let i4 (settings: Settings) (events: TraceEvent array) : Violation list =
        let found = ResizeArray<Violation>()

        for index in 0 .. events.Length - 1 do
            let event = events.[index]

            match event.Body with
            | RequestEnd(engine, number, _, _, request, Some answer) when
                answer.Ok && (request = ShutdownPrepare || request = ShutdownConfirm)
                ->
                let scope = InRequest(engine, number)
                let mutable position = index - 1
                let mutable last: PortCall option = None

                while last.IsNone && position >= 0 && events.[position].Scope = scope do
                    match events.[position].Body with
                    | Port call when List.contains call.Name PortNames.icsOperations -> last <- Some call
                    | _ -> ()

                    position <- position - 1

                let name = Protocol.commandName request

                match last with
                | None -> found.Add(violation "I4" event (sprintf "%s answered ok without reading ICS" name))
                | Some call when call.Name <> PortNames.ReadIcs ->
                    found.Add(
                        violation
                            "I4"
                            event
                            (sprintf "%s answered ok and the last ICS operation before it is %s, not a read" name call.Name)
                    )
                | Some call ->
                    match usableRead settings call with
                    | Some state when not (IcsState.isOn state) -> ()
                    | Some state ->
                        found.Add(
                            violation
                                "I4"
                                event
                                (sprintf "%s answered ok after a read that shows ICS on (%s)" name (IcsState.describe state))
                        )
                    | None ->
                        found.Add(
                            violation "I4" event (sprintf "%s answered ok after a read that did not succeed (%s)" name call.Outcome)
                        )
            | _ -> ()

        List.ofSeq found

    // ---- I5 -----------------------------------------------------------------------------------

    type private Wanted =
        | Yes
        | No
        | CannotTell

    let private switchOffGoals: string list = [ "Disable"; "Revoke"; "Release"; "Repair"; "Enforce" ]

    /// Every non-empty set of switch-off goals, smallest first.
    let private goalSets: Set<string> list =
        let rec subsets (items: string list) : string list list =
            match items with
            | [] -> [ [] ]
            | head :: tail ->
                let rest = subsets tail
                rest @ (rest |> List.map (fun subset -> head :: subset))

        subsets switchOffGoals
        |> List.filter (fun subset -> not (List.isEmpty subset))
        |> List.map Set.ofList
        |> List.sortBy Set.count

    /// The goals section 6 could give to a switch-off that a tick decides in this situation. The
    /// trace does not carry the goal, and several rules can ask for the same switch-off: when no
    /// rule explains it, any goal is possible.
    let private possibleGoals (settings: Settings) (state: ModelState) (event: TraceEvent) : Set<string> =
        let truth = event.Truth
        let now = event.Uptime
        let wifiPublic = List.contains settings.WifiAdapter truth.IcsPublic

        let explained =
            [ if
                  wifiPublic
                  && truth.WifiAdapter = Up
                  && truth.Ssid <> ""
                  && truth.Ssid <> settings.HomeSsid
              then
                  yield "Revoke"
              if Model.suspended settings state now || Model.uncertainHold settings state now then
                  yield "Enforce"
              if state.RepairOpen then
                  yield "Repair"
              if wifiPublic && truth.UsbState = Up then
                  yield "Release"
              if truth.PrivateState <> Up then
                  yield "Disable" ]

        if List.isEmpty explained then Set.ofList switchOffGoals else Set.ofList explained

    /// Whether the tick that ends here saw the wanted state of 6.5: in sync, ICS off with the
    /// private side down, or ICS off during a suspension. Judged on what the engine last read of
    /// ICS and on the adapters as they were at the start of the tick.
    let private wantedState
        (settings: Settings)
        (state: ModelState)
        (lastIcs: IcsState option option)
        (tickTruth: Truth option)
        : Wanted =
        if Model.inactive state then
            CannotTell
        else
            match lastIcs, tickTruth with
            | Some(Some ics), Some truth ->
                let now = state.TickStartedAt
                let isOn = IcsState.isOn ics

                let uplink =
                    if truth.UsbState = Up then settings.UsbAdapter
                    elif truth.WifiAdapter = Up && truth.Ssid = settings.HomeSsid then settings.WifiAdapter
                    else ""

                let withoutSuspension =
                    if truth.PrivateState = Up then
                        uplink <> "" && IcsState.isExactly uplink settings.PrivateAdapter ics
                    else
                        not isOn

                if Model.suspended settings state now then
                    (if isOn then No else Yes)
                elif Model.uncertainHold settings state now then
                    // Suspended or not is an open case: say something only when both agree.
                    (if withoutSuspension = (not isOn) then (if isOn then No else Yes) else CannotTell)
                elif withoutSuspension then
                    Yes
                else
                    No
            | _ -> CannotTell

    /// I5: no source gets more than MaxAttempts activations decided by the engine within
    /// AttemptWindowSeconds, counting from the last time the wanted state lasted for
    /// SettleClearSeconds; and after switch-offs with one goal the private adapter is not
    /// restarted more than MaxAttempts times in the window. Counted per engine: a restarted
    /// service has no memory of the attempts of the previous one.
    let private i5With (settings: Settings) (events: TraceEvent array) (states: ModelState array) : Violation list =
        let found = ResizeArray<Violation>()
        let window = settings.AttemptWindowSeconds
        let mutable lastIcs: IcsState option option = None
        let mutable wantedSince: float option = None
        let mutable activations: Map<string, float list> = Map.empty
        let mutable restarts: (float * Set<string>) list = []
        let mutable tickTruth: Truth option = None
        let mutable tickChanged = false
        let mutable switchedOff: Set<string> option = None

        for index in 0 .. events.Length - 1 do
            let event = events.[index]
            let state = states.[index]
            let inTick = Scope.isTick event.Scope

            match event.Body with
            | EngineStarting _
            | Rebooted ->
                lastIcs <- None
                wantedSince <- None
                activations <- Map.empty
                restarts <- []
                switchedOff <- None
            | TickStart _ ->
                tickTruth <- Some event.Truth
                tickChanged <- false
                switchedOff <- None
            | Port call when call.Name = PortNames.ReadIcs -> lastIcs <- Some(usableRead settings call)
            | Port call when call.Name = PortNames.EnableIcsRaw && inTick ->
                tickChanged <- true
                switchedOff <- None
                let source = firstArgument call
                let now = event.Uptime

                let recent =
                    activations
                    |> Map.tryFind source
                    |> Option.defaultValue []
                    |> List.filter (fun at -> now - at < window)

                if recent.Length >= settings.MaxAttempts then
                    found.Add(
                        violation
                            "I5"
                            event
                            (sprintf
                                "activation number %d of %s within %g s (earlier ones at t=%s) and the wanted state never lasted %g s in between"
                                (recent.Length + 1)
                                source
                                window
                                (String.Join(", ", recent |> List.rev |> List.map (sprintf "%.0f")))
                                settings.SettleClearSeconds)
                    )

                activations <- activations.Add(source, now :: recent)
            | Port call when call.Name = PortNames.DisableIcsRaw && inTick ->
                tickChanged <- true
                switchedOff <- Some(possibleGoals settings state event)
            | Port call when
                call.Name = PortNames.RestartAdapter
                && inTick
                && firstArgument call = settings.PrivateAdapter
                ->
                match switchedOff with
                | None -> ()
                | Some goals ->
                    switchedOff <- None
                    let now = event.Uptime
                    restarts <- (now, goals) :: (restarts |> List.filter (fun (at, _) -> now - at < window))

                    // The goal of each switch-off is not in the trace. If the engine keeps the limit
                    // for every goal, then for any set of goals the restarts that can only belong to
                    // that set are at most MaxAttempts for each goal in it.
                    let broken =
                        goalSets
                        |> List.tryFind (fun candidates ->
                            Set.isSubset goals candidates
                            && (restarts
                                |> List.filter (fun (_, possible) -> Set.isSubset possible candidates)
                                |> List.length) > settings.MaxAttempts * candidates.Count)

                    match broken with
                    | Some candidates ->
                        found.Add(
                            violation
                                "I5"
                                event
                                (sprintf
                                    "%s restarted %d times within %g s after switch-offs that can only have the goal(s) %s (limit %d each)"
                                    settings.PrivateAdapter
                                    (restarts
                                     |> List.filter (fun (_, possible) -> Set.isSubset possible candidates)
                                     |> List.length)
                                    window
                                    (String.Join("/", candidates))
                                    settings.MaxAttempts)
                        )
                    | None -> ()
            | TickEnd _ ->
                let now = state.TickStartedAt

                // A tick that changed ICS did not find the wanted state: whatever lasted until
                // then is over, and the state the change left counts from this tick at the earliest.
                if tickChanged then
                    wantedSince <- None

                match wantedState settings state lastIcs tickTruth with
                | Yes ->
                    (match wantedSince with
                     | None -> wantedSince <- Some now
                     | Some since when now - since >= settings.SettleClearSeconds ->
                         // A lasting success: the counts may be forgotten here.
                         activations <- Map.empty
                         restarts <- []
                     | Some _ -> ())
                | No -> wantedSince <- None
                | CannotTell -> ()
            | _ -> ()

        List.ofSeq found

    // ---- I6 -----------------------------------------------------------------------------------

    /// I6: a failed ICS read is never followed by a change decided on that read: between a read
    /// that did not succeed and the next one that does, the engine changes nothing; and it never
    /// changes ICS before having read it. The activation of 'ics-on' is exempt: it is an explicit
    /// request, not a decision taken on a read.
    let i6 (settings: Settings) (events: TraceEvent array) : Violation list =
        let found = ResizeArray<Violation>()
        let mutable lastRead: (TraceEvent * bool) option = None
        let mutable request: Request option = None

        for event in events do
            match event.Body with
            | EngineStarting _
            | Rebooted -> lastRead <- None
            | RequestStart(_, _, _, _, body) -> request <- Some body
            | RequestEnd _ -> request <- None
            | Port call when call.Name = PortNames.ReadIcs -> lastRead <- Some(event, (usableRead settings call).IsSome)
            | Port call when call.Name = PortNames.EnableIcsRaw || call.Name = PortNames.DisableIcsRaw ->
                let onRequest =
                    match event.Scope, request with
                    | InRequest _, Some IcsOn -> true
                    | _ -> false

                if not onRequest then
                    match lastRead with
                    | Some(read, false) ->
                        found.Add(
                            violation
                                "I6"
                                event
                                (sprintf "%s follows the ICS read at #%d that did not succeed" (Trace.callText call) read.Seq)
                        )
                    | None ->
                        found.Add(violation "I6" event (sprintf "%s before this engine ever read ICS" (Trace.callText call)))
                    | Some(_, true) -> ()
            | _ -> ()

        List.ofSeq found

    // ---- I7 -----------------------------------------------------------------------------------

    /// I7: no activation with the Wi-Fi as source while the observed SSID is not the home one.
    /// Checked on the world (at that instant the Wi-Fi is Up on the home SSID) and on what the
    /// engine saw (its last SSID observation in the same tick or request is the home SSID).
    let i7 (settings: Settings) (events: TraceEvent array) : Violation list =
        let found = ResizeArray<Violation>()

        for index in 0 .. events.Length - 1 do
            let event = events.[index]

            match event.Body with
            | Port call when call.Name = PortNames.EnableIcsRaw && firstArgument call = settings.WifiAdapter ->
                let truth = event.Truth

                if truth.WifiAdapter <> Up || truth.Ssid <> settings.HomeSsid then
                    found.Add(
                        violation
                            "I7"
                            event
                            (sprintf
                                "ICS enabled on %s while it is %s on SSID '%s'"
                                settings.WifiAdapter
                                (AdapterState.text truth.WifiAdapter)
                                truth.Ssid)
                    )

                let mutable position = index - 1
                let mutable observed: string option = None

                while observed.IsNone && position >= 0 && events.[position].Scope = event.Scope do
                    match events.[position].Body with
                    | Port earlier when earlier.Name = PortNames.WlanSsid ->
                        observed <-
                            Some(
                                match earlier.Value with
                                | Text ssid -> ssid
                                | _ -> "(not readable)"
                            )
                    | _ -> ()

                    position <- position - 1

                match observed with
                | Some ssid when ssid = settings.HomeSsid -> ()
                | Some ssid ->
                    found.Add(
                        violation
                            "I7"
                            event
                            (sprintf "ICS enabled on %s after observing SSID '%s'" settings.WifiAdapter ssid)
                    )
                | None ->
                    found.Add(
                        violation
                            "I7"
                            event
                            (sprintf
                                "ICS enabled on %s without observing its SSID in the same tick or request"
                                settings.WifiAdapter)
                    )
            | _ -> ()

        List.ofSeq found

    // ---- I8 -----------------------------------------------------------------------------------

    /// I8: while passive, paused, starting with unreadable markers, and after the notice that
    /// Windows is shutting down, no Wi-Fi or ICS action starts from a tick. Marker bookkeeping is
    /// not such an action (9.5 asks for it at every tick).
    let private i8With (settings: Settings) (events: TraceEvent array) (states: ModelState array) : Violation list =
        let found = ResizeArray<Violation>()
        let mutable legacySince: float option = None
        let mutable legacyCheckBroken = false

        for index in 0 .. events.Length - 1 do
            let event = events.[index]
            let state = states.[index]

            if not event.Truth.LegacyActive then
                legacySince <- None
            elif legacySince.IsNone then
                legacySince <- Some event.Uptime
                legacyCheckBroken <- false

            match event.Body with
            | Port call when call.Name = PortNames.LegacyControllerActive && call.Result <> Returned ->
                legacyCheckBroken <- true
            // Giving the cable its automatic metric back is the one thing an engine does when it
            // stops acting (DESIGN.md, section 6.8).
            | Port call when
                call.Name = PortNames.SetInterfaceMetric
                && call.Args = [ settings.UsbAdapter; InterfaceMetric.text AutomaticMetric ]
                ->
                ()
            | Port call when call.Kind = SystemAction && Scope.isTick event.Scope ->
                let reasons =
                    [ if state.Passive then
                          yield "the engine saw the PowerShell controller active (passive)"
                      if state.Paused then
                          yield "the service is paused"
                      if not state.Unread.IsEmpty then
                          yield sprintf "marker(s) %s are not readable yet (starting)" (String.Join(", ", state.Unread))
                      if state.ShutdownNotified then
                          yield "Windows is shutting down" ]

                for reason in reasons do
                    found.Add(violation "I8" event (sprintf "%s from a tick while %s" (Trace.callText call) reason))

                if List.isEmpty reasons then
                    match legacySince with
                    | Some since when
                        not legacyCheckBroken
                        && event.Uptime - since >= settings.LegacyCheckIntervalSeconds
                        ->
                        found.Add(
                            violation
                                "I8"
                                event
                                (sprintf
                                    "%s from a tick although the PowerShell controller has been active for %.0f s (the check is due every %g s)"
                                    (Trace.callText call)
                                    (event.Uptime - since)
                                    settings.LegacyCheckIntervalSeconds)
                        )
                    | _ -> ()
            | _ -> ()

        List.ofSeq found

    // ---- the probes, as the trace shows them (DESIGN.md, section 6.8) ---------------------------

    /// The outcomes of the probes of one connection in this event, when it is a round of probes.
    let private probeOutcomes (name: string) (event: TraceEvent) : ProbeOutcome list =
        match event.Body with
        | Port call when call.Name = PortNames.Probe ->
            match call.Value with
            | Probes outcomes -> outcomes |> List.filter (fun (probed, _) -> probed = name) |> List.map snd
            | _ -> []
        | _ -> []

    /// For every event, whether an engine that knows nothing of the probes before it begins
    /// there: one that starts, one that is paused (also when no tick sees the pause), or one
    /// that becomes active again after a pause or the passive state.
    let private forgetsProbes (events: TraceEvent array) (states: ModelState array) : bool array =
        events
        |> Array.mapi (fun index event ->
            match event.Body with
            | EngineStarting _
            | Rebooted -> true
            | RequestEnd(_, _, _, _, Pause, Some answer) when answer.Ok -> true
            | _ -> index > 0 && Model.activeSince states.[index] <> Model.activeSince states.[index - 1])

    /// For every event, whether the probes before it make the verdict of the cable Failing.
    /// The rule is the one of the engine (ProbeRules.judge): the outcomes in a row are those of
    /// the probes that were sent, across the drops of the link.
    let private cableFailing (settings: Settings) (events: TraceEvent array) (states: ModelState array) : bool array =
        let forgets = forgetsProbes events states
        let mutable verdict = NoVerdict
        let mutable run = 0

        events
        |> Array.mapi (fun index event ->
            let before = verdict = Failing

            if forgets.[index] then
                verdict <- NoVerdict
                run <- 0

            for outcome in probeOutcomes settings.UsbAdapter event do
                let next, count = ProbeRules.judge settings (verdict, run) outcome
                verdict <- next
                run <- count

            before)

    /// For every event, whether the probes before it make the verdict of the Wi-Fi Passing. The
    /// verdict is forgotten whenever the Wi-Fi is not on the home network, and whenever the
    /// verdict of the cable is not Failing (section 6.8).
    let private wifiPassing
        (settings: Settings)
        (events: TraceEvent array)
        (states: ModelState array)
        (failing: bool array)
        : bool array =
        let forgets = forgetsProbes events states
        let mutable verdict = NoVerdict
        let mutable run = 0

        events
        |> Array.mapi (fun index event ->
            if forgets.[index] || event.Truth.Ssid <> settings.HomeSsid || not failing.[index] then
                verdict <- NoVerdict
                run <- 0

            let before = verdict = Passing

            for outcome in probeOutcomes settings.WifiAdapter event do
                let next, count = ProbeRules.judge settings (verdict, run) outcome
                verdict <- next
                run <- count

            before)

    /// What the engine last read as the state of a connection in the same call into it.
    let private lastSeenState (name: string) (events: TraceEvent array) (index: int) : AdapterState option =
        let scope = events.[index].Scope
        let mutable found = None
        let mutable at = index - 1

        while found.IsNone && at >= 0 && events.[at].Scope = scope do
            match events.[at].Body with
            | Port call when call.Name = PortNames.AdapterState && firstArgument call = name ->
                match call.Value with
                | Adapter state -> found <- Some state
                | _ -> ()
            | _ -> ()

            at <- at - 1

        found

    // ---- I12 ----------------------------------------------------------------------------------

    /// I12: with the probe off no probe is sent and no metric is read or changed.
    let i12 (settings: Settings) (events: TraceEvent array) : Violation list =
        if settings.ProbeEnabled then
            []
        else
            [ for event in events do
                  match event.Body with
                  | Port call when
                      call.Name = PortNames.Probe
                      || call.Name = PortNames.ShareIPv4Subnet
                      || call.Name = PortNames.ReadInterfaceMetric
                      || call.Name = PortNames.SetInterfaceMetric
                      ->
                      yield violation "I12" event (sprintf "%s although the probe is off" (Trace.callText call))
                  | _ -> () ]

    // ---- I13 ----------------------------------------------------------------------------------

    /// I13: the cable is demoted only in a tick in which its link is Up, its verdict is Failing
    /// and the Wi-Fi is on the home network with the verdict Passing.
    let i13 (settings: Settings) (events: TraceEvent array) : Violation list =
        let states = Model.states settings events
        let failing = cableFailing settings events states
        let passing = wifiPassing settings events states failing
        let found = ResizeArray<Violation>()

        for index in 0 .. events.Length - 1 do
            let event = events.[index]

            match event.Body with
            | Port call when
                call.Name = PortNames.SetInterfaceMetric
                && call.Args <> [ settings.UsbAdapter; InterfaceMetric.text AutomaticMetric ]
                ->
                let complain (message: string) =
                    found.Add(violation "I13" event (sprintf "%s %s" (Trace.callText call) message))

                if firstArgument call <> settings.UsbAdapter then
                    complain "changes the metric of a connection that is not the cable"

                if not (Scope.isTick event.Scope) then
                    complain "outside a tick"

                if lastSeenState settings.UsbAdapter events index <> Some Up then
                    complain "in a call in which the engine did not see the link of the cable Up"

                if not failing.[index] then
                    complain "although the probes do not make the cable Failing"

                if not passing.[index] then
                    complain "although the probes do not make the Wi-Fi Passing on the home network"
            | _ -> ()

        List.ofSeq found

    // ---- I14 ----------------------------------------------------------------------------------

    /// I14: no activation decided by the engine has the Wi-Fi as its source while the link of
    /// the cable is Up, unless the cable is demoted.
    let i14 (settings: Settings) (events: TraceEvent array) : Violation list =
        [ for index in 0 .. events.Length - 1 do
              let event = events.[index]

              match event.Body with
              | Port call when
                  call.Name = PortNames.EnableIcsRaw
                  && Scope.isTick event.Scope
                  && firstArgument call = settings.WifiAdapter
                  && lastSeenState settings.UsbAdapter events index = Some Up
                  && event.Truth.UsbMetric <> ManualMetric settings.DemotedMetric
                  ->
                  yield
                      violation
                          "I14"
                          event
                          (sprintf
                              "ICS enabled on %s in a tick that saw the link of the cable Up, and the cable is not demoted"
                              settings.WifiAdapter)
              | _ -> () ]

    // ---- I9 -----------------------------------------------------------------------------------

    /// I9: no activation decided by the engine has the Wi-Fi as source if the cable was seen
    /// good in the last UplinkSwitchDelaySeconds, or if the engine has been active for less than
    /// that. Good: the link Up and, with the probe on, a verdict that is not Failing (6.8).
    let private i9With (settings: Settings) (events: TraceEvent array) (states: ModelState array) : Violation list =
        let found = ResizeArray<Violation>()
        let failing = cableFailing settings events states
        let delay = settings.UplinkSwitchDelaySeconds
        let mutable lastUp: float option = None

        for index in 0 .. events.Length - 1 do
            let event = events.[index]
            let state = states.[index]
            let inTick = Scope.isTick event.Scope

            match event.Body with
            | EngineStarting _
            | Rebooted -> lastUp <- None
            | Port call when
                call.Name = PortNames.AdapterState
                && inTick
                && firstArgument call = settings.UsbAdapter
                && call.Value = Adapter Up
                && not failing.[index]
                ->
                lastUp <- Some state.TickStartedAt
            | Port call when call.Name = PortNames.EnableIcsRaw && inTick && firstArgument call = settings.WifiAdapter ->
                let now = state.TickStartedAt

                match lastUp with
                | Some seen when now - seen < delay ->
                    found.Add(
                        violation
                            "I9"
                            event
                            (sprintf
                                "ICS enabled on %s only %.0f s after the cable was last seen good (needs %g s)"
                                settings.WifiAdapter
                                (now - seen)
                                delay)
                    )
                | _ -> ()

                let since = Model.activeSince state

                if now - since < delay then
                    found.Add(
                        violation
                            "I9"
                            event
                            (sprintf
                                "ICS enabled on %s when the engine had been active for only %.0f s (needs %g s)"
                                settings.WifiAdapter
                                (now - since)
                                delay)
                    )
            | _ -> ()

        List.ofSeq found

    // ---- I10 ----------------------------------------------------------------------------------

    /// I10: while the observed SSID is foreign and ICS can be read and switched off, the Wi-Fi
    /// does not stay public side longer than the spacing of 6.5. Tick by tick: when the Wi-Fi is
    /// the true public side on a foreign SSID, and the spacing after the previous change has
    /// passed, the tick must issue a change that takes the Wi-Fi off the public side. A tick is
    /// excused when a port failed in it or when the read cannot tell the role of the Wi-Fi; the
    /// engine is given IcsReadIntervalSeconds to notice a public side that someone else made.
    let private i10With (settings: Settings) (events: TraceEvent array) (states: ModelState array) : Violation list =
        let found = ResizeArray<Violation>()
        let wifi = settings.WifiAdapter
        let privateName = settings.PrivateAdapter
        let mutable publicSince: float option = None
        let mutable publicSinceAtTick: float option = None
        let mutable lastChange: (float * bool) option = None
        let mutable changeBeforeTick: (float * bool) option = None
        let mutable awaiting: (float * Scope * PortCall) option = None
        let mutable foreignSince: float option = None
        let mutable tickForeign = false
        let mutable tickExcused = false
        let mutable tickRelief = false
        let mutable tickAt = 0.0

        for index in 0 .. events.Length - 1 do
            let event = events.[index]
            let inTick = Scope.isTick event.Scope

            if not (List.contains wifi event.Truth.IcsPublic) then
                publicSince <- None
            elif publicSince.IsNone then
                publicSince <- Some event.Uptime

            match event.Body with
            | EngineStarting _
            | Rebooted ->
                lastChange <- None
                awaiting <- None
                foreignSince <- None
            | TickStart _ ->
                let truth = event.Truth

                tickForeign <-
                    List.contains wifi truth.IcsPublic
                    && truth.WifiAdapter = Up
                    && truth.Ssid <> ""
                    && truth.Ssid <> settings.HomeSsid
                    && not (List.contains wifi truth.NotListed)
                    && not (List.contains privateName truth.NotListed)

                tickExcused <- false
                tickRelief <- false
                tickAt <- event.Uptime
                changeBeforeTick <- lastChange
                publicSinceAtTick <- publicSince
            | Port call ->
                if inTick && call.Result <> Returned then
                    tickExcused <- true

                if call.Name = PortNames.ReadIcs then
                    match usableRead settings call with
                    | Some state when List.contains wifi state.Listed -> ()
                    | _ ->
                        if inTick then
                            tickExcused <- true

                    match awaiting with
                    | Some(at, scope, change) when scope = event.Scope ->
                        let verified =
                            match usableRead settings call, change.Args with
                            | Some state, publicName :: privateSide :: _ when change.Name = PortNames.EnableIcsRaw ->
                                IcsState.isExactly publicName privateSide state
                            | Some state, _ when change.Name = PortNames.DisableIcsRaw -> not (IcsState.isOn state)
                            | _ -> false

                        lastChange <- Some(at, verified && change.Succeeded)
                        awaiting <- None
                    | _ -> ()
                elif call.Name = PortNames.EnableIcsRaw || call.Name = PortNames.DisableIcsRaw then
                    lastChange <- Some(event.Uptime, false)
                    awaiting <- Some(event.Uptime, event.Scope, call)

                    if inTick && (call.Name = PortNames.DisableIcsRaw || firstArgument call <> wifi) then
                        tickRelief <- true
            | TickEnd(_, _, error) ->
                let state = states.[index]

                if tickForeign && not (Model.inactive state) then
                    let start = defaultArg foreignSince tickAt
                    foreignSince <- Some start

                    let afterChange =
                        match changeBeforeTick with
                        | Some(at, true) -> at + settings.ActionSpacingSeconds
                        | Some(at, false) -> at + settings.FailureSpacingSeconds
                        | None -> Double.NegativeInfinity

                    let afterNotice =
                        match publicSinceAtTick with
                        | Some since -> since + settings.IcsReadIntervalSeconds
                        | None -> Double.NegativeInfinity

                    let due = max start (max afterChange afterNotice)

                    if tickAt >= due && not tickRelief && not tickExcused && error.IsNone then
                        found.Add(
                            violation
                                "I10"
                                event
                                (sprintf
                                    "%s is the public side on the foreign SSID '%s' (for %.0f s of ticks) and this tick, due since t=%.0f, did not take it off"
                                    wifi
                                    event.Truth.Ssid
                                    (tickAt - start)
                                    due)
                        )
                else
                    foreignSince <- None
            | _ -> ()

        List.ofSeq found

    // ---- I11 ----------------------------------------------------------------------------------

    /// I11: no DisableWifiDevice until the cable has been good for WifiOffDelaySeconds without a
    /// break, as the ticks saw it, counted at the earliest from the start of the engine or from
    /// its last return to activity. Good: the link Up and, with the probe on, a verdict that is
    /// not Failing (section 6.8).
    let private i11With (settings: Settings) (events: TraceEvent array) (states: ModelState array) : Violation list =
        let found = ResizeArray<Violation>()
        let failing = cableFailing settings events states
        let mutable upSince: float option = None
        let mutable seen = false

        for index in 0 .. events.Length - 1 do
            let event = events.[index]
            let state = states.[index]
            let inTick = Scope.isTick event.Scope

            match event.Body with
            | EngineStarting _
            | Rebooted -> upSince <- None
            | TickStart _ -> seen <- false
            | Port call when
                call.Name = PortNames.AdapterState
                && inTick
                && firstArgument call = settings.UsbAdapter
                && call.Result = Returned
                ->
                seen <- true

                if call.Value <> Adapter Up || failing.[index] then upSince <- None
                elif upSince.IsNone then upSince <- Some state.TickStartedAt
            | TickEnd _ ->
                // A tick that did not look at the cable because the engine was not acting breaks
                // the count: the engine starts again when it returns to activity.
                if not seen && Model.inactive state then
                    upSince <- None
            | Port call when call.Name = PortNames.DisableWifiDevice && inTick ->
                let now = state.TickStartedAt

                match upSince with
                | Some since when now - since >= settings.WifiOffDelaySeconds -> ()
                | Some since ->
                    found.Add(
                        violation
                            "I11"
                            event
                            (sprintf
                                "DisableWifiDevice when the ticks had seen the cable good for only %.0f s (needs %g s)"
                                (now - since)
                                settings.WifiOffDelaySeconds)
                    )
                | None ->
                    found.Add(violation "I11" event "DisableWifiDevice when the ticks do not see the cable good")
            | _ -> ()

        List.ofSeq found

    // ---- extra checks, not numbered in DESIGN.md -----------------------------------------------

    /// The constructor, Tick, Handle, SessionClosed and SystemShutdown never throw.
    let engineNeverThrows (_: Settings) (events: TraceEvent array) : Violation list =
        let found = ResizeArray<Violation>()

        for event in events do
            match event.Body with
            | EngineStartFailed(_, message) -> found.Add(violation "throws" event message)
            | TickEnd(_, _, Some message) -> found.Add(violation "throws" event message)
            | RequestEnd(_, _, _, _, request, None) ->
                found.Add(violation "throws" event (sprintf "Handle(%s) threw" (Protocol.commandName request)))
            | SessionClosedEnd(_, _, Some message) -> found.Add(violation "throws" event message)
            | SystemShutdownEnd(_, Some message) -> found.Add(violation "throws" event message)
            | _ -> ()

        List.ofSeq found

    /// Section 7: a request reserved to an elevated administrator or LocalSystem, sent by anyone
    /// else, is answered 'unauthorized' and changes nothing.
    let authorization (_: Settings) (events: TraceEvent array) : Violation list =
        let found = ResizeArray<Violation>()

        for index in 0 .. events.Length - 1 do
            let event = events.[index]

            match event.Body with
            | RequestEnd(engine, number, _, identity, request, response) when
                Protocol.requiresAdmin request
                && not (identity.IsElevatedAdmin || identity.IsSystem)
                ->
                let name = Protocol.commandName request

                match response with
                | Some answer when not answer.Ok && answer.Code = ResponseCode.Unauthorized -> ()
                | Some answer ->
                    found.Add(
                        violation
                            "authorization"
                            event
                            (sprintf "%s from a non-elevated user answered %s instead of unauthorized" name answer.Code)
                    )
                | None -> ()

                let scope = InRequest(engine, number)
                let mutable position = index - 1

                while position >= 0 && events.[position].Scope = scope do
                    if Trace.isMutation events.[position] then
                        found.Add(
                            violation
                                "authorization"
                                events.[position]
                                (sprintf "%s from a non-elevated user changed something" name)
                        )

                    position <- position - 1
            | _ -> ()

        List.ofSeq found

    /// Section 8.1: shutdown-confirm answers ok only on a connection that sent shutdown-prepare
    /// and has neither cancelled nor been closed since.
    let private confirmNeedsPrepareWith (settings: Settings) (events: TraceEvent array) (states: ModelState array) : Violation list =
        let found = ResizeArray<Violation>()

        for index in 0 .. events.Length - 1 do
            let event = events.[index]

            match event.Body with
            | RequestEnd(_, _, session, _, ShutdownConfirm, Some answer) when answer.Ok ->
                if not (states.[index].SessionHolds.Contains session) then
                    found.Add(
                        violation
                            "protocol"
                            event
                            (sprintf "shutdown-confirm answered ok on connection %d, which holds no shutdown-prepare" session)
                    )
            | _ -> ()

        List.ofSeq found

    /// I5: at most MaxAttempts activations per source, and at most MaxAttempts restarts of the
    /// private adapter per switch-off goal, within AttemptWindowSeconds and since the last
    /// lasting success.
    let i5 (settings: Settings) (events: TraceEvent array) : Violation list =
        i5With settings events (Model.states settings events)

    /// I8: no Wi-Fi or ICS action from a tick while passive, paused, starting, or after the
    /// notice that Windows is shutting down.
    let i8 (settings: Settings) (events: TraceEvent array) : Violation list =
        i8With settings events (Model.states settings events)

    /// I9: no activation on the Wi-Fi decided by the engine within UplinkSwitchDelaySeconds of
    /// the cable being seen Up, or of the engine becoming active.
    let i9 (settings: Settings) (events: TraceEvent array) : Violation list =
        i9With settings events (Model.states settings events)

    /// I10: a Wi-Fi on a foreign SSID does not stay public side longer than the spacing.
    let i10 (settings: Settings) (events: TraceEvent array) : Violation list =
        i10With settings events (Model.states settings events)

    /// I11: no DisableWifiDevice before the cable has been Up for WifiOffDelaySeconds in a row.
    let i11 (settings: Settings) (events: TraceEvent array) : Violation list =
        i11With settings events (Model.states settings events)

    /// Section 8.1: shutdown-confirm answers ok only after a shutdown-prepare on the same connection.
    let confirmNeedsPrepare (settings: Settings) (events: TraceEvent array) : Violation list =
        confirmNeedsPrepareWith settings events (Model.states settings events)

    /// Every check with its name, in the order of section 14.
    let checks: (string * (Settings -> TraceEvent array -> Violation list)) list =
        [ "I1", i1
          "I2", i2
          "I3", i3
          "I4", i4
          "I5", i5
          "I6", i6
          "I7", i7
          "I8", i8
          "I9", i9
          "I10", i10
          "I11", i11
          "I12", i12
          "I13", i13
          "I14", i14
          "throws", engineNeverThrows
          "authorization", authorization
          "protocol", confirmNeedsPrepare ]

    /// Every violation of every check, in the order of the trace. The model of the specification
    /// is computed once for all of them.
    let all (settings: Settings) (events: TraceEvent array) : Violation list =
        let states = Model.states settings events

        [ yield! i1 settings events
          yield! holdViolations settings events states
          yield! i4 settings events
          yield! i5With settings events states
          yield! i6 settings events
          yield! i7 settings events
          yield! i8With settings events states
          yield! i9With settings events states
          yield! i10With settings events states
          yield! i11With settings events states
          yield! engineNeverThrows settings events
          yield! authorization settings events
          yield! confirmNeedsPrepareWith settings events states ]
        |> List.sortBy (fun found -> found.Seq)

    /// The violations as text, each followed by the events that led to it.
    let explain (events: TraceEvent array) (violations: Violation list) : string =
        let lines = ResizeArray<string>()

        for found in violations |> List.truncate 5 do
            lines.Add(Violation.text found)
            let first = max 0 (found.Seq - 40)

            for index in first .. min (events.Length - 1) found.Seq do
                match events.[index].Body with
                | TickStart _
                | TickEnd(_, _, None) -> ()
                | _ -> lines.Add("    " + Trace.describe events.[index])

        if violations.Length > 5 then
            lines.Add(sprintf "... and %d more violation(s)" (violations.Length - 5))

        String.Join(Environment.NewLine, lines)
