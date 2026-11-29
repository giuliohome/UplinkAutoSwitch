/// What the server makes of the bytes a client writes: line ends, byte order marks, lines that
/// are not requests.
module UplinkAutoSwitch.Ipc.Tests.LineHandlingTests

open System
open System.Text
open System.Threading
open Xunit
open UplinkAutoSwitch
open UplinkAutoSwitch.Ipc
open UplinkAutoSwitch.Ipc.Tests.Support

let private utf8 (text: string) : byte[] = UTF8Encoding(false).GetBytes text
let private byteOrderMark: byte[] = [| 0xEFuy; 0xBBuy; 0xBFuy |]

/// Lines that are not requests, with the number the bad-request answer must carry.
let private malformed: (string * int option) list =
    [ "this is not json", None
      "{\"v\":1,\"id\":7,\"cmd\":", None
      "{\"v\":1,\"id\":7,\"cmd\":\"status\"", None
      "[1,2,3]", None
      "42", None
      "\"status\"", None
      "null", None
      "", None
      "   ", None
      "{}", None
      "{\"v\":1,\"id\":11}", Some 11
      "{\"v\":1,\"id\":12,\"cmd\":\"nope\"}", Some 12
      "{\"v\":1,\"id\":13,\"cmd\":\"STATUS\"}", Some 13
      "{\"v\":1,\"id\":14,\"cmd\":17}", Some 14
      "{\"v\":2,\"id\":15,\"cmd\":\"status\"}", Some 15
      "{\"cmd\":\"reboot\"}", None
      // Valid JSON whose text cannot be a string: half of a surrogate pair, escaped.
      "{\"v\":1,\"id\":16,\"cmd\":\"\\ud800\"}", Some 16
      "{\"v\":1,\"id\":17,\"cmd\":\"status\\udc00\"}", Some 17
      // A number no version can be.
      "{\"v\":1e999,\"id\":18,\"cmd\":\"status\"}", Some 18 ]

[<Fact>]
let ``a line that is not a request gets bad-request with its number, and the connection stays usable`` () =
    within 60.0 (fun scope ->
        let name, server, handler, _ = startTestServer scope
        let client = connectRaw scope name
        let mutable next = 100

        for line, expectedId in malformed do
            client.WriteLine line
            let refusal = client.ExpectReply 5000
            Assert.False(refusal.Ok, sprintf "'%s' was accepted: %s" line refusal.Raw)
            Assert.Equal(ResponseCode.BadRequest, refusal.Code)
            Assert.Equal(expectedId, refusal.Id)
            Assert.NotEqual<string>("", refusal.Message)
            // The very next request on the same connection is served.
            next <- next + 1
            client.WriteLine(numbered next Status)
            let answer = client.ExpectReply 5000
            Assert.True(answer.Ok, sprintf "after '%s': %s" line answer.Raw)
            Assert.Equal(Some next, answer.Id)

        // Only the real requests reached the handler, all on the one session.
        Assert.Equal<(int * Request) list>(List.replicate malformed.Length (1, Status), handler.Requests)
        Assert.Equal(1, server.SessionCount)
        Assert.Empty(handler.ClosedSessions))

[<Fact>]
let ``malformed JSON says so, and a wrong command names the command`` () =
    within 30.0 (fun scope ->
        let name, _, _, _ = startTestServer scope
        let client = connectRaw scope name
        client.WriteLine "{\"id\":1,\"cmd\":"
        Assert.Contains("not valid JSON", (client.ExpectReply 5000).Message)
        client.WriteLine "{\"id\":2,\"cmd\":\"ics-toggle\"}"
        let wrong = client.ExpectReply 5000
        Assert.Equal(Some 2, wrong.Id)
        Assert.Contains("ics-toggle", wrong.Message)
        client.WriteLine "{\"v\":9,\"id\":3,\"cmd\":\"status\"}"
        Assert.Contains("version", (client.ExpectReply 5000).Message))

[<Fact>]
let ``a byte order mark before the first line is ignored`` () =
    within 30.0 (fun scope ->
        let name, _, handler, _ = startTestServer scope
        let client = connectRaw scope name
        // What Windows PowerShell sends with [Text.Encoding]::UTF8.
        client.WriteBytes(Array.append byteOrderMark (utf8 (numbered 1 ShutdownPrepare + "\n")))
        let first = client.ExpectReply 5000
        Assert.True(first.Ok, first.Raw)
        Assert.Equal(Some 1, first.Id)
        client.WriteLine(numbered 2 Status)
        Assert.True((client.ExpectReply 5000).Ok)
        Assert.Equal<Request list>([ ShutdownPrepare; Status ], handler.Requests |> List.map snd))

