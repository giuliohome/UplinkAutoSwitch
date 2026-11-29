/// The Internet probe and the interface metric (DESIGN.md, section 6.8). The probes of these
/// tests stay on the loopback, or go nowhere: no test depends on the network of the PC. The
/// metric is only read, and the command that sets it is only built.
module UplinkAutoSwitch.Windows.Tests.ProbeTests

open System
open System.Diagnostics
open System.Net
open System.Net.Sockets
open Xunit
open UplinkAutoSwitch
open UplinkAutoSwitch.Windows

/// Through whatever route Windows picks: the loopback has no interface to be tied to.
let private anyRoute (name: string) : string * Result<int option, string> = name, Ok None

let private limit = TimeSpan.FromSeconds 3.0

/// A port on the loopback with somebody listening, for as long as the listener lives.
let private listening () : TcpListener * (IPAddress * int) =
    let listener = new TcpListener(IPAddress.Loopback, 0)
    listener.Start()
    listener, (IPAddress.Loopback, (listener.LocalEndpoint :?> IPEndPoint).Port)

/// A port on the loopback with nobody listening: taken, then given back.
let private closedPort () : IPAddress * int =
    let listener, target = listening ()
    listener.Stop()
    target

[<Fact>]
let ``a probe passes when a handshake completes`` () =
    let listener, target = listening ()

    try
        Assert.Equal<(string * ProbeOutcome) list>(
            [ "cable", ProbePassed ],
            Probe.roundThrough limit [ target ] [ anyRoute "cable" ]
        )
    finally
        listener.Stop()

[<Fact>]
let ``a probe fails when nobody answers, and one target that answers is enough`` () =
    let closed = closedPort ()
    Assert.Equal<(string * ProbeOutcome) list>([ "cable", ProbeFailed ], Probe.roundThrough limit [ closed ] [ anyRoute "cable" ])

    let listener, target = listening ()

    try
        Assert.Equal<(string * ProbeOutcome) list>(
            [ "cable", ProbePassed ],
            Probe.roundThrough limit [ closed; target ] [ anyRoute "cable" ]
        )
    finally
        listener.Stop()

[<Fact>]
let ``a round ends at its time limit, and what did not answer by then has failed`` () =
    // 192.0.2.0/24 is reserved for documentation: nothing answers there. Whether the network
    // refuses at once or stays silent, the probe fails, and never later than the limit.
    let clock = Stopwatch.StartNew()

    let outcomes =
        Probe.roundThrough (TimeSpan.FromMilliseconds 300.0) [ IPAddress.Parse "192.0.2.1", 9 ] [ anyRoute "cable" ]

    Assert.Equal<(string * ProbeOutcome) list>([ "cable", ProbeFailed ], outcomes)
    Assert.True(clock.Elapsed < TimeSpan.FromSeconds 1.0, sprintf "the round took %O" clock.Elapsed)

[<Fact>]
let ``a listener that never answers is waited for until the limit, and no longer`` () =
    // A listener with a queue of one that never accepts: the first connection fills the queue,
    // the next ones get no answer. The probe must wait for them, and stop at its limit.
    let listener = new TcpListener(IPAddress.Loopback, 0)
    listener.Start 1
    let target = IPAddress.Loopback, (listener.LocalEndpoint :?> IPEndPoint).Port
    let fillers = [ for _ in 1..4 -> new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp) ]

    try
        for filler in fillers do
            filler.ConnectAsync(fst target, snd target) |> ignore

        Threading.Thread.Sleep 200
        let clock = Stopwatch.StartNew()
        let outcomes = Probe.roundThrough (TimeSpan.FromMilliseconds 400.0) [ target ] [ anyRoute "cable" ]
        let elapsed = clock.Elapsed

        match outcomes with
        // The queue had room after all: nothing to wait for, nothing proved.
        | [ "cable", ProbePassed ] -> ()
        | [ "cable", ProbeFailed ] ->
            Assert.True(elapsed >= TimeSpan.FromMilliseconds 350.0, sprintf "gave up after %O" elapsed)
            Assert.True(elapsed < TimeSpan.FromSeconds 1.5, sprintf "the round took %O" elapsed)
        | other -> Assert.Fail(sprintf "unexpected outcome %A" other)
    finally
        for filler in fillers do
            filler.Dispose()

        listener.Stop()

[<Fact>]
let ``every connection gets its own outcome, in the order given`` () =
    let listener, target = listening ()

    try
        let outcomes =
            Probe.roundThrough
                limit
                [ target ]
                [ anyRoute "cable"
                  "radio", Error "no such connection"
                  // An interface index that no interface has: the option is refused.
                  "ghost", Ok(Some 987654) ]

        Assert.Equal<string list>([ "cable"; "radio"; "ghost" ], outcomes |> List.map fst)
        Assert.Equal(ProbePassed, snd outcomes.[0])
        Assert.Equal(ProbeNotSent "no such connection", snd outcomes.[1])

        match snd outcomes.[2] with
        | ProbePassed -> Assert.Fail "a probe tied to an interface that does not exist passed"
        | ProbeFailed
        | ProbeNotSent _ -> ()
    finally
        listener.Stop()

