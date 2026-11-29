/// The client of the command line: what it reports when the service is missing, busy, silent,
/// gone or talking nonsense, and what it tells the server about its caller.
module UplinkAutoSwitch.Ipc.Tests.ClientTests

open System
open System.Diagnostics
open System.IO.Pipes
open System.Security.Principal
open System.Threading
open System.Threading.Tasks
open Xunit
open UplinkAutoSwitch
open UplinkAutoSwitch.Ipc
open UplinkAutoSwitch.Ipc.Tests.Support

let private timeout: Result<Response, PipeClientError> = Error PipeClientError.Timeout
let private notRunning: Result<Response, PipeClientError> = Error PipeClientError.NotRunning
let private disconnected: Result<Response, PipeClientError> = Error PipeClientError.Disconnected

/// A scripted server that is taken down when the test ends. Its script may wait for the gate,
/// which opens then.
let private scripted (scope: Scope) (pipeName: string) (script: ManualResetEventSlim -> NamedPipeServerStream -> unit) =
    let gate = new ManualResetEventSlim(false)
    let server = scope.Use(new ScriptedServer(pipeName, script gate))
    scope.Defer(fun () -> gate.Set())
    server

/// The answer the real server would give to a request line, with the given message.
let private answerTo (line: string) (message: string) : string =
    Protocol.encodeResponseWithId (Protocol.messageId line) (Response.ok message)

// ---- no service ------------------------------------------------------------------------------

[<Fact>]
let ``a request to a pipe that does not exist is refused at once as not running`` () =
    within 30.0 (fun _ ->
        let clock = Stopwatch.StartNew()
        // The time given is that of a real command: none of it is spent.
        Assert.Equal(notRunning, PipeClient.request (newPipeName ()) (seconds 60.0) Status)
        Assert.True(clock.ElapsedMilliseconds < 2000L, sprintf "reported after %d ms" clock.ElapsedMilliseconds)

        match PipeClient.openSession (newPipeName ()) (seconds 60.0) with
        | Error PipeClientError.NotRunning -> ()
        | Error other -> failwithf "expected NotRunning, got %A" other
        | Ok session ->
            (session :> IDisposable).Dispose()
            failwith "a session opened on a pipe that does not exist"

        Assert.True(clock.ElapsedMilliseconds < 4000L, sprintf "reported after %d ms" clock.ElapsedMilliseconds))

[<Fact>]
let ``a server that has stopped is not running for the next request`` () =
    within 30.0 (fun scope ->
        let name, server, _, _ = startTestServer scope
        Assert.True((requestOnce name Status).Ok)
        Assert.True(server.Stop(seconds 5.0), "the server did not stop cleanly")
        let clock = Stopwatch.StartNew()
        Assert.Equal(notRunning, PipeClient.request name (seconds 60.0) Status)
        Assert.True(clock.ElapsedMilliseconds < 2000L, sprintf "reported after %d ms" clock.ElapsedMilliseconds))

[<Fact>]
let ``an empty pipe name is an error of the caller, not a missing service`` () =
    match PipeClient.request "" (seconds 1.0) Status with
    | Error(PipeClientError.Protocol detail) -> Assert.Contains("pipe name", detail)
    | other -> failwithf "expected a protocol error, got %A" other

// ---- a service that does not answer ------------------------------------------------------------

[<Fact>]
let ``a server that takes the request and never answers gives a timeout`` () =
    within 30.0 (fun scope ->
        let name = newPipeName ()
        let received: string ref = ref null

        scripted scope name (fun gate pipe ->
            received.Value <- readLineFrom pipe
            gate.Wait())
        |> ignore

        let clock = Stopwatch.StartNew()
        let result = PipeClient.request name (seconds 1.0) ShutdownPrepare
        let elapsed = clock.ElapsedMilliseconds
        Assert.Equal(timeout, result)
        Assert.True(elapsed >= 900L, sprintf "gave up after only %d ms" elapsed)
        Assert.True(elapsed < 6000L, sprintf "gave up after %d ms" elapsed)
        // The request did go out: one line, numbered, as the protocol writes it.
        Assert.Equal("{\"v\":1,\"id\":1,\"cmd\":\"shutdown-prepare\"}", received.Value))

