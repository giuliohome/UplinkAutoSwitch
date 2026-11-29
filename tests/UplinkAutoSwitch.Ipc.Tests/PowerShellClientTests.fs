/// The Windows PowerShell 5.1 client (ps\UplinkPipeClient.ps1), run as a real process against
/// the real server: what Pre-Shutdown.ps1 does with it, and what the server sees when that
/// process ends or is killed.
module UplinkAutoSwitch.Ipc.Tests.PowerShellClientTests

open System
open System.Collections.Generic
open System.Diagnostics
open System.IO
open System.IO.Pipes
open System.Security.Principal
open System.Text
open System.Threading
open System.Threading.Tasks
open Xunit
open UplinkAutoSwitch
open UplinkAutoSwitch.Ipc
open UplinkAutoSwitch.Ipc.Tests.Support

/// Exit code of the script, which must end within the time given.
let private exitCode (run: PowerShellRun) (timeoutMs: int) : int =
    match run.WaitForExit timeoutMs with
    | Some code -> code
    | None -> failwithf "the script is still running after %d ms. Output so far:\n%s" timeoutMs run.Transcript

/// The script must have ended well and written nothing to its error stream.
let private expectCleanExit (run: PowerShellRun) : unit =
    let code = exitCode run 90000
    Assert.True((code = 0), sprintf "exit code %d. Output:\n%s" code run.Transcript)
    Assert.True(run.Errors.IsEmpty, "the script wrote errors:\n" + run.Transcript)
    Assert.StartsWith("5.1.", run.Line "powershell")

/// The value after "name=" in a line of "name=value" pairs separated by spaces.
let private field (name: string) (line: string) : string =
    let marker = name + "="

    line.Split(' ')
    |> Array.tryFind (fun part -> part.StartsWith(marker, StringComparison.Ordinal))
    |> Option.map (fun part -> part.Substring marker.Length)
    |> Option.defaultWith (fun () -> failwithf "no '%s' in: %s" name line)

[<Fact>]
let ``the scripts are pure ASCII without a byte order mark and define the three client functions`` () =
    for file in [ "UplinkPipeClient.ps1"; "Run-UplinkClientScenario.ps1" ] do
        let bytes = File.ReadAllBytes(Path.Combine(scriptFolder, file))
        Assert.True(bytes.Length > 0, file + " is empty")

        let odd =
            bytes
            |> Array.tryFindIndex (fun value -> value > 126uy || (value < 32uy && value <> 9uy && value <> 10uy && value <> 13uy))

        Assert.True(odd.IsNone, sprintf "%s: byte %A at offset %A is not plain ASCII" file (odd |> Option.map (fun at -> bytes.[at])) odd)

    let client = File.ReadAllText(Path.Combine(scriptFolder, "UplinkPipeClient.ps1"))

    for name in [ "Open-UplinkSession"; "Invoke-UplinkRequest"; "Close-UplinkSession" ] do
        Assert.Contains("\nfunction " + name + " {", client)

