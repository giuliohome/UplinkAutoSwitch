[<Xunit.Collection(UplinkAutoSwitch.Windows.Tests.Support.RegistryCollection)>]
module UplinkAutoSwitch.Windows.Tests.WindowsPortsTests

open System
open System.Collections.Concurrent
open System.Diagnostics
open System.IO
open System.Threading
open Microsoft.Win32
open Xunit
open UplinkAutoSwitch
open UplinkAutoSwitch.Windows
open UplinkAutoSwitch.Windows.Tests.Support

// The composition, with the parts that change the system replaced by functions of the test:
// no device, adapter, service, WLAN connection or ICS setting is touched. The markers go to the
// test's own volatile key under HKCU, the log to the test's own folder.

let private seconds (value: float) : TimeSpan = TimeSpan.FromSeconds value

let private settingsIn (folder: TempFolder) : Settings =
    { TestSettings.settings with
        OperationTimeoutSeconds = 30.0
        LegacyLogPath = folder.File "AutoWiFi.log" }

let private logOf (folder: TempFolder) : string = folder.File "service.log"

let private build
    (folder: TempFolder)
    (key: TestKey)
    (settings: Settings)
    (sessions: IcsSessions)
    (actions: SystemActions)
    : WindowsPorts =
    WindowsPorts(
        settings,
        logOf folder,
        markers = MarkerStore(key.Hive, key.Path),
        icsSessions = sessions,
        actions = actions
    )

/// The lines of the log without their date.
let private logLines (folder: TempFolder) : string list =
    if File.Exists(logOf folder) then
        File.ReadAllLines(logOf folder)
        |> Array.map (fun line ->
            Assert.Matches(@"^\d{4}-\d{2}-\d{2} \d{2}:\d{2}:\d{2} ", line)
            line.Substring 20)
        |> List.ofArray
    else
        []

/// Where and how a function of the test was called.
type private Call =
    { What: string
      Thread: Thread
      Apartment: ApartmentState
      /// Asked while the thread runs: once it has ended it cannot be asked.
      Background: bool }

let private recorder () : ConcurrentQueue<Call> * (string -> unit) =
    let calls = ConcurrentQueue<Call>()

    let note (what: string) =
        let thread = Thread.CurrentThread

        calls.Enqueue
            { What = what
              Thread = thread
              Apartment = thread.GetApartmentState()
              Background = thread.IsBackground }

    calls, note

[<Fact>]
let ``the ICS members run the sessions given, each on an STA thread that is not the caller's`` () =
    within 60.0 (fun () ->
        use folder = new TempFolder()
        use key = new TestKey()
        let calls, note = recorder ()
        let shared = allListed [ "Wi-Fi 9" ] [ "Ethernet_Private" ]

        let sessions: IcsSessions =
            { Read =
                (fun () ->
                    note "read"
                    Ok shared)
              Enable =
                (fun (publicName, privateName) ->
                    note (sprintf "enable %s -> %s" publicName privateName)
                    Ok())
              Disable =
                (fun () ->
                    note "disable"
                    Ok [ "Wi-Fi 9"; "Ethernet_Private" ]) }

        let ports = build folder key (settingsIn folder) sessions forbiddenActions :> IPorts
        Assert.Equal(Ok shared, ports.ReadIcs())
        Assert.Equal(Ok(), ports.EnableIcsRaw("Ethernet_Uplink", "Ethernet_Private"))
        Assert.Equal(Ok [ "Wi-Fi 9"; "Ethernet_Private" ], ports.DisableIcsRaw())

        Assert.Equal<string list>(
            [ "read"; "enable Ethernet_Uplink -> Ethernet_Private"; "disable" ],
            [ for call in calls -> call.What ]
        )

        for call in calls do
            Assert.Equal(ApartmentState.STA, call.Apartment)
            Assert.NotSame(Thread.CurrentThread, call.Thread))

