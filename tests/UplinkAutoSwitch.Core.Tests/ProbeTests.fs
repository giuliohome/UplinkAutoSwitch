/// The Internet probe of DESIGN.md, section 6.8: the verdicts, the cable that is good or not,
/// the demotion of its metric, and what an engine does with it when it stops watching.
module UplinkAutoSwitch.Core.Tests.ProbeTests

open Xunit
open UplinkAutoSwitch
open UplinkAutoSwitch.Testing
open UplinkAutoSwitch.Core.Tests.Support

let private probing: Settings =
    { settings with ProbeEnabled = true }

let private demotedMetric: InterfaceMetric = ManualMetric probing.DemotedMetric
let private setAutomatic: string = sprintf "SetInterfaceMetric(%s, automatic)" usb
let private setDemoted: string = sprintf "SetInterfaceMetric(%s, %d)" usb probing.DemotedMetric

/// The quiet day of Support.steady, with the probe on: the cable has passed its probes.
let private steadyProbing () : Sim =
    let sim = startWith probing (lateWorldWith probing)
    sim.Run 60.0
    sim

/// The cable lost its Internet access 100 s ago: it is Failing, the Wi-Fi is on the home network
/// and Passing, the cable is demoted. ICS still shares the cable: 180 s have not passed.
let private demotedSim () : Sim =
    let sim = steadyProbing ()
    sim.World.UsbInternet <- false
    sim.Run 100.0
    sim

/// The same, 240 s after the loss: ICS has moved to the Wi-Fi.
let private failedOver () : Sim =
    let sim = demotedSim ()
    sim.Run 140.0
    sim

let private routeActions (events: TraceEvent seq) : string list =
    actions events |> List.filter (fun action -> action.StartsWith "SetInterfaceMetric")

// ---- the rule of the verdict -----------------------------------------------------------------------

[<Fact>]
let ``a verdict needs the configured number of outcomes in a row`` () =
    let step (state: ProbeVerdict * int) (outcome: ProbeOutcome) = ProbeRules.judge probing state outcome
    let after (outcomes: ProbeOutcome list) = outcomes |> List.fold step (NoVerdict, 0) |> fst

    Assert.Equal(NoVerdict, after [ ProbeFailed; ProbeFailed ])
    Assert.Equal(Failing, after [ ProbeFailed; ProbeFailed; ProbeFailed ])
    Assert.Equal(NoVerdict, after [ ProbePassed; ProbePassed ])
    Assert.Equal(Passing, after [ ProbePassed; ProbePassed; ProbePassed ])
    // A pass in between starts the count of the failures again, and the other way round.
    Assert.Equal(NoVerdict, after [ ProbeFailed; ProbeFailed; ProbePassed; ProbeFailed; ProbeFailed ])
    Assert.Equal(Failing, after [ ProbeFailed; ProbeFailed; ProbeFailed; ProbePassed; ProbePassed ])
    Assert.Equal(Passing, after [ ProbeFailed; ProbeFailed; ProbeFailed; ProbePassed; ProbePassed; ProbePassed ])
    // A probe that could not be sent is neither: it does not even break a row.
    Assert.Equal(Failing, after [ ProbeFailed; ProbeNotSent "x"; ProbeFailed; ProbeNotSent "x"; ProbeFailed ])
    Assert.Equal(NoVerdict, after [ ProbeNotSent "x"; ProbeNotSent "x"; ProbeNotSent "x" ])

[<Theory>]
[<InlineData("1.1.1.1:443", true)>]
[<InlineData(" 8.8.8.8:53 ", true)>]
[<InlineData("1.1.1.1", false)>]
[<InlineData("1.1.1.1:", false)>]
[<InlineData("1.1.1.1:0", false)>]
[<InlineData("1.1.1.1:70000", false)>]
[<InlineData("1.1:443", false)>]
[<InlineData("example.org:443", false)>]
[<InlineData("[2606:4700::1111]:443", false)>]
[<InlineData("", false)>]
let ``a probe target is an IPv4 literal with a port`` (text: string, accepted: bool) =
    Assert.Equal(accepted, (ProbeTarget.parse text).IsOk)

