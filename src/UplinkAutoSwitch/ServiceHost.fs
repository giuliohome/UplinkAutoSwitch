namespace UplinkAutoSwitch.App

open System
open System.IO
open System.Threading
open System.Threading.Tasks
open Microsoft.Extensions.DependencyInjection
open Microsoft.Extensions.DependencyInjection.Extensions
open Microsoft.Extensions.Hosting
open Microsoft.Extensions.Hosting.WindowsServices
open Microsoft.Extensions.Logging
open Microsoft.Extensions.Logging.EventLog
open Microsoft.Extensions.Options
open UplinkAutoSwitch
open UplinkAutoSwitch.Windows

/// Who asked the process to stop.
type StopReason =
    | NotStopping = 0
    /// Ctrl+C in a console, or the host stopping by itself.
    | ConsoleOrHost = 1
    /// SERVICE_CONTROL_STOP: sc stop, services.msc, an update.
    | ServiceStop = 2
    /// SERVICE_CONTROL_SHUTDOWN: Windows is shutting down or restarting.
    | SystemShutdown = 3

/// The reason the process is stopping. The first one given stays: a STOP that arrives during a
/// SHUTDOWN does not make it an ordinary stop.
[<Sealed>]
type StopSignal() =
    let mutable reason = int StopReason.NotStopping

    member _.Reason: StopReason = enum<StopReason> (Volatile.Read &reason)

    /// True when this call set the reason.
    member _.TrySet(value: StopReason) : bool =
        Interlocked.CompareExchange(&reason, int value, int StopReason.NotStopping) = int StopReason.NotStopping

/// WindowsServiceLifetime does the same thing for STOP and for SHUTDOWN (it stops the
/// application and waits for the host), so the host cannot tell them apart. This lifetime
/// records which one came before it lets the base class stop the hosted services, which
/// therefore always find the reason set.
type ShutdownAwareLifetime
    (
        environment: IHostEnvironment,
        applicationLifetime: IHostApplicationLifetime,
        loggerFactory: ILoggerFactory,
        hostOptions: IOptions<HostOptions>,
        serviceOptions: IOptions<WindowsServiceLifetimeOptions>,
        signal: StopSignal
    ) =
    inherit WindowsServiceLifetime(environment, applicationLifetime, loggerFactory, hostOptions, serviceOptions)

    // An exception that leaves these two is thrown again on a pool thread and ends the process:
    // nothing here can throw before the base class takes over.
    override _.OnStop() =
        signal.TrySet StopReason.ServiceStop |> ignore
        base.OnStop()

    override _.OnShutdown() =
        signal.TrySet StopReason.SystemShutdown |> ignore
        base.OnShutdown()

/// What the host logs (its own lifetime messages, and the lines of the hosted service), written
/// to the log of the service. Never throws: a log that cannot be written must not fail the host.
type SinkLogger(write: string -> unit) =
    interface ILogger with
        member _.BeginScope(_state) = null

        member _.IsEnabled(level) =
            level >= LogLevel.Information && level <> LogLevel.None

        member _.Log(level, _eventId, state, error, formatter) =
            if level >= LogLevel.Information && level <> LogLevel.None then
                try
                    let message = formatter.Invoke(state, error)

                    let suffix =
                        if isNull error then
                            ""
                        else
                            sprintf " | %s: %s" (error.GetType().Name) error.Message

                    let prefix =
                        match level with
                        | LogLevel.Warning -> "HOST WARNING: "
                        | LogLevel.Error -> "HOST ERROR: "
                        | LogLevel.Critical -> "HOST CRITICAL: "
                        | _ -> "HOST: "

                    write (prefix + message + suffix)
                with _ ->
                    ()

type SinkLoggerProvider(write: string -> unit) =
    interface ILoggerProvider with
        member _.CreateLogger(_category) = SinkLogger(write) :> ILogger
        member _.Dispose() = ()