[<Fact>]
let ``an ICS session that fails or throws gives Error, never an exception`` () =
    within 60.0 (fun () ->
        use folder = new TempFolder()
        use key = new TestKey()

        let sessions: IcsSessions =
            { Read = (fun () -> Error "HNetShare.EnumEveryConnection: UnauthorizedAccessException 0x80070005: Access is denied.")
              Enable = (fun _ -> raise (InvalidOperationException "boom"))
              Disable = (fun () -> raise (UnauthorizedAccessException "Access is denied.")) }

        let ports = build folder key (settingsIn folder) sessions forbiddenActions :> IPorts

        Assert.Equal(
            Error "HNetShare.EnumEveryConnection: UnauthorizedAccessException 0x80070005: Access is denied.",
            ports.ReadIcs()
        )

        Assert.Equal(
            Error "InvalidOperationException 0x80131509: boom",
            ports.EnableIcsRaw("Wi-Fi 9", "Ethernet_Private")
        )

        Assert.Equal(Error "UnauthorizedAccessException 0x80070005: Access is denied.", ports.DisableIcsRaw()))

[<Fact>]
let ``the log tells which connections an ICS read examined, once, and again only when that changes`` () =
    within 60.0 (fun () ->
        use folder = new TempFolder()
        use key = new TestKey()
        let answers = ConcurrentQueue<Result<IcsState, string>>()

        let sessions: IcsSessions =
            { forbiddenSessions with
                Read =
                    (fun () ->
                        match answers.TryDequeue() with
                        | true, answer -> answer
                        | _ -> Error "no answer left") }

        let ports = build folder key (settingsIn folder) sessions forbiddenActions :> IPorts

        // A read that did not find the Wi-Fi among the connections Windows enumerates.
        let withoutWifi =
            IcsState.createListed [ "Ethernet_Uplink" ] [ "Ethernet_Private" ] []

        let reads: Result<IcsState, string> list =
            [ Ok allListedOff
              // Other roles, the same connections examined: nothing new to say.
              Ok(allListed [ "Ethernet_Uplink" ] [ "Ethernet_Private" ])
              Error "HNetShare.EnumEveryConnection: COMException 0x800706BA: The RPC server is unavailable."
              // As before the failure: nothing new to say.
              Ok allListedOff
              Ok withoutWifi
              Ok withoutWifi
              Ok allListedOff ]

        for answer in reads do
            answers.Enqueue answer
            // The state itself reaches the engine untouched.
            Assert.Equal(answer, ports.ReadIcs())

        Assert.Equal<string list>(
            [ "PORT: ICS read examined [Ethernet_Private, Ethernet_Uplink, Wi-Fi 9]."
              "PORT: ICS read examined [Ethernet_Private, Ethernet_Uplink]; not listed by Windows: [Wi-Fi 9]."
              "PORT: ICS read examined [Ethernet_Private, Ethernet_Uplink, Wi-Fi 9]." ],
            logLines folder
        ))

[<Fact>]
let ``the device and adapter members call the action for the configured device or the named adapter, on another thread`` () =
    within 60.0 (fun () ->
        use folder = new TempFolder()
        use key = new TestKey()
        let calls, note = recorder ()

        let actions: SystemActions =
            { EnableDevice =
                (fun instanceId ->
                    note ("EnableDevice " + instanceId)
                    Ok())
              DisableDevice =
                (fun instanceId ->
                    note ("DisableDevice " + instanceId)
                    Ok())
              EnableAdapter =
                (fun name ->
                    note ("EnableAdapter " + name)
                    Ok())
              RestartAdapter =
                (fun name ->
                    note ("RestartAdapter " + name)
                    Ok())
              StartWlanService =
                (fun () ->
                    note "StartWlanService"
                    Ok())
              WlanConnect = (fun _ -> forbidden "WlanConnect")
              SetInterfaceMetric = (fun _ -> forbidden "SetInterfaceMetric") }

        let settings =
            { settingsIn folder with
                WifiDeviceInstanceId = @"PCI\VEN_TEST&DEV_0001\1&2&3" }

        let ports = build folder key settings forbiddenSessions actions :> IPorts
        Assert.Equal(Ok(), ports.EnableWifiDevice())
        Assert.Equal(Ok(), ports.DisableWifiDevice())
        Assert.Equal(Ok(), ports.EnableAdapter "Wi-Fi 9")
        Assert.Equal(Ok(), ports.RestartAdapter "Ethernet_Private")
        Assert.Equal(Ok(), ports.StartWlanService())

        Assert.Equal<string list>(
            [ @"EnableDevice PCI\VEN_TEST&DEV_0001\1&2&3"
              @"DisableDevice PCI\VEN_TEST&DEV_0001\1&2&3"
              "EnableAdapter Wi-Fi 9"
              "RestartAdapter Ethernet_Private"
              "StartWlanService" ],
            [ for call in calls -> call.What ]
        )

        for call in calls do
            Assert.NotSame(Thread.CurrentThread, call.Thread)
            Assert.True call.Background
            Assert.Equal(ApartmentState.MTA, call.Apartment)

        // Nothing went wrong, so the ports had nothing to say in the log.
        Assert.Empty(logLines folder))

