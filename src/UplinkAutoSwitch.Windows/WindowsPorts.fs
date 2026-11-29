namespace UplinkAutoSwitch.Windows

open System
open System.Collections.Generic
open System.Threading
open UplinkAutoSwitch

/// The calls that change devices, adapters and WLAN, as plain functions that run on the calling
/// thread. WindowsPorts runs them under its time limit; tests replace them with their own.
type SystemActions =
    { /// Device instance id.
      EnableDevice: string -> Result<unit, string>
      /// Device instance id.
      DisableDevice: string -> Result<unit, string>
      /// Connection name.
      EnableAdapter: string -> Result<unit, string>
      /// Connection name.
      RestartAdapter: string -> Result<unit, string>
      StartWlanService: unit -> Result<unit, string>
      /// profile, interface -> "exit=<code>; <text>". Bounded by its own time limit.
      WlanConnect: string * string -> string
      /// Connection name and metric, in the active store. Bounded by its own time limit.
      SetInterfaceMetric: string * InterfaceMetric -> Result<unit, string> }

module SystemActions =
    /// The real actions: WMI, the service control manager and netsh. CHANGE THE SYSTEM.
    /// timeout is the limit WindowsPorts puts on each action. The waits inside an action get
    /// half of it, so that an action that gives up says why before it is abandoned.
    let windows (timeout: TimeSpan) : SystemActions =
        let inner = TimeSpan.FromTicks(max 1L (timeout.Ticks / 2L))

        { EnableDevice = Wmi.enablePnpDevice
          DisableDevice = Wmi.disablePnpDevice
          EnableAdapter = Wmi.enableNetAdapter inner
          RestartAdapter = Wmi.restartNetAdapter inner
          StartWlanService = (fun () -> Wlan.startService inner)
          WlanConnect = (fun (profile, interfaceName) -> Wlan.connect timeout profile interfaceName)
          SetInterfaceMetric = (fun (name, metric) -> Metric.set timeout name metric) }