[<Fact>]
let ``the keys of the probe are checked also while the probe is off`` () =
    let problems (custom: Settings) = Settings.validate custom
    Assert.Empty(problems probing)
    Assert.Contains("ProbeTargets: 'example.org:443'", String.concat "; " (problems { settings with ProbeTargets = [ "example.org:443" ] }))
    Assert.Empty(problems { settings with ProbeTargets = [] })

    Assert.Equal<string list>(
        [ "ProbeTargets must name at least one target while ProbeEnabled is true" ],
        problems { probing with ProbeTargets = [] }
    )

    Assert.Equal<string list>(
        [ "ProbeTimeoutSeconds must be less than ProbeIntervalSeconds" ],
        problems { settings with ProbeTimeoutSeconds = 10.0 }
    )

    Assert.Equal<string list>([ "ProbeFailCount must be at least 1" ], problems { settings with ProbeFailCount = 0 })
    Assert.Equal<string list>([ "ProbeRecoverCount must be at least 1" ], problems { settings with ProbeRecoverCount = 0 })
    // A demoted metric that is not above what Windows gives by itself would keep the cable
    // preferred, or make it more so.
    for metric in [ 0; 1; 999; 10000 ] do
        Assert.Equal<string list>(
            [ "DemotedMetric must be between 1000 and 9999" ],
            problems { settings with DemotedMetric = metric }
        )

    Assert.Empty(problems { settings with DemotedMetric = 1000 })

// ---- I12: off means off ----------------------------------------------------------------------------

[<Fact>]
let ``with the probe off a cable without Internet access changes nothing`` () =
    let sim = steady ()
    let mark = sim.Mark
    sim.World.UsbInternet <- false
    sim.Run 600.0

    let events = sim.Since mark
    Assert.Equal(0, countOf PortNames.Probe events)
    Assert.Equal(0, countOf PortNames.ReadInterfaceMetric events)
    Assert.Equal(0, countOf PortNames.SetInterfaceMetric events)
    Assert.Empty(actions events)
    Assert.Equal(Disabled, sim.World.WifiDevice)
    assertRoles onCable sim
    Assert.Equal("off", (statusOf (sim.AsUser(1, Status))).Probe)
    assertInvariants sim

// ---- the failover ------------------------------------------------------------------------------------

[<Fact>]
let ``while the cable answers, the probe only watches`` () =
    let sim = steadyProbing ()
    sim.Run 300.0

    Assert.True(countOf PortNames.Probe sim.World.Trace >= 30)
    Assert.Empty(routeActions sim.World.Trace)
    Assert.Equal(Disabled, sim.World.WifiDevice)
    assertRoles onCable sim
    let status = statusOf (sim.AsUser(1, Status))
    Assert.Equal("on", status.Probe)
    Assert.Equal("passing", status.CableProbe)
    Assert.Equal("unknown", status.WifiProbe)
    Assert.False status.CableDemoted
    assertInvariants sim

