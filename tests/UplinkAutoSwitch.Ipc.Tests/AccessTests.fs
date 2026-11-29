/// Who may open the pipe: the access control list of DESIGN.md, section 7, read back from the
/// pipe itself; what it means for a client that is not on it; and a name that is already taken.
module UplinkAutoSwitch.Ipc.Tests.AccessTests

open System
open System.Diagnostics
open System.IO.Pipes
open System.Security.AccessControl
open System.Security.Principal
open System.Threading
open Xunit
open UplinkAutoSwitch
open UplinkAutoSwitch.Ipc
open UplinkAutoSwitch.Ipc.Tests.Support

// LocalSystem: full control. 0x12019b is reading and writing (with the right to wait on the
// handle, which .NET adds to every entry); creating instances would make it 0x12019f.
let private systemFull = "(A;;0x1f019f;;;SY)"
let private administratorsReadWrite = "(A;;0x12019b;;;BA)"
let private readWrite (sid: string) : string = sprintf "(A;;0x12019b;;;%s)" sid

/// The access list of a pipe as a client that opened it sees it.
let private accessSeenByClient (pipeName: string) : PipeSecurity =
    use client =
        new NamedPipeClientStream(
            ".",
            pipeName,
            PipeDirection.InOut,
            PipeOptions.Asynchronous,
            TokenImpersonationLevel.Identification
        )

    client.Connect 5000
    client.GetAccessControl()

let private sddl (security: PipeSecurity) : string =
    security.GetSecurityDescriptorSddlForm AccessControlSections.Access

/// Every entry of an access list: who, allowed or denied, which rights, inherited or not.
let private entries (security: PipeSecurity) : (string * AccessControlType * PipeAccessRights * bool) list =
    [ for rule in security.GetAccessRules(true, true, typeof<SecurityIdentifier>) do
          let entry = rule :?> PipeAccessRule
          yield entry.IdentityReference.Value, entry.AccessControlType, entry.PipeAccessRights, entry.IsInherited ]
    |> List.sort

let private allowed (sid: string) (rights: PipeAccessRights) =
    sid, AccessControlType.Allow, rights ||| PipeAccessRights.Synchronize, false

let private localSystem = "S-1-5-18"
let private administrators = "S-1-5-32-544"

[<Fact>]
let ``the access list read back from the pipe is exactly LocalSystem in full and Administrators and the allowed user for reading and writing`` () =
    within 30.0 (fun scope ->
        let name = newPipeName ()
        // As the service runs: no right to create instances for anybody but LocalSystem.
        let server, log = startServer scope (productionOptions name [ Me.sid ]) (FakeHandler())
        let expected = "D:P" + systemFull + administratorsReadWrite + readWrite Me.sid
        Assert.Equal(expected, server.AclSddl)
        // The pipe itself says the same to a client that asks.
        Assert.Equal(expected, sddl (accessSeenByClient name))
        // And the server wrote it in its log when it started.
        Assert.True(log.WaitFor((fun line -> line.Contains expected), 5000), "the access list is not in the log:\n" + log.Text))

[<Fact>]
let ``with no user allowed only LocalSystem and Administrators are on the list`` () =
    within 30.0 (fun scope ->
        let name = newPipeName ()
        let server, _ = startServer scope (productionOptions name []) (FakeHandler())
        Assert.Equal("D:P" + systemFull + administratorsReadWrite, server.AclSddl))

[<Fact>]
let ``every allowed user may read and write, nobody may create instances, and nobody else is on the list`` () =
    within 30.0 (fun scope ->
        let name = newPipeName ()
        let other = "S-1-5-21-1111111111-2222222222-3333333333-1002"
        let server, _ = startServer scope (productionOptions name [ strangerSid; Me.sid; other ]) (FakeHandler())

        let expected =
            [ allowed localSystem PipeAccessRights.FullControl
              allowed administrators PipeAccessRights.ReadWrite
              allowed strangerSid PipeAccessRights.ReadWrite
              allowed Me.sid PipeAccessRights.ReadWrite
              allowed other PipeAccessRights.ReadWrite ]
            |> List.sort

        let seen = accessSeenByClient name
        Assert.Equal<(string * AccessControlType * PipeAccessRights * bool) list>(expected, entries seen)
        // Protected: nothing can be inherited into it.
        Assert.True(seen.AreAccessRulesProtected)
        Assert.StartsWith("D:P(", server.AclSddl)
        Assert.Equal(sddl seen, server.AclSddl)

        for _, _, rights, _ in entries seen |> List.filter (fun (sid, _, _, _) -> sid <> localSystem) do
            Assert.Equal(enum<PipeAccessRights> 0, rights &&& PipeAccessRights.CreateNewInstance))

