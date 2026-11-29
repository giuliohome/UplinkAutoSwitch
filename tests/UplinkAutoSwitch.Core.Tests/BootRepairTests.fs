/// The boot repair (DESIGN.md, section 6.6): ICS left enabled across a restart of Windows is
/// switched off once, with verification, and then the normal rules enable it again. Two volatile
/// markers follow it across restarts of the service: BootHandled and BootPending.
module UplinkAutoSwitch.Core.Tests.BootRepairTests

open Xunit
open UplinkAutoSwitch
open UplinkAutoSwitch.Testing
open UplinkAutoSwitch.Core.Tests.Support

/// The PC right after a boot, with ICS still shared from the cable as it was before.
let private bootedWithIcsOn () : FakeWorld =
    let world = bootWorld ()
    world.SetIcs([ usb ], [ power ])
    world

/// ICS operations, system actions and marker writes, in order; markers by name only.
let private steps (events: TraceEvent seq) : string list =
    events
    |> Seq.choose (fun event ->
        match event.Body with
        | Port call when call.Kind = MarkerWrite -> Some(sprintf "%s:%s" call.Name (List.head call.Args))
        | Port call when call.Kind = SystemAction || call.Name = PortNames.ReadIcs -> Some call.Name
        | _ -> None)
    |> List.ofSeq

let private handled (world: FakeWorld) : bool = world.HasMarker MarkerNames.BootHandled
let private pending (world: FakeWorld) : bool = world.HasMarker MarkerNames.BootPending

// ---- the repair ------------------------------------------------------------------------------------

[<Fact>]
let ``service started 20 s after the boot with ICS on: one verified switch-off, the marker after the verification, then ICS is enabled again`` () =
    let world = bootedWithIcsOn ()
    let sim = start world

    // The decision is open from the start, and written down for a restart of the service.
    Assert.True(pending world)
    Assert.False(handled world)

    sim.Run 8.0
    Assert.Empty(actions world.Trace)
    Assert.False(handled world)

    // The uplink has had its gateway for 10 s: the repair runs.
    sim.Run 4.0
    let offs = callsOf PortNames.DisableIcsRaw world.Trace
    Assert.Equal(1, offs.Length)
    Assert.Equal(30.0, (List.head offs).Uptime)

    let tick = steps (sameScope world.Trace (List.head offs))
    let position (name: string) : int = List.findIndex ((=) name) tick
    let verifying = position PortNames.DisableIcsRaw + 1
    Assert.Equal(PortNames.ReadIcs, tick.[position PortNames.DisableIcsRaw - 1])
    Assert.Equal(PortNames.ReadIcs, tick.[verifying])
    // BootHandled is written after the read that proves ICS off, never before.
    Assert.True(position "SetMarker:BootHandled" > verifying, sprintf "%A" tick)
    Assert.Contains("RemoveMarker:BootPending", tick)
    Assert.Contains(PortNames.RestartAdapter, tick)
    Assert.True(handled world)
    Assert.False(pending world)
    assertRoles icsOff sim

    // The normal rules take over: enabled again once the restarted adapter has been Up for 10 s.
    sim.Run 60.0
    Assert.Equal<float list>([ 46.0 ], timesOf PortNames.EnableIcsRaw world.Trace)
    Assert.Equal(1, countOf PortNames.DisableIcsRaw world.Trace)
    assertRoles onCable sim
    assertInvariants sim

[<Fact>]
let ``ICS already off at the first read: nothing to repair, and the boot is marked as handled`` () =
    let world = bootWorld ()
    let sim = start world
    Assert.True(pending world)
    sim.Run 2.0
    Assert.True(handled world)
    Assert.False(pending world)
    sim.Run 60.0
    Assert.Empty(callsOf PortNames.DisableIcsRaw world.Trace)
    Assert.Equal<float list>([ 30.0 ], timesOf PortNames.EnableIcsRaw world.Trace)
    assertInvariants sim

[<Fact>]
let ``without a stable uplink the repair runs BootRepairDelaySeconds after the start of the service`` () =
    let world = bootedWithIcsOn ()
    world.UsbGateway <- false
    let sim = start world
    sim.Run 58.0
    Assert.Empty(callsOf PortNames.DisableIcsRaw world.Trace)
    sim.Run 4.0
    Assert.Equal<float list>([ 20.0 + settings.BootRepairDelaySeconds ], timesOf PortNames.DisableIcsRaw world.Trace)
    Assert.True(handled world)
    assertRoles icsOff sim
    assertInvariants sim

