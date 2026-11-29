namespace UplinkAutoSwitch.Windows

open System
open System.Diagnostics
open System.Threading

/// Runs operations one at a time, each on a thread of its own and under a time limit, so that the
/// caller (the engine thread) is never blocked for longer than that limit.
///
/// An operation that does not finish in time is abandoned: its thread cannot be stopped and may
/// still complete later, changing the system behind the caller's back. While such a thread is
/// alive every further operation is refused at once. Two operations therefore never overlap, and
/// nothing is read or changed on top of an outcome that is still unknown (DESIGN.md, sections
/// 8.2 and 11).
///
/// report receives one line when an abandoned operation finally ends, and one when an operation
/// that ended in time used more than half of its limit: the limit is then too close.
type OperationGate(name: string, apartment: ApartmentState, report: string -> unit) =
    let sync = obj ()

    /// Thread, name and clock of the operation started last; the thread may still be running.
    let mutable current: (Thread * string * Stopwatch) option = None

    let tell (message: string) =
        try
            report message
        with _ ->
            ()

    let clamp (timeout: TimeSpan) : TimeSpan =
        if timeout < TimeSpan.FromMilliseconds 1.0 then TimeSpan.FromMilliseconds 1.0
        elif timeout > TimeSpan.FromHours 24.0 then TimeSpan.FromHours 24.0
        else timeout

    member _.Name: string = name

    /// True while an operation is running; in particular one abandoned at its time limit.
    member _.Busy: bool =
        lock sync (fun () ->
            match current with
            | Some(thread, _, _) -> thread.IsAlive
            | None -> false)

    /// The operation that is running now and for how long; None when the gate is free.
    /// An operation that has been running for longer than its limit is an abandoned one.
    member _.Running: (string * TimeSpan) option =
        lock sync (fun () ->
            match current with
            | Some(thread, what, clock) when thread.IsAlive -> Some(what, clock.Elapsed)
            | _ -> None)

    /// Runs operation on a new thread and waits for it for at most timeout. Never throws.
    /// Error when the operation fails or throws, when it is still running at the time limit
    /// (it is then abandoned), and at once when an earlier operation is still running.
    member _.Run<'T>(what: string, timeout: TimeSpan, operation: unit -> Result<'T, string>) : Result<'T, string> =
        try
            let limit = clamp timeout
            let cell = obj ()
            let outcome: Result<'T, string> option ref = ref None
            let abandoned = ref false
            let clock = Stopwatch()

            // Nothing may escape from the body: an exception that leaves a thread ends the process.
            let body () =
                try
                    let result =
                        try
                            operation ()
                        with error ->
                            Error(Errors.describe error)

                    let late =
                        lock cell (fun () ->
                            outcome.Value <- Some result
                            abandoned.Value)

                    if late then
                        tell (
                            sprintf
                                "%s %s, abandoned after %g s, ended after %.1f s: %s"
                                name
                                what
                                limit.TotalSeconds
                                clock.Elapsed.TotalSeconds
                                (match result with
                                 | Ok _ -> "it succeeded."
                                 | Error message -> sprintf "it failed: %s" message)
                        )
                with _ ->
                    ()

            let started =
                lock sync (fun () ->
                    match current with
                    | Some(thread, running, _) when thread.IsAlive ->
                        Error(sprintf "previous %s operation still running (%s)" name running)
                    | _ ->
                        let thread =
                            Thread(ThreadStart body, IsBackground = true, Name = sprintf "UplinkAutoSwitch %s %s" name what)

                        thread.SetApartmentState apartment
                        clock.Start()
                        thread.Start()
                        current <- Some(thread, what, clock)
                        Ok thread)

            match started with
            | Error message -> Error message
            | Ok thread ->
                if thread.Join limit then
                    let elapsed = clock.Elapsed

                    if elapsed.Ticks > limit.Ticks / 2L then
                        tell (
                            sprintf
                                "%s %s took %.1f s of its %g s limit."
                                name
                                what
                                elapsed.TotalSeconds
                                limit.TotalSeconds
                        )

                    match lock cell (fun () -> outcome.Value) with
                    | Some result -> result
                    | None -> Error(sprintf "%s %s ended without a result" name what)
                else
                    let finished =
                        lock cell (fun () ->
                            match outcome.Value with
                            | Some result -> Some result
                            | None ->
                                abandoned.Value <- true
                                None)

                    match finished with
                    | Some result ->
                        // It ended while the limit expired: the result is real, and the thread is leaving.
                        thread.Join(TimeSpan.FromSeconds 1.0) |> ignore
                        result
                    | None -> Error(sprintf "%s %s still running after %g s: abandoned" name what limit.TotalSeconds)
        with error ->
            Error(sprintf "%s %s could not be started: %s" name what (Errors.describe error))
