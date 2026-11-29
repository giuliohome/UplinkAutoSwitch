/// The ICS rules at work (DESIGN.md, section 6): when ICS is enabled and switched off, verified
/// changes, read errors, spacing, and the limit that keeps a change that does not last from
/// restarting the private adapter again and again.
module UplinkAutoSwitch.Core.Tests.IcsRulesTests

open System
open Xunit
open UplinkAutoSwitch
open UplinkAutoSwitch.Testing
open UplinkAutoSwitch.Core.Tests.Support

let private tail (count: int) (items: string list) : string list =
    items |> List.skip (max 0 (items.Length - count))

/// The largest number of the given instants that fall within one window of this length.
let private maxInWindow (window: float) (times: float list) : int =
    let sorted = List.sort times

    sorted
    |> List.map (fun first -> sorted |> List.filter (fun at -> at >= first && at - first < window) |> List.length)
    |> List.fold max 0

/// A quiet PC whose second router is not plugged in: ICS off, nothing to do. Uptime 5060.
let private withoutDx () : Sim =
    let world = lateWorld ()
    world.PrivateLink <- false
    let sim = start world
    sim.Run 60.0
    Assert.Empty(actions world.Trace)
    sim

// ---- enabling --------------------------------------------------------------------------------------

[<Fact>]
let ``second router plugged in with the cable Up: one verified activation 10 s later, the adapter is restarted, and that restart changes nothing more`` () =
    let sim = withoutDx ()
    let world = sim.World
    let plugged = world.Now
    world.PrivateLink <- true
    sim.Run 300.0

    let enables = callsOf PortNames.EnableIcsRaw world.Trace
    Assert.Equal(1, enables.Length)
    let enable = List.head enables
    Assert.Equal(plugged + settings.EnableDelaySeconds, enable.Uptime)

    match enable.Body with
    | Port call -> Assert.Equal<string list>([ usb; power ], call.Args)
    | _ -> ()

    // Read, activate, verify by reading again, restart the private adapter.
    Assert.Equal<string list>(
        [ PortNames.ReadIcs; PortNames.EnableIcsRaw; PortNames.ReadIcs; PortNames.RestartAdapter ],
        tail 4 (operations (sameScope world.Trace enable))
    )

    // The restart takes the private side down for a few seconds: no second change, no second restart.
    Assert.Equal<string list>(
        [ sprintf "EnableIcsRaw(%s, %s)" usb power; sprintf "RestartAdapter(%s)" power ],
        actions world.Trace
    )

    assertRoles onCable sim
    assertInvariants sim

[<Fact>]
let ``the activation waits for both delays: the private side Up for 10 s and the uplink with its gateway for 10 s`` () =
    // The gateway of the cable arrives 6 s after the second router was plugged in.
    let sim = withoutDx ()
    let world = sim.World
    world.UsbGateway <- false
    sim.Run 10.0
    let plugged = world.Now
    world.PrivateLink <- true
    sim.Run 6.0
    world.UsbGateway <- true
    sim.Run 60.0
    Assert.Equal<float list>([ plugged + 16.0 ], timesOf PortNames.EnableIcsRaw world.Trace)

    // The gateway was there, the second router comes later: 10 s after the second router.
    let other = withoutDx ()
    other.Run 100.0
    let late = other.World.Now
    other.World.PrivateLink <- true
    other.Run 60.0
    Assert.Equal<float list>([ late + 10.0 ], timesOf PortNames.EnableIcsRaw other.World.Trace)

    // Both at the same instant, at the start of the service.
    let both = start (lateWorld ())
    both.Run 60.0
    Assert.Equal<float list>([ 5010.0 ], timesOf PortNames.EnableIcsRaw both.World.Trace)

    for one in [ sim; other; both ] do
        assertRoles onCable one
        assertInvariants one

[<Fact>]
let ``a cable without a gateway is not shared`` () =
    let world = lateWorld ()
    world.UsbGateway <- false
    let sim = start world
    sim.Run 600.0
    Assert.Empty(actions world.Trace)
    assertRoles icsOff sim
    assertInvariants sim