[<Fact>]
let ``while the repair is pending the other ICS rules do not run`` () =
    // The second router is unplugged and ICS shares the cable: rule 4 would wait 600 s. The repair does not.
    let world = bootedWithIcsOn ()
    world.PrivateLink <- false
    world.SetFault(PortNames.DisableIcsRaw, FailWith "simulated DisableSharing failure", ForCalls 3)
    let sim = start world
    sim.Run 300.0
    Assert.Empty(enabledSources world.Trace)
    Assert.Equal<float list>([ 30.0; 90.0; 150.0; 210.0 ], timesOf PortNames.DisableIcsRaw world.Trace)
    assertRoles icsOff sim
    assertInvariants sim

[<Fact>]
let ``a COM error at boot, reads failing for 30 s: the repair runs at the first read that works`` () =
    let world = bootedWithIcsOn ()
    world.SetFault(PortNames.ReadIcs, FailWith "simulated COM failure at boot", UntilUptime 50.0)
    let sim = start world
    sim.Run 28.0
    Assert.Empty(actions world.Trace)
    Assert.False(handled world)
    Assert.True(pending world)

    sim.Run 4.0
    Assert.Equal<float list>([ 50.0 ], timesOf PortNames.DisableIcsRaw world.Trace)
    Assert.True(handled world)

    sim.Run 60.0
    Assert.Equal(1, countOf PortNames.DisableIcsRaw world.Trace)
    Assert.Equal(1, countOf PortNames.EnableIcsRaw world.Trace)
    assertRoles onCable sim
    assertInvariants sim

[<Fact>]
let ``a switch-off that fails twice: the repair stays open, is retried every 60 s, and the marker comes only with the verified one`` () =
    for fault in [ FailWith "simulated DisableSharing failure"; ThrowWith "simulated COM exception" ] do
        let world = bootedWithIcsOn ()
        world.SetFault(PortNames.DisableIcsRaw, fault, ForCalls 2)
        let sim = start world
        sim.Run 128.0

        Assert.Equal<float list>([ 30.0; 90.0 ], timesOf PortNames.DisableIcsRaw world.Trace)
        Assert.False(handled world)
        Assert.True(pending world)
        // Nothing else moves while the repair is open.
        Assert.Empty(enabledSources world.Trace)
        Assert.Empty(callsOf PortNames.RestartAdapter world.Trace)
        assertRoles onCable sim

        sim.Run 24.0
        Assert.Equal<float list>([ 30.0; 90.0; 150.0 ], timesOf PortNames.DisableIcsRaw world.Trace)
        Assert.True(handled world)
        Assert.False(pending world)

        sim.Run 60.0
        Assert.Equal(1, countOf PortNames.EnableIcsRaw world.Trace)
        assertRoles onCable sim
        assertInvariants sim

[<Fact>]
let ``a switch-off that reports success without effect is not taken for a repair`` () =
    let world = bootedWithIcsOn ()
    world.DisableIcsMode <- NoEffect
    let sim = start world
    sim.Run 180.0
    Assert.Equal<float list>([ 30.0; 90.0; 150.0 ], timesOf PortNames.DisableIcsRaw world.Trace)
    Assert.False(handled world)
    Assert.Empty(enabledSources world.Trace)

    world.DisableIcsMode <- Works
    sim.Run 60.0
    Assert.Equal<float list>([ 30.0; 90.0; 150.0; 210.0 ], timesOf PortNames.DisableIcsRaw world.Trace)
    Assert.True(handled world)
    assertInvariants sim

[<Fact>]
let ``a repair that keeps failing is retried once a minute for as long as it takes: no ten-minute stop`` () =
    let world = bootedWithIcsOn ()
    world.SetFault(PortNames.DisableIcsRaw, FailWith "simulated DisableSharing failure", WhileSet)
    let sim = start world
    sim.Run 1200.0
    let attempts = timesOf PortNames.DisableIcsRaw world.Trace
    Assert.Equal<float list>([ for index in 0..19 -> 30.0 + 60.0 * float index ], attempts)
    Assert.False(handled world)
    Assert.Empty(enabledSources world.Trace)
    assertInvariants sim