[<Fact>]
let ``a cable that loses its Internet access gives way to a Wi-Fi that answers`` () =
    let sim = steadyProbing ()
    let lost = sim.World.Now
    let mark = sim.Mark
    sim.World.UsbInternet <- false

    // Three failed probes, ten seconds apart: the cable is Failing and the reserve comes on.
    check sim (sim.RunUntil((fun () -> sim.World.WifiDevice = Enabled), 45.0)) "the Wi-Fi was not switched on"
    check sim (logged (sprintf "PROBE: %s failing: 3 probes in a row without an answer." usb) (sim.Since mark)) "no line for the verdict"
    Assert.Equal(AutomaticMetric, sim.World.UsbMetric)

    // The Wi-Fi connects and passes three probes: only then is the cable demoted.
    check sim (sim.RunUntil((fun () -> sim.World.UsbMetric = demotedMetric), 60.0)) "the cable was not demoted"
    check sim (logged (sprintf "PROBE: %s passing: 3 probes in a row answered." wifi) (sim.Since mark)) "no line for the Wi-Fi"
    check sim (logged (sprintf "ROUTE ACTION: demoted %s to metric 9000." usb) (sim.Since mark)) "no line for the demotion"
    Assert.Equal(Some "1", sim.World.Markers |> Map.tryFind MarkerNames.CableDemoted)
    Assert.Equal<string list>([ setDemoted ], routeActions (sim.Since mark))

    check
        sim
        (logged
            (sprintf "STANDBY: Ethernet Up but failing the Internet probe; Wi-Fi kept as reserve; SSID=%s." home)
            (sim.Since mark))
        "no state line for the reserve"

    let status = statusOf (sim.AsUser(1, Status))
    Assert.Equal("failing", status.CableProbe)
    Assert.Equal("passing", status.WifiProbe)
    Assert.True status.CableDemoted

    // ICS waits for UplinkSwitchDelaySeconds from the last good moment of the cable.
    assertRoles onCable sim
    check sim (sim.RunUntil((fun () -> roles sim.World = onWifi), 200.0)) "ICS did not move to the Wi-Fi"
    let moved = sim.World.Now - lost
    check sim (moved >= 180.0 && moved <= 230.0) (sprintf "ICS moved %.0f s after the loss" moved)
    Assert.Equal<string list>([ wifi ], enabledSources (sim.Since mark))
    assertInvariants sim

[<Fact>]
let ``when the cable answers again the route, ICS and the Wi-Fi go back`` () =
    let sim = failedOver ()
    assertRoles onWifi sim
    let mark = sim.Mark
    sim.World.UsbInternet <- true

    // Three passes; then the metric at once, and ICS after EnableDelaySeconds.
    check sim (sim.RunUntil((fun () -> sim.World.UsbMetric = AutomaticMetric), 45.0)) "the metric was not restored"
    check sim (logged (sprintf "ROUTE ACTION: restored the automatic metric of %s." usb) (sim.Since mark)) "no line for the restore"
    Assert.False(sim.World.HasMarker MarkerNames.CableDemoted)
    check sim (sim.RunUntil((fun () -> roles sim.World = onCable), 40.0)) "ICS did not go back to the cable"
    Assert.Equal(Enabled, sim.World.WifiDevice)

    // The Wi-Fi is switched off only after the cable has been good for WifiOffDelaySeconds.
    check sim (sim.RunUntil((fun () -> sim.World.WifiDevice = Disabled), 200.0)) "the Wi-Fi was not switched off"
    Assert.Equal<string list>([ setAutomatic ], routeActions (sim.Since mark))
    Assert.Equal<string list>([ usb ], enabledSources (sim.Since mark))
    assertInvariants sim

[<Fact>]
let ``when neither uplink answers nothing moves`` () =
    let sim = steadyProbing ()
    let mark = sim.Mark
    sim.World.UsbInternet <- false
    sim.World.WifiInternet <- false
    sim.Run 600.0

    let events = sim.Since mark
    // The reserve is switched on, which is what allows probing it; that is all.
    Assert.Equal(Enabled, sim.World.WifiDevice)
    Assert.Equal(home, sim.World.Ssid)
    Assert.Empty(routeActions events)
    Assert.Empty(enabledSources events)
    Assert.Equal(AutomaticMetric, sim.World.UsbMetric)
    assertRoles onCable sim
    let status = statusOf (sim.AsUser(1, Status))
    Assert.Equal("failing", status.CableProbe)
    Assert.NotEqual<string>("passing", status.WifiProbe)
    assertInvariants sim

[<Fact>]
let ``fewer failures in a row than ProbeFailCount change nothing`` () =
    // I15. Two rounds without an answer, then the cable answers again.
    let sim = steadyProbing ()
    let mark = sim.Mark
    sim.World.UsbInternet <- false
    check sim (sim.RunUntil((fun () -> countOf PortNames.Probe (sim.Since mark) = 2), 30.0)) "two rounds were expected"
    sim.World.UsbInternet <- true
    sim.Run 300.0

    let events = sim.Since mark
    Assert.Empty(actions events)
    Assert.False(logged "failing" events)
    Assert.Equal(Disabled, sim.World.WifiDevice)
    assertRoles onCable sim
    Assert.Equal("passing", (statusOf (sim.AsUser(1, Status))).CableProbe)
    assertInvariants sim