[<Fact>]
let ``in the first 180 s after the start of the service ICS is not enabled on the Wi-Fi`` () =
    let world = lateWorld ()
    world.CableUp <- false
    wifiOnHome world
    let sim = start world
    sim.Run 178.0
    Assert.Empty(enabledSources world.Trace)
    sim.Run 6.0
    // The engine does not know how long the cable has been away: it counts from its own start.
    Assert.Equal<float list>([ 5180.0 ], timesOf PortNames.EnableIcsRaw world.Trace)
    assertRoles onWifi sim
    assertInvariants sim

// ---- switching off ---------------------------------------------------------------------------------

[<Fact>]
let ``a second router that reboots, private side down for three minutes, changes nothing`` () =
    let sim = steady ()
    let world = sim.World
    let mark = sim.Mark
    world.PrivateLink <- false
    sim.Run 180.0
    world.PrivateLink <- true
    sim.Run 300.0
    Assert.Empty(actions (sim.Since mark))
    assertRoles onCable sim
    assertInvariants sim

[<Fact>]
let ``second router unplugged: ICS is switched off 600 s later, verified, and the adapter restarted`` () =
    let sim = steady ()
    let world = sim.World
    let mark = sim.Mark
    let unplugged = world.Now
    world.PrivateLink <- false
    sim.Run 598.0
    Assert.Empty(actions (sim.Since mark))
    assertRoles onCable sim

    sim.Run 4.0
    let offs = callsOf PortNames.DisableIcsRaw (sim.Since mark)
    Assert.Equal(1, offs.Length)
    Assert.Equal(unplugged + settings.DisableDelaySeconds, (List.head offs).Uptime)

    Assert.Equal<string list>(
        [ PortNames.ReadIcs; PortNames.DisableIcsRaw; PortNames.ReadIcs; PortNames.RestartAdapter ],
        tail 4 (operations (sameScope world.Trace (List.head offs)))
    )

    assertRoles icsOff sim

    // And it stays off; nothing else happens.
    sim.Run 600.0
    Assert.Equal<string list>([ PortNames.DisableIcsRaw; sprintf "RestartAdapter(%s)" power ], actions (sim.Since mark))
    assertInvariants sim

[<Fact>]
let ``second router unplugged without a stable uplink: ICS is left alone until an uplink has been stable for 120 s`` () =
    let sim = steady ()
    let world = sim.World
    world.SetInRange(home, false)
    let mark = sim.Mark
    world.PrivateLink <- false
    world.CableUp <- false
    sim.Run 900.0

    // Fifteen minutes with the second router unplugged, but no uplink: ICS is not touched.
    Assert.Empty(callsOf PortNames.DisableIcsRaw (sim.Since mark))
    assertRoles onCable sim

    let back = world.Now
    world.CableUp <- true
    sim.Run 118.0
    Assert.Empty(callsOf PortNames.DisableIcsRaw (sim.Since mark))
    sim.Run 4.0
    Assert.Equal<float list>([ back + settings.DisableUplinkDelaySeconds ], timesOf PortNames.DisableIcsRaw (sim.Since mark))
    assertRoles icsOff sim
    assertInvariants sim

// ---- someone else changes ICS ----------------------------------------------------------------------

[<Fact>]
let ``someone switches ICS off while the second router is connected: it is enabled again at the next read`` () =
    let sim = steady ()
    let world = sim.World
    sim.Run 100.0
    let mark = sim.Mark
    let changed = world.Now
    world.SetIcs([], [])
    sim.Run 60.0

    let enables = timesOf PortNames.EnableIcsRaw (sim.Since mark)
    Assert.Equal(1, enables.Length)
    // Noticed at the next ICS read, at most IcsReadIntervalSeconds later.
    Assert.True(List.head enables - changed <= settings.IcsReadIntervalSeconds, sprintf "enabled again after %.0f s" (List.head enables - changed))
    assertRoles onCable sim
    assertInvariants sim