[<Fact>]
let ``a read that shows ICS off closes a pending repair: nothing is left to repair`` () =
    let world = bootedWithIcsOn ()
    world.SetFault(PortNames.DisableIcsRaw, FailWith "simulated DisableSharing failure", WhileSet)
    let sim = start world
    sim.Run 40.0
    Assert.Equal(1, countOf PortNames.DisableIcsRaw world.Trace)
    Assert.False(handled world)

    // Someone switches ICS off by hand.
    world.SetIcs([], [])
    sim.Run 12.0
    Assert.True(handled world)
    Assert.False(pending world)

    sim.Run 200.0
    // No further switch-off: the next thing the engine does is enable ICS by the normal rules.
    Assert.Equal(1, countOf PortNames.DisableIcsRaw world.Trace)
    Assert.Equal(1, countOf PortNames.EnableIcsRaw world.Trace)
    assertRoles onCable sim
    assertInvariants sim

[<Fact>]
let ``a switch-off that went through although it reported an error: the next read closes the repair`` () =
    let world = bootedWithIcsOn ()
    world.DisableIcsMode <- AppliedThenError "simulated timeout"
    let sim = start world
    sim.Run 60.0
    Assert.Equal<float list>([ 30.0 ], timesOf PortNames.DisableIcsRaw world.Trace)
    Assert.True(handled world)
    world.DisableIcsMode <- Works
    sim.Run 100.0
    Assert.Equal(1, countOf PortNames.DisableIcsRaw world.Trace)
    Assert.Equal(1, countOf PortNames.EnableIcsRaw world.Trace)
    assertRoles onCable sim
    assertInvariants sim

// ---- when not to repair ----------------------------------------------------------------------------

[<Fact>]
let ``a first start long after the boot, with no marker, does not touch an ICS that works`` () =
    let world = FakeWorld(settings, 1200.0)
    world.SetIcs([ usb ], [ power ])
    let sim = start world
    sim.Run 600.0
    Assert.Empty(actions world.Trace)
    assertRoles onCable sim
    assertInvariants sim

[<Fact>]
let ``a completed repair is not repeated by a restart of the service, early or late in the boot`` () =
    let world = bootedWithIcsOn ()
    let sim = start world
    sim.Run 80.0
    Assert.Equal(1, countOf PortNames.DisableIcsRaw world.Trace)
    assertRoles onCable sim

    // Restart at uptime 100: still inside BootRepairUptimeSeconds, ICS is on again.
    sim.RestartService()
    sim.Run 200.0
    Assert.Equal(1, countOf PortNames.DisableIcsRaw world.Trace)

    world.Advance 5000.0
    sim.RestartService()
    sim.Run 200.0
    Assert.Equal(1, countOf PortNames.DisableIcsRaw world.Trace)
    Assert.Equal(1, countOf PortNames.EnableIcsRaw world.Trace)
    assertRoles onCable sim
    assertInvariants sim

[<Fact>]
let ``after a restart of Windows the repair runs again`` () =
    let world = bootedWithIcsOn ()
    let sim = start world
    sim.Run 3600.0
    Assert.Equal(1, countOf PortNames.DisableIcsRaw world.Trace)
    assertRoles onCable sim

    // Windows restarts with ICS on: the markers are gone.
    let mark = sim.Mark
    sim.Reboot 25.0
    Assert.False(handled world)
    assertRoles onCable sim
    sim.Run 80.0
    Assert.Equal<float list>([ 35.0 ], timesOf PortNames.DisableIcsRaw (sim.Since mark))
    Assert.Equal(1, countOf PortNames.EnableIcsRaw (sim.Since mark))
    Assert.True(handled world)
    assertRoles onCable sim
    assertInvariants sim

// ---- restarts of the service with the repair still open ----------------------------------------------

[<Fact>]
let ``a service that restarts after 600 s with the repair still pending repairs all the same`` () =
    let world = bootedWithIcsOn ()
    world.SetFault(PortNames.DisableIcsRaw, FailWith "simulated DisableSharing failure", WhileSet)
    let sim = start world
    sim.Run 620.0
    Assert.False(handled world)
    Assert.True(pending world)
    let failed = countOf PortNames.DisableIcsRaw world.Trace
    Assert.True(failed >= 9, sprintf "%d attempts" failed)

    // Uptime 640: past BootRepairUptimeSeconds. BootPending says the decision is still open.
    sim.RestartService()
    world.ClearFault PortNames.DisableIcsRaw
    let mark = sim.Mark
    sim.Run 120.0
    Assert.Equal(1, countOf PortNames.DisableIcsRaw (sim.Since mark))
    Assert.True(handled world)
    Assert.False(pending world)
    Assert.Equal(1, countOf PortNames.EnableIcsRaw (sim.Since mark))
    assertRoles onCable sim
    assertInvariants sim