[<Fact>]
let ``the result of an action passes through, and an action that throws gives Error, never an exception`` () =
    within 60.0 (fun () ->
        use folder = new TempFolder()
        use key = new TestKey()

        let actions: SystemActions =
            { EnableDevice = (fun _ -> Error "Win32_PnPEntity.Enable(X) -> ReturnValue 5 (0x00000005)")
              DisableDevice = (fun _ -> raise (UnauthorizedAccessException "Access is denied."))
              EnableAdapter = (fun _ -> Error "MSFT_NetAdapter.Enable(Wi-Fi 9): no adapter has that name")
              RestartAdapter = (fun _ -> raise (InvalidOperationException "boom"))
              StartWlanService = (fun () -> Error "starting WlanSvc: Win32 error 1058: The service cannot be started.")
              WlanConnect = (fun _ -> raise (InvalidOperationException "no netsh"))
              SetInterfaceMetric = (fun _ -> Error "netsh exit=1; The parameter is incorrect.") }

        let ports = build folder key (settingsIn folder) forbiddenSessions actions :> IPorts
        Assert.Equal(Error "Win32_PnPEntity.Enable(X) -> ReturnValue 5 (0x00000005)", ports.EnableWifiDevice())
        Assert.Equal(Error "UnauthorizedAccessException 0x80070005: Access is denied.", ports.DisableWifiDevice())
        Assert.Equal(Error "MSFT_NetAdapter.Enable(Wi-Fi 9): no adapter has that name", ports.EnableAdapter "Wi-Fi 9")
        Assert.Equal(Error "InvalidOperationException 0x80131509: boom", ports.RestartAdapter "Ethernet_Private")

        Assert.Equal(
            Error "starting WlanSvc: Win32 error 1058: The service cannot be started.",
            ports.StartWlanService()
        )

        Assert.Equal(
            "exit=none (failed); InvalidOperationException 0x80131509: no netsh",
            ports.WlanConnect("HomeNet-0042", "Wi-Fi 9")
        ))

[<Fact>]
let ``a connection request hands the profile and the interface to the action and returns its text`` () =
    use folder = new TempFolder()
    use key = new TestKey()
    let asked = ConcurrentQueue<string * string>()

    let actions: SystemActions =
        { forbiddenActions with
            WlanConnect =
                (fun (profile, interfaceName) ->
                    asked.Enqueue((profile, interfaceName))
                    "exit=0; Connection request was completed successfully.") }

    let ports = build folder key (settingsIn folder) forbiddenSessions actions :> IPorts

    Assert.Equal(
        "exit=0; Connection request was completed successfully.",
        ports.WlanConnect("HomeNet-0042", "Wi-Fi 9")
    )

    Assert.Equal<(string * string) list>([ ("HomeNet-0042", "Wi-Fi 9") ], List.ofSeq asked)

