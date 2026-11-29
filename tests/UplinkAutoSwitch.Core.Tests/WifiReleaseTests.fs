/// P2 (DESIGN.md, section 5, W2-P2; invariant I1): when the cable is back, the Wi-Fi device is
/// disabled only after verifying that ICS no longer shares the Wi-Fi. Two ways lead there: the
/// ICS rules move the share to the cable with one change (section 6.7), or, when no move will
/// come, the share is released first (goal Release).
module UplinkAutoSwitch.Core.Tests.WifiReleaseTests

open Xunit
open UplinkAutoSwitch
open UplinkAutoSwitch.Testing
open UplinkAutoSwitch.Core.Tests.Support

let private movesLine: string =
    "WAIT: Ethernet Up; ICS still shares Wi-Fi 9 and moves to Ethernet_Uplink as soon as it is stable; Wi-Fi left enabled."

let private stillSharedLine: string = "WAIT: Ethernet Up, but ICS still shares Wi-Fi 9; Wi-Fi left enabled."
let private notListedLine: string = "WAIT: Ethernet Up, but ICS does not list Wi-Fi 9 (role unknown); Wi-Fi left enabled."
let private disabledLine: string = "ACTION: Ethernet Up; disabled Wi-Fi hardware."

/// The cable has been away for long: Wi-Fi on the home network, ICS shared from it. The service
/// has been running for 20 s (uptime 5020) and finds nothing to do.
let private sharingWifi (dxPlugged: bool) : Sim =
    let world = lateWorld ()
    world.CableUp <- false
    world.PrivateLink <- dxPlugged
    shareFromWifi world
    let sim = start world
    sim.Run 20.0
    Assert.Empty(actions world.Trace)
    sim

let private tail (count: int) (items: string list) : string list =
    items |> List.skip (max 0 (items.Length - count))

// ---- the move ------------------------------------------------------------------------------------

[<Fact>]
let ``cable back with the second router connected: ICS moves to the cable with one activation after 10 s, the Wi-Fi is disabled after 180 s on a fresh read`` () =
    let sim = sharingWifi true
    let world = sim.World
    let back = world.Now
    let mark = sim.Mark
    world.CableUp <- true
    sim.Run 60.0

    // One change in all: the activation on the cable takes the share from the Wi-Fi by itself.
    let enables = callsOf PortNames.EnableIcsRaw (sim.Since mark)
    Assert.Equal(1, enables.Length)
    Assert.Equal(back + settings.EnableDelaySeconds, (List.head enables).Uptime)
    Assert.Equal<string list>([ usb ], enabledSources (sim.Since mark))
    Assert.Empty(callsOf PortNames.DisableIcsRaw (sim.Since mark))
    assertRoles onCable sim

    // The activation is verified by a read and followed by the restart of the private adapter.
    Assert.Equal<string list>(
        [ PortNames.ReadIcs; PortNames.EnableIcsRaw; PortNames.ReadIcs; PortNames.RestartAdapter ],
        tail 4 (operations (sameScope world.Trace (List.head enables)))
    )

    // The Wi-Fi stays on as a reserve meanwhile.
    Assert.Equal(Enabled, world.WifiDevice)
    sim.Run 118.0
    Assert.Empty(callsOf PortNames.DisableWifiDevice (sim.Since mark))

    sim.Run 4.0
    let offs = callsOf PortNames.DisableWifiDevice (sim.Since mark)
    Assert.Equal(1, offs.Length)
    let off = List.head offs
    Assert.Equal(back + settings.WifiOffDelaySeconds, off.Uptime)
    Assert.Equal<string list>([ usb ], off.Truth.IcsPublic)
    Assert.Equal<string list>([ PortNames.ReadIcs; PortNames.DisableWifiDevice ], tail 2 (operations (sameScope world.Trace off)))
    Assert.True(logged disabledLine (sim.Since mark))
    Assert.Equal(1, countOf PortNames.RestartAdapter (sim.Since mark))
    assertInvariants sim

