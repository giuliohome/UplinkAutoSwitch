module UplinkAutoSwitch.Windows.Tests.IcsPortTests

open System
open System.Collections.Concurrent
open System.Diagnostics
open System.Threading
open Xunit
open UplinkAutoSwitch
open UplinkAutoSwitch.Windows
open UplinkAutoSwitch.Windows.Tests.Support

// The sessions here are functions of the test: the real COM object is never touched.

let private seconds (value: float) : TimeSpan = TimeSpan.FromSeconds value

/// What a read of the three connections gives while the Wi-Fi is shared.
let private shared: IcsState = allListed [ "Wi-Fi 9" ] [ "Ethernet_Private" ]

[<Fact>]
let ``read, enable and disable each run on a dedicated STA thread, never on the caller's`` () =
    within 60.0 (fun () ->
        // What each thread says about itself while it runs: once it has ended it cannot be asked.
        let seen = ConcurrentQueue<string * Thread * ApartmentState * bool>()

        let note (what: string) =
            let thread = Thread.CurrentThread
            seen.Enqueue((what, thread, thread.GetApartmentState(), thread.IsBackground))

        let sessions: IcsSessions =
            { Read =
                (fun () ->
                    note "read"
                    Ok shared)
              Enable =
                (fun _ ->
                    note "enable"
                    Ok())
              Disable =
                (fun () ->
                    note "disable"
                    Ok []) }

        let port = IcsPort(sessions, seconds 30.0, ignore)
        Assert.Equal(Ok shared, port.Read())
        Assert.Equal(Ok(), port.Enable("Ethernet_Uplink", "Ethernet_Private"))
        Assert.Equal(Ok [], port.Disable())

        let calls = List.ofSeq seen
        Assert.Equal<string list>([ "read"; "enable"; "disable" ], calls |> List.map (fun (what, _, _, _) -> what))

        for (_, thread, apartment, background) in calls do
            Assert.Equal(ApartmentState.STA, apartment)
            Assert.NotSame(Thread.CurrentThread, thread)
            Assert.True background
            // The session is over when the call returns: its thread has ended.
            Assert.False thread.IsAlive

        // One thread for each session: three different ones.
        let threads = calls |> List.map (fun (_, thread, _, _) -> thread)
        Assert.NotSame(threads.[0], threads.[1])
        Assert.NotSame(threads.[1], threads.[2])
        Assert.NotSame(threads.[0], threads.[2])
        Assert.False port.Busy
        Assert.Equal(None, port.Running))

[<Fact>]
let ``arguments and results pass through unchanged, errors included`` () =
    within 60.0 (fun () ->
        let asked = ConcurrentQueue<string * string>()

        let sessions: IcsSessions =
            { Read = (fun () -> Error "HNetShare.EnumEveryConnection: UnauthorizedAccessException 0x80070005: Access is denied.")
              Enable =
                (fun (publicName, privateName) ->
                    asked.Enqueue((publicName, privateName))
                    Error "EnableSharing(public) on 'Wi-Fi 9': COMException 0x80040201: failed")
              Disable = (fun () -> Ok [ "Wi-Fi 9"; "Ethernet_Private" ]) }

        let port = IcsPort(sessions, seconds 30.0, ignore)

        Assert.Equal(
            Error "HNetShare.EnumEveryConnection: UnauthorizedAccessException 0x80070005: Access is denied.",
            port.Read()
        )

        Assert.Equal(
            Error "EnableSharing(public) on 'Wi-Fi 9': COMException 0x80040201: failed",
            port.Enable("Wi-Fi 9", "Ethernet_Private")
        )

        Assert.Equal<(string * string) list>([ ("Wi-Fi 9", "Ethernet_Private") ], List.ofSeq asked)
        Assert.Equal(Ok [ "Wi-Fi 9"; "Ethernet_Private" ], port.Disable()))

[<Fact>]
let ``what a read examined passes through the port unchanged`` () =
    within 60.0 (fun () ->
        // A read that did not find the Wi-Fi among the connections: the port must not make it look
        // examined, nor drop what was.
        let withoutWifi =
            IcsState.createListed [ "Ethernet_Uplink" ] [ "Ethernet_Private" ] []

        let sessions: IcsSessions =
            { forbiddenSessions with
                Read = (fun () -> Ok withoutWifi) }

        match IcsPort(sessions, seconds 30.0, ignore).Read() with
        | Ok state ->
            Assert.Equal(withoutWifi, state)
            Assert.Equal<string list>([ "Ethernet_Private"; "Ethernet_Uplink" ], state.Listed)
            Assert.False(IcsState.provesNotPublic "Wi-Fi 9" state)
        | Error message -> failwith message

        let everything: IcsSessions =
            { forbiddenSessions with
                Read = (fun () -> Ok shared) }

        match IcsPort(everything, seconds 30.0, ignore).Read() with
        | Ok state ->
            Assert.Equal<string list>([ "Ethernet_Private"; "Ethernet_Uplink"; "Wi-Fi 9" ], state.Listed)
            Assert.True(IcsState.provesNotPublic "Ethernet_Uplink" state)
            Assert.False(IcsState.provesNotPublic "Wi-Fi 9" state)
        | Error message -> failwith message)