[<Fact>]
let ``the verdict of the cable survives a drop of its link`` () =
    let sim = failedOver ()
    let mark = sim.Mark

    // The link bounces, and the cable still has no Internet access behind it.
    sim.World.CableUp <- false
    sim.Run 20.0
    sim.World.CableUp <- true
    sim.Run 120.0

    let events = sim.Since mark
    // ICS never went back to a cable that does not work.
    Assert.Empty(enabledSources events)
    assertRoles onWifi sim
    Assert.Equal(demotedMetric, sim.World.UsbMetric)
    Assert.Equal("failing", (statusOf (sim.AsUser(1, Status))).CableProbe)
    assertInvariants sim

[<Fact>]
let ``a link that bounces under a failing cable does not move the metric`` () =
    let sim = failedOver ()
    let mark = sim.Mark

    // A burst: three drops of two seconds, two seconds apart, with the Internet still gone.
    for _ in 1..3 do
        sim.World.CableUp <- false
        sim.Run 2.0
        sim.World.CableUp <- true
        sim.Run 2.0

    sim.Run 60.0
    let events = sim.Since mark
    // The route never went back to the cable, not even for the seconds of a new demotion.
    Assert.Empty(routeActions events)
    Assert.Empty(enabledSources events)
    Assert.Equal(demotedMetric, sim.World.UsbMetric)
    assertRoles onWifi sim
    assertInvariants sim

[<Fact>]
let ``one failed probe of the Wi-Fi does not undo the demotion`` () =
    // The verdict of the Wi-Fi has its own count in a row: one probe without an answer is not
    // a verdict, and the checker of I13 must not ask for more than the engine does.
    let sim = failedOver ()
    let mark = sim.Mark
    sim.World.WifiInternet <- false
    check sim (sim.RunUntil((fun () -> countOf PortNames.Probe (sim.Since mark) = 1), 15.0)) "one round was expected"
    sim.World.WifiInternet <- true
    sim.Run 60.0

    Assert.Empty(routeActions (sim.Since mark))
    Assert.Equal("passing", (statusOf (sim.AsUser(1, Status))).WifiProbe)
    assertInvariants sim

[<Fact>]
let ``a Wi-Fi that stops answering gives the cable its metric back`` () =
    let sim = demotedSim ()
    Assert.Equal(demotedMetric, sim.World.UsbMetric)
    let mark = sim.Mark
    sim.World.WifiInternet <- false
    sim.Run 60.0

    Assert.Equal(AutomaticMetric, sim.World.UsbMetric)
    Assert.Equal<string list>([ setAutomatic ], routeActions (sim.Since mark))
    assertRoles onCable sim
    assertInvariants sim

// ---- what a real PC showed: the same network, and ICS still on a demoted cable -------------------------

[<Fact>]
let ``with cable and Wi-Fi in the same network nothing moves`` () =
    // The home topology: both uplinks behind one router. The Wi-Fi is not an independent uplink:
    // even when a fault shows on the cable only, there is nothing better to move to. Without
    // this rule the simulated PC, like the real one, would have ICS answer the probe of the
    // demoted cable through the Wi-Fi, and the metric would go up and down for ever.
    let sim = steadyProbing ()
    sim.World.SameSubnet <- true
    let mark = sim.Mark
    sim.World.UsbInternet <- false
    sim.Run 600.0

    let events = sim.Since mark
    Assert.Empty(routeActions events)
    Assert.Empty(enabledSources events)
    Assert.Equal(AutomaticMetric, sim.World.UsbMetric)
    assertRoles onCable sim

    check
        sim
        (logged
            (sprintf "ROUTE: %s and %s are on the same IPv4 network: the Wi-Fi is not an independent uplink, nothing moves." usb wifi)
            events)
        "no line for the same network"

    // The reserve is on, and both verdicts say what they saw.
    let status = statusOf (sim.AsUser(1, Status))
    Assert.Equal("failing", status.CableProbe)
    Assert.Equal("passing", status.WifiProbe)
    Assert.False status.CableDemoted
    assertInvariants sim

