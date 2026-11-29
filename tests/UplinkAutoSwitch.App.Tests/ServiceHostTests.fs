/// The host of the service: the lifetime that tells a service STOP from a Windows SHUTDOWN, the
/// hosted service that starts and stops the composition, and the fatal path. The service
/// behind the host is a stand-in that records, or the real composition on stand-in ports and a
/// random pipe name. What the Service Control Manager does on its own thread is done here by
/// calling the protected callbacks of ServiceBase.
module UplinkAutoSwitch.App.Tests.ServiceHostTests

open System
open System.Collections.Generic
open System.IO
open System.Reflection
open System.ServiceProcess
open System.Threading
open Microsoft.Extensions.DependencyInjection
open Microsoft.Extensions.Hosting
open Microsoft.Extensions.Hosting.Internal
open Microsoft.Extensions.Hosting.WindowsServices
open Microsoft.Extensions.Logging
open Microsoft.Extensions.Logging.Abstractions
open Microsoft.Extensions.Options
open Xunit
open UplinkAutoSwitch
open UplinkAutoSwitch.App
open UplinkAutoSwitch.Ipc
open UplinkAutoSwitch.Windows
open UplinkAutoSwitch.App.Tests.Support

/// What the thread of the Service Control Manager does: a protected callback of ServiceBase,
/// through virtual dispatch.
let private control (service: ServiceBase) (name: string) : unit =
    typeof<ServiceBase>
        .GetMethod(name, BindingFlags.Instance ||| BindingFlags.NonPublic)
        .Invoke(service, [||])
    |> ignore

/// A service that records what the host does with it.
type private RecordingCore(calls: LineCapture, start: unit -> Result<unit, string>) =
    interface IServiceCore with
        member _.Start() : Result<unit, string> =
            calls.Write "start"
            start ()

        member _.SystemShutdown(limit: TimeSpan) : bool =
            calls.Write(sprintf "system-shutdown %g" limit.TotalSeconds)
            true

        member _.Stop(pipeLimit: TimeSpan, engineLimit: TimeSpan) : bool =
            calls.Write(sprintf "stop %g %g" pipeLimit.TotalSeconds engineLimit.TotalSeconds)
            true

/// The exit codes the host asked for. The test host is never exited.
type private Exits() =
    let gate = obj ()
    let codes = List<int>()
    member _.Request(code: int) : unit = lock gate (fun () -> codes.Add code)
    member _.Codes: int list = lock gate (fun () -> List.ofSeq codes)

let private partsWith (log: LineCapture) (exits: Exits) (create: (string -> unit) -> IServiceCore) : HostParts =
    { ServiceName = "UplinkAutoSwitchTest"
      CreateCore = create
      Exit = exits.Request
      Log = log.Write
      StartNotes = []
      // The simulated control waits this long for a host it never started: keep it short.
      Limits =
        { StopLimits.defaults with
            Host = TimeSpan.FromSeconds 1.0 } }

/// Builds and starts a console host around the parts; it is stopped and disposed when the test ends.
let private startHost (scope: Scope) (parts: HostParts) : IHost =
    let host = ServiceHost.build parts false

    scope.Defer(fun () ->
        try
            host.StopAsync(TimeSpan.FromSeconds 5.0).Wait(TimeSpan.FromSeconds 10.0) |> ignore
        finally
            host.Dispose())

    host.Start()
    host

/// Sends the host a control as the Service Control Manager would, and waits until it stopped.
let private stopByControl (scope: Scope) (host: IHost) (controlName: string) : unit =
    let lifetime = ActivatorUtilities.CreateInstance<ShutdownAwareLifetime>(host.Services)
    scope.Defer(fun () -> lifetime.Dispose())
    // The control arrives on a thread of its own and returns when the host has stopped.
    let manager =
        Thread((fun () -> control lifetime controlName), IsBackground = true, Name = "simulated manager")

    manager.Start()
    host.WaitForShutdown()
    Assert.True(manager.Join(TimeSpan.FromSeconds 10.0), "the control returned")

// ---- the reason of a stop ------------------------------------------------------------------

[<Fact>]
let ``the first reason to stop stays`` () =
    let signal = StopSignal()
    Assert.Equal(StopReason.NotStopping, signal.Reason)
    Assert.True(signal.TrySet StopReason.SystemShutdown)
    Assert.False(signal.TrySet StopReason.ServiceStop)
    Assert.False(signal.TrySet StopReason.ConsoleOrHost)
    Assert.Equal(StopReason.SystemShutdown, signal.Reason)