[<Fact>]
let ``someone enables ICS while the second router has been unplugged for long: it is switched off at the next read`` () =
    let sim = withoutDx ()
    let world = sim.World
    sim.Run 700.0
    let mark = sim.Mark
    let changed = world.Now
    world.SetIcs([ usb ], [ power ])
    sim.Run 60.0

    let offs = timesOf PortNames.DisableIcsRaw (sim.Since mark)
    Assert.Equal(1, offs.Length)
    Assert.True(List.head offs - changed <= settings.IcsReadIntervalSeconds, sprintf "switched off after %.0f s" (List.head offs - changed))
    assertRoles icsOff sim
    assertInvariants sim

[<Fact>]
let ``someone enables ICS while the second router has been unplugged for a short while: it is switched off when the 600 s are over`` () =
    let world = lateWorld ()
    world.PrivateLink <- false
    let sim = start world
    sim.Run 100.0
    world.SetIcs([ usb ], [ power ])
    sim.Run 498.0
    Assert.Empty(callsOf PortNames.DisableIcsRaw world.Trace)
    sim.Run 4.0
    // The private side has been down since the engine first saw it, at its start.
    Assert.Equal<float list>([ 5600.0 ], timesOf PortNames.DisableIcsRaw world.Trace)
    assertInvariants sim

[<Fact>]
let ``someone shares the wrong connection: the activation of the uplink puts it right with one change`` () =
    // The Wi-Fi device is off but its connection is listed, so the wrong share can be read.
    let world = lateWorld ()
    world.ListWifiWhenAbsent <- true
    let sim = start world
    sim.Run 160.0
    let mark = sim.Mark
    world.SetIcs([ wifi ], [ power ])
    sim.Run 60.0
    Assert.Equal<string list>([ usb ], enabledSources (sim.Since mark))
    Assert.Empty(callsOf PortNames.DisableIcsRaw (sim.Since mark))
    assertRoles onCable sim
    assertInvariants sim

// ---- foreign network (rule 1) ----------------------------------------------------------------------

/// The cable is away, ICS is shared from the Wi-Fi on the home network, the engine is in sync.
let private sharingWifi () : Sim =
    let world = lateWorld ()
    world.CableUp <- false
    world.SetInRange(foreign, true)
    shareFromWifi world
    let sim = start world
    sim.Run 20.0
    Assert.Empty(actions world.Trace)
    sim

/// The Wi-Fi roams to the foreign network and the home one is out of reach: it stays there.
let private roamAway (world: FakeWorld) : unit =
    world.Associate foreign
    world.SetInRange(home, false)

let private roamHome (world: FakeWorld) : unit =
    world.SetInRange(home, true)
    world.Associate home

