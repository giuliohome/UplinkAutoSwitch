/// What the tests of the control channel share: random pipe names, a handler that records what
/// the server tells it, raw pipe clients, child processes, and a time limit for every test.
module UplinkAutoSwitch.Ipc.Tests.Support

open System
open System.Collections.Generic
open System.Diagnostics
open System.IO
open System.IO.Pipes
open System.Runtime.ExceptionServices
open System.Security.Principal
open System.Text
open System.Text.Json
open System.Threading
open System.Threading.Tasks
open UplinkAutoSwitch
open UplinkAutoSwitch.Ipc

/// A pipe name nobody else uses. Never the name of the real service.
let newPipeName () : string =
    "UplinkTest-" + Guid.NewGuid().ToString("N")

/// The account the tests run as.
module Me =
    let private identity = WindowsIdentity.GetCurrent()

    let sid: string = identity.User.Value
    let name: string = identity.Name
    let isSystem: bool = identity.IsSystem

    /// Administrators enabled in the token: the tests run elevated.
    let isElevated: bool =
        WindowsPrincipal(identity).IsInRole WindowsBuiltInRole.Administrator

/// Options for a server that a test process (not LocalSystem) can run with several connections.
let testOptions (pipeName: string) : PipeServerOptions =
    { PipeServerOptions.defaults with
        PipeName = pipeName
        AllowedUserSids = [ Me.sid ]
        ServerSidForTests = Some Me.sid }

/// Options as the service uses them: nobody but LocalSystem may create further instances, so a
/// test process gets exactly one connection at a time out of such a server.
let productionOptions (pipeName: string) (allowed: string list) : PipeServerOptions =
    { PipeServerOptions.defaults with
        PipeName = pipeName
        AllowedUserSids = allowed
        ServerSidForTests = None }

let sampleStatus: StatusSnapshot =
    { Version = "1.0.0-test"
      Uptime = 12345.678
      Mode = "auto"
      HoldActive = true
      HoldSessions = 2
      ConfirmedSecondsAgo = Some 1.5
      IcsKnown = true
      Ics = IcsState.create [ "Ethernet_Uplink" ] [ "Ethernet_Private" ]
      IcsAgeSeconds = Some 0.25
      IcsError = ""
      Uplink = "Ethernet_Uplink"
      UplinkStableSeconds = 99.5
      PrivateUp = true
      PrivateSeconds = 10.0
      UsbState = "Up"
      WifiDevice = "disabled (PnP 22)"
      WifiAdapter = "Not Present"
      Ssid = "HomeNet-0042"
      BootRepair = "none"
      LastError = ""
      Probe = "off"
      CableProbe = "unknown"
      WifiProbe = "unknown"
      CableDemoted = false }

/// Every request a client can send.
let everyRequest: Request list =
    [ Status
      ShutdownPrepare
      ShutdownConfirm
      ShutdownCancel false
      ShutdownCancel true
      IcsOn
      IcsOff
      IcsAuto
      Pause
      Resume ]

// ---- time limit and clean-up -------------------------------------------------------------

