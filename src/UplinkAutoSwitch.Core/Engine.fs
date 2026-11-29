namespace UplinkAutoSwitch

open System
open System.Collections.Generic
open System.Globalization

/// ICS left enabled across a reboot breaks the PC's own Internet access.
/// DESIGN.md, section 6.6.
type BootRepair =
    /// Decided at the first successful ICS read.
    | Unknown
    /// ICS was on at that read: it must be switched off once, and verified.
    | Pending
    | NotNeeded

/// Markers kept by IPorts.GetMarker/SetMarker: they outlive the service, not a Windows restart.
module MarkerNames =
    /// The boot repair of this boot is settled: done, or not needed.
    [<Literal>]
    let BootHandled = "BootHandled"

    /// The boot repair of this boot is still to be decided or done.
    [<Literal>]
    let BootPending = "BootPending"

    [<Literal>]
    let ShutdownConfirmedAt = "ShutdownConfirmedAt"

    [<Literal>]
    let ManualOff = "ManualOff"

    [<Literal>]
    let Paused = "Paused"

    /// The interface metric of the cable was demoted by the service (DESIGN.md, section 6.8).
    [<Literal>]
    let CableDemoted = "CableDemoted"

/// What the Wi-Fi block of a tick learned; the ICS block builds on it.
type WifiView =
    { UsbState: AdapterState
      /// Wi-Fi is Up on the home SSID: usable as uplink.
      Connected: bool
      /// Wi-Fi is Up on another, observed SSID: never an uplink.
      Foreign: bool }

type ChangeOutcome =
    | Done
    | Failed of string
    /// Not attempted: too soon after the previous change, or the activation used up its attempts.
    | Skipped

