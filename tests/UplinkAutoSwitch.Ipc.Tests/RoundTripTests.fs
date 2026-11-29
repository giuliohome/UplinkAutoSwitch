/// Requests going to the handler and answers coming back: content, numbers, identity, sessions.
module UplinkAutoSwitch.Ipc.Tests.RoundTripTests

open System.Security.Principal
open System.Text.Json
open System.Threading.Tasks
open Xunit
open UplinkAutoSwitch
open UplinkAutoSwitch.Ipc
open UplinkAutoSwitch.Ipc.Tests.Support

/// An answer with every field filled in, different for each request.
let private fullAnswer (request: Request) : Response =
    { Ok = true
      Code = ResponseCode.Ok
      Message = "done: " + Protocol.commandName request
      Ics = Some(IcsState.create [ "Wi-Fi 9" ] [ "Ethernet_Private" ])
      Changed = [ "Ethernet_Private"; "Wi-Fi 9" ]
      Warnings = [ "the restart of Ethernet_Private failed: simulated" ]
      Status = Some sampleStatus }

[<Fact>]
let ``every kind of request reaches the handler and its answer comes back whole`` () =
    within 60.0 (fun scope ->
        let name, _, handler, _ = startTestServer scope
        handler.Respond <- fun _ _ request -> Task.FromResult(fullAnswer request)

        for request in everyRequest do
            Assert.Equal(fullAnswer request, requestOnce name request)

        Assert.Equal<Request list>(everyRequest, handler.Requests |> List.map snd))

[<Fact>]
let ``an answer that reports a failure comes back as it was given`` () =
    within 60.0 (fun scope ->
        let name, _, handler, _ = startTestServer scope

        let failure =
            { Response.error ResponseCode.IcsFailed "ICS could not be switched off: still sharing Wi-Fi 9." with
                Ics = Some(IcsState.create [ "Wi-Fi 9" ] [ "Ethernet_Private" ]) }

        handler.Respond <- fun _ _ _ -> Task.FromResult failure
        Assert.Equal(failure, requestOnce name ShutdownPrepare)

        // Nothing optional filled in: the client sees it empty, not missing.
        let bare = Response.error ResponseCode.HoldActive "a shutdown is in progress: ICS stays off."
        handler.Respond <- fun _ _ _ -> Task.FromResult bare
        Assert.Equal(bare, requestOnce name IcsOn))

[<Fact>]
let ``one connection carries every kind of request, in order`` () =
    within 60.0 (fun scope ->
        let name, _, handler, _ = startTestServer scope
        handler.Respond <- fun _ _ request -> Task.FromResult(fullAnswer request)
        let session = openSession scope name

        for request in everyRequest do
            Assert.Equal(fullAnswer request, send session request)

        Assert.Equal<(int * Request) list>(everyRequest |> List.map (fun request -> 1, request), handler.Requests))

[<Fact>]
let ``the answer repeats the number of the request, whatever the number`` () =
    within 30.0 (fun scope ->
        let name, _, handler, _ = startTestServer scope
        let client = connectRaw scope name

        for id, request in [ 41, Status; 7, ShutdownCancel true; 7, Pause; 0, Resume; 2000000000, IcsAuto ] do
            client.WriteLine(numbered id request)
            let reply = client.ExpectReply 5000
            Assert.Equal(Some id, reply.Id)
            Assert.True(reply.Ok, reply.Raw)
            Assert.Equal("answer to " + Protocol.commandName request, reply.Message)

        Assert.Equal<Request list>(
            [ Status; ShutdownCancel true; Pause; Resume; IcsAuto ],
            handler.Requests |> List.map snd
        ))

[<Fact>]
let ``a request without a number gets an answer without one`` () =
    within 30.0 (fun scope ->
        let name, _, _, _ = startTestServer scope
        let client = connectRaw scope name
        client.WriteLine(Protocol.encodeRequest Status)
        let reply = client.ExpectReply 5000
        Assert.True(reply.Ok, reply.Raw)
        Assert.Equal(None, reply.Id)
        use document = JsonDocument.Parse reply.Raw
        let found, _ = document.RootElement.TryGetProperty "id"
        Assert.False(found, reply.Raw)
        // The same connection may number its next request.
        client.WriteLine(numbered 5 Status)
        Assert.Equal(Some 5, (client.ExpectReply 5000).Id))

