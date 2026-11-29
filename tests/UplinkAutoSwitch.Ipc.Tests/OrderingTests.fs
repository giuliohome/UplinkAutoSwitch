/// One request at a time on a connection, and connections that do not wait for each other.
module UplinkAutoSwitch.Ipc.Tests.OrderingTests

open System
open System.Collections.Concurrent
open System.Diagnostics
open System.Threading
open System.Threading.Tasks
open Xunit
open UplinkAutoSwitch
open UplinkAutoSwitch.Ipc
open UplinkAutoSwitch.Ipc.Tests.Support

[<Fact>]
let ``requests of one connection are handled one at a time, in the order they were sent`` () =
    within 30.0 (fun scope ->
        let name, _, handler, _ = startTestServer scope

        // The earlier the request, the longer it takes: handled together, they would be answered
        // in the opposite order.
        handler.Respond <-
            fun _ _ request ->
                match request with
                | ShutdownPrepare -> after 400 (Response.ok "one")
                | ShutdownConfirm -> after 150 (Response.ok "two")
                | _ -> Task.FromResult(Response.ok "three")

        let client = connectRaw scope name
        client.Write(numbered 1 ShutdownPrepare + "\n" + numbered 2 ShutdownConfirm + "\n" + numbered 3 Status + "\n")
        let replies = [ for _ in 1..3 -> client.ExpectReply 10000 ]
        Assert.Equal<int option list>([ Some 1; Some 2; Some 3 ], replies |> List.map (fun reply -> reply.Id))
        Assert.Equal<string list>([ "one"; "two"; "three" ], replies |> List.map (fun reply -> reply.Message))

        Assert.Equal<HandlerEvent list>(
            [ Started(1, ShutdownPrepare)
              Finished(1, ShutdownPrepare)
              Started(1, ShutdownConfirm)
              Finished(1, ShutdownConfirm)
              Started(1, Status)
              Finished(1, Status) ],
            handler.Events
        ))

[<Fact>]
let ``another connection is served while a slow request keeps the first one waiting`` () =
    within 30.0 (fun scope ->
        let name, _, handler, _ = startTestServer scope
        let latch = newLatch scope

        handler.Respond <-
            fun _ _ request ->
                match request with
                | ShutdownPrepare -> latch.Task
                | _ -> Task.FromResult(Response.ok "fast")

        let slow = openSession scope name
        let slowAnswer: Result<Response, PipeClientError> option ref = ref None

        let waiting =
            startThread "slow client" (fun () -> slowAnswer.Value <- Some(slow.Send(ShutdownPrepare, seconds 20.0)))

        Assert.True(handler.WaitStarted(1, ShutdownPrepare, 5000), "the slow request did not reach the handler")

        // Meanwhile: a one-shot client, and a session with several requests.
        let clock = Stopwatch.StartNew()
        Assert.Equal("fast", (requestOnce name Status).Message)
        let other = openSession scope name
        Assert.Equal("fast", (send other Status).Message)
        Assert.Equal("fast", (send other Pause).Message)
        Assert.True(clock.ElapsedMilliseconds < 5000L, sprintf "the other connections took %d ms" clock.ElapsedMilliseconds)
        Assert.True(slowAnswer.Value.IsNone, "the slow request was answered before it completed")

        latch.Release(Response.ok "slow, done")
        Assert.True(waiting.Join 10000, "the slow client got no answer")
        Assert.Equal("slow, done", (expectAnswer slowAnswer.Value.Value).Message)

        Assert.Equal<(int * Request) list>(
            [ 1, ShutdownPrepare; 2, Status; 3, Status; 3, Pause ],
            handler.Requests
        ))