let private lifetimeFor (signal: StopSignal) (application: IHostApplicationLifetime) : ShutdownAwareLifetime =
    new ShutdownAwareLifetime(
        HostingEnvironment(EnvironmentName = "Test", ContentRootPath = AppContext.BaseDirectory),
        application,
        NullLoggerFactory.Instance,
        Options.Create(HostOptions(ShutdownTimeout = TimeSpan.FromMilliseconds 100.0)),
        Options.Create(WindowsServiceLifetimeOptions(ServiceName = "UplinkAutoSwitch")),
        signal
    )

[<Fact>]
let ``a Windows shutdown is recorded before the application is told to stop`` () =
    within 30.0 (fun _ ->
        let signal = StopSignal()
        let application = new ApplicationLifetime(NullLogger<ApplicationLifetime>.Instance)
        let seen = ref StopReason.NotStopping
        application.ApplicationStopping.Register(fun () -> seen.Value <- signal.Reason) |> ignore
        use lifetime = lifetimeFor signal application
        Assert.True(lifetime.CanShutdown && lifetime.CanStop)
        control lifetime "OnShutdown"
        Assert.True application.ApplicationStopping.IsCancellationRequested
        Assert.Equal(StopReason.SystemShutdown, seen.Value))

[<Fact>]
let ``a service stop is recorded before the application is told to stop`` () =
    within 30.0 (fun _ ->
        let signal = StopSignal()
        let application = new ApplicationLifetime(NullLogger<ApplicationLifetime>.Instance)
        let seen = ref StopReason.NotStopping
        application.ApplicationStopping.Register(fun () -> seen.Value <- signal.Reason) |> ignore
        use lifetime = lifetimeFor signal application
        control lifetime "OnStop"
        Assert.True application.ApplicationStopping.IsCancellationRequested
        Assert.Equal(StopReason.ServiceStop, seen.Value))

[<Fact>]
let ``a stop that arrives during a shutdown does not make it an ordinary stop`` () =
    within 30.0 (fun _ ->
        let signal = StopSignal()
        let application = new ApplicationLifetime(NullLogger<ApplicationLifetime>.Instance)
        use lifetime = lifetimeFor signal application
        control lifetime "OnShutdown"
        control lifetime "OnStop"
        Assert.Equal(StopReason.SystemShutdown, signal.Reason))

[<Fact>]
let ``under the Service Control Manager the host has one lifetime, the one that tells stop from shutdown`` () =
    let builder = Host.CreateEmptyApplicationBuilder(HostApplicationBuilderSettings())
    builder.Services.AddSingleton<StopSignal>(StopSignal()) |> ignore
    ServiceHost.registerShutdownAwareLifetime "UplinkAutoSwitch" builder.Services
    // Built, never started: started outside the Service Control Manager it would only fail.
    use host = builder.Build()
    let lifetimes = host.Services.GetServices<IHostLifetime>() |> List.ofSeq
    let lifetime = Assert.IsType<ShutdownAwareLifetime>(Assert.Single lifetimes)
    Assert.Equal("UplinkAutoSwitch", lifetime.ServiceName)
    Assert.True(lifetime.CanShutdown && lifetime.CanStop)

[<Fact>]
let ``in a console the host keeps the console lifetime and the limits it was given`` () =
    let log = LineCapture()
    let exits = Exits()
    let calls = LineCapture()

    use host =
        ServiceHost.build (partsWith log exits (fun _ -> RecordingCore(calls, (fun () -> Ok())) :> IServiceCore)) false

    Assert.Equal("ConsoleLifetime", host.Services.GetRequiredService<IHostLifetime>().GetType().Name)

    Assert.Equal(
        TimeSpan.FromSeconds 1.0,
        host.Services.GetRequiredService<IOptions<HostOptions>>().Value.ShutdownTimeout
    )

    // Nothing was composed yet: that happens when the host starts.
    Assert.Empty calls.Lines