[<Fact>]
let ``the script holds a session: prepare, a slow confirm with progress, more requests, then its process ends`` () =
    within 150.0 (fun scope ->
        let name, server, handler, _ = startTestServer scope

        handler.Respond <-
            fun _ _ request ->
                match request with
                | ShutdownPrepare ->
                    Task.FromResult
                        { Response.ok "ICS is off: sharing switched off on 2 connections." with
                            Ics = Some IcsState.off
                            Changed = [ "Ethernet_Private"; "Wi-Fi 9" ] }
                | ShutdownConfirm -> after 2600 (Response.ok "shutdown confirmed.")
                | Status ->
                    Task.FromResult
                        { Response.ok "status" with
                            Ics = Some sampleStatus.Ics
                            Status = Some sampleStatus }
                | _ -> Task.FromResult(Response.ok "cancelled.")

        let run = startPowerShell scope name "session" ""
        expectCleanExit run

        // What the script saw, under Set-StrictMode -Version Latest.
        Assert.Equal("ok", field "status" (run.Line "open"))

        Assert.Equal(
            "status=ok ok=True code=ok id=1 message=ICS is off: sharing switched off on 2 connections.",
            run.Line "prepare"
        )

        Assert.Equal("public=0 private=0 changed=Ethernet_Private+Wi-Fi 9", run.Line "prepare-details")
        // The answer to the confirmation took 2.6 s: the progress block ran after one and two.
        let progress = run.LinesOf "progress"
        Assert.True(progress.Length >= 2, sprintf "progress was reported %d times. Output:\n%s" progress.Length run.Transcript)
        Assert.Equal<string list>([ "1"; "2" ], List.truncate 2 progress)
        Assert.Equal("status=ok ok=True code=ok id=2 message=shutdown confirmed.", run.Line "confirm")
        let confirmMs = Int64.Parse(run.Line "confirm-ms")
        Assert.True(confirmMs >= 2400L, sprintf "the confirmation was answered after %d ms" confirmMs)
        // A second and a third request on the same connection, with what ConvertFrom-Json made of them.
        Assert.Equal("status=ok ok=True code=ok id=3 message=status", run.Line "status")
        Assert.Equal("mode=auto holdSessions=2 icsKnown=True ssid=HomeNet-0042", run.Line "status-details")
        Assert.Equal("status=ok ok=True code=ok id=4 message=cancelled.", run.Line "cancel")
        Assert.Equal("True", run.Line "alive")
        Assert.Contains("done", run.Output)

        // What the server saw: one session, the four requests in order, the same caller.
        Assert.Equal<(int * Request) list>(
            [ 1, ShutdownPrepare; 1, ShutdownConfirm; 1, Status; 1, ShutdownCancel true ],
            handler.Requests
        )

        for session, identity in handler.Identities do
            Assert.Equal(1, session)
            Assert.Equal(Me.sid, identity.Sid)
            Assert.Equal(Me.name, identity.Name)
            Assert.Equal(Me.isElevated, identity.IsElevatedAdmin)
            Assert.Equal(Me.isSystem, identity.IsSystem)

        // The script never closed anything: its process ended, and with it the session.
        Assert.True(handler.WaitClosed(1, 10000), "the end of the session was not reported")
        stopAndExpectClosedOnce server handler [ 1 ]
        Assert.Equal(Closed 1, List.last handler.Events))

[<Fact>]
let ``the session of a client process that is killed ends at once, exactly once`` () =
    within 150.0 (fun scope ->
        let name, server, handler, _ = startTestServer scope
        // Connects, sends one request, then sleeps for two minutes.
        let run = startPowerShell scope name "hold" "-HoldSeconds 120"

        Assert.True(
            run.WaitForLine((fun line -> line = "READY"), 90000),
            "the script did not get as far as holding its session. Output:\n" + run.Transcript
        )

        Assert.Equal("status=ok ok=True code=ok id=1 message=answer to status", run.Line "status")
        Assert.Equal<(int * Request) list>([ 1, Status ], handler.Requests)
        // Idle, but there: the session lasts as long as the process keeps its connection.
        Thread.Sleep 500
        Assert.False(run.HasExited, "the script ended by itself. Output:\n" + run.Transcript)
        Assert.Empty(handler.ClosedSessions)
        Assert.Equal(1, server.SessionCount)

        let clock = Stopwatch.StartNew()
        run.Kill()
        Assert.True(handler.WaitClosed(1, 10000), "the end of the session of the killed process was not reported")
        // Milliseconds, measured; the limit only allows for a busy computer.
        Assert.True(clock.ElapsedMilliseconds < 5000L, sprintf "reported %d ms after the kill" clock.ElapsedMilliseconds)
        Assert.True(eventually 5000 (fun () -> server.SessionCount = 0))
        stopAndExpectClosedOnce server handler [ 1 ]
        Assert.Equal<HandlerEvent list>([ Started(1, Status); Finished(1, Status); Closed 1 ], handler.Events))

[<Fact>]
let ``a client process killed while its request is running: the session ends when the request does`` () =
    within 150.0 (fun scope ->
        let name, server, handler, log = startTestServer scope
        let latch = newLatch scope
        handler.Respond <- fun _ _ _ -> latch.Task
        let run = startPowerShell scope name "hold" "-HoldSeconds 120"

        Assert.True(
            handler.WaitStarted(1, Status, 90000),
            "the request of the script did not reach the handler. Output:\n" + run.Transcript
        )

        let clock = Stopwatch.StartNew()
        run.Kill()

        let noticed =
            log.WaitFor((fun line -> line.Contains "the client left while 'status' was still running"), 10000)

        Assert.True(noticed, "the server did not notice the killed process. Log:\n" + log.Text)
        Assert.True(clock.ElapsedMilliseconds < 5000L, sprintf "noticed %d ms after the kill" clock.ElapsedMilliseconds)
        // The request cannot be taken back: the handler hears of the end only after it.
        Thread.Sleep 400
        Assert.Empty(handler.ClosedSessions)
        Assert.Equal(1, server.SessionCount)
        latch.Release(Response.ok "done for nobody")
        Assert.True(handler.WaitClosed(1, 10000), "the end of the session was not reported")
        stopAndExpectClosedOnce server handler [ 1 ]
        Assert.Equal<HandlerEvent list>([ Started(1, Status); Finished(1, Status); Closed 1 ], handler.Events))

