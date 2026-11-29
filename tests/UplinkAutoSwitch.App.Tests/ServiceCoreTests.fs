/// The composition of the service (engine, engine thread, pipe server) on stand-in ports and a
/// random pipe name: the same function the hosted service uses with the Windows ports.
module UplinkAutoSwitch.App.Tests.ServiceCoreTests

open System
open System.Collections.Generic
open System.Threading
open System.Threading.Tasks
open Xunit
open UplinkAutoSwitch
open UplinkAutoSwitch.App
open UplinkAutoSwitch.Ipc
open UplinkAutoSwitch.App.Tests.Support

/// Settings that admit the account of the tests on the pipe and tick fast.
let private settings: Settings =
    { TestSettings.settings with
        TickSeconds = 0.05
        AllowedUserSids = [ Me.sid ] }

/// Options for a composition that a test process, which is not LocalSystem, can serve several
/// connections with.
let private testOptions (ports: IPorts) (pipeName: string) : ServiceCoreOptions =
    { ServiceCore.options ports settings pipeName with
        ServerSidForTests = Some Me.sid
        Version = "7.7.7-test" }

let private ask (pipeName: string) (request: Request) : Result<Response, PipeClientError> =
    PipeClient.request pipeName (seconds 10.0) request

let private answerOf (result: Result<Response, PipeClientError>) : Response =
    match result with
    | Ok response -> response
    | Error error -> failwithf "expected an answer, got %A" error

[<Fact>]
let ``composed with the four things it takes: start, a status request through the real pipe client is answered ok, stop`` () =
    within 60.0 (fun scope ->
        let log = LineCapture()
        let ports = FakePorts(log.Write)
        let pipeName = newPipeName ()
        // Ports, settings, a pipe name and a log sink: nothing else.
        let core = ServiceCore.create ports settings pipeName log.Write
        scope.Defer(fun () -> (core :> IDisposable).Dispose())
        Assert.Equal(Ok(), core.Start())

        let answer = answerOf (ask pipeName Status)
        Assert.True answer.Ok
        Assert.Equal("ok", answer.Code)
        let status = answer.Status.Value
        Assert.Equal(AppVersion.text, status.Version)
        Assert.Equal("auto", status.Mode)
        Assert.True status.IcsKnown
        Assert.False(IcsState.isOn status.Ics)
        Assert.True(status.Uptime > 100000.0)

        Assert.True(core.Stop(seconds 2.0, seconds 5.0), "the pipe server and the engine thread ended in time")
        Assert.Equal(Error PipeClientError.NotRunning, ask pipeName Status)
        // The log sink got the lines of the pipe server, the ports those of the engine.
        Assert.True(log.IndexOf "Engine " >= 0, log.Text)
        Assert.True(log.IndexOf(sprintf @"PIPE: listening on \\.\pipe\%s" pipeName) >= 0, log.Text)
        Assert.True(log.IndexOf "PIPE: stopped." >= 0, log.Text))

[<Fact>]
let ``the engine ticks on its own thread once started, and not before`` () =
    within 60.0 (fun scope ->
        let log = LineCapture()
        let ports = FakePorts(log.Write)
        let core = ServiceCore.createWith ports (testOptions ports (newPipeName ())) log.Write
        scope.Defer(fun () -> (core :> IDisposable).Dispose())
        Thread.Sleep 300
        Assert.Equal(0, ports.AdapterReads)
        Assert.Equal(Ok(), core.Start())
        Assert.True(eventually 5000 (fun () -> ports.AdapterReads > 10), "the engine ticks")
        // The state lines of the engine go to the log of the ports.
        Assert.True(log.WaitForText("STATE: Ethernet Up; Wi-Fi disabled (PnP 22).", 5000), log.Text)
        Assert.True(core.Stop(seconds 2.0, seconds 5.0))
        let after = ports.AdapterReads
        Thread.Sleep 300
        Assert.Equal(after, ports.AdapterReads))

