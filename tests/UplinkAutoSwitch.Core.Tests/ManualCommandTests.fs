/// Manual commands, pause, the passive state next to the PowerShell controller, and status
/// (DESIGN.md, sections 7, 9 and 10): everything goes through the service and the answer tells
/// what really happened.
module UplinkAutoSwitch.Core.Tests.ManualCommandTests

open System
open Xunit
open UplinkAutoSwitch
open UplinkAutoSwitch.Testing
open UplinkAutoSwitch.Core.Tests.Support

let private cableShare: IcsState = IcsState.createListed [ usb ] [ power ] [ usb; power ]

/// A quiet PC whose second router is unplugged: ICS off. Uptime 5060.
let private withoutDx () : Sim =
    let world = lateWorld ()
    world.PrivateLink <- false
    let sim = start world
    sim.Run 60.0
    sim

// ---- who may ask ---------------------------------------------------------------------------------

[<Fact>]
let ``the manual commands need an elevated administrator or LocalSystem; anyone else gets unauthorized and nothing happens`` () =
    for request in [ IcsOn; IcsOff; IcsAuto; Pause; Resume ] do
        let sim = steady ()
        let world = sim.World
        let mark = sim.Mark
        let lines = world.LogCount
        let answer = sim.AsUser(3, request)

        assertCode ResponseCode.Unauthorized answer
        Assert.Equal(None, answer.Ics)
        // Not one port call that changes anything, not even a read of ICS.
        Assert.Empty(sim.Since mark |> Array.filter Trace.isMutation)
        Assert.Equal(0, countOf PortNames.ReadIcs (sim.Since mark))
        Assert.Equal(lines, world.LogCount)
        // The answer still carries the status: the client can show where things stand.
        Assert.Equal("auto", (statusOf answer).Mode)

        sim.Run 60.0
        assertRoles onCable sim
        Assert.Equal("auto", (statusOf (sim.AsUser(3, Status))).Mode)
        assertInvariants sim

[<Fact>]
let ``an elevated administrator and LocalSystem may send every manual command`` () =
    for identity in [ admin; system ] do
        let sim = steady ()
        assertOk (sim.Send(identity, 3, IcsOff))
        assertOk (sim.Send(identity, 3, IcsAuto))
        assertOk (sim.Send(identity, 3, IcsOn))
        assertOk (sim.Send(identity, 3, Pause))
        assertOk (sim.Send(identity, 3, Resume))
        assertInvariants sim

[<Fact>]
let ``status and the shutdown requests are open to every user admitted to the pipe`` () =
    let sim = steady ()
    assertOk (sim.AsUser(3, Status))
    assertOk (sim.AsUser(3, ShutdownPrepare))
    assertOk (sim.AsUser(3, ShutdownConfirm))
    assertOk (sim.AsUser(3, ShutdownCancel false))
    assertOk (sim.AsUser(4, ShutdownCancel true))
    assertInvariants sim

// ---- ics-on ----------------------------------------------------------------------------------------

[<Fact>]
let ``ics-on with the cable Up shares the cable, verifies, restarts the adapter and answers with the roles it read`` () =
    let sim = withoutDx ()
    let mark = sim.Mark
    let answer = sim.AsAdmin(1, IcsOn)

    assertOk answer
    Assert.Equal(Some cableShare, answer.Ics)
    Assert.Empty(answer.Warnings)

    Assert.Equal<string list>(
        [ sprintf "EnableIcsRaw(%s, %s)" usb power; sprintf "RestartAdapter(%s)" power ],
        actions (sim.Since mark)
    )

    Assert.Equal<string list>([ PortNames.EnableIcsRaw; PortNames.ReadIcs; PortNames.RestartAdapter ], operations (sim.Since mark))
    assertRoles onCable sim
    assertInvariants sim

[<Fact>]
let ``ics-on shares the cable even when it has no gateway: the link is enough for an explicit request`` () =
    let world = lateWorld ()
    world.UsbGateway <- false
    let sim = start world
    sim.Run 60.0
    assertRoles icsOff sim
    assertOk (sim.AsAdmin(1, IcsOn))
    assertRoles onCable sim
    assertInvariants sim