/// Wraps another logger so that a sink that fails can never throw into the code that logs.
/// Seen with DnsAutoSwitch: during a Windows shutdown the Event Log service stops before this
/// one and every write fails; the logging library throws that back at the caller.
type SafeLogger(inner: ILogger) =
    interface ILogger with
        member _.BeginScope(state) =
            try
                inner.BeginScope state
            with _ ->
                null

        member _.IsEnabled(level) =
            try
                inner.IsEnabled level
            with _ ->
                false

        member _.Log(level, eventId, state, error, formatter) =
            try
                inner.Log(level, eventId, state, error, formatter)
            with _ ->
                ()

type SafeLoggerProvider(inner: ILoggerProvider) =
    interface ILoggerProvider with
        member _.CreateLogger(category) =
            SafeLogger(inner.CreateLogger category) :> ILogger

        member _.Dispose() =
            try
                inner.Dispose()
            with _ ->
                ()

/// How long each step of a stop may take.
type StopLimits =
    { /// Windows is shutting down: time for the engine to take the notice. The service gets its
      /// shutdown notice 3 to 7 s before Windows is gone, so everything together must stay short.
      SystemShutdown: TimeSpan
      PipeAtShutdown: TimeSpan
      EngineAtShutdown: TimeSpan
      /// An ordinary stop: time for a request in flight to be answered.
      PipeAtStop: TimeSpan
      /// An ordinary stop: time for the engine thread to end what it is doing. A change of ICS
      /// cut short could leave it half configured, so this one is generous.
      EngineAtStop: TimeSpan
      /// Upper limit the host puts on the whole stop.
      Host: TimeSpan }

module StopLimits =
    let defaults: StopLimits =
        { SystemShutdown = TimeSpan.FromSeconds 2.0
          PipeAtShutdown = TimeSpan.FromSeconds 0.5
          EngineAtShutdown = TimeSpan.FromSeconds 0.5
          PipeAtStop = TimeSpan.FromSeconds 2.0
          EngineAtStop = TimeSpan.FromSeconds 15.0
          Host = TimeSpan.FromSeconds 20.0 }

/// What the host is built from. The service gives the real parts, tests give stand-ins.
type HostParts =
    { ServiceName: string
      /// Composes the service when the host starts. It receives what to call when the service
      /// cannot go on.
      CreateCore: (string -> unit) -> IServiceCore
      /// Ends the process with this code. Environment.Exit in the service.
      Exit: int -> unit
      /// The log of the service: receives the lines of the host.
      Log: string -> unit
      /// Lines to log when the host starts: what was found wrong before it was built.
      StartNotes: (LogLevel * string) list
      Limits: StopLimits }