[<Fact>]
let ``the Wi-Fi that ICS shares moves to a foreign SSID: revoked in the same tick, not enabled while foreign, back 10 s after the home SSID`` () =
    let sim = sharingWifi ()
    let world = sim.World
    let mark = sim.Mark
    let roamed = world.Now
    roamAway world
    sim.Run 400.0

    let offs = callsOf PortNames.DisableIcsRaw (sim.Since mark)
    Assert.Equal(1, offs.Length)
    Assert.Equal(roamed, (List.head offs).Uptime)

    Assert.Equal<string list>(
        [ PortNames.ReadIcs; PortNames.DisableIcsRaw; PortNames.ReadIcs; PortNames.RestartAdapter ],
        tail 4 (operations (sameScope world.Trace (List.head offs)))
    )

    // Nearly seven minutes on the foreign network: nothing is enabled.
    Assert.Empty(enabledSources (sim.Since mark))
    assertRoles icsOff sim

    let home' = world.Now
    roamHome world
    sim.Run 60.0
    Assert.Equal<float list>([ home' + settings.EnableDelaySeconds ], timesOf PortNames.EnableIcsRaw (sim.Since mark))
    Assert.Equal<string list>([ wifi ], enabledSources (sim.Since mark))
    assertRoles onWifi sim
    assertInvariants sim

[<Fact>]
let ``a Wi-Fi that loses its gateway or its association is not a foreign network: nothing is revoked`` () =
    let noGateway = sharingWifi ()
    noGateway.World.WifiGateway <- false
    noGateway.Run 600.0
    Assert.Empty(callsOf PortNames.DisableIcsRaw noGateway.World.Trace)
    Assert.Empty(enabledSources noGateway.World.Trace)
    assertRoles onWifi noGateway
    assertInvariants noGateway

    let dropped = sharingWifi ()
    dropped.World.SetInRange(home, false)
    Assert.Equal("", dropped.World.Ssid)
    dropped.Run 500.0
    Assert.Empty(callsOf PortNames.DisableIcsRaw dropped.World.Trace)
    Assert.Empty(enabledSources dropped.World.Trace)
    // The Wi-Fi block keeps asking for the home network meanwhile.
    Assert.True(countOf PortNames.WlanConnect dropped.World.Trace > 20)
    assertRoles onWifi dropped
    assertInvariants dropped

[<Fact>]
let ``a foreign Wi-Fi is revoked also during a shutdown hold, and nothing comes back while the hold lasts`` () =
    let sim = sharingWifi ()
    let world = sim.World
    assertOk (sim.AsUser(7, ShutdownPrepare))
    assertRoles icsOff sim
    sim.Run 30.0

    // Someone shares the Wi-Fi again, and it is on the foreign network.
    let mark = sim.Mark
    roamAway world
    world.SetIcs([ wifi ], [ power ])
    let shared = world.Now
    sim.Run 60.0
    let offs = timesOf PortNames.DisableIcsRaw (sim.Since mark)
    Assert.Equal(1, offs.Length)
    Assert.True(List.head offs - shared <= settings.IcsReadIntervalSeconds)
    assertRoles icsOff sim

    roamHome world
    sim.Run 400.0
    Assert.Empty(enabledSources (sim.Since mark))
    assertInvariants sim

[<Fact>]
let ``four roams to the foreign network in a few minutes: each one is revoked at once, also beyond three`` () =
    let sim = sharingWifi ()
    let world = sim.World
    // Long enough for the engine to know that the cable has been away for more than 180 s.
    sim.Run 200.0
    let mark = sim.Mark
    let mutable worst = 0.0

    for _ in 1..5 do
        roamAway world
        let roamed = world.Now

        // How long the foreign Wi-Fi stays the true public side.
        while List.contains wifi world.TruePublic && world.Now - roamed < 120.0 do
            sim.Run 2.0

        if List.contains wifi world.TruePublic then
            worst <- 120.0
        else
            worst <- max worst (world.Now - roamed - settings.TickSeconds)

        sim.Run 20.0
        roamHome world
        sim.Run 40.0

    Assert.True(worst <= settings.ActionSpacingSeconds, sprintf "the foreign Wi-Fi stayed shared for %.0f s" worst)

    // Three activations of the Wi-Fi are allowed in 600 s: it was shared, and revoked, four times.
    let events = sim.Since mark
    Assert.Equal(4, countOf PortNames.DisableIcsRaw events)
    Assert.Equal<string list>([ wifi; wifi; wifi ], enabledSources events)
    // Revoke ran a fourth time within the window: ICS is switched off, the adapter is left alone.
    Assert.Equal(6, countOf PortNames.RestartAdapter events)

    Assert.True(
        logged "ICS LIMIT: 'Revoke' ran 3 times in 600 s: ICS is switched off again, Ethernet_Private is not restarted." events,
        "the line about the skipped restart is missing"
    )

    Assert.True(
        logged "ICS LIMIT: 'Enable:Wi-Fi 9' tried 3 times in 600 s without lasting success; waiting." events,
        "the line about the activation limit is missing"
    )

    assertRoles icsOff sim
    assertInvariants sim

[<Fact>]
let ``a roam right after an activation is revoked when the spacing after that activation is over, not later`` () =
    let world = lateWorld ()
    world.CableUp <- false
    world.SetInRange(foreign, true)
    wifiOnHome world
    let sim = start world
    sim.Run 184.0
    Assert.Equal<float list>([ 5180.0 ], timesOf PortNames.EnableIcsRaw world.Trace)

    // 4 s after the engine enabled ICS on the Wi-Fi, the Wi-Fi roams.
    roamAway world
    sim.Run 60.0
    // ActionSpacingSeconds after the activation: the first tick at or after 5195.
    Assert.Equal<float list>([ 5196.0 ], timesOf PortNames.DisableIcsRaw world.Trace)
    assertRoles icsOff sim
    assertInvariants sim

[<Fact>]
let ``a revoke that fails is retried every FailureSpacingSeconds, without limit, and the adapter is not restarted meanwhile`` () =
    let sim = sharingWifi ()
    let world = sim.World
    world.SetFault(PortNames.DisableIcsRaw, FailWith "simulated DisableSharing failure", WhileSet)
    let mark = sim.Mark
    let roamed = world.Now
    roamAway world
    sim.Run 600.0

    Assert.Equal<float list>([ for index in 0..9 -> roamed + 60.0 * float index ], timesOf PortNames.DisableIcsRaw (sim.Since mark))
    Assert.Empty(callsOf PortNames.RestartAdapter (sim.Since mark))
    assertRoles onWifi sim

    world.ClearFault PortNames.DisableIcsRaw
    sim.Run 60.0
    assertRoles icsOff sim
    assertInvariants sim

[<Fact>]
let ``waiting for the move to the cable, the Wi-Fi roams to the foreign network: revoked at once, and the device goes off when the cable has held`` () =
    // The cable link is Up but has no gateway: ICS cannot move to it, and still shares the Wi-Fi.
    let sim = sharingWifi ()
    let world = sim.World
    world.UsbGateway <- false
    let back = world.Now
    world.CableUp <- true
    sim.Run 200.0
    assertRoles onWifi sim
    Assert.Equal(Enabled, world.WifiDevice)

    let mark = sim.Mark
    let roamed = world.Now
    roamAway world
    sim.Run 20.0
    Assert.Equal<float list>([ roamed ], timesOf PortNames.DisableIcsRaw (sim.Since mark))
    assertRoles icsOff sim
    // The cable has been Up for more than 180 s: with nothing shared any more the Wi-Fi goes off.
    Assert.Equal(1, countOf PortNames.DisableWifiDevice (sim.Since mark))
    Assert.Equal(Disabled, world.WifiDevice)
    Assert.True(roamed - back >= settings.WifiOffDelaySeconds)
    assertInvariants sim

// ---- read errors -----------------------------------------------------------------------------------

[<Fact>]
let ``an ICS read that fails for 30 s delays the first change by those 30 s and not more`` () =
    let clean = start (lateWorld ())
    clean.Run 120.0
    let cleanFirst = List.head (timesOf PortNames.EnableIcsRaw clean.World.Trace)
    Assert.Equal(5010.0, cleanFirst)

    let world = lateWorld ()
    world.SetFault(PortNames.ReadIcs, FailWith "simulated COM failure 0x80070005", UntilUptime 5030.0)
    let sim = start world
    sim.Run 120.0
    let first = List.head (timesOf PortNames.EnableIcsRaw world.Trace)

    // The first tick whose read works: the delays of the rules were counted meanwhile.
    Assert.Equal(5030.0, first)
    Assert.True(first - cleanFirst <= 30.0)

    // A failed read is written down and tried again at the next tick: 15 ticks, 15 reads.
    let failing = Trace.between 5000.0 5030.0 world.Trace
    Assert.Equal(15, countOf PortNames.ReadIcs failing)
    Assert.Empty(actions failing)
    Assert.Equal<string list>([ "ICS READ ERROR: simulated COM failure 0x80070005" ], linesStarting "ICS READ ERROR:" world.Trace)
    assertRoles onCable sim
    assertInvariants sim

[<Fact>]
let ``failed reads use up no attempt: the three activations of the window are all still there`` () =
    let attempts (readsFailUntil: float option) : float list =
        let world = lateWorld ()
        world.SetFault(PortNames.EnableIcsRaw, FailWith "simulated EnableSharing failure", WhileSet)

        match readsFailUntil with
        | Some until -> world.SetFault(PortNames.ReadIcs, FailWith "simulated COM failure", UntilUptime until)
        | None -> ()

        let sim = start world
        sim.Run 600.0
        assertInvariants sim
        timesOf PortNames.EnableIcsRaw world.Trace

    Assert.Equal<float list>([ 5010.0; 5070.0; 5130.0 ], attempts None)
    Assert.Equal<float list>([ 5030.0; 5090.0; 5150.0 ], attempts (Some 5030.0))
    Assert.Equal<float list>([ 5300.0; 5360.0; 5420.0 ], attempts (Some 5300.0))

[<Fact>]
let ``a read that fails in the middle of a quiet day changes nothing`` () =
    let sim = steady ()
    let world = sim.World
    let mark = sim.Mark
    world.SetFault(PortNames.ReadIcs, ThrowWith "simulated COM exception", UntilUptime(world.Now + 300.0))
    sim.Run 400.0
    Assert.Empty(actions (sim.Since mark))
    Assert.True(logged "ICS READ ERROR: simulated COM exception" (sim.Since mark))
    assertRoles onCable sim
    assertInvariants sim

[<Fact>]
let ``a read that fails between the decision and the change stops the change`` () =
    // In the tick that would enable ICS, the read that refreshes the state works and the fresh
    // one right before the change does not.
    let world = lateWorld ()
    let sim = start world
    sim.Run 10.0
    Assert.Empty(enabledSources world.Trace)
    world.SetFault(PortNames.ReadIcs, FailWith "simulated COM failure", FromCall(2, 1))
    let mark = sim.Mark
    sim.Run 2.0
    Assert.Equal<string list>([ PortNames.ReadIcs; PortNames.ReadIcs ], operations (sim.Since mark))
    Assert.True(logged "ICS READ ERROR: simulated COM failure" (sim.Since mark))

    // The next tick reads again and does what the previous one could not.
    sim.Run 2.0
    Assert.Equal<float list>([ 5012.0 ], timesOf PortNames.EnableIcsRaw world.Trace)
    assertRoles onCable sim
    assertInvariants sim

// ---- changes that do not work, and the limit -------------------------------------------------------

let private twoHours: float = 7200.0

/// A PC on which every activation goes wrong in the given way, for two hours.
let private failingActivations (arrange: FakeWorld -> unit) : Sim =
    let world = lateWorld ()
    arrange world
    let sim = start world
    sim.Run twoHours
    sim

[<Fact>]
let ``an activation that reports success without effect, one that throws, one that fails: three per window for hours, and no restart`` () =
    let cases: (string * (FakeWorld -> unit)) list =
        [ "no effect", (fun world -> world.EnableIcsMode <- NoEffect)
          "throws", (fun world -> world.SetFault(PortNames.EnableIcsRaw, ThrowWith "simulated COM exception", WhileSet))
          "fails", (fun world -> world.SetFault(PortNames.EnableIcsRaw, FailWith "simulated failure", WhileSet))
          "public side only", (fun world -> world.EnableIcsMode <- PublicOnly) ]

    for name, arrange in cases do
        let sim = failingActivations arrange
        let times = timesOf PortNames.EnableIcsRaw sim.World.Trace

        // Three attempts 60 s apart, then nothing until the first of them is 600 s old.
        Assert.True(
            (List.truncate 6 times = [ 5010.0; 5070.0; 5130.0; 5610.0; 5670.0; 5730.0 ]),
            sprintf "%s: %A" name (List.truncate 6 times)
        )

        Assert.Equal(36, times.Length)
        Assert.True(maxInWindow settings.AttemptWindowSeconds times <= settings.MaxAttempts, name)
        // A change that was not verified restarts nothing.
        Assert.Equal(0, countOf PortNames.RestartAdapter sim.World.Trace)

        Assert.True(
            logged "ICS LIMIT: 'Enable:Ethernet_Uplink' tried 3 times in 600 s without lasting success; waiting." sim.World.Trace,
            name
        )

        assertInvariants sim

[<Fact>]
let ``an activation whose verifying read fails counts as an attempt like any other`` () =
    let world = lateWorld ()

    world.AddHook(fun event ->
        if Trace.isCall PortNames.EnableIcsRaw event then
            world.SetFault(PortNames.ReadIcs, FailWith "simulated COM failure", ForCalls 1)
            world.SetIcs([], []))

    let sim = start world
    sim.Run 1800.0
    let times = timesOf PortNames.EnableIcsRaw world.Trace
    Assert.True(maxInWindow settings.AttemptWindowSeconds times <= settings.MaxAttempts, sprintf "%A" times)
    Assert.Equal(9, times.Length)
    Assert.Equal(0, countOf PortNames.RestartAdapter world.Trace)
    assertInvariants sim

/// Every activation works and is verified; someone switches ICS off again this many seconds later.
let private revertedAfter (seconds: float) : Sim =
    let world = lateWorld ()

    world.AddHook(fun event ->
        if Trace.isCall PortNames.EnableIcsRaw event then
            if seconds <= 0.0 then
                // Right after the verifying read: the change lasts for exactly one read.
                let mutable armed = true

                world.AddHook(fun later ->
                    if armed && Trace.isCall PortNames.ReadIcs later then
                        armed <- false
                        world.SetIcs([], []))
            else
                world.Schedule(world.Now + seconds, "someone switches ICS off", (fun changed -> changed.SetIcs([], []))))

    let sim = start world
    sim.Run twoHours
    sim

[<Fact>]
let ``an activation that lasts for one read, or for less than a minute, does not escape the limit: three activations and three restarts per window`` () =
    for seconds in [ 0.0; 6.0; 30.0; 50.0 ] do
        let sim = revertedAfter seconds
        let events = sim.World.Trace
        let enables = timesOf PortNames.EnableIcsRaw events
        let restarts = timesOf PortNames.RestartAdapter events

        Assert.True(enables.Length >= 30, sprintf "reverted after %g s: only %d activations in two hours" seconds enables.Length)

        Assert.True(
            maxInWindow settings.AttemptWindowSeconds enables <= settings.MaxAttempts,
            sprintf "reverted after %g s: %d activations within 600 s" seconds (maxInWindow 600.0 enables)
        )

        Assert.True(
            maxInWindow settings.AttemptWindowSeconds restarts <= settings.MaxAttempts,
            sprintf "reverted after %g s: %d restarts within 600 s" seconds (maxInWindow 600.0 restarts)
        )

        // Each of these activations was verified, and restarted the adapter.
        Assert.Equal(enables.Length, restarts.Length)
        assertInvariants sim

[<Fact>]
let ``attempts are forgotten only when the wanted state lasted SettleClearSeconds: a share that holds 80 s is a success each time`` () =
    let sim = revertedAfter 80.0
    let enables = timesOf PortNames.EnableIcsRaw sim.World.Trace

    // Each activation held for more than a minute: the next one is not a retry of a failure.
    Assert.True(maxInWindow settings.AttemptWindowSeconds enables > settings.MaxAttempts, sprintf "%A" (List.truncate 10 enables))
    Assert.False(logged "ICS LIMIT:" sim.World.Trace)
    // One every 80 s or so, for two hours.
    Assert.True(enables.Length >= 78 && enables.Length <= 92, sprintf "%d activations" enables.Length)
    assertInvariants sim

[<Fact>]
let ``a switch-off that has no effect is repeated every minute, for hours, and never restarts the adapter`` () =
    let world = lateWorld ()
    world.PrivateLink <- false
    world.SetIcs([ usb ], [ power ])
    world.DisableIcsMode <- NoEffect
    let sim = start world
    sim.Run twoHours
    let offs = timesOf PortNames.DisableIcsRaw world.Trace

    // From 600 s after the start, one a minute: switch-offs are never given up.
    Assert.Equal(5600.0, List.head offs)
    Assert.Equal(110, offs.Length)

    for earlier, later in List.pairwise offs do
        Assert.Equal(settings.FailureSpacingSeconds, later - earlier)

    Assert.Equal(0, countOf PortNames.RestartAdapter world.Trace)
    assertRoles onCable sim
    assertInvariants sim

[<Fact>]
let ``ICS that someone keeps enabling is switched off every time, but the adapter is restarted three times per window only`` () =
    // The second router is unplugged; two seconds after every switch-off someone enables ICS again.
    let world = lateWorld ()
    world.PrivateLink <- false
    world.SetIcs([ usb ], [ power ])

    world.AddHook(fun event ->
        if Trace.isCall PortNames.DisableIcsRaw event then
            world.Schedule(world.Now + 2.0, "someone enables ICS again", (fun changed -> changed.SetIcs([ usb ], [ power ]))))

    let sim = start world
    sim.Run twoHours
    let events = world.Trace
    let offs = timesOf PortNames.DisableIcsRaw events
    let restarts = timesOf PortNames.RestartAdapter events

    // One switch-off every 16 s, the spacing after a successful change, for as long as it goes on.
    Assert.True(offs.Length > 350, sprintf "%d switch-offs" offs.Length)
    Assert.True(maxInWindow settings.AttemptWindowSeconds offs > 30)

    Assert.True(
        maxInWindow settings.AttemptWindowSeconds restarts <= settings.MaxAttempts,
        sprintf "%d restarts within 600 s" (maxInWindow 600.0 restarts)
    )

    Assert.Equal(3, restarts.Length)

    Assert.True(
        linesStarting "ICS LIMIT: 'Disable' ran " events
        |> List.forall (fun line ->
            line.EndsWith(" times in 600 s: ICS is switched off again, Ethernet_Private is not restarted.", StringComparison.Ordinal))
    )

    Assert.NotEmpty(linesStarting "ICS LIMIT: 'Disable' ran " events)
    assertInvariants sim

[<Fact>]
let ``the attempt limit holds when the clock moves inside the port calls: no lost retry and no made-up failure`` () =
    // Every port call takes time, as on the real PC: the instant of the decision and the instant of
    // the change differ. An attempt that leaves the window between the two must not be replaced
    // by an attempt that was never made.
    for cost in [ 0.1; 0.25; 0.5; 1.0 ] do
        let world = lateWorld ()
        world.SetCallCost(PortNames.ReadIcs, cost)
        world.SetCallCost(PortNames.AdapterState, cost / 10.0)
        world.SetFault(PortNames.EnableIcsRaw, FailWith "simulated failure", WhileSet)
        let sim = start world
        sim.Run 6000.0
        let times = timesOf PortNames.EnableIcsRaw world.Trace

        Assert.True(
            maxInWindow settings.AttemptWindowSeconds times <= settings.MaxAttempts,
            sprintf "cost %g: %d attempts within 600 s" cost (maxInWindow 600.0 times)
        )

        // Three real attempts in every window of about 600 s: none is skipped.
        Assert.True(times.Length >= 27, sprintf "cost %g: only %d attempts in 6000 s: %A" cost times.Length times)
        Assert.False(logged "attempt limit" world.Trace, sprintf "cost %g: a failure that never happened was logged" cost)

        for line in linesStarting "ICS ERROR:" world.Trace do
            Assert.Contains("simulated failure", line)

        assertInvariants sim