[<Fact>]
let ``ics-on without the cable shares the Wi-Fi when it is on the home network, at once`` () =
    let world = lateWorld ()
    world.CableUp <- false
    wifiOnHome world
    let sim = start world
    sim.Run 20.0
    // The rules would wait 180 s; the administrator does not have to.
    Assert.Empty(enabledSources world.Trace)
    let answer = sim.AsAdmin(1, IcsOn)
    assertOk answer
    Assert.Equal(Some(IcsState.createListed [ wifi ] [ power ] [ usb; wifi; power ]), answer.Ics)
    assertRoles onWifi sim
    sim.Run 300.0
    assertRoles onWifi sim
    Assert.Equal<string list>([ wifi ], enabledSources world.Trace)
    assertInvariants sim

[<Fact>]
let ``ics-on without a home uplink answers no-uplink and touches nothing`` () =
    let arrangements: (string * (FakeWorld -> unit)) list =
        [ "Wi-Fi device disabled", ignore
          "Wi-Fi not associated", (fun world -> world.WifiDevice <- Enabled)
          "Wi-Fi on a foreign network",
          (fun world ->
              world.WifiDevice <- Enabled
              world.SetInRange(foreign, true)
              world.Associate foreign)
          "Wi-Fi on a network whose name differs by case",
          (fun world ->
              world.WifiDevice <- Enabled
              world.Associate(home.ToLowerInvariant())) ]

    for name, arrange in arrangements do
        let world = lateWorld ()
        world.CableUp <- false
        world.SetInRange(home, false)
        arrange world
        let sim = start world
        let mark = sim.Mark
        let answer = sim.AsAdmin(1, IcsOn)
        Assert.True((answer.Code = ResponseCode.NoUplink && not answer.Ok), sprintf "%s: answered %s" name answer.Code)
        Assert.Empty(sim.Since mark |> Array.filter Trace.isMutation)
        assertRoles icsOff sim
        assertInvariants sim

[<Fact>]
let ``ics-on is refused with hold-active during a shutdown hold, open or confirmed`` () =
    let sim = steady ()
    let world = sim.World
    assertOk (sim.AsUser(7, ShutdownPrepare))

    let mark = sim.Mark
    assertCode ResponseCode.HoldActive (sim.AsAdmin(1, IcsOn))
    assertCode ResponseCode.HoldActive (sim.AsSystem(1, IcsOn))
    Assert.Empty(sim.Since mark |> Array.filter Trace.isMutation)

    assertOk (sim.AsUser(7, ShutdownConfirm))
    sim.CloseSession 7
    assertCode ResponseCode.HoldActive (sim.AsAdmin(1, IcsOn))
    sim.RestartService()
    assertCode ResponseCode.HoldActive (sim.AsAdmin(1, IcsOn))
    Assert.Empty(enabledSources (sim.Since mark))
    assertRoles icsOff sim

    // Once the confirmation is withdrawn the request is accepted.
    assertOk (sim.AsUser(2, ShutdownCancel true))
    assertOk (sim.AsAdmin(1, IcsOn))
    assertRoles onCable sim
    Assert.False(world.HasMarker MarkerNames.ShutdownConfirmedAt)
    assertInvariants sim

[<Fact>]
let ``ics-on that does not take effect answers ics-failed with the roles as they really are`` () =
    // Reports success, changes nothing: the read shows ICS off.
    let noEffect = withoutDx ()
    noEffect.World.EnableIcsMode <- NoEffect
    let first = noEffect.AsAdmin(1, IcsOn)
    assertCode ResponseCode.IcsFailed first
    Assert.Equal(Some(offListing [ usb; power ]), first.Ics)
    Assert.Equal(0, countOf PortNames.RestartAdapter noEffect.World.Trace)
    assertInvariants noEffect

    // Only the public side: the answer shows exactly that.
    let half = withoutDx ()
    half.World.EnableIcsMode <- PublicOnly
    let second = half.AsAdmin(1, IcsOn)
    assertCode ResponseCode.IcsFailed second
    Assert.Equal(Some(IcsState.createListed [ usb ] [] [ usb; power ]), second.Ics)
    Assert.Equal(0, countOf PortNames.RestartAdapter half.World.Trace)
    assertInvariants half

    // The call fails or throws: ICS is as it was.
    for fault in [ FailWith "simulated EnableSharing failure"; ThrowWith "simulated COM exception" ] do
        let failing = withoutDx ()
        failing.World.SetFault(PortNames.EnableIcsRaw, fault, WhileSet)
        let third = failing.AsAdmin(1, IcsOn)
        assertCode ResponseCode.IcsFailed third
        Assert.Equal(Some(offListing [ usb; power ]), third.Ics)
        assertInvariants failing

    // Nothing can be read afterwards: no roles in the answer, and still not ok.
    let blind = withoutDx ()
    blind.World.SetFault(PortNames.ReadIcs, FailWith "simulated COM failure", WhileSet)
    let fourth = blind.AsAdmin(1, IcsOn)
    assertCode ResponseCode.IcsFailed fourth
    Assert.Equal(None, fourth.Ics)
    assertInvariants blind