/// Everything a test started, taken down in reverse order whatever happens.
type Scope() =
    let gate = obj ()
    let actions = Stack<unit -> unit>()

    member _.Defer(action: unit -> unit) : unit =
        lock gate (fun () -> actions.Push action)

    member this.Use<'T when 'T :> IDisposable>(item: 'T) : 'T =
        this.Defer(fun () -> item.Dispose())
        item

    interface IDisposable with
        member _.Dispose() =
            let next () =
                lock gate (fun () -> if actions.Count > 0 then Some(actions.Pop()) else None)

            let mutable action = next ()

            while action.IsSome do
                try
                    action.Value()
                with _ ->
                    ()

                action <- next ()

let private poolReady: Lazy<unit> =
    lazy
        (
         // The tests block threads on purpose (a client waiting for its answer); the pool must
         // not be slow to hand the servers under test the threads they need meanwhile.
         ThreadPool.SetMinThreads(64, 64) |> ignore)

/// Runs a test with a time limit, on a thread of its own. Whatever the test registered in its
/// scope is taken down when it ends; when the limit passes that is also what unblocks it, and
/// the test fails. No test can keep the run from finishing.
let within (seconds: float) (body: Scope -> unit) : unit =
    poolReady.Force()
    let scope = new Scope()
    let failure: exn ref = ref null
    // Not disposed: a test that overruns still signals it when it finally returns.
    let finished = new ManualResetEventSlim(false)

    let run () =
        try
            try
                body scope
            with ex ->
                failure.Value <- ex
        finally
            finished.Set()

    let thread = Thread(ThreadStart run, IsBackground = true, Name = "test body")
    thread.Start()
    let completed = finished.Wait(TimeSpan.FromSeconds seconds)
    (scope :> IDisposable).Dispose()

    if not completed then
        failwithf "the test did not finish within %g s" seconds

    if not (isNull failure.Value) then
        ExceptionDispatchInfo.Capture(failure.Value).Throw()

/// Polls a condition; true as soon as it holds.
let eventually (timeoutMs: int) (condition: unit -> bool) : bool =
    let clock = Stopwatch.StartNew()
    let mutable holds = condition ()

    while not holds && clock.ElapsedMilliseconds < int64 timeoutMs do
        Thread.Sleep 10
        holds <- condition ()

    holds

/// A background thread running the given work; registered so that the test waits for it.
let startThread (name: string) (work: unit -> unit) : Thread =
    let thread = Thread(ThreadStart work, IsBackground = true, Name = name)
    thread.Start()
    thread

// ---- what the server logs ----------------------------------------------------------------

type LogCapture() =
    let gate = obj ()
    let lines = List<string>()

    member _.Write(line: string) : unit =
        lock gate (fun () ->
            lines.Add line
            Monitor.PulseAll gate)

    member _.Lines: string list = lock gate (fun () -> List.ofSeq lines)

    /// Everything logged, for the message of a failed assertion.
    member this.Text: string = String.Join("\n", this.Lines)

    member _.WaitFor(wanted: string -> bool, timeoutMs: int) : bool =
        lock gate (fun () ->
            let clock = Stopwatch.StartNew()
            let mutable found = lines.Exists(Predicate wanted)

            while not found && clock.ElapsedMilliseconds < int64 timeoutMs do
                Monitor.Wait(gate, max 1 (timeoutMs - int clock.ElapsedMilliseconds)) |> ignore
                found <- lines.Exists(Predicate wanted)

            found)

// ---- the handler behind the server -------------------------------------------------------

type HandlerEvent =
    /// HandleAsync was called.
    | Started of session: int * request: Request
    /// The task returned by HandleAsync completed, or HandleAsync threw.
    | Finished of session: int * request: Request
    | Closed of session: int

/// Records what the server hands over, in order, and answers as the test says.
type FakeHandler() =
    let gate = obj ()
    let events = List<HandlerEvent>()
    let identities = List<int * ClientIdentity>()

    let mutable respond: ClientIdentity -> int -> Request -> Task<Response> =
        fun _ _ request -> Task.FromResult(Response.ok ("answer to " + Protocol.commandName request))

    let mutable onClosed: int -> unit = ignore

    let record (item: HandlerEvent) =
        lock gate (fun () ->
            events.Add item
            Monitor.PulseAll gate)

    /// How requests are answered. It may delay, block, throw, or return a failed task.
    member _.Respond
        with get (): ClientIdentity -> int -> Request -> Task<Response> = respond
        and set (value: ClientIdentity -> int -> Request -> Task<Response>) = respond <- value

    /// Runs inside SessionClosed, after the event has been recorded. It may throw.
    member _.OnClosed
        with get (): int -> unit = onClosed
        and set (value: int -> unit) = onClosed <- value

    member _.Events: HandlerEvent list = lock gate (fun () -> List.ofSeq events)

    /// Session and identity of every request, in order.
    member _.Identities: (int * ClientIdentity) list =
        lock gate (fun () -> List.ofSeq identities)

    /// Requests handed over, in order, with their session.
    member this.Requests: (int * Request) list =
        this.Events
        |> List.choose (fun item ->
            match item with
            | Started(session, request) -> Some(session, request)
            | _ -> None)

    member this.ClosedCount(session: int) : int =
        this.Events |> List.filter (fun item -> item = Closed session) |> List.length

    /// Sessions the handler was told have ended, in the order it was told.
    member this.ClosedSessions: int list =
        this.Events
        |> List.choose (fun item ->
            match item with
            | Closed session -> Some session
            | _ -> None)

    member _.WaitUntil(holds: HandlerEvent list -> bool, timeoutMs: int) : bool =
        lock gate (fun () ->
            let clock = Stopwatch.StartNew()
            let mutable reached = holds (List.ofSeq events)

            while not reached && clock.ElapsedMilliseconds < int64 timeoutMs do
                Monitor.Wait(gate, max 1 (timeoutMs - int clock.ElapsedMilliseconds)) |> ignore
                reached <- holds (List.ofSeq events)

            reached)

    member this.WaitClosed(session: int, timeoutMs: int) : bool =
        this.WaitUntil((fun all -> List.contains (Closed session) all), timeoutMs)

    /// Waits until the handler has been told of the end of that many sessions.
    member this.WaitClosedCount(count: int, timeoutMs: int) : bool =
        this.WaitUntil(
            (fun all ->
                all
                |> List.filter (fun item ->
                    match item with
                    | Closed _ -> true
                    | _ -> false)
                |> List.length
                >= count),
            timeoutMs
        )

    member this.WaitStarted(session: int, request: Request, timeoutMs: int) : bool =
        this.WaitUntil((fun all -> List.contains (Started(session, request)) all), timeoutMs)

    member this.WaitFinished(session: int, request: Request, timeoutMs: int) : bool =
        this.WaitUntil((fun all -> List.contains (Finished(session, request)) all), timeoutMs)

    interface IRequestHandler with
        member _.HandleAsync(identity: ClientIdentity, session: int, request: Request) : Task<Response> =
            lock gate (fun () -> identities.Add((session, identity)))
            record (Started(session, request))

            let work =
                try
                    respond identity session request
                with _ ->
                    record (Finished(session, request))
                    reraise ()

            if isNull work then
                record (Finished(session, request))
                work
            else
                task {
                    try
                        let! response = work
                        record (Finished(session, request))
                        return response
                    with ex ->
                        record (Finished(session, request))
                        ExceptionDispatchInfo.Capture(ex).Throw()
                        return Unchecked.defaultof<Response>
                }

        member _.SessionClosed(session: int) : unit =
            record (Closed session)
            onClosed session

/// An answer after a delay.
let after (delayMs: int) (response: Response) : Task<Response> =
    task {
        do! Task.Delay delayMs
        return response
    }

/// A request that stays in the handler until the test lets it go.
type Latch() =
    let source =
        TaskCompletionSource<Response>(TaskCreationOptions.RunContinuationsAsynchronously)

    /// The task the handler returns.
    member _.Task: Task<Response> = source.Task

    member _.Release(response: Response) : unit = source.TrySetResult response |> ignore

    member _.Fail(error: exn) : unit = source.TrySetException error |> ignore

/// A latch that is released when the test ends, so that no session outlives its test.
let newLatch (scope: Scope) : Latch =
    let latch = Latch()
    scope.Defer(fun () -> latch.Release(Response.error ResponseCode.Internal "the test ended"))
    latch

/// Starts a server that is stopped when the test ends, whatever happens.
let startServer (scope: Scope) (options: PipeServerOptions) (handler: IRequestHandler) : PipeServer * LogCapture =
    let log = LogCapture()
    let server = new PipeServer(options, handler, log.Write)
    scope.Defer(fun () -> server.Stop(TimeSpan.FromSeconds 2.0) |> ignore)

    match server.Start() with
    | Ok() -> server, log
    | Error message -> failwithf "the test server did not start: %s" message

/// A test server on a new name with a recording handler.
let startTestServer (scope: Scope) : string * PipeServer * FakeHandler * LogCapture =
    let name = newPipeName ()
    let handler = FakeHandler()
    let server, log = startServer scope (testOptions name) handler
    name, server, handler, log

/// The answer of a request that must have got one.
let expectAnswer (result: Result<Response, PipeClientError>) : Response =
    match result with
    | Ok response -> response
    | Error error -> failwithf "expected an answer, got %A" error

let seconds (value: float) : TimeSpan = TimeSpan.FromSeconds value

/// A session of the client under test, closed when the test ends.
let openSession (scope: Scope) (pipeName: string) : PipeClientSession =
    match PipeClient.openSession pipeName (seconds 10.0) with
    | Ok session -> scope.Use session
    | Error error -> failwithf "the session did not open: %A" error

/// Sends a request that must be answered.
let send (session: PipeClientSession) (request: Request) : Response =
    expectAnswer (session.Send(request, seconds 15.0))

/// One connection, one request, one answer.
let requestOnce (pipeName: string) (request: Request) : Response =
    expectAnswer (PipeClient.request pipeName (seconds 15.0) request)

/// A request line as a numbering client writes it, without its line end.
let numbered (id: int) (request: Request) : string = Protocol.encodeRequestWithId id request

/// A well-formed SID that belongs to no account of this computer.
let strangerSid: string = "S-1-5-21-1111111111-2222222222-3333333333-1001"

/// Stops the server, then checks that the handler heard of the end of each of these sessions
/// exactly once and of no other.
let stopAndExpectClosedOnce (server: PipeServer) (handler: FakeHandler) (sessions: int list) : unit =
    if not (server.Stop(seconds 10.0)) then
        failwith "the server did not see every session end"

    let closed = handler.ClosedSessions |> List.sort

    if closed <> List.sort sessions then
        failwithf "expected one end for each of the sessions %A, got ends for %A" sessions closed

// ---- a client that writes exactly what a test says -----------------------------------------

/// One answer line of the server, taken apart without the code under test.
type Reply =
    { Id: int option
      Ok: bool
      Code: string
      Message: string
      Raw: string }

let parseReply (line: string) : Reply =
    use document = JsonDocument.Parse line
    let root = document.RootElement

    { Id =
        (match root.TryGetProperty "id" with
         | true, value when value.ValueKind = JsonValueKind.Number -> Some(value.GetInt32())
         | _ -> None)
      Ok = root.GetProperty("ok").GetBoolean()
      Code = root.GetProperty("code").GetString()
      Message = root.GetProperty("message").GetString()
      Raw = line }

type Incoming =
    | Text of string
    /// The server closed the connection.
    | Ended
    /// Nothing within the time given.
    | Nothing

/// A pipe client of its own, independent of PipeClient: bytes out, lines in, with time limits.
/// The server name is "." for this computer, as every real client uses it; any other name
/// reaches the pipe through the file sharing of Windows.
type RawClient(serverName: string, pipeName: string, level: TokenImpersonationLevel) =
    let pipe =
        new NamedPipeClientStream(serverName, pipeName, PipeDirection.InOut, PipeOptions.Asynchronous, level)

    let buffer = List<byte>()
    let chunk: byte[] = Array.zeroCreate 4096
    let mutable pending: Task<int> = null
    let mutable ended = false

    do
        try
            pipe.Connect 10000
        with _ ->
            pipe.Dispose()
            reraise ()

    new(pipeName: string, level: TokenImpersonationLevel) = new RawClient(".", pipeName, level)

    new(pipeName: string) = new RawClient(".", pipeName, TokenImpersonationLevel.Identification)

    member _.Pipe: NamedPipeClientStream = pipe

    /// Writes the bytes; fails when the server does not take them within ten seconds.
    member _.WriteBytes(bytes: byte[]) : unit =
        use limit = new CancellationTokenSource(10000)
        pipe.WriteAsync(ReadOnlyMemory<byte>(bytes), limit.Token).AsTask().GetAwaiter().GetResult()

    /// The text as UTF-8, exactly as given: no line end is added.
    member this.Write(text: string) : unit =
        this.WriteBytes(UTF8Encoding(false).GetBytes text)

    member this.WriteLine(text: string) : unit = this.Write(text + "\n")

    /// The next line, without its line end.
    member _.Read(timeoutMs: int) : Incoming =
        let clock = Stopwatch.StartNew()
        let mutable result: Incoming option = None

        while result.IsNone do
            let newline = buffer.IndexOf 10uy

            if newline >= 0 then
                let line = Encoding.UTF8.GetString(buffer.GetRange(0, newline).ToArray())
                buffer.RemoveRange(0, newline + 1)
                result <- Some(Text line)
            elif ended then
                result <- Some Ended
            else
                if isNull pending then
                    pending <- pipe.ReadAsync(chunk, 0, chunk.Length)

                let left = timeoutMs - int clock.ElapsedMilliseconds

                let finished =
                    left > 0
                    && (try
                            pending.Wait left
                        with _ ->
                            true)

                if not finished then
                    result <- Some Nothing
                else
                    let read = pending
                    pending <- null
                    let count = if read.IsCompletedSuccessfully then read.Result else 0

                    if count = 0 then
                        ended <- true
                    else
                        buffer.AddRange(ArraySegment<byte>(chunk, 0, count))

        result.Value

    /// The next line, which must be an answer.
    member this.ExpectReply(timeoutMs: int) : Reply =
        match this.Read timeoutMs with
        | Text line -> parseReply line
        | Ended -> failwith "the server closed the connection instead of answering"
        | Nothing -> failwithf "no answer within %d ms" timeoutMs

    /// True when the server closes the connection within the time given, with nothing more to read.
    member this.ExpectEnd(timeoutMs: int) : bool =
        match this.Read timeoutMs with
        | Ended -> true
        | Text line -> failwithf "expected the end of the connection, got: %s" line
        | Nothing -> false

    interface IDisposable with
        member _.Dispose() = pipe.Dispose()

/// A raw client that is closed when the test ends.
let connectRaw (scope: Scope) (pipeName: string) : RawClient = scope.Use(new RawClient(pipeName))

/// A bare pipe server with a single instance, scripted by a test, to see what a client makes of
/// a server that misbehaves. It has buffers like the real one: without them a write would wait
/// for the other end to read.
type ScriptedServer(pipeName: string, script: NamedPipeServerStream -> unit) =
    let pipe =
        new NamedPipeServerStream(
            pipeName,
            PipeDirection.InOut,
            1,
            PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous,
            4096,
            4096
        )

    let work =
        Task.Run(fun () ->
            try
                pipe.WaitForConnection()
                script pipe
            with _ ->
                ())

    member _.Pipe: NamedPipeServerStream = pipe

    /// True when the script has run to its end.
    member _.Wait(timeoutMs: int) : bool = work.Wait timeoutMs

    interface IDisposable with
        member _.Dispose() = pipe.Dispose()

/// Reads one line from a stream, for scripted servers. null at the end of the stream.
let readLineFrom (stream: Stream) : string =
    let bytes = List<byte>()
    let one: byte[] = Array.zeroCreate 1
    let mutable go = true
    let mutable sawAny = false

    while go do
        let count = stream.Read(one, 0, 1)

        if count = 0 then
            go <- false
        elif one.[0] = 10uy then
            sawAny <- true
            go <- false
        else
            sawAny <- true
            bytes.Add one.[0]

    if sawAny then Encoding.UTF8.GetString(bytes.ToArray()) else null

let writeLineTo (stream: Stream) (text: string) : unit =
    let bytes = UTF8Encoding(false).GetBytes(text + "\n")
    stream.Write(bytes, 0, bytes.Length)
    stream.Flush()

// ---- Windows PowerShell 5.1 as a client process ----------------------------------------------

let powerShellPath: string =
    Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe")

/// Where the build puts the client script and its test driver.
let scriptFolder: string = Path.Combine(AppContext.BaseDirectory, "ps")

/// Windows PowerShell 5.1 running the scenario driver next to the client script. Killed when
/// disposed, if still running.
type PowerShellRun(pipeName: string, scenario: string, extraArguments: string) =
    let gate = obj ()
    let output = List<string>()
    let errors = List<string>()

    let startInfo =
        ProcessStartInfo(
            powerShellPath,
            sprintf
                "-NoLogo -NoProfile -NonInteractive -ExecutionPolicy Bypass -File \"%s\" -PipeName %s -Scenario %s %s"
                (Path.Combine(scriptFolder, "Run-UplinkClientScenario.ps1"))
                pipeName
                scenario
                extraArguments,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        )

    let child = new Process(StartInfo = startInfo)

    let collect (target: List<string>) (line: string) =
        if not (isNull line) then
            lock gate (fun () ->
                target.Add line
                Monitor.PulseAll gate)

    do
        child.OutputDataReceived.Add(fun data -> collect output data.Data)
        child.ErrorDataReceived.Add(fun data -> collect errors data.Data)
        child.Start() |> ignore
        child.StandardInput.Close()
        child.BeginOutputReadLine()
        child.BeginErrorReadLine()

    new(pipeName: string, scenario: string) = new PowerShellRun(pipeName, scenario, "")

    member _.ProcessId: int = child.Id
    member _.Output: string list = lock gate (fun () -> List.ofSeq output)
    member _.Errors: string list = lock gate (fun () -> List.ofSeq errors)
    member _.HasExited: bool = child.HasExited

    /// Everything the process printed, for the message of a failed assertion.
    member this.Transcript: string =
        String.Join("\n", this.Output @ (this.Errors |> List.map (fun line -> "stderr: " + line)))

    member _.WaitForLine(wanted: string -> bool, timeoutMs: int) : bool =
        lock gate (fun () ->
            let clock = Stopwatch.StartNew()
            let mutable found = output.Exists(Predicate wanted)

            while not found && clock.ElapsedMilliseconds < int64 timeoutMs do
                Monitor.Wait(gate, max 1 (timeoutMs - int clock.ElapsedMilliseconds)) |> ignore
                found <- output.Exists(Predicate wanted)

            found)

    /// The exit code, or None when the process is still running after the time given.
    member _.WaitForExit(timeoutMs: int) : int option =
        if child.WaitForExit timeoutMs then
            // Lets the last lines of output arrive; with a limit, should anything hold the streams.
            Task.Run(fun () -> child.WaitForExit()).Wait 10000 |> ignore
            Some child.ExitCode
        else
            None

    member _.Kill() : unit =
        try
            child.Kill true
        with _ ->
            ()

    /// True when a line "key: value..." was printed.
    member this.HasLine(key: string) : bool =
        this.Output |> List.exists (fun line -> line.StartsWith(key + ": ", StringComparison.Ordinal))

    /// The value of the first printed line "key: value...".
    member this.Line(key: string) : string =
        match this.Output |> List.tryFind (fun line -> line.StartsWith(key + ": ", StringComparison.Ordinal)) with
        | Some line -> line.Substring(key.Length + 2)
        | None -> failwithf "the script printed no '%s' line. Output:\n%s" key this.Transcript

    /// The values of every printed line "key: value...", in order.
    member this.LinesOf(key: string) : string list =
        this.Output
        |> List.filter (fun line -> line.StartsWith(key + ": ", StringComparison.Ordinal))
        |> List.map (fun line -> line.Substring(key.Length + 2))

    interface IDisposable with
        member this.Dispose() =
            try
                if not child.HasExited then
                    this.Kill()
                    child.WaitForExit 5000 |> ignore
            with _ ->
                ()

            child.Dispose()

/// Starts the scenario driver; the process is killed when the test ends.
let startPowerShell (scope: Scope) (pipeName: string) (scenario: string) (extraArguments: string) : PowerShellRun =
    scope.Use(new PowerShellRun(pipeName, scenario, extraArguments))