[<Fact>]
let ``the limits of a stop: two seconds for the shutdown notice, and a whole shutdown well inside what Windows leaves`` () =
    let limits = StopLimits.defaults
    Assert.Equal(TimeSpan.FromSeconds 2.0, limits.SystemShutdown)
    // The service is told 3 to 7 s before Windows is gone.
    Assert.True(limits.SystemShutdown + limits.PipeAtShutdown + limits.EngineAtShutdown <= TimeSpan.FromSeconds 3.0)
    // An ordinary stop fits in the limit of the host, and that in the 30 s an update waits.
    Assert.True(limits.PipeAtStop + limits.EngineAtStop < limits.Host)
    Assert.True(limits.Host < TimeSpan.FromSeconds 30.0)

// ---- start and stop ------------------------------------------------------------------------

[<Fact>]
let ``Windows shutdown: the engine is told first, with the two second limit, then everything stops`` () =
    within 60.0 (fun scope ->
        let log = LineCapture()
        let exits = Exits()
        let calls = LineCapture()

        let host =
            startHost scope (partsWith log exits (fun _ -> RecordingCore(calls, (fun () -> Ok())) :> IServiceCore))

        Assert.Equal<string list>([ "start" ], calls.Lines)
        stopByControl scope host "OnShutdown"
        Assert.Equal<string list>([ "start"; "system-shutdown 2"; "stop 0.5 0.5" ], calls.Lines)
        Assert.Empty exits.Codes
        Assert.True(log.IndexOf "UplinkAutoSwitchTest started." >= 0, log.Text)
        Assert.True(log.IndexOf "UplinkAutoSwitchTest stopped (Windows is shutting down)." >= 0, log.Text))

[<Fact>]
let ``service stop: everything stops and the engine is not told of any shutdown`` () =
    within 60.0 (fun scope ->
        let log = LineCapture()
        let exits = Exits()
        let calls = LineCapture()

        let host =
            startHost scope (partsWith log exits (fun _ -> RecordingCore(calls, (fun () -> Ok())) :> IServiceCore))

        stopByControl scope host "OnStop"
        Assert.Equal<string list>([ "start"; "stop 2 15" ], calls.Lines)
        Assert.Empty exits.Codes
        Assert.True(log.IndexOf "UplinkAutoSwitchTest stopped (the service was stopped)." >= 0, log.Text))

[<Fact>]
let ``a host stopped from a console stops like a service stop`` () =
    within 60.0 (fun scope ->
        let log = LineCapture()
        let exits = Exits()
        let calls = LineCapture()

        let host =
            startHost scope (partsWith log exits (fun _ -> RecordingCore(calls, (fun () -> Ok())) :> IServiceCore))

        host.StopAsync(TimeSpan.FromSeconds 5.0).Wait()
        Assert.Equal<string list>([ "start"; "stop 2 15" ], calls.Lines)
        Assert.Empty exits.Codes
        Assert.True(log.IndexOf "UplinkAutoSwitchTest stopped (the host was stopped)." >= 0, log.Text))

[<Fact>]
let ``what was found wrong before the start is logged when the host starts`` () =
    within 60.0 (fun scope ->
        let log = LineCapture()
        let exits = Exits()
        let calls = LineCapture()

        let parts =
            { partsWith log exits (fun _ -> RecordingCore(calls, (fun () -> Ok())) :> IServiceCore) with
                StartNotes =
                    [ LogLevel.Error, "log file disabled, its folder is not safe: C:\\x: BUILTIN\\Users can write"
                      LogLevel.Warning, "unsafe permissions"
                      LogLevel.Information, "UplinkAutoSwitch 1.0.0; pipe UplinkAutoSwitch" ] }

        startHost scope parts |> ignore
        let error = log.IndexOf "HOST ERROR: log file disabled, its folder is not safe: C:\\x: BUILTIN\\Users can write"
        let warning = log.IndexOf "HOST WARNING: unsafe permissions"
        let information = log.IndexOf "HOST: UplinkAutoSwitch 1.0.0; pipe UplinkAutoSwitch"
        let started = log.IndexOf "HOST: UplinkAutoSwitchTest started."
        Assert.True(error >= 0 && error < warning && warning < information && information < started, log.Text))

// ---- fatal errors --------------------------------------------------------------------------