/// The hosted service: composes the service when the host starts, and takes it down when the
/// host stops, telling the engine first when the reason is a Windows shutdown.
///
/// A fatal error (the pipe cannot be served, the engine thread cannot go on, an exception
/// during the start) is logged and ends the process with exit code 1. Stopping the host
/// instead would report a clean stop, and the Service Control Manager restarts a service only
/// when its process ends without one.
[<Sealed>]
type UplinkHostedService(parts: HostParts, signal: StopSignal, logger: ILogger<UplinkHostedService>) =
    let gate = obj ()
    let mutable core: IServiceCore option = None
    let mutable fatalSeen = 0
    let mutable stopSeen = 0

    // At a Windows shutdown a sink may already be gone: a log line must never fail the service.
    let write (level: LogLevel) (text: string) =
        try
            logger.Log(level, "{Text}", text)
        with _ ->
            ()

    let fatal (message: string) =
        if Interlocked.Exchange(&fatalSeen, 1) = 0 then
            write
                LogLevel.Critical
                (sprintf
                    "FATAL: %s Exiting with code 1 so that the Service Control Manager starts the service again."
                    message)

            try
                parts.Exit 1
            with _ ->
                ()

    let describe (error: exn) : string =
        sprintf "%s: %s" (error.GetType().Name) error.Message

    let reasonText (reason: StopReason) : string =
        match reason with
        | StopReason.SystemShutdown -> "Windows is shutting down"
        | StopReason.ServiceStop -> "the service was stopped"
        | _ -> "the host was stopped"

    interface IHostedService with
        member _.StartAsync(_cancellation: CancellationToken) : Task =
            try
                for (level, text) in parts.StartNotes do
                    write level text

                let created = parts.CreateCore fatal
                lock gate (fun () -> core <- Some created)

                match created.Start() with
                | Ok() -> write LogLevel.Information (sprintf "%s started." parts.ServiceName)
                | Error problem -> fatal (sprintf "%s cannot start: %s" parts.ServiceName problem)
            with error ->
                fatal (sprintf "%s failed while starting: %s." parts.ServiceName (describe error))

            Task.CompletedTask

        member _.StopAsync(_cancellation: CancellationToken) : Task =
            try
                // Set already when the Service Control Manager asked; otherwise it is the host.
                signal.TrySet StopReason.ConsoleOrHost |> ignore
                let reason = signal.Reason
                let limits = parts.Limits

                // Once: a host that is stopped twice takes the service down once.
                let current =
                    if Interlocked.Exchange(&stopSeen, 1) = 0 then
                        lock gate (fun () -> core)
                    else
                        None

                match current with
                | None -> ()
                | Some current ->
                    let clean =
                        if reason = StopReason.SystemShutdown then
                            // Before anything stops: from here on the engine starts nothing.
                            if not (current.SystemShutdown limits.SystemShutdown) then
                                write
                                    LogLevel.Warning
                                    (sprintf
                                        "the engine did not take the shutdown notice within %g s."
                                        limits.SystemShutdown.TotalSeconds)

                            current.Stop(limits.PipeAtShutdown, limits.EngineAtShutdown)
                        else
                            current.Stop(limits.PipeAtStop, limits.EngineAtStop)

                    write
                        LogLevel.Information
                        (sprintf
                            "%s stopped (%s)%s."
                            parts.ServiceName
                            (reasonText reason)
                            (if clean then "" else "; something was still running"))
            with error ->
                write LogLevel.Error (sprintf "%s failed while stopping: %s." parts.ServiceName (describe error))

            Task.CompletedTask

/// The ports of the service with every log line of the engine also handed to echo. Only for
/// "service --console": the owner sees in the console what the engine writes to its log.
/// Everything else goes to the inner ports untouched.
[<Sealed>]
type EchoPorts(inner: IPorts, echo: string -> unit) =
    interface IPorts with
        member _.Uptime() : float = inner.Uptime()
        member _.AdapterState(name: string) : AdapterState = inner.AdapterState name
        member _.HasIPv4Gateway(name: string) : bool = inner.HasIPv4Gateway name
        member _.WifiDeviceState() : Result<DeviceState, string> = inner.WifiDeviceState()
        member _.EnableWifiDevice() : Result<unit, string> = inner.EnableWifiDevice()
        member _.DisableWifiDevice() : Result<unit, string> = inner.DisableWifiDevice()
        member _.EnableAdapter(name: string) : Result<unit, string> = inner.EnableAdapter name
        member _.RestartAdapter(name: string) : Result<unit, string> = inner.RestartAdapter name
        member _.WlanServiceRunning() : bool = inner.WlanServiceRunning()
        member _.StartWlanService() : Result<unit, string> = inner.StartWlanService()
        member _.WlanSsid(interfaceName: string) : string = inner.WlanSsid interfaceName

        member _.WlanConnect(profile: string, interfaceName: string) : string =
            inner.WlanConnect(profile, interfaceName)

        member _.ReadIcs() : Result<IcsState, string> = inner.ReadIcs()

        member _.EnableIcsRaw(publicName: string, privateName: string) : Result<unit, string> =
            inner.EnableIcsRaw(publicName, privateName)

        member _.DisableIcsRaw() : Result<string list, string> = inner.DisableIcsRaw()
        member _.Probe(names: string list) : (string * ProbeOutcome) list = inner.Probe names
        member _.ShareIPv4Subnet(first: string, second: string) : bool = inner.ShareIPv4Subnet(first, second)
        member _.ReadInterfaceMetric(name: string) : Result<InterfaceMetric, string> = inner.ReadInterfaceMetric name

        member _.SetInterfaceMetric(name: string, metric: InterfaceMetric) : Result<unit, string> =
            inner.SetInterfaceMetric(name, metric)

        member _.LegacyControllerActive() : bool = inner.LegacyControllerActive()
        member _.GetMarker(name: string) : Result<string option, string> = inner.GetMarker name
        member _.SetMarker(name: string, value: string) : Result<unit, string> = inner.SetMarker(name, value)
        member _.RemoveMarker(name: string) : Result<unit, string> = inner.RemoveMarker name

        member _.Log(line: string) : unit =
            inner.Log line

            try
                echo line
            with _ ->
                ()

