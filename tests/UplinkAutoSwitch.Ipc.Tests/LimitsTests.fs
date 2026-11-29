/// The limits of DESIGN.md, section 7: line length, time for the first request, number of
/// connections, requests waiting on one connection.
module UplinkAutoSwitch.Ipc.Tests.LimitsTests

open System
open System.Diagnostics
open System.Threading
open System.Threading.Tasks
open Xunit
open UplinkAutoSwitch
open UplinkAutoSwitch.Ipc
open UplinkAutoSwitch.Ipc.Tests.Support

let private startWith (scope: Scope) (change: PipeServerOptions -> PipeServerOptions) =
    let name = newPipeName ()
    let handler = FakeHandler()
    let server, log = startServer scope (change (testOptions name)) handler
    name, server, handler, log

/// A status request padded with a field the server ignores to exactly this many characters.
let private requestOfLength (id: int) (length: int) : string =
    let head = sprintf "{\"v\":1,\"id\":%d,\"cmd\":\"status\",\"pad\":\"" id
    let tail = "\"}"
    head + String('x', length - head.Length - tail.Length) + tail

// ---- line length ---------------------------------------------------------------------------

[<Fact>]
let ``a line over the limit gets bad-request once and the connection is closed`` () =
    within 30.0 (fun scope ->
        let name, server, handler, _ = startWith scope (fun options -> { options with MaxLineChars = 256 })
        let client = connectRaw scope name
        client.WriteLine(numbered 1 Status)
        Assert.True((client.ExpectReply 5000).Ok)

        client.WriteLine(requestOfLength 2 257)
        let refusal = client.ExpectReply 5000
        Assert.False(refusal.Ok)
        Assert.Equal(ResponseCode.BadRequest, refusal.Code)
        // The line was never taken apart: the answer cannot carry its number.
        Assert.Equal(None, refusal.Id)
        Assert.Contains("256", refusal.Message)
        // Once, and then nothing but the end of the connection.
        Assert.True(client.ExpectEnd 5000, "the connection stayed open")

        Assert.True(handler.WaitClosed(1, 5000), "the end of the session was not reported")
        stopAndExpectClosedOnce server handler [ 1 ]
        Assert.Equal<Request list>([ Status ], handler.Requests |> List.map snd))

[<Fact>]
let ``a line of exactly the limit is a request like any other`` () =
    within 30.0 (fun scope ->
        let name, _, handler, _ = startWith scope (fun options -> { options with MaxLineChars = 256 })
        let client = connectRaw scope name
        let line = requestOfLength 1 256
        Assert.Equal(256, line.Length)
        client.WriteLine line
        let reply = client.ExpectReply 5000
        Assert.True(reply.Ok, reply.Raw)
        Assert.Equal(Some 1, reply.Id)
        // The line end is not part of the line, in either form.
        client.Write(requestOfLength 2 256 + "\r\n")
        Assert.True((client.ExpectReply 5000).Ok)
        Assert.Equal(2, handler.Requests.Length))

[<Fact>]
let ``a line that never ends is cut off at the limit`` () =
    within 30.0 (fun scope ->
        let name, server, handler, _ = startWith scope (fun options -> { options with MaxLineChars = 256 })
        let client = connectRaw scope name
        // No line end at all.
        client.Write(String('x', 1000))
        let refusal = client.ExpectReply 5000
        Assert.Equal(ResponseCode.BadRequest, refusal.Code)
        Assert.Equal(None, refusal.Id)
        Assert.True(client.ExpectEnd 5000, "the connection stayed open")
        Assert.True(handler.WaitClosed(1, 5000), "the end of the session was not reported")
        stopAndExpectClosedOnce server handler [ 1 ]
        Assert.Empty(handler.Requests))

[<Fact>]
let ``requests sent before a line over the limit are answered first`` () =
    within 30.0 (fun scope ->
        let name, _, handler, _ = startWith scope (fun options -> { options with MaxLineChars = 256 })
        let client = connectRaw scope name
        client.Write(numbered 1 ShutdownPrepare + "\n" + numbered 2 Status + "\n" + String('y', 400) + "\n" + numbered 4 Pause + "\n")
        Assert.Equal(Some 1, (client.ExpectReply 5000).Id)
        Assert.Equal(Some 2, (client.ExpectReply 5000).Id)
        let refusal = client.ExpectReply 5000
        Assert.Equal(ResponseCode.BadRequest, refusal.Code)
        Assert.Equal(None, refusal.Id)
        Assert.True(client.ExpectEnd 5000, "the connection stayed open")
        // What followed the long line was never read.
        Assert.Equal<Request list>([ ShutdownPrepare; Status ], handler.Requests |> List.map snd))