[<Fact>]
let ``a failed ics-on does not end a manual off`` () =
    let sim = steady ()
    assertOk (sim.AsAdmin(1, IcsOff))
    sim.World.EnableIcsMode <- NoEffect
    assertCode ResponseCode.IcsFailed (sim.AsAdmin(1, IcsOn))
    Assert.Equal("manual-off", (statusOf (sim.AsUser(1, Status))).Mode)
    sim.World.EnableIcsMode <- Works
    let mark = sim.Mark
    sim.Run 300.0
    Assert.Empty(enabledSources (sim.Since mark))
    assertInvariants sim

[<Fact>]
let ``ics-on restarts the countdown of the private side: with the second router unplugged ICS stays on for 600 s more`` () =
    let sim = withoutDx ()
    let world = sim.World
    sim.Run 700.0
    // The private side has been down for more than 600 s: without the request ICS would go at once.
    let asked = world.Now
    assertOk (sim.AsAdmin(1, IcsOn))
    assertRoles onCable sim
    sim.Run 598.0
    Assert.Empty(callsOf PortNames.DisableIcsRaw world.Trace)
    assertRoles onCable sim
    sim.Run 4.0
    Assert.Equal<float list>([ asked + settings.DisableDelaySeconds ], timesOf PortNames.DisableIcsRaw world.Trace)
    assertRoles icsOff sim
    assertInvariants sim

[<Fact>]
let ``requests of a client are not held back by the spacing or by the attempt limit`` () =
    let sim = withoutDx ()
    let mark = sim.Mark

    for _ in 1..5 do
        assertOk (sim.AsAdmin(1, IcsOn))
        assertOk (sim.AsAdmin(1, IcsOff))

    assertOk (sim.AsAdmin(1, IcsAuto))
    Assert.Equal(5, countOf PortNames.EnableIcsRaw (sim.Since mark))
    Assert.Equal(5, countOf PortNames.DisableIcsRaw (sim.Since mark))
    Assert.Equal(10, countOf PortNames.RestartAdapter (sim.Since mark))
    assertInvariants sim

[<Fact>]
let ``a failed restart of the private adapter after a verified manual change is a warning, not a failure`` () =
    let sim = withoutDx ()
    let world = sim.World
    world.SetFault(PortNames.RestartAdapter, FailWith "simulated MSFT_NetAdapter.Restart failure 0x80041001", WhileSet)

    let on = sim.AsAdmin(1, IcsOn)
    assertOk on
    Assert.Equal(Some cableShare, on.Ics)
    Assert.Equal(1, on.Warnings.Length)
    Assert.Contains("simulated MSFT_NetAdapter.Restart failure 0x80041001", List.head on.Warnings)
    Assert.Contains(power, List.head on.Warnings)
    assertRoles onCable sim

    let off = sim.AsAdmin(1, IcsOff)
    assertOk off
    Assert.Equal(1, off.Warnings.Length)
    Assert.Contains("simulated MSFT_NetAdapter.Restart failure 0x80041001", List.head off.Warnings)
    assertRoles icsOff sim
    // It is in the log as well.
    Assert.True(logged "simulated MSFT_NetAdapter.Restart failure 0x80041001" world.Trace)

    // The prepare of the shutdown script carries the same warning.
    assertOk (sim.AsAdmin(1, IcsOn))
    let prepare = sim.AsUser(7, ShutdownPrepare)
    assertOk prepare
    Assert.Equal(1, prepare.Warnings.Length)

    // With the adapter restarting fine there is no warning.
    world.ClearFault PortNames.RestartAdapter
    assertOk (sim.AsUser(7, ShutdownCancel false))
    let quiet = sim.AsAdmin(1, IcsOn)
    assertOk quiet
    Assert.Empty(quiet.Warnings)
    assertInvariants sim