[<Fact>]
let ``cable link back without a gateway: nothing is torn down, the Wi-Fi waits for the move, and goes off right after it`` () =
    let sim = sharingWifi true
    let world = sim.World
    world.UsbGateway <- false
    let mark = sim.Mark
    world.CableUp <- true
    sim.Run 240.0

    // Four minutes of link without a gateway: ICS still shares the Wi-Fi, which is still on.
    Assert.Empty(actions (sim.Since mark))
    assertRoles onWifi sim
    Assert.Equal(Enabled, world.WifiDevice)
    Assert.True(logged movesLine (sim.Since mark), "the line that says the Wi-Fi waits for the move is missing")
    // Not before the 180 s of reserve are over.
    Assert.True((timesOfLine movesLine world.Trace |> List.head) >= 5020.0 + settings.WifiOffDelaySeconds)

    // The gateway arrives: one move to the cable 10 s later, then the Wi-Fi goes off.
    let gateway = world.Now
    let arrived = sim.Mark
    world.UsbGateway <- true
    sim.Run 20.0
    Assert.Equal<float list>([ gateway + 10.0 ], timesOf PortNames.EnableIcsRaw (sim.Since arrived))
    Assert.Equal<string list>([ usb ], enabledSources (sim.Since arrived))
    Assert.Empty(callsOf PortNames.DisableIcsRaw (sim.Since arrived))
    Assert.Equal<float list>([ gateway + 12.0 ], timesOf PortNames.DisableWifiDevice (sim.Since arrived))
    assertRoles onCable sim
    Assert.Equal(Disabled, world.WifiDevice)
    assertInvariants sim

[<Fact>]
let ``a link that comes up for one tick while ICS is on the Wi-Fi changes nothing`` () =
    for gateway in [ true; false ] do
        let sim = sharingWifi true
        let world = sim.World
        world.UsbGateway <- gateway
        let mark = sim.Mark
        world.CableUp <- true
        sim.Run 2.0
        world.CableUp <- false
        sim.Run 400.0

        Assert.Empty(actions (sim.Since mark))
        assertRoles onWifi sim
        Assert.Equal(Enabled, world.WifiDevice)
        Assert.Equal(home, world.Ssid)
        assertInvariants sim

[<Fact>]
let ``a link that comes up for 8 s, less than EnableDelaySeconds, changes nothing either`` () =
    let sim = sharingWifi true
    let world = sim.World
    let mark = sim.Mark
    world.CableUp <- true
    sim.Run 8.0
    world.CableUp <- false
    sim.Run 400.0
    Assert.Empty(actions (sim.Since mark))
    assertRoles onWifi sim
    assertInvariants sim

// ---- the release ---------------------------------------------------------------------------------

[<Fact>]
let ``cable back with the second router unplugged: after 180 s ICS is released and verified, then the Wi-Fi is disabled, in this order`` () =
    let sim = sharingWifi false
    let world = sim.World
    let back = world.Now
    let mark = sim.Mark
    world.CableUp <- true
    sim.Run 178.0

    // Nothing is touched while the Wi-Fi is the reserve.
    Assert.Empty(actions (sim.Since mark))
    assertRoles onWifi sim

    sim.Run 4.0
    let offs = callsOf PortNames.DisableWifiDevice (sim.Since mark)
    Assert.Equal(1, offs.Length)
    let off = List.head offs
    Assert.Equal(back + 180.0, off.Uptime)
    Assert.Empty(off.Truth.IcsPublic)

    // Switch ICS off, verify, restart the private adapter, read again, and only then disable.
    Assert.Equal<string list>(
        [ PortNames.DisableIcsRaw
          PortNames.ReadIcs
          PortNames.RestartAdapter
          PortNames.ReadIcs
          PortNames.DisableWifiDevice ],
        tail 5 (operations (sameScope world.Trace off))
    )

    Assert.Equal<string list>(
        [ PortNames.DisableIcsRaw
          sprintf "RestartAdapter(%s)" power
          PortNames.DisableWifiDevice ],
        actions (sim.Since mark)
    )

    Assert.True(logged disabledLine (sim.Since mark))
    assertRoles icsOff sim
    Assert.Equal(Disabled, world.WifiDevice)

    // Nothing enables ICS with the second router unplugged.
    sim.Run 300.0
    Assert.Empty(enabledSources (sim.Since mark))
    assertInvariants sim