[<Fact>]
let ``a handler that blocks its caller holds up its own connection only`` () =
    within 30.0 (fun scope ->
        let name, _, handler, _ = startTestServer scope
        let gate = new ManualResetEventSlim(false)
        scope.Defer(fun () -> gate.Set())

        handler.Respond <-
            fun _ _ request ->
                match request with
                | ShutdownPrepare ->
                    // Not a pending task: the calling thread itself is kept.
                    gate.Wait()
                    Task.FromResult(Response.ok "unblocked")
                | _ -> Task.FromResult(Response.ok "fast")

        let blocked = openSession scope name
        let blockedAnswer: Result<Response, PipeClientError> option ref = ref None

        let waiting =
            startThread "blocked client" (fun () ->
                blockedAnswer.Value <- Some(blocked.Send(ShutdownPrepare, seconds 20.0)))

        Assert.True(handler.WaitStarted(1, ShutdownPrepare, 5000), "the request did not reach the handler")

        for _ in 1..3 do
            Assert.Equal("fast", (requestOnce name Status).Message)

        Assert.True(blockedAnswer.Value.IsNone)
        gate.Set()
        Assert.True(waiting.Join 10000, "the blocked client got no answer")
        Assert.Equal("unblocked", (expectAnswer blockedAnswer.Value.Value).Message))

[<Fact>]
let ``several slow requests on different connections run side by side`` () =
    within 30.0 (fun scope ->
        let name, _, handler, _ = startTestServer scope
        handler.Respond <- fun _ _ _ -> after 600 (Response.ok "slow")
        let clock = Stopwatch.StartNew()
        let answers = ConcurrentQueue<Result<Response, PipeClientError>>()

        let clients =
            [ for index in 1..6 ->
                  startThread (sprintf "client %d" index) (fun () ->
                      answers.Enqueue(PipeClient.request name (seconds 20.0) ShutdownPrepare)) ]

        for client in clients do
            Assert.True(client.Join 20000, "a client got no answer")

        Assert.Equal(6, answers.Count)

        for answer in answers do
            Assert.Equal("slow", (expectAnswer answer).Message)

        // One after the other they would take 3.6 s.
        Assert.True(clock.ElapsedMilliseconds < 3000L, sprintf "six requests of 0.6 s took %d ms" clock.ElapsedMilliseconds))

[<Fact>]
let ``twenty-four clients at the same time all get their own answer`` () =
    within 60.0 (fun scope ->
        let name = newPipeName ()
        let handler = FakeHandler()
        // More than the default sixteen connections at once.
        let server, _ = startServer scope { testOptions name with MaxConnections = 64 } handler

        handler.Respond <-
            fun _ session request ->
                // Long enough for the connections to overlap; the answer names the session.
                after 100 (Response.ok (sprintf "%s for session %d" (Protocol.commandName request) session))

        let clients = 24
        let start = new ManualResetEventSlim(false)
        let answers = ConcurrentQueue<int * Result<Response, PipeClientError>>()

        let threads =
            [ for index in 1..clients ->
                  startThread (sprintf "client %d" index) (fun () ->
                      start.Wait()
                      let request = everyRequest.[index % everyRequest.Length]
                      answers.Enqueue((index, PipeClient.request name (seconds 30.0) request))) ]

        start.Set()

        for thread in threads do
            Assert.True(thread.Join 30000, "a client got no answer")

        Assert.Equal(clients, answers.Count)

        let messages =
            [ for index, answer in answers do
                  let response = expectAnswer answer
                  Assert.True(response.Ok)
                  let command = Protocol.commandName everyRequest.[index % everyRequest.Length]
                  Assert.StartsWith(command + " for session ", response.Message)
                  yield response.Message ]

        // Every client had a session of its own.
        let sessions = handler.Requests |> List.map fst
        Assert.Equal(clients, sessions.Length)
        Assert.Equal<int list>([ 1..clients ], List.sort sessions)
        Assert.Equal(clients, messages |> List.distinct |> List.length)
        Assert.True(handler.WaitClosedCount(clients, 10000), "not every session was reported closed")
        stopAndExpectClosedOnce server handler [ 1..clients ])