[<Fact>]
let ``a failed restart after a change decided by the engine is logged and the change still counts as done`` () =
    let world = lateWorld ()
    world.SetFault(PortNames.RestartAdapter, FailWith "simulated restart failure", WhileSet)
    let sim = start world
    sim.Run 600.0
    // One activation, not one per minute: the change worked, only the restart did not.
    Assert.Equal<float list>([ 5010.0 ], timesOf PortNames.EnableIcsRaw world.Trace)
    Assert.Equal(1, countOf PortNames.RestartAdapter world.Trace)
    Assert.True(logged "simulated restart failure" world.Trace)
    assertRoles onCable sim
    // A warning of a tick never leaks into the answer to a later request.
    Assert.Empty((sim.AsUser(1, Status)).Warnings)
    assertInvariants sim

// ---- ics-off and ics-auto ----------------------------------------------------------------------------

[<Fact>]
let ``ics-off: verified off, and nothing enables until ics-auto, not even across a restart of the service`` () =
    let sim = steady ()
    let world = sim.World
    let mark = sim.Mark
    let off = sim.AsAdmin(1, IcsOff)

    assertOk off
    Assert.Equal<string list>([ power; usb ], off.Changed)
    Assert.Equal(Some(offListing [ usb; power ]), off.Ics)
    Assert.Empty(off.Warnings)
    Assert.Equal("manual-off", (statusOf off).Mode)
    Assert.True(world.HasMarker MarkerNames.ManualOff)

    Assert.Equal<string list>(
        [ PortNames.ReadIcs; PortNames.DisableIcsRaw; PortNames.ReadIcs; PortNames.RestartAdapter ],
        operations (sim.Since mark)
    )

    sim.Run 7200.0
    Assert.Empty(enabledSources (sim.Since mark))

    sim.RestartService()
    Assert.Equal("manual-off", (statusOf (sim.AsUser(1, Status))).Mode)
    sim.Run 600.0
    Assert.Empty(enabledSources (sim.Since mark))
    assertRoles icsOff sim

    // ics-auto gives ICS back to the rules.
    let auto = sim.AsAdmin(1, IcsAuto)
    assertOk auto
    Assert.Equal("auto", (statusOf auto).Mode)
    Assert.False(world.HasMarker MarkerNames.ManualOff)
    sim.Run 30.0
    Assert.Equal(1, (enabledSources (sim.Since mark)).Length)
    assertRoles onCable sim
    assertInvariants sim

[<Fact>]
let ``ics-off does not last across a restart of Windows`` () =
    let sim = steady ()
    assertOk (sim.AsAdmin(1, IcsOff))
    sim.Run 60.0
    let mark = sim.Mark
    sim.Reboot 20.0
    Assert.Equal("auto", (statusOf (sim.AsUser(1, Status))).Mode)
    sim.Run 30.0
    Assert.Equal(1, (enabledSources (sim.Since mark)).Length)
    assertRoles onCable sim
    assertInvariants sim

[<Fact>]
let ``ics-on ends a manual off and leaves ICS to the rules again`` () =
    let sim = steady ()
    let world = sim.World
    assertOk (sim.AsAdmin(1, IcsOff))
    sim.Run 100.0
    let on = sim.AsAdmin(1, IcsOn)
    assertOk on
    Assert.Equal("auto", (statusOf on).Mode)
    Assert.False(world.HasMarker MarkerNames.ManualOff)
    assertRoles onCable sim

    // The rules are back: someone switches ICS off, the engine enables it again.
    sim.Run 60.0
    let mark = sim.Mark
    world.SetIcs([], [])
    sim.Run 30.0
    Assert.Equal(1, (enabledSources (sim.Since mark)).Length)
    assertInvariants sim

[<Fact>]
let ``during a manual off ICS that someone enables is switched off again`` () =
    let sim = steady ()
    let world = sim.World
    assertOk (sim.AsAdmin(1, IcsOff))
    sim.Run 100.0
    let mark = sim.Mark
    world.SetIcs([ usb ], [ power ])
    sim.Run 20.0
    Assert.Equal(1, countOf PortNames.DisableIcsRaw (sim.Since mark))
    assertRoles icsOff sim
    Assert.Empty(enabledSources (sim.Since mark))
    assertInvariants sim

