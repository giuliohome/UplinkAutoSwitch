namespace UplinkAutoSwitch.App

open System
open System.Collections.Generic
open System.Diagnostics
open System.Threading
open UplinkAutoSwitch
open UplinkAutoSwitch.Ipc
open UplinkAutoSwitch.Windows

/// The running service as its host sees it: something that starts, is told when Windows shuts
/// down, and stops. The host works with this; tests give it a stand-in that records.
type IServiceCore =
    /// Starts serving the pipe and ticking. Error when the pipe cannot be served (its name is
    /// owned by another process, for one): nothing runs then.
    abstract Start: unit -> Result<unit, string>

    /// Windows is shutting down: tells the engine, waiting at most limit. False when the engine
    /// did not take the notice in time.
    abstract SystemShutdown: limit: TimeSpan -> bool

    /// Stops the pipe server, then the engine thread; ICS is left as it is. False when one of
    /// the two did not finish within its limit.
    abstract Stop: pipeLimit: TimeSpan * engineLimit: TimeSpan -> bool

/// How the parts of the service are put together.
type ServiceCoreOptions =
    { Settings: Settings
      /// Name of the control pipe, without the \\.\pipe\ prefix.
      PipeName: string
      /// Users admitted on the pipe without elevation, as SIDs.
      AllowedUserSids: string list
      /// Tests only; None in the service. See PipeServerOptions.ServerSidForTests.
      ServerSidForTests: string option
      /// What 'status' reports as the version.
      Version: string
      /// Real seconds between two ticks of the engine thread.
      TickSeconds: float
      /// So many errors reported by the engine thread within the window are fatal: the engine
      /// catches what it can survive, so what reaches its thread is what it could not.
      FatalErrors: int
      FatalWindowSeconds: float
      /// Operations that never ended (WindowsPorts.Stuck): only a new process gets rid of them,
      /// and until then their target refuses every other operation. Any is fatal.
      Stuck: unit -> string list
      /// Seconds between two looks at Stuck; zero or less: never.
      StuckCheckSeconds: float
      /// Wraps the handler the pipe server hands the requests to; the identity in the service.
      /// A simulated host uses it to present every client as an administrator.
      WrapHandler: IRequestHandler -> IRequestHandler }