[<Fact>]
let ``a service that cannot start is fatal: logged, and exit code 1 is requested`` () =
    within 60.0 (fun scope ->
        let log = LineCapture()
        let exits = Exits()
        let calls = LineCapture()

        let refuse () : Result<unit, string> =
            Error "the pipe name 'UplinkAutoSwitch' is already in use by another process, or creating it was denied: Access to the path is denied."

        let host =
            startHost scope (partsWith log exits (fun _ -> RecordingCore(calls, refuse) :> IServiceCore))

        Assert.Equal<int list>([ 1 ], exits.Codes)

        Assert.True(
            log.IndexOf
                "HOST CRITICAL: FATAL: UplinkAutoSwitchTest cannot start: the pipe name 'UplinkAutoSwitch' is already in use by another process"
            >= 0,
            log.Text
        )

        Assert.True(log.IndexOf "Exiting with code 1 so that the Service Control Manager starts the service again." >= 0)
        Assert.True(log.IndexOf "UplinkAutoSwitchTest started." < 0, "a service that did not start does not say it did")
        // The real exit never returns; here it does, and stopping what did not start is harmless.
        host.StopAsync(TimeSpan.FromSeconds 5.0).Wait()
        Assert.Equal<int list>([ 1 ], exits.Codes))

[<Fact>]
let ``an exception while the service is composed is fatal: logged, and exit code 1 is requested`` () =
    within 60.0 (fun scope ->
        let log = LineCapture()
        let exits = Exits()

        let host =
            startHost scope (partsWith log exits (fun _ -> raise (InvalidOperationException "the ports cannot be created (test)")))

        Assert.Equal<int list>([ 1 ], exits.Codes)

        Assert.True(
            log.IndexOf
                "FATAL: UplinkAutoSwitchTest failed while starting: InvalidOperationException: the ports cannot be created (test)."
            >= 0,
            log.Text
        )

        host.StopAsync(TimeSpan.FromSeconds 5.0).Wait())

[<Fact>]
let ``a service that reports later that it cannot go on is fatal: exit code 1 is requested, once`` () =
    within 60.0 (fun scope ->
        let log = LineCapture()
        let exits = Exits()
        let calls = LineCapture()
        let report: (string -> unit) ref = ref ignore

        let create (fatal: string -> unit) : IServiceCore =
            report.Value <- fatal
            RecordingCore(calls, (fun () -> Ok())) :> IServiceCore

        startHost scope (partsWith log exits create) |> ignore
        Assert.Empty exits.Codes
        // From another thread, as the engine thread or the watchdog would.
        let reporter =
            Thread(
                (fun () ->
                    report.Value "the engine thread reported 5 errors within 60 s, the last one: tick failed: boom"
                    report.Value "operation(s) that never ended: ICS read (running for 130 s)"),
                IsBackground = true
            )

        reporter.Start()
        Assert.True(reporter.Join(TimeSpan.FromSeconds 10.0))
        Assert.Equal<int list>([ 1 ], exits.Codes)

        Assert.True(
            log.IndexOf "HOST CRITICAL: FATAL: the engine thread reported 5 errors within 60 s, the last one: tick failed: boom"
            >= 0,
            log.Text
        ))

[<Fact>]
let ``an exit function that throws does not make the fatal path throw`` () =
    within 60.0 (fun scope ->
        let log = LineCapture()
        let calls = LineCapture()

        let parts =
            { partsWith log (Exits()) (fun _ -> RecordingCore(calls, (fun () -> Error "no")) :> IServiceCore) with
                Exit = (fun _ -> failwith "exit failed (test)") }

        startHost scope parts |> ignore
        Assert.True(log.IndexOf "FATAL: UplinkAutoSwitchTest cannot start: no" >= 0, log.Text))

// ---- the real composition behind the host --------------------------------------------------

let private settings: Settings =
    { TestSettings.settings with
        TickSeconds = 0.05
        AllowedUserSids = [ Me.sid ] }

/// The parts of a host whose service is the real composition on stand-in ports.
let private composedParts (log: LineCapture) (exits: Exits) (ports: FakePorts) (pipeName: string) : HostParts =
    partsWith log exits (fun fatal ->
        let options =
            { ServiceCore.options ports settings pipeName with
                ServerSidForTests = Some Me.sid }

        let core = ServiceCore.createWith ports options log.Write
        core.Fatal.Add fatal
        core :> IServiceCore)

let private isAnswered (pipeName: string) : bool =
    match PipeClient.request pipeName (seconds 10.0) Status with
    | Ok response -> response.Ok
    | Error _ -> false

