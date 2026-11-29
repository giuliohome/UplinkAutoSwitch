/// The shutdown protocol (DESIGN.md, section 8) together with the return of the USB
/// cable (sections 5 and 6.7): the two properties P1 and P2 in the same timeline.
///
/// P1: after the confirmation ICS stays off until Windows shuts down.
/// P2: the Wi-Fi device is disabled only after verifying that ICS no longer shares the Wi-Fi.
module UplinkAutoSwitch.Core.Tests.ShutdownAndCableTests

open Xunit
open UplinkAutoSwitch
open UplinkAutoSwitch.Testing
open UplinkAutoSwitch.Core.Tests.Support

let private wifiDisables (events: TraceEvent seq) : TraceEvent list =
    callsOf PortNames.DisableWifiDevice events

/// The PC on a quiet day, then 240 s without the cable: the Wi-Fi is up on the home network
/// and, after UplinkSwitchDelaySeconds, ICS is shared from it. Returns the simulation at that point.
let private afterLongCableLoss () : Sim =
    let sim = steady ()
    let world = sim.World
    assertRoles onCable sim
    Assert.Equal(Disabled, world.WifiDevice)

    let down = sim.Mark
    world.CableUp <- false
    sim.Run 240.0

    Assert.Equal(Enabled, world.WifiDevice)
    Assert.Equal(home, world.Ssid)
    assertRoles onWifi sim
    // One change in all: the activation on the Wi-Fi takes the share away from the cable.
    Assert.Equal<string list>([ wifi ], enabledSources (sim.Since down))
    Assert.Empty(callsOf PortNames.DisableIcsRaw (sim.Since down))
    sim

[<Fact>]
let ``C1 prepare with ICS on the Wi-Fi, cable back during the hold, confirm 400 s later, cable flap, restart of the service`` () =
    let sim = afterLongCableLoss ()
    let world = sim.World

    // The shutdown script sends shutdown-prepare: ICS is switched off and verified.
    let prepared = sim.Mark
    let prepare = sim.AsUser(7, ShutdownPrepare)
    assertOk prepare
    Assert.Equal<string list>([ power; wifi ], prepare.Changed)
    Assert.Equal(Some(offListing [ usb; wifi; power ]), prepare.Ics)
    assertRoles icsOff sim
    sim.Run 20.0

    // The cable comes back while the final prompt is on screen.
    let back = world.Now
    world.CableUp <- true
    sim.Run 170.0

    check sim (List.isEmpty (enabledSources (sim.Since prepared))) "an activation during the hold, with the cable back for 170 s"
    Assert.Equal(Enabled, world.WifiDevice)
    Assert.Empty(wifiDisables (sim.Since prepared))

    Assert.True(
        logged "STANDBY: Ethernet Up for less than 180 s; Wi-Fi kept as reserve; SSID=HomeNet-0042." (sim.Since prepared),
        "the reserve state line is missing"
    )

    sim.Run 230.0

    // The Wi-Fi goes off once, not before 180 s of cable Up, and with no public side then.
    let offs = wifiDisables (sim.Since prepared)
    check sim (offs.Length = 1) (sprintf "expected one DisableWifiDevice, found %d" offs.Length)
    let off = List.head offs
    Assert.True(off.Uptime - back >= 180.0, sprintf "Wi-Fi disabled %.0f s after the cable came back" (off.Uptime - back))
    Assert.True(off.Uptime - back <= 184.0, sprintf "Wi-Fi disabled only %.0f s after the cable came back" (off.Uptime - back))
    Assert.Empty(off.Truth.IcsPublic)
    Assert.Equal(Disabled, world.WifiDevice)

    // 400 s with the cable back and the connection still open: the hold has no deadline.
    check sim (List.isEmpty (enabledSources (sim.Since prepared))) "an activation while the connection that prepared is open"

    // Enter at the prompt.
    let confirm = sim.AsUser(7, ShutdownConfirm)
    assertOk confirm
    Assert.Empty(confirm.Changed)
    Assert.True(world.HasMarker MarkerNames.ShutdownConfirmedAt, "the confirmation marker is missing")
    let confirmedAt = world.Now
    sim.CloseSession 7

    // The cable flaps while Windows is supposedly shutting down, then five more minutes.
    world.CableUp <- false
    sim.Run 12.0
    world.CableUp <- true
    sim.Run 300.0
    check sim (List.isEmpty (enabledSources (sim.Since prepared))) "an activation after the confirmation"
    assertRoles icsOff sim

    // A restart of the service: the new engine starts inside the hold.
    sim.RestartService()
    sim.Run 300.0
    check sim (List.isEmpty (enabledSources (sim.Since prepared))) "an activation after the restart of the service"
    assertRoles icsOff sim

    // Windows did not shut down after all: the hold ends ConfirmedHoldSeconds after the
    // confirmation, not a tick earlier, and ICS comes back on the cable.
    sim.Run(confirmedAt + settings.ConfirmedHoldSeconds - 2.0 - world.Now)
    check sim (List.isEmpty (enabledSources (sim.Since prepared))) "an activation before the confirmed hold expired"
    sim.Run 60.0
    Assert.Equal<string list>([ usb ], enabledSources (sim.Since prepared))
    assertRoles onCable sim
    Assert.False(world.HasMarker MarkerNames.ShutdownConfirmedAt, "the expired confirmation marker is still there")

    assertInvariants sim

