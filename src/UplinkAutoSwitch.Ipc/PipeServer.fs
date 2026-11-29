namespace UplinkAutoSwitch.Ipc

open System
open System.Collections.Generic
open System.Diagnostics
open System.IO.Pipes
open System.Text
open System.Threading
open System.Threading.Channels
open System.Threading.Tasks
open UplinkAutoSwitch

/// Why the read pump of a session stopped.
type internal PumpEnd =
    | StillReading
    | ClientClosed
    /// The server is stopping, or the session is being closed.
    | ReadStopped
    | ReadFailed of string
    | LineTooLong
    /// More requests waiting behind the one being handled than a client may queue.
    | QueueOverflow

/// Why a session ended.
type internal SessionEnd =
    /// The ordinary end: the client closed its side.
    | ClientLeft
    /// The client closed its side before the server could ask who it was: what it had sent was
    /// not started, because nothing is started for a client that was never identified.
    | ClientLeftUnserved of requests: int
    | ServerStopping
    | NoFirstRequest of seconds: float
    | LineOverLimit of limit: int
    | TooManyQueued of limit: int
    | Unidentified of string
    | ReadError of string
    | Unexpected of string

module internal SessionEnd =
    /// Kind of log line, for the limiter.
    let kind (ending: SessionEnd) : string =
        match ending with
        | ClientLeft -> "left"
        | ClientLeftUnserved _ -> "left-unserved"
        | ServerStopping -> "stopping"
        | NoFirstRequest _ -> "idle"
        | LineOverLimit _ -> "too-long"
        | TooManyQueued _ -> "overflow"
        | Unidentified _ -> "unidentified"
        | ReadError _ -> "read"
        | Unexpected _ -> "unexpected"

    let text (ending: SessionEnd) : string =
        match ending with
        | ClientLeft -> "the client closed the connection"
        | ClientLeftUnserved requests ->
            sprintf
                "the client closed the connection before it could be identified; %d request(s) it had sent were not started"
                requests
        | ServerStopping -> "the server is stopping"
        | NoFirstRequest seconds -> sprintf "no request received within %g s" seconds
        | LineOverLimit limit -> sprintf "request line longer than %d characters" limit
        | TooManyQueued limit -> sprintf "more than %d requests waiting for an answer" limit
        | Unidentified reason -> sprintf "the client cannot be identified (%s)" reason
        | ReadError reason -> sprintf "reading failed (%s)" reason
        | Unexpected reason -> sprintf "unexpected error (%s)" reason

/// What a listening pipe instance produced.
type internal Accepted =
    | Connected
    | Cancelled
    /// A client connected to the instance and closed it before the server began to serve it.
    | ClientGone
    | Failed of string

type internal ServerState =
    | NotStarted
    | Running
    | Stopped

/// Keeps a misbehaving client from flooding the log: a few lines of each kind per window; the
/// rest are counted, and the count goes into the next line of that kind.
[<Sealed>]
type internal LogLimiter(linesPerWindow: int, windowSeconds: float) =
    let gate = obj ()
    let clock = Stopwatch.StartNew()
    // kind -> start of its window, lines written in it, lines dropped in it
    let kinds = Dictionary<string, float * int * int>()

    /// None: drop the line. Some n: write it; n earlier lines of this kind were dropped.
    member _.Admit(kind: string) : int option =
        lock gate (fun () ->
            let now = clock.Elapsed.TotalSeconds

            match kinds.TryGetValue kind with
            | true, (start, written, dropped) when now - start < windowSeconds ->
                if written < linesPerWindow then
                    kinds.[kind] <- (start, written + 1, dropped)
                    Some 0
                else
                    kinds.[kind] <- (start, written, dropped + 1)
                    None
            | true, (_, _, dropped) ->
                kinds.[kind] <- (now, 1, 0)
                Some dropped
            | _ ->
                kinds.[kind] <- (now, 1, 0)
                Some 0)