[<Fact>]
let ``sessions that keep their connections open do not get in each other's way`` () =
    within 60.0 (fun scope ->
        let name, server, handler, _ = startTestServer scope
        handler.Respond <- fun _ session _ -> Task.FromResult(Response.ok (string session))
        let failures = ConcurrentQueue<string>()

        let threads =
            [ for index in 1..8 ->
                  startThread (sprintf "session %d" index) (fun () ->
                      try
                          match PipeClient.openSession name (seconds 20.0) with
                          | Error error -> failures.Enqueue(sprintf "open: %A" error)
                          | Ok session ->
                              use opened = session
                              let mutable mine = ""

                              for round in 1..25 do
                                  match opened.Send(Status, seconds 20.0) with
                                  | Ok response when mine = "" -> mine <- response.Message
                                  | Ok response when response.Message = mine -> ()
                                  | other -> failures.Enqueue(sprintf "round %d: %A instead of session %s" round other mine)
                      with ex ->
                          failures.Enqueue(ex.ToString())) ]

        for thread in threads do
            Assert.True(thread.Join 30000, "a session did not finish")

        Assert.Empty(failures)
        Assert.Equal(8 * 25, handler.Requests.Length)
        Assert.True(handler.WaitClosedCount(8, 10000), "not every session was reported closed")
        stopAndExpectClosedOnce server handler [ 1..8 ])

/// An answer far larger than what the pipe holds for a client that is not reading.
let private bulky: string = String('x', 60000)

[<Fact>]
let ``a client that does not read its answers holds up only itself, and gets them all when it reads`` () =
    within 30.0 (fun scope ->
        let name, server, handler, _ = startTestServer scope

        handler.Respond <-
            fun _ _ request ->
                match request with
                | ShutdownPrepare -> Task.FromResult(Response.ok bulky)
                | other -> Task.FromResult(Response.ok ("answer to " + Protocol.commandName other))

        let deaf = connectRaw scope name
        deaf.Write(numbered 1 ShutdownPrepare + "\n" + numbered 2 Status + "\n")
        Assert.True(handler.WaitFinished(1, ShutdownPrepare, 5000), "the request did not complete")
        // The answer does not fit the pipe and nobody takes it: the next request of this
        // connection waits behind it...
        Thread.Sleep 300
        Assert.Equal<(int * Request) list>([ 1, ShutdownPrepare ], handler.Requests)
        // ...while everybody else is served as usual.
        let clock = Stopwatch.StartNew()
        Assert.Equal("answer to status", (requestOnce name Status).Message)
        let other = openSession scope name
        Assert.Equal("answer to pause", (send other Pause).Message)
        Assert.True(clock.ElapsedMilliseconds < 5000L, sprintf "the other connections took %d ms" clock.ElapsedMilliseconds)
        Assert.Equal(2, server.SessionCount)

        // Once the client reads, everything comes, whole and in order.
        let first = deaf.ExpectReply 10000
        Assert.Equal(Some 1, first.Id)
        Assert.Equal(bulky, first.Message)
        let second = deaf.ExpectReply 10000
        Assert.Equal(Some 2, second.Id)
        Assert.Equal("answer to status", second.Message)
        Assert.Empty(handler.ClosedSessions |> List.filter (fun session -> session = 1)))

[<Fact>]
let ``a client that leaves without reading its answers ends its session, once`` () =
    within 30.0 (fun scope ->
        let name, server, handler, _ = startTestServer scope
        handler.Respond <- fun _ _ _ -> Task.FromResult(Response.ok bulky)
        let deaf = connectRaw scope name
        deaf.WriteLine(numbered 1 ShutdownPrepare)
        Assert.True(handler.WaitFinished(1, ShutdownPrepare, 5000), "the request did not complete")
        Thread.Sleep 200
        Assert.Empty(handler.ClosedSessions)
        (deaf :> IDisposable).Dispose()
        Assert.True(handler.WaitClosed(1, 5000), "the end of the session was not reported")
        stopAndExpectClosedOnce server handler [ 1 ]

        Assert.Equal<HandlerEvent list>(
            [ Started(1, ShutdownPrepare); Finished(1, ShutdownPrepare); Closed 1 ],
            handler.Events
        ))