[<Fact>]
let ``a demoted cable is not probed while ICS still shares it`` () =
    // Between the demotion and the move of ICS, what leaves through the cable goes by the route
    // Windows prefers: the answer of that probe would not be about the cable.
    let sim = steadyProbing ()
    let mark = sim.Mark
    sim.World.UsbInternet <- false
    check sim (sim.RunUntil((fun () -> sim.World.UsbMetric = demotedMetric), 100.0)) "the cable was not demoted"
    let demotedAt = sim.Mark
    check sim (sim.RunUntil((fun () -> roles sim.World = onWifi), 200.0)) "ICS did not move to the Wi-Fi"
    let movedAt = sim.Mark
    sim.Run 60.0

    let probed (name: string) (events: TraceEvent seq) : int =
        callsOf PortNames.Probe events
        |> List.filter (fun event ->
            match event.Body with
            | Port call -> List.contains name call.Args
            | _ -> false)
        |> List.length

    let window = sim.World.TraceFrom demotedAt |> Array.filter (fun event -> event.Seq < movedAt)
    Assert.Equal(0, probed usb window)
    Assert.True(probed wifi window >= 5)
    // Once ICS has left the cable, the cable is probed again: that is how it can come back.
    Assert.True(probed usb (sim.Since movedAt) >= 3)
    Assert.True(probed usb (sim.Since mark) >= 3)
    assertInvariants sim

// ---- the metric ----------------------------------------------------------------------------------------

[<Fact>]
let ``a metric set by hand is left alone, and then nothing moves`` () =
    let sim = steadyProbing ()
    sim.World.UsbMetric <- ManualMetric 25
    let mark = sim.Mark
    sim.World.UsbInternet <- false
    sim.Run 600.0

    let events = sim.Since mark
    Assert.Equal(ManualMetric 25, sim.World.UsbMetric)
    Assert.Empty(routeActions events)
    Assert.Empty(enabledSources events)
    Assert.False(sim.World.HasMarker MarkerNames.CableDemoted)
    check sim (logged (sprintf "ROUTE: %s has a metric set by hand; the route cannot follow the probe." usb) events) "no line"
    assertRoles onCable sim
    Assert.False (statusOf (sim.AsUser(1, Status))).CableDemoted
    assertInvariants sim

[<Fact>]
let ``a metric set by hand to the demoted value is not taken for the service's own`` () =
    // The number alone proves nothing: only the marker says that a demotion is the service's.
    let sim = steadyProbing ()
    sim.World.UsbMetric <- demotedMetric
    let mark = sim.Mark
    sim.World.UsbInternet <- false
    sim.Run 300.0
    assertOk (sim.AsAdmin(1, Pause))
    sim.Run 60.0

    Assert.Equal(demotedMetric, sim.World.UsbMetric)
    Assert.Empty(routeActions (sim.Since mark))
    Assert.False(sim.World.HasMarker MarkerNames.CableDemoted)
    assertRoles onCable sim
    assertInvariants sim

[<Fact>]
let ``a demotion that fails moves nothing and is tried again after the spacing`` () =
    let sim = steadyProbing ()
    let mark = sim.Mark
    sim.World.SetFault(PortNames.SetInterfaceMetric, FailWith "netsh exit=1; simulated", WhileSet)
    sim.World.UsbInternet <- false
    sim.Run 300.0

    let events = sim.Since mark
    check sim (logged "ROUTE ERROR: demoting" events) "no error line"
    Assert.Equal(AutomaticMetric, sim.World.UsbMetric)
    Assert.Empty(enabledSources events)
    assertRoles onCable sim

    // Tried again no more often than FailureSpacingSeconds.
    let attempts = timesOf PortNames.SetInterfaceMetric events
    Assert.True(attempts.Length >= 2)

    for earlier, later in List.pairwise attempts do
        Assert.True(later - earlier >= probing.FailureSpacingSeconds)

    sim.World.ClearFault PortNames.SetInterfaceMetric
    check sim (sim.RunUntil((fun () -> sim.World.UsbMetric = demotedMetric), 70.0)) "the cable was not demoted after the fault"
    check sim (sim.RunUntil((fun () -> roles sim.World = onWifi), 40.0)) "ICS did not move"
    assertInvariants sim