/// The generic host of the service (DESIGN.md, section 12), built as DnsAutoSwitch builds its
/// own, plus the lifetime that tells a service STOP from a Windows SHUTDOWN.
module ServiceHost =
    /// Makes ShutdownAwareLifetime the only lifetime of the host. A host built with it starts
    /// only under the Service Control Manager.
    let registerShutdownAwareLifetime (serviceName: string) (services: IServiceCollection) : unit =
        services.Configure<WindowsServiceLifetimeOptions>(fun (o: WindowsServiceLifetimeOptions) ->
            o.ServiceName <- serviceName)
        |> ignore

        services.RemoveAll<IHostLifetime>() |> ignore
        services.AddSingleton<IHostLifetime, ShutdownAwareLifetime>() |> ignore

    /// The host. asWindowsService: the process was started by the Service Control Manager;
    /// otherwise the host is a console program that Ctrl+C stops.
    /// Nothing is read from appsettings.json or from the environment by the host itself: the
    /// configuration was read, strictly, before.
    let build (parts: HostParts) (asWindowsService: bool) : IHost =
        let settings =
            HostApplicationBuilderSettings(DisableDefaults = true, ContentRootPath = AppContext.BaseDirectory)

        let builder = Host.CreateEmptyApplicationBuilder settings
        // A no-op unless the process was started by the Service Control Manager.
        builder.Services.AddWindowsService(fun o -> o.ServiceName <- parts.ServiceName) |> ignore
        builder.Services.AddSingleton<StopSignal>(StopSignal()) |> ignore

        if asWindowsService then
            registerShutdownAwareLifetime parts.ServiceName builder.Services

        builder.Services.AddSingleton<HostParts>(parts) |> ignore
        builder.Services.AddHostedService<UplinkHostedService>() |> ignore

        builder.Services.Configure<HostOptions>(fun (o: HostOptions) -> o.ShutdownTimeout <- parts.Limits.Host)
        |> ignore

        // Only sinks that can never throw, and after AddWindowsService, which adds the Event Log
        // provider as it is: that one throws once the Event Log service has stopped during a
        // Windows shutdown.
        builder.Logging.ClearProviders() |> ignore
        builder.Logging.AddProvider(new SinkLoggerProvider(parts.Log)) |> ignore

        if asWindowsService then
            let eventLog = new EventLogLoggerProvider(EventLogSettings(SourceName = parts.ServiceName))
            builder.Logging.AddProvider(new SafeLoggerProvider(eventLog)) |> ignore
        else
            builder.Logging.AddSimpleConsole(fun o ->
                o.SingleLine <- true
                o.TimestampFormat <- "HH:mm:ss ")
            |> ignore

        builder.Logging.SetMinimumLevel LogLevel.Information |> ignore
        builder.Build()

    /// A log path that can never be written, by anybody: the name is not a valid one. Used when
    /// the folder of the log is not safe, so that nothing is written there as SYSTEM.
    let disabledLogPath (config: AppConfig) : string =
        Path.Combine(config.LogDirectory, "<log disabled>", AppConfig.LogFileName)

    /// BUILTIN\Administrators.
    [<Literal>]
    let AdministratorsSid = "S-1-5-32-544"

    /// The options of the composition for a run of the real service.
    /// Under the Service Control Manager they are the ones of ServiceCore.options: LocalSystem
    /// creates every instance of the pipe. In a console the process is an elevated
    /// administrator, who may open the pipe but not create further instances of it: there the
    /// Administrators group gets that right too, or only one connection at a time would be
    /// served (a shutdown script that holds its connection would keep 'status' out).
    let productionOptions (ports: IPorts) (settings: Settings) (asService: bool) : ServiceCoreOptions =
        let options = ServiceCore.options ports settings settings.PipeName

        if asService then
            options
        else
            { options with
                ServerSidForTests = Some AdministratorsSid }

    /// The parts of the real service: the Windows ports, the engine and the pipe.
    /// A host built from them STARTS THE CONTROLLER on this computer when it starts.
    /// Building the parts only reads permissions.
    let production (system: ISystem) (run: ServiceRun) : HostParts =
        let config = run.Config

        let settings =
            { config.Settings with
                AllowedUserSids = List.distinct (config.Settings.AllowedUserSids @ run.AllowUsers) }

        let logFile = AppConfig.logFile config
        // Checked once, at the start. A log folder that ordinary users can change gets no log
        // at all, because writing there as SYSTEM is the risk; an install folder in that state
        // only gets a warning: by now its files may already be someone else's.
        let logProblems = system.AuditLogFolder logFile
        let installProblems =
            system.AuditInstallFolder(Path.TrimEndingDirectorySeparator AppContext.BaseDirectory)
        let logPath = if List.isEmpty logProblems then logFile else disabledLogPath config
        let ports = WindowsPorts(settings, logPath)

        let shown (problems: string list) : string =
            let first = List.truncate 10 problems

            if problems.Length > first.Length then
                sprintf "%s; ... and %d more" (String.Join("; ", first)) (problems.Length - first.Length)
            else
                String.Join("; ", first)

        let notes =
            [ if not (List.isEmpty logProblems) then
                  yield LogLevel.Error, sprintf "log file disabled, its folder is not safe: %s" (shown logProblems)

              if not (List.isEmpty installProblems) then
                  yield
                      LogLevel.Warning,
                      sprintf
                          "unsafe permissions, ordinary users can change what this service runs as SYSTEM: %s"
                          (shown installProblems)

              yield
                  LogLevel.Information,
                  sprintf
                      "%s %s; pipe %s; users admitted without elevation: %s; configuration: %s; log: %s"
                      ServiceIdentity.Name
                      AppVersion.text
                      settings.PipeName
                      (if List.isEmpty settings.AllowedUserSids then
                           "none"
                       else
                           String.Join(", ", settings.AllowedUserSids))
                      (match config.File with
                       | Some path -> path
                       | None -> "built-in values")
                      (if List.isEmpty logProblems then logFile else "disabled") ]

        // In a console the lines of the engine and of the pipe server are shown as well as logged.
        let echo (line: string) : unit =
            Console.Out.WriteLine(sprintf "%s %s" (DateTime.Now.ToString "HH:mm:ss") line)

        { ServiceName = ServiceIdentity.Name
          CreateCore =
            (fun fatal ->
                let core =
                    if run.AsService then
                        ServiceCore.create (ports :> IPorts) settings settings.PipeName ports.LogFile.Write
                    else
                        ServiceCore.createWith
                            (EchoPorts(ports, echo))
                            (productionOptions ports settings false)
                            (fun line ->
                                ports.LogFile.Write line
                                echo line)

                core.Fatal.Add fatal
                core :> IServiceCore)
          Exit = Environment.Exit
          Log = ports.LogFile.Write
          StartNotes = notes
          Limits = StopLimits.defaults }

    /// Runs a host until it stops and returns the exit code of the process: 0 after a clean
    /// stop, 1 when the host itself failed.
    let run (parts: HostParts) (asWindowsService: bool) : int =
        try
            let host = build parts asWindowsService
            // Run disposes the host when it returns.
            host.Run()
            0
        with error ->
            let message = sprintf "FATAL: the host failed: %s: %s" (error.GetType().Name) error.Message

            (try
                parts.Log message
             with _ ->
                 ())

            eprintfn "%s" message
            1