/// The service without its host: ports, engine, engine thread and pipe server, composed.
/// The engine is created here, with the ports given, and reads its markers at once; nothing
/// ticks and nothing is served before Start. Fatal is raised (at most once) when the service
/// cannot go on: the host answers by ending the process, so that the Service Control Manager
/// starts a new one.
[<Sealed>]
type ServiceCore(ports: IPorts, options: ServiceCoreOptions, log: string -> unit) =
    let fatal = Event<string>()
    let gate = obj ()
    let clock = Stopwatch.StartNew()
    let failures = Queue<float>()
    let mutable fatalRaised = false
    let mutable watchdog: Timer = null

    let say (line: string) =
        try
            log line
        with _ ->
            ()

    let raiseFatal (message: string) =
        let first =
            lock gate (fun () ->
                if fatalRaised then
                    false
                else
                    fatalRaised <- true
                    true)

        if first then
            say (sprintf "FATAL: %s" message)

            try
                fatal.Trigger message
            with _ ->
                ()

    /// Called on the engine thread for a tick or a request that threw.
    let onEngineError (message: string) =
        say (sprintf "ENGINE ERROR: %s" message)

        let count =
            lock gate (fun () ->
                let now = clock.Elapsed.TotalSeconds
                failures.Enqueue now

                while failures.Count > 0 && now - failures.Peek() > options.FatalWindowSeconds do
                    failures.Dequeue() |> ignore

                failures.Count)

        if count >= max 1 options.FatalErrors then
            raiseFatal (
                sprintf
                    "the engine thread reported %d errors within %g s, the last one: %s"
                    count
                    options.FatalWindowSeconds
                    message
            )

    let checkStuck () =
        let stuck =
            try
                options.Stuck()
            with _ ->
                []

        if not (List.isEmpty stuck) then
            raiseFatal (
                sprintf
                    "operation(s) that never ended: %s; only a new process gets rid of them"
                    (String.Join("; ", stuck))
            )

    let engine = Engine(options.Settings, ports, options.Version)
    let runner = new EngineRunner(engine, options.TickSeconds, onEngineError)

    let server =
        new PipeServer(
            { PipeServerOptions.defaults with
                PipeName = options.PipeName
                AllowedUserSids = options.AllowedUserSids
                ServerSidForTests = options.ServerSidForTests },
            options.WrapHandler(runner :> IRequestHandler),
            say
        )

    let stopWatchdog () =
        let timer =
            lock gate (fun () ->
                let current = watchdog
                watchdog <- null
                current)

        if not (isNull timer) then
            timer.Dispose()

    /// Raised when the service cannot go on, with the reason. At most once.
    member _.Fatal: IEvent<string> = fatal.Publish

    /// The engine thread: Submit runs work on it, between ticks.
    member _.Runner: EngineRunner = runner

    member _.Server: PipeServer = server

    /// Starts the pipe server, then the engine thread. Error when the pipe cannot be served:
    /// the engine thread is then not started, so nothing ticks.
    member _.Start() : Result<unit, string> =
        match server.Start() with
        | Error problem -> Error problem
        | Ok() ->
            runner.Start()

            if options.StuckCheckSeconds > 0.0 then
                let period = TimeSpan.FromSeconds options.StuckCheckSeconds

                lock gate (fun () ->
                    if isNull watchdog then
                        watchdog <- new Timer(TimerCallback(fun _ -> checkStuck ()), null, period, period))

            Ok()

    /// Windows is shutting down: the engine stops acting (and makes its one attempt to switch
    /// ICS off only when configured to). False when it did not take the notice within limit.
    member _.SystemShutdown(limit: TimeSpan) : bool = runner.SystemShutdown limit

    /// Stops the pipe server, then the engine thread. ICS is left as it is.
    member _.Stop(pipeLimit: TimeSpan, engineLimit: TimeSpan) : bool =
        stopWatchdog ()
        let served = server.Stop pipeLimit
        // Before the engine thread ends. After a shutdown notice of Windows this does nothing.
        if not (runner.Stopping engineLimit) then
            say (
                sprintf
                    "ENGINE: the engine did not finish its last step within %g s: if the metric of the cable was demoted, the next start of the service restores it."
                    engineLimit.TotalSeconds
            )

        let ended = runner.Stop engineLimit

        if not ended then
            say (
                sprintf
                    "ENGINE: the engine thread is still inside an operation %g s after the stop."
                    engineLimit.TotalSeconds
            )

        served && ended

    interface IServiceCore with
        member this.Start() : Result<unit, string> = this.Start()
        member this.SystemShutdown(limit: TimeSpan) : bool = this.SystemShutdown limit
        member this.Stop(pipeLimit: TimeSpan, engineLimit: TimeSpan) : bool = this.Stop(pipeLimit, engineLimit)

    interface IDisposable with
        member this.Dispose() =
            this.Stop(TimeSpan.FromSeconds 2.0, TimeSpan.FromSeconds 5.0) |> ignore
            (runner :> IDisposable).Dispose()

module ServiceCore =
    /// The options of the service for these settings and this pipe name. With the real ports
    /// the watchdog looks every 30 s for an operation that has been running for five time
    /// limits (never less than two minutes): such a thread never ends.
    let options (ports: IPorts) (settings: Settings) (pipeName: string) : ServiceCoreOptions =
        let stuck, stuckCheck =
            match ports with
            | :? WindowsPorts as real ->
                let atLeast = TimeSpan.FromSeconds(max 120.0 (settings.OperationTimeoutSeconds * 5.0))
                (fun () -> real.Stuck atLeast), 30.0
            | _ -> (fun () -> []), 0.0

        { Settings = settings
          PipeName = pipeName
          AllowedUserSids = settings.AllowedUserSids
          ServerSidForTests = None
          Version = AppVersion.text
          TickSeconds = settings.TickSeconds
          FatalErrors = 5
          FatalWindowSeconds = 60.0
          Stuck = stuck
          StuckCheckSeconds = stuckCheck
          WrapHandler = id }

    /// Composes the service with the options given: for tests and simulated hosts, which need
    /// a faster tick, the right to accept several connections without being LocalSystem, or
    /// their own handler in front of the engine.
    let createWith (ports: IPorts) (options: ServiceCoreOptions) (log: string -> unit) : ServiceCore =
        new ServiceCore(ports, options, log)

    /// Composes the service: these ports, an engine and its thread ticking every
    /// settings.TickSeconds, and the pipe server on pipeName with the engine thread as its
    /// request handler, admitting settings.AllowedUserSids. log receives the lines that do not
    /// come from the engine (the engine writes through ports.Log). The hosted service uses this
    /// with the Windows ports, tests with stand-ins. Start it, and Stop it when done.
    let create (ports: IPorts) (settings: Settings) (pipeName: string) (log: string -> unit) : ServiceCore =
        createWith ports (options ports settings pipeName) log