[<Fact>]
let ``a session that throws gives Error, and the next session runs`` () =
    within 60.0 (fun () ->
        let sessions: IcsSessions =
            { forbiddenSessions with
                Read = (fun () -> raise (InvalidCastException "No such interface supported"))
                Disable = (fun () -> Ok []) }

        let port = IcsPort(sessions, seconds 30.0, ignore)
        Assert.Equal(Error "InvalidCastException 0x80004002: No such interface supported", port.Read())
        Assert.Equal(Ok [], port.Disable()))

[<Fact>]
let ``a session slower than the time limit gives Error; every operation, reads included, is then refused at once until it ends`` () =
    within 120.0 (fun () ->
        let reports = ConcurrentQueue<string>()
        let release = new ManualResetEventSlim(false)
        let reads = Counter()
        let enables = Counter()
        let disables = Counter()

        let sessions: IcsSessions =
            { Read =
                (fun () ->
                    reads.Increment()
                    Ok shared)
              Enable =
                (fun _ ->
                    enables.Increment()
                    Ok())
              Disable =
                (fun () ->
                    disables.Increment()
                    // Stands for a DisableSharing that hangs inside Windows.
                    release.Wait(seconds 90.0) |> ignore
                    Ok [ "Wi-Fi 9" ]) }

        // Every operation of this port may take 3 s before it is abandoned.
        let port = IcsPort(sessions, seconds 3.0, reports.Enqueue)

        try
            // 1. Slower than the limit: Error after the limit, not after the session.
            let clock = Stopwatch.StartNew()
            Assert.Equal(Error "ICS disable still running after 3 s: abandoned", port.Disable())
            Assert.InRange(clock.Elapsed.TotalSeconds, 2.9, 60.0)
            Assert.True port.Busy

            match port.Running with
            | Some(what, elapsed) ->
                Assert.Equal("disable", what)
                Assert.True(elapsed.TotalSeconds >= 2.9)
            | None -> failwith "the abandoned session is not reported as running"

            // 2. While it is still running: Error at once, for the read as well, and no session starts.
            clock.Restart()
            Assert.Equal(Error "previous ICS operation still running (disable)", port.Read())
            Assert.Equal(Error "previous ICS operation still running (disable)", port.Enable("Ethernet_Uplink", "Ethernet_Private"))
            Assert.Equal(Error "previous ICS operation still running (disable)", port.Disable())
            // Three refusals together take less than the time limit of a single operation.
            Assert.InRange(clock.Elapsed.TotalSeconds, 0.0, 2.9)
            Assert.Equal(0, reads.Value)
            Assert.Equal(0, enables.Value)
            Assert.Equal(1, disables.Value)

            // 3. After it ends: operations work again.
            release.Set()
            Assert.True(waitUntil 30.0 (fun () -> not port.Busy))
            Assert.Equal(Ok shared, port.Read())
            Assert.Equal(Ok(), port.Enable("Ethernet_Uplink", "Ethernet_Private"))
            Assert.Equal(1, reads.Value)
            Assert.Equal(1, enables.Value)

            // The log is told when the abandoned session ended, and how.
            let line: string = Assert.Single(reports :> seq<string>)
            Assert.Matches(@"^ICS disable, abandoned after 3 s, ended after \d+\.\d s: it succeeded\.$", line)
        finally
            release.Set())

[<Fact>]
let ``a slow read blocks a following change in the same way`` () =
    within 120.0 (fun () ->
        let release = new ManualResetEventSlim(false)
        let changes = Counter()

        let sessions: IcsSessions =
            { Read =
                (fun () ->
                    release.Wait(seconds 90.0) |> ignore
                    Ok allListedOff)
              Enable =
                (fun _ ->
                    changes.Increment()
                    Ok())
              Disable =
                (fun () ->
                    changes.Increment()
                    Ok []) }

        let port = IcsPort(sessions, TimeSpan.FromMilliseconds 300.0, ignore)

        try
            Assert.Equal(Error "ICS read still running after 0.3 s: abandoned", port.Read())
            Assert.Equal(Error "previous ICS operation still running (read)", port.Disable())
            Assert.Equal(Error "previous ICS operation still running (read)", port.Enable("Wi-Fi 9", "Ethernet_Private"))
            Assert.Equal(0, changes.Value)
            release.Set()
            Assert.True(waitUntil 30.0 (fun () -> not port.Busy))
            Assert.Equal(Ok [], port.Disable())
            Assert.Equal(1, changes.Value)
        finally
            release.Set())

[<Fact>]
let ``the real sessions refuse a pair outside the topology before any COM object is created`` () =
    // IcsOps.validate is what stands between a wrong name and COM; the real Enable is not
    // called here, only the check it makes first.
    Assert.Equal(
        Error "'Ethernet 5' is not a connection this service shares (Ethernet_Uplink, Wi-Fi 9)",
        IcsOps.validate names "Ethernet 5" "Ethernet_Private"
    )

    Assert.Equal(
        Error "'Wi-Fi' is not the private connection of this service ('Ethernet_Private')",
        IcsOps.validate names "Wi-Fi 9" "Wi-Fi"
    )

[<Fact>]
let ``the COM class is the one behind the network connections folder`` () =
    Assert.Equal("HNetCfg.HNetShare", IcsCom.ProgId)