[<Fact>]
let ``a change that went through but could not be read back is taken over at the next attempt`` () =
    let sim = steadyProbing ()
    let mark = sim.Mark
    sim.World.UsbInternet <- false
    // The first read of the metric (before the change) works, the one after it fails.
    sim.World.SetFault(PortNames.ReadInterfaceMetric, FailWith "simulated", FromCall(2, 1))
    check sim (sim.RunUntil((fun () -> sim.World.UsbMetric = demotedMetric), 100.0)) "the metric was not changed"
    Assert.False (statusOf (sim.AsUser(1, Status))).CableDemoted
    sim.Run 70.0

    Assert.True (statusOf (sim.AsUser(1, Status))).CableDemoted
    Assert.Equal<string list>([ setDemoted ], routeActions (sim.Since mark))
    assertInvariants sim

// ---- I16: nobody watching, no demotion -----------------------------------------------------------------

[<Fact>]
let ``pause gives the cable its metric back before the engine stops acting`` () =
    let sim = failedOver ()
    let mark = sim.Mark
    assertOk (sim.AsAdmin(1, Pause))

    Assert.Equal(AutomaticMetric, sim.World.UsbMetric)
    Assert.False(sim.World.HasMarker MarkerNames.CableDemoted)
    sim.Run 120.0
    Assert.Equal<string list>([ setAutomatic ], actions (sim.Since mark))

    // After the pause the engine knows nothing: it decides again on new evidence.
    assertOk (sim.AsAdmin(1, Resume))
    check sim (sim.RunUntil((fun () -> sim.World.UsbMetric = demotedMetric), 100.0)) "the cable was not demoted again"
    assertInvariants sim

[<Fact>]
let ``a pause and a resume with no tick in between do not leave the old verdicts in force`` () =
    let sim = failedOver ()
    assertOk (sim.AsAdmin(1, Pause))
    // The cable answers again while nobody is watching.
    sim.World.UsbInternet <- true
    assertOk (sim.AsAdmin(1, Resume))
    let mark = sim.Mark
    sim.Run 120.0

    // Nothing is decided on what the probes said before the pause.
    Assert.Empty(routeActions (sim.Since mark))
    Assert.Equal(AutomaticMetric, sim.World.UsbMetric)
    Assert.Equal("passing", (statusOf (sim.AsUser(1, Status))).CableProbe)
    assertInvariants sim

[<Fact>]
let ``a pause whose restore fails gives the metric back at a later tick`` () =
    let sim = failedOver ()
    sim.World.SetFault(PortNames.SetInterfaceMetric, FailWith "netsh exit=1; simulated", ForCalls 1)
    assertOk (sim.AsAdmin(1, Pause))
    Assert.Equal(demotedMetric, sim.World.UsbMetric)

    sim.Run 70.0
    Assert.Equal(AutomaticMetric, sim.World.UsbMetric)
    Assert.False(sim.World.HasMarker MarkerNames.CableDemoted)
    assertInvariants sim

[<Fact>]
let ``the passive state gives the cable its metric back`` () =
    let sim = failedOver ()
    sim.World.LegacyActive <- true
    sim.Run 60.0

    Assert.Equal(AutomaticMetric, sim.World.UsbMetric)
    Assert.False(sim.World.HasMarker MarkerNames.CableDemoted)
    assertInvariants sim

[<Fact>]
let ``an engine that starts undoes a demotion left by the one before`` () =
    let sim = failedOver ()
    Assert.Equal(demotedMetric, sim.World.UsbMetric)
    // The process dies: no stop, the marker stays.
    sim.RestartService()
    let mark = sim.Mark
    sim.Tick()

    Assert.Equal(AutomaticMetric, sim.World.UsbMetric)
    Assert.False(sim.World.HasMarker MarkerNames.CableDemoted)
    Assert.Equal<string list>([ setAutomatic ], routeActions (sim.Since mark))
    assertInvariants sim