[<Fact>]
let ``by default a line may have 65536 characters and not one more`` () =
    within 60.0 (fun scope ->
        let name, _, handler, _ = startTestServer scope
        Assert.Equal(65536, PipeServerOptions.defaults.MaxLineChars)
        let client = connectRaw scope name
        client.WriteLine(requestOfLength 1 65536)
        let reply = client.ExpectReply 10000
        Assert.True(reply.Ok, reply.Raw)
        Assert.Equal(Some 1, reply.Id)
        client.WriteLine(requestOfLength 2 65537)
        let refusal = client.ExpectReply 10000
        Assert.Equal(ResponseCode.BadRequest, refusal.Code)
        Assert.Equal(None, refusal.Id)
        Assert.Contains("65536", refusal.Message)
        Assert.True(client.ExpectEnd 5000, "the connection stayed open")
        Assert.Equal(1, handler.Requests.Length))

// ---- time for the first request --------------------------------------------------------------

[<Fact>]
let ``a connection that sends nothing in the time allowed is closed`` () =
    within 30.0 (fun scope ->
        let name, server, handler, _ =
            startWith scope (fun options -> { options with FirstRequestTimeoutSeconds = 0.5 })

        let clock = Stopwatch.StartNew()
        let client = connectRaw scope name
        // Told why, without a number, and closed.
        let notice = client.ExpectReply 5000
        let waited = clock.ElapsedMilliseconds
        Assert.False(notice.Ok)
        Assert.Equal(None, notice.Id)
        Assert.Contains("no request", notice.Message)
        Assert.True(client.ExpectEnd 5000, "the connection stayed open")
        Assert.True(waited >= 400L, sprintf "closed after only %d ms" waited)
        Assert.True(waited < 4000L, sprintf "closed after %d ms" waited)
        Assert.True(handler.WaitClosed(1, 5000), "the end of the session was not reported")
        stopAndExpectClosedOnce server handler [ 1 ]
        Assert.Equal<HandlerEvent list>([ Closed 1 ], handler.Events))

[<Fact>]
let ``half a line is not a request: the connection is closed all the same`` () =
    within 30.0 (fun scope ->
        let name, server, handler, _ =
            startWith scope (fun options -> { options with FirstRequestTimeoutSeconds = 0.5 })

        let client = connectRaw scope name
        client.Write "{\"v\":1,\"id\":1,\"cmd\":\"status\"}"
        let notice = client.ExpectReply 5000
        Assert.False(notice.Ok)
        Assert.Equal(None, notice.Id)
        Assert.True(client.ExpectEnd 5000, "the connection stayed open")
        Assert.True(handler.WaitClosed(1, 5000), "the end of the session was not reported")
        stopAndExpectClosedOnce server handler [ 1 ]
        Assert.Empty(handler.Requests))

[<Fact>]
let ``after its first request a connection may stay silent as long as it likes`` () =
    within 30.0 (fun scope ->
        let name, server, handler, _ =
            startWith scope (fun options -> { options with FirstRequestTimeoutSeconds = 0.5 })

        let session = openSession scope name
        Assert.True((send session ShutdownPrepare).Ok)
        // Four times the limit, as at the last question of the shutdown script.
        Thread.Sleep 2000
        Assert.Empty(handler.ClosedSessions)
        Assert.Equal(1, server.SessionCount)
        Assert.True((send session ShutdownConfirm).Ok)
        Assert.Equal<(int * Request) list>([ 1, ShutdownPrepare; 1, ShutdownConfirm ], handler.Requests))

[<Fact>]
let ``a line that is not a request counts as the first one: the connection stays`` () =
    within 30.0 (fun scope ->
        let name, _, handler, _ =
            startWith scope (fun options -> { options with FirstRequestTimeoutSeconds = 0.5 })

        let client = connectRaw scope name
        client.WriteLine "not a request"
        Assert.Equal(ResponseCode.BadRequest, (client.ExpectReply 5000).Code)
        Thread.Sleep 1500
        client.WriteLine(numbered 2 Status)
        Assert.True((client.ExpectReply 5000).Ok)
        Assert.Empty(handler.ClosedSessions))

[<Fact>]
let ``the first request may take longer to answer than the time allowed to send it`` () =
    within 30.0 (fun scope ->
        let name, _, handler, _ =
            startWith scope (fun options -> { options with FirstRequestTimeoutSeconds = 0.5 })

        handler.Respond <- fun _ _ _ -> after 1500 (Response.ok "slow but fine")
        Assert.Equal("slow but fine", (requestOnce name ShutdownPrepare).Message))

// ---- number of connections -------------------------------------------------------------------