/// One connection. Its fields are written by the two tasks of the session only (the read pump
/// and the loop that handles requests); PipeServer.Stop uses the two cancellation sources.
[<Sealed>]
type internal Session(id: int, pipe: NamedPipeServerStream) =
    // Neither source is linked to another or has a timer, so they need no Dispose.
    let reading = new CancellationTokenSource()
    let writing = new CancellationTokenSource()
    let opened = Stopwatch.StartNew()

    let clientProcess =
        try
            Native.clientProcessId pipe.SafePipeHandle
        with _ ->
            None

    [<VolatileField>]
    let mutable pumpEnd = StillReading

    [<VolatileField>]
    let mutable running = ""

    [<VolatileField>]
    let mutable identity: ClientIdentity option = None

    [<VolatileField>]
    let mutable requests = 0

    let mutable writeFailed = false

    member _.Id: int = id
    member _.Pipe: NamedPipeServerStream = pipe
    member _.ReadingToken: CancellationToken = reading.Token
    member _.WritingToken: CancellationToken = writing.Token
    member _.OpenSeconds: float = opened.Elapsed.TotalSeconds

    member _.PumpEnd
        with get (): PumpEnd = pumpEnd
        and set (value: PumpEnd) = pumpEnd <- value

    /// Command being handled right now; "" between requests.
    member _.Running
        with get (): string = running
        and set (value: string) = running <- value

    member _.Identity
        with get (): ClientIdentity option = identity
        and set (value: ClientIdentity option) = identity <- value

    /// Request lines taken from the queue so far.
    member _.Requests
        with get (): int = requests
        and set (value: int) = requests <- value

    /// True the first time only: one log line per session is enough.
    member _.NoteWriteFailure() : bool =
        if writeFailed then
            false
        else
            writeFailed <- true
            true

    /// "session 3 (DESKTOP\alice S-1-5-21-..., pid 1234)" once the client is known.
    member _.Label: string =
        let processText =
            match clientProcess with
            | Some processId -> sprintf "pid %d" processId
            | None -> "pid unknown"

        match identity with
        | Some who -> sprintf "session %d (%s %s, %s)" id who.Name who.Sid processText
        | None -> sprintf "session %d (%s)" id processText

    /// Stops the pending read; requests already received stay queued.
    member _.StopReading() : unit =
        try
            reading.Cancel()
        with _ ->
            ()

    /// Stops the pending read and a write that waits for the client to read.
    member this.Abort() : unit =
        this.StopReading()

        try
            writing.Cancel()
        with _ ->
            ()