[<Fact>]
let ``a byte order mark before a later line is ignored too`` () =
    within 30.0 (fun scope ->
        let name, _, handler, _ = startTestServer scope
        let client = connectRaw scope name
        client.WriteLine(numbered 1 Status)
        Assert.True((client.ExpectReply 5000).Ok)
        client.WriteBytes(Array.append byteOrderMark (utf8 (numbered 2 ShutdownConfirm + "\r\n")))
        let second = client.ExpectReply 5000
        Assert.True(second.Ok, second.Raw)
        Assert.Equal(Some 2, second.Id)
        Assert.Equal<Request list>([ Status; ShutdownConfirm ], handler.Requests |> List.map snd))

[<Fact>]
let ``lines may end with carriage return and line feed`` () =
    within 30.0 (fun scope ->
        let name, _, handler, _ = startTestServer scope
        let client = connectRaw scope name
        client.Write(numbered 1 Status + "\r\n")
        Assert.Equal(Some 1, (client.ExpectReply 5000).Id)
        client.Write(numbered 2 (ShutdownCancel true) + "\r\n" + numbered 3 IcsOff + "\n")
        Assert.Equal(Some 2, (client.ExpectReply 5000).Id)
        Assert.Equal(Some 3, (client.ExpectReply 5000).Id)
        Assert.Equal<Request list>([ Status; ShutdownCancel true; IcsOff ], handler.Requests |> List.map snd)
        // The answers themselves end with a line feed only.
        client.Write(numbered 4 Status + "\r\n")

        match client.Read 5000 with
        | Text line -> Assert.DoesNotContain("\r", line)
        | other -> failwithf "expected an answer, got %A" other)

[<Fact>]
let ``two requests written at once get two answers, in order`` () =
    within 30.0 (fun scope ->
        let name, _, handler, _ = startTestServer scope
        let client = connectRaw scope name
        client.Write(numbered 1 ShutdownPrepare + "\n" + numbered 2 ShutdownConfirm + "\n")
        let first = client.ExpectReply 5000
        let second = client.ExpectReply 5000
        Assert.Equal(Some 1, first.Id)
        Assert.Equal("answer to shutdown-prepare", first.Message)
        Assert.Equal(Some 2, second.Id)
        Assert.Equal("answer to shutdown-confirm", second.Message)
        Assert.Equal<(int * Request) list>([ 1, ShutdownPrepare; 1, ShutdownConfirm ], handler.Requests))

[<Fact>]
let ``a request that arrives in pieces is handled when its line is complete`` () =
    within 30.0 (fun scope ->
        let name, _, handler, _ = startTestServer scope
        let client = connectRaw scope name
        let line = numbered 1 ShutdownPrepare

        for index in 0 .. line.Length - 1 do
            client.Write(line.Substring(index, 1))

            if index % 7 = 0 then
                Thread.Sleep 5

        // Complete, but for its end: not a request yet.
        Assert.Equal(Nothing, client.Read 300)
        Assert.Empty(handler.Requests)
        client.Write "\n"
        let reply = client.ExpectReply 5000
        Assert.True(reply.Ok, reply.Raw)
        Assert.Equal(Some 1, reply.Id)
        Assert.Equal<Request list>([ ShutdownPrepare ], handler.Requests |> List.map snd))

[<Fact>]
let ``fields the server does not know and text that is not ASCII do no harm`` () =
    within 30.0 (fun scope ->
        let name, _, handler, _ = startTestServer scope
        let client = connectRaw scope name
        // U+00E8 and U+20AC, written as UTF-8.
        client.WriteLine "{\"v\":1,\"id\":1,\"cmd\":\"shutdown-cancel\",\"confirmed\":true,\"note\":\"caffè 5 €\",\"extra\":[1,{\"a\":null}]}"
        let reply = client.ExpectReply 5000
        Assert.True(reply.Ok, reply.Raw)
        Assert.Equal(Some 1, reply.Id)
        Assert.Equal<Request list>([ ShutdownCancel true ], handler.Requests |> List.map snd))

[<Fact>]
let ``bytes that are not UTF-8 get bad-request and the connection stays usable`` () =
    within 30.0 (fun scope ->
        let name, _, handler, _ = startTestServer scope
        let client = connectRaw scope name
        client.WriteBytes [| byte '{'; 0xFFuy; 0xFEuy; 0xC3uy; byte '}'; 10uy |]
        let refusal = client.ExpectReply 5000
        Assert.Equal(ResponseCode.BadRequest, refusal.Code)
        client.WriteLine(numbered 2 Status)
        Assert.True((client.ExpectReply 5000).Ok)
        Assert.Equal<Request list>([ Status ], handler.Requests |> List.map snd))

[<Fact>]
let ``text of an answer that is not ASCII reaches the client intact`` () =
    within 30.0 (fun scope ->
        let name, _, handler, _ = startTestServer scope
        let text = "Rete \"casa\" è su: Wi-Fi 9 — 5 € \\ fine"
        handler.Respond <- fun _ _ _ -> Tasks.Task.FromResult(Response.error ResponseCode.IcsFailed text)
        let answer = requestOnce name Status
        Assert.Equal(text, answer.Message)
        Assert.Equal(ResponseCode.IcsFailed, answer.Code))
