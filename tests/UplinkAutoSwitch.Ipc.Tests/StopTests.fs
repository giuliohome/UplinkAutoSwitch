/// Stopping the server: how long it takes, what the handler and the clients see, what is left.
module UplinkAutoSwitch.Ipc.Tests.StopTests

open System
open System.Diagnostics
open System.IO
open System.Threading
open System.Threading.Tasks
open Xunit
open UplinkAutoSwitch
open UplinkAutoSwitch.Ipc
open UplinkAutoSwitch.Ipc.Tests.Support

let private disconnected: Result<Response, PipeClientError> = Error PipeClientError.Disconnected

/// Names of the pipes that exist right now and match the given name. Listing the names opens
/// nothing: the server sees no connection.
let private pipesNamed (pipeName: string) : string list =
    Directory.GetFiles(@"\\.\pipe\", pipeName)
    |> Array.map Path.GetFileName
    |> List.ofArray

[<Fact>]
let ``stop with open sessions returns promptly, and by then the handler has heard of every end`` () =
    within 30.0 (fun scope ->
        let name, server, handler, log = startTestServer scope
        let sessions = [ for _ in 1..6 -> openSession scope name ]

        for session in sessions do
            Assert.True((send session ShutdownPrepare).Ok)

        // Two more that never said anything.
        let silent = [ connectRaw scope name; connectRaw scope name ]
        Assert.True(eventually 5000 (fun () -> server.SessionCount = 8), "not every connection was admitted")
        Assert.Empty(handler.ClosedSessions)

        let clock = Stopwatch.StartNew()
        let clean = server.Stop(seconds 10.0)
        let elapsed = clock.ElapsedMilliseconds
        // Read at once: nothing may arrive after Stop has returned.
        let closedAtReturn = handler.ClosedSessions
        Assert.True(clean, "the server did not see every session end. Log:\n" + log.Text)
        // Measured in milliseconds; the limit is far below the time given to requests in flight.
        Assert.True(elapsed < 3000L, sprintf "stopping took %d ms" elapsed)
        Assert.Equal<int list>([ 1..8 ], List.sort closedAtReturn)
        Assert.Equal(0, server.SessionCount)
        Thread.Sleep 200
        Assert.Equal<int list>(closedAtReturn, handler.ClosedSessions)

        // The clients see their connections closed.
        for session in sessions do
            Assert.Equal(disconnected, session.Send(Status, seconds 5.0))

        for client in silent do
            Assert.True(client.ExpectEnd 5000, "a silent connection was not closed")

        // No request was started for the stop, and none after it.
        Assert.Equal(6, handler.Requests.Length))

[<Fact>]
let ``after stop the pipe name is free: no client finds it and a new server can take it`` () =
    within 30.0 (fun scope ->
        let name, server, _, _ = startTestServer scope
        let session = openSession scope name
        Assert.True((send session Status).Ok)
        Assert.Equal<string list>([ name ], pipesNamed name)
        Assert.True(server.Stop(seconds 5.0), "the server did not stop cleanly")
        Assert.Empty(pipesNamed name)
        Assert.False(Native.pipeExists name)

        Assert.Equal<Result<Response, PipeClientError>>(
            Error PipeClientError.NotRunning,
            PipeClient.request name (seconds 5.0) Status
        )

        let handler = FakeHandler()
        let successor, _ = startServer scope (testOptions name) handler
        Assert.True((requestOnce name Status).Ok)
        // A new server numbers its sessions from the start.
        Assert.Equal<(int * Request) list>([ 1, Status ], handler.Requests)
        Assert.True(successor.Stop(seconds 5.0)))

[<Fact>]
let ``stop lets a request in flight complete and be answered, then ends its session`` () =
    within 30.0 (fun scope ->
        let name, server, handler, _ = startTestServer scope

        handler.Respond <-
            fun _ _ request ->
                match request with
                | ShutdownConfirm -> after 600 (Response.ok "confirmed while stopping")
                | _ -> Task.FromResult(Response.ok "fast")

        let session = openSession scope name
        let answer: Result<Response, PipeClientError> option ref = ref None

        let waiting =
            startThread "client" (fun () -> answer.Value <- Some(session.Send(ShutdownConfirm, seconds 20.0)))

        Assert.True(handler.WaitStarted(1, ShutdownConfirm, 5000), "the request did not reach the handler")
        let clock = Stopwatch.StartNew()
        Assert.True(server.Stop(seconds 10.0), "the server did not see every session end")
        let elapsed = clock.ElapsedMilliseconds
        Assert.True(elapsed >= 300L, sprintf "stop returned after %d ms, before the request completed" elapsed)
        Assert.True(elapsed < 5000L, sprintf "stopping took %d ms" elapsed)

        // The handler heard of the end after the request, and before Stop returned.
        Assert.Equal<HandlerEvent list>(
            [ Started(1, ShutdownConfirm); Finished(1, ShutdownConfirm); Closed 1 ],
            handler.Events
        )

        // The client got the answer of the request that was running, then lost the connection.
        Assert.True(waiting.Join 10000, "the client got no answer")
        Assert.Equal("confirmed while stopping", (expectAnswer answer.Value.Value).Message)
        Assert.Equal(disconnected, session.Send(Status, seconds 5.0)))

[<Fact>]
let ``stop does not wait beyond its time for a request in flight, and that session ends when the request does`` () =
    within 30.0 (fun scope ->
        let name, server, handler, log = startTestServer scope
        let latch = newLatch scope

        handler.Respond <-
            fun _ _ request ->
                match request with
                | IcsOff -> latch.Task
                | _ -> Task.FromResult(Response.ok "fast")

        let busy = openSession scope name
        let busyAnswer: Result<Response, PipeClientError> option ref = ref None

        let waiting =
            startThread "busy client" (fun () -> busyAnswer.Value <- Some(busy.Send(IcsOff, seconds 20.0)))

        Assert.True(handler.WaitStarted(1, IcsOff, 5000), "the request did not reach the handler")
        let idle = openSession scope name
        Assert.True((send idle Status).Ok)

        let clock = Stopwatch.StartNew()
        let clean = server.Stop(seconds 0.5)
        let elapsed = clock.ElapsedMilliseconds
        Assert.False(clean, "Stop reported every session ended while a request was still running")
        Assert.True(elapsed >= 400L, sprintf "stop gave the request only %d ms" elapsed)
        Assert.True(elapsed < 4000L, sprintf "stopping took %d ms" elapsed)

        // The idle session is over; the busy one is not: its request cannot be taken back.
        Assert.Equal<int list>([ 2 ], handler.ClosedSessions)
        // All the same nothing is left of the pipe, and both clients have lost their connection.
        Assert.False(Native.pipeExists name)
        Assert.True(waiting.Join 10000, "the busy client went on waiting")
        Assert.Equal(Some disconnected, busyAnswer.Value)
        Assert.Equal(disconnected, idle.Send(Status, seconds 5.0))

        Thread.Sleep 300
        Assert.Equal<int list>([ 2 ], handler.ClosedSessions)
        latch.Release(Response.ok "done at last")
        Assert.True(handler.WaitClosed(1, 5000), "the end of the busy session was never reported")
        Thread.Sleep 200

        Assert.Equal<HandlerEvent list>(
            [ Started(1, IcsOff); Started(2, Status); Finished(2, Status); Closed 2; Finished(1, IcsOff); Closed 1 ],
            handler.Events
        )

        Assert.True(
            log.WaitFor((fun line -> line.Contains "still waiting for a request to complete"), 5000),
            "the log does not say what was left:\n" + log.Text
        ))

[<Fact>]
let ``requests waiting behind the one in flight are not started once the server stops`` () =
    within 30.0 (fun scope ->
        let name, server, handler, _ = startTestServer scope

        handler.Respond <-
            fun _ _ request ->
                match request with
                | ShutdownPrepare -> after 500 (Response.ok "was running")
                | _ -> Task.FromResult(Response.ok "fast")

        let client = connectRaw scope name
        client.Write(numbered 1 ShutdownPrepare + "\n" + numbered 2 ShutdownConfirm + "\n" + numbered 3 IcsOn + "\n")
        Assert.True(handler.WaitStarted(1, ShutdownPrepare, 5000), "the request did not reach the handler")
        Assert.True(server.Stop(seconds 10.0), "the server did not see every session end")
        // The one that was running is answered; the others never reach the handler.
        let reply = client.ExpectReply 5000
        Assert.Equal(Some 1, reply.Id)
        Assert.Equal("was running", reply.Message)
        Assert.True(client.ExpectEnd 5000, "the connection stayed open")

        Assert.Equal<HandlerEvent list>(
            [ Started(1, ShutdownPrepare); Finished(1, ShutdownPrepare); Closed 1 ],
            handler.Events
        ))

[<Fact>]
let ``stop does not wait for a client that does not read its answer`` () =
    within 30.0 (fun scope ->
        let name, server, handler, _ = startTestServer scope
        // Far more than the pipe holds: the answer waits for a client that never takes it.
        handler.Respond <- fun _ _ _ -> Task.FromResult(Response.ok (String('x', 60000)))
        let deaf = connectRaw scope name
        deaf.Write(numbered 1 ShutdownPrepare + "\n" + numbered 2 ShutdownConfirm + "\n")
        Assert.True(handler.WaitFinished(1, ShutdownPrepare, 5000), "the request did not complete")
        Thread.Sleep 200
        Assert.Equal(1, server.SessionCount)

        let clock = Stopwatch.StartNew()
        // Ten seconds would be given to a request in flight; none is.
        let clean = server.Stop(seconds 10.0)
        let elapsed = clock.ElapsedMilliseconds
        Assert.True(clean, "the server did not see every session end")
        Assert.True(elapsed < 4000L, sprintf "stopping took %d ms" elapsed)
        Assert.False(Native.pipeExists name)

        // The request that had completed is all the handler saw, and it heard of the end once.
        Assert.Equal<HandlerEvent list>(
            [ Started(1, ShutdownPrepare); Finished(1, ShutdownPrepare); Closed 1 ],
            handler.Events
        ))

[<Fact>]
let ``stop and dispose can be repeated, and a stopped server does not start again`` () =
    within 30.0 (fun scope ->
        let name, server, handler, _ = startTestServer scope
        let session = openSession scope name
        Assert.True((send session Status).Ok)
        Assert.True(server.Stop(seconds 5.0))
        Assert.True(server.Stop(seconds 5.0))
        server.Stop()
        (server :> IDisposable).Dispose()
        (server :> IDisposable).Dispose()
        Thread.Sleep 100
        // Told once, however often the server is stopped.
        Assert.Equal<int list>([ 1 ], handler.ClosedSessions)

        match server.Start() with
        | Ok() -> failwith "a stopped server started again"
        | Error message -> Assert.Contains("stopped", message)

        Assert.False(Native.pipeExists name))

[<Fact>]
let ``a server that was never started stops without a word, and one that is running does not start twice`` () =
    within 30.0 (fun scope ->
        let name = newPipeName ()
        let handler = FakeHandler()
        let log = LogCapture()
        let idle = new PipeServer(testOptions name, handler, log.Write)
        Assert.True(idle.Stop(seconds 1.0))
        (idle :> IDisposable).Dispose()
        Assert.Empty(log.Lines)
        Assert.Empty(handler.Events)
        Assert.False(Native.pipeExists name)

        let _, running, _, _ = startTestServer scope

        match running.Start() with
        | Ok() -> failwith "a running server started a second time"
        | Error message -> Assert.Contains("already started", message))

[<Fact>]
let ``servers started and stopped one after the other leave nothing behind`` () =
    within 90.0 (fun scope ->
        let threads () : int =
            use current = Process.GetCurrentProcess()
            current.Threads.Count

        let round (number: int) : unit =
            let name, server, handler, _ = startTestServer scope
            let session = openSession scope name
            Assert.True((send session Status).Ok)
            let silent = connectRaw scope name
            Assert.True(eventually 5000 (fun () -> server.SessionCount = 2))
            Assert.True(server.Stop(seconds 5.0), sprintf "round %d: the server did not stop cleanly" number)
            Assert.Equal<int list>([ 1; 2 ], List.sort handler.ClosedSessions)
            Assert.False(Native.pipeExists name, sprintf "round %d: the pipe is still there" number)
            Assert.True(silent.ExpectEnd 5000)

        // Once the thread pool has the threads this work needs...
        for number in 1..10 do
            round number

        let warm = threads ()

        for number in 11..50 do
            round number

        // ...forty more servers add none: the server has no thread of its own to leave behind.
        let after = threads ()
        Assert.True(after < warm + 20, sprintf "threads went from %d to %d over forty servers" warm after))

[<Fact>]
let ``a connection that arrives while the server stops is not served`` () =
    within 60.0 (fun scope ->
        // Clients keep connecting while the server is stopped under them: each one gets an
        // answer, a refusal or no service, never a hang; and every session that began also ended.
        for _ in 1..10 do
            let name, server, handler, _ = startTestServer scope
            let stop = new ManualResetEventSlim(false)
            let outcomes = Collections.Concurrent.ConcurrentQueue<Result<Response, PipeClientError>>()

            let clients =
                [ for index in 1..4 ->
                      startThread (sprintf "client %d" index) (fun () ->
                          while not stop.IsSet do
                              outcomes.Enqueue(PipeClient.request name (seconds 5.0) Status)) ]

            Assert.True(eventually 5000 (fun () -> outcomes.Count >= 8), "the clients got no answers")
            Assert.True(server.Stop(seconds 5.0), "the server did not see every session end")
            let closedAtReturn = handler.ClosedSessions |> List.sort
            stop.Set()

            for client in clients do
                Assert.True(client.Join 20000, "a client hung on a server that was stopping")

            let started = handler.Requests |> List.map fst |> List.sort
            // Every session that got a request to the handler was reported closed, once.
            Assert.Equal<int list>(started, closedAtReturn |> List.filter (fun session -> List.contains session started))
            Assert.Equal<int list>(List.distinct closedAtReturn, closedAtReturn)
            Thread.Sleep 50
            Assert.Equal<int list>(closedAtReturn, handler.ClosedSessions |> List.sort)

            for outcome in outcomes do
                match outcome with
                | Ok response when response.Ok -> ()
                | Ok response when response.Code = ResponseCode.Internal -> Assert.Contains("stopping", response.Message)
                | Error PipeClientError.NotRunning
                | Error PipeClientError.Disconnected -> ()
                | other -> failwithf "a client saw %A" other)