[<Fact>]
let ``ics-off that cannot verify answers with an error and does not start a manual off`` () =
    // The read fails.
    let blind = steady ()
    blind.World.SetFault(PortNames.ReadIcs, FailWith "simulated COM failure", ForCalls 1)
    let first = blind.AsAdmin(1, IcsOff)
    assertCode ResponseCode.IcsUnknown first
    Assert.Equal(None, first.Ics)
    Assert.Equal("auto", (statusOf first).Mode)
    Assert.False(blind.World.HasMarker MarkerNames.ManualOff)
    assertRoles onCable blind
    assertInvariants blind

    // The switch-off has no effect.
    let stuck = steady ()
    stuck.World.DisableIcsMode <- NoEffect
    let second = stuck.AsAdmin(1, IcsOff)
    assertCode ResponseCode.IcsFailed second
    Assert.Equal(Some cableShare, second.Ics)
    Assert.Empty(second.Changed)
    Assert.Equal("auto", (statusOf second).Mode)
    Assert.False(stuck.World.HasMarker MarkerNames.ManualOff)
    assertInvariants stuck

[<Fact>]
let ``ics-off with ICS already off still starts the manual off`` () =
    let sim = withoutDx ()
    let world = sim.World
    let off = sim.AsAdmin(1, IcsOff)
    assertOk off
    Assert.Empty(off.Changed)
    Assert.Equal("manual-off", (statusOf off).Mode)
    world.PrivateLink <- true
    sim.Run 300.0
    Assert.Empty(enabledSources world.Trace)
    assertInvariants sim

// ---- pause and resume --------------------------------------------------------------------------------

[<Fact>]
let ``while paused no tick changes anything, whatever happens to the cables`` () =
    let sim = steady ()
    let world = sim.World
    let pause = sim.AsAdmin(1, Pause)
    assertOk pause
    Assert.Equal("paused", (statusOf pause).Mode)
    Assert.True(world.HasMarker MarkerNames.Paused)

    let mark = sim.Mark
    world.CableUp <- false
    world.PrivateLink <- false
    sim.Run 900.0
    world.SetIcs([ wifi ], [ power ])
    sim.Run 100.0

    // Not one call that changes something, markers included.
    Assert.Empty(sim.Since mark |> Array.filter Trace.isMutation)
    Assert.Equal(Disabled, world.WifiDevice)
    assertInvariants sim

[<Fact>]
let ``while paused requests are served: a shutdown prepare still switches ICS off, verified`` () =
    let sim = steady ()
    let world = sim.World
    assertOk (sim.AsAdmin(1, Pause))
    sim.Run 60.0

    let prepare = sim.AsUser(7, ShutdownPrepare)
    assertOk prepare
    Assert.Equal<string list>([ power; usb ], prepare.Changed)
    assertRoles icsOff sim
    assertOk (sim.AsUser(7, ShutdownConfirm))
    Assert.True(world.HasMarker MarkerNames.ShutdownConfirmedAt)
    sim.CloseSession 7

    // And the manual commands.
    assertOk (sim.AsUser(8, ShutdownCancel true))
    assertOk (sim.AsAdmin(1, IcsOn))
    assertRoles onCable sim
    assertOk (sim.AsAdmin(1, IcsOff))
    assertRoles icsOff sim
    assertInvariants sim

[<Fact>]
let ``resume: the timers start again from the resume`` () =
    // Paused on a quiet day; meanwhile the cable goes away and the Wi-Fi device stays off.
    let sim = steady ()
    let world = sim.World
    assertOk (sim.AsAdmin(1, Pause))
    world.CableUp <- false
    sim.Run 1000.0
    Assert.Equal(Disabled, world.WifiDevice)

    let mark = sim.Mark
    let resumed = world.Now
    let resume = sim.AsAdmin(1, Resume)
    assertOk resume
    Assert.Equal("auto", (statusOf resume).Mode)
    Assert.False(world.HasMarker MarkerNames.Paused)

    // The Wi-Fi comes up at once. ICS, still on the cable that went away 1000 s ago, moves to the
    // Wi-Fi only 180 s after the resume: the engine does not know how long the cable has been away.
    sim.Run 178.0
    Assert.Equal<float list>([ resumed ], timesOf PortNames.EnableWifiDevice (sim.Since mark))
    Assert.Empty(enabledSources (sim.Since mark))
    sim.Run 6.0
    Assert.Equal<float list>([ resumed + settings.UplinkSwitchDelaySeconds ], timesOf PortNames.EnableIcsRaw (sim.Since mark))
    assertRoles onWifi sim
    assertInvariants sim