[<Fact>]
let ``a connection beyond the limit is told so and closed, and the others go on`` () =
    within 30.0 (fun scope ->
        let name, server, handler, _ = startWith scope (fun options -> { options with MaxConnections = 3 })
        let sessions = [ for _ in 1..3 -> openSession scope name ]

        for session in sessions do
            Assert.True((send session Status).Ok)

        // The fourth: one line, without a number, and the end.
        let extra = connectRaw scope name
        let refusal = extra.ExpectReply 5000
        Assert.False(refusal.Ok)
        Assert.Equal(None, refusal.Id)
        Assert.Equal(ResponseCode.Internal, refusal.Code)
        Assert.Contains("too many connections (3)", refusal.Message)
        Assert.True(extra.ExpectEnd 5000, "the refused connection stayed open")

        // The client of the command line gets the same words as the answer to its request.
        let viaClient = requestOnce name Status
        Assert.False(viaClient.Ok)
        Assert.Equal(ResponseCode.Internal, viaClient.Code)
        Assert.Contains("too many connections (3)", viaClient.Message)

        // Those inside are not disturbed, and the handler never heard of the refused ones.
        for session in sessions do
            Assert.True((send session Status).Ok)

        Assert.Equal(6, handler.Requests.Length)
        Assert.Equal(3, server.SessionCount)
        Assert.Empty(handler.ClosedSessions))

[<Fact>]
let ``a place freed by a closed connection can be taken again`` () =
    within 30.0 (fun scope ->
        let name, server, handler, _ = startWith scope (fun options -> { options with MaxConnections = 2 })
        let first = openSession scope name
        let second = openSession scope name
        Assert.True((send first Status).Ok)
        Assert.True((send second Status).Ok)
        Assert.False((requestOnce name Status).Ok)

        (second :> IDisposable).Dispose()
        Assert.True(handler.WaitClosed(2, 5000), "the end of the session was not reported")
        // The place is free as soon as the handler has heard of the end.
        let third = requestOnce name ShutdownPrepare
        Assert.True(third.Ok, third.Message)
        // Refused connections did not use up a session number.
        Assert.Equal<(int * Request) list>([ 1, Status; 2, Status; 3, ShutdownPrepare ], handler.Requests)
        Assert.True(eventually 5000 (fun () -> server.SessionCount = 1)))

[<Fact>]
let ``by default sixteen connections are served at once`` () =
    within 60.0 (fun scope ->
        let name, server, _, _ = startTestServer scope
        Assert.Equal(16, PipeServerOptions.defaults.MaxConnections)
        let sessions = [ for _ in 1..16 -> openSession scope name ]

        for session in sessions do
            Assert.True((send session Status).Ok)

        Assert.Equal(16, server.SessionCount)
        let refused = requestOnce name Status
        Assert.False(refused.Ok)
        Assert.Contains("too many connections (16)", refused.Message))

// ---- requests waiting on one connection -------------------------------------------------------

[<Fact>]
let ``a client that piles up requests behind a slow one is cut off without them being started`` () =
    within 30.0 (fun scope ->
        let name, server, handler, _ = startTestServer scope
        let latch = newLatch scope

        handler.Respond <-
            fun _ _ request ->
                match request with
                | ShutdownPrepare -> latch.Task
                | _ -> Task.FromResult(Response.ok "fast")

        let client = connectRaw scope name
        client.WriteLine(numbered 1 ShutdownPrepare)
        Assert.True(handler.WaitStarted(1, ShutdownPrepare, 5000), "the request did not reach the handler")
        // Sixteen may wait; these are forty.
        client.Write(String.Join("", [ for id in 2..41 -> numbered id Status + "\n" ]))
        Thread.Sleep 300
        Assert.Equal(1, handler.Requests.Length)

        latch.Release(Response.ok "done")
        let first = client.ExpectReply 5000
        Assert.Equal(Some 1, first.Id)
        Assert.True(first.Ok)
        let refusal = client.ExpectReply 5000
        Assert.False(refusal.Ok)
        Assert.Equal(None, refusal.Id)
        Assert.Equal(ResponseCode.BadRequest, refusal.Code)
        Assert.Contains("waiting", refusal.Message)
        Assert.True(client.ExpectEnd 5000, "the connection stayed open")
        Assert.True(handler.WaitClosed(1, 5000), "the end of the session was not reported")
        stopAndExpectClosedOnce server handler [ 1 ]
        Assert.Equal<Request list>([ ShutdownPrepare ], handler.Requests |> List.map snd))

[<Fact>]
let ``sixteen requests may wait behind a slow one and all are answered`` () =
    within 30.0 (fun scope ->
        let name, _, handler, _ = startTestServer scope
        let latch = newLatch scope

        handler.Respond <-
            fun _ _ request ->
                match request with
                | ShutdownPrepare -> latch.Task
                | _ -> Task.FromResult(Response.ok "fast")

        let client = connectRaw scope name
        client.WriteLine(numbered 1 ShutdownPrepare)
        Assert.True(handler.WaitStarted(1, ShutdownPrepare, 5000), "the request did not reach the handler")
        client.Write(String.Join("", [ for id in 2..17 -> numbered id Status + "\n" ]))
        Thread.Sleep 300
        latch.Release(Response.ok "done")

        for id in 1..17 do
            let reply = client.ExpectReply 5000
            Assert.Equal(Some id, reply.Id)
            Assert.True(reply.Ok, reply.Raw)

        Assert.Equal(17, handler.Requests.Length)
        Assert.Empty(handler.ClosedSessions))
