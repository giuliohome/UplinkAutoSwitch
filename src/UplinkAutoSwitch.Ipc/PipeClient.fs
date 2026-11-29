namespace UplinkAutoSwitch.Ipc

open System
open System.Diagnostics
open System.IO.Pipes
open System.Security.Principal
open System.Text
open System.Threading
open System.Threading.Tasks
open UplinkAutoSwitch

/// Why a request got no answer from the service.
[<RequireQualifiedAccess>]
type PipeClientError =
    /// No pipe with that name: the service is not running.
    | NotRunning
    /// The pipe exists, but no connection became free or no answer arrived within the time given.
    | Timeout
    /// The caller is not admitted on the pipe.
    | AccessDenied
    /// The connection ended before the answer arrived.
    | Disconnected
    /// Anything else, described: an answer that cannot be read, an unexpected I/O error.
    | Protocol of string

module PipeClientError =
    let describe (error: PipeClientError) : string =
        match error with
        | PipeClientError.NotRunning -> "the service is not running (no pipe with that name)"
        | PipeClientError.Timeout -> "the service did not answer in time"
        | PipeClientError.AccessDenied -> "access to the service was denied"
        | PipeClientError.Disconnected -> "the service closed the connection before answering"
        | PipeClientError.Protocol detail -> detail

type internal WriteOutcome =
    | Written
    | WriteTimedOut
    /// The server end is closed.
    | WriteFailed

/// Why an attempt to connect gave no connection.
type internal ConnectFailure =
    /// No instance of the pipe was free within the time of the attempt.
    | NoFreeInstance
    | Denied
    | ConnectFailed of string

module internal Waits =
    let private longest = TimeSpan.FromDays 1.0

    /// A span the wait primitives accept: never negative, never endless.
    let clamp (span: TimeSpan) : TimeSpan =
        if span <= TimeSpan.Zero then TimeSpan.Zero
        elif span > longest then longest
        else span