[<Fact>]
let ``every answer is one line of JSON with the fields of the protocol`` () =
    within 30.0 (fun scope ->
        let name, _, handler, _ = startTestServer scope
        handler.Respond <- fun _ _ request -> Task.FromResult(fullAnswer request)
        let client = connectRaw scope name
        client.WriteLine(numbered 3 Status)

        match client.Read 5000 with
        | Text line ->
            Assert.DoesNotContain("\r", line)
            Assert.False(line.StartsWith(string (char 0xFEFF)), "the answer starts with a byte order mark")
            use document = JsonDocument.Parse line
            let root = document.RootElement
            Assert.Equal(1, root.GetProperty("v").GetInt32())
            Assert.Equal(3, root.GetProperty("id").GetInt32())
            Assert.True(root.GetProperty("ok").GetBoolean())
            Assert.Equal("ok", root.GetProperty("code").GetString())
            Assert.Equal("done: status", root.GetProperty("message").GetString())
            Assert.Equal("Wi-Fi 9", root.GetProperty("ics").GetProperty("public").[0].GetString())
            Assert.Equal("Ethernet_Private", root.GetProperty("ics").GetProperty("private").[0].GetString())
            Assert.Equal(2, root.GetProperty("changed").GetArrayLength())
            Assert.Equal("auto", root.GetProperty("status").GetProperty("mode").GetString())
            // The same line, read by the codec of the protocol.
            Assert.Equal(Ok(fullAnswer Status), Protocol.decodeResponse line)
        | other -> failwithf "expected an answer line, got %A" other)

[<Fact>]
let ``the handler is told who is calling: the account of the client, elevated or not`` () =
    within 30.0 (fun scope ->
        let name, _, handler, _ = startTestServer scope
        requestOnce name Status |> ignore
        let session, identity = handler.Identities |> List.exactlyOne
        Assert.Equal(1, session)
        Assert.Equal(Me.sid, identity.Sid)
        Assert.Equal(Me.name, identity.Name)
        Assert.Equal(Me.isSystem, identity.IsSystem)

        if Me.isElevated then
            Assert.True(identity.IsElevatedAdmin, "the tests run elevated: the client is an elevated administrator")
        else
            Assert.False(identity.IsElevatedAdmin, "the tests do not run elevated: neither does the client")
            Assert.False(identity.IsSystem, "a client that is not elevated is not LocalSystem"))

[<Fact>]
let ``the client is identified once and stays the same for every request of its connection`` () =
    within 30.0 (fun scope ->
        let name, _, handler, _ = startTestServer scope
        let session = openSession scope name

        for request in [ Status; ShutdownPrepare; ShutdownConfirm; IcsOff ] do
            send session request |> ignore

        let identities = handler.Identities
        Assert.Equal(4, identities.Length)
        let first = snd identities.Head

        for number, identity in identities do
            Assert.Equal(1, number)
            Assert.Equal(first, identity)

        Assert.Equal(Me.sid, first.Sid))

[<Fact>]
let ``a client is identified whatever impersonation level it allows, short of anonymous`` () =
    within 30.0 (fun scope ->
        let name, _, handler, _ = startTestServer scope

        let levels =
            [ TokenImpersonationLevel.Identification
              TokenImpersonationLevel.Impersonation
              TokenImpersonationLevel.Delegation
              TokenImpersonationLevel.None ]

        for level in levels do
            let client = scope.Use(new RawClient(name, level))
            client.WriteLine(numbered 1 Status)
            let reply = client.ExpectReply 5000
            Assert.True(reply.Ok, sprintf "%A: %s" level reply.Raw)

        let identities = handler.Identities |> List.map snd
        Assert.Equal(levels.Length, identities.Length)

        for identity in identities do
            Assert.Equal(Me.sid, identity.Sid)
            Assert.Equal(Me.isElevated, identity.IsElevatedAdmin))

[<Fact>]
let ``a connection keeps its session number and every new connection gets a higher one`` () =
    within 30.0 (fun scope ->
        let name, _, handler, _ = startTestServer scope
        let first = openSession scope name
        send first Status |> ignore
        send first ShutdownPrepare |> ignore
        let second = openSession scope name
        send second Status |> ignore
        send first ShutdownConfirm |> ignore
        let third = openSession scope name
        send third Status |> ignore
        send second (ShutdownCancel false) |> ignore

        Assert.Equal<(int * Request) list>(
            [ 1, Status; 1, ShutdownPrepare; 2, Status; 1, ShutdownConfirm; 3, Status; 2, ShutdownCancel false ],
            handler.Requests
        ))

[<Fact>]
let ``session numbers are never used twice, also after their connections have closed`` () =
    within 60.0 (fun scope ->
        let name, _, handler, _ = startTestServer scope

        for _ in 1..12 do
            requestOnce name Status |> ignore

        let sessions = handler.Requests |> List.map fst
        Assert.Equal<int list>([ 1..12 ], sessions))
