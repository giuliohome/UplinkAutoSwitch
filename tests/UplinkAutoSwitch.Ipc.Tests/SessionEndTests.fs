/// When, and how often, the handler hears that a session is over.
module UplinkAutoSwitch.Ipc.Tests.SessionEndTests

open System
open System.Diagnostics
open System.Threading
open System.Threading.Tasks
open Xunit
open UplinkAutoSwitch
open UplinkAutoSwitch.Ipc
open UplinkAutoSwitch.Ipc.Tests.Support

let private close (item: IDisposable) : unit = item.Dispose()

[<Fact>]
let ``the handler hears exactly once of a session whose client closed after its answers`` () =
    within 30.0 (fun scope ->
        let name, server, handler, _ = startTestServer scope
        let session = openSession scope name
        send session Status |> ignore
        send session ShutdownPrepare |> ignore
        Assert.Empty(handler.ClosedSessions)
        close session
        Assert.True(handler.WaitClosed(1, 5000), "the end of the session was not reported")
        stopAndExpectClosedOnce server handler [ 1 ]

        Assert.Equal<HandlerEvent list>(
            [ Started(1, Status)
              Finished(1, Status)
              Started(1, ShutdownPrepare)
              Finished(1, ShutdownPrepare)
              Closed 1 ],
            handler.Events
        ))

[<Fact>]
let ``the end of a session is reported within moments of the client closing`` () =
    within 30.0 (fun scope ->
        let name, _, handler, _ = startTestServer scope
        let session = openSession scope name
        send session ShutdownPrepare |> ignore
        // Idle for a while, as at the last question of the shutdown script: the session is still there.
        Thread.Sleep 500
        Assert.Empty(handler.ClosedSessions)
        let clock = Stopwatch.StartNew()
        close session
        Assert.True(handler.WaitClosed(1, 5000), "the end of the session was not reported")
        // Measured in milliseconds; the limit only keeps a busy computer from failing the test.
        Assert.True(clock.ElapsedMilliseconds < 2000L, sprintf "reported after %d ms" clock.ElapsedMilliseconds))

[<Fact>]
let ``a connection that never sent anything is a session too and ends exactly once`` () =
    within 30.0 (fun scope ->
        let name, server, handler, _ = startTestServer scope
        let client = connectRaw scope name
        Assert.True(eventually 5000 (fun () -> server.SessionCount = 1), "the connection was not admitted")
        close client
        Assert.True(handler.WaitClosed(1, 5000), "the end of the session was not reported")
        Assert.True(eventually 5000 (fun () -> server.SessionCount = 0))
        stopAndExpectClosedOnce server handler [ 1 ]
        Assert.Equal<HandlerEvent list>([ Closed 1 ], handler.Events))

[<Fact>]
let ``a client that sends a request and leaves at once ends its session once, after the request if it was started`` () =
    within 60.0 (fun scope ->
        let name, server, handler, log = startTestServer scope
        let rounds = 40

        for round in 1..rounds do
            let client = connectRaw scope name
            client.WriteLine(numbered 1 ShutdownPrepare)
            close client
            // No session outlives its client by more than moments.
            Assert.True(
                eventually 5000 (fun () -> server.SessionCount = 0),
                sprintf "round %d: a session is still open. Log:\n%s" round log.Text
            )

        Assert.True(server.Stop(seconds 10.0), "the server did not see every session end")
        let closed = handler.ClosedSessions
        let sessions = closed.Length
        // Numbered in the order they came, without gaps, each ended once. A client that is gone
        // before the server has taken up its connection need not become a session at all.
        Assert.Equal<int list>([ 1..sessions ], List.sort closed)
        Assert.True(sessions >= 1 && sessions <= rounds, sprintf "%d sessions for %d connections" sessions rounds)
        // A client that left is not a client that hid who it was.
        Assert.DoesNotContain("cannot be identified", log.Text)

        // The server sees the client leave either before it starts the request, which is then
        // dropped, or after: then the end of the session waits for the request.
        for session in 1..sessions do
            let own =
                handler.Events
                |> List.filter (fun item ->
                    match item with
                    | Started(number, _)
                    | Finished(number, _)
                    | Closed number -> number = session)

            let started = [ Started(session, ShutdownPrepare); Finished(session, ShutdownPrepare); Closed session ]
            Assert.True((own = started || own = [ Closed session ]), sprintf "session %d: %A" session own))