/// The controller. Not thread-safe by design: every member must be called from one thread
/// (EngineRunner does that), which makes it the single writer of ICS, PnP and Wi-Fi state.
type Engine(settings: Settings, ports: IPorts, version: string) =
    let usbName = settings.UsbAdapter
    let wifiName = settings.WifiAdapter
    let privateName = settings.PrivateAdapter
    let topology = [ usbName; wifiName; privateName ]

    let uptime () = ports.Uptime()
    let startedAt = uptime ()

    // ---- log ---------------------------------------------------------------------------

    let log (line: string) =
        try
            ports.Log line
        with _ ->
            ()

    let stateLines = Dictionary<string, string * float>()

    /// One state line per channel: written when it changes, otherwise once per interval.
    let logState (channel: string) (message: string) =
        let now = uptime ()

        let interval =
            if channel = "ics" then
                settings.IcsStateLogIntervalSeconds
            else
                settings.StateLogIntervalSeconds

        match stateLines.TryGetValue channel with
        | true, (last, at) when last = message && now - at < interval -> ()
        | _ ->
            log message
            stateLines.[channel] <- (message, now)

    // ---- warnings of the request being handled --------------------------------------------

    let mutable collecting = false
    let mutable requestWarnings: string list = []

    /// Something went less than well while a request did what it was asked: the answer says so.
    let warn (text: string) =
        if collecting then
            requestWarnings <- text :: requestWarnings

    // ---- state -------------------------------------------------------------------------

    let mutable manualOff = false
    let mutable paused = false

    /// Uptime of a confirmed shutdown that is still protecting ICS.
    let mutable confirmedAt: float option = None

    /// Sessions that confirmed the shutdown that confirmedAt protects.
    let mutable confirmers: Set<int> = Set.empty

    /// The confirmation was found in the marker when this engine started: it has no session.
    let mutable inherited = false

    /// Connections that sent shutdown-prepare and are still open.
    let mutable sessions: Set<int> = Set.empty

    let mutable bootRepair = NotNeeded
    let mutable shuttingDown = false

    let mutable privateUp: bool option = None
    let mutable privateSince = startedAt
    let mutable uplinkName = ""
    let mutable uplinkOkSince: float option = None

    /// Last time the link of the cable was seen Up. An engine that has just started (or resumed)
    /// does not know: it assumes "just now", the choice that moves ICS least.
    let mutable cableLastUp = startedAt

    /// Since when the link of the cable has been Up without a break, as seen by the ticks. None
    /// while it is down, and until the first tick after a start or a resume: the engine then
    /// takes the link as just come up, so a Wi-Fi found enabled is kept for the whole delay.
    let mutable cableUpSince: float option = None

    let mutable lastConnect: float option = None
    let mutable icsCache: (IcsState * float) option = None
    let mutable icsError = ""
    let mutable lastIcsAttempt: float option = None
    let mutable nextIcsAction = 0.0
    let mutable attempts = Attempts.empty
    let mutable settledSince: float option = None
    let mutable legacyActive = false
    let mutable legacyCheckedAt: float option = None
    let mutable inactiveReason = ""
    let mutable lastError = ""

    // Last observations, for 'status'.
    let mutable lastUsb = Absent
    let mutable lastWifiDevice = "unknown"
    let mutable lastWifiAdapter = Absent
    let mutable lastSsid = ""

    // ---- Internet probe and route preference (DESIGN.md, section 6.8) ------------------------

    let probeOn = settings.ProbeEnabled
    let mutable cableVerdict = NoVerdict
    let mutable wifiVerdict = NoVerdict

    /// Outcomes in a row: passes when positive, failures when negative.
    let mutable cableRun = 0
    let mutable wifiRun = 0
    let mutable lastProbe: float option = None

    /// The marker CableDemoted is written: the metric of the cable is, or may be, the demoted
    /// one, and must be given back.
    let mutable demoted = false

    /// The demoted metric was read back: only then may the Wi-Fi take the place of the cable.
    let mutable demotedConfirmed = false
    let mutable nextRouteAction = 0.0

    /// The marker CableDemoted could not be read yet: it is read again at every tick, because
    /// "cannot be read" is not "not set" and a demotion left behind must be undone.
    let mutable demotionUnread = false

    /// The service is being stopped: the cable got its metric back and no tick acts any more.
    let mutable stopped = false

    /// What the probes said so far is no evidence any more: an engine that stops watching, or
    /// starts watching again, decides on new probes.
    let forgetProbes () =
        cableVerdict <- NoVerdict
        wifiVerdict <- NoVerdict
        cableRun <- 0
        wifiRun <- 0
        lastProbe <- None

    // ---- markers (DESIGN.md, section 9.5) ---------------------------------------------------

    /// Markers whose last write or removal failed, with the value they should have (None: absent).
    /// They are written again at every tick until it works.
    let mutable owedMarkers: Map<string, string option> = Map.empty

    /// Markers that could not be read when the engine started. Until they are read, or until
    /// MarkerRetrySeconds have passed, the engine takes no action of its own.
    let mutable unreadMarkers: Set<string> = Set.empty

    let readMarker (name: string) : Result<string option, string> =
        try
            ports.GetMarker name
        with ex ->
            Error ex.Message

    let writeMarkerRaw (name: string) (value: string option) : Result<unit, string> =
        try
            match value with
            | Some text -> ports.SetMarker(name, text)
            | None -> ports.RemoveMarker name
        with ex ->
            Error ex.Message

    let markerError (name: string) (value: string option) (message: string) =
        sprintf
            "ERROR: marker %s not %s: %s"
            name
            (if value.IsSome then "written" else "removed")
            message

    /// Sets (Some) or removes (None) a marker. A failure is remembered and retried at the following
    /// ticks; false means that the value is not saved yet.
    let putMarker (name: string) (value: string option) : bool =
        // The caller has just decided the value: what the marker said before no longer matters.
        unreadMarkers <- unreadMarkers.Remove name

        match writeMarkerRaw name value with
        | Ok() ->
            owedMarkers <- owedMarkers.Remove name
            true
        | Error message ->
            owedMarkers <- owedMarkers.Add(name, value)
            logState ("marker:" + name) (markerError name value message)

            warn (
                sprintf
                    "the change is in effect but could not be saved (marker %s: %s); the service keeps trying, and a restart of the service before it succeeds would undo it"
                    name
                    message
            )

            false

    let retryOwedMarkers () =
        for KeyValue(name, value) in owedMarkers do
            match writeMarkerRaw name value with
            | Ok() ->
                owedMarkers <- owedMarkers.Remove name
                log (sprintf "marker %s saved after an earlier failure." name)
            | Error message -> logState ("marker:" + name) (markerError name value message)

    let clearConfirmation () =
        confirmedAt <- None
        confirmers <- Set.empty
        inherited <- false
        putMarker MarkerNames.ShutdownConfirmedAt None |> ignore

    /// Takes over what a marker says. Called once per marker, when it has been read.
    let applyMarker (name: string) (value: string option) =
        if name = MarkerNames.ManualOff then
            manualOff <- value.IsSome
        elif name = MarkerNames.Paused then
            paused <- value.IsSome
        elif name = MarkerNames.ShutdownConfirmedAt then
            match value with
            | None -> ()
            | Some text ->
                let now = uptime ()

                match Double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture) with
                | true, at when at <= now + 1.0 && now - at < settings.ConfirmedHoldSeconds ->
                    confirmedAt <- Some at
                    inherited <- true
                | _ ->
                    // Not a time of this boot, or already expired.
                    putMarker MarkerNames.ShutdownConfirmedAt None |> ignore

    let loadMarker (name: string) =
        match readMarker name with
        | Ok value -> applyMarker name value
        | Error message ->
            unreadMarkers <- unreadMarkers.Add name

            log (
                sprintf
                    "ERROR: marker %s not readable (%s); reading it again for up to %g s, no Wi-Fi or ICS action meanwhile."
                    name
                    message
                    settings.MarkerRetrySeconds
            )

    let retryUnreadMarkers () =
        if not unreadMarkers.IsEmpty then
            let now = uptime ()

            for name in unreadMarkers do
                match readMarker name with
                | Ok value ->
                    unreadMarkers <- unreadMarkers.Remove name
                    log (sprintf "marker %s read after an earlier failure." name)
                    applyMarker name value
                | Error message when now - startedAt >= settings.MarkerRetrySeconds ->
                    unreadMarkers <- unreadMarkers.Remove name

                    log (
                        sprintf
                            "ERROR: marker %s still not readable after %g s (%s): taken as not set."
                            name
                            settings.MarkerRetrySeconds
                            message
                    )
                | Error _ -> ()

    do
        loadMarker MarkerNames.ManualOff
        loadMarker MarkerNames.Paused
        loadMarker MarkerNames.ShutdownConfirmedAt

        // For the boot repair an unreadable marker counts as not set: that is the cautious side.
        let isSet (name: string) =
            match readMarker name with
            | Ok value -> value.IsSome
            | Error message ->
                log (sprintf "ERROR: marker %s not readable (%s): taken as not set." name message)
                false

        if isSet MarkerNames.BootHandled then
            bootRepair <- NotNeeded
        elif startedAt < settings.BootRepairUptimeSeconds || isSet MarkerNames.BootPending then
            bootRepair <- Unknown
            // The decision stays open across a restart of the service, at any uptime.
            putMarker MarkerNames.BootPending (Some "1") |> ignore

        // A demotion left by a process that died is undone at the first tick. Read only with the
        // probe on: with it off this engine never looks at the metric.
        if probeOn then
            match readMarker MarkerNames.CableDemoted with
            | Ok value -> demoted <- value.IsSome
            | Error message ->
                demotionUnread <- true

                log (
                    sprintf
                        "ERROR: marker %s not readable (%s); reading it again at every tick."
                        MarkerNames.CableDemoted
                        message
                )

        let bootText =
            match bootRepair with
            | Unknown -> "to decide at the first ICS read"
            | Pending -> "pending"
            | NotNeeded -> "not needed"

        log (
            sprintf
                "Engine %s started; uptime=%d s; boot repair %s; confirmed shutdown hold=%b; manual off=%b; paused=%b."
                version
                (int startedAt)
                bootText
                confirmedAt.IsSome
                manualOff
                paused
        )

    // ---- suspension --------------------------------------------------------------------

    let holdActive (now: float) =
        not sessions.IsEmpty
        || (match confirmedAt with
            | Some at -> now - at < settings.ConfirmedHoldSeconds
            | None -> false)

    /// Some reason while ICS must stay off.
    let suspension (now: float) : string option =
        if holdActive now then Some "a shutdown hold"
        elif manualOff then Some "manual off"
        else None

    // ---- ICS reads ---------------------------------------------------------------------

    /// The roles, plus the connections of the topology that the read did not examine.
    let icsText (state: IcsState) =
        let missing = topology |> List.filter (fun name -> not (List.contains name state.Listed))

        if List.isEmpty missing then
            IcsState.describe state
        else
            sprintf "%s not-listed=[%s]" (IcsState.describe state) (String.Join(",", missing))

    let readIcsFresh () : Result<IcsState, string> =
        let raw =
            try
                ports.ReadIcs()
            with ex ->
                Error ex.Message

        let result =
            match raw with
            // The contract of the port, checked here too: a read without the private side says
            // nothing, and must never be taken for "ICS off".
            | Ok state when not (List.contains privateName state.Listed) ->
                Error(sprintf "the read does not list %s: the ICS state is unknown" privateName)
            | other -> other

        let now = uptime ()
        lastIcsAttempt <- Some now

        match result with
        | Ok state ->
            icsCache <- Some(state, now)
            icsError <- ""
        | Error message ->
            icsCache <- None
            icsError <- message

        result

    let readIcsCached (now: float) : Result<IcsState, string> =
        match icsCache with
        | Some(state, at) when now - at < settings.IcsReadIntervalSeconds -> Ok state
        | _ -> readIcsFresh ()

    // ---- verified ICS changes (DESIGN.md, section 6.4) -----------------------------------

    /// ICS is known to be off, or the user asked for it explicitly: nothing left to repair.
    let completeBootRepair () =
        if bootRepair <> NotNeeded then
            bootRepair <- NotNeeded
            putMarker MarkerNames.BootHandled (Some "1") |> ignore
            putMarker MarkerNames.BootPending None |> ignore

    let restartPrivate () =
        let result =
            try
                ports.RestartAdapter privateName
            with ex ->
                Error ex.Message

        match result with
        | Ok() -> ()
        | Error message ->
            log (sprintf "WARNING: restart of %s failed: %s" privateName message)
            warn (sprintf "ICS is as requested, but the restart of %s failed: %s" privateName message)

    /// Switches ICS off and proves it with a new read. Returns that read and the connections
    /// it changed. restart: whether the private adapter is restarted after a real change.
    let disableVerified (restart: bool) : Result<IcsState * string list, string> =
        icsCache <- None

        let raw =
            try
                ports.DisableIcsRaw()
            with ex ->
                Error ex.Message

        match raw with
        | Error message -> Error message
        | Ok changed ->
            match readIcsFresh () with
            | Error message -> Error(sprintf "ICS state unknown after switching it off: %s" message)
            | Ok state when IcsState.isOn state ->
                Error(sprintf "ICS still on after switching it off: %s" (icsText state))
            | Ok state ->
                if restart && not (List.isEmpty changed) then
                    restartPrivate ()

                completeBootRepair ()
                Ok(state, changed)

    /// Shares source to the private side and proves the roles with a new read, which it returns.
    let enableVerified (source: string) : Result<IcsState, string> =
        icsCache <- None

        let raw =
            try
                ports.EnableIcsRaw(source, privateName)
            with ex ->
                Error ex.Message

        match raw with
        | Error message -> Error message
        | Ok() ->
            match readIcsFresh () with
            | Error message -> Error(sprintf "ICS state unknown after enabling it: %s" message)
            | Ok state when not (IcsState.isExactly source privateName state) ->
                Error(
                    sprintf
                        "unexpected ICS roles after enabling %s -> %s: %s"
                        source
                        privateName
                        (icsText state)
                )
            | Ok state ->
                restartPrivate ()
                Ok state

    let logLimit (name: string) =
        logState
            ("limit:" + name)
            (sprintf
                "ICS LIMIT: '%s' tried %d times in %g s without lasting success; waiting."
                name
                settings.MaxAttempts
                settings.AttemptWindowSeconds)

    /// One change decided by the engine itself, within the spacing and attempt limits
    /// (DESIGN.md, section 6.5). Changes asked by a client do not go through here.
    let tryChange (goal: IcsGoal) (description: string) : ChangeOutcome =
        let now = uptime ()
        let name = IcsGoal.name goal
        let used = Attempts.count settings now name attempts

        if now < nextIcsAction then
            Skipped
        elif IcsGoal.isActivation goal && used >= settings.MaxAttempts then
            logLimit name
            Skipped
        else
            attempts <- Attempts.record settings now name attempts

            let result =
                match goal with
                | EnableGoal source -> enableVerified source |> Result.map (fun _ -> [])
                | DisableGoal
                | RevokeGoal
                | ReleaseGoal
                | RepairGoal
                | EnforceGoal ->
                    // A switch-off is never refused: ICS that must be off is switched off. What stops
                    // at the limit is the restart of the private adapter that follows it.
                    let restart = used < settings.MaxAttempts

                    if not restart then
                        logState
                            ("limit:" + name)
                            (sprintf
                                "ICS LIMIT: '%s' ran %d times in %g s: ICS is switched off again, %s is not restarted."
                                name
                                used
                                settings.AttemptWindowSeconds
                                privateName)

                    disableVerified restart |> Result.map snd

            match result with
            | Ok changed ->
                let suffix =
                    if List.isEmpty changed then
                        ""
                    else
                        sprintf " [%s]" (String.Join(", ", changed))

                log (sprintf "ICS ACTION: %s%s." description suffix)
                nextIcsAction <- uptime () + settings.ActionSpacingSeconds
                Done
            | Error message ->
                lastError <- sprintf "%s: %s" name message
                log (sprintf "ICS ERROR: %s failed: %s" name message)
                nextIcsAction <- uptime () + settings.FailureSpacingSeconds
                Failed message

    // ---- route preference (DESIGN.md, section 6.8) ------------------------------------------

    let readMetric () : Result<InterfaceMetric, string> =
        try
            ports.ReadInterfaceMetric usbName
        with ex ->
            Error ex.Message

    let routeError (message: string) =
        lastError <- sprintf "route: %s" message
        logState "route" (sprintf "ROUTE ERROR: %s" message)
        nextRouteAction <- uptime () + settings.FailureSpacingSeconds

    /// Gives the cable its automatic metric back, when this service demoted it.
    let restoreCable () =
        if demoted then
            let result =
                try
                    ports.SetInterfaceMetric(usbName, AutomaticMetric)
                with ex ->
                    Error ex.Message

            match result with
            | Ok() ->
                demoted <- false
                demotedConfirmed <- false
                putMarker MarkerNames.CableDemoted None |> ignore
                log (sprintf "ROUTE ACTION: restored the automatic metric of %s." usbName)
            | Error message ->
                routeError (sprintf "restoring the automatic metric of %s failed: %s" usbName message)

    /// Makes Windows prefer the Wi-Fi: the cable gets DemotedMetric, in the active store. Only
    /// an automatic metric is touched, the marker is written first, and the change counts only
    /// when it is read back.
    let demoteCable () =
        let target = ManualMetric settings.DemotedMetric

        let own () : bool =
            if demoted then
                true
            else
                match writeMarkerRaw MarkerNames.CableDemoted (Some "1") with
                | Ok() ->
                    owedMarkers <- owedMarkers.Remove MarkerNames.CableDemoted
                    demotionUnread <- false
                    demoted <- true
                    true
                | Error message ->
                    routeError (markerError MarkerNames.CableDemoted (Some "1") message)
                    false

        let confirm () =
            demotedConfirmed <- true
            log (sprintf "ROUTE ACTION: demoted %s to metric %d." usbName settings.DemotedMetric)

        match readMetric () with
        | Error message -> routeError (sprintf "the metric of %s cannot be read: %s" usbName message)
        | Ok found when found = target && demoted ->
            // Already there, and the marker says it is this service's: an earlier change that
            // could not be read back. Without the marker the same number is somebody's choice.
            confirm ()
        | Ok(ManualMetric _) ->
            logState
                "route"
                (sprintf "ROUTE: %s has a metric set by hand; the route cannot follow the probe." usbName)
        | Ok AutomaticMetric ->
            if own () then
                let changed =
                    try
                        ports.SetInterfaceMetric(usbName, target)
                    with ex ->
                        Error ex.Message

                match changed with
                | Error message -> routeError (sprintf "demoting %s failed: %s" usbName message)
                | Ok() ->
                    match readMetric () with
                    | Ok found when found = target -> confirm ()
                    | Ok found ->
                        routeError (
                            sprintf
                                "the metric of %s reads %s after the change to %d"
                                usbName
                                (InterfaceMetric.text found)
                                settings.DemotedMetric
                        )
                    | Error message ->
                        routeError (sprintf "the metric of %s cannot be read after the change: %s" usbName message)

    // ---- Wi-Fi (DESIGN.md, section 5) -----------------------------------------------------

    let disableWifiDevice () =
        let result =
            try
                ports.DisableWifiDevice()
            with ex ->
                Error ex.Message

        match result with
        | Ok() ->
            log "ACTION: Ethernet Up; disabled Wi-Fi hardware."
            logState "wifi" "STATE: Ethernet Up; Wi-Fi disabled (PnP 22)."
        | Error message -> logState "wifi" (sprintf "ERROR: disabling Wi-Fi hardware failed: %s" message)

    /// W2-P2: the Wi-Fi device is disabled only right after a successful ICS read that lists the
    /// Wi-Fi connection and shows that it is not the public side. A disabled public side could
    /// not be released afterwards. Returns true when the Wi-Fi stays enabled as public side and
    /// was seen on a foreign network (rule 1 of the ICS block must then revoke the share).
    let releaseThenDisableWifi (now: float) (isPrivateUp: bool) (wifiAdapter: AdapterState) : bool =
        let unknown (message: string) =
            logState
                "wifi"
                (sprintf "WAIT: Ethernet Up, but the ICS state is unknown (%s); Wi-Fi left enabled." message)

        let unlisted () =
            logState
                "wifi"
                (sprintf "WAIT: Ethernet Up, but ICS does not list %s (role unknown); Wi-Fi left enabled." wifiName)

        let stillShared () =
            logState "wifi" (sprintf "WAIT: Ethernet Up, but ICS still shares %s; Wi-Fi left enabled." wifiName)

        // The proof must come from a read made now, with nothing between it and the disable.
        let disableOnFreshProof () =
            match readIcsFresh () with
            | Error message -> unknown message
            | Ok check when not (List.contains wifiName check.Listed) -> unlisted ()
            | Ok check when List.contains wifiName check.Public -> stillShared ()
            | Ok _ -> disableWifiDevice ()

        match readIcsCached now with
        | Error message ->
            unknown message
            false
        | Ok state when not (List.contains wifiName state.Listed) ->
            unlisted ()
            false
        | Ok state when not (List.contains wifiName state.Public) ->
            disableOnFreshProof ()
            false
        | Ok _ ->
            // The Wi-Fi is the public side. When the ICS rules are about to move the share to the
            // cable (one change, as soon as the cable is stable), the Wi-Fi waits for that: a link
            // that comes up for a few seconds must not tear down a working share.
            let moveExpected =
                isPrivateUp
                && (suspension now).IsNone
                && bootRepair = NotNeeded
                && Attempts.allowed settings now (IcsGoal.name (EnableGoal usbName)) attempts

            if moveExpected then
                let ssid = if wifiAdapter = Up then ports.WlanSsid wifiName else ""
                lastSsid <- ssid

                logState
                    "wifi"
                    (sprintf
                        "WAIT: Ethernet Up; ICS still shares %s and moves to %s as soon as it is stable; Wi-Fi left enabled."
                        wifiName
                        usbName)

                wifiAdapter = Up && ssid <> "" && ssid <> settings.HomeSsid
            else
                // No move will come (private side down, suspension, boot repair open, or the
                // activation on the cable used up its attempts): release the share, then disable.
                match tryChange ReleaseGoal "disabled ICS before disabling Wi-Fi (Ethernet Up)" with
                | Done -> disableOnFreshProof ()
                | Failed _
                | Skipped -> stillShared ()

                false

    let wifiBlock (now: float) (isPrivateUp: bool) : WifiView =
        let usbState = ports.AdapterState usbName
        lastUsb <- usbState

        // With the probe on, a cable that is Up but failing the probe is not good: the rules
        // treat it as they treat a cable without link (DESIGN.md, section 6.8).
        let cableGood = usbState = Up && cableVerdict <> Failing

        if cableGood then
            cableLastUp <- now

            if cableUpSince.IsNone then
                cableUpSince <- Some now
        else
            cableUpSince <- None

        // The link of the cable comes and goes in bursts: it counts as back only after it has
        // been Up for WifiOffDelaySeconds without a break. Until then the Wi-Fi stays on as a
        // reserve, exactly as when the cable is down.
        let cableSettled =
            match cableUpSince with
            | Some since -> now - since >= settings.WifiOffDelaySeconds
            | None -> false

        let wifiAdapter = ports.AdapterState wifiName
        lastWifiAdapter <- wifiAdapter
        let mutable connected = false
        let mutable foreign = false

        let deviceResult =
            try
                ports.WifiDeviceState()
            with ex ->
                Error ex.Message

        match deviceResult with
        | Error message ->
            lastWifiDevice <- "unknown"
            logState "wifi" (sprintf "ERROR: Wi-Fi device state unknown: %s" message)
        | Ok device ->
            lastWifiDevice <- DeviceState.text device

            if device = NotPresent then
                // W1
                logState
                    "wifi"
                    (sprintf
                        "WAIT: Wi-Fi device is not physically present. Ethernet=%s."
                        (AdapterState.text usbState))
            elif cableGood && device = Disabled then
                // W2, the steady state: cable Up, Wi-Fi off. A device that is already off is not
                // switched on just because the cable came up a moment ago.
                lastSsid <- ""
                logState "wifi" "STATE: Ethernet Up; Wi-Fi disabled (PnP 22)."
                lastConnect <- None
            elif cableGood && cableSettled then
                // W2: the cable has held long enough, the reserve is no longer needed.
                lastSsid <- ""
                foreign <- releaseThenDisableWifi now isPrivateUp wifiAdapter
                lastConnect <- None
            else
                // W3: the cable is down, or it is back but has not held long enough yet. The Wi-Fi
                // is kept enabled and connected. As in v2, a failed action ends the block for this
                // tick: one line per tick.
                let mutable proceed = true

                if device = Disabled then
                    let result =
                        try
                            ports.EnableWifiDevice()
                        with ex ->
                            Error ex.Message

                    match result with
                    | Ok() ->
                        log (
                            sprintf
                                "ACTION: Ethernet=%s; enabled Wi-Fi hardware from PnP 22 (adapter Status was %s)."
                                (AdapterState.text usbState)
                                (AdapterState.text wifiAdapter)
                        )

                        lastConnect <- None
                    | Error message ->
                        logState "wifi" (sprintf "ERROR: enabling Wi-Fi hardware failed: %s" message)
                        proceed <- false
                elif wifiAdapter = AdminDisabled then
                    let result =
                        try
                            ports.EnableAdapter wifiName
                        with ex ->
                            Error ex.Message

                    match result with
                    | Ok() -> log "ACTION: enabled administratively disabled Wi-Fi adapter."
                    | Error message ->
                        logState "wifi" (sprintf "ERROR: enabling the Wi-Fi adapter failed: %s" message)
                        proceed <- false

                if proceed && not (ports.WlanServiceRunning()) then
                    let result =
                        try
                            ports.StartWlanService()
                        with ex ->
                            Error ex.Message

                    match result with
                    | Ok() -> log "ACTION: started WLAN AutoConfig service."
                    | Error message ->
                        logState "wifi" (sprintf "ERROR: starting WLAN AutoConfig failed: %s" message)
                        proceed <- false

                if proceed then
                    let adapter = ports.AdapterState wifiName
                    lastWifiAdapter <- adapter

                    match adapter with
                    | Absent
                    | AdminDisabled ->
                        logState "wifi" (sprintf "WAIT: Wi-Fi driver starting; adapter=%s." (AdapterState.text adapter))
                    | Disconnected
                    | Up ->
                        let ssid = ports.WlanSsid wifiName
                        lastSsid <- ssid

                        if adapter = Up && ssid = settings.HomeSsid then
                            // Only the home network counts as uplink.
                            connected <- true

                            if usbState = Up && not cableGood then
                                logState
                                    "wifi"
                                    (sprintf
                                        "STANDBY: Ethernet Up but failing the Internet probe; Wi-Fi kept as reserve; SSID=%s."
                                        ssid)
                            elif usbState = Up then
                                logState
                                    "wifi"
                                    (sprintf
                                        "STANDBY: Ethernet Up for less than %g s; Wi-Fi kept as reserve; SSID=%s."
                                        settings.WifiOffDelaySeconds
                                        ssid)
                            else
                                logState
                                    "wifi"
                                    (sprintf
                                        "CONNECTED: SSID=%s; Ethernet=%s; Wi-Fi=%s."
                                        ssid
                                        (AdapterState.text usbState)
                                        (AdapterState.text adapter))
                        else
                            if adapter = Up && ssid <> "" then
                                foreign <- true

                            let due =
                                match lastConnect with
                                | None -> true
                                | Some at -> now - at >= settings.ConnectIntervalSeconds

                            if due then
                                // Requests are asynchronous: success requires observing the SSID.
                                lastConnect <- Some now
                                let outcome = ports.WlanConnect(settings.HomeSsid, wifiName)
                                log (sprintf "CONNECT REQUEST: profile=%s; %s" settings.HomeSsid outcome)

                                logState
                                    "wifi"
                                    (sprintf
                                        "WAIT: connecting to %s; current SSID=%s; adapter=%s."
                                        settings.HomeSsid
                                        ssid
                                        (AdapterState.text adapter))

        { UsbState = usbState
          Connected = connected
          Foreign = foreign }

    // ---- Internet probe (DESIGN.md, section 6.8) --------------------------------------------

    /// One outcome more for an uplink: the new verdict and run, with a line when the verdict
    /// changes.
    let judged (name: string) (verdict: ProbeVerdict, run: int) (outcome: ProbeOutcome) : ProbeVerdict * int =
        let next, count = ProbeRules.judge settings (verdict, run) outcome

        match outcome with
        | ProbeNotSent reason -> logState ("probe:" + name) (sprintf "PROBE ERROR: %s: %s" name reason)
        | ProbePassed
        | ProbeFailed -> ()

        if next <> verdict then
            match next with
            | Failing -> log (sprintf "PROBE: %s failing: %d probes in a row without an answer." name (abs count))
            | Passing -> log (sprintf "PROBE: %s passing: %d probes in a row answered." name count)
            | NoVerdict -> ()

        next, count

    /// Probes what can be probed, when a round is due. The cable while it is Up with a gateway;
    /// the Wi-Fi only while the cable is failing, because only then does its answer matter.
    let probeBlock (now: float) (view: WifiView) =
        // The Wi-Fi proves itself again after every reconnection, and for every failure of the
        // cable: an old pass is not evidence.
        if not view.Connected || cableVerdict <> Failing then
            wifiVerdict <- NoVerdict
            wifiRun <- 0

        let due =
            match lastProbe with
            | None -> true
            | Some at -> now - at >= settings.ProbeIntervalSeconds

        if due then
            lastProbe <- Some now
            // The verdict of the cable and its count survive a drop of the link: "in a row" is
            // about the probes that were sent.
            // While ICS shares a demoted cable, Windows sends what leaves through the cable by
            // the route it prefers, the probe of the cable included: its answer would be the
            // Wi-Fi's. The cable is probed again when ICS has left it, or is off.
            let cableReliable =
                not demotedConfirmed
                || (match icsCache with
                    | Some(state, _) -> not (List.contains usbName state.Public)
                    | None -> false)

            let cable = cableReliable && view.UsbState = Up && ports.HasIPv4Gateway usbName
            let wifi = cableVerdict = Failing && view.Connected && ports.HasIPv4Gateway wifiName

            let names =
                [ if cable then
                      yield usbName
                  if wifi then
                      yield wifiName ]

            if not (List.isEmpty names) then
                let outcomes =
                    try
                        ports.Probe names
                    with ex ->
                        names |> List.map (fun name -> name, ProbeNotSent ex.Message)

                for (name, outcome) in outcomes do
                    if name = usbName then
                        let verdict, run = judged name (cableVerdict, cableRun) outcome
                        cableVerdict <- verdict
                        cableRun <- run
                    elif name = wifiName then
                        let verdict, run = judged name (wifiVerdict, wifiRun) outcome
                        wifiVerdict <- verdict
                        wifiRun <- run

    /// The cable is demoted when its link is Up, it fails the probe and the Wi-Fi passes it.
    /// It gets its metric back when the cable is good again or the Wi-Fi is no longer better;
    /// not when the link drops: the link drops in bursts, and a cable that comes back still
    /// failing must not have the route for the seconds a new demotion takes.
    let routeBlock (now: float) (view: WifiView) =
        let wifiBetter =
            cableVerdict = Failing && view.Connected && wifiVerdict = Passing

        if now >= nextRouteAction then
            if not wifiBetter then
                restoreCable ()
            elif view.UsbState = Up && not demotedConfirmed then
                let sameNetwork =
                    try
                        ports.ShareIPv4Subnet(usbName, wifiName)
                    with _ ->
                        // Not known: the cautious side is not to move.
                        true

                if sameNetwork then
                    // Cable and Wi-Fi behind the same network: the Wi-Fi is not an independent
                    // uplink, and there is nothing better to move to. Whatever the probes say
                    // (a fault of one path only is not one of the Internet access), nothing moves.
                    logState
                        "route"
                        (sprintf
                            "ROUTE: %s and %s are on the same IPv4 network: the Wi-Fi is not an independent uplink, nothing moves."
                            usbName
                            wifiName)
                else
                    demoteCable ()

    // ---- ICS (DESIGN.md, section 6) -------------------------------------------------------

    let icsBlock (now: float) (view: WifiView) (isPrivateUp: bool) =
        if Some isPrivateUp <> privateUp then
            privateUp <- Some isPrivateUp
            privateSince <- now

        // A cable that is Up keeps its place unless it fails the probe, the Wi-Fi passes it
        // and the route already prefers the Wi-Fi (DESIGN.md, section 6.8).
        let uplink =
            if view.UsbState = Up then
                if cableVerdict = Failing && view.Connected && wifiVerdict = Passing && demotedConfirmed then
                    wifiName
                else
                    usbName
            elif view.Connected then
                wifiName
            else
                ""

        let uplinkOk = uplink <> "" && ports.HasIPv4Gateway uplink

        if not uplinkOk then
            uplinkOkSince <- None
        elif uplink <> uplinkName || uplinkOkSince.IsNone then
            uplinkOkSince <- Some now

        uplinkName <- uplink

        let uplinkSeconds =
            match uplinkOkSince with
            | Some since -> now - since
            | None -> -1.0

        let privateSeconds = now - privateSince

        // A failed read is only reported and retried at the next tick: it uses up no attempt.
        match readIcsCached now with
        | Error message -> logState "ics" (sprintf "ICS READ ERROR: %s" message)
        | Ok ics ->
            // Any successful read that shows ICS off settles the boot repair: nothing to repair.
            if bootRepair <> NotNeeded then
                if IcsState.isOn ics then
                    if bootRepair = Unknown then
                        bootRepair <- Pending

                        log (
                            sprintf
                                "ICS at first read: %s; left enabled across the boot, repair pending."
                                (icsText ics)
                        )
                else
                    log (
                        if bootRepair = Unknown then
                            "ICS at first read: off; no boot repair needed."
                        else
                            "ICS read as off while the boot repair was pending: nothing left to repair."
                    )

                    completeBootRepair ()

            let uplinkText =
                if uplinkOk then sprintf "%s (gateway)" uplink
                elif uplink <> "" then sprintf "%s (no gateway)" uplink
                else "none"

            let summary =
                sprintf
                    "ICS STATE: %s; %s=%s; uplink=%s"
                    (icsText ics)
                    privateName
                    (if isPrivateUp then "Up" else "Down")
                    uplinkText

            if bootRepair = Pending then
                logState "ics" (summary + "; boot repair pending.")

                let due =
                    (suspension now).IsSome
                    || uplinkSeconds >= settings.EnableDelaySeconds
                    || now - startedAt >= settings.BootRepairDelaySeconds
                    // Sharing a foreign Wi-Fi must end at once, repair or not.
                    || (view.Foreign && List.contains wifiName ics.Public)

                if due && now >= nextIcsAction then
                    // The state may be up to IcsReadIntervalSeconds old: repair on a fresh read.
                    match readIcsFresh () with
                    | Error message -> logState "ics" (sprintf "ICS READ ERROR: %s" message)
                    | Ok fresh when not (IcsState.isOn fresh) ->
                        log "ICS read as off while the boot repair was pending: nothing left to repair."
                        completeBootRepair ()
                    | Ok _ ->
                        // disableVerified marks the repair as done only after its verifying read.
                        tryChange
                            RepairGoal
                            "disabled ICS left enabled at boot (BOOT REPAIR); the normal rules enable it again"
                        |> ignore
            else
                let inputs (state: IcsState) : IcsInputs =
                    { Uplink = (if uplinkOk then uplink else "")
                      UplinkSeconds = uplinkSeconds
                      PrivateUp = isPrivateUp
                      PrivateSeconds = privateSeconds
                      Ics = state
                      Suspended = suspension now
                      WifiForeign = view.Foreign
                      CableDownSeconds = max 0.0 (now - cableLastUp) }

                let decision = Decide.ics settings (inputs ics)
                logState "ics" (sprintf "%s; %s." summary (IcsDecision.describe decision))

                // Attempts are forgotten only after the wanted state has lasted.
                if IcsDecision.isSettled decision then
                    match settledSince with
                    | None -> settledSince <- Some now
                    | Some since when now - since >= settings.SettleClearSeconds && not attempts.IsEmpty ->
                        attempts <- Attempts.empty
                    | Some _ -> ()
                else
                    settledSince <- None

                match decision with
                | NoAction _ -> ()
                | _ when now < nextIcsAction -> ()
                | Enable(source, _) when not (Attempts.allowed settings now (IcsGoal.name (EnableGoal source)) attempts) ->
                    logLimit (IcsGoal.name (EnableGoal source))
                | _ ->
                    // The state may be up to IcsReadIntervalSeconds old: decide again on a fresh read.
                    match readIcsFresh () with
                    | Error message -> logState "ics" (sprintf "ICS READ ERROR: %s" message)
                    | Ok fresh ->
                        match Decide.ics settings (inputs fresh) with
                        | NoAction _ -> ()
                        | Enable(source, reason) ->
                            tryChange (EnableGoal source) (sprintf "enabled %s -> %s (%s)" source privateName reason)
                            |> ignore
                        | Disable(goal, reason) -> tryChange goal (sprintf "disabled ICS (%s)" reason) |> ignore

    // ---- requests (DESIGN.md, sections 8 and 9) ---------------------------------------------

    let snapshot () : StatusSnapshot =
        let now = uptime ()

        { Version = version
          Uptime = now
          Mode =
            (if legacyActive then "passive"
             elif not unreadMarkers.IsEmpty then "starting"
             elif paused then "paused"
             elif manualOff then "manual-off"
             else "auto")
          HoldActive = holdActive now
          HoldSessions = sessions.Count
          ConfirmedSecondsAgo = confirmedAt |> Option.map (fun at -> now - at)
          IcsKnown = icsCache.IsSome
          Ics =
            (match icsCache with
             | Some(state, _) -> state
             | None -> IcsState.off)
          IcsAgeSeconds = icsCache |> Option.map (fun (_, at) -> now - at)
          IcsError = icsError
          Uplink = (if uplinkOkSince.IsSome then uplinkName else "")
          UplinkStableSeconds =
            (match uplinkOkSince with
             | Some since -> now - since
             | None -> -1.0)
          PrivateUp = (privateUp = Some true)
          PrivateSeconds = now - privateSince
          UsbState = AdapterState.text lastUsb
          WifiDevice = lastWifiDevice
          WifiAdapter = AdapterState.text lastWifiAdapter
          Ssid = lastSsid
          BootRepair =
            (match bootRepair with
             | Unknown -> "unknown"
             | Pending -> "pending"
             | NotNeeded -> "none")
          LastError = lastError
          Probe = (if probeOn then "on" else "off")
          CableProbe = ProbeVerdict.text cableVerdict
          WifiProbe = ProbeVerdict.text wifiVerdict
          CableDemoted = demotedConfirmed }

    /// What 'status' shows must be current also while no tick observes anything (passive, paused,
    /// starting). Reads only; the ICS read happens at most once per IcsReadIntervalSeconds, also
    /// when it fails.
    let refreshForStatus () =
        let now = uptime ()

        let older (at: float option) =
            match at with
            | Some value -> now - value >= settings.IcsReadIntervalSeconds
            | None -> true

        if older (icsCache |> Option.map snd) && older lastIcsAttempt then
            readIcsFresh () |> ignore

        if inactiveReason <> "" || shuttingDown then
            // 'status' must answer whatever happens here.
            try
                lastUsb <- ports.AdapterState usbName
                lastWifiAdapter <- ports.AdapterState wifiName

                lastWifiDevice <-
                    (match ports.WifiDeviceState() with
                     | Ok device -> DeviceState.text device
                     | Error _ -> "unknown")

                lastSsid <- (if lastWifiAdapter = Up then ports.WlanSsid wifiName else "")
                let isPrivateUp = (ports.AdapterState privateName = Up)

                if Some isPrivateUp <> privateUp then
                    privateUp <- Some isPrivateUp
                    privateSince <- now
            with _ ->
                ()

    /// Reads ICS and, if it is on, switches it off and verifies. Ok carries the read that shows
    /// it off and the connections changed; Error carries a response code, a message, and the
    /// last state read by this request when there is one.
    let ensureOff (requestedBy: string) : Result<IcsState * string list, string * string * IcsState option> =
        match readIcsFresh () with
        | Error message -> Error(ResponseCode.IcsUnknown, sprintf "the ICS state cannot be read: %s" message, None)
        | Ok state when not (IcsState.isOn state) ->
            completeBootRepair ()
            Ok(state, [])
        | Ok _ ->
            match disableVerified true with
            | Ok(state, changed) ->
                nextIcsAction <- uptime () + settings.ActionSpacingSeconds
                log (sprintf "ICS ACTION: disabled ICS on request of %s [%s]." requestedBy (String.Join(", ", changed)))
                Ok(state, changed)
            | Error message ->
                lastError <- sprintf "request of %s: %s" requestedBy message
                log (sprintf "ICS ERROR: disabling ICS on request of %s failed: %s" requestedBy message)

                // disableVerified empties the cache before it starts: a state is there only when
                // its own verifying read succeeded (ICS still on).
                Error(
                    ResponseCode.IcsFailed,
                    sprintf "ICS could not be switched off: %s" message,
                    icsCache |> Option.map fst
                )

    /// What still keeps ICS off or the automation idle, for the answer to a cancel.
    let stillHolding (now: float) : string list =
        [ if not sessions.IsEmpty then
              yield sprintf "%d shutdown connection(s) still keep ICS off" sessions.Count

          match confirmedAt with
          | Some at when now - at < settings.ConfirmedHoldSeconds ->
              yield sprintf "a shutdown confirmed %d s ago still keeps ICS off" (int (now - at))
          | _ -> ()

          if manualOff then
              yield "manual off is set"

          if paused then
              yield "the service is paused"

          if legacyActive then
              yield "the service is passive (the PowerShell controller is active)" ]

    let handle (identity: ClientIdentity) (session: int) (request: Request) : Response =
        let who = sprintf "%s (session %d)" identity.Name session

        match request with
        | Status ->
            refreshForStatus ()

            { Response.ok "status" with
                Ics = icsCache |> Option.map fst }

        | ShutdownPrepare ->
            // From here on nothing enables ICS until this connection closes or is cancelled.
            if not (sessions.Contains session) then
                sessions <- sessions.Add session
                log (sprintf "SHUTDOWN: prepare from %s; ICS stays off while the connection is open." who)

            match ensureOff who with
            | Error(code, message, state) ->
                { Response.error code message with
                    Ics = state }
            | Ok(state, changed) ->
                let message =
                    if List.isEmpty changed then
                        "ICS was already off; it stays off while this connection is open."
                    else
                        "ICS switched off and verified; it stays off while this connection is open."

                { Response.ok message with
                    Ics = Some state
                    Changed = changed }

        | ShutdownConfirm ->
            if not (sessions.Contains session) then
                Response.error ResponseCode.NotPrepared "shutdown-confirm needs a shutdown-prepare on the same connection."
            else
                match ensureOff who with
                | Error(code, message, state) ->
                    { Response.error code message with
                        Ics = state }
                | Ok(state, changed) ->
                    let now = uptime ()
                    let text = now.ToString("R", CultureInfo.InvariantCulture)

                    // Strict, and not retried later: without the marker there is no confirmation.
                    match writeMarkerRaw MarkerNames.ShutdownConfirmedAt (Some text) with
                    | Ok() ->
                        owedMarkers <- owedMarkers.Remove MarkerNames.ShutdownConfirmedAt
                        unreadMarkers <- unreadMarkers.Remove MarkerNames.ShutdownConfirmedAt
                        confirmedAt <- Some now
                        confirmers <- confirmers.Add session

                        log (
                            sprintf
                                "SHUTDOWN: confirmed by %s; ICS stays off until Windows restarts (at most %g s)."
                                who
                                settings.ConfirmedHoldSeconds
                        )

                        { Response.ok "ICS verified off; it stays off until Windows restarts." with
                            Ics = Some state
                            Changed = changed }
                    | Error message ->
                        log (markerError MarkerNames.ShutdownConfirmedAt (Some text) message)

                        let failure =
                            Response.error
                                ResponseCode.Internal
                                "the confirmation could not be recorded: ICS is off but not protected against a restart of the service."

                        { failure with
                            Ics = Some state
                            Changed = changed }

        | ShutdownCancel clearConfirmed ->
            let hadSession = sessions.Contains session
            let own = confirmers.Contains session
            sessions <- sessions.Remove session
            confirmers <- confirmers.Remove session

            // A plain cancel withdraws only the confirmation of the connection that sends it, and
            // only when nobody else confirmed: another window may be shutting Windows down.
            // A cancel with "confirmed" also settles a confirmation that could not be read yet:
            // whatever the marker says, the hold must not come back when the read works.
            let unread =
                clearConfirmed && unreadMarkers.Contains MarkerNames.ShutdownConfirmedAt

            let clears =
                unread
                || (confirmedAt.IsSome
                    && (clearConfirmed || (own && confirmers.IsEmpty && not inherited)))

            if clears then
                clearConfirmation ()
                log (sprintf "SHUTDOWN: confirmed hold cleared by %s." who)

            if hadSession then
                log (sprintf "SHUTDOWN: cancelled by %s." who)

            let head =
                if hadSession || clears then
                    "shutdown hold released"
                else
                    "nothing to cancel: this connection holds no shutdown"

            match stillHolding (uptime ()) with
            | [] when hadSession || clears -> Response.ok (head + "; automation resumes.")
            | [] -> Response.ok (head + ".")
            | reasons -> Response.ok (sprintf "%s; %s." head (String.Join("; ", reasons)))

        | IcsOn ->
            if holdActive (uptime ()) then
                Response.error ResponseCode.HoldActive "a shutdown is in progress: ICS stays off."
            elif unreadMarkers.Contains MarkerNames.ShutdownConfirmedAt then
                Response.error
                    ResponseCode.HoldActive
                    "the service has just started and cannot yet tell whether a shutdown was confirmed: try again in a minute."
            else
                let wifiHome () =
                    ports.AdapterState wifiName = Up && ports.WlanSsid wifiName = settings.HomeSsid

                // The uplink of section 6.2: a cable that is Up, unless it is demoted in favour
                // of a Wi-Fi that is still on the home network (section 6.8).
                let source =
                    if ports.AdapterState usbName = Up then
                        if
                            cableVerdict = Failing
                            && wifiVerdict = Passing
                            && demotedConfirmed
                            && wifiHome ()
                        then
                            Some wifiName
                        else
                            Some usbName
                    elif wifiHome () then
                        Some wifiName
                    else
                        None

                match source with
                | None ->
                    Response.error
                        ResponseCode.NoUplink
                        (sprintf
                            "no home uplink: %s is not Up and %s is not connected to %s."
                            usbName
                            wifiName
                            settings.HomeSsid)
                | Some source ->
                    match enableVerified source with
                    | Ok state ->
                        manualOff <- false
                        putMarker MarkerNames.ManualOff None |> ignore
                        completeBootRepair ()
                        // Restart the 'private side down' countdown from this request.
                        privateSince <- uptime ()
                        nextIcsAction <- uptime () + settings.ActionSpacingSeconds
                        log (sprintf "ICS ACTION: enabled %s -> %s on request of %s." source privateName who)

                        { Response.ok (sprintf "ICS enabled and verified: %s -> %s." source privateName) with
                            Ics = Some state }
                    | Error message ->
                        lastError <- sprintf "request of %s: %s" who message
                        log (sprintf "ICS ERROR: enabling ICS on request of %s failed: %s" who message)

                        let actual =
                            match readIcsFresh () with
                            | Ok state -> Some state
                            | Error _ -> None

                        { Response.error ResponseCode.IcsFailed (sprintf "ICS could not be enabled: %s" message) with
                            Ics = actual }

        | IcsOff ->
            match ensureOff who with
            | Error(code, message, state) ->
                { Response.error code message with
                    Ics = state }
            | Ok(state, changed) ->
                manualOff <- true
                putMarker MarkerNames.ManualOff (Some "1") |> ignore
                log (sprintf "ICS: manual off set by %s." who)

                { Response.ok "ICS is off and stays off until 'ics auto', 'ics on' or a restart of Windows." with
                    Ics = Some state
                    Changed = changed }

        | IcsAuto ->
            manualOff <- false
            putMarker MarkerNames.ManualOff None |> ignore
            log (sprintf "ICS: automatic rules restored by %s." who)

            { Response.ok "the automatic ICS rules are active again." with
                Ics = icsCache |> Option.map fst }

        | Pause ->
            paused <- true
            putMarker MarkerNames.Paused (Some "1") |> ignore
            log (sprintf "PAUSE requested by %s." who)
            // An engine that stops watching gives the cable its metric back first, and what
            // the probes said before the pause is no evidence after it.
            forgetProbes ()
            restoreCable ()
            Response.ok "paused: no Wi-Fi or ICS action until 'resume' or a restart of Windows."

        | Resume ->
            paused <- false
            putMarker MarkerNames.Paused None |> ignore
            log (sprintf "RESUME requested by %s." who)
            Response.ok "resumed."

    // ---- public surface ------------------------------------------------------------------

    /// One loop of the controller.
    member _.Tick() : unit =
        // After the notice that Windows is shutting down nothing is started any more: a change
        // cut short by the shutdown could leave ICS half configured.
        if not shuttingDown && not stopped then
            let now = uptime ()

            if demotionUnread then
                match readMarker MarkerNames.CableDemoted with
                | Ok value ->
                    demotionUnread <- false
                    log (sprintf "marker %s read after an earlier failure." MarkerNames.CableDemoted)

                    if value.IsSome then
                        demoted <- true
                | Error _ -> ()

            match confirmedAt with
            | Some at when now - at >= settings.ConfirmedHoldSeconds ->
                clearConfirmation ()

                log (
                    sprintf
                        "SHUTDOWN: confirmed hold expired after %g s without a shutdown; automation resumes."
                        settings.ConfirmedHoldSeconds
                )
            | _ -> ()

            retryOwedMarkers ()
            retryUnreadMarkers ()

            let checkDue =
                match legacyCheckedAt with
                | None -> true
                | Some at -> now - at >= settings.LegacyCheckIntervalSeconds

            if checkDue then
                legacyCheckedAt <- Some now

                legacyActive <-
                    (try
                        ports.LegacyControllerActive()
                     with _ ->
                         false)

            let reason =
                if legacyActive then "passive"
                elif not unreadMarkers.IsEmpty then "starting"
                elif paused then "paused"
                else ""

            if reason <> inactiveReason then
                if reason = "" then
                    log "RESUMED: automation is active again."
                    stateLines.Clear()
                    // Whatever was measured before is stale: start the timers again.
                    icsCache <- None
                    privateUp <- None
                    uplinkOkSince <- None
                    lastConnect <- None
                    settledSince <- None
                    cableLastUp <- now
                    cableUpSince <- None
                    forgetProbes ()

                inactiveReason <- reason

            // The one thing an inactive engine does: it does not leave the cable demoted while
            // nobody is watching whether the cable works again.
            if reason <> "" && demoted && now >= nextRouteAction then
                restoreCable ()

            if reason = "passive" || reason = "paused" then
                // A boot that the service did not manage is not its to repair hours later.
                if bootRepair <> NotNeeded && now >= settings.BootRepairUptimeSeconds then
                    log (
                        sprintf
                            "boot repair dropped: the service was not active in the first %g s after the boot."
                            settings.BootRepairUptimeSeconds
                    )

                    completeBootRepair ()

            if reason = "passive" then
                logState
                    "main"
                    "PASSIVE: the PowerShell controller (v2) is still active; no Wi-Fi or ICS action."
            elif reason = "starting" then
                logState
                    "main"
                    (sprintf
                        "STARTING: marker(s) %s not readable yet; no Wi-Fi or ICS action."
                        (String.Join(", ", unreadMarkers)))
            elif reason = "paused" then
                logState "main" "PAUSED: no Wi-Fi or ICS action until 'resume'."
            else
                let isPrivateUp =
                    try
                        ports.AdapterState privateName = Up
                    with _ ->
                        false

                let view =
                    try
                        wifiBlock now isPrivateUp
                    with ex ->
                        logState "wifi" (sprintf "ERROR: %s" ex.Message)

                        { UsbState = lastUsb
                          Connected = false
                          Foreign = false }

                if probeOn then
                    try
                        probeBlock now view
                        routeBlock now view
                    with ex ->
                        logState "probe" (sprintf "PROBE ERROR: %s" ex.Message)

                try
                    icsBlock now view isPrivateUp
                with ex ->
                    logState "ics" (sprintf "ICS ERROR: %s" ex.Message)

    /// A request from a control connection. Never throws.
    member _.Handle(identity: ClientIdentity, session: int, request: Request) : Response =
        requestWarnings <- []
        collecting <- true

        let response =
            try
                retryUnreadMarkers ()

                if Protocol.requiresAdmin request && not (identity.IsElevatedAdmin || identity.IsSystem) then
                    Response.error
                        ResponseCode.Unauthorized
                        (sprintf "'%s' needs an elevated prompt (administrator)." (Protocol.commandName request))
                else
                    handle identity session request
            with ex ->
                lastError <- sprintf "%s: %s" (Protocol.commandName request) ex.Message
                Response.error ResponseCode.Internal ex.Message

        collecting <- false

        let status =
            try
                Some(snapshot ())
            with _ ->
                None

        { response with
            Status = status
            Warnings = List.rev requestWarnings }

    /// The control connection is gone: a shutdown that was prepared but not confirmed is over.
    /// A confirmation stays: the script closes the connection right after the answer.
    member _.SessionClosed(session: int) : unit =
        if sessions.Contains session then
            sessions <- sessions.Remove session

            if holdActive (uptime ()) then
                log (sprintf "SHUTDOWN: session %d closed; a shutdown hold is still active." session)
            else
                log (sprintf "SHUTDOWN: session %d closed without a confirmed shutdown; automation resumes." session)

    /// Windows is shutting down: the engine stops acting, and makes one best-effort attempt to
    /// leave ICS off only when configured to (DESIGN.md, section 9.4).
    member _.SystemShutdown() : unit =
        shuttingDown <- true

        if not settings.DisableIcsOnSystemShutdown then
            // No COM call in the few seconds Windows leaves to a service at shutdown: a call cut
            // short could leave ICS half configured. The boot repair handles ICS left on.
            let known =
                match icsCache with
                | Some(state, _) -> icsText state
                | None -> "state unknown"

            log (sprintf "SHUTDOWN: Windows is shutting down; ICS left as it is (%s)." known)
        else
            match readIcsFresh () with
            | Error message -> log (sprintf "SHUTDOWN: Windows is shutting down; ICS state unknown: %s" message)
            | Ok state when not (IcsState.isOn state) -> log "SHUTDOWN: Windows is shutting down; ICS is already off."
            | Ok _ ->
                icsCache <- None

                let raw =
                    try
                        ports.DisableIcsRaw()
                    with ex ->
                        Error ex.Message

                match raw with
                | Ok changed ->
                    log (
                        sprintf
                            "SHUTDOWN: Windows is shutting down; ICS switched off on [%s]."
                            (String.Join(", ", changed))
                    )
                | Error message ->
                    log (sprintf "SHUTDOWN: Windows is shutting down; ICS could not be switched off: %s" message)

    /// The service is being stopped, Windows is not shutting down: the cable gets its metric
    /// back (DESIGN.md, section 6.8). At a shutdown of Windows nothing is done: the demotion is
    /// in the active store and ends with it.
    member _.Stopping() : unit =
        if not shuttingDown then
            // First: a tick that was already due must not demote the cable again behind this.
            stopped <- true
            restoreCable ()

    member _.Snapshot() : StatusSnapshot = snapshot ()