[<Fact>]
let ``an action slower than the time limit gives Error; its target refuses operations until it ends; the other targets keep working`` () =
    within 120.0 (fun () ->
        use folder = new TempFolder()
        use key = new TestKey()
        let release = new ManualResetEventSlim(false)
        let enables = Counter()
        let restarts = Counter()

        let actions: SystemActions =
            { forbiddenActions with
                DisableDevice =
                    (fun _ ->
                        // Stands for a Win32_PnPEntity.Disable that hangs inside Windows.
                        release.Wait(seconds 90.0) |> ignore
                        Ok())
                EnableDevice =
                    (fun _ ->
                        enables.Increment()
                        Ok())
                RestartAdapter =
                    (fun _ ->
                        restarts.Increment()
                        Ok()) }

        let sessions: IcsSessions =
            { forbiddenSessions with
                Read = (fun () -> Ok allListedOff) }

        let settings =
            { settingsIn folder with
                OperationTimeoutSeconds = 3.0 }

        let composed = build folder key settings sessions actions
        let ports = composed :> IPorts
        Assert.Equal(seconds 3.0, composed.OperationTimeout)
        Assert.Empty(composed.Stuck TimeSpan.Zero)

        try
            let clock = Stopwatch.StartNew()
            Assert.Equal(Error "Wi-Fi device disable still running after 3 s: abandoned", ports.DisableWifiDevice())
            Assert.InRange(clock.Elapsed.TotalSeconds, 2.9, 60.0)

            // The same device: refused at once, and the action does not start.
            clock.Restart()
            Assert.Equal(Error "previous Wi-Fi device operation still running (disable)", ports.EnableWifiDevice())
            Assert.Equal(Error "previous Wi-Fi device operation still running (disable)", ports.DisableWifiDevice())
            Assert.InRange(clock.Elapsed.TotalSeconds, 0.0, 2.9)
            Assert.Equal(0, enables.Value)

            // Other targets are not held up by it.
            Assert.Equal(Ok(), ports.RestartAdapter "Ethernet_Private")
            Assert.Equal(1, restarts.Value)
            Assert.Equal(Ok allListedOff, ports.ReadIcs())

            // The host can see what is stuck.
            let stuck: string = Assert.Single(composed.Stuck(seconds 2.0) :> seq<string>)
            Assert.Matches(@"^Wi-Fi device disable \(running for \d+ s\)$", stuck)
            Assert.Empty(composed.Stuck(TimeSpan.FromHours 1.0))

            release.Set()
            Assert.True(waitUntil 30.0 (fun () -> List.isEmpty (composed.Stuck TimeSpan.Zero)))
            Assert.Equal(Ok(), ports.EnableWifiDevice())
            Assert.Equal(1, enables.Value)

            // The late end of the abandoned action is in the log.
            Assert.True(
                waitUntil 30.0 (fun () ->
                    logLines folder
                    |> List.exists (fun line ->
                        line.StartsWith "PORT: Wi-Fi device disable, abandoned after 3 s, ended after "
                        && line.EndsWith ": it succeeded."))
            )
        finally
            release.Set())

[<Fact>]
let ``each adapter has its own gate: one that hangs does not hold up another`` () =
    within 120.0 (fun () ->
        use folder = new TempFolder()
        use key = new TestKey()
        let release = new ManualResetEventSlim(false)

        let actions: SystemActions =
            { forbiddenActions with
                RestartAdapter =
                    (fun name ->
                        if name = "Ethernet_Private" then
                            release.Wait(seconds 90.0) |> ignore

                        Ok())
                EnableAdapter = (fun _ -> Ok()) }

        let settings =
            { settingsIn folder with
                OperationTimeoutSeconds = 0.3 }

        let ports = build folder key settings forbiddenSessions actions :> IPorts

        try
            Assert.Equal(
                Error "adapter Ethernet_Private restart still running after 0.3 s: abandoned",
                ports.RestartAdapter "Ethernet_Private"
            )

            // The same adapter, whatever the case of its name and whatever the operation.
            Assert.Equal(
                Error "previous adapter Ethernet_Private operation still running (restart)",
                ports.EnableAdapter "ethernet_private"
            )

            Assert.Equal(Ok(), ports.EnableAdapter "Wi-Fi 9")
            Assert.Equal(Ok(), ports.RestartAdapter "Wi-Fi 9")
        finally
            release.Set())