[<Fact>]
let ``a client that leaves without reading the answer of a request in flight has it completed before its session ends`` () =
    within 30.0 (fun scope ->
        let name, server, handler, _ = startTestServer scope
        handler.Respond <- fun _ _ _ -> after 300 (Response.ok "nobody listening")
        let client = connectRaw scope name
        client.WriteLine(numbered 1 ShutdownPrepare)
        Assert.True(handler.WaitStarted(1, ShutdownPrepare, 5000), "the request did not reach the handler")
        close client
        Assert.True(handler.WaitClosed(1, 5000), "the end of the session was not reported")
        stopAndExpectClosedOnce server handler [ 1 ]

        Assert.Equal<HandlerEvent list>(
            [ Started(1, ShutdownPrepare); Finished(1, ShutdownPrepare); Closed 1 ],
            handler.Events
        ))

[<Fact>]
let ``a client that leaves in the middle of a line ends its session without a request`` () =
    within 30.0 (fun scope ->
        let name, server, handler, _ = startTestServer scope
        let client = connectRaw scope name
        client.WriteLine(numbered 1 Status)
        Assert.True((client.ExpectReply 5000).Ok)
        client.Write "{\"v\":1,\"id\":2,\"cmd\":\"shutdown-pre"
        close client
        Assert.True(handler.WaitClosed(1, 5000), "the end of the session was not reported")
        stopAndExpectClosedOnce server handler [ 1 ]
        Assert.Equal<HandlerEvent list>([ Started(1, Status); Finished(1, Status); Closed 1 ], handler.Events))

[<Fact>]
let ``the end of a session is reported only after the request its client abandoned has completed`` () =
    within 30.0 (fun scope ->
        let name, server, handler, log = startTestServer scope
        let latch = newLatch scope

        handler.Respond <-
            fun _ _ request ->
                match request with
                | ShutdownPrepare -> latch.Task
                | _ -> Task.FromResult(Response.ok "fast")

        let client = connectRaw scope name
        client.WriteLine(numbered 1 ShutdownPrepare)
        Assert.True(handler.WaitStarted(1, ShutdownPrepare, 5000), "the request did not reach the handler")
        let clock = Stopwatch.StartNew()
        close client

        // The server sees at once that the client is gone, while the request is still running...
        let noticed =
            log.WaitFor((fun line -> line.Contains "the client left while 'shutdown-prepare' was still running"), 5000)

        Assert.True(noticed, "the server did not notice the client leaving. Log:\n" + log.Text)
        Assert.True(clock.ElapsedMilliseconds < 2000L, sprintf "noticed after %d ms" clock.ElapsedMilliseconds)

        // ...but a change in flight cannot be taken back: the session lasts as long as the request.
        Thread.Sleep 400
        Assert.Empty(handler.ClosedSessions)
        Assert.Equal(1, server.SessionCount)

        latch.Release(Response.ok "done, nobody listening")
        Assert.True(handler.WaitClosed(1, 5000), "the end of the session was not reported")
        stopAndExpectClosedOnce server handler [ 1 ]

        Assert.Equal<HandlerEvent list>(
            [ Started(1, ShutdownPrepare); Finished(1, ShutdownPrepare); Closed 1 ],
            handler.Events
        ))

[<Fact>]
let ``requests received in full before their client left are handled, in order, before the session ends`` () =
    within 30.0 (fun scope ->
        let name, server, handler, log = startTestServer scope
        let latch = newLatch scope

        handler.Respond <-
            fun _ _ request ->
                match request with
                | ShutdownConfirm -> latch.Task
                | _ -> Task.FromResult(Response.ok "fast")

        // What a script does that gave up on a slow confirmation: it says so and goes.
        let client = connectRaw scope name
        client.WriteLine(numbered 1 ShutdownPrepare)
        Assert.True((client.ExpectReply 5000).Ok)
        client.WriteLine(numbered 2 ShutdownConfirm)
        Assert.True(handler.WaitStarted(1, ShutdownConfirm, 5000), "the request did not reach the handler")
        client.Write(numbered 3 (ShutdownCancel false) + "\n" + numbered 4 Status + "\n")
        close client

        let noticed =
            log.WaitFor((fun line -> line.Contains "the client left while 'shutdown-confirm' was still running"), 5000)

        Assert.True(noticed, "the server did not notice the client leaving. Log:\n" + log.Text)
        Thread.Sleep 200

        Assert.Equal<HandlerEvent list>(
            [ Started(1, ShutdownPrepare); Finished(1, ShutdownPrepare); Started(1, ShutdownConfirm) ],
            handler.Events
        )

        latch.Release(Response.ok "confirmed, too late")
        Assert.True(handler.WaitClosed(1, 5000), "the end of the session was not reported")
        stopAndExpectClosedOnce server handler [ 1 ]

        // The cancellation the client left behind is not lost: it follows the request that was
        // running, and only then does the handler hear that the session is over.
        Assert.Equal<HandlerEvent list>(
            [ Started(1, ShutdownPrepare)
              Finished(1, ShutdownPrepare)
              Started(1, ShutdownConfirm)
              Finished(1, ShutdownConfirm)
              Started(1, ShutdownCancel false)
              Finished(1, ShutdownCancel false)
              Started(1, Status)
              Finished(1, Status)
              Closed 1 ],
            handler.Events
        ))