[<Fact>]
let ``a service that restarts after 600 s without ever having read ICS repairs all the same`` () =
    let world = bootedWithIcsOn ()
    world.SetFault(PortNames.ReadIcs, FailWith "simulated COM failure", WhileSet)
    let sim = start world
    sim.Run 700.0
    Assert.Empty(actions world.Trace)
    Assert.True(pending world)

    sim.RestartService()
    world.ClearFault PortNames.ReadIcs
    let mark = sim.Mark
    sim.Run 120.0
    Assert.Equal(1, countOf PortNames.DisableIcsRaw (sim.Since mark))
    Assert.True(handled world)
    assertInvariants sim

[<Fact>]
let ``when BootPending could never be written, a restart after 600 s takes the boot as not its to repair`` () =
    let world = bootedWithIcsOn ()
    world.SetFaultFor(PortNames.SetMarker, MarkerNames.BootPending, FailWith "simulated registry failure", WhileSet)
    world.SetFault(PortNames.DisableIcsRaw, FailWith "simulated DisableSharing failure", WhileSet)
    let sim = start world
    sim.Run 700.0
    Assert.False(pending world)
    // The engine that saw the boot keeps trying.
    Assert.True(countOf PortNames.DisableIcsRaw world.Trace >= 10)

    sim.RestartService()
    world.ClearFaults()
    let mark = sim.Mark
    sim.Run 300.0
    Assert.Empty(callsOf PortNames.DisableIcsRaw (sim.Since mark))
    assertRoles onCable sim
    assertInvariants sim

[<Fact>]
let ``a BootHandled that could not be written is written by a later tick, and then a restart does not repair again`` () =
    let world = bootedWithIcsOn ()
    world.SetFaultFor(PortNames.SetMarker, MarkerNames.BootHandled, FailWith "simulated registry failure", UntilUptime 60.0)
    let sim = start world
    sim.Run 34.0
    // Repaired at 30, but the marker is not there yet.
    Assert.Equal(1, countOf PortNames.DisableIcsRaw world.Trace)
    Assert.False(handled world)

    sim.Run 60.0
    Assert.True(handled world)
    assertRoles onCable sim

    sim.RestartService()
    sim.Run 200.0
    Assert.Equal(1, countOf PortNames.DisableIcsRaw world.Trace)
    assertInvariants sim

// ---- the repair and the rest ---------------------------------------------------------------------

[<Fact>]
let ``a public side that is a Wi-Fi on a foreign network is repaired at once, without waiting for an uplink or for the minute`` () =
    let world = bootWorld ()
    world.CableUp <- false
    world.SetInRange(home, false)
    world.SetInRange(foreign, true)
    world.WifiDevice <- Enabled
    world.Associate foreign
    world.SetIcs([ wifi ], [ power ])
    let sim = start world
    sim.Run 10.0
    Assert.Equal<float list>([ 20.0 ], timesOf PortNames.DisableIcsRaw world.Trace)
    Assert.True(handled world)
    assertRoles icsOff sim
    assertInvariants sim

    // The same share on the home network, with no usable uplink, waits for the minute.
    let other = bootWorld ()
    other.CableUp <- false
    other.WifiGateway <- false
    shareFromWifi other
    let quiet = start other
    quiet.Run 100.0
    Assert.Equal<float list>([ 80.0 ], timesOf PortNames.DisableIcsRaw other.Trace)
    assertInvariants quiet

[<Fact>]
let ``during a suspension the repair does not wait`` () =
    // No gateway, so no stable uplink: alone, the repair would run at uptime 80.
    let world = bootedWithIcsOn ()
    world.UsbGateway <- false
    world.SetFault(PortNames.DisableIcsRaw, FailWith "simulated DisableSharing failure", ForCalls 1)
    let sim = start world
    sim.Run 4.0
    Assert.Empty(actions world.Trace)

    // The shutdown script: the switch-off of the request fails, but the connection holds a shutdown.
    let prepare = sim.AsUser(7, ShutdownPrepare)
    assertCode ResponseCode.IcsFailed prepare
    sim.Run 2.0
    // One switch-off by the request, one by the very next tick.
    Assert.Equal<float list>([ 24.0; 24.0 ], timesOf PortNames.DisableIcsRaw world.Trace)
    Assert.True(handled world)
    assertRoles icsOff sim
    sim.Run 200.0
    Assert.Empty(enabledSources world.Trace)
    assertInvariants sim