[<Fact>]
let ``an ICS session that never ends is listed as stuck`` () =
    within 120.0 (fun () ->
        use folder = new TempFolder()
        use key = new TestKey()
        let release = new ManualResetEventSlim(false)

        let sessions: IcsSessions =
            { forbiddenSessions with
                Enable =
                    (fun _ ->
                        release.Wait(seconds 90.0) |> ignore
                        Ok()) }

        let settings =
            { settingsIn folder with
                OperationTimeoutSeconds = 0.3 }

        let composed = build folder key settings sessions forbiddenActions
        let ports = composed :> IPorts

        try
            Assert.Equal(
                Error "ICS enable still running after 0.3 s: abandoned",
                ports.EnableIcsRaw("Wi-Fi 9", "Ethernet_Private")
            )

            Assert.Equal(Error "previous ICS operation still running (enable)", ports.ReadIcs())
            Assert.Equal(Error "previous ICS operation still running (enable)", ports.DisableIcsRaw())
            let stuck: string = Assert.Single(composed.Stuck TimeSpan.Zero :> seq<string>)
            Assert.Matches(@"^ICS enable \(running for \d+ s\)$", stuck)
        finally
            release.Set())

[<Fact>]
let ``markers go to the volatile key and come back, as text`` () =
    use folder = new TempFolder()
    use key = new TestKey()
    let ports = build folder key (settingsIn folder) forbiddenSessions forbiddenActions :> IPorts
    Assert.Equal(Ok None, ports.GetMarker MarkerNames.ShutdownConfirmedAt)
    Assert.False(key.Exists())
    Assert.Equal(Ok(), ports.SetMarker(MarkerNames.ShutdownConfirmedAt, "48123.5"))
    Assert.Equal(Ok(Some "48123.5"), ports.GetMarker MarkerNames.ShutdownConfirmedAt)

    (use opened = key.OpenReadOnly()
     Assert.Equal(Ok true, KeyFlags.isVolatile opened))

    // A second composition, as after a restart of the service, finds it.
    let restarted = build folder key (settingsIn folder) forbiddenSessions forbiddenActions :> IPorts
    Assert.Equal(Ok(Some "48123.5"), restarted.GetMarker MarkerNames.ShutdownConfirmedAt)
    Assert.Equal(Ok(), restarted.RemoveMarker MarkerNames.ShutdownConfirmedAt)
    Assert.Equal(Ok None, ports.GetMarker MarkerNames.ShutdownConfirmedAt)
    // Removing a marker that is not there is not a failure.
    Assert.Equal(Ok(), restarted.RemoveMarker MarkerNames.ShutdownConfirmedAt)
    Assert.Empty(logLines folder)

[<Fact>]
let ``a marker that cannot be read, written or removed never throws: the failure is returned to the engine`` () =
    use folder = new TempFolder()
    use key = new TestKey()
    // The key exists, with a marker in it, but its volatility cannot be told.
    Assert.Equal(Ok(), MarkerStore(key.Hive, key.Path).Set(MarkerNames.Paused, "1"))

    let undecided =
        MarkerStore(key.Hive, key.Path, (fun (_: RegistryKey) -> Error "NtQueryKey(KeyFlagsInformation) -> NTSTATUS 0xC0000022"))

    let ports =
        WindowsPorts(settingsIn folder, logOf folder, markers = undecided, icsSessions = forbiddenSessions, actions = forbiddenActions)
        :> IPorts

    let reason =
        sprintf
            "cannot tell whether HKCU\\%s is volatile: NtQueryKey(KeyFlagsInformation) -> NTSTATUS 0xC0000022"
            key.Path

    // "Unreadable" is not "not set": the engine decides what an unreadable marker means, and it
    // is the engine that logs it (DESIGN.md, section 9.5).
    Assert.Equal(Error reason, ports.GetMarker MarkerNames.Paused)
    Assert.Equal(Error reason, ports.GetMarker MarkerNames.Paused)
    Assert.Equal(Error reason, ports.SetMarker(MarkerNames.ManualOff, "1"))
    Assert.Equal(Error reason, ports.RemoveMarker MarkerNames.Paused)
    Assert.Empty(logLines folder)