[<Fact>]
let ``the server knows whether the client of a session is still there, also while its request runs`` () =
    within 30.0 (fun scope ->
        let name, server, handler, _ = startTestServer scope
        let latch = newLatch scope

        handler.Respond <-
            fun _ _ request ->
                match request with
                | ShutdownConfirm -> latch.Task
                | _ -> Task.FromResult(Response.ok "fast")

        Assert.False(server.IsClientConnected 1, "a session that does not exist yet")
        let staying = openSession scope name
        Assert.True((send staying Status).Ok)
        let leaving = connectRaw scope name
        leaving.WriteLine(numbered 1 ShutdownConfirm)
        Assert.True(handler.WaitStarted(2, ShutdownConfirm, 5000), "the request did not reach the handler")
        Assert.True(server.IsClientConnected 1)
        Assert.True(server.IsClientConnected 2)
        Assert.False(server.IsClientConnected 3)

        let clock = Stopwatch.StartNew()
        close leaving
        // The request is still running, the session is still there, but its client is not.
        Assert.True(eventually 5000 (fun () -> not (server.IsClientConnected 2)), "the server went on believing the client was there")
        Assert.True(clock.ElapsedMilliseconds < 2000L, sprintf "noticed after %d ms" clock.ElapsedMilliseconds)
        Assert.Equal(2, server.SessionCount)
        Assert.Empty(handler.ClosedSessions)
        Assert.True(server.IsClientConnected 1)

        latch.Release(Response.ok "done")
        Assert.True(handler.WaitClosed(2, 5000), "the end of the session was not reported")
        Assert.False(server.IsClientConnected 2)
        Assert.True(server.IsClientConnected 1)
        Assert.True(server.Stop(seconds 5.0))
        Assert.False(server.IsClientConnected 1))

[<Fact>]
let ``each session ends on its own, exactly once`` () =
    within 30.0 (fun scope ->
        let name, server, handler, _ = startTestServer scope
        let sessions = [ for _ in 1..4 -> openSession scope name ]

        for session in sessions do
            send session Status |> ignore

        close sessions.[1]
        Assert.True(handler.WaitClosed(2, 5000), "the end of session 2 was not reported")
        Thread.Sleep 200
        Assert.Equal<int list>([ 2 ], handler.ClosedSessions)
        // The others are unaffected.
        Assert.True((send sessions.[0] Status).Ok)
        Assert.True((send sessions.[3] Status).Ok)
        close sessions.[3]
        Assert.True(handler.WaitClosed(4, 5000), "the end of session 4 was not reported")
        close sessions.[0]
        Assert.True(handler.WaitClosed(1, 5000), "the end of session 1 was not reported")
        Assert.Equal<int list>([ 2; 4; 1 ], handler.ClosedSessions)
        Assert.True((send sessions.[2] Status).Ok)
        stopAndExpectClosedOnce server handler [ 1; 2; 3; 4 ])

[<Fact>]
let ``stopping the server ends every open session exactly once`` () =
    within 30.0 (fun scope ->
        let name, server, handler, _ = startTestServer scope
        let sessions = [ for _ in 1..5 -> openSession scope name ]

        for session in sessions do
            send session Status |> ignore

        // And one that has not said anything yet.
        let silent = connectRaw scope name
        Assert.True(eventually 5000 (fun () -> server.SessionCount = 6), "not every connection was admitted")
        Assert.Empty(handler.ClosedSessions)

        stopAndExpectClosedOnce server handler [ 1..6 ]
        Assert.Equal(0, server.SessionCount)

        for session in sessions do
            Assert.Equal<Result<Response, PipeClientError>>(
                Error PipeClientError.Disconnected,
                session.Send(Status, seconds 5.0)
            )

        Assert.True(silent.ExpectEnd 5000, "the silent connection was not closed"))

[<Fact>]
let ``a handler that fails when told of the end of a session does not disturb the server`` () =
    within 30.0 (fun scope ->
        let name, server, handler, log = startTestServer scope
        handler.OnClosed <- fun session -> failwithf "cannot take the end of session %d" session
        requestOnce name Status |> ignore
        Assert.True(handler.WaitClosed(1, 5000), "the end of the session was not reported")
        // The next connection is served as if nothing had happened.
        Assert.True((requestOnce name Status).Ok)
        Assert.True(handler.WaitClosed(2, 5000), "the end of the second session was not reported")

        let logged =
            log.WaitFor((fun line -> line.Contains "cannot take the end of session 1"), 5000)

        Assert.True(logged, "the failure was not logged. Log:\n" + log.Text)
        stopAndExpectClosedOnce server handler [ 1; 2 ])