[<Fact>]
let ``resume: the delays of an activation and the 180 s of Wi-Fi reserve count from the resume`` () =
    let world = lateWorld ()
    world.WifiDevice <- Enabled
    let sim = start world
    assertOk (sim.AsAdmin(1, Pause))
    sim.Run 1000.0
    Assert.Empty(actions world.Trace)

    let resumed = world.Now
    assertOk (sim.AsAdmin(1, Resume))
    sim.Run 200.0
    // second router and cable have been there for 1000 s; the engine was not watching.
    Assert.Equal<float list>([ resumed + settings.EnableDelaySeconds ], timesOf PortNames.EnableIcsRaw world.Trace)
    Assert.Equal<float list>([ resumed + settings.WifiOffDelaySeconds ], timesOf PortNames.DisableWifiDevice world.Trace)
    assertInvariants sim

[<Fact>]
let ``a pause lasts across a restart of the service and not across a restart of Windows`` () =
    let sim = steady ()
    let world = sim.World
    assertOk (sim.AsAdmin(1, Pause))
    world.CableUp <- false
    sim.RestartService()
    Assert.Equal("paused", (statusOf (sim.AsUser(1, Status))).Mode)
    let mark = sim.Mark
    sim.Run 300.0
    Assert.Empty(actions (sim.Since mark))

    sim.Reboot 20.0
    Assert.Equal("auto", (statusOf (sim.AsUser(1, Status))).Mode)
    sim.Run 10.0
    Assert.Equal(1, countOf PortNames.EnableWifiDevice (sim.Since mark))
    assertInvariants sim

// ---- passive next to the PowerShell controller ---------------------------------------------------------

let private passiveLine: string = "PASSIVE: the PowerShell controller (v2) is still active; no Wi-Fi or ICS action."
let private resumedLine: string = "RESUMED: automation is active again."

[<Fact>]
let ``while the PowerShell controller is active no tick changes anything; requests are served`` () =
    let world = lateWorld ()
    world.LegacyActive <- true
    world.WifiDevice <- Enabled
    world.CableUp <- false
    let sim = start world
    sim.Run 600.0

    Assert.Empty(world.Trace |> Array.filter Trace.isMutation)
    Assert.True(logged passiveLine world.Trace)
    Assert.Equal("passive", (statusOf (sim.AsUser(1, Status))).Mode)
    // The controller is looked at once per LegacyCheckIntervalSeconds.
    Assert.Equal(20, countOf PortNames.LegacyControllerActive world.Trace)

    // The shutdown script still gets ICS switched off: the PowerShell controller does not touch ICS.
    world.SetIcs([ usb ], [ power ])
    let prepare = sim.AsUser(7, ShutdownPrepare)
    assertOk prepare
    Assert.Equal<string list>([ power; usb ], prepare.Changed)
    assertRoles icsOff sim
    assertOk (sim.AsUser(7, ShutdownConfirm))
    assertInvariants sim

[<Fact>]
let ``when the PowerShell controller stops the service takes over within the check interval, with its timers started anew`` () =
    let world = lateWorld ()
    world.LegacyActive <- true
    world.WifiDevice <- Enabled
    let sim = start world
    sim.Run 1000.0
    Assert.Empty(actions world.Trace)

    let stopped = world.Now
    world.LegacyActive <- false
    sim.Run 400.0
    let active = List.head (timesOfLine resumedLine world.Trace)
    Assert.True(active - stopped <= settings.LegacyCheckIntervalSeconds, sprintf "took over after %.0f s" (active - stopped))
    Assert.Equal(1, (timesOfLine resumedLine world.Trace).Length)
    Assert.Equal("auto", (statusOf (sim.AsUser(1, Status))).Mode)

    // Everything counts from the takeover.
    Assert.Equal<float list>([ active + settings.EnableDelaySeconds ], timesOf PortNames.EnableIcsRaw world.Trace)
    Assert.Equal<float list>([ active + settings.WifiOffDelaySeconds ], timesOf PortNames.DisableWifiDevice world.Trace)
    assertRoles onCable sim
    assertInvariants sim

[<Fact>]
let ``when the PowerShell controller comes back the service goes passive within the check interval`` () =
    let sim = steady ()
    let world = sim.World
    world.LegacyActive <- true
    sim.Run settings.LegacyCheckIntervalSeconds
    let mark = sim.Mark
    world.CableUp <- false
    world.SetIcs([], [])
    sim.Run 600.0
    Assert.Empty(actions (sim.Since mark))
    Assert.True(logged passiveLine world.Trace)
    Assert.Equal("passive", (statusOf (sim.AsUser(1, Status))).Mode)
    assertInvariants sim

// ---- status -----------------------------------------------------------------------------------------