[<Fact>]
let ``Log appends dated lines to the log file, in order`` () =
    use folder = new TempFolder()
    use key = new TestKey()
    let composed = build folder key (settingsIn folder) forbiddenSessions forbiddenActions
    let ports = composed :> IPorts
    ports.Log "Engine 1.0.0 started; uptime=120 s."
    ports.Log "STATE: Ethernet Up; Wi-Fi disabled (PnP 22)."
    composed.LogFile.Write "a line of the host"

    Assert.Equal<string list>(
        [ "Engine 1.0.0 started; uptime=120 s."
          "STATE: Ethernet Up; Wi-Fi disabled (PnP 22)."
          "a line of the host" ],
        logLines folder
    )

    Assert.Equal(logOf folder, composed.LogFile.Path)

[<Fact>]
let ``the PowerShell controller counts as active while its log is being written`` () =
    use folder = new TempFolder()
    use key = new TestKey()
    let settings = settingsIn folder
    let ports = build folder key settings forbiddenSessions forbiddenActions :> IPorts
    // No log at all.
    Assert.False(ports.LegacyControllerActive())
    // Written just now.
    File.WriteAllText(settings.LegacyLogPath, "2026-11-28 21:00:00 STATE: Ethernet Up; Wi-Fi disabled (PnP 22).\r\n")
    Assert.True(ports.LegacyControllerActive())
    // Written ten minutes ago: more than the 150 s of the settings.
    File.SetLastWriteTimeUtc(settings.LegacyLogPath, DateTime.UtcNow.AddMinutes -10.0)
    Assert.False(ports.LegacyControllerActive())

[<Theory>]
[<InlineData(0.0)>]
[<InlineData(-5.0)>]
[<InlineData(Double.NaN)>]
let ``a time limit that is not positive does not make the composition throw: the default limit is used`` (limit: float) =
    use folder = new TempFolder()
    use key = new TestKey()

    let settings =
        { settingsIn folder with
            OperationTimeoutSeconds = limit }

    let composed = build folder key settings forbiddenSessions forbiddenActions
    Assert.Equal(seconds 20.0, composed.OperationTimeout)

[<Fact>]
let ``a log that cannot be written disturbs no member`` () =
    within 60.0 (fun () ->
        use folder = new TempFolder()
        use key = new TestKey()
        let nowhere = Path.Combine(folder.Path, "missing", "service.log")

        let sessions: IcsSessions =
            { forbiddenSessions with
                Read = (fun () -> Error "no ICS") }

        let ports =
            WindowsPorts(
                settingsIn folder,
                nowhere,
                markers = MarkerStore(key.Hive, key.Path, (fun (_: RegistryKey) -> Error "no proof")),
                icsSessions = sessions,
                actions = forbiddenActions
            )
            :> IPorts

        ports.Log "nobody will read this"
        Assert.Equal(Error "no ICS", ports.ReadIcs())

        // The key was never created: there is nothing to prove, and nothing is set.
        Assert.Equal(Ok None, ports.GetMarker MarkerNames.Paused)

        Assert.True(ports.Uptime() > 0.0)

        // A read that succeeds has a line to write about what it examined: that cannot be written
        // either, and the state arrives all the same.
        let reading =
            WindowsPorts(
                settingsIn folder,
                nowhere,
                markers = MarkerStore(key.Hive, key.Path, (fun (_: RegistryKey) -> Error "no proof")),
                icsSessions =
                    { forbiddenSessions with
                        Read = (fun () -> Ok allListedOff) },
                actions = forbiddenActions
            )
            :> IPorts

        Assert.Equal(Ok allListedOff, reading.ReadIcs())
        Assert.False(Directory.Exists(Path.Combine(folder.Path, "missing"))))

[<Fact>]
let ``with no override the composition uses the key of the service and the real sessions, and creating it touches nothing`` () =
    use folder = new TempFolder()
    // Only constructed: no member that changes anything is called.
    let composed = WindowsPorts(settingsIn folder, logOf folder)
    Assert.Equal(seconds 30.0, composed.OperationTimeout)
    Assert.Empty(composed.Stuck TimeSpan.Zero)
    Assert.False(File.Exists(logOf folder))