[<Fact>]
let ``an account listed twice, or admitted anyway, changes nothing`` () =
    within 30.0 (fun scope ->
        let name = newPipeName ()

        let server, _ =
            startServer scope (productionOptions name [ Me.sid; administrators; Me.sid; localSystem ]) (FakeHandler())

        Assert.Equal("D:P" + systemFull + administratorsReadWrite + readWrite Me.sid, server.AclSddl))

[<Fact>]
let ``the option for tests adds the right to create instances for that account and nothing else`` () =
    within 30.0 (fun scope ->
        let name = newPipeName ()
        let server, _ = startServer scope (testOptions name) (FakeHandler())
        let expected = sprintf "D:P%s%s(A;;0x12019f;;;%s)" systemFull administratorsReadWrite Me.sid
        Assert.Equal(expected, server.AclSddl)
        Assert.Equal(expected, sddl (accessSeenByClient name)))

[<Fact>]
let ``a client that is not on the list is denied at once and the server never sees it`` () =
    within 30.0 (fun scope ->
        let name = newPipeName ()
        let handler = FakeHandler()
        // One instance only, as in production: this process is not LocalSystem.
        let server, _ = startServer scope (productionOptions name [ strangerSid ]) handler

        if Me.isElevated || Me.isSystem then
            // Elevated, the account of the tests is on the list as a member of Administrators.
            Assert.True((requestOnce name Status).Ok)
        else
            let clock = Stopwatch.StartNew()

            Assert.Equal<Result<Response, PipeClientError>>(
                Error PipeClientError.AccessDenied,
                PipeClient.request name (seconds 20.0) Status
            )

            Assert.True(clock.ElapsedMilliseconds < 5000L, sprintf "denied after %d ms" clock.ElapsedMilliseconds)

            match PipeClient.openSession name (seconds 20.0) with
            | Error PipeClientError.AccessDenied -> ()
            | Error other -> failwithf "expected AccessDenied, got %A" other
            | Ok session ->
                (session :> IDisposable).Dispose()
                failwith "a client that is not on the list was let in"

            // Whatever the client: Windows refuses before the server hears of it.
            Assert.Throws<UnauthorizedAccessException>(fun () -> (new RawClient(name) :> IDisposable).Dispose())
            |> ignore

            Thread.Sleep 200
            Assert.Equal(0, server.SessionCount)
            Assert.Empty(handler.Events))

[<Fact>]
let ``a second server on a name that is taken does not start, and the first one is not disturbed`` () =
    within 30.0 (fun scope ->
        let name, first, handler, _ = startTestServer scope
        let latecomer = FakeHandler()
        let second = new PipeServer(testOptions name, latecomer, ignore)
        scope.Defer(fun () -> second.Stop())

        match second.Start() with
        | Ok() -> failwith "the second server started on a name that was taken"
        | Error message ->
            Assert.Contains(name, message)
            Assert.Contains("already in use", message)

        Assert.Equal("", second.AclSddl)
        Assert.Equal(0, second.SessionCount)
        // The first serves as before, and none of its connections went to the second.
        Assert.True((requestOnce name Status).Ok)
        let session = openSession scope name
        Assert.True((send session ShutdownPrepare).Ok)
        Assert.Equal<(int * Request) list>([ 1, Status; 2, ShutdownPrepare ], handler.Requests)
        Assert.Empty(latecomer.Events)

        // Once the name is free the server that was refused can start.
        Assert.True(first.Stop(seconds 5.0), "the first server did not stop cleanly")

        match second.Start() with
        | Ok() -> ()
        | Error message -> failwithf "the name was free, but: %s" message

        Assert.True((requestOnce name Status).Ok)
        Assert.Equal<(int * Request) list>([ 1, Status ], latecomer.Requests))

[<Fact>]
let ``stopping a server that did not get the name leaves the one that has it alone`` () =
    within 30.0 (fun scope ->
        let name, _, handler, _ = startTestServer scope
        let second = new PipeServer(testOptions name, FakeHandler(), ignore)
        Assert.True((second.Start() |> Result.isError), "the second server started on a name that was taken")
        second.Stop()
        (second :> IDisposable).Dispose()
        Assert.True((requestOnce name Status).Ok)
        Assert.Equal(1, handler.Requests.Length))