[<Fact>]
let ``composed service, Windows shutdown: the engine is told that Windows shuts down before the pipe stops`` () =
    within 60.0 (fun scope ->
        let log = LineCapture()
        let exits = Exits()
        let ports = FakePorts(log.Write)
        ports.ShareCable()
        let pipeName = newPipeName ()
        let host = startHost scope (composedParts log exits ports pipeName)
        Assert.True(isAnswered pipeName, "a status request through the real pipe client is answered ok")
        Assert.True(eventually 5000 (fun () -> ports.AdapterReads > 0))

        stopByControl scope host "OnShutdown"

        let told = log.IndexOf "SHUTDOWN: Windows is shutting down; ICS left as it is"
        let stopping = log.IndexOf "PIPE: stopping"
        Assert.True(told >= 0, log.Text)
        Assert.True(stopping >= 0, log.Text)
        Assert.True(told < stopping, log.Text)
        // By default the shutdown leaves ICS alone: a change cut short could leave it half configured.
        Assert.Equal(0, ports.IcsChanges)
        Assert.True(IcsState.isOn ports.Ics)
        Assert.Equal(Error PipeClientError.NotRunning, PipeClient.request pipeName (seconds 5.0) Status)
        Assert.Empty exits.Codes)

[<Fact>]
let ``composed service, service stop: the pipe and the engine stop, ICS is left alone, no shutdown notice`` () =
    within 60.0 (fun scope ->
        let log = LineCapture()
        let exits = Exits()
        let ports = FakePorts(log.Write)
        ports.ShareCable()
        let pipeName = newPipeName ()
        let host = startHost scope (composedParts log exits ports pipeName)
        Assert.True(isAnswered pipeName)
        Assert.True(eventually 5000 (fun () -> ports.AdapterReads > 0))

        stopByControl scope host "OnStop"

        Assert.True(log.IndexOf "PIPE: stopped." >= 0, log.Text)
        Assert.True(log.IndexOf "SHUTDOWN:" < 0, log.Text)
        Assert.Equal(0, ports.IcsChanges)
        Assert.True(IcsState.isOn ports.Ics)
        let reads = ports.AdapterReads
        Thread.Sleep 300
        Assert.Equal(reads, ports.AdapterReads)
        Assert.Equal(Error PipeClientError.NotRunning, PipeClient.request pipeName (seconds 5.0) Status)
        Assert.Empty exits.Codes)

[<Fact>]
let ``composed service, the pipe name is owned by another process: fatal, exit code 1, and the engine never ticks`` () =
    within 60.0 (fun scope ->
        let pipeName = newPipeName ()

        startPipeServer scope (testPipeOptions pipeName) (ScriptedHandler(fun _ -> Response.ok "squatter"))
        |> ignore

        let log = LineCapture()
        let exits = Exits()
        let ports = FakePorts(log.Write)
        startHost scope (composedParts log exits ports pipeName) |> ignore
        Assert.Equal<int list>([ 1 ], exits.Codes)

        Assert.True(
            log.IndexOf(sprintf "FATAL: UplinkAutoSwitchTest cannot start: the pipe name '%s' is already in use by another process" pipeName)
            >= 0,
            log.Text
        )

        Thread.Sleep 300
        Assert.Equal(0, ports.AdapterReads))

[<Fact>]
let ``composed service, an engine that keeps failing: fatal, exit code 1`` () =
    within 60.0 (fun scope ->
        let log = LineCapture()
        let exits = Exits()
        let ports = FakePorts(log.Write)
        startHost scope (composedParts log exits ports (newPipeName ())) |> ignore
        Assert.True(eventually 5000 (fun () -> ports.AdapterReads > 0))
        Assert.Empty exits.Codes
        ports.FailClock <- true
        Assert.True(eventually 10000 (fun () -> not (List.isEmpty exits.Codes)), log.Text)
        Thread.Sleep 300
        Assert.Equal<int list>([ 1 ], exits.Codes)
        Assert.True(log.IndexOf "HOST CRITICAL: FATAL: the engine thread reported 5 errors within 60 s" >= 0, log.Text))

// ---- logging -------------------------------------------------------------------------------

/// A logger whose every member throws, as the Event Log does once its service has stopped.
type private BrokenLogger() =
    interface ILogger with
        member _.BeginScope(_state) = raise (InvalidOperationException "broken")
        member _.IsEnabled(_level) = raise (InvalidOperationException "broken")

        member _.Log(_level, _eventId, _state, _error, _formatter) =
            raise (InvalidOperationException "broken")