[<Fact>]
let ``a release that fails or throws leaves the Wi-Fi enabled; it is retried every FailureSpacingSeconds and the device goes off with the first verified one`` () =
    for fault in [ FailWith "simulated DisableSharing failure"; ThrowWith "simulated COM exception" ] do
        let sim = sharingWifi false
        let world = sim.World
        world.SetFault(PortNames.DisableIcsRaw, fault, ForCalls 2)
        let back = world.Now
        let mark = sim.Mark
        world.CableUp <- true
        sim.Run 298.0

        // Two failed attempts, 60 s apart: the Wi-Fi is still on, ICS still shares it.
        Assert.Equal<float list>([ back + 180.0; back + 240.0 ], timesOf PortNames.DisableIcsRaw (sim.Since mark))
        Assert.Empty(callsOf PortNames.DisableWifiDevice (sim.Since mark))
        Assert.Equal(Enabled, world.WifiDevice)
        assertRoles onWifi sim
        Assert.True(logged stillSharedLine (sim.Since mark))
        // A failed switch-off restarts nothing.
        Assert.Empty(callsOf PortNames.RestartAdapter (sim.Since mark))

        sim.Run 4.0
        Assert.Equal<float list>([ back + 300.0 ], timesOf PortNames.DisableWifiDevice (sim.Since mark))
        Assert.Equal(3, countOf PortNames.DisableIcsRaw (sim.Since mark))
        Assert.Equal(1, countOf PortNames.RestartAdapter (sim.Since mark))
        assertRoles icsOff sim
        assertInvariants sim

[<Fact>]
let ``a release that reports success without effect is not believed: the Wi-Fi stays on until a release is verified`` () =
    let sim = sharingWifi false
    let world = sim.World
    world.DisableIcsMode <- NoEffect
    let back = world.Now
    let mark = sim.Mark
    world.CableUp <- true
    sim.Run 310.0

    Assert.Equal<float list>(
        [ back + 180.0; back + 240.0; back + 300.0 ],
        timesOf PortNames.DisableIcsRaw (sim.Since mark)
    )

    Assert.Empty(callsOf PortNames.DisableWifiDevice (sim.Since mark))
    Assert.Empty(callsOf PortNames.RestartAdapter (sim.Since mark))
    assertRoles onWifi sim
    Assert.True(logged stillSharedLine (sim.Since mark))

    world.DisableIcsMode <- Works
    sim.Run 60.0
    Assert.Equal<float list>([ back + 360.0 ], timesOf PortNames.DisableWifiDevice (sim.Since mark))
    assertRoles icsOff sim
    assertInvariants sim

[<Fact>]
let ``an ICS read that fails when the Wi-Fi should go off: nothing is changed, and nothing is delayed once it works`` () =
    let sim = sharingWifi false
    let world = sim.World
    let back = world.Now
    let mark = sim.Mark
    world.CableUp <- true
    sim.Run 170.0
    world.SetFault(PortNames.ReadIcs, FailWith "simulated COM failure", UntilUptime(back + 210.0))
    sim.Run 40.0

    // Reads fail from +170 to +208: the Wi-Fi stays, ICS is not touched.
    Assert.Empty(actions (sim.Since mark))

    Assert.True(
        logged "WAIT: Ethernet Up, but the ICS state is unknown (simulated COM failure); Wi-Fi left enabled." (sim.Since mark)
    )

    // The first tick whose read works does everything at once.
    sim.Run 4.0
    Assert.Equal<float list>([ back + 210.0 ], timesOf PortNames.DisableIcsRaw (sim.Since mark))
    Assert.Equal<float list>([ back + 210.0 ], timesOf PortNames.DisableWifiDevice (sim.Since mark))
    assertInvariants sim

[<Fact>]
let ``a release whose verifying read fails: no disable in that tick, and at the next read the device goes off without a second switch-off`` () =
    let sim = sharingWifi false
    let world = sim.World
    let mutable armed = true

    world.AddHook(fun event ->
        if armed && Trace.isCall PortNames.DisableIcsRaw event then
            armed <- false
            world.SetFault(PortNames.ReadIcs, FailWith "simulated COM failure", ForCalls 1))

    let back = world.Now
    let mark = sim.Mark
    world.CableUp <- true
    sim.Run 182.0

    // +180: switched off, but the proof is missing.
    Assert.Equal<float list>([ back + 180.0 ], timesOf PortNames.DisableIcsRaw (sim.Since mark))
    Assert.Empty(callsOf PortNames.DisableWifiDevice (sim.Since mark))
    Assert.Equal(Enabled, world.WifiDevice)

    sim.Run 60.0
    Assert.Equal<float list>([ back + 182.0 ], timesOf PortNames.DisableWifiDevice (sim.Since mark))
    Assert.Equal(1, countOf PortNames.DisableIcsRaw (sim.Since mark))
    assertInvariants sim