[<Fact>]
let ``status reflects the world on a quiet day`` () =
    let world = lateWorld ()
    let sim = Sim(settings, world, "9.8.7-test")
    sim.Start()
    sim.Run 60.0
    let mark = sim.Mark
    let answer = sim.AsUser(1, Status)

    assertOk answer
    Assert.Empty(answer.Changed)
    Assert.Empty(answer.Warnings)
    Assert.Equal(Some cableShare, answer.Ics)
    let status = statusOf answer
    Assert.Equal("9.8.7-test", status.Version)
    Assert.Equal(world.Now, status.Uptime)
    Assert.Equal("auto", status.Mode)
    Assert.False(status.HoldActive)
    Assert.Equal(0, status.HoldSessions)
    Assert.Equal(None, status.ConfirmedSecondsAgo)
    Assert.True(status.IcsKnown)
    Assert.Equal(cableShare, status.Ics)
    Assert.Equal("", status.IcsError)
    Assert.True(status.IcsAgeSeconds.IsSome && status.IcsAgeSeconds.Value <= settings.IcsReadIntervalSeconds)
    Assert.Equal(usb, status.Uplink)
    Assert.Equal(60.0, status.UplinkStableSeconds)
    Assert.True(status.PrivateUp)
    Assert.Equal("Up", status.UsbState)
    Assert.Equal(DeviceState.text Disabled, status.WifiDevice)
    Assert.Equal("Not Present", status.WifiAdapter)
    Assert.Equal("", status.Ssid)
    Assert.Equal("", status.LastError)

    // Asking changes nothing.
    Assert.Empty(sim.Since mark |> Array.filter Trace.isMutation)
    assertInvariants sim

[<Fact>]
let ``status follows the cable, the Wi-Fi and the second router`` () =
    let sim = steady ()
    let world = sim.World
    world.CableUp <- false
    sim.Run 20.0
    let onWifi = statusOf (sim.AsUser(1, Status))
    Assert.Equal("Disconnected", onWifi.UsbState)
    Assert.Equal(DeviceState.text Enabled, onWifi.WifiDevice)
    Assert.Equal("Up", onWifi.WifiAdapter)
    Assert.Equal(home, onWifi.Ssid)
    Assert.Equal(wifi, onWifi.Uplink)
    Assert.True(onWifi.UplinkStableSeconds >= 10.0 && onWifi.UplinkStableSeconds <= 20.0)

    world.PrivateLink <- false
    sim.Run 20.0
    let unplugged = statusOf (sim.AsUser(1, Status))
    Assert.False(unplugged.PrivateUp)
    Assert.Equal(20.0, unplugged.PrivateSeconds)

    world.SetInRange(home, false)
    sim.Run 4.0
    let noUplink = statusOf (sim.AsUser(1, Status))
    Assert.Equal("", noUplink.Uplink)
    Assert.Equal("Disconnected", noUplink.WifiAdapter)
    Assert.Equal("", noUplink.Ssid)
    assertInvariants sim

[<Fact>]
let ``status shows the holds`` () =
    let sim = steady ()
    assertOk (sim.AsUser(7, ShutdownPrepare))
    assertOk (sim.AsUser(8, ShutdownPrepare))
    let held = statusOf (sim.AsUser(1, Status))
    Assert.True(held.HoldActive)
    Assert.Equal(2, held.HoldSessions)
    Assert.Equal(None, held.ConfirmedSecondsAgo)

    assertOk (sim.AsUser(7, ShutdownConfirm))
    sim.CloseSession 7
    sim.CloseSession 8
    sim.Run 40.0
    let confirmed = statusOf (sim.AsUser(1, Status))
    Assert.True(confirmed.HoldActive)
    Assert.Equal(0, confirmed.HoldSessions)
    Assert.Equal(Some 40.0, confirmed.ConfirmedSecondsAgo)
    assertInvariants sim

[<Fact>]
let ``status while paused reads ICS again, so it shows what someone changed meanwhile, and the adapters as they are`` () =
    let sim = steady ()
    let world = sim.World
    assertOk (sim.AsAdmin(1, Pause))
    sim.Run 600.0

    // Nobody ticks: what the engine last saw is ten minutes old.
    world.SetIcs([], [])
    world.CableUp <- false
    world.PrivateLink <- false
    let mark = sim.Mark
    let answer = sim.AsUser(1, Status)
    assertOk answer
    let status = statusOf answer
    Assert.Equal("paused", status.Mode)
    Assert.True(status.IcsKnown)
    Assert.Equal(offListing [ usb; power ], status.Ics)
    Assert.Equal(Some(offListing [ usb; power ]), answer.Ics)
    Assert.Equal(Some 0.0, status.IcsAgeSeconds)
    Assert.Equal("Disconnected", status.UsbState)
    Assert.False(status.PrivateUp)
    Assert.Equal(1, countOf PortNames.ReadIcs (sim.Since mark))
    Assert.Empty(sim.Since mark |> Array.filter Trace.isMutation)
    assertInvariants sim

