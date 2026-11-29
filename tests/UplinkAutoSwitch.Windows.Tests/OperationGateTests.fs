module UplinkAutoSwitch.Windows.Tests.OperationGateTests

open System
open System.Collections.Concurrent
open System.Diagnostics
open System.Threading
open Xunit
open UplinkAutoSwitch.Windows
open UplinkAutoSwitch.Windows.Tests.Support

let private seconds (value: float) : TimeSpan = TimeSpan.FromSeconds value

[<Fact>]
let ``an operation that ends in time gives its own result, Ok or Error`` () =
    within 30.0 (fun () ->
        let gate = OperationGate("ICS", ApartmentState.STA, ignore)
        Assert.Equal(Ok 42, gate.Run("read", seconds 10.0, (fun () -> Ok 42)))
        Assert.Equal(Error "refused", gate.Run<int>("read", seconds 10.0, (fun () -> Error "refused")))
        Assert.False gate.Busy
        Assert.Equal("ICS", gate.Name))

[<Fact>]
let ``an operation that throws gives Error with the exception type, HRESULT and message`` () =
    within 30.0 (fun () ->
        let gate = OperationGate("ICS", ApartmentState.STA, ignore)

        let result =
            gate.Run<int>("read", seconds 10.0, (fun () -> raise (InvalidOperationException "boom")))

        Assert.Equal(Error "InvalidOperationException 0x80131509: boom", result)
        // The gate is free again.
        Assert.Equal(Ok 1, gate.Run("read", seconds 10.0, (fun () -> Ok 1))))

[<Fact>]
let ``an operation that fails with an exception that cannot be described still gives Error, and nothing leaves its thread`` () =
    // An exception that leaves a thread ends the process: the test run itself would die here.
    within 30.0 (fun () ->
        let gate = OperationGate("ICS", ApartmentState.STA, ignore)
        let result = gate.Run<int>("read", seconds 10.0, (fun () -> raise (UnreadableException())))
        Assert.Equal(Error "UnreadableException (its message cannot be read)", result)
        Assert.True(waitUntil 10.0 (fun () -> not gate.Busy))
        Assert.Equal(Ok 1, gate.Run("read", seconds 10.0, (fun () -> Ok 1))))

[<Fact>]
let ``each operation runs on a new background thread, in the apartment asked for`` () =
    within 30.0 (fun () ->
        let caller = Thread.CurrentThread

        // What the thread says about itself while it runs: once it has ended it cannot be asked.
        let observe (gate: OperationGate) : Thread * ApartmentState * bool * string =
            let probe () =
                let thread = Thread.CurrentThread
                Ok(thread, thread.GetApartmentState(), thread.IsBackground, thread.Name)

            match gate.Run("probe", seconds 10.0, probe) with
            | Ok seen -> seen
            | Error message -> failwith message

        let sta = OperationGate("ICS", ApartmentState.STA, ignore)
        let firstThread, firstApartment, firstBackground, firstName = observe sta
        let secondThread, secondApartment, _, _ = observe sta
        Assert.Equal(ApartmentState.STA, firstApartment)
        Assert.Equal(ApartmentState.STA, secondApartment)
        Assert.NotSame(caller, firstThread)
        Assert.NotSame(firstThread, secondThread)
        Assert.True firstBackground
        Assert.Equal("UplinkAutoSwitch ICS probe", firstName)
        // The thread of an operation that returned has ended.
        Assert.False firstThread.IsAlive

        let mta = OperationGate("adapter X", ApartmentState.MTA, ignore)
        let _, mtaApartment, _, _ = observe mta
        Assert.Equal(ApartmentState.MTA, mtaApartment))

[<Fact>]
let ``an operation still running at the time limit gives Error; the next one is refused at once until it ends`` () =
    within 60.0 (fun () ->
        let reports = ConcurrentQueue<string>()
        let gate = OperationGate("ICS", ApartmentState.STA, reports.Enqueue)
        let release = new ManualResetEventSlim(false)
        let calls = Counter()

        let slow () : Result<string, string> =
            calls.Increment()
            release.Wait(seconds 40.0) |> ignore
            Ok "late"

        try
            // 1. The time limit.
            let clock = Stopwatch.StartNew()
            let first = gate.Run("disable", TimeSpan.FromMilliseconds 300.0, slow)
            Assert.Equal(Error "ICS disable still running after 0.3 s: abandoned", first)
            Assert.InRange(clock.Elapsed.TotalSeconds, 0.25, 20.0)
            Assert.True gate.Busy

            // 2. Refused at once: this call could wait 30 s, and its function must not start.
            clock.Restart()

            let second =
                gate.Run(
                    "read",
                    seconds 30.0,
                    (fun () ->
                        calls.Increment()
                        Ok "must not run")
                )

            Assert.Equal(Error "previous ICS operation still running (disable)", second)
            Assert.InRange(clock.Elapsed.TotalSeconds, 0.0, 5.0)
            Assert.Equal(1, calls.Value)
            Assert.Empty reports

            // 3. Once the abandoned operation ends, operations run again.
            release.Set()
            Assert.True(waitUntil 20.0 (fun () -> not gate.Busy))
            Assert.Equal(Ok "fresh", gate.Run("read", seconds 10.0, (fun () -> Ok "fresh")))

            // Its late end was reported, once, with the outcome.
            let line: string = Assert.Single(reports :> seq<string>)
            Assert.Matches(@"^ICS disable, abandoned after 0\.3 s, ended after \d+\.\d s: it succeeded\.$", line)
        finally
            release.Set())