[<Fact>]
let ``a release is never refused: it is repeated for as long as it fails, and beyond MaxAttempts only the adapter restart is skipped`` () =
    let sim = sharingWifi false
    let world = sim.World
    world.DisableIcsMode <- NoEffect
    let back = world.Now
    let mark = sim.Mark
    world.CableUp <- true
    sim.Run 560.0

    // From +180 to +540, one attempt a minute: seven, not three.
    let attempts = timesOf PortNames.DisableIcsRaw (sim.Since mark)
    Assert.Equal<float list>([ for index in 0..6 -> back + 180.0 + 60.0 * float index ], attempts)
    Assert.Empty(callsOf PortNames.DisableWifiDevice (sim.Since mark))
    Assert.Empty(callsOf PortNames.RestartAdapter (sim.Since mark))

    // The line of section 6.5 says what is skipped; no line says the switch-off is given up.
    let limits = linesStarting "ICS LIMIT:" (sim.Since mark)
    Assert.NotEmpty(limits)

    for line in limits do
        Assert.StartsWith("ICS LIMIT: 'Release' ran ", line)
        Assert.EndsWith(" times in 600 s: ICS is switched off again, Ethernet_Private is not restarted.", line)

    // It works at last: verified, the Wi-Fi goes off, and the private adapter is not restarted,
    // because Release ran more than MaxAttempts times in the window.
    world.DisableIcsMode <- Works
    sim.Run 60.0
    Assert.Equal<float list>([ back + 600.0 ], timesOf PortNames.DisableWifiDevice (sim.Since mark))
    Assert.Empty(callsOf PortNames.RestartAdapter (sim.Since mark))
    assertRoles icsOff sim
    assertInvariants sim

[<Fact>]
let ``during a shutdown hold a Wi-Fi share made by someone else is released before the device is disabled`` () =
    let sim = steady ()
    let world = sim.World
    assertOk (sim.AsUser(7, ShutdownPrepare))
    sim.Run 200.0

    // Someone switches the Wi-Fi on and shares it, while the shutdown script waits at its prompt.
    let mark = sim.Mark
    shareFromWifi world
    // The engine notices at its next ICS read, at most IcsReadIntervalSeconds later.
    sim.Run 12.0

    // The cable has been Up for long: the device must go, but only after the share.
    let offs = callsOf PortNames.DisableWifiDevice (sim.Since mark)
    Assert.Equal(1, offs.Length)

    Assert.Equal<string list>(
        [ PortNames.DisableIcsRaw
          PortNames.ReadIcs
          PortNames.RestartAdapter
          PortNames.ReadIcs
          PortNames.DisableWifiDevice ],
        tail 5 (operations (sameScope world.Trace (List.head offs)))
    )

    Assert.Empty((List.head offs).Truth.IcsPublic)
    assertRoles icsOff sim
    Assert.Empty(enabledSources (sim.Since mark))
    assertInvariants sim

[<Fact>]
let ``when the activation on the cable is at its limit no move will come: the share is released, then the Wi-Fi goes off`` () =
    let sim = sharingWifi true
    let world = sim.World
    world.SetFault(PortNames.EnableIcsRaw, FailWith "simulated EnableSharing failure", WhileSet)
    let back = world.Now
    let mark = sim.Mark
    world.CableUp <- true
    sim.Run 188.0

    // Three failed activations on the cable, 60 s apart: the limit of section 6.5.
    Assert.Equal<float list>([ back + 10.0; back + 70.0; back + 130.0 ], timesOf PortNames.EnableIcsRaw (sim.Since mark))
    assertRoles onWifi sim
    Assert.Empty(callsOf PortNames.DisableWifiDevice (sim.Since mark))
    // After 180 s of cable the Wi-Fi should go, but the share is still there and the spacing
    // after the last failure has not passed.
    Assert.True(logged stillSharedLine (sim.Since mark))

    sim.Run 4.0
    Assert.Equal<float list>([ back + 190.0 ], timesOf PortNames.DisableIcsRaw (sim.Since mark))
    Assert.Equal<float list>([ back + 190.0 ], timesOf PortNames.DisableWifiDevice (sim.Since mark))
    assertRoles icsOff sim

    // When the window opens the activation is tried again, and now it works.
    world.ClearFault PortNames.EnableIcsRaw
    sim.Run 430.0

    Assert.True(
        logged "ICS LIMIT: 'Enable:Ethernet_Uplink' tried 3 times in 600 s without lasting success; waiting." (sim.Since mark),
        "the line that says the activation is at its limit is missing"
    )

    Assert.Equal<float list>(
        [ back + 10.0; back + 70.0; back + 130.0; back + 610.0 ],
        timesOf PortNames.EnableIcsRaw (sim.Since mark)
    )

    assertRoles onCable sim
    assertInvariants sim