type private BrokenProvider() =
    interface ILoggerProvider with
        member _.CreateLogger(_category) = BrokenLogger() :> ILogger
        member _.Dispose() = raise (InvalidOperationException "broken")

[<Fact>]
let ``the log of the host: information and above, one line each, with the level of what is not information`` () =
    let lines = LineCapture()
    let provider = new SinkLoggerProvider(lines.Write) :> ILoggerProvider
    let logger = provider.CreateLogger "Microsoft.Hosting.Lifetime"
    logger.LogDebug "not written"
    logger.LogInformation("Application started. {Mode}", "console")
    logger.LogWarning "careful"
    logger.LogError(InvalidOperationException "boom", "it failed")
    logger.LogCritical "fatal"

    Assert.Equal<string list>(
        [ "HOST: Application started. console"
          "HOST WARNING: careful"
          "HOST ERROR: it failed | InvalidOperationException: boom"
          "HOST CRITICAL: fatal" ],
        lines.Lines
    )

    Assert.False(logger.IsEnabled LogLevel.Debug)
    Assert.True(logger.IsEnabled LogLevel.Information)
    Assert.False(logger.IsEnabled LogLevel.None)

[<Fact>]
let ``a log that cannot be written never throws into the code that logs`` () =
    let provider = new SinkLoggerProvider(fun _ -> failwith "the disk is gone") :> ILoggerProvider
    let logger = provider.CreateLogger "any"
    logger.LogInformation "still fine"
    logger.LogCritical(InvalidOperationException "boom", "still fine")

[<Fact>]
let ``a provider that fails is made harmless`` () =
    let provider = new SafeLoggerProvider(new BrokenProvider()) :> ILoggerProvider
    let logger = provider.CreateLogger "any"
    Assert.False(logger.IsEnabled LogLevel.Critical)
    Assert.Null(logger.BeginScope "scope")
    logger.Log(LogLevel.Critical, "nothing happens")
    provider.Dispose()

[<Fact>]
let ``the path used when the log folder is not safe can never be written`` () =
    use folder = new TestFolder()

    let config =
        { testConfig () with
            LogDirectory = folder.Path }

    let path = ServiceHost.disabledLogPath config
    Assert.StartsWith(folder.Path, path)
    let log = FileLog path
    log.Write "must not land anywhere"
    log.Write "nor this"
    Assert.Empty(Directory.GetFileSystemEntries folder.Path)

// ---- the host as a Windows service, built and never started --------------------------------

[<Fact>]
let ``built for the Service Control Manager: the lifetime that tells stop from shutdown, the log of the service and a safe Event Log`` () =
    let log = LineCapture()
    let exits = Exits()
    let calls = LineCapture()

    // Built, never started: outside the Service Control Manager it would only fail to start,
    // and nothing is composed or logged before the start.
    use host =
        ServiceHost.build (partsWith log exits (fun _ -> RecordingCore(calls, (fun () -> Ok())) :> IServiceCore)) true

    let lifetime =
        Assert.IsType<ShutdownAwareLifetime>(Assert.Single(host.Services.GetServices<IHostLifetime>()))

    Assert.Equal("UplinkAutoSwitchTest", lifetime.ServiceName)

    Assert.Equal<string list>(
        [ "SinkLoggerProvider"; "SafeLoggerProvider" ],
        host.Services.GetServices<ILoggerProvider>()
        |> Seq.map (fun provider -> provider.GetType().Name)
        |> List.ofSeq
    )

    Assert.IsType<UplinkHostedService>(Assert.Single(host.Services.GetServices<IHostedService>()))
    |> ignore

    Assert.Empty calls.Lines
    Assert.Empty log.Lines
    Assert.Empty exits.Codes

[<Fact>]
let ``built for a console: the log of the service and the console, no Event Log`` () =
    let log = LineCapture()

    use host =
        ServiceHost.build (partsWith log (Exits()) (fun _ -> failwith "not composed in this test")) false

    let providers =
        host.Services.GetServices<ILoggerProvider>()
        |> Seq.map (fun provider -> provider.GetType().Name)
        |> List.ofSeq

    Assert.Equal<string list>([ "SinkLoggerProvider"; "ConsoleLoggerProvider" ], providers)