[<Fact>]
let ``requests reach the engine: a hold keeps ICS off and a confirmed shutdown is reported by status`` () =
    within 60.0 (fun scope ->
        let log = LineCapture()
        let ports = FakePorts(log.Write)
        ports.ShareCable()
        let pipeName = newPipeName ()
        let core = ServiceCore.createWith ports (testOptions ports pipeName) log.Write
        scope.Defer(fun () -> (core :> IDisposable).Dispose())
        Assert.Equal(Ok(), core.Start())

        match PipeClient.openSession pipeName (seconds 10.0) with
        | Error error -> failwithf "no session: %A" error
        | Ok session ->
            use opened = session
            let prepared = answerOf (opened.Send(ShutdownPrepare, seconds 10.0))
            Assert.True(prepared.Ok, prepared.Message)
            Assert.False(IcsState.isOn ports.Ics)
            Assert.Equal<string list>([ "Ethernet_Private"; "Ethernet_Uplink" ], List.sort prepared.Changed)
            let confirmed = answerOf (opened.Send(ShutdownConfirm, seconds 10.0))
            Assert.True(confirmed.Ok, confirmed.Message)

        let status = (answerOf (ask pipeName Status)).Status.Value
        Assert.True status.HoldActive
        Assert.True status.ConfirmedSecondsAgo.IsSome
        // The CLI form of the cancel withdraws the confirmation.
        Assert.True (answerOf (ask pipeName (ShutdownCancel true))).Ok
        Assert.False (answerOf (ask pipeName Status)).Status.Value.HoldActive)

[<Fact>]
let ``commands reserved to administrators are refused to a client that is not elevated`` () =
    if not Me.isElevated then
        within 60.0 (fun scope ->
            let log = LineCapture()
            let ports = FakePorts(log.Write)
            let pipeName = newPipeName ()
            let core = ServiceCore.createWith ports (testOptions ports pipeName) log.Write
            scope.Defer(fun () -> (core :> IDisposable).Dispose())
            Assert.Equal(Ok(), core.Start())

            for request in [ IcsOn; IcsOff; IcsAuto; Pause; Resume ] do
                let answer = answerOf (ask pipeName request)
                Assert.False answer.Ok
                Assert.Equal(ResponseCode.Unauthorized, answer.Code)

            Assert.Equal(0, ports.IcsChanges))

/// Presents every client as an elevated administrator, as a simulated host does.
type private AdminHandler(inner: IRequestHandler) =
    interface IRequestHandler with
        member _.HandleAsync(identity: ClientIdentity, session: int, request: Request) : Task<Response> =
            inner.HandleAsync(
                { identity with
                    IsElevatedAdmin = true },
                session,
                request
            )

        member _.SessionClosed(session: int) : unit = inner.SessionClosed session

[<Fact>]
let ``a handler put in front of the engine sees every request`` () =
    within 60.0 (fun scope ->
        let log = LineCapture()
        let ports = FakePorts(log.Write)
        ports.ShareCable()
        let pipeName = newPipeName ()

        let options =
            { testOptions ports pipeName with
                WrapHandler = (fun inner -> AdminHandler inner :> IRequestHandler) }

        let core = ServiceCore.createWith ports options log.Write
        scope.Defer(fun () -> (core :> IDisposable).Dispose())
        Assert.Equal(Ok(), core.Start())
        let off = answerOf (ask pipeName IcsOff)
        Assert.True(off.Ok, off.Message)
        Assert.False(IcsState.isOn ports.Ics)
        Assert.Equal("manual-off", (answerOf (ask pipeName Status)).Status.Value.Mode)
        Assert.Equal("7.7.7-test", (answerOf (ask pipeName Status)).Status.Value.Version))

[<Fact>]
let ``the admitted users of the options are the ones on the pipe`` () =
    if not Me.isElevated then
        within 60.0 (fun scope ->
            let log = LineCapture()
            let ports = FakePorts(log.Write)
            let pipeName = newPipeName ()

            // Somebody else is admitted: this account, not elevated, is not let in.
            let options =
                { testOptions ports pipeName with
                    AllowedUserSids = [ userOne ]
                    ServerSidForTests = None }

            let core = ServiceCore.createWith ports options log.Write
            scope.Defer(fun () -> (core :> IDisposable).Dispose())
            Assert.Equal(Ok(), core.Start())
            Assert.Equal(Error PipeClientError.AccessDenied, ask pipeName Status))