/// A connection to the service that stays open: one session on the server, which ends when this
/// is disposed or the process exits. Requests are numbered, so the late answer to a request that
/// timed out is never taken for the answer to the next one.
[<Sealed>]
type PipeClientSession private (pipe: NamedPipeClientStream) =
    static let utf8 = UTF8Encoding(false)

    /// Answers are a few kilobytes: this only bounds what a wrong server can make the client keep.
    static let maxAnswerChars = 1048576

    /// Time given to a server that closed the connection to have left a line saying why.
    static let lastLineWait = TimeSpan.FromSeconds 1.0

    /// Longest single wait for a free instance of the pipe while connecting.
    static let connectSlice = TimeSpan.FromMilliseconds 250.0

    let gate = obj ()
    let reader = LineReader(pipe, maxAnswerChars)
    let mutable pending: Task<LineRead> = null
    let mutable nextId = 0

    [<VolatileField>]
    let mutable closed = false

    let close () =
        closed <- true

        try
            pipe.Dispose()
        with _ ->
            ()

        // A read left pending ends with the pipe; nobody waits for it any more.
        let stale = pending

        if not (isNull stale) then
            stale.ContinueWith(
                (fun (read: Task<LineRead>) -> read.Exception |> ignore),
                TaskContinuationOptions.OnlyOnFaulted
            )
            |> ignore

    /// The next line from the server, waiting at most limit. None when nothing came: the read
    /// stays pending and the next call resumes it, so no line is ever lost to a timeout.
    let nextLine (limit: TimeSpan) : LineRead option =
        if isNull pending then
            pending <- reader.ReadAsync CancellationToken.None

        let finished =
            try
                pending.Wait(Waits.clamp limit)
            with _ ->
                true

        if not finished then
            None
        else
            let completed = pending
            pending <- null

            if completed.IsCompletedSuccessfully then
                Some completed.Result
            else
                // A failed read: the connection is of no use any more.
                Some EndOfStream

    let write (bytes: byte[]) (limit: TimeSpan) : WriteOutcome =
        try
            use cancel = new CancellationTokenSource(Waits.clamp limit)
            pipe.WriteAsync(ReadOnlyMemory<byte>(bytes), cancel.Token).AsTask().GetAwaiter().GetResult()
            Written
        with
        | :? OperationCanceledException -> WriteTimedOut
        | _ -> WriteFailed

    let decode (text: string) : Result<Response, string> =
        try
            Protocol.decodeResponse text
        with ex ->
            Error ex.Message

    let idOf (text: string) : int option =
        try
            Protocol.messageId text
        with _ ->
            None

    /// Waits for the answer to request id. A line with another number is the late answer to an
    /// earlier request and is skipped; a line without a number is about the connection itself.
    let rec awaitAnswer (id: int) (remaining: unit -> TimeSpan) : Result<Response, PipeClientError> =
        match nextLine (remaining ()) with
        | None -> Error PipeClientError.Timeout
        | Some EndOfStream ->
            close ()
            Error PipeClientError.Disconnected
        | Some TooLong ->
            close ()
            Error(PipeClientError.Protocol(sprintf "the answer is longer than %d characters" maxAnswerChars))
        | Some(Line text) when String.IsNullOrWhiteSpace text -> awaitAnswer id remaining
        | Some(Line text) ->
            match idOf text with
            | Some other when other <> id -> awaitAnswer id remaining
            | _ ->
                match decode text with
                | Ok response -> Ok response
                | Error message -> Error(PipeClientError.Protocol message)

    /// After a failed write: a server that refuses a connection writes one line, without a
    /// number, and closes. That line can still be read and says why.
    let lastLine () : Response option =
        let clock = Stopwatch.StartNew()

        let rec look () : Response option =
            match nextLine (lastLineWait - clock.Elapsed) with
            | Some(Line text) ->
                match idOf text, decode text with
                | None, Ok response -> Some response
                | _ -> look ()
            | _ -> None

        look ()

    /// One attempt to connect, waiting at most wait for a free instance of the pipe.
    static let connectOnce (pipeName: string) (wait: TimeSpan) : Result<NamedPipeClientStream, ConnectFailure> =
        let mutable pipe: NamedPipeClientStream = null

        try
            // Identification: the server learns who is calling but cannot act in the caller's
            // name. Asynchronous: otherwise a write waits behind the read that is pending.
            pipe <-
                new NamedPipeClientStream(
                    ".",
                    pipeName,
                    PipeDirection.InOut,
                    PipeOptions.Asynchronous,
                    TokenImpersonationLevel.Identification
                )

            pipe.Connect(max 1 (int wait.TotalMilliseconds))
            Ok pipe
        with ex ->
            if not (isNull pipe) then
                pipe.Dispose()

            match ex with
            | :? TimeoutException -> Error NoFreeInstance
            | :? UnauthorizedAccessException -> Error Denied
            | other -> Error(ConnectFailed other.Message)

    /// Connects. NotRunning when no pipe has that name, Timeout when the pipe exists but no
    /// instance became free in time, AccessDenied when the caller is not admitted.
    static member Open(pipeName: string, timeout: TimeSpan) : Result<PipeClientSession, PipeClientError> =
        if String.IsNullOrWhiteSpace pipeName then
            Error(PipeClientError.Protocol "the pipe name is empty")
        else
            let clock = Stopwatch.StartNew()
            let limit = Waits.clamp timeout

            // Connect alone ends in the same timeout for a missing pipe and for a busy one, and
            // only when its whole time has passed. So: look whether the pipe exists, wait a short
            // while for a free instance, look again. A service that is not running, or that stops
            // meanwhile, is reported at once instead of being waited for.
            let rec attempt () : Result<PipeClientSession, PipeClientError> =
                if not (Native.pipeExists pipeName) then
                    Error PipeClientError.NotRunning
                else
                    let left = limit - clock.Elapsed
                    let wait = if left < connectSlice then left else connectSlice

                    match connectOnce pipeName wait with
                    | Ok pipe -> Ok(new PipeClientSession(pipe))
                    | Error NoFreeInstance when clock.Elapsed < limit -> attempt ()
                    | Error NoFreeInstance ->
                        if Native.pipeExists pipeName then
                            Error PipeClientError.Timeout
                        else
                            Error PipeClientError.NotRunning
                    | Error Denied -> Error PipeClientError.AccessDenied
                    | Error(ConnectFailed detail) ->
                        Error(PipeClientError.Protocol(sprintf "cannot connect to the pipe '%s': %s" pipeName detail))

            attempt ()

    /// Sends a request and waits for its answer for at most timeout. After a Timeout the session
    /// stays usable: the request may still complete on the server, and its late answer is dropped.
    member _.Send(request: Request, timeout: TimeSpan) : Result<Response, PipeClientError> =
        lock gate (fun () ->
            if closed then
                Error PipeClientError.Disconnected
            elif timeout <= TimeSpan.Zero then
                Error PipeClientError.Timeout
            else
                let clock = Stopwatch.StartNew()
                let remaining () : TimeSpan = timeout - clock.Elapsed
                nextId <- nextId + 1
                let id = nextId
                let bytes = utf8.GetBytes(Protocol.encodeRequestWithId id request + "\n")

                match write bytes (remaining ()) with
                | Written -> awaitAnswer id remaining
                | WriteTimedOut ->
                    // Part of the line may be on its way: the connection cannot be trusted again.
                    close ()
                    Error PipeClientError.Timeout
                | WriteFailed ->
                    let answer = lastLine ()
                    close ()

                    match answer with
                    | Some response -> Ok response
                    | None -> Error PipeClientError.Disconnected)

    /// Process that owns the server end of the pipe, to check that it is the registered service.
    member _.ServerProcessId() : Result<int, string> =
        try
            Native.serverProcessId pipe.SafePipeHandle
        with ex ->
            Error(sprintf "the server process cannot be read: %s" ex.Message)

    interface IDisposable with
        member _.Dispose() = close ()

/// Client end of the control channel, for the command line and for tests.
module PipeClient =
    /// Opens a connection that stays open until it is disposed.
    let openSession (pipeName: string) (timeout: TimeSpan) : Result<PipeClientSession, PipeClientError> =
        PipeClientSession.Open(pipeName, timeout)

    /// One connection, one request, one answer, close. The timeout covers all of it.
    let request (pipeName: string) (timeout: TimeSpan) (request: Request) : Result<Response, PipeClientError> =
        let clock = Stopwatch.StartNew()

        match PipeClientSession.Open(pipeName, timeout) with
        | Error error -> Error error
        | Ok session ->
            use opened = session
            opened.Send(request, timeout - clock.Elapsed)

    /// Process that owns the server end of an open session.
    let serverProcessId (session: PipeClientSession) : Result<int, string> = session.ServerProcessId()