// ---- a Wi-Fi that ICS does not list ----------------------------------------------------------------

[<Fact>]
let ``a Wi-Fi that the ICS enumeration does not list is never disabled, although the read shows no public Wi-Fi`` () =
    // The Wi-Fi is the true public side; the enumeration leaves it out.
    let world = lateWorld ()
    shareFromWifi world
    world.Hide wifi
    let sim = start world
    sim.Run 600.0

    Assert.Empty(callsOf PortNames.DisableWifiDevice world.Trace)
    Assert.Equal(Enabled, world.WifiDevice)
    Assert.True(logged notListedLine world.Trace)
    Assert.Contains(wifi, world.TruePublic)

    // Listed again: the read shows the truth, ICS is put right, and then the Wi-Fi goes off.
    let mark = sim.Mark
    world.Unhide wifi
    sim.Run 40.0
    let offs = callsOf PortNames.DisableWifiDevice (sim.Since mark)
    Assert.Equal(1, offs.Length)
    Assert.Equal<string list>([ usb ], (List.head offs).Truth.IcsPublic)
    assertRoles onCable sim
    assertInvariants sim

[<Fact>]
let ``a Wi-Fi device with another problem code, not listed by ICS, is left alone`` () =
    let world = lateWorld ()
    world.WifiDevice <- OtherProblem 10
    Assert.Equal(Absent, world.WifiAdapter)
    let sim = start world
    sim.Run 400.0

    // v2 disabled it at once; here its role cannot be read, so it stays as it is.
    Assert.Empty(callsOf PortNames.DisableWifiDevice world.Trace)
    Assert.Empty(callsOf PortNames.EnableWifiDevice world.Trace)
    Assert.True(logged notListedLine world.Trace)
    Assert.Equal<float list>([ 5180.0 ], timesOfLine notListedLine world.Trace |> List.truncate 1)
    assertInvariants sim

[<Fact>]
let ``the same device listed by ICS and not public is disabled after the 180 s`` () =
    let world = lateWorld ()
    world.WifiDevice <- OtherProblem 10
    world.ListWifiWhenAbsent <- true
    let sim = start world
    sim.Run 200.0
    Assert.Equal<float list>([ 5180.0 ], timesOf PortNames.DisableWifiDevice world.Trace)
    assertInvariants sim

[<Fact>]
let ``a release after which the read no longer lists the Wi-Fi does not prove anything: the device stays on`` () =
    let sim = sharingWifi false
    let world = sim.World
    let mutable armed = true

    world.AddHook(fun event ->
        if armed && Trace.isCall PortNames.DisableIcsRaw event then
            armed <- false
            world.Hide wifi)

    let mark = sim.Mark
    world.CableUp <- true
    sim.Run 300.0

    Assert.Equal(1, countOf PortNames.DisableIcsRaw (sim.Since mark))
    Assert.Empty(callsOf PortNames.DisableWifiDevice (sim.Since mark))
    Assert.True(logged notListedLine (sim.Since mark))

    world.Unhide wifi
    sim.Run 20.0
    Assert.Equal(1, countOf PortNames.DisableWifiDevice (sim.Since mark))
    assertInvariants sim

[<Fact>]
let ``a read that omits the private connection is no proof either`` () =
    let world = lateWorld ()
    world.WifiDevice <- Enabled
    let sim = start world
    sim.Run 170.0
    world.ReadOmitsPrivate <- true
    sim.Run 60.0
    Assert.Empty(callsOf PortNames.DisableWifiDevice world.Trace)
    Assert.True(logged "WAIT: Ethernet Up, but the ICS state is unknown (" world.Trace)
    world.ReadOmitsPrivate <- false
    sim.Run 4.0
    Assert.Equal(1, countOf PortNames.DisableWifiDevice world.Trace)
    assertInvariants sim