[<Fact>]
let ``a pipe whose every connection is taken gives a timeout, not a missing service`` () =
    within 30.0 (fun scope ->
        let name = newPipeName ()
        // One instance, and the first client keeps it.
        scripted scope name (fun gate _ -> gate.Wait()) |> ignore
        let first = connectRaw scope name
        Assert.True(first.Pipe.IsConnected)

        let clock = Stopwatch.StartNew()
        Assert.Equal(timeout, PipeClient.request name (seconds 1.0) Status)
        let elapsed = clock.ElapsedMilliseconds
        Assert.True(elapsed >= 900L, sprintf "gave up after only %d ms" elapsed)
        Assert.True(elapsed < 6000L, sprintf "gave up after %d ms" elapsed)

        match PipeClient.openSession name (seconds 0.5) with
        | Error PipeClientError.Timeout -> ()
        | Error other -> failwithf "expected Timeout, got %A" other
        | Ok session ->
            (session :> IDisposable).Dispose()
            failwith "a session opened on a pipe without a free connection")

[<Fact>]
let ``a service that goes away while a client waits for a free connection is reported as not running, without waiting on`` () =
    within 30.0 (fun scope ->
        let name = newPipeName ()
        let busy = scripted scope name (fun gate _ -> gate.Wait())
        let first = connectRaw scope name
        let result: Result<Response, PipeClientError> option ref = ref None
        let clock = Stopwatch.StartNew()

        let waiting =
            startThread "waiting client" (fun () -> result.Value <- Some(PipeClient.request name (seconds 20.0) Status))

        Thread.Sleep 600
        Assert.True(result.Value.IsNone, sprintf "the client did not wait: %A" result.Value)
        // The service ends: its pipe disappears.
        (first :> IDisposable).Dispose()
        (busy :> IDisposable).Dispose()
        Assert.True(waiting.Join 10000, "the client went on waiting for a pipe that is gone")
        Assert.Equal(Some notRunning, result.Value)
        Assert.True(clock.ElapsedMilliseconds < 8000L, sprintf "reported after %d ms" clock.ElapsedMilliseconds))

[<Fact>]
let ``a server that closes the connection instead of answering gives disconnected`` () =
    within 30.0 (fun scope ->
        let name = newPipeName ()

        scripted scope name (fun _ pipe ->
            readLineFrom pipe |> ignore
            pipe.Dispose())
        |> ignore

        Assert.Equal(disconnected, PipeClient.request name (seconds 10.0) Status))

[<Fact>]
let ``an answer that is not JSON, or not an answer, is a protocol error`` () =
    within 30.0 (fun scope ->
        let nonsenses =
            [ "this is not json"
              "[1,2,3]"
              "{\"v\":1,\"id\":1,\"message\":\"no ok and no code\"}"
              // Valid JSON whose text cannot be a string: half of a surrogate pair, escaped.
              "{\"v\":1,\"id\":1,\"ok\":true,\"code\":\"ok\",\"message\":\"\\ud800\"}" ]

        for nonsense in nonsenses do
            let name = newPipeName ()

            scripted scope name (fun gate pipe ->
                readLineFrom pipe |> ignore
                writeLineTo pipe nonsense
                gate.Wait())
            |> ignore

            match PipeClient.request name (seconds 10.0) Status with
            | Error(PipeClientError.Protocol detail) -> Assert.NotEqual<string>("", detail)
            | other -> failwithf "'%s' was taken for %A" nonsense other)

[<Fact>]
let ``lines with the number of another request and empty lines are skipped`` () =
    within 30.0 (fun scope ->
        let name = newPipeName ()

        scripted scope name (fun gate pipe ->
            let line = readLineFrom pipe
            writeLineTo pipe (Protocol.encodeResponseWithId (Some 99) (Response.ok "for another request"))
            writeLineTo pipe ""
            writeLineTo pipe (Protocol.encodeResponseWithId (Some 0) (Response.error ResponseCode.IcsFailed "old"))
            writeLineTo pipe (answerTo line "mine")
            gate.Wait())
        |> ignore

        let answer = expectAnswer (PipeClient.request name (seconds 10.0) Status)
        Assert.True(answer.Ok)
        Assert.Equal("mine", answer.Message))