[<Fact>]
let ``a server does not start on a name that another program created first`` () =
    within 30.0 (fun scope ->
        // With room for more instances: only the exclusive creation keeps the service out.
        let roomy = newPipeName ()

        let squatter =
            scope.Use(
                new NamedPipeServerStream(
                    roomy,
                    PipeDirection.InOut,
                    NamedPipeServerStream.MaxAllowedServerInstances,
                    PipeTransmissionMode.Byte,
                    PipeOptions.Asynchronous
                )
            )

        Assert.False(squatter.IsConnected)
        let handler = FakeHandler()
        let server = new PipeServer(testOptions roomy, handler, ignore)
        scope.Defer(fun () -> server.Stop())

        match server.Start() with
        | Ok() -> failwith "the server joined a pipe that somebody else had created"
        | Error message ->
            Assert.Contains(roomy, message)
            Assert.Contains("already in use", message)

        // And a name whose single instance is taken.
        let single = newPipeName ()

        let other =
            scope.Use(new NamedPipeServerStream(single, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous))

        Assert.False(other.IsConnected)
        let blocked = new PipeServer(testOptions single, handler, ignore)
        scope.Defer(fun () -> blocked.Stop())

        match blocked.Start() with
        | Ok() -> failwith "the server started on a pipe that somebody else had created"
        | Error message -> Assert.Contains(single, message)

        Assert.Empty(handler.Events))

[<Fact>]
let ``a server whose options are unusable does not start and creates no pipe`` () =
    within 30.0 (fun _ ->
        let attempt (change: PipeServerOptions -> PipeServerOptions) : string =
            let name = newPipeName ()
            let options = change (testOptions name)
            use server = new PipeServer(options, FakeHandler(), ignore)

            match server.Start() with
            | Ok() -> failwithf "the server started with %A" options
            | Error message ->
                if options.PipeName = name then
                    Assert.False(Native.pipeExists name, "a pipe was created all the same")

                Assert.Equal("", server.AclSddl)
                message

        // Only SIDs written out in full: an alias such as WD (Everyone) must not slip in.
        Assert.Contains("AllowedUserSids", attempt (fun options -> { options with AllowedUserSids = [ "WD" ] }))
        Assert.Contains("AllowedUserSids", attempt (fun options -> { options with AllowedUserSids = [ Me.sid; "Everyone" ] }))
        Assert.Contains("AllowedUserSids", attempt (fun options -> { options with AllowedUserSids = [ "" ] }))
        Assert.Contains("AllowedUserSids", attempt (fun options -> { options with AllowedUserSids = [ "S-1-5-" ] }))
        Assert.Contains("ServerSidForTests", attempt (fun options -> { options with ServerSidForTests = Some "BA" }))
        Assert.Contains("PipeName", attempt (fun options -> { options with PipeName = "" }))
        Assert.Contains("PipeName", attempt (fun options -> { options with PipeName = @"folder\name" }))
        Assert.Contains("MaxConnections", attempt (fun options -> { options with MaxConnections = 0 }))
        Assert.Contains("MaxLineChars", attempt (fun options -> { options with MaxLineChars = 10 }))

        Assert.Contains(
            "FirstRequestTimeoutSeconds",
            attempt (fun options -> { options with FirstRequestTimeoutSeconds = 0.0 })
        )

        Assert.Contains(
            "FirstRequestTimeoutSeconds",
            attempt (fun options -> { options with FirstRequestTimeoutSeconds = Double.NaN })
        ))

[<Fact>]
let ``the defaults are those of the design and the settings give name and allowed users`` () =
    let defaults = PipeServerOptions.defaults
    Assert.Equal("UplinkAutoSwitch", defaults.PipeName)
    Assert.Empty(defaults.AllowedUserSids)
    Assert.Equal(None, defaults.ServerSidForTests)
    Assert.Equal(16, defaults.MaxConnections)
    Assert.Equal(65536, defaults.MaxLineChars)
    Assert.Equal(30.0, defaults.FirstRequestTimeoutSeconds)
    Assert.Empty(PipeServerOptions.validate defaults)

    let settings =
        { TestSettings.settings with
            PipeName = "SomeName"
            AllowedUserSids = [ Me.sid ] }

    Assert.Equal(
        { defaults with
            PipeName = "SomeName"
            AllowedUserSids = [ Me.sid ] },
        PipeServerOptions.ofSettings settings
    )

