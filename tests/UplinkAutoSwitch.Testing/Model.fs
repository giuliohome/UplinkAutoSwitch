namespace UplinkAutoSwitch.Testing

open System
open System.Globalization
open UplinkAutoSwitch

/// What DESIGN.md says must be true about the service at one point of a trace. It is computed
/// from the requests and answers the driver recorded, from what the engine read through its
/// ports, and from the virtual clock: never from the engine's own state.
///
/// Where the specification leaves a case open, the model takes the reading that asks less of
/// the engine, so that a checker built on it does not report what the specification allows.
type ModelState =
    { /// Number of the engine that is running; 0 before the first start and after a reboot.
      Engine: int
      EngineStartedAt: float
      /// Connections that sent shutdown-prepare and neither cancelled nor closed (8.1, 1-2).
      SessionHolds: Set<int>
      /// Uptime of the confirmed shutdown that still counts (8.1, 3-5); its expiry is computed
      /// from this and ConfirmedHoldSeconds.
      ConfirmedAt: float option
      /// Connections that confirmed and did not cancel since.
      Confirmers: Set<int>
      /// The confirmation was found in the marker when the engine started.
      Inherited: bool
      /// A confirmation that the specification may or may not still count (a case it leaves
      /// open): nothing is concluded from it in either direction.
      UncertainConfirmedAt: float option
      /// 'ics off' is in force (9.2).
      ManualOff: bool
      /// 'pause' is in force (9.3).
      Paused: bool
      /// Markers the engine could not read yet since it started (9.5): mode 'starting'.
      Unread: Set<string>
      /// The engine's last look at the PowerShell controller found it active (10).
      Passive: bool
      /// Windows told the engine that it is shutting down (9.4).
      ShutdownNotified: bool
      /// The boot repair of this engine may still be open (6.6).
      RepairOpen: bool
      /// Since when the engine has been acting without a break (start, or return to activity).
      ActiveSince: float
      /// The last tick found the engine inactive (passive, paused, starting, shutting down).
      WasInactive: bool
      RequestStartedAt: float
      TickStartedAt: float
      BootHandledSeen: bool
      BootPendingSeen: bool }

