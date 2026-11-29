/// A handler that fails: the client gets an internal error, and its session goes on.
module UplinkAutoSwitch.Ipc.Tests.HandlerFailureTests

open System
open System.Threading
open System.Threading.Tasks
open Xunit
open UplinkAutoSwitch
open UplinkAutoSwitch.Ipc
open UplinkAutoSwitch.Ipc.Tests.Support

/// Ways a handler can fail on ics-on; every other request is answered.
let private failures: (string * (unit -> Task<Response>) * string) list =
    [ "throws before returning a task", (fun () -> raise (InvalidOperationException "COM exploded")), "COM exploded"

      "returns a task that has failed",
      (fun () -> Task.FromException<Response>(InvalidOperationException "the engine has stopped")),
      "the engine has stopped"

      "returns a task that fails later",
      (fun () ->
          task {
              do! Task.Delay 150
              return raise (TimeoutException "the engine did not answer")
          }),
      "the engine did not answer"

      "returns a cancelled task", (fun () -> Task.FromCanceled<Response>(CancellationToken true)), ""
      "returns no task", (fun () -> null), "returned nothing"
      "returns a task without an answer", (fun () -> Task.FromResult(Unchecked.defaultof<Response>)), "returned nothing" ]

[<Fact>]
let ``a handler that fails gives an internal error with the number of the request, and the session goes on`` () =
    within 60.0 (fun scope ->
        for label, fail, expectedText in failures do
            let name, server, handler, log = startTestServer scope

            handler.Respond <-
                fun _ _ request ->
                    match request with
                    | IcsOn -> fail ()
                    | other -> Task.FromResult(Response.ok ("answer to " + Protocol.commandName other))

            let client = connectRaw scope name
            client.WriteLine(numbered 1 Status)
            Assert.True((client.ExpectReply 5000).Ok, label)

            client.WriteLine(numbered 2 IcsOn)
            let failed = client.ExpectReply 5000
            Assert.False(failed.Ok, sprintf "%s: %s" label failed.Raw)
            Assert.Equal(ResponseCode.Internal, failed.Code)
            Assert.Equal(Some 2, failed.Id)
            Assert.Contains(expectedText, failed.Message)

            // The same connection is served as before, and so is everybody else.
            client.WriteLine(numbered 3 ShutdownPrepare)
            let next = client.ExpectReply 5000
            Assert.True(next.Ok, sprintf "%s: %s" label next.Raw)
            Assert.Equal(Some 3, next.Id)
            Assert.Equal("answer to shutdown-prepare", next.Message)
            Assert.True((requestOnce name Status).Ok, label)

            // Twice in a row is no different.
            client.WriteLine(numbered 4 IcsOn)
            Assert.Equal(ResponseCode.Internal, (client.ExpectReply 5000).Code)
            client.WriteLine(numbered 5 Status)
            Assert.True((client.ExpectReply 5000).Ok, label)

            Assert.Equal(1, server.SessionCount)
            Assert.DoesNotContain(1, handler.ClosedSessions)

            Assert.Equal<(int * Request) list>(
                [ 1, Status; 1, IcsOn; 1, ShutdownPrepare; 2, Status; 1, IcsOn; 1, Status ],
                handler.Requests
            )

            // The end of the session is still reported once, as for any other.
            (client :> IDisposable).Dispose()
            Assert.True(handler.WaitClosed(1, 5000), label + ": the end of the session was not reported")
            stopAndExpectClosedOnce server handler [ 1; 2 ]

            if expectedText <> "returned nothing" then
                // What went wrong is in the log, with the command and the session.
                let logged =
                    log.Lines
                    |> List.exists (fun line -> line.Contains "ERROR" && line.Contains "session 1" && line.Contains "'ics-on' failed")

                Assert.True(logged, sprintf "%s: the failure is not in the log:\n%s" label log.Text))

[<Fact>]
let ``the client of the command line sees a failed handler as an answer, not as a broken connection`` () =
    within 30.0 (fun scope ->
        let name, _, handler, _ = startTestServer scope
        handler.Respond <- fun _ _ _ -> failwith "nothing works"
        let session = openSession scope name

        for _ in 1..3 do
            let answer = send session IcsOff
            Assert.False(answer.Ok)
            Assert.Equal(ResponseCode.Internal, answer.Code)
            Assert.Contains("nothing works", answer.Message)
            Assert.Equal(None, answer.Ics)
            Assert.Empty(answer.Changed)
            Assert.Equal(None, answer.Status)

        Assert.Equal(3, handler.Requests.Length)
        Assert.Empty(handler.ClosedSessions))

[<Fact>]
let ``a handler that fails for one connection does not disturb a slow request on another`` () =
    within 30.0 (fun scope ->
        let name, _, handler, _ = startTestServer scope
        let latch = newLatch scope

        handler.Respond <-
            fun _ _ request ->
                match request with
                | ShutdownPrepare -> latch.Task
                | _ -> failwith "broken"

        let slow = openSession scope name
        let slowAnswer: Result<Response, PipeClientError> option ref = ref None

        let waiting =
            startThread "slow client" (fun () -> slowAnswer.Value <- Some(slow.Send(ShutdownPrepare, seconds 20.0)))

        Assert.True(handler.WaitStarted(1, ShutdownPrepare, 5000), "the slow request did not reach the handler")

        for _ in 1..5 do
            Assert.Equal(ResponseCode.Internal, (requestOnce name Status).Code)

        Assert.True(slowAnswer.Value.IsNone)
        latch.Release(Response.ok "unharmed")
        Assert.True(waiting.Join 10000, "the slow client got no answer")
        Assert.Equal("unharmed", (expectAnswer slowAnswer.Value.Value).Message))

[<Fact>]
let ``a log function that fails does not disturb the server`` () =
    within 30.0 (fun scope ->
        let name = newPipeName ()
        let handler = FakeHandler()
        let server = new PipeServer(testOptions name, handler, (fun _ -> failwith "the log is broken"))
        scope.Defer(fun () -> server.Stop())
        Assert.Equal<Result<unit, string>>(Ok(), server.Start())
        handler.Respond <- fun _ _ _ -> failwith "and so is the handler"
        Assert.Equal(ResponseCode.Internal, (requestOnce name Status).Code)
        let client = connectRaw scope name
        client.WriteLine "not a request"
        Assert.Equal(ResponseCode.BadRequest, (client.ExpectReply 5000).Code)
        Assert.True(server.Stop(seconds 5.0), "the server did not stop cleanly"))