[<Fact>]
let ``a pipe name owned by another process: start fails, says why, and the engine never ticks`` () =
    within 60.0 (fun scope ->
        let pipeName = newPipeName ()
        // Somebody was there first.
        startPipeServer scope (testPipeOptions pipeName) (ScriptedHandler(fun _ -> Response.ok "squatter"))
        |> ignore

        let log = LineCapture()
        let ports = FakePorts(log.Write)
        let core = ServiceCore.createWith ports (testOptions ports pipeName) log.Write
        scope.Defer(fun () -> (core :> IDisposable).Dispose())

        match core.Start() with
        | Ok() -> failwith "the service started on a pipe name it does not own"
        | Error problem -> Assert.Contains(sprintf "the pipe name '%s' is already in use by another process" pipeName, problem)

        Thread.Sleep 300
        Assert.Equal(0, ports.AdapterReads)
        // Stopping what never started is harmless.
        Assert.True(core.Stop(seconds 1.0, seconds 1.0)))

[<Fact>]
let ``an allowed user that is not a SID: start fails before anything runs`` () =
    within 60.0 (fun scope ->
        let log = LineCapture()
        let ports = FakePorts(log.Write)

        let options =
            { testOptions ports (newPipeName ()) with
                AllowedUserSids = [ "alice" ] }

        let core = ServiceCore.createWith ports options log.Write
        scope.Defer(fun () -> (core :> IDisposable).Dispose())

        match core.Start() with
        | Ok() -> failwith "started with an account that is not a SID"
        | Error problem -> Assert.Contains("'alice' is not a SID", problem)

        Assert.Equal(0, ports.AdapterReads))

[<Fact>]
let ``the notice that Windows is shutting down reaches the engine, which then starts nothing more`` () =
    within 60.0 (fun scope ->
        let log = LineCapture()
        let ports = FakePorts(log.Write)
        let pipeName = newPipeName ()
        let core = ServiceCore.createWith ports (testOptions ports pipeName) log.Write
        scope.Defer(fun () -> (core :> IDisposable).Dispose())
        Assert.Equal(Ok(), core.Start())
        Assert.True(eventually 5000 (fun () -> ports.AdapterReads > 0))
        Assert.True(core.SystemShutdown(seconds 2.0), "the engine took the notice in time")
        Assert.True(log.IndexOf "SHUTDOWN: Windows is shutting down; ICS left as it is" >= 0, log.Text)
        // From here on the ticks do nothing; requests are still served.
        Thread.Sleep 200
        let before = ports.AdapterReads
        Thread.Sleep 400
        // Only what 'status' itself reads may still be read.
        Assert.True (answerOf (ask pipeName Status)).Ok
        Assert.True(ports.AdapterReads - before <= 3, sprintf "%d reads after the notice" (ports.AdapterReads - before))
        Assert.Equal(0, ports.IcsChanges))

[<Fact>]
let ``stopping leaves ICS as it is`` () =
    within 60.0 (fun scope ->
        let log = LineCapture()
        let ports = FakePorts(log.Write)
        ports.ShareCable()
        let core = ServiceCore.createWith ports (testOptions ports (newPipeName ())) log.Write
        scope.Defer(fun () -> (core :> IDisposable).Dispose())
        Assert.Equal(Ok(), core.Start())
        Assert.True(eventually 5000 (fun () -> ports.AdapterReads > 5))
        Assert.True(core.Stop(seconds 2.0, seconds 5.0))
        Assert.Equal(0, ports.IcsChanges)
        Assert.True(IcsState.isOn ports.Ics))

// ---- fatal errors --------------------------------------------------------------------------

[<Fact>]
let ``an engine thread that keeps failing is fatal, once`` () =
    within 60.0 (fun scope ->
        let log = LineCapture()
        let ports = FakePorts(log.Write)
        let fatal = List<string>()

        let options =
            { testOptions ports (newPipeName ()) with
                FatalErrors = 3
                FatalWindowSeconds = 30.0 }

        let core = ServiceCore.createWith ports options log.Write
        scope.Defer(fun () -> (core :> IDisposable).Dispose())
        core.Fatal.Add(fun message -> lock fatal (fun () -> fatal.Add message))
        Assert.Equal(Ok(), core.Start())
        Assert.True(eventually 5000 (fun () -> ports.AdapterReads > 0))
        Thread.Sleep 200
        Assert.Empty(lock fatal (fun () -> List.ofSeq fatal))

        // From now on every tick throws out of the engine.
        ports.FailClock <- true
        Assert.True(eventually 10000 (fun () -> lock fatal (fun () -> fatal.Count > 0)), log.Text)
        Thread.Sleep 500
        let reported = lock fatal (fun () -> List.ofSeq fatal)
        let message = Assert.Single reported
        Assert.StartsWith("the engine thread reported 3 errors within 30 s, the last one: tick failed: ", message)
        Assert.Contains("the clock failed (test)", message)
        Assert.True(log.IndexOf "ENGINE ERROR: tick failed: the clock failed (test)" >= 0, log.Text)
        Assert.True(log.IndexOf "FATAL: the engine thread reported 3 errors" >= 0, log.Text))