[<Fact>]
let ``the late end of an abandoned operation that failed is reported with its error`` () =
    within 60.0 (fun () ->
        let reports = ConcurrentQueue<string>()
        let gate = OperationGate("ICS", ApartmentState.STA, reports.Enqueue)
        let release = new ManualResetEventSlim(false)

        try
            let result =
                gate.Run<unit>(
                    "enable",
                    TimeSpan.FromMilliseconds 200.0,
                    (fun () ->
                        release.Wait(seconds 40.0) |> ignore
                        raise (UnauthorizedAccessException "Access is denied."))
                )

            Assert.Equal(Error "ICS enable still running after 0.2 s: abandoned", result)
            release.Set()
            Assert.True(waitUntil 20.0 (fun () -> not gate.Busy))
            let line: string = Assert.Single(reports :> seq<string>)
            Assert.EndsWith(": it failed: UnauthorizedAccessException 0x80070005: Access is denied.", line)
        finally
            release.Set())

[<Fact>]
let ``a second caller is refused while the first operation is running, even before its time limit`` () =
    within 60.0 (fun () ->
        let gate = OperationGate("adapter X", ApartmentState.MTA, ignore)
        let entered = new ManualResetEventSlim(false)
        let release = new ManualResetEventSlim(false)
        let first: Result<string, string> option ref = ref None

        let caller =
            Thread(
                ThreadStart(fun () ->
                    first.Value <-
                        Some(
                            gate.Run(
                                "restart",
                                seconds 40.0,
                                (fun () ->
                                    entered.Set()
                                    release.Wait(seconds 40.0) |> ignore
                                    Ok "done")
                            )
                        )),
                IsBackground = true
            )

        try
            caller.Start()
            Assert.True(entered.Wait(seconds 20.0))

            Assert.Equal(
                Error "previous adapter X operation still running (restart)",
                gate.Run("enable", seconds 30.0, (fun () -> Ok "must not run"))
            )

            release.Set()
            Assert.True(caller.Join(seconds 20.0))
            Assert.Equal(Some(Ok "done"), first.Value)
        finally
            release.Set())

[<Fact>]
let ``a time limit that is zero, negative or enormous does not make the gate throw`` () =
    within 60.0 (fun () ->
        let release = new ManualResetEventSlim(false)

        try
            for limit in [ TimeSpan.Zero; seconds -5.0 ] do
                let gate = OperationGate("ICS", ApartmentState.STA, ignore)

                let result =
                    gate.Run<int>(
                        "read",
                        limit,
                        (fun () ->
                            release.Wait(seconds 40.0) |> ignore
                            Ok 0)
                    )

                Assert.Equal(Error "ICS read still running after 0.001 s: abandoned", result)

            let patient = OperationGate("ICS", ApartmentState.STA, ignore)
            Assert.Equal(Ok 7, patient.Run("read", TimeSpan.MaxValue, (fun () -> Ok 7)))
        finally
            release.Set())

[<Fact>]
let ``a report function that throws does not disturb the gate`` () =
    within 60.0 (fun () ->
        let gate = OperationGate("ICS", ApartmentState.STA, (fun _ -> failwith "the log is broken"))
        let release = new ManualResetEventSlim(false)

        try
            let result =
                gate.Run<int>(
                    "read",
                    TimeSpan.FromMilliseconds 100.0,
                    (fun () ->
                        release.Wait(seconds 40.0) |> ignore
                        Ok 0)
                )

            Assert.True(Result.isError result)
            release.Set()
            Assert.True(waitUntil 20.0 (fun () -> not gate.Busy))
            Assert.Equal(Ok 3, gate.Run("read", seconds 10.0, (fun () -> Ok 3)))
        finally
            release.Set())

[<Fact>]
let ``the gate tells which operation is running and for how long, and nothing when it is free`` () =
    within 60.0 (fun () ->
        let gate = OperationGate("ICS", ApartmentState.STA, ignore)
        let release = new ManualResetEventSlim(false)
        Assert.Equal(None, gate.Running)

        try
            let result =
                gate.Run<int>(
                    "enable",
                    TimeSpan.FromMilliseconds 200.0,
                    (fun () ->
                        release.Wait(seconds 40.0) |> ignore
                        Ok 0)
                )

            Assert.True(Result.isError result)

            match gate.Running with
            | Some(what, elapsed) ->
                Assert.Equal("enable", what)
                Assert.True(elapsed.TotalSeconds >= 0.15)
                Thread.Sleep 50
                // The clock of the abandoned operation keeps running.
                match gate.Running with
                | Some(_, later) -> Assert.True(later > elapsed)
                | None -> failwith "the abandoned operation is no longer reported"
            | None -> failwith "the abandoned operation is not reported"

            release.Set()
            Assert.True(waitUntil 20.0 (fun () -> not gate.Busy))
            Assert.Equal(None, gate.Running)
            Assert.Equal(Ok 1, gate.Run("read", seconds 10.0, (fun () -> Ok 1)))
            Assert.Equal(None, gate.Running)
        finally
            release.Set())

[<Fact>]
let ``an operation that ends in time but uses more than half of its limit is reported, a quick one is not`` () =
    within 60.0 (fun () ->
        let reports = ConcurrentQueue<string>()
        let gate = OperationGate("ICS", ApartmentState.STA, reports.Enqueue)

        // 3.5 s of a limit of 6 s.
        let slow =
            gate.Run(
                "enable",
                seconds 6.0,
                (fun () ->
                    Thread.Sleep 3500
                    Ok "done")
            )

        Assert.Equal(Ok "done", slow)
        let line: string = Assert.Single(reports :> seq<string>)
        Assert.Matches(@"^ICS enable took \d+\.\d s of its 6 s limit\.$", line)

        Assert.Equal(Ok "quick", gate.Run("read", seconds 30.0, (fun () -> Ok "quick")))
        Assert.Single(reports :> seq<string>) |> ignore)