/// IPorts on Windows (DESIGN.md, section 11): native reads for what the engine observes at every
/// tick, WMI, netsh and COM for what it changes.
///
/// No member throws. A member that can report a failure returns Error. The others return the
/// value the PowerShell controller worked with when a read failed (Absent, false, "", None) and
/// the failure goes to the log as a "PORT:" line. No member blocks for much longer than
/// settings.OperationTimeoutSeconds: slow calls run on a thread of their own and are abandoned at
/// the limit, after which the same target refuses further operations until that thread ends.
/// "PORT:" lines also report an abandoned operation that finally ended, an operation that used
/// more than half of its time limit, and which connections an ICS read examined (when that
/// changes).
///
/// markers, icsSessions and actions replace the real marker key, the real COM sessions and the
/// real actions; tests use them, the service does not pass them.
type WindowsPorts
    (
        settings: Settings,
        logPath: string,
        ?markers: MarkerStore,
        ?icsSessions: IcsSessions,
        ?actions: SystemActions
    ) =
    /// Settings.validate rejects a time limit that is not positive; this only keeps the
    /// constructor from throwing on a value nobody validated.
    let timeout =
        let seconds = settings.OperationTimeoutSeconds

        if Double.IsNaN seconds || seconds <= 0.0 then
            TimeSpan.FromSeconds Settings.defaults.OperationTimeoutSeconds
        else
            TimeSpan.FromSeconds(min seconds 86400.0)

    let log = FileLog logPath
    let portLine (line: string) = log.Write("PORT: " + line)
    let noteSync = obj ()

    /// Failures already written, by member: text and uptime of the last "PORT:" line.
    let noted = Dictionary<string, string * float>()

    /// A failure of a member that has no way to return it: written when it changes, and again
    /// after the interval of the engine's state lines while it lasts.
    let note (key: string) (message: string) =
        lock noteSync (fun () ->
            let now = Uptime.seconds ()

            match noted.TryGetValue key with
            | true, (last, at) when last = message && now - at < settings.StateLogIntervalSeconds -> ()
            | _ ->
                noted.[key] <- (message, now)
                portLine (sprintf "%s failed: %s" key message))

    let cleared (key: string) =
        lock noteSync (fun () -> noted.Remove key |> ignore)

    let store =
        match markers with
        | Some given -> given
        | None -> MarkerStore(MarkerStore.ProductionHive, MarkerStore.ProductionPath)

    let topology = IcsNames.ofSettings settings

    let ics =
        IcsPort(
            (match icsSessions with
             | Some given -> given
             | None -> IcsCom.sessions topology),
            timeout,
            portLine
        )

    /// The connections the last successful ICS read examined, as written to the log.
    let mutable examined: string option = None

    /// Which connections an ICS read examined, written when that changes. The engine disables the
    /// Wi-Fi device only after a read that examined the Wi-Fi connection, and its state lines show
    /// the sharing roles only: this line is where a connection that Windows does not list shows.
    let noteExamined (state: IcsState) =
        try
            let listed = String.Join(", ", state.Listed)

            lock noteSync (fun () ->
                if examined <> Some listed then
                    examined <- Some listed

                    let missing =
                        IcsNames.all topology
                        |> List.filter (fun name -> not (List.contains name state.Listed))

                    let suffix =
                        if List.isEmpty missing then
                            ""
                        else
                            sprintf "; not listed by Windows: [%s]" (String.Join(", ", missing))

                    portLine (sprintf "ICS read examined [%s]%s." listed suffix))
        with _ ->
            ()

    let act =
        match actions with
        | Some given -> given
        | None -> SystemActions.windows timeout

    let gateSync = obj ()
    let gates = Dictionary<string, OperationGate>(StringComparer.OrdinalIgnoreCase)

    /// One gate for each thing that is changed: an operation stuck on one of them does not stop
    /// the others, and never runs twice at once on the same one.
    let gateFor (target: string) : OperationGate =
        lock gateSync (fun () ->
            match gates.TryGetValue target with
            | true, gate -> gate
            | _ ->
                let gate = OperationGate(target, ApartmentState.MTA, portLine)
                gates.[target] <- gate
                gate)

    /// A read without a way to report a failure.
    let observe (key: string) (neutral: 'T) (read: unit -> Result<'T, string>) : 'T =
        let result =
            try
                read ()
            with error ->
                Error(Errors.describe error)

        // Keeping track of what was already written must never cost the value.
        match result with
        | Ok value ->
            (try
                cleared key
             with _ ->
                 ())

            value
        | Error message ->
            (try
                note key message
             with _ ->
                 ())

            neutral

    let attempt (work: unit -> Result<'T, string>) : Result<'T, string> =
        try
            work ()
        with error ->
            Error(Errors.describe error)

    let bounded (target: string) (what: string) (work: unit -> Result<unit, string>) : Result<unit, string> =
        attempt (fun () -> (gateFor target).Run(what, timeout, work))

    /// The targets of the probe. Settings.validate rejects one that does not parse; this only
    /// keeps the constructor from throwing on settings nobody validated.
    let probeTargets =
        settings.ProbeTargets
        |> List.choose (fun text ->
            match ProbeTarget.parse text with
            | Ok target -> Some target
            | Error _ -> None)

    let probeTimeout =
        let seconds = settings.ProbeTimeoutSeconds

        if Double.IsNaN seconds || seconds <= 0.0 then
            TimeSpan.FromSeconds Settings.defaults.ProbeTimeoutSeconds
        else
            TimeSpan.FromSeconds(min seconds 86400.0)

    let wifiDevice = "Wi-Fi device"
    let wlanService = "WLAN service"
    let adapter (name: string) = sprintf "adapter %s" name
    let metricOf (name: string) = sprintf "metric of %s" name

    /// The log of the service, for lines that do not come from the engine.
    member _.LogFile: FileLog = log

    /// The time limit of one operation: settings.OperationTimeoutSeconds.
    member _.OperationTimeout: TimeSpan = timeout

    /// Operations that have been running for at least this long, as "<target> <operation>
    /// (running for <n> s)". Past the time limit these are abandoned operations whose thread
    /// never ended; while one lasts, its target (ICS, the Wi-Fi device, an adapter) refuses every
    /// further operation. Only a restart of the process gets rid of such a thread.
    member _.Stuck(atLeast: TimeSpan) : string list =
        let describe (target: string) (running: (string * TimeSpan) option) : string list =
            match running with
            | Some(what, elapsed) when elapsed >= atLeast ->
                [ sprintf "%s %s (running for %.0f s)" target what elapsed.TotalSeconds ]
            | _ -> []

        let others = lock gateSync (fun () -> List.ofSeq gates.Values)

        describe "ICS" ics.Running
        @ (others |> List.collect (fun gate -> describe gate.Name gate.Running))

    interface IPorts with
        member _.Uptime() : float = Uptime.seconds ()

        member _.AdapterState(name: string) : AdapterState =
            observe (sprintf "AdapterState(%s)" name) Absent (fun () -> IpHlp.adapterState name)

        member _.HasIPv4Gateway(name: string) : bool =
            observe (sprintf "HasIPv4Gateway(%s)" name) false (fun () -> Ok(Gateway.hasIPv4Gateway name))

        member _.WifiDeviceState() : Result<DeviceState, string> =
            attempt (fun () -> CfgMgr.deviceState settings.WifiDeviceInstanceId)

        member _.EnableWifiDevice() : Result<unit, string> =
            bounded wifiDevice "enable" (fun () -> act.EnableDevice settings.WifiDeviceInstanceId)

        member _.DisableWifiDevice() : Result<unit, string> =
            bounded wifiDevice "disable" (fun () -> act.DisableDevice settings.WifiDeviceInstanceId)

        member _.EnableAdapter(name: string) : Result<unit, string> =
            bounded (adapter name) "enable" (fun () -> act.EnableAdapter name)

        member _.RestartAdapter(name: string) : Result<unit, string> =
            bounded (adapter name) "restart" (fun () -> act.RestartAdapter name)

        member _.WlanServiceRunning() : bool =
            observe "WlanServiceRunning" false (fun () -> Ok(Wlan.serviceRunning ()))

        member _.StartWlanService() : Result<unit, string> =
            bounded wlanService "start" act.StartWlanService

        member _.WlanSsid(interfaceName: string) : string =
            observe (sprintf "WlanSsid(%s)" interfaceName) "" (fun () -> Wlan.ssid timeout interfaceName)

        member _.WlanConnect(profile: string, interfaceName: string) : string =
            try
                act.WlanConnect(profile, interfaceName)
            with error ->
                sprintf "exit=none (failed); %s" (Errors.describe error)

        member _.ReadIcs() : Result<IcsState, string> =
            let result = attempt ics.Read

            match result with
            | Ok state -> noteExamined state
            | Error _ -> ()

            result

        member _.EnableIcsRaw(publicName: string, privateName: string) : Result<unit, string> =
            attempt (fun () -> ics.Enable(publicName, privateName))

        member _.DisableIcsRaw() : Result<string list, string> = attempt ics.Disable

        member _.Probe(names: string list) : (string * ProbeOutcome) list =
            try
                Probe.round probeTimeout probeTargets names
            with error ->
                names |> List.map (fun name -> name, ProbeNotSent(Errors.describe error))

        member _.ShareIPv4Subnet(first: string, second: string) : bool =
            // Not known is "the same": the engine then moves nothing.
            observe (sprintf "ShareIPv4Subnet(%s, %s)" first second) true (fun () -> Ok(Probe.shareSubnet first second))

        member _.ReadInterfaceMetric(name: string) : Result<InterfaceMetric, string> =
            // Through a gate, as the other WMI calls: the connection to the provider has no time
            // limit of its own, and the engine thread must not wait for it without one.
            attempt (fun () -> (gateFor (metricOf name)).Run("read", timeout, (fun () -> Metric.read timeout name)))

        member _.SetInterfaceMetric(name: string, metric: InterfaceMetric) : Result<unit, string> =
            bounded (metricOf name) "set" (fun () -> act.SetInterfaceMetric(name, metric))

        member _.LegacyControllerActive() : bool =
            Legacy.controllerActive settings.LegacyLogPath settings.LegacyHeartbeatSeconds DateTime.UtcNow

        member _.GetMarker(name: string) : Result<string option, string> =
            attempt (fun () -> store.Get name)

        member _.SetMarker(name: string, value: string) : Result<unit, string> =
            attempt (fun () -> store.Set(name, value))

        member _.RemoveMarker(name: string) : Result<unit, string> =
            attempt (fun () -> store.Remove name)

        member _.Log(line: string) : unit = log.Write line