[<Fact>]
let ``a line without a number is about the connection and ends the wait`` () =
    within 30.0 (fun scope ->
        let name = newPipeName ()

        scripted scope name (fun _ pipe ->
            readLineFrom pipe |> ignore
            // What the real server says before it closes a connection.
            writeLineTo pipe (Protocol.encodeResponse (Response.error ResponseCode.BadRequest "request line too long"))
            pipe.Dispose())
        |> ignore

        let answer = expectAnswer (PipeClient.request name (seconds 10.0) Status)
        Assert.False(answer.Ok)
        Assert.Equal(ResponseCode.BadRequest, answer.Code)
        Assert.Equal("request line too long", answer.Message))

// ---- sessions ----------------------------------------------------------------------------------

[<Fact>]
let ``after a timeout the session stays usable and the late answer is not taken for the next one`` () =
    within 30.0 (fun scope ->
        let name, _, handler, _ = startTestServer scope
        let latch = newLatch scope

        handler.Respond <-
            fun _ _ request ->
                match request with
                | ShutdownPrepare -> latch.Task
                | other -> Task.FromResult(Response.ok ("answer to " + Protocol.commandName other))

        let session = openSession scope name
        let clock = Stopwatch.StartNew()
        Assert.Equal(timeout, session.Send(ShutdownPrepare, seconds 0.4))
        Assert.True(clock.ElapsedMilliseconds >= 300L, sprintf "gave up after only %d ms" clock.ElapsedMilliseconds)
        Assert.True(handler.WaitStarted(1, ShutdownPrepare, 5000), "the request did not reach the handler")
        // The request completes after the client gave up on it: its answer is on the wire first.
        latch.Release(Response.ok "late answer to shutdown-prepare")
        Assert.True(handler.WaitFinished(1, ShutdownPrepare, 5000))
        Assert.Equal("answer to status", (send session Status).Message)
        Assert.Equal("answer to pause", (send session Pause).Message)
        Assert.Equal<(int * Request) list>([ 1, ShutdownPrepare; 1, Status; 1, Pause ], handler.Requests))

[<Fact>]
let ``a request sent while an earlier one is still running waits its turn and gets its own answer`` () =
    within 30.0 (fun scope ->
        let name, _, handler, _ = startTestServer scope

        handler.Respond <-
            fun _ _ request ->
                match request with
                | ShutdownPrepare -> after 700 (Response.ok "slow")
                | _ -> Task.FromResult(Response.ok "quick")

        let session = openSession scope name
        Assert.Equal(timeout, session.Send(ShutdownPrepare, seconds 0.2))
        // Sent while the first is in the handler: answered after it, and not with its answer.
        Assert.Equal("quick", (expectAnswer (session.Send(Status, seconds 10.0))).Message)

        Assert.Equal<HandlerEvent list>(
            [ Started(1, ShutdownPrepare); Finished(1, ShutdownPrepare); Started(1, Status); Finished(1, Status) ],
            handler.Events
        ))

[<Fact>]
let ``no time at all is a timeout and nothing is sent`` () =
    within 30.0 (fun scope ->
        let name, _, handler, _ = startTestServer scope
        let session = openSession scope name
        Assert.Equal(timeout, session.Send(IcsOff, TimeSpan.Zero))
        Assert.Equal(timeout, session.Send(IcsOff, seconds -1.0))
        Assert.True((send session Status).Ok)
        Assert.Equal<(int * Request) list>([ 1, Status ], handler.Requests))