[<Fact>]
let ``C2 prepare with ICS on the Wi-Fi, cable back during the hold, then Esc: ICS returns on the cable and the Wi-Fi goes off 180 s after the cable`` () =
    let sim = afterLongCableLoss ()
    let world = sim.World

    let prepared = sim.Mark
    let prepare = sim.AsUser(7, ShutdownPrepare)
    assertOk prepare
    sim.Run 20.0

    let back = world.Now
    world.CableUp <- true
    sim.Run 30.0

    // Hold open, cable back for 30 s: ICS off, nothing enabled.
    assertRoles icsOff sim
    check sim (List.isEmpty (enabledSources (sim.Since prepared))) "an activation during the hold"

    // Esc at the prompt: the script cancels and closes.
    let cancelled = sim.Mark
    let cancel = sim.AsUser(7, ShutdownCancel false)
    assertOk cancel
    sim.CloseSession 7
    sim.Run 60.0

    // ICS comes back by the normal rules: on the cable, with one change, never on the Wi-Fi.
    assertRoles onCable sim
    Assert.Equal<string list>([ usb ], enabledSources (sim.Since cancelled))
    Assert.Equal(Enabled, world.WifiDevice)

    sim.Run 200.0

    // The Wi-Fi is switched off once, 180 s after the cable came back, with the cable as public side.
    let offs = wifiDisables (sim.Since prepared)
    check sim (offs.Length = 1) (sprintf "expected one DisableWifiDevice, found %d" offs.Length)
    let off = List.head offs
    Assert.True(off.Uptime - back >= 180.0, sprintf "Wi-Fi disabled %.0f s after the cable came back" (off.Uptime - back))
    Assert.True(off.Uptime - back <= 184.0, sprintf "Wi-Fi disabled only %.0f s after the cable came back" (off.Uptime - back))
    Assert.Equal<string list>([ usb ], off.Truth.IcsPublic)
    Assert.Equal(Disabled, world.WifiDevice)
    assertRoles onCable sim

    assertInvariants sim

[<Fact>]
let ``C3 cable back first and ICS moves to it with one change, prepare and confirm inside the 180 s of reserve, then the cable is lost during the confirmed hold`` () =
    let sim = afterLongCableLoss ()
    let world = sim.World

    // The cable returns: 10 s later ICS is back on it, with one change and no switch-off.
    let back = world.Now
    let returned = sim.Mark
    world.CableUp <- true
    sim.Run 30.0
    assertRoles onCable sim
    Assert.Equal<string list>([ usb ], enabledSources (sim.Since returned))
    Assert.Empty(callsOf PortNames.DisableIcsRaw (sim.Since returned))
    Assert.Equal(Enabled, world.WifiDevice)

    // The shutdown script inside the 180 s in which the Wi-Fi is kept as a reserve.
    let prepared = sim.Mark
    let prepare = sim.AsUser(9, ShutdownPrepare)
    let confirm = sim.AsUser(9, ShutdownConfirm)
    sim.CloseSession 9
    assertOk prepare
    assertOk confirm
    Assert.Equal<string list>([ usb; power ] |> List.sort, prepare.Changed)
    Assert.Empty(confirm.Changed)
    assertRoles icsOff sim

    sim.Run 400.0

    // The Wi-Fi is switched off once, 180 s after the return of the cable, with no public side.
    let offs = wifiDisables (sim.Since returned)
    check sim (offs.Length = 1) (sprintf "expected one DisableWifiDevice, found %d" offs.Length)
    let off = List.head offs
    Assert.True(off.Uptime - back >= 180.0, sprintf "Wi-Fi disabled %.0f s after the cable came back" (off.Uptime - back))
    Assert.True(off.Uptime - back <= 184.0, sprintf "Wi-Fi disabled only %.0f s after the cable came back" (off.Uptime - back))
    Assert.Empty(off.Truth.IcsPublic)
    check sim (List.isEmpty (enabledSources (sim.Since prepared))) "an activation after the confirmation"

    // The cable is lost for good during the confirmed hold: the Wi-Fi comes back, ICS does not,
    // although the Wi-Fi has been the only uplink for much longer than UplinkSwitchDelaySeconds.
    world.CableUp <- false
    sim.Run 400.0
    Assert.Equal(Enabled, world.WifiDevice)
    Assert.Equal(home, world.Ssid)
    assertRoles icsOff sim
    check sim (List.isEmpty (enabledSources (sim.Since prepared))) "an activation on the Wi-Fi during the confirmed hold"

    assertInvariants sim