[<Fact>]
let ``a verified switch-off asked by a client closes the repair`` () =
    let world = bootedWithIcsOn ()
    let sim = start world
    sim.Run 4.0
    let prepare = sim.AsUser(7, ShutdownPrepare)
    assertOk prepare
    Assert.True(handled world)
    Assert.False(pending world)
    assertOk (sim.AsUser(7, ShutdownCancel false))
    sim.CloseSession 7
    sim.Run 100.0
    // The only switch-off is the one of the request; the tick repairs nothing.
    Assert.Equal<float list>([ 24.0 ], timesOf PortNames.DisableIcsRaw world.Trace)
    assertRoles onCable sim
    assertInvariants sim

[<Fact>]
let ``a successful ics-on closes the repair: what the user asked for is not switched off`` () =
    let world = bootedWithIcsOn ()
    world.UsbGateway <- false
    let sim = start world
    sim.Run 4.0
    assertOk (sim.AsAdmin(1, IcsOn))
    Assert.True(handled world)
    sim.Run 300.0
    Assert.Empty(callsOf PortNames.DisableIcsRaw world.Trace)
    assertRoles onCable sim
    assertInvariants sim

[<Fact>]
let ``a service that stays passive until after 600 s drops the repair: a boot it did not manage is not repaired later`` () =
    let world = bootedWithIcsOn ()
    world.LegacyActive <- true
    let sim = start world
    sim.Run 560.0
    Assert.Empty(actions world.Trace)
    Assert.False(handled world)

    sim.Run 40.0
    Assert.True(handled world)
    Assert.False(pending world)

    // The PowerShell controller stops: the service takes over and leaves ICS as it is.
    world.LegacyActive <- false
    sim.Run 400.0
    Assert.Empty(callsOf PortNames.DisableIcsRaw world.Trace)
    assertRoles onCable sim
    assertInvariants sim

[<Fact>]
let ``a service that was passive only for the first minutes still repairs when it takes over`` () =
    let world = bootedWithIcsOn ()
    world.LegacyActive <- true
    let sim = start world
    sim.Run 280.0
    Assert.Empty(actions world.Trace)
    world.LegacyActive <- false
    sim.Run 120.0
    Assert.Equal(1, countOf PortNames.DisableIcsRaw world.Trace)
    Assert.True(handled world)
    assertRoles onCable sim
    assertInvariants sim

[<Fact>]
let ``a service paused until after 600 s drops the repair too`` () =
    let world = bootedWithIcsOn ()
    let sim = start world
    assertOk (sim.AsAdmin(1, Pause))
    sim.Run 600.0
    Assert.Empty(actions world.Trace)
    Assert.True(handled world)
    assertOk (sim.AsAdmin(1, Resume))
    sim.Run 300.0
    Assert.Empty(callsOf PortNames.DisableIcsRaw world.Trace)
    assertRoles onCable sim
    assertInvariants sim

[<Fact>]
let ``the status says where the repair stands`` () =
    let world = bootedWithIcsOn ()
    world.SetFault(PortNames.ReadIcs, FailWith "simulated COM failure", UntilUptime 24.0)
    world.SetFault(PortNames.DisableIcsRaw, FailWith "simulated DisableSharing failure", ForCalls 1)
    let sim = start world
    let undecided = (sim.Engine.Snapshot()).BootRepair
    sim.Run 6.0
    let open' = (sim.Engine.Snapshot()).BootRepair
    sim.Run 100.0
    let closed = (sim.Engine.Snapshot()).BootRepair

    // Three different words; the last one is what a service with nothing to repair says.
    let nothingToRepair = ((start (lateWorld ())).Engine.Snapshot()).BootRepair
    Assert.Equal(nothingToRepair, closed)
    Assert.Equal(3, List.length (List.distinct [ undecided; open'; closed ]))
    Assert.True(handled world)
    assertInvariants sim