[<Fact>]
let ``status while passive reads ICS once, and not again within IcsReadIntervalSeconds`` () =
    let world = lateWorld ()
    world.LegacyActive <- true
    world.SetIcs([ usb ], [ power ])
    world.WifiDevice <- Enabled
    world.Associate home
    let sim = start world
    sim.Run 100.0
    Assert.Equal(0, countOf PortNames.ReadIcs world.Trace)

    let first = sim.AsUser(1, Status)
    assertOk first
    let status = statusOf first
    Assert.Equal("passive", status.Mode)
    Assert.True(status.IcsKnown)
    Assert.Equal(IcsState.createListed [ usb ] [ power ] [ usb; wifi; power ], status.Ics)
    Assert.Equal("Up", status.UsbState)
    Assert.Equal("Up", status.WifiAdapter)
    Assert.Equal(home, status.Ssid)
    Assert.Equal(DeviceState.text Enabled, status.WifiDevice)
    Assert.True(status.PrivateUp)
    Assert.Equal(1, countOf PortNames.ReadIcs world.Trace)

    // A second one right away, and more of them for a few seconds: no new read.
    for _ in 1..20 do
        assertOk (sim.AsUser(1, Status))

    sim.Run 8.0
    assertOk (sim.AsUser(1, Status))
    Assert.Equal(1, countOf PortNames.ReadIcs world.Trace)

    sim.Run 2.0
    assertOk (sim.AsUser(1, Status))
    Assert.Equal(2, countOf PortNames.ReadIcs world.Trace)
    Assert.Empty(world.Trace |> Array.filter Trace.isMutation)
    assertInvariants sim

[<Fact>]
let ``status with ICS unreadable still answers ok: not known, with the error, and at most one read per interval`` () =
    let sim = steady ()
    let world = sim.World
    assertOk (sim.AsAdmin(1, Pause))
    world.SetFault(PortNames.ReadIcs, FailWith "simulated COM failure 0x80070005", WhileSet)
    sim.Run 60.0
    let mark = sim.Mark

    let answer = sim.AsUser(1, Status)
    assertOk answer
    Assert.Equal(None, answer.Ics)
    let status = statusOf answer
    Assert.False(status.IcsKnown)
    Assert.Equal("simulated COM failure 0x80070005", status.IcsError)
    Assert.Equal(None, status.IcsAgeSeconds)
    Assert.Equal(1, countOf PortNames.ReadIcs (sim.Since mark))

    // A client that keeps asking does not make the service read ICS at every request.
    for _ in 1..50 do
        assertOk (sim.AsUser(1, Status))

    Assert.Equal(1, countOf PortNames.ReadIcs (sim.Since mark))
    sim.Run 10.0
    assertOk (sim.AsUser(1, Status))
    Assert.Equal(2, countOf PortNames.ReadIcs (sim.Since mark))

    // Readable again: the next status that reads shows it.
    world.ClearFault PortNames.ReadIcs
    sim.Run 10.0
    let recovered = statusOf (sim.AsUser(1, Status))
    Assert.True(recovered.IcsKnown)
    Assert.Equal("", recovered.IcsError)
    assertInvariants sim

[<Fact>]
let ``status of a running service does not read ICS more often than the ticks already do`` () =
    let sim = steady ()
    let world = sim.World
    let mark = sim.Mark

    for _ in 1..100 do
        assertOk (sim.AsUser(1, Status))

    Assert.True(countOf PortNames.ReadIcs (sim.Since mark) <= 1)
    Assert.Empty(sim.Since mark |> Array.filter Trace.isMutation)
    Assert.True(world.Now = 5060.0)
    assertInvariants sim

[<Fact>]
let ``the last error is kept for status`` () =
    let world = lateWorld ()
    world.SetFault(PortNames.EnableIcsRaw, FailWith "simulated EnableSharing failure 0x80040201", ForCalls 1)
    let sim = start world
    sim.Run 30.0
    let status = statusOf (sim.AsUser(1, Status))
    Assert.Contains("simulated EnableSharing failure 0x80040201", status.LastError)
    assertInvariants sim