// ---- the cable drops for a while (section 6.7) ------------------------------------------------------

/// A drop of the cable link of the given length on a quiet PC, then ten quiet minutes:
/// (activations by source, switch-offs, restarts of the private adapter, Wi-Fi enables, Wi-Fi disables).
let private dropOf (custom: Settings) (seconds: float) : string list * int * int * int * int =
    let sim = startWith custom (lateWorldWith custom)
    sim.Run 60.0
    let world = sim.World
    let mark = sim.Mark
    world.CableUp <- false
    sim.Run seconds
    world.CableUp <- true
    sim.Run 600.0
    assertInvariants sim
    Assert.Equal(sprintf "public=[%s] private=[%s]" usb power, roles world)
    Assert.Equal(Disabled, world.WifiDevice)
    let events = sim.Since mark

    enabledSources events,
    countOf PortNames.DisableIcsRaw events,
    countOf PortNames.RestartAdapter events,
    countOf PortNames.EnableWifiDevice events,
    countOf PortNames.DisableWifiDevice events

[<Fact>]
let ``with the defaults a drop of 12 s or of 20 s does not touch ICS, and one of 190 s costs one move each way`` () =
    Assert.Equal(([], 0, 0, 1, 1), dropOf settings 12.0)
    Assert.Equal(([], 0, 0, 1, 1), dropOf settings 20.0)
    Assert.Equal(([], 0, 0, 1, 1), dropOf settings 170.0)
    Assert.Equal(([ wifi; usb ], 0, 2, 1, 1), dropOf settings 190.0)

[<Fact>]
let ``with UplinkSwitchDelaySeconds at 60 the short drops still cost nothing and a drop of 70 s costs one move each way`` () =
    let custom = { settings with UplinkSwitchDelaySeconds = 60.0 }
    Assert.Equal(([], 0, 0, 1, 1), dropOf custom 12.0)
    Assert.Equal(([], 0, 0, 1, 1), dropOf custom 20.0)
    Assert.Equal(([], 0, 0, 1, 1), dropOf custom 50.0)
    Assert.Equal(([ wifi; usb ], 0, 2, 1, 1), dropOf custom 70.0)

[<Fact>]
let ``ICS goes to the Wi-Fi 180 s after the link was last seen Up, not earlier`` () =
    let sim = steady ()
    let world = sim.World
    let dropped = world.Now
    let mark = sim.Mark
    world.CableUp <- false
    sim.Run 300.0
    let moves = callsOf PortNames.EnableIcsRaw (sim.Since mark)
    Assert.Equal(1, moves.Length)
    let moved = (List.head moves).Uptime
    // The last tick that saw the link Up was 2 s before the first that saw it down.
    Assert.True(moved - (dropped - settings.TickSeconds) >= settings.UplinkSwitchDelaySeconds, sprintf "moved after %.0f s" (moved - dropped))
    Assert.True(moved - dropped <= settings.UplinkSwitchDelaySeconds, sprintf "moved after %.0f s" (moved - dropped))
    assertRoles onWifi sim
    assertInvariants sim

[<Fact>]
let ``the burst of a real evening: 200 s down, 5 s back, 18 s down, back for good: one move to the Wi-Fi and one move back`` () =
    let sim = steady ()
    let world = sim.World
    let mark = sim.Mark

    world.CableUp <- false
    sim.Run 200.0
    assertRoles onWifi sim

    // The link returns for a moment and drops again: nothing may change.
    let bounce = sim.Mark
    world.CableUp <- true
    sim.Run 5.0
    world.CableUp <- false
    sim.Run 18.0
    Assert.Empty(actions (sim.Since bounce))
    assertRoles onWifi sim

    world.CableUp <- true
    let back = world.Now
    sim.Run 400.0

    let events = sim.Since mark
    Assert.Equal<string list>([ wifi; usb ], enabledSources events)
    Assert.Empty(callsOf PortNames.DisableIcsRaw events)
    Assert.Equal(2, countOf PortNames.RestartAdapter events)
    Assert.Equal(1, countOf PortNames.EnableWifiDevice events)
    Assert.Equal<float list>([ back + 180.0 ], timesOf PortNames.DisableWifiDevice events)
    // Back on the cable 10 s after the final return.
    Assert.Equal(back + 10.0, (callsOf PortNames.EnableIcsRaw events |> List.last).Uptime)
    assertRoles onCable sim
    assertInvariants sim