[<Fact>]
let ``with no service the script says not running at once, whatever time it was given`` () =
    within 150.0 (fun scope ->
        let name = newPipeName ()
        let run = startPowerShell scope name "open" "-TimeoutSeconds 60"
        expectCleanExit run
        let opened = run.Line "open"
        Assert.Equal("not-running", field "status" opened)
        Assert.True(Int64.Parse(field "ms" opened) < 5000L, opened)
        Assert.Contains("message=no pipe named " + name + ": the service is not running", opened)
        // A session that never opened can be closed, twice, and used: it just says so.
        Assert.Equal("status=not-running", run.Line "closed")

        Assert.Equal(
            "status=disconnected ok=False code=disconnected id=0 message=the session is not open",
            run.Line "after-close"
        ))

[<Fact>]
let ``on a pipe without a free connection the script says timeout after the time it was given`` () =
    within 150.0 (fun scope ->
        let name = newPipeName ()
        let gate = new ManualResetEventSlim(false)
        // One instance, kept by the first client: the pipe exists, but nobody else gets in.
        scope.Use(new ScriptedServer(name, (fun _ -> gate.Wait()))) |> ignore
        scope.Defer(fun () -> gate.Set())
        let first = connectRaw scope name
        Assert.True(first.Pipe.IsConnected)

        let run = startPowerShell scope name "open" "-TimeoutSeconds 2"
        expectCleanExit run
        let opened = run.Line "open"
        Assert.Equal("timeout", field "status" opened)
        let waited = Int64.Parse(field "ms" opened)
        Assert.True(waited >= 1900L, opened)
        Assert.True(waited < 20000L, opened)
        Assert.Contains("message=no connection to the service within 2 s", opened)
        Assert.Equal("status=timeout", run.Line "closed"))

[<Fact>]
let ``on a pipe that does not admit its account the script says access denied`` () =
    within 150.0 (fun scope ->
        let name = newPipeName ()
        let handler = FakeHandler()
        // As in production, and without the account of the tests on the list.
        let server, _ = startServer scope (productionOptions name [ strangerSid ]) handler
        let run = startPowerShell scope name "open" "-TimeoutSeconds 20"
        expectCleanExit run
        let opened = run.Line "open"

        if Me.isElevated || Me.isSystem then
            // Elevated, the account is admitted as a member of Administrators.
            Assert.Equal("ok", field "status" opened)
            Assert.Equal("status=closed", run.Line "closed")
        else
            Assert.Equal("access-denied", field "status" opened)
            Assert.True(Int64.Parse(field "ms" opened) < 10000L, opened)
            Assert.Equal("status=access-denied", run.Line "closed")
            Assert.Equal(0, server.SessionCount)
            Assert.Empty(handler.Events))

[<Fact>]
let ``a request the script gave up on does not confuse the next: the late answer is discarded`` () =
    within 150.0 (fun scope ->
        let name, _, handler, _ = startTestServer scope

        handler.Respond <-
            fun _ _ request ->
                match request with
                | ShutdownPrepare -> after 2500 (Response.ok "late answer to shutdown-prepare")
                | other -> Task.FromResult(Response.ok ("answer to " + Protocol.commandName other))

        let run = startPowerShell scope name "timeout" ""
        expectCleanExit run
        // Gave up after its one second...
        Assert.Equal("status=timeout ok=False code=timeout id=1 message=no answer from the service within 1 s", run.Line "slow")
        // (Not much later either: the answer came after 2.5 s, and the script did not see it.)
        let slowMs = Int64.Parse(run.Line "slow-ms")
        Assert.True(slowMs >= 900L, sprintf "gave up after only %d ms" slowMs)
        // ...with the connection still good...
        Assert.Equal("True", run.Line "alive")
        // ...and the next request got its own answer, not the one that arrived in between.
        Assert.Equal("status=ok ok=True code=ok id=2 message=answer to status", run.Line "next")
        Assert.Equal<(int * Request) list>([ 1, ShutdownPrepare; 1, Status ], handler.Requests)
        Assert.True(handler.WaitClosed(1, 10000), "the end of the session was not reported"))