/// Server end of the control channel (DESIGN.md, section 7): a named pipe carrying one JSON
/// line per message. One connection is one session; every request goes to the handler together
/// with the identity of the client and the number of its session, and the handler is told when
/// the session ends.
///
/// Who is served: the accounts on the access control list of the pipe (PipeAcl), and only when
/// they open it on this computer. A connection that comes in through the network is refused.
///
/// What the handler can rely on:
/// - session numbers start at 1, grow with every connection served and are never used twice;
/// - the requests of a session are handed over one at a time, in the order they were sent;
/// - SessionClosed comes exactly once for every session, after its last request has completed,
///   and no request of that session follows it;
/// - every request a client sent in full is handed over, also when the client has left
///   meanwhile: its last word (a cancellation sent just before it goes) is not lost, and a
///   request that is running cannot be taken back anyway. The session ends after them.
///   IsClientConnected tells whether the client of a session is still there. Not handed over:
///   what still waits when the server stops, what waits behind a client's request when it has
///   piled up more than the server lets wait, and what a client sent before leaving if it left
///   before the server could ask who it was.
///
/// The server never touches the engine itself and holds no lock while it calls the handler or
/// the log function.
[<Sealed>]
type PipeServer(options: PipeServerOptions, handler: IRequestHandler, log: string -> unit) =
    static let bufferSize = 4096

    /// Requests of one connection that may wait behind the one being handled.
    static let queuedRequests = 16

    /// Pause before trying again to create a pipe instance that could not be created.
    static let retryDelay = TimeSpan.FromMilliseconds 250.0

    /// Time allowed to the line written just before the server closes a connection.
    static let lastLineTimeout = TimeSpan.FromSeconds 2.0

    static let defaultStopTimeout = TimeSpan.FromSeconds 2.0

    /// When the server stops: time given to an answer that is being written to be taken.
    static let writeGrace = TimeSpan.FromMilliseconds 250.0
    static let utf8 = UTF8Encoding(false)

    /// ERROR_NO_DATA as an HRESULT: ConnectNamedPipe on an instance whose client came and went.
    static let pipeClosingResult = 0x800700E8

    let gate = obj ()
    // Never disposed: sessions may still look at it after Stop has returned.
    let stopSource = new CancellationTokenSource()
    // Set while no session is unfinished.
    let drained = new ManualResetEventSlim(true)
    // Every pipe instance this server holds: the listening one and those of the connections.
    let live = HashSet<NamedPipeServerStream>(HashIdentity.Reference)
    let sessions = Dictionary<int, Session>()
    let limiter = LogLimiter(5, 60.0)
    let mutable state = NotStarted
    let mutable security: PipeSecurity = null
    let mutable aclSddl = ""
    let mutable nextSession = 0
    let mutable unfinished = 0
    let mutable acceptLoop: Task = Task.CompletedTask
    let mutable createError = ""

    let describe (error: exn) : string =
        let inner =
            match error with
            | :? AggregateException as aggregate when not (isNull aggregate.InnerException) -> aggregate.InnerException
            | other -> other

        sprintf "%s: %s" (inner.GetType().Name) inner.Message

    let say (message: string) =
        try
            log ("PIPE: " + message)
        with _ ->
            ()

    /// For lines a client can cause as often as it likes.
    let sayLimited (kind: string) (message: string) =
        match limiter.Admit kind with
        | None -> ()
        | Some 0 -> say message
        | Some dropped -> say (sprintf "%s (%d similar lines were not logged)" message dropped)

    let encode (id: int option) (response: Response) : string =
        try
            Protocol.encodeResponseWithId id response
        with ex ->
            Protocol.encodeResponseWithId
                id
                (Response.error ResponseCode.Internal (sprintf "the answer could not be encoded: %s" ex.Message))

    // ---- pipe instances ----------------------------------------------------------------

    let createInstance (first: bool) : NamedPipeServerStream =
        // Asynchronous: a pending read and a write must coexist on one handle.
        // FirstPipeInstance: fails if any instance of the name exists, whoever created it.
        let pipeOptions =
            if first then
                PipeOptions.Asynchronous ||| PipeOptions.FirstPipeInstance
            else
                PipeOptions.Asynchronous

        // The buffers must not be left at zero: a write to a pipe without buffer completes only
        // when the other end reads it.
        NamedPipeServerStreamAcl.Create(
            options.PipeName,
            PipeDirection.InOut,
            NamedPipeServerStream.MaxAllowedServerInstances,
            PipeTransmissionMode.Byte,
            pipeOptions,
            bufferSize,
            bufferSize,
            security
        )

    /// Closes a pipe instance. What was written to it stays readable by the client: the server
    /// never calls Disconnect, which would discard it.
    let release (pipe: NamedPipeServerStream) =
        lock gate (fun () ->
            try
                pipe.Dispose()
            with _ ->
                ()

            live.Remove pipe |> ignore)

    /// A new instance to listen on, or null when it cannot be created; the reason is logged
    /// when it changes.
    let addInstance () : NamedPipeServerStream =
        let created, report =
            lock gate (fun () ->
                if state <> Running then
                    null, ""
                else
                    try
                        // The access control list belongs to the name and lives as long as one
                        // instance does. Holding none, this server does not own the name any
                        // more and has to take it again exclusively.
                        let pipe = createInstance (live.Count = 0)
                        live.Add pipe |> ignore
                        let recovered = createError <> ""
                        createError <- ""
                        pipe, (if recovered then "pipe instances can be created again." else "")
                    with ex ->
                        let text = describe ex

                        if text = createError then
                            null, ""
                        else
                            createError <- text
                            null, sprintf "ERROR: cannot create a pipe instance: %s" text)

        if report <> "" then
            say report

        created

    // ---- writing -----------------------------------------------------------------------

    // Everything written to the pipe of a session is written by the loop that handles its
    // requests, one line after the other: the writes of a connection never overlap.

    /// Writes one answer. Never throws: a client that is gone is just a session about to close.
    let send (session: Session) (line: string) : Task<bool> =
        task {
            if session.PumpEnd = ClientClosed then
                // Nobody is there to read it.
                return false
            else
                try
                    let bytes = utf8.GetBytes(line + "\n")
                    do! session.Pipe.WriteAsync(ReadOnlyMemory<byte>(bytes), session.WritingToken)
                    do! session.Pipe.FlushAsync()
                    return true
                with ex ->
                    if session.PumpEnd = StillReading && session.NoteWriteFailure() then
                        sayLimited
                            "write"
                            (sprintf "%s: an answer could not be written: %s" session.Label (describe ex))

                    return false
        }

    /// Writes the line after which the server closes the connection, without waiting long for
    /// a client that does not read. Never throws.
    let sendLast (pipe: NamedPipeServerStream) (line: string) : Task =
        task {
            try
                use limit = new CancellationTokenSource(lastLineTimeout)
                let bytes = utf8.GetBytes(line + "\n")
                do! pipe.WriteAsync(ReadOnlyMemory<byte>(bytes), limit.Token)
                do! pipe.FlushAsync()
            with _ ->
                ()
        }

    // ---- one session -------------------------------------------------------------------

    let readNext (reader: LineReader) (session: Session) : Task<Result<LineRead, PumpEnd>> =
        task {
            try
                let! read = reader.ReadAsync session.ReadingToken
                return Ok read
            with
            | :? OperationCanceledException -> return Error ReadStopped
            | ex -> return Error(ReadFailed(describe ex))
        }

    /// Always has a read pending, so a client that closes or dies is noticed at once, also while
    /// a request is being handled. Complete lines go to the queue of the session. Never throws.
    let pump (session: Session) (queue: Channel<string>) : Task =
        task {
            let mutable ending = StillReading

            try
                let reader = LineReader(session.Pipe, options.MaxLineChars)

                while ending = StillReading do
                    let! next = readNext reader session

                    match next with
                    | Ok(Line text) ->
                        if not (queue.Writer.TryWrite text) then
                            ending <- QueueOverflow
                    | Ok TooLong -> ending <- LineTooLong
                    | Ok EndOfStream -> ending <- ClientClosed
                    | Error stop -> ending <- stop
            with ex ->
                ending <- ReadFailed(describe ex)

            let busyWith = session.Running

            match ending with
            | ClientClosed
            | ReadFailed _ when busyWith <> "" ->
                sayLimited
                    "left-busy"
                    (sprintf
                        "%s: the client left while '%s' was still running; the session ends when what it sent has completed."
                        session.Label
                        busyWith)
            | _ -> ()

            // In this order: whoever sees the queue complete finds the reason already there.
            session.PumpEnd <- ending
            queue.Writer.TryComplete() |> ignore
        }

    /// Hands a request to the handler. Never throws: a handler that fails gives an error answer.
    let invoke (session: Session) (who: ClientIdentity) (request: Request) : Task<Response> =
        task {
            try
                let pending = handler.HandleAsync(who, session.Id, request)

                if isNull pending then
                    return Response.error ResponseCode.Internal "the request handler returned nothing."
                else
                    let! response = pending

                    if obj.ReferenceEquals(response, null) then
                        return Response.error ResponseCode.Internal "the request handler returned nothing."
                    else
                        return response
            with ex ->
                let text = describe ex

                sayLimited
                    "handler"
                    (sprintf "ERROR: %s: '%s' failed: %s" session.Label (Protocol.commandName request) text)

                return Response.error ResponseCode.Internal (sprintf "the request failed: %s" text)
        }

    /// True once the client has closed its side, as far as this end has seen.
    let clientGone (session: Session) : bool =
        match session.PumpEnd with
        | ClientClosed
        | ReadFailed _ -> true
        | _ ->
            // The stream knows it before the pump has said so.
            try
                not session.Pipe.IsConnected
            with _ ->
                true

    /// One request line. None to go on, or why the connection has to be closed.
    let handleLine (session: Session) (line: string) : Task<SessionEnd option> =
        task {
            let id =
                try
                    Protocol.messageId line
                with _ ->
                    None

            session.Requests <- session.Requests + 1

            // Once per connection, and only now: impersonation needs something read from the pipe.
            let identified =
                match session.Identity with
                | Some who -> Ok who
                | None ->
                    match ClientIdentification.identify session.Pipe with
                    | Ok who ->
                        session.Identity <- Some who
                        Ok who
                    | Error reason -> Error reason

            match identified with
            | Error _ when stopSource.IsCancellationRequested -> return Some ServerStopping
            | Error _ when clientGone session ->
                // Asked too late: a client that has closed its side cannot be identified any more.
                // Its request is not started, and nobody is left to be told so.
                return Some(ClientLeftUnserved 1)
            | Error reason ->
                let refusal = Response.error ResponseCode.Unauthorized "cannot identify the client"
                do! sendLast session.Pipe (encode id refusal)
                return Some(Unidentified reason)
            | Ok who ->
                let decoded =
                    try
                        Protocol.decodeRequest line
                    with ex ->
                        Error(sprintf "the request cannot be read: %s" ex.Message)

                match decoded with
                | Error message ->
                    sayLimited "bad-request" (sprintf "%s: bad request: %s" session.Label message)
                    let! _ = send session (encode id (Response.error ResponseCode.BadRequest message))
                    return None
                | Ok request ->
                    session.Running <- Protocol.commandName request
                    let! response = invoke session who request
                    session.Running <- ""
                    let! _ = send session (encode id response)
                    return None
        }

    /// False when no request line arrived within the time allowed for the first one.
    let waitFirst (queue: Channel<string>) : Task<bool> =
        task {
            use limit = new CancellationTokenSource(TimeSpan.FromSeconds options.FirstRequestTimeoutSeconds)

            try
                // True for a line, false for a queue that ended without one: both go on.
                let! _ = queue.Reader.WaitToReadAsync limit.Token
                return true
            with :? OperationCanceledException ->
                return false
        }

    /// Tells the client why the server closes the connection.
    let sendEnd (session: Session) (ending: SessionEnd) : Task =
        sendLast session.Pipe (encode None (Response.error ResponseCode.BadRequest (SessionEnd.text ending)))

    /// The pump has stopped and everything it queued has been handled: why, and with which last
    /// word to the client.
    let endAfterPump (session: Session) : Task<SessionEnd> =
        task {
            match session.PumpEnd with
            | LineTooLong ->
                let tooLong = LineOverLimit options.MaxLineChars
                do! sendEnd session tooLong
                return tooLong
            | QueueOverflow ->
                let overflow = TooManyQueued queuedRequests
                do! sendEnd session overflow
                return overflow
            | ClientClosed -> return ClientLeft
            | ReadFailed reason -> return ReadError reason
            | ReadStopped
            | StillReading -> return ServerStopping
        }

    /// Handles the requests of a connection strictly in order. Returns why the connection ends.
    let serve (session: Session) (queue: Channel<string>) : Task<SessionEnd> =
        task {
            let mutable ending: SessionEnd option = None
            // Only the first request has a time limit: afterwards a session may stay open for
            // hours with nothing to say (the last prompt of a shutdown script).
            let! started = waitFirst queue

            if not started then
                let idle = NoFirstRequest options.FirstRequestTimeoutSeconds
                do! sendEnd session idle
                ending <- Some idle

            while ending.IsNone do
                let! available = queue.Reader.WaitToReadAsync()

                if not available then
                    let! last = endAfterPump session
                    ending <- Some last
                else
                    match queue.Reader.TryRead() with
                    | true, line ->
                        if stopSource.IsCancellationRequested then
                            // Nothing new is started while the server stops.
                            ending <- Some ServerStopping
                        elif session.PumpEnd = QueueOverflow then
                            // The client sent more than it may: what it queued is not started.
                            let! last = endAfterPump session
                            ending <- Some last
                        else
                            // Also when the client has left meanwhile: what it sent in full is
                            // carried out, in order. Its last word is often a cancellation, sent
                            // just before it went, and must not be lost.
                            let! stop = handleLine session line

                            ending <-
                                match stop with
                                | Some(ClientLeftUnserved requests) ->
                                    Some(ClientLeftUnserved(requests + queue.Reader.Count))
                                | other -> other
                    | _ -> ()

            return (ending |> Option.defaultValue ServerStopping)
        }

    let serveGuarded (session: Session) (queue: Channel<string>) : Task<SessionEnd> =
        task {
            try
                return! serve session queue
            with ex ->
                return Unexpected(describe ex)
        }

    /// The whole life of a connection. The handler hears of its end exactly once, after the last
    /// request of the connection has been answered or its answer given up.
    let runSession (session: Session) : Task =
        task {
            let mutable ending = Unexpected "the session did not run"

            try
                let queueOptions =
                    BoundedChannelOptions(queuedRequests, SingleReader = true, SingleWriter = true)

                let queue = Channel.CreateBounded<string> queueOptions
                let reading = pump session queue
                let! served = serveGuarded session queue
                ending <- served
                session.Abort()
                release session.Pipe
                do! reading
            with ex ->
                ending <- Unexpected(describe ex)
                session.Abort()
                release session.Pipe

            // The slot is free before the handler hears of the end: whoever waits for that can
            // connect again at once.
            lock gate (fun () -> sessions.Remove session.Id |> ignore)

            try
                handler.SessionClosed session.Id
            with ex ->
                say (sprintf "ERROR: %s: the handler failed on the end of the session: %s" session.Label (describe ex))

            // An ordinary end leaves no line: the engine logs what the requests changed.
            if ending <> ClientLeft then
                sayLimited
                    (SessionEnd.kind ending)
                    (sprintf
                        "%s closed after %.1f s and %d request(s): %s."
                        session.Label
                        session.OpenSeconds
                        session.Requests
                        (SessionEnd.text ending))

            lock gate (fun () ->
                unfinished <- unfinished - 1

                if unfinished = 0 then
                    drained.Set())
        }

    // ---- accepting ---------------------------------------------------------------------

    /// One line of explanation, then the connection is closed.
    let refuse (pipe: NamedPipeServerStream) (code: string) (message: string) : Task =
        task {
            do! sendLast pipe (encode None (Response.error code message))
            release pipe
        }

    /// The computer a connection came from, when it came in through the network.
    let cameThroughNetwork (pipe: NamedPipeServerStream) : string option =
        try
            Native.remoteClientName pipe.SafePipeHandle
        with _ ->
            None

    let admit (pipe: NamedPipeServerStream) =
        // The channel is for the programs of this computer. The access control list alone would
        // also admit an allowed account that reaches the pipe through the file sharing of
        // Windows, from another computer or from this one. Such a connection never becomes a
        // session: it gets one line that says so and is closed.
        let origin = cameThroughNetwork pipe

        let decision =
            lock gate (fun () ->
                if state <> Running then
                    Error("refused", ResponseCode.Internal, "the service is stopping")
                elif origin.IsSome then
                    Error(
                        "remote",
                        ResponseCode.Unauthorized,
                        sprintf "connections through the network are not served (from '%s')" origin.Value
                    )
                elif sessions.Count >= options.MaxConnections then
                    Error(
                        "refused",
                        ResponseCode.Internal,
                        sprintf "too many connections (%d): try again later" options.MaxConnections
                    )
                else
                    nextSession <- nextSession + 1
                    let session = Session(nextSession, pipe)
                    sessions.Add(session.Id, session)
                    unfinished <- unfinished + 1
                    drained.Reset()
                    Ok session)

        match decision with
        | Ok session ->
            // On a task of its own: a handler that blocks its caller holds up this connection
            // only, never the loop that accepts the others.
            Task.Run(Func<Task>(fun () -> runSession session)) |> ignore
        | Error(kind, code, message) ->
            sayLimited kind (sprintf "connection refused: %s." message)
            Task.Run(Func<Task>(fun () -> refuse pipe code message)) |> ignore

    /// Never throws: whatever goes wrong with one connection, the accept loop goes on.
    let admitGuarded (pipe: NamedPipeServerStream) =
        try
            admit pipe
        with ex ->
            say (sprintf "ERROR: a connection could not be admitted: %s" (describe ex))
            release pipe

    let waitForClient (pipe: NamedPipeServerStream) : Task<Accepted> =
        task {
            try
                // Never back on the context of whoever started the wait: Start begins the first one.
                do! pipe.WaitForConnectionAsync(stopSource.Token).ConfigureAwait false
                return Connected
            with
            | :? OperationCanceledException -> return Cancelled
            | :? System.IO.IOException as ex when ex.HResult = pipeClosingResult -> return ClientGone
            | ex -> return Failed(describe ex)
        }

    /// A new instance that is already waiting for its client, or null. Creating the instance
    /// and starting to wait on it are one step: a client can connect to an instance as soon as
    /// it exists.
    let listenOnNew () : NamedPipeServerStream * Task<Accepted> =
        let pipe = addInstance ()

        if isNull pipe then
            null, Task.FromResult Cancelled
        else
            pipe, waitForClient pipe

    let pause (delay: TimeSpan) : Task =
        task {
            try
                do! Task.Delay(delay, stopSource.Token)
            with :? OperationCanceledException ->
                ()
        }

    /// Accepts connections until the server stops. There is always an instance for the next
    /// client before the one that just connected is served, and a failed instance is replaced
    /// before it is closed: while the server runs the name never disappears, so a client never
    /// mistakes a busy moment for a service that is not running.
    let listen (first: NamedPipeServerStream) (firstWait: Task<Accepted>) : Task =
        task {
            let mutable listening = first
            let mutable waiting = firstWait
            let mutable failures = 0

            while not stopSource.IsCancellationRequested do
                if isNull listening then
                    let pipe, wait = listenOnNew ()
                    listening <- pipe
                    waiting <- wait

                    if isNull listening then
                        do! pause retryDelay
                else
                    let! outcome = waiting
                    let previous = listening

                    match outcome with
                    | Connected ->
                        failures <- 0
                        let pipe, wait = listenOnNew ()
                        listening <- pipe
                        waiting <- wait
                        admitGuarded previous
                    | Cancelled ->
                        listening <- null
                        release previous
                    | ClientGone ->
                        // Like a connection that sent nothing: no session, nothing to report.
                        let pipe, wait = listenOnNew ()
                        listening <- pipe
                        waiting <- wait
                        release previous
                    | Failed message ->
                        failures <- failures + 1
                        sayLimited "accept" (sprintf "waiting for a connection failed: %s" message)
                        let pipe, wait = listenOnNew ()
                        listening <- pipe
                        waiting <- wait
                        release previous

                        if failures > 1 then
                            do! pause retryDelay

            if not (isNull listening) then
                release listening
        }

    let listenGuarded (first: NamedPipeServerStream) (firstWait: Task<Accepted>) : Task =
        task {
            try
                do! listen first firstWait
            with ex ->
                say (sprintf "ERROR: the pipe server stopped accepting connections: %s" (describe ex))
        }

    // ---- public surface ----------------------------------------------------------------

    /// Creates the pipe and starts accepting connections. Error when the options are unusable,
    /// when the name is already taken by another process (the first instance is created
    /// exclusively), or when the access control list read back from the pipe is not the one
    /// asked for. After an Error nothing is listening.
    member _.Start() : Result<unit, string> =
        // Before any client can connect: see ClientIdentification.prepare.
        match ClientIdentification.prepare () with
        | Ok() -> ()
        | Error reason -> say (sprintf "ERROR: the identification of clients could not be prepared: %s" reason)

        let outcome =
            lock gate (fun () ->
                match state with
                | Running -> Error "the pipe server is already started."
                | Stopped -> Error "the pipe server has been stopped."
                | NotStarted ->
                    match PipeServerOptions.validate options with
                    | problem :: _ -> Error(sprintf "pipe options: %s." problem)
                    | [] ->
                        match PipeAcl.build options with
                        | Error message -> Error(sprintf "pipe options: %s." message)
                        | Ok wanted ->
                            security <- wanted

                            let created =
                                try
                                    Ok(createInstance true)
                                with
                                | :? UnauthorizedAccessException as ex ->
                                    Error(
                                        sprintf
                                            "the pipe name '%s' is already in use by another process, or creating it was denied: %s"
                                            options.PipeName
                                            ex.Message
                                    )
                                | ex -> Error(sprintf "the pipe '%s' cannot be created: %s" options.PipeName (describe ex))

                            match created with
                            | Error message -> Error message
                            | Ok first ->
                                let expected = PipeAcl.sddl wanted

                                // Read back from the pipe itself, not from the object handed to it.
                                let actual =
                                    try
                                        PipeAcl.sddl (first.GetAccessControl())
                                    with ex ->
                                        sprintf "unreadable (%s)" (describe ex)

                                if actual <> expected then
                                    first.Dispose()

                                    Error(
                                        sprintf
                                            "the pipe '%s' did not take its access control list: asked %s, found %s."
                                            options.PipeName
                                            expected
                                            actual
                                    )
                                else
                                    live.Add first |> ignore
                                    aclSddl <- actual
                                    state <- Running
                                    // The wait for the first client begins here, before Start
                                    // returns: begun later, on another thread, it could find that a
                                    // client had come and gone meanwhile, and that connection would
                                    // be lost.
                                    let firstWait = waitForClient first
                                    // On the thread pool, whatever thread calls Start: nothing the
                                    // server awaits ever comes back to the caller's context.
                                    acceptLoop <- Task.Run(Func<Task>(fun () -> listenGuarded first firstWait))
                                    Ok actual)

        match outcome with
        | Ok access ->
            say (
                sprintf
                    @"listening on \\.\pipe\%s; access %s; at most %d connections."
                    options.PipeName
                    access
                    options.MaxConnections
            )

            Ok()
        | Error message -> Error message

    /// Stops accepting and reading, lets a request in flight complete and be answered for at
    /// most the timeout, then closes every connection and releases the pipe name. Requests that
    /// were waiting are not started, and an answer that its client does not read is not waited
    /// for. The handler hears of the end of each session only after the last request of that
    /// session has completed: for a request still running when the timeout expires, that is
    /// after Stop has returned. True when every session has ended. Safe to call more than once.
    member _.Stop(timeout: TimeSpan) : bool =
        let previous, openSessions =
            lock gate (fun () ->
                let before = state
                state <- Stopped
                before, List.ofSeq sessions.Values)

        let clock = Stopwatch.StartNew()

        let remaining () : TimeSpan =
            let left = timeout - clock.Elapsed
            if left > TimeSpan.Zero then left else TimeSpan.Zero

        if previous = Running then
            say (sprintf "stopping; %d session(s) open." openSessions.Length)

        try
            stopSource.Cancel()
        with _ ->
            ()

        // No more requests are read; what a session is handling now may still be answered.
        for session in openSessions do
            session.StopReading()

        let accepted =
            try
                acceptLoop.Wait(remaining ())
            with _ ->
                true

        // A session that is not running a request has nothing to wait for. One that has not ended
        // within moments is writing an answer to a client that does not read it: that write is
        // cut short, so that only requests in flight make Stop wait.
        let left = remaining ()
        let quickly = drained.Wait(if left < writeGrace then left else writeGrace)

        if not quickly then
            let lingering = lock gate (fun () -> List.ofSeq sessions.Values)

            for session in lingering do
                if session.Running = "" then
                    session.Abort()

        let ended = quickly || drained.Wait(remaining ())

        // Whatever is still open is closed now, so that the name is free when Stop returns.
        let leftSessions, leftPipes =
            lock gate (fun () -> List.ofSeq sessions.Values, List.ofSeq live)

        for session in leftSessions do
            session.Abort()

        for pipe in leftPipes do
            release pipe

        if previous = Running then
            if ended then
                say "stopped."
            else
                say (sprintf "stopped; %d session(s) still waiting for a request to complete." leftSessions.Length)

        accepted && ended

    /// Stop, with a short time for a request in flight.
    member this.Stop() : unit =
        this.Stop(defaultStopTimeout) |> ignore

    /// Connections being served right now.
    member _.SessionCount: int = lock gate (fun () -> sessions.Count)

    /// True while the client of that session is connected, as far as the server has seen. False
    /// within moments of the client closing or dying, also while a request of that session is
    /// still running, and for a session that is over or never was. For a handler that wants to
    /// know, before it commits to something, whether anybody is still there to hear of it.
    member _.IsClientConnected(session: int) : bool =
        let found =
            lock gate (fun () ->
                match sessions.TryGetValue session with
                | true, current -> Some current
                | _ -> None)

        match found with
        | Some current -> not (clientGone current)
        | None -> false

    /// Access control list read back from the pipe at Start, in SDDL; "" before.
    member _.AclSddl: string = lock gate (fun () -> aclSddl)

    interface IDisposable with
        member this.Dispose() = this.Stop(defaultStopTimeout) |> ignore