module Model =
    let initial: ModelState =
        { Engine = 0
          EngineStartedAt = 0.0
          SessionHolds = Set.empty
          ConfirmedAt = None
          Confirmers = Set.empty
          Inherited = false
          UncertainConfirmedAt = None
          ManualOff = false
          Paused = false
          Unread = Set.empty
          Passive = false
          ShutdownNotified = false
          RepairOpen = false
          ActiveSince = 0.0
          WasInactive = false
          RequestStartedAt = 0.0
          TickStartedAt = 0.0
          BootHandledSeen = false
          BootPendingSeen = false }

    /// Markers for which "not readable" is not "not set" (9.5).
    let stickyMarkers: Set<string> =
        Set.ofList [ MarkerNames.ManualOff; MarkerNames.Paused; MarkerNames.ShutdownConfirmedAt ]

    let private isAdmin (identity: ClientIdentity) : bool =
        identity.IsElevatedAdmin || identity.IsSystem

    /// A confirmed shutdown still protects ICS at this instant.
    let confirmedHoldActive (settings: Settings) (state: ModelState) (now: float) : bool =
        match state.ConfirmedAt with
        | Some at -> now - at < settings.ConfirmedHoldSeconds
        | None -> false

    /// A shutdown hold is in force: an open connection that prepared, or a confirmation.
    let shutdownHoldActive (settings: Settings) (state: ModelState) (now: float) : bool =
        not state.SessionHolds.IsEmpty || confirmedHoldActive settings state now

    /// ICS must stay off: a shutdown hold or a manual 'ics off' (6.3, rule 2).
    let suspended (settings: Settings) (state: ModelState) (now: float) : bool =
        shutdownHoldActive settings state now || state.ManualOff

    /// A confirmation that may or may not count is within its time.
    let uncertainHold (settings: Settings) (state: ModelState) (now: float) : bool =
        match state.UncertainConfirmedAt with
        | Some at -> now - at < settings.ConfirmedHoldSeconds
        | None -> false

    /// No Wi-Fi or ICS action may start from a tick (invariant I8).
    let inactive (state: ModelState) : bool =
        state.Passive || state.Paused || not state.Unread.IsEmpty || state.ShutdownNotified

    /// The time a ShutdownConfirmedAt marker stands for, when a starting engine must honour it:
    /// a time of this boot that has not expired.
    let markerConfirmation (settings: Settings) (now: float) (markers: Map<string, string>) : float option =
        match Map.tryFind MarkerNames.ShutdownConfirmedAt markers with
        | None -> None
        | Some text ->
            match Double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture) with
            | true, at when at <= now && now - at < settings.ConfirmedHoldSeconds -> Some at
            | _ -> None

    let private applyMarkerRead (settings: Settings) (state: ModelState) (event: TraceEvent) (call: PortCall) : ModelState =
        let name =
            match call.Args with
            | first :: _ -> first
            | [] -> ""

        let constructing =
            match event.Scope with
            | Constructing _ -> true
            | _ -> false

        match call.Result, call.Value with
        | Returned, MarkerValue value ->
            let first = constructing || state.Unread.Contains name
            let known = { state with Unread = state.Unread.Remove name }

            if not first then known
            elif name = MarkerNames.ManualOff then { known with ManualOff = value.IsSome }
            elif name = MarkerNames.Paused then { known with Paused = value.IsSome }
            elif name = MarkerNames.BootHandled then { known with BootHandledSeen = value.IsSome }
            elif name = MarkerNames.BootPending then { known with BootPendingSeen = value.IsSome }
            else known
        | _ ->
            if not (stickyMarkers.Contains name) then
                // BootHandled, BootPending: not readable counts as not set at once (6.6).
                state
            elif constructing then
                { state with Unread = state.Unread.Add name }
            elif
                state.Unread.Contains name
                && event.Uptime - state.EngineStartedAt >= settings.MarkerRetrySeconds
            then
                // 9.5: after MarkerRetrySeconds a marker that still cannot be read counts as not set.
                let dropped = { state with Unread = state.Unread.Remove name }

                if name = MarkerNames.ShutdownConfirmedAt then
                    { dropped with
                        ConfirmedAt = None
                        Confirmers = Set.empty
                        Inherited = false }
                else
                    dropped
            else
                state

    let private applyAnswer
        (state: ModelState)
        (session: int)
        (identity: ClientIdentity)
        (request: Request)
        (response: Response option)
        : ModelState =
        let ok =
            match response with
            | Some answer -> answer.Ok
            | None -> false

        let brokeInside =
            match response with
            | Some answer -> answer.Code = ResponseCode.Internal
            | None -> true

        match request with
        | ShutdownPrepare when brokeInside ->
            // The request broke inside the service: whether the connection holds is not defined.
            { state with SessionHolds = state.SessionHolds.Remove session }
        | ShutdownConfirm when ok ->
            { state with
                ConfirmedAt = Some state.RequestStartedAt
                Confirmers = state.Confirmers.Add session
                UncertainConfirmedAt = None
                Unread = state.Unread.Remove MarkerNames.ShutdownConfirmedAt }
        | ShutdownCancel clearConfirmed ->
            let own = state.Confirmers.Contains session
            let confirmers = state.Confirmers.Remove session
            let lastOwn = own && confirmers.IsEmpty
            let unread = state.Unread.Contains MarkerNames.ShutdownConfirmedAt

            let released =
                { state with
                    SessionHolds = state.SessionHolds.Remove session
                    Confirmers = confirmers }

            if clearConfirmed || (lastOwn && not state.Inherited) then
                // 8.1 point 5: the confirmation is withdrawn. While the marker was still unread the
                // request settles it (9.5), but an engine may only learn its value later: what the
                // marker said is then neither required nor forbidden as a hold.
                { released with
                    ConfirmedAt = None
                    Confirmers = Set.empty
                    Inherited = false
                    UncertainConfirmedAt = (if unread then state.ConfirmedAt else None)
                    Unread = released.Unread.Remove MarkerNames.ShutdownConfirmedAt }
            elif lastOwn then
                // The connection confirmed again on top of an inherited confirmation and cancels:
                // 8.1 does not say which of the two wins.
                { released with
                    ConfirmedAt = None
                    Confirmers = Set.empty
                    UncertainConfirmedAt = state.ConfirmedAt }
            else
                released
        | IcsOn when ok ->
            { state with
                ManualOff = false
                RepairOpen = false
                Unread = state.Unread.Remove MarkerNames.ManualOff }
        | IcsOff when ok ->
            { state with
                ManualOff = true
                Unread = state.Unread.Remove MarkerNames.ManualOff }
        | IcsAuto when isAdmin identity ->
            { state with
                ManualOff = false
                Unread = state.Unread.Remove MarkerNames.ManualOff }
        | Pause when isAdmin identity ->
            { state with
                Paused = true
                Unread = state.Unread.Remove MarkerNames.Paused }
        | Resume when isAdmin identity ->
            { state with
                Paused = false
                Unread = state.Unread.Remove MarkerNames.Paused }
        | _ -> state

    /// The model after one more event of the trace.
    let apply (settings: Settings) (state: ModelState) (event: TraceEvent) : ModelState =
        match event.Body with
        | Rebooted -> initial
        | EngineStarting(number, _) ->
            // The connections of the old process are gone. A confirmation lives in its marker
            // (8.2): what a starting engine must honour is what the marker says.
            let confirmation = markerConfirmation settings event.Uptime event.Truth.Markers

            { initial with
                Engine = number
                EngineStartedAt = event.Uptime
                ConfirmedAt = confirmation
                Inherited = confirmation.IsSome
                ActiveSince = event.Uptime
                TickStartedAt = event.Uptime }
        | EngineStarted _ ->
            // 6.6: open unless BootHandled is there; opened by an early start or by BootPending.
            { state with
                RepairOpen =
                    not state.BootHandledSeen
                    && (state.EngineStartedAt < settings.BootRepairUptimeSeconds || state.BootPendingSeen) }
        | EngineStartFailed _ -> state
        | Port call when call.Name = PortNames.GetMarker -> applyMarkerRead settings state event call
        | Port call when call.Name = PortNames.LegacyControllerActive ->
            { state with
                Passive =
                    (match call.Value with
                     | Flag active -> active
                     | _ -> false) }
        | Port call when call.Name = PortNames.SetMarker && call.Args.Head = MarkerNames.BootHandled ->
            { state with RepairOpen = false }
        | Port call when call.Name = PortNames.ReadIcs ->
            (match call.Ics with
             | Some ics when List.contains settings.PrivateAdapter ics.Listed && not (IcsState.isOn ics) ->
                 // 6.6: any successful read that shows ICS off settles the boot repair.
                 { state with RepairOpen = false }
             | _ -> state)
        | Port _ -> state
        | LogLine _ -> state
        | TickStart _ -> { state with TickStartedAt = event.Uptime }
        | TickEnd _ ->
            if inactive state then
                { state with WasInactive = true }
            elif state.WasInactive then
                { state with
                    WasInactive = false
                    ActiveSince = state.TickStartedAt }
            else
                state
        | RequestStart(_, _, session, _, request) ->
            let started = { state with RequestStartedAt = event.Uptime }

            (match request with
             | ShutdownPrepare ->
                 // 8.1 point 1: the connection joins the hold first, whatever the answer will be.
                 { started with SessionHolds = started.SessionHolds.Add session }
             | _ -> started)
        | RequestEnd(_, _, session, identity, request, response) -> applyAnswer state session identity request response
        | SessionClosedStart _ -> state
        | SessionClosedEnd(_, session, _) -> { state with SessionHolds = state.SessionHolds.Remove session }
        | SystemShutdownStart _ -> { state with ShutdownNotified = true }
        | SystemShutdownEnd _ -> state
        | WorldChange _ -> state

    /// states.[i] is the model right before events.[i]; the last element is the model at the end.
    let states (settings: Settings) (events: TraceEvent array) : ModelState array =
        let result = Array.zeroCreate (events.Length + 1)
        result.[0] <- initial

        for index in 0 .. events.Length - 1 do
            result.[index + 1] <- apply settings result.[index] events.[index]

        result

    /// Since when the engine has been active, as seen from an event inside a tick.
    let activeSince (state: ModelState) : float =
        if state.WasInactive then state.TickStartedAt else state.ActiveSince