[<Fact>]
let ``a few engine errors far apart are logged and are not fatal`` () =
    within 60.0 (fun scope ->
        let log = LineCapture()
        let ports = FakePorts(log.Write)
        let fatal = List<string>()

        let options =
            { testOptions ports (newPipeName ()) with
                FatalErrors = 1000
                FatalWindowSeconds = 30.0 }

        let core = ServiceCore.createWith ports options log.Write
        scope.Defer(fun () -> (core :> IDisposable).Dispose())
        core.Fatal.Add(fun message -> lock fatal (fun () -> fatal.Add message))
        Assert.Equal(Ok(), core.Start())
        Assert.True(eventually 5000 (fun () -> ports.AdapterReads > 0))
        ports.FailClock <- true
        Assert.True(log.WaitForText("ENGINE ERROR: tick failed", 5000), log.Text)
        ports.FailClock <- false
        let reads = ports.AdapterReads
        // The engine goes on ticking afterwards.
        Assert.True(eventually 5000 (fun () -> ports.AdapterReads > reads + 5))
        Assert.Empty(lock fatal (fun () -> List.ofSeq fatal)))

[<Fact>]
let ``an operation that never ended is fatal: only a new process gets rid of it`` () =
    within 60.0 (fun scope ->
        let log = LineCapture()
        let ports = FakePorts(log.Write)
        let fatal = List<string>()
        let stuck: string list ref = ref []

        let options =
            { testOptions ports (newPipeName ()) with
                Stuck = (fun () -> stuck.Value)
                StuckCheckSeconds = 0.05 }

        let core = ServiceCore.createWith ports options log.Write
        scope.Defer(fun () -> (core :> IDisposable).Dispose())
        core.Fatal.Add(fun message -> lock fatal (fun () -> fatal.Add message))
        Assert.Equal(Ok(), core.Start())
        Thread.Sleep 400
        Assert.Empty(lock fatal (fun () -> List.ofSeq fatal))

        stuck.Value <- [ "ICS disable (running for 130 s)" ]
        Assert.True(eventually 5000 (fun () -> lock fatal (fun () -> fatal.Count > 0)))
        Thread.Sleep 300

        Assert.Equal<string list>(
            [ "operation(s) that never ended: ICS disable (running for 130 s); only a new process gets rid of them" ],
            lock fatal (fun () -> List.ofSeq fatal)
        ))

[<Fact>]
let ``the options of the service: the tick of the settings, five errors a minute, no test account, no watchdog without Windows ports`` () =
    let ports = FakePorts(ignore)
    let options = ServiceCore.options ports settings "SomePipe"
    Assert.Equal("SomePipe", options.PipeName)
    Assert.Equal(settings.TickSeconds, options.TickSeconds)
    Assert.Equal<string list>(settings.AllowedUserSids, options.AllowedUserSids)
    Assert.Equal(None, options.ServerSidForTests)
    Assert.Equal(AppVersion.text, options.Version)
    Assert.Equal(5, options.FatalErrors)
    Assert.Equal(60.0, options.FatalWindowSeconds)
    Assert.Equal(0.0, options.StuckCheckSeconds)
    Assert.Empty(options.Stuck())

// ---- what the service must keep across its own restarts and failures ------------------------

