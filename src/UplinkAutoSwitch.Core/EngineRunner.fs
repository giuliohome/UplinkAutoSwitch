namespace UplinkAutoSwitch

open System
open System.Collections.Concurrent
open System.Diagnostics
open System.Threading
open System.Threading.Tasks

/// Owns the engine thread: one tick every tickSeconds, and the queued requests in between.
/// Everything that touches the engine goes through Submit, so the engine has a single caller.
type EngineRunner(engine: Engine, tickSeconds: float, onError: string -> unit) =
    // Each item: what to run on the engine thread, and how to fail it if the runner stops first.
    let queue = new BlockingCollection<(unit -> unit) * (unit -> unit)>()
    let stopping = new CancellationTokenSource()
    let clock = Stopwatch.StartNew()
    let mutable thread: Thread = null

    let report (message: string) =
        try
            onError message
        with _ ->
            ()

    let run () =
        let mutable nextTick = 0.0

        while not stopping.IsCancellationRequested do
            let wait = max 0.0 (nextTick - clock.Elapsed.TotalSeconds)
            let mutable item = Unchecked.defaultof<(unit -> unit) * (unit -> unit)>

            let taken =
                try
                    queue.TryTake(&item, int (wait * 1000.0), stopping.Token)
                with :? OperationCanceledException ->
                    false

            if taken then
                try
                    (fst item) ()
                with ex ->
                    report (sprintf "request failed: %s" ex.Message)

            if not stopping.IsCancellationRequested && clock.Elapsed.TotalSeconds >= nextTick then
                try
                    engine.Tick()
                with ex ->
                    report (sprintf "tick failed: %s" ex.Message)

                nextTick <- clock.Elapsed.TotalSeconds + tickSeconds

        // Nothing else will run: fail whatever is still queued.
        let mutable pending = Unchecked.defaultof<(unit -> unit) * (unit -> unit)>

        try
            while queue.TryTake(&pending) do
                (snd pending) ()
        with :? ObjectDisposedException ->
            // Disposed while this thread was still inside a long port call: nothing left to fail.
            ()

    /// Runs work on the engine thread and completes with its result.
    member _.Submit<'T>(work: Engine -> 'T) : Task<'T> =
        let completion = TaskCompletionSource<'T>(TaskCreationOptions.RunContinuationsAsynchronously)

        let execute () =
            try
                completion.TrySetResult(work engine) |> ignore
            with ex ->
                completion.TrySetException ex |> ignore

        let abandon () =
            completion.TrySetException(InvalidOperationException "the engine has stopped") |> ignore

        if stopping.IsCancellationRequested then
            abandon ()
        else
            try
                queue.Add((execute, abandon))
            with _ ->
                abandon ()

        completion.Task

    member _.Start() : unit =
        if isNull thread then
            thread <- Thread(ThreadStart run, IsBackground = true, Name = "UplinkAutoSwitch engine")
            thread.Start()

    /// Stops ticking. Returns false if the engine thread did not finish within the timeout.
    member _.Stop(timeout: TimeSpan) : bool =
        stopping.Cancel()

        if isNull thread then true else thread.Join timeout

    /// Windows is shutting down: runs the engine's last best-effort action, bounded in time.
    member this.SystemShutdown(timeout: TimeSpan) : bool =
        let task = this.Submit(fun current -> current.SystemShutdown())

        try
            task.Wait timeout
        with _ ->
            false

    /// The service is being stopped: the engine gives back what must not outlive it (the metric
    /// of a demoted cable), bounded in time. False when it did not finish within the timeout.
    member this.Stopping(timeout: TimeSpan) : bool =
        let task = this.Submit(fun current -> current.Stopping())

        try
            task.Wait timeout
        with _ ->
            false

    interface IRequestHandler with
        member this.HandleAsync(identity: ClientIdentity, session: int, request: Request) : Task<Response> =
            this.Submit(fun current -> current.Handle(identity, session, request))

        member this.SessionClosed(session: int) : unit =
            this.Submit(fun current -> current.SessionClosed session) |> ignore

    interface IDisposable with
        member this.Dispose() =
            // When the engine thread is still inside a port call it keeps using these: leave them
            // to the garbage collector instead of pulling them from under it.
            if this.Stop(TimeSpan.FromSeconds 5.0) then
                stopping.Dispose()
                queue.Dispose()