[<Fact>]
let ``a session that was closed answers disconnected and a one-shot request closes its connection`` () =
    within 30.0 (fun scope ->
        let name, _, handler, _ = startTestServer scope
        let session = openSession scope name
        Assert.True((send session Status).Ok)
        (session :> IDisposable).Dispose()
        (session :> IDisposable).Dispose()
        Assert.Equal(disconnected, session.Send(Status, seconds 5.0))
        Assert.True(handler.WaitClosed(1, 5000), "the end of the session was not reported")

        Assert.True((requestOnce name ShutdownPrepare).Ok)
        // Nothing keeps the connection of a one-shot request: its session ends with the answer.
        Assert.True(handler.WaitClosed(2, 5000), "the one-shot request left its connection open"))

[<Fact>]
let ``a session whose server stops answers disconnected, then not running for a new one`` () =
    within 30.0 (fun scope ->
        let name, server, _, _ = startTestServer scope
        let session = openSession scope name
        Assert.True((send session Status).Ok)
        Assert.True(server.Stop(seconds 5.0), "the server did not stop cleanly")
        Assert.Equal(disconnected, session.Send(Status, seconds 5.0))
        Assert.Equal(disconnected, session.Send(Status, seconds 5.0))
        Assert.Equal(notRunning, PipeClient.request name (seconds 5.0) Status))

[<Fact>]
let ``the process at the other end of a session is the one that serves the pipe`` () =
    within 30.0 (fun scope ->
        let name, _, _, _ = startTestServer scope
        let session = openSession scope name
        // Before any request, as the command line asks it.
        Assert.Equal<Result<int, string>>(Ok Environment.ProcessId, PipeClient.serverProcessId session)
        Assert.True((send session Status).Ok)
        Assert.Equal<Result<int, string>>(Ok Environment.ProcessId, session.ServerProcessId())
        (session :> IDisposable).Dispose()

        match PipeClient.serverProcessId session with
        | Error detail -> Assert.NotEqual<string>("", detail)
        | Ok processId -> failwithf "a closed session still named process %d" processId)

// ---- what the client lets the server do ---------------------------------------------------------

[<Fact>]
let ``the client lets the server see who is calling but not act in its name`` () =
    within 30.0 (fun scope ->
        let name = newPipeName ()
        let seen: (TokenImpersonationLevel * string) option ref = ref None
        let failure: string ref = ref ""

        scripted scope name (fun gate pipe ->
            let line = readLineFrom pipe

            try
                pipe.RunAsClient(fun () ->
                    use identity = WindowsIdentity.GetCurrent()
                    seen.Value <- Some(identity.ImpersonationLevel, identity.User.Value))
            with ex ->
                failure.Value <- ex.ToString()

            writeLineTo pipe (answerTo line "seen")
            gate.Wait())
        |> ignore

        Assert.Equal("seen", (requestOnce name Status).Message)
        Assert.Equal("", failure.Value)
        Assert.Equal(Some(TokenImpersonationLevel.Identification, Me.sid), seen.Value))

[<Fact>]
let ``what the client writes is UTF-8 without byte order mark, one line feed per request`` () =
    within 30.0 (fun scope ->
        let name = newPipeName ()
        let received = Collections.Generic.List<byte>()

        scripted scope name (fun gate pipe ->
            let one: byte[] = Array.zeroCreate 1
            let mutable lines = 0

            while lines < 2 && pipe.Read(one, 0, 1) = 1 do
                received.Add one.[0]

                if one.[0] = 10uy then
                    lines <- lines + 1
                    let text = Text.Encoding.UTF8.GetString(received.ToArray())
                    let last = text.TrimEnd('\n').Split('\n') |> Array.last
                    writeLineTo pipe (answerTo last "ok")

            gate.Wait())
        |> ignore

        let session = openSession scope name
        Assert.True((send session Status).Ok)
        Assert.True((send session (ShutdownCancel true)).Ok)

        let expected =
            "{\"v\":1,\"id\":1,\"cmd\":\"status\"}\n{\"v\":1,\"id\":2,\"cmd\":\"shutdown-cancel\",\"confirmed\":true}\n"

        Assert.Equal<byte[]>(Text.UTF8Encoding(false).GetBytes expected, received.ToArray()))