[<Fact>]
let ``the script notices a service that stops under an idle session, without sending anything`` () =
    within 150.0 (fun scope ->
        let name, server, handler, _ = startTestServer scope
        let run = startPowerShell scope name "server-stop" ""

        Assert.True(
            run.WaitForLine((fun line -> line = "READY"), 90000),
            "the script did not get as far as holding its session. Output:\n" + run.Transcript
        )

        Assert.Equal("True", run.Line "alive-before")
        Assert.True(server.Stop(seconds 5.0), "the server did not stop cleanly")
        expectCleanExit run
        Assert.Equal("False", run.Line "alive-after")
        // A request on the dead session says so, and so does the next.
        let late = run.Line "late"
        Assert.StartsWith("status=disconnected ok=False code=disconnected id=2 message=", late)
        Assert.Equal("status=disconnected ok=False code=disconnected id=0 message=the session is not open", run.Line "again")
        Assert.Equal<(int * Request) list>([ 1, Status ], handler.Requests)
        Assert.Equal<int list>([ 1 ], handler.ClosedSessions))

[<Fact>]
let ``the script shows the words of a server that refuses its connection`` () =
    within 150.0 (fun scope ->
        let name = newPipeName ()
        let handler = FakeHandler()
        let server, _ = startServer scope { testOptions name with MaxConnections = 1 } handler
        // The one place is taken.
        let holder = openSession scope name
        Assert.True((send holder Status).Ok)

        let run = startPowerShell scope name "once" ""
        expectCleanExit run
        Assert.Equal("ok", field "status" (run.Line "open"))

        Assert.Equal(
            "status=ok ok=False code=internal id=1 message=too many connections (1): try again later",
            run.Line "status"
        )

        Assert.StartsWith("status=disconnected ok=False code=disconnected ", run.Line "again")
        // The holder is not disturbed, and the handler never heard of the refused connection.
        Assert.True((send holder Status).Ok)
        Assert.Equal<(int * Request) list>([ 1, Status; 1, Status ], handler.Requests)
        Assert.Equal(1, server.SessionCount)
        Assert.Empty(handler.ClosedSessions))

[<Fact>]
let ``the script lets the server see who is calling but not act in its name, and writes UTF-8 without a byte order mark`` () =
    within 150.0 (fun scope ->
        let name = newPipeName ()
        let gate = new ManualResetEventSlim(false)
        let received = List<byte>()
        let seen: (TokenImpersonationLevel * string) option ref = ref None
        let failure: string ref = ref ""

        let script (pipe: NamedPipeServerStream) : unit =
            let one: byte[] = Array.zeroCreate 1
            let mutable lines = 0

            while lines < 2 && pipe.Read(one, 0, 1) = 1 do
                lock received (fun () -> received.Add one.[0])

                if one.[0] = 10uy then
                    lines <- lines + 1

                    if lines = 1 then
                        try
                            pipe.RunAsClient(fun () ->
                                use identity = WindowsIdentity.GetCurrent()
                                seen.Value <- Some(identity.ImpersonationLevel, identity.User.Value))
                        with ex ->
                            failure.Value <- ex.ToString()

                    writeLineTo pipe (Protocol.encodeResponseWithId (Some lines) (Response.ok "scripted"))

            gate.Wait()

        scope.Use(new ScriptedServer(name, script)) |> ignore
        scope.Defer(fun () -> gate.Set())

        let run = startPowerShell scope name "once" ""
        expectCleanExit run
        Assert.Equal("status=ok ok=True code=ok id=1 message=scripted", run.Line "status")
        Assert.Equal("status=ok ok=True code=ok id=2 message=scripted", run.Line "again")
        Assert.Equal("", failure.Value)
        Assert.Equal(Some(TokenImpersonationLevel.Identification, Me.sid), seen.Value)

        // Byte for byte: no byte order mark in front, one line feed after each request.
        let expected = "{\"v\":1,\"id\":1,\"cmd\":\"status\"}\n{\"v\":1,\"id\":2,\"cmd\":\"status\"}\n"
        let bytes = lock received (fun () -> received.ToArray())
        Assert.Equal<byte[]>(UTF8Encoding(false).GetBytes expected, bytes))