[<Fact>]
let ``a client that hides who it is gets unauthorized with the number of its request and is disconnected`` () =
    within 30.0 (fun scope ->
        let name, server, handler, log = startTestServer scope
        // Allowed on the pipe as the account it runs as, but it lets the server see nothing.
        let client = scope.Use(new RawClient(name, TokenImpersonationLevel.Anonymous))
        client.WriteLine(numbered 7 IcsOff)
        let refusal = client.ExpectReply 5000
        Assert.False(refusal.Ok, refusal.Raw)
        Assert.Equal(ResponseCode.Unauthorized, refusal.Code)
        Assert.Equal("cannot identify the client", refusal.Message)
        Assert.Equal(Some 7, refusal.Id)
        Assert.True(client.ExpectEnd 5000, "the connection stayed open")
        Assert.True(handler.WaitClosed(1, 5000), "the end of the session was not reported")
        stopAndExpectClosedOnce server handler [ 1 ]
        // The request never reached the handler.
        Assert.Equal<HandlerEvent list>([ Closed 1 ], handler.Events)

        Assert.True(
            log.WaitFor((fun line -> line.Contains "the client cannot be identified"), 5000),
            "the refusal is not in the log:\n" + log.Text
        )

        // With the reason Windows gave. While it impersonates such a client the server cannot
        // load anything, not even the text of an error: it has it because it prepared at Start.
        Assert.Contains("SecurityException", log.Text)
        Assert.DoesNotContain("Unknown error", log.Text))

[<Fact>]
let ``an ordinary client is served right after one that hid who it was`` () =
    within 30.0 (fun scope ->
        let name, _, handler, _ = startTestServer scope
        let hidden = scope.Use(new RawClient(name, TokenImpersonationLevel.Anonymous))
        hidden.WriteLine(numbered 1 Status)
        Assert.Equal(ResponseCode.Unauthorized, (hidden.ExpectReply 5000).Code)
        // What the server ran while impersonating nobody left no damage behind.
        let answer = requestOnce name Status
        Assert.True(answer.Ok, answer.Message)
        let session, identity = handler.Identities |> List.exactlyOne
        Assert.Equal(2, session)
        Assert.Equal(Me.sid, identity.Sid)
        Assert.Equal(Me.name, identity.Name))

[<Fact>]
let ``a line that is not a request from a client that hides who it is gets unauthorized all the same`` () =
    within 30.0 (fun scope ->
        let name, _, handler, _ = startTestServer scope
        let client = scope.Use(new RawClient(name, TokenImpersonationLevel.Anonymous))
        client.WriteLine "not a request"
        let refusal = client.ExpectReply 5000
        Assert.Equal(ResponseCode.Unauthorized, refusal.Code)
        Assert.Equal(None, refusal.Id)
        Assert.True(client.ExpectEnd 5000, "the connection stayed open")
        Assert.True(handler.WaitClosed(1, 5000), "the end of the session was not reported")
        Assert.Empty(handler.Requests))

/// A client that reaches the pipe as another computer would, through the file sharing of Windows
/// on this same computer. None when this computer does not serve its pipes that way.
let private connectThroughNetwork (scope: Scope) (host: string) (pipeName: string) : RawClient option =
    try
        Some(scope.Use(new RawClient(host, pipeName, TokenImpersonationLevel.Identification)))
    with _ ->
        None

[<Fact>]
let ``a connection that comes in through the network is refused and never becomes a session`` () =
    within 90.0 (fun scope ->
        let name, server, handler, log = startTestServer scope
        // A local client first: session 1.
        let local = openSession scope name
        Assert.True((send local Status).Ok)
        let mutable reached = 0

        for host in [ "localhost"; "127.0.0.1" ] do
            match connectThroughNetwork scope host name with
            | None -> ()
            | Some client ->
                reached <- reached + 1

                // The server may have closed already: then writing fails, and that is a refusal too.
                try
                    client.WriteLine(numbered 1 IcsOff)
                with _ ->
                    ()

                match client.Read 10000 with
                | Text line ->
                    let refusal = parseReply line
                    Assert.False(refusal.Ok, line)
                    Assert.Equal(ResponseCode.Unauthorized, refusal.Code)
                    Assert.Equal(None, refusal.Id)
                    Assert.Contains("through the network", refusal.Message)
                    Assert.True(client.ExpectEnd 10000, host + ": the connection stayed open")
                | Ended -> ()
                | Nothing -> failwithf "%s: a connection through the network was neither refused nor closed" host

        // Whether or not this computer lets anybody reach its pipes that way: nobody who did
        // got a session or a request to the handler, and the local client is served as before.
        Assert.True((send local ShutdownPrepare).Ok)
        Assert.Equal<(int * Request) list>([ 1, Status; 1, ShutdownPrepare ], handler.Requests)
        Assert.Equal(1, server.SessionCount)
        Assert.Empty(handler.ClosedSessions)

        if reached > 0 then
            Assert.True(
                log.WaitFor((fun line -> line.Contains "connections through the network are not served"), 5000),
                "the refusal is not in the log:\n" + log.Text
            )

        // The next local connection is session 2: the refused ones used no number.
        Assert.True((requestOnce name Status).Ok)
        Assert.Equal<int list>([ 1; 1; 2 ], handler.Requests |> List.map fst))