// ---- the real service: how it is composed --------------------------------------------------

[<Fact>]
let ``under the Service Control Manager only LocalSystem creates instances of the pipe; in a console the Administrators group may too`` () =
    let ports = FakePorts(ignore)
    let asService = ServiceHost.productionOptions ports settings true
    // Exactly the options of the composition function the hosted service uses.
    Assert.Equal((ServiceCore.options ports settings settings.PipeName).ServerSidForTests, asService.ServerSidForTests)
    Assert.Equal(None, asService.ServerSidForTests)
    Assert.Equal(settings.PipeName, asService.PipeName)
    Assert.Equal<string list>(settings.AllowedUserSids, asService.AllowedUserSids)

    let inConsole = ServiceHost.productionOptions ports settings false
    Assert.Equal(Some "S-1-5-32-544", inConsole.ServerSidForTests)
    Assert.Equal(settings.PipeName, inConsole.PipeName)
    Assert.Equal<string list>(settings.AllowedUserSids, inConsole.AllowedUserSids)
    Assert.Equal(settings.TickSeconds, inConsole.TickSeconds)

/// Ports that record which member was called with what, and answer with fixed values.
type private TracingPorts(trace: LineCapture) =
    interface IPorts with
        member _.Uptime() : float =
            trace.Write "Uptime"
            42.5

        member _.AdapterState(name: string) : AdapterState =
            trace.Write(sprintf "AdapterState %s" name)
            Up

        member _.HasIPv4Gateway(name: string) : bool =
            trace.Write(sprintf "HasIPv4Gateway %s" name)
            true

        member _.WifiDeviceState() : Result<DeviceState, string> =
            trace.Write "WifiDeviceState"
            Ok(OtherProblem 10)

        member _.EnableWifiDevice() : Result<unit, string> =
            trace.Write "EnableWifiDevice"
            Error "enable refused"

        member _.DisableWifiDevice() : Result<unit, string> =
            trace.Write "DisableWifiDevice"
            Error "disable refused"

        member _.EnableAdapter(name: string) : Result<unit, string> =
            trace.Write(sprintf "EnableAdapter %s" name)
            Ok()

        member _.RestartAdapter(name: string) : Result<unit, string> =
            trace.Write(sprintf "RestartAdapter %s" name)
            Error "restart refused"

        member _.WlanServiceRunning() : bool =
            trace.Write "WlanServiceRunning"
            true

        member _.StartWlanService() : Result<unit, string> =
            trace.Write "StartWlanService"
            Ok()

        member _.WlanSsid(interfaceName: string) : string =
            trace.Write(sprintf "WlanSsid %s" interfaceName)
            "Home"

        member _.WlanConnect(profile: string, interfaceName: string) : string =
            trace.Write(sprintf "WlanConnect %s %s" profile interfaceName)
            "exit=0; done"

        member _.ReadIcs() : Result<IcsState, string> =
            trace.Write "ReadIcs"
            Ok(IcsState.create [ "a" ] [ "b" ])

        member _.EnableIcsRaw(publicName: string, privateName: string) : Result<unit, string> =
            trace.Write(sprintf "EnableIcsRaw %s %s" publicName privateName)
            Error "enable ICS refused"

        member _.DisableIcsRaw() : Result<string list, string> =
            trace.Write "DisableIcsRaw"
            Ok [ "a"; "b" ]

        member _.Probe(names: string list) : (string * ProbeOutcome) list =
            trace.Write(sprintf "Probe %s" (String.Join(",", names)))
            names |> List.map (fun name -> name, ProbeFailed)

        member _.ShareIPv4Subnet(first: string, second: string) : bool =
            trace.Write(sprintf "ShareIPv4Subnet %s %s" first second)
            true

        member _.ReadInterfaceMetric(name: string) : Result<InterfaceMetric, string> =
            trace.Write(sprintf "ReadInterfaceMetric %s" name)
            Ok(ManualMetric 25)

        member _.SetInterfaceMetric(name: string, metric: InterfaceMetric) : Result<unit, string> =
            trace.Write(sprintf "SetInterfaceMetric %s %s" name (InterfaceMetric.text metric))
            Error "metric refused"

        member _.LegacyControllerActive() : bool =
            trace.Write "LegacyControllerActive"
            true

        member _.GetMarker(name: string) : Result<string option, string> =
            trace.Write(sprintf "GetMarker %s" name)
            Ok(Some "value")

        member _.SetMarker(name: string, value: string) : Result<unit, string> =
            trace.Write(sprintf "SetMarker %s %s" name value)
            Error "set refused"

        member _.RemoveMarker(name: string) : Result<unit, string> =
            trace.Write(sprintf "RemoveMarker %s" name)
            Error "remove refused"

        member _.Log(line: string) : unit = trace.Write(sprintf "Log %s" line)