[<Fact>]
let ``a restart of the service: a confirmed shutdown still keeps ICS off, and the pipe name is free for the new process`` () =
    within 60.0 (fun scope ->
        let log = LineCapture()
        // The same ports for both: the markers outlive the service, as the volatile registry key does.
        let ports = FakePorts(log.Write)
        ports.ShareCable()
        let pipeName = newPipeName ()

        let options =
            { testOptions ports pipeName with
                WrapHandler = (fun inner -> AdminHandler inner :> IRequestHandler) }

        let first = ServiceCore.createWith ports options log.Write
        scope.Defer(fun () -> (first :> IDisposable).Dispose())
        Assert.Equal(Ok(), first.Start())

        match PipeClient.openSession pipeName (seconds 10.0) with
        | Error error -> failwithf "no session: %A" error
        | Ok session ->
            use opened = session
            Assert.True (answerOf (opened.Send(ShutdownPrepare, seconds 10.0))).Ok
            Assert.True (answerOf (opened.Send(ShutdownConfirm, seconds 10.0))).Ok

        Assert.False(IcsState.isOn ports.Ics)
        // The service stops (a crash, an update, a restart by the Service Control Manager).
        Assert.True(first.Stop(seconds 2.0, seconds 5.0))
        Assert.Equal(Error PipeClientError.NotRunning, ask pipeName Status)

        let second = ServiceCore.createWith ports options log.Write
        scope.Defer(fun () -> (second :> IDisposable).Dispose())
        Assert.Equal(Ok(), second.Start())
        let status = (answerOf (ask pipeName Status)).Status.Value
        Assert.True(status.HoldActive, "the confirmed shutdown was inherited")
        Assert.True status.ConfirmedSecondsAgo.IsSome
        Assert.Equal(0, status.HoldSessions)
        // Not even on request: ICS stays off until Windows restarts.
        let refused = answerOf (ask pipeName IcsOn)
        Assert.False refused.Ok
        Assert.Equal(ResponseCode.HoldActive, refused.Code)
        Assert.True(eventually 2000 (fun () -> ports.AdapterReads > 0))
        Thread.Sleep 300
        Assert.False(IcsState.isOn ports.Ics))

[<Fact>]
let ``a shutdown that is prepared and then abandoned ends with its connection`` () =
    within 60.0 (fun scope ->
        let log = LineCapture()
        let ports = FakePorts(log.Write)
        let pipeName = newPipeName ()
        let core = ServiceCore.createWith ports (testOptions ports pipeName) log.Write
        scope.Defer(fun () -> (core :> IDisposable).Dispose())
        Assert.Equal(Ok(), core.Start())

        match PipeClient.openSession pipeName (seconds 10.0) with
        | Error error -> failwithf "no session: %A" error
        | Ok session ->
            use opened = session
            Assert.True (answerOf (opened.Send(ShutdownPrepare, seconds 10.0))).Ok
            // Seen from another connection: one shutdown is holding ICS off.
            let status = (answerOf (ask pipeName Status)).Status.Value
            Assert.True status.HoldActive
            Assert.Equal(1, status.HoldSessions)

        // The window was closed, or the script ended: the connection is gone, and so is the hold.
        Assert.True(
            eventually 5000 (fun () -> not (answerOf (ask pipeName Status)).Status.Value.HoldActive),
            "the hold ended with the connection"
        ))

[<Fact>]
let ``ICS cannot be read: status still answers ok and says so, and a shutdown is refused instead of confirmed blind`` () =
    within 60.0 (fun scope ->
        let log = LineCapture()
        let ports = FakePorts(log.Write)
        ports.IcsFailure <- Some "COMException 0x80040154: simulated"
        let pipeName = newPipeName ()
        let core = ServiceCore.createWith ports (testOptions ports pipeName) log.Write
        scope.Defer(fun () -> (core :> IDisposable).Dispose())
        Assert.Equal(Ok(), core.Start())

        let status = answerOf (ask pipeName Status)
        Assert.True status.Ok
        Assert.False status.Status.Value.IcsKnown
        Assert.Equal("COMException 0x80040154: simulated", status.Status.Value.IcsError)
        Assert.Equal(None, status.Ics)

        let prepared = answerOf (ask pipeName ShutdownPrepare)
        Assert.False prepared.Ok
        Assert.Equal(ResponseCode.IcsUnknown, prepared.Code)
        Assert.True(log.WaitForText("ICS READ ERROR: COMException 0x80040154: simulated", 5000), log.Text)

        // It comes back: the service goes on by itself.
        ports.IcsFailure <- None

        Assert.True(
            eventually 5000 (fun () -> (answerOf (ask pipeName Status)).Status.Value.IcsKnown),
            "ICS is read again"
        ))