/// What one client of the crowd below does with its connection.
type private Plan =
    { Requests: Request list
      /// Bytes of a request left unfinished after the complete ones; "" for none.
      Tail: string
      /// Answers the client reads before it closes.
      Reads: int
      /// How long it keeps the connection after writing, in milliseconds.
      LingerMs: int }

[<Fact>]
let ``whatever its client does, a session ends exactly once and nothing is handed over for it afterwards`` () =
    within 120.0 (fun scope ->
        let name = newPipeName ()
        let handler = FakeHandler()
        let server, log = startServer scope { testOptions name with MaxConnections = 64 } handler

        handler.Respond <-
            fun _ session request ->
                match request with
                | ShutdownPrepare -> after (1 + session % 25) (Response.ok "slow")
                | ShutdownConfirm -> Task.FromException<Response>(InvalidOperationException "broken")
                | IcsOn -> failwith "broken at once"
                | _ -> Task.FromResult(Response.ok "fast")

        // The same crowd on every run.
        let random = Random 20261129
        let kinds = [| Status; ShutdownPrepare; ShutdownConfirm; IcsOn; ShutdownCancel false; Pause |]

        let plans =
            [ for _ in 1..240 ->
                  let count = random.Next 5

                  { Requests = [ for _ in 1..count -> kinds.[random.Next kinds.Length] ]
                    Tail = (if random.Next 4 = 0 then "{\"v\":1,\"id\":99,\"cmd\":\"shutdown-pre" else "")
                    Reads = random.Next(count + 1)
                    LingerMs = (if random.Next 3 = 0 then random.Next 30 else 0) } ]

        let pending = System.Collections.Concurrent.ConcurrentQueue<Plan> plans
        let failures = System.Collections.Concurrent.ConcurrentQueue<string>()

        let work () =
            let mutable plan = Unchecked.defaultof<Plan>

            while pending.TryDequeue(&plan) do
                try
                    use client = new RawClient(name)

                    let text =
                        (plan.Requests |> List.mapi (fun index request -> numbered (index + 1) request + "\n") |> String.concat "")
                        + plan.Tail

                    if text <> "" then
                        client.Write text

                    for _ in 1 .. plan.Reads do
                        match client.Read 10000 with
                        | Text _ -> ()
                        | other -> failures.Enqueue(sprintf "expected an answer, got %A" other)

                    if plan.LingerMs > 0 then
                        Thread.Sleep plan.LingerMs
                with ex ->
                    failures.Enqueue(ex.ToString())

        let workers = [ for index in 1..8 -> startThread (sprintf "crowd %d" index) work ]

        for worker in workers do
            Assert.True(worker.Join 90000, "the crowd did not finish")

        Assert.Empty(failures)

        Assert.True(
            eventually 20000 (fun () -> server.SessionCount = 0),
            sprintf "%d session(s) never ended. Log:\n%s" server.SessionCount log.Text
        )

        Assert.True(server.Stop(seconds 10.0), "the server did not see every session end")
        let closed = handler.ClosedSessions
        let sessions = closed.Length
        // Numbered in the order they came, without gaps, and each ended once.
        Assert.Equal<int list>([ 1..sessions ], List.sort closed)
        // A connection closed before the server took it up need not become a session; one that
        // got an answer was one.
        let answered = plans |> List.filter (fun plan -> plan.Reads > 0) |> List.length
        Assert.True(sessions >= answered && sessions <= plans.Length, sprintf "%d sessions for %d connections" sessions plans.Length)
        let events = handler.Events

        for session in 1..sessions do
            let own =
                events
                |> List.filter (fun item ->
                    match item with
                    | Started(number, _)
                    | Finished(number, _)
                    | Closed number -> number = session)

            // The end comes last: no request is ever handed over for a session that is over.
            Assert.True((List.last own = Closed session), sprintf "session %d: %A" session own)

            // And before it one request at a time, each completed before the next began.
            let rec paired (rest: HandlerEvent list) : bool =
                match rest with
                | [ Closed _ ] -> true
                | Started(_, first) :: Finished(_, second) :: more when first = second -> paired more
                | _ -> false

            Assert.True(paired own, sprintf "session %d: %A" session own)

        // Nobody in the crowd hid who it was, and nothing went wrong inside the server.
        Assert.DoesNotContain("cannot be identified", log.Text)
        Assert.DoesNotContain("unexpected error", log.Text))