[<Fact>]
let ``without targets, or without a connection of that name, a probe is not sent`` () =
    Assert.Equal<(string * ProbeOutcome) list>(
        [ "cable", ProbeNotSent "no probe target" ],
        Probe.roundThrough limit [] [ anyRoute "cable" ]
    )

    let name = "No Such Connection 7f3a"
    Assert.Equal(Error "no such connection", Probe.interfaceIndex name)

    match Probe.round limit [ closedPort () ] [ name ] with
    | [ probed, ProbeNotSent "no such connection" ] -> Assert.Equal(name, probed)
    | other -> Assert.Fail(sprintf "unexpected outcome %A" other)

// ---- the same network ------------------------------------------------------------------------------------

[<Theory>]
[<InlineData("10.20.30.8", 24, "10.20.30.2", 24, true)>]
[<InlineData("10.20.30.8", 24, "172.16.5.20", 24, false)>]
[<InlineData("10.20.30.8", 24, "10.20.31.2", 24, false)>]
// One of the two is inside the wider subnet of the other.
[<InlineData("10.20.30.8", 16, "10.20.31.2", 24, true)>]
[<InlineData("10.0.0.5", 8, "10.200.1.1", 30, true)>]
[<InlineData("10.20.30.8", 32, "10.20.30.9", 32, false)>]
let ``two addresses share a subnet when one is inside the subnet of the other``
    (first: string, firstPrefix: int, second: string, secondPrefix: int, expected: bool)
    =
    Assert.Equal(
        expected,
        Probe.subnetsOverlap (IPAddress.Parse first, firstPrefix) (IPAddress.Parse second, secondPrefix)
    )

[<Fact>]
let ``a connection shares its subnet with itself, and a name nobody has shares none`` () =
    // Reads only. Every Windows has this interface.
    Assert.True(Probe.shareSubnet "Loopback Pseudo-Interface 1" "Loopback Pseudo-Interface 1")
    Assert.False(Probe.shareSubnet "Loopback Pseudo-Interface 1" "No Such Connection 7f3a")
    Assert.Empty(Probe.addresses "No Such Connection 7f3a")

// ---- the metric ------------------------------------------------------------------------------------------

[<Fact>]
let ``the metric is automatic when the class says so, otherwise the number in use`` () =
    Assert.Equal(Ok AutomaticMetric, Metric.ofProperties (box 1uy) (box 25u))
    Assert.Equal(Ok(ManualMetric 9000), Metric.ofProperties (box 0uy) (box 9000u))
    Assert.True((Metric.ofProperties null (box 25u)).IsError)
    Assert.True((Metric.ofProperties (box 0uy) null).IsError)
    Assert.True((Metric.ofProperties (box "x") (box 25u)).IsError)

[<Fact>]
let ``the metric is set in the active store, by the name of the connection`` () =
    Assert.Equal<string list>(
        [ "interface"; "ipv4"; "set"; "interface"; "Wi-Fi 9"; "metric=9000"; "store=active" ],
        Metric.arguments "Wi-Fi 9" (ManualMetric 9000)
    )

    Assert.Equal<string list>(
        [ "interface"; "ipv4"; "set"; "interface"; "Ethernet_Uplink"; "metric=automatic"; "store=active" ],
        Metric.arguments "Ethernet_Uplink" AutomaticMetric
    )

    Assert.Equal(
        "SELECT AutomaticMetric, InterfaceMetric FROM MSFT_NetIPInterface WHERE InterfaceAlias = 'It\\'s' AND AddressFamily = 2",
        Metric.query "It's"
    )

[<Fact>]
let ``only exit code 0 of the command is a success`` () =
    let result (code: int option) (timedOut: bool) : ProcessResult =
        { ExitCode = code
          Output = "The parameter is incorrect.\r\n\r\n"
          TimedOut = timedOut
          Error = "not found"
          ProcessId = 1 }

    Assert.Equal(Ok(), Metric.outcome (result (Some 0) false))
    Assert.Equal(Error "netsh exit=1; The parameter is incorrect.", Metric.outcome (result (Some 1) false))
    Assert.Equal(Error "netsh was killed at the time limit", Metric.outcome (result None true))
    Assert.Equal(Error "netsh was not run: not found", Metric.outcome (result None false))

[<Fact>]
let ``reading the metric of the loopback works, and a name nobody has is an error`` () =
    // Reads only. Every Windows has this interface.
    match Metric.read (TimeSpan.FromSeconds 20.0) "Loopback Pseudo-Interface 1" with
    | Ok _ -> ()
    | Error problem -> Assert.Fail problem

    match Metric.read (TimeSpan.FromSeconds 20.0) "No Such Connection 7f3a" with
    | Error problem -> Assert.Contains("no IPv4 interface named", problem)
    | Ok metric -> Assert.Fail(sprintf "unexpected metric %A" metric)