[<Fact>]
let ``a marker of the demotion that cannot be read at the start is read again until it can`` () =
    let sim = failedOver ()
    // The process dies; the cable answers again; the first reads of the marker fail.
    sim.World.UsbInternet <- true
    sim.World.SetFaultFor(PortNames.GetMarker, MarkerNames.CableDemoted, FailWith "registry busy", ForCalls 3)
    sim.RestartService()
    sim.Run 4.0
    Assert.Equal(demotedMetric, sim.World.UsbMetric)

    sim.Run 20.0
    Assert.Equal(AutomaticMetric, sim.World.UsbMetric)
    Assert.False(sim.World.HasMarker MarkerNames.CableDemoted)
    assertInvariants sim

[<Fact>]
let ``an ordinary stop gives the metric back, the shutdown of Windows leaves it`` () =
    let stopped = failedOver ()
    stopped.Engine.Stopping()
    Assert.Equal(AutomaticMetric, stopped.World.UsbMetric)
    Assert.False(stopped.World.HasMarker MarkerNames.CableDemoted)

    // The stop is final: a tick that was already due does not demote the cable again.
    let mark = stopped.Mark
    stopped.Run 120.0
    Assert.Empty(actions (stopped.Since mark))
    Assert.Equal(AutomaticMetric, stopped.World.UsbMetric)

    // The active store ends with Windows: nothing is started after the notice.
    let shutting = failedOver ()
    let mark = shutting.Mark
    shutting.SystemShutdown()
    shutting.Engine.Stopping()
    Assert.Equal(demotedMetric, shutting.World.UsbMetric)
    Assert.Empty(actions (shutting.Since mark))

    // And the restart of Windows clears the metric and the marker by itself.
    shutting.Reboot 20.0
    Assert.Equal(AutomaticMetric, shutting.World.UsbMetric)
    Assert.False(shutting.World.HasMarker MarkerNames.CableDemoted)

// ---- manual commands -------------------------------------------------------------------------------------

[<Fact>]
let ``ics on shares the Wi-Fi while the cable is demoted`` () =
    let sim = failedOver ()
    assertOk (sim.AsAdmin(1, IcsOff))
    assertRoles icsOff sim
    assertOk (sim.AsAdmin(1, IcsOn))
    assertRoles onWifi sim
    assertInvariants sim

[<Fact>]
let ``ics on does not share a Wi-Fi that stopped answering, even while the metric could not be restored`` () =
    // The same rule as the ticks: the Wi-Fi takes the place of a cable that is Up only while it
    // passes the probe.
    let sim = failedOver ()
    sim.World.SetFault(PortNames.SetInterfaceMetric, FailWith "netsh exit=1; simulated", WhileSet)
    sim.World.WifiInternet <- false
    check sim (sim.RunUntil((fun () -> roles sim.World = onCable), 120.0)) "ICS did not go back to the cable"
    Assert.Equal(demotedMetric, sim.World.UsbMetric)

    assertOk (sim.AsAdmin(1, IcsOn))
    assertRoles onCable sim
    assertInvariants sim

// ---- the checkers of I12, I13 and I14 are not silent on a trace that breaks them -------------------------

let private named (name: string) (violations: Violation list) : bool =
    violations |> List.exists (fun violation -> violation.Invariant = name)

[<Fact>]
let ``the checkers of the probe speak when the trace does not fit the settings`` () =
    let events = (failedOver ()).World.Trace
    Assert.Empty(Invariants.all probing events)

    // The same trace read with the probe off: probes and a changed metric must not be there.
    Assert.True(named "I12" (Invariants.i12 settings events))
    // Read as if fifty failures in a row were needed: the cable never had that many.
    Assert.True(named "I13" (Invariants.i13 { probing with ProbeFailCount = 50 } events))
    // Read as if the Wi-Fi had to pass five probes in a row: it was trusted after three.
    Assert.True(named "I13" (Invariants.i13 { probing with ProbeRecoverCount = 5 } events))
    // Read as if the demoted metric were another: ICS went to the Wi-Fi with the cable Up.
    Assert.True(named "I14" (Invariants.i14 { probing with DemotedMetric = 8000 } events))