[<Fact>]
let ``the ports of a console run hand every call on unchanged and echo only the log lines`` () =
    let trace = LineCapture()
    let echoed = LineCapture()
    let ports = EchoPorts(TracingPorts trace, echoed.Write) :> IPorts

    Assert.Equal(42.5, ports.Uptime())
    Assert.Equal(Up, ports.AdapterState "usb")
    Assert.True(ports.HasIPv4Gateway "usb")
    Assert.Equal(Ok(OtherProblem 10), ports.WifiDeviceState())
    Assert.Equal(Error "enable refused", ports.EnableWifiDevice())
    Assert.Equal(Error "disable refused", ports.DisableWifiDevice())
    Assert.Equal(Ok(), ports.EnableAdapter "wifi")
    Assert.Equal(Error "restart refused", ports.RestartAdapter "inside")
    Assert.True(ports.WlanServiceRunning())
    Assert.Equal(Ok(), ports.StartWlanService())
    Assert.Equal("Home", ports.WlanSsid "wifi")
    Assert.Equal("exit=0; done", ports.WlanConnect("profile", "wifi"))
    Assert.Equal(Ok(IcsState.create [ "a" ] [ "b" ]), ports.ReadIcs())
    Assert.Equal(Error "enable ICS refused", ports.EnableIcsRaw("usb", "inside"))
    Assert.Equal(Ok [ "a"; "b" ], ports.DisableIcsRaw())
    Assert.Equal<(string * ProbeOutcome) list>([ "usb", ProbeFailed ], ports.Probe [ "usb" ])
    Assert.True(ports.ShareIPv4Subnet("usb", "wifi"))
    Assert.Equal(Ok(ManualMetric 25), ports.ReadInterfaceMetric "usb")
    Assert.Equal(Error "metric refused", ports.SetInterfaceMetric("usb", AutomaticMetric))
    Assert.True(ports.LegacyControllerActive())
    Assert.Equal(Ok(Some "value"), ports.GetMarker "ManualOff")
    Assert.Equal(Error "set refused", ports.SetMarker("ManualOff", "1"))
    Assert.Equal(Error "remove refused", ports.RemoveMarker "ManualOff")
    ports.Log "STATE: Ethernet Up; Wi-Fi disabled (PnP 22)."

    Assert.Equal<string list>(
        [ "Uptime"
          "AdapterState usb"
          "HasIPv4Gateway usb"
          "WifiDeviceState"
          "EnableWifiDevice"
          "DisableWifiDevice"
          "EnableAdapter wifi"
          "RestartAdapter inside"
          "WlanServiceRunning"
          "StartWlanService"
          "WlanSsid wifi"
          "WlanConnect profile wifi"
          "ReadIcs"
          "EnableIcsRaw usb inside"
          "DisableIcsRaw"
          "Probe usb"
          "ShareIPv4Subnet usb wifi"
          "ReadInterfaceMetric usb"
          "SetInterfaceMetric usb automatic"
          "LegacyControllerActive"
          "GetMarker ManualOff"
          "SetMarker ManualOff 1"
          "RemoveMarker ManualOff"
          "Log STATE: Ethernet Up; Wi-Fi disabled (PnP 22)." ],
        trace.Lines
    )

    Assert.Equal<string list>([ "STATE: Ethernet Up; Wi-Fi disabled (PnP 22)." ], echoed.Lines)

[<Fact>]
let ``the ports of a console run cover every member of the ports, and an echo that fails does not fail the log`` () =
    // One line of the trace above for every member: a member added to IPorts must be added there.
    Assert.Equal(24, typeof<IPorts>.GetMethods().Length)
    let trace = LineCapture()
    let ports = EchoPorts(TracingPorts trace, (fun _ -> failwith "the console is gone")) :> IPorts
    ports.Log "still logged"
    Assert.Equal<string list>([ "Log still logged" ], trace.Lines)
