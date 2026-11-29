/// The Wi-Fi block of every tick (DESIGN.md, section 5): the behaviour of the PowerShell
/// controller v2, with the two differences decided for the service: the Wi-Fi stays on as a
/// reserve for WifiOffDelaySeconds after the cable is back, and it is disabled only with proof
/// that ICS does not share it.
module UplinkAutoSwitch.Core.Tests.WifiTests

open System
open System.Text.RegularExpressions
open Xunit
open UplinkAutoSwitch
open UplinkAutoSwitch.Testing
open UplinkAutoSwitch.Core.Tests.Support

let private stateLine: string = "STATE: Ethernet Up; Wi-Fi disabled (PnP 22)."
let private standbyLine: string = "STANDBY: Ethernet Up for less than 180 s; Wi-Fi kept as reserve; SSID=HomeNet-0042."
let private disabledLine: string = "ACTION: Ethernet Up; disabled Wi-Fi hardware."
let private connectedLine: string = "CONNECTED: SSID=HomeNet-0042; Ethernet=Disconnected; Wi-Fi=Up."
let private requestLine: string = "CONNECT REQUEST: profile=HomeNet-0042; exit=0; Connection request was completed successfully."
let private connectingLine: string = "WAIT: connecting to HomeNet-0042; current SSID=; adapter=Disconnected."

let private connectCall: string = sprintf "WlanConnect(%s, %s)" home wifi

/// A PC long after boot whose cable has no link.
let private withoutCable () : FakeWorld =
    let world = lateWorld ()
    world.CableUp <- false
    world

let private wifiActions (events: TraceEvent seq) : string list =
    actions events
    |> List.filter (fun text -> not (text.Contains("Ics", StringComparison.Ordinal)) && not (text.StartsWith("RestartAdapter", StringComparison.Ordinal)))

// ---- cable Up ------------------------------------------------------------------------------------

[<Fact>]
let ``cable Up and the Wi-Fi device already disabled: one state line, repeated every 60 s, and nothing else`` () =
    let sim = start (lateWorld ())
    sim.Run 300.0
    let events = sim.World.Trace

    Assert.Empty(wifiActions events)
    Assert.Equal<string list>([ stateLine ], wifiLines events |> List.distinct)
    // Unchanged state lines come back every StateLogIntervalSeconds.
    Assert.Equal<float list>([ 5000.0; 5060.0; 5120.0; 5180.0; 5240.0 ], timesOfLine stateLine events)
    Assert.Equal(Disabled, sim.World.WifiDevice)
    assertInvariants sim

[<Fact>]
let ``a device found disabled is not switched on because the cable has been Up for less than 180 s`` () =
    // The engine starts: for it the cable has been Up for zero seconds.
    let sim = start (lateWorld ())
    sim.Run 60.0
    Assert.Equal(0, countOf PortNames.EnableWifiDevice sim.World.Trace)

    // And after a restart of the service, again.
    sim.RestartService()
    sim.Run 60.0
    Assert.Equal(0, countOf PortNames.EnableWifiDevice sim.World.Trace)
    Assert.Equal(Disabled, sim.World.WifiDevice)
    assertInvariants sim

[<Fact>]
let ``cable Up at the start with the Wi-Fi enabled: kept connected as a reserve for 180 s, then disabled right after a fresh ICS read`` () =
    let world = lateWorld ()
    world.WifiDevice <- Enabled
    let sim = start world
    let started = world.Now

    // The reserve behaves as with the cable down: it is connected to the home network.
    sim.Run 178.0
    Assert.Empty(callsOf PortNames.DisableWifiDevice world.Trace)
    Assert.Equal(home, world.Ssid)
    Assert.Equal<string list>([ connectCall ], wifiActions world.Trace)

    Assert.Equal<string list>(
        [ requestLine; connectingLine; standbyLine ],
        wifiLines world.Trace |> List.distinct
    )

    // The cable stays the uplink meanwhile: ICS is shared from it, never from the reserve.
    Assert.Equal<string list>([ usb ], enabledSources world.Trace)

    let mark = sim.Mark
    sim.Run 4.0
    let offs = callsOf PortNames.DisableWifiDevice (sim.Since mark)
    Assert.Equal(1, offs.Length)
    let off = List.head offs
    Assert.Equal(started + 180.0, off.Uptime)

    // In that tick: an ICS read, then the disable, and no ICS change.
    let tick = sameScope world.Trace off
    let sequence = operations tick
    Assert.Equal<string list>([ PortNames.ReadIcs; PortNames.DisableWifiDevice ], sequence |> List.skip (sequence.Length - 2))
    Assert.DoesNotContain(PortNames.EnableIcsRaw, sequence)
    Assert.DoesNotContain(PortNames.DisableIcsRaw, sequence)

    Assert.Equal<string list>([ disabledLine; stateLine ], wifiLines (sim.Since mark))
    Assert.Equal(Disabled, world.WifiDevice)

    // Nothing else afterwards.
    let later = sim.Mark
    sim.Run 200.0
    Assert.Empty(actions (sim.Since later))
    Assert.Equal<string list>([ stateLine ], wifiLines (sim.Since later) |> List.distinct)
    assertRoles onCable sim
    assertInvariants sim

[<Fact>]
let ``the 180 s of reserve start again when the service restarts`` () =
    let world = lateWorld ()
    world.WifiDevice <- Enabled
    let sim = start world
    sim.Run 170.0
    sim.RestartService()
    let restarted = world.Now
    sim.Run 178.0
    Assert.Empty(callsOf PortNames.DisableWifiDevice world.Trace)
    sim.Run 4.0
    Assert.Equal<float list>([ restarted + 180.0 ], timesOf PortNames.DisableWifiDevice world.Trace)
    assertInvariants sim

// ---- cable down ----------------------------------------------------------------------------------

[<Fact>]
let ``cable down and device disabled: enabled, connect request in the same tick, CONNECTED when the SSID appears`` () =
    let world = withoutCable ()
    let sim = start world
    sim.Run 12.0
    let events = world.Trace

    Assert.Equal<string list>([ PortNames.EnableWifiDevice; connectCall ], wifiActions events)
    // Both in the first tick.
    Assert.Equal<float list>([ 5000.0 ], timesOf PortNames.EnableWifiDevice events)
    Assert.Equal<float list>([ 5000.0 ], timesOf PortNames.WlanConnect events)

    Assert.Equal<string list>(
        [ "ACTION: Ethernet=Disconnected; enabled Wi-Fi hardware from PnP 22 (adapter Status was Not Present)."
          requestLine
          connectingLine
          connectedLine ],
        wifiLines events
    )

    // The association takes 4 s: the line comes at the first tick that sees the SSID.
    Assert.Equal<float list>([ 5004.0 ], timesOfLine connectedLine events)
    Assert.Equal(home, world.Ssid)
    assertInvariants sim

[<Fact>]
let ``connect requests are at least ConnectIntervalSeconds apart`` () =
    let world = withoutCable ()
    world.SetInRange(home, false)
    let sim = start world
    sim.Run 100.0
    let times = timesOf PortNames.WlanConnect world.Trace

    // Ticks are 2 s apart: the first tick at least 15 s after the previous request.
    Assert.Equal<float list>([ 5000.0; 5016.0; 5032.0; 5048.0; 5064.0; 5080.0; 5096.0 ], times)

    for earlier, later in List.pairwise times do
        Assert.True(later - earlier >= settings.ConnectIntervalSeconds)

    Assert.Equal(1, countOf PortNames.EnableWifiDevice world.Trace)
    // The unchanged WAIT line is written when it changes and once a minute, not at every request.
    Assert.Equal<float list>([ 5000.0; 5064.0 ], timesOfLine connectingLine world.Trace)
    Assert.Equal(7, (linesStarting "CONNECT REQUEST:" world.Trace).Length)
    assertInvariants sim

[<Fact>]
let ``the interval between requests follows the setting`` () =
    let custom = { settings with ConnectIntervalSeconds = 6.0 }
    let world = lateWorldWith custom
    world.CableUp <- false
    world.SetInRange(home, false)
    let sim = startWith custom world
    sim.Run 20.0
    Assert.Equal<float list>([ 5000.0; 5006.0; 5012.0; 5018.0 ], timesOf PortNames.WlanConnect world.Trace)

[<Fact>]
let ``the outcome text of the connect command goes to the log and decides nothing: connected means SSID observed`` () =
    let world = withoutCable ()
    world.WlanConnectOutcome <- Some "exit=1; There is no profile \"HomeNet-0042\" assigned to the specified interface."
    let sim = start world
    sim.Run 10.0

    Assert.True(
        logged
            "CONNECT REQUEST: profile=HomeNet-0042; exit=1; There is no profile \"HomeNet-0042\" assigned to the specified interface."
            world.Trace
    )

    // The command "failed", the SSID is there: connected.
    Assert.True(logged connectedLine world.Trace)
    Assert.Equal(1, countOf PortNames.WlanConnect world.Trace)

    // And the other way round: the command "succeeds" but the SSID never appears.
    let silent = withoutCable ()
    silent.SetInRange(home, false)
    let other = start silent
    other.Run 40.0
    Assert.True(logged requestLine silent.Trace)
    Assert.False(logged "CONNECTED:" silent.Trace)
    Assert.Equal("", (statusOf (other.AsUser(1, Status))).Uplink)

[<Fact>]
let ``after a cable-up period the next request is immediate, even if the previous one was a moment ago`` () =
    // The device cannot be disabled here, so it stays enabled through the whole period with the
    // cable Up: what makes the next request immediate is the cable-up period, not a new enable.
    let world = withoutCable ()
    world.SetInRange(home, false)
    let sim = start world
    sim.Run 30.0
    world.SetFault(PortNames.DisableWifiDevice, FailWith "simulated PnP failure", WhileSet)
    world.CableUp <- true
    sim.Run 190.0

    // During the reserve the requests went on; the last one 12 s before the cable drops again.
    let before = timesOf PortNames.WlanConnect world.Trace
    Assert.Equal(5208.0, List.last before)
    Assert.True(countOf PortNames.DisableWifiDevice world.Trace > 0, "the engine never tried to disable the device")
    Assert.Equal(Enabled, world.WifiDevice)

    world.CableUp <- false
    let dropped = world.Now
    sim.Run 4.0
    let after = timesOf PortNames.WlanConnect (Trace.since dropped world.Trace)
    Assert.Equal<float list>([ dropped ], after)
    Assert.Equal(1, countOf PortNames.EnableWifiDevice world.Trace)
    assertInvariants sim

[<Fact>]
let ``boot with the cable Up, the device disabled and the adapter not present: only the state line`` () =
    let world = bootWorld ()
    Assert.Equal(Absent, world.WifiAdapter)
    let sim = start world
    sim.Run 300.0
    Assert.Empty(wifiActions world.Trace)
    Assert.Equal<string list>([ stateLine ], wifiLines world.Trace |> List.distinct)
    Assert.Equal(20.0, List.head (timesOfLine stateLine world.Trace))
    assertInvariants sim

[<Fact>]
let ``boot with the cable down, the device disabled and a driver that takes time: enable, wait for the adapter, request, connected`` () =
    let world = bootWorld ()
    world.CableUp <- false
    world.DriverStartDelay <- 6.0
    let sim = start world
    sim.Run 20.0
    let events = world.Trace

    Assert.Equal<string list>(
        [ "ACTION: Ethernet=Disconnected; enabled Wi-Fi hardware from PnP 22 (adapter Status was Not Present)."
          "WAIT: Wi-Fi driver starting; adapter=Not Present."
          requestLine
          connectingLine
          connectedLine ],
        wifiLines events
    )

    Assert.Equal<float list>([ 20.0 ], timesOf PortNames.EnableWifiDevice events)
    // No request while the adapter is not there; the first one as soon as it is.
    Assert.Equal<float list>([ 26.0 ], timesOf PortNames.WlanConnect events)
    Assert.Equal<float list>([ 30.0 ], timesOfLine connectedLine events)
    assertInvariants sim

[<Fact>]
let ``an administratively disabled adapter is enabled, and the same tick goes on to the connect request`` () =
    let world = withoutCable ()
    world.WifiDevice <- Enabled
    world.WifiAdminDisabled <- true
    Assert.Equal(AdminDisabled, world.WifiAdapter)
    let sim = start world
    sim.Run 10.0
    let events = world.Trace

    Assert.Equal<string list>([ sprintf "EnableAdapter(%s)" wifi; connectCall ], wifiActions events)
    Assert.Equal<float list>([ 5000.0 ], timesOf PortNames.WlanConnect events)

    Assert.Equal<string list>(
        [ "ACTION: enabled administratively disabled Wi-Fi adapter."
          requestLine
          connectingLine
          connectedLine ],
        wifiLines events
    )

    assertInvariants sim

[<Fact>]
let ``an adapter that stays disabled after being enabled waits with the driver line`` () =
    let world = withoutCable ()
    world.WifiDevice <- Enabled
    world.WifiAdapterOverride <- Some AdminDisabled
    let sim = start world
    sim.Run 6.0
    Assert.True(logged "WAIT: Wi-Fi driver starting; adapter=Disabled." world.Trace)
    Assert.Equal(0, countOf PortNames.WlanConnect world.Trace)
    // Tried again at every tick, as v2 did.
    Assert.Equal(3, countOf PortNames.EnableAdapter world.Trace)
    assertInvariants sim

[<Fact>]
let ``a stopped WLAN service is started before anything else is asked of the Wi-Fi`` () =
    let world = withoutCable ()
    world.WlanService <- false
    let sim = start world
    sim.Run 10.0
    let events = world.Trace

    Assert.Equal<string list>(
        [ PortNames.EnableWifiDevice; PortNames.StartWlanService; connectCall ],
        wifiActions events
    )

    Assert.Equal<float list>([ 5000.0 ], timesOf PortNames.StartWlanService events)
    Assert.True(logged "ACTION: started WLAN AutoConfig service." events)
    Assert.True(logged connectedLine events)
    Assert.True(world.WlanService)
    assertInvariants sim

[<Fact>]
let ``a device that is not physically present: the wait line with the state of the cable, and no action`` () =
    let cases: (AdapterState * string) list =
        [ Up, "Up"
          Disconnected, "Disconnected"
          AdminDisabled, "Disabled"
          Absent, "Not Present" ]

    for state, text in cases do
        let world = lateWorld ()
        world.WifiDevice <- NotPresent
        world.UsbState <- state
        let sim = start world
        sim.Run 130.0
        let expected = sprintf "WAIT: Wi-Fi device is not physically present. Ethernet=%s." text
        Assert.Empty(wifiActions world.Trace)
        Assert.Equal<string list>([ expected ], wifiLines world.Trace |> List.distinct)
        Assert.Equal(3, (timesOfLine expected world.Trace).Length)
        assertInvariants sim

[<Fact>]
let ``a device state that cannot be read is an ERROR line, not 'not present', and the ICS block still runs`` () =
    let world = lateWorld ()
    world.WifiDevice <- Enabled
    world.SetFault(PortNames.WifiDeviceState, FailWith "CM_Get_DevNode_Status failed: 0x0000000D", WhileSet)
    let sim = start world
    sim.Run 60.0
    let lines = wifiLines world.Trace |> List.distinct

    Assert.Equal(1, lines.Length)
    Assert.StartsWith("ERROR:", List.head lines)
    Assert.Contains("CM_Get_DevNode_Status failed: 0x0000000D", List.head lines)
    Assert.False(logged "not physically present" world.Trace)
    Assert.Empty(wifiActions world.Trace)

    // The ICS rules went on: the cable is shared after the usual 10 s.
    assertRoles onCable sim
    Assert.Equal<float list>([ 5010.0 ], timesOf PortNames.EnableIcsRaw world.Trace)

    // When the state can be read again the block picks up where it must: the reserve, then off.
    world.ClearFault PortNames.WifiDeviceState
    sim.Run 200.0
    Assert.Equal(Disabled, world.WifiDevice)
    assertInvariants sim

// ---- failed actions ------------------------------------------------------------------------------

let private errorPattern (what: string) : Regex =
    Regex(sprintf "^ERROR: .+ failed: %s$" (Regex.Escape what))

[<Fact>]
let ``a device that cannot be enabled: one ERROR line a minute, and the rest of the block is skipped`` () =
    let world = withoutCable ()
    world.WlanService <- false
    world.SetFault(PortNames.EnableWifiDevice, FailWith "simulated PnP failure", WhileSet)
    let sim = start world
    sim.Run 600.0
    let events = world.Trace
    let lines = wifiLines events

    // 300 ticks, each with a failed enable, and ten lines: one per StateLogIntervalSeconds.
    Assert.Equal(300, countOf PortNames.EnableWifiDevice events)
    Assert.Equal(10, lines.Length)

    for line in lines do
        Assert.Matches(errorPattern "simulated PnP failure", line)

    // The failed action ends the block for the tick: no service start, no SSID read, no request.
    Assert.Equal(0, countOf PortNames.StartWlanService events)
    Assert.Equal(0, countOf PortNames.WlanSsid events)
    Assert.Equal(0, countOf PortNames.WlanConnect events)

    // It works again: the block goes on from there.
    world.ClearFault PortNames.EnableWifiDevice
    sim.Run 10.0
    Assert.Equal(Enabled, world.WifiDevice)
    Assert.True(logged connectedLine world.Trace)
    assertInvariants sim

[<Fact>]
let ``a WLAN service that cannot be started: ERROR line, no connect request`` () =
    let world = withoutCable ()
    world.WifiDevice <- Enabled
    world.WlanService <- false
    world.SetFault(PortNames.StartWlanService, FailWith "simulated service failure", WhileSet)
    let sim = start world
    sim.Run 120.0
    let lines = wifiLines world.Trace

    Assert.Equal(2, lines.Length)

    for line in lines do
        Assert.Matches(errorPattern "simulated service failure", line)

    Assert.Equal(60, countOf PortNames.StartWlanService world.Trace)
    Assert.Equal(0, countOf PortNames.WlanConnect world.Trace)
    assertInvariants sim

[<Fact>]
let ``an adapter that cannot be enabled: ERROR line, no connect request`` () =
    let world = withoutCable ()
    world.WifiDevice <- Enabled
    world.WifiAdminDisabled <- true
    world.SetFault(PortNames.EnableAdapter, FailWith "simulated adapter failure", WhileSet)
    let sim = start world
    sim.Run 60.0
    let lines = wifiLines world.Trace

    Assert.Equal(1, lines.Length)
    Assert.Matches(errorPattern "simulated adapter failure", List.head lines)
    Assert.Equal(0, countOf PortNames.WlanConnect world.Trace)
    Assert.Equal(0, countOf PortNames.WlanSsid world.Trace)
    assertInvariants sim

[<Fact>]
let ``two actions failing together still give one line per interval`` () =
    // The device enables on the third tick only; the service never starts.
    let world = withoutCable ()
    world.WlanService <- false
    world.SetFault(PortNames.EnableWifiDevice, FailWith "simulated PnP failure", ForCalls 2)
    world.SetFault(PortNames.StartWlanService, FailWith "simulated service failure", WhileSet)
    let sim = start world
    sim.Run 60.0
    let lines = wifiLines world.Trace

    // The PnP error, the enable, then the service error: each written once.
    Assert.Equal(3, lines.Length)
    Assert.Matches(errorPattern "simulated PnP failure", lines.[0])
    Assert.StartsWith("ACTION: Ethernet=Disconnected; enabled Wi-Fi hardware from PnP 22", lines.[1])
    Assert.Matches(errorPattern "simulated service failure", lines.[2])
    assertInvariants sim

// ---- other networks ------------------------------------------------------------------------------

[<Fact>]
let ``Wi-Fi on a foreign SSID with the cable down: requests go on and the Wi-Fi is never an uplink`` () =
    let world = withoutCable ()
    world.WifiDevice <- Enabled
    world.SetInRange(home, false)
    world.SetInRange(foreign, true)
    world.Associate foreign
    let sim = start world
    sim.Run 400.0
    let events = world.Trace

    Assert.Equal(Up, world.WifiAdapter)
    Assert.Equal(foreign, world.Ssid)

    // A request every 16 s, for as long as it lasts.
    let times = timesOf PortNames.WlanConnect events
    Assert.Equal(25, times.Length)
    Assert.Equal(5000.0, List.head times)

    Assert.Equal<string list>(
        [ requestLine
          "WAIT: connecting to HomeNet-0042; current SSID=Second Router-A1B2C3; adapter=Up." ],
        wifiLines events |> List.distinct
    )

    // Up, with a gateway, for more than twice UplinkSwitchDelaySeconds: still not an uplink.
    Assert.Empty(enabledSources events)
    assertRoles icsOff sim
    let status = statusOf (sim.AsUser(1, Status))
    Assert.Equal("", status.Uplink)
    Assert.Equal(foreign, status.Ssid)

    // The home network comes back in range: the next request joins it, and it becomes the uplink.
    world.SetInRange(home, true)
    sim.Run 30.0
    Assert.Equal(home, world.Ssid)
    Assert.True(logged connectedLine world.Trace)
    Assert.Equal(wifi, (statusOf (sim.AsUser(1, Status))).Uplink)
    assertInvariants sim

[<Fact>]
let ``an SSID that differs from the home one only by case is another network`` () =
    let lookalike = home.ToLowerInvariant()
    Assert.NotEqual<string>(home, lookalike)
    let world = withoutCable ()
    world.WifiDevice <- Enabled
    world.SetInRange(home, false)
    world.SetInRange(lookalike, true)
    world.Associate lookalike
    let sim = start world
    sim.Run 300.0

    Assert.False(logged "CONNECTED:" world.Trace)
    Assert.True(countOf PortNames.WlanConnect world.Trace >= 18)
    Assert.Empty(enabledSources world.Trace)
    Assert.Equal("", (statusOf (sim.AsUser(1, Status))).Uplink)
    assertInvariants sim

[<Fact>]
let ``an SSID that is readable while the adapter is still Disconnected is not a connection yet`` () =
    // Seen in the log of v2: 'current SSID=HomeNet-0042; adapter=Disconnected'.
    let world = withoutCable ()
    world.LinkUpDelay <- 6.0
    let sim = start world
    sim.Run 16.0
    let events = world.Trace

    // Associated at 5004, link Up at 5010.
    Assert.Equal<float list>([ 5010.0 ], timesOfLine connectedLine events)
    Assert.Equal(1, countOf PortNames.WlanConnect events)
    assertInvariants sim

// ---- the cable comes and goes ---------------------------------------------------------------------

[<Fact>]
let ``a drop of 12 s and then a burst of three more: the Wi-Fi is enabled once, never disabled in the burst, and goes off 180 s after the last return`` () =
    let sim = steady ()
    let world = sim.World
    let mark = sim.Mark

    world.CableUp <- false
    sim.Run 12.0
    world.CableUp <- true
    sim.Run 60.0
    // A minute after the cable came back the reserve is still there, connected.
    Assert.Equal(Enabled, world.WifiDevice)
    Assert.Equal(home, world.Ssid)

    let mutable lastReturn = 0.0

    for _ in 1..3 do
        world.CableUp <- false
        sim.Run 12.0
        world.CableUp <- true
        lastReturn <- world.Now
        sim.Run 10.0

    Assert.Equal(1, countOf PortNames.EnableWifiDevice (sim.Since mark))
    Assert.Equal(0, countOf PortNames.DisableWifiDevice (sim.Since mark))
    Assert.Equal(home, world.Ssid)
    // From the second drop on the Wi-Fi is there at once: no new request was needed.
    Assert.Equal(1, countOf PortNames.WlanConnect (sim.Since mark))

    sim.Run 200.0
    let offs = callsOf PortNames.DisableWifiDevice (sim.Since mark)
    Assert.Equal(1, offs.Length)
    Assert.Equal(lastReturn + 180.0, (List.head offs).Uptime)

    // The disable still went through the proof: a fresh read right before it.
    let sequence = operations (sameScope world.Trace (List.head offs))
    Assert.Equal<string list>([ PortNames.ReadIcs; PortNames.DisableWifiDevice ], sequence |> List.skip (sequence.Length - 2))

    // ICS was on the cable all the time: no drop was long enough to move it.
    Assert.Empty(callsOf PortNames.EnableIcsRaw (sim.Since mark))
    Assert.Empty(callsOf PortNames.DisableIcsRaw (sim.Since mark))
    Assert.Empty(callsOf PortNames.RestartAdapter (sim.Since mark))
    assertRoles onCable sim
    assertInvariants sim

[<Fact>]
let ``with the cable back the connected reserve says STANDBY, and CONNECTED again when the cable drops`` () =
    let sim = steady ()
    let world = sim.World
    let mark = sim.Mark
    world.CableUp <- false
    sim.Run 20.0
    world.CableUp <- true
    sim.Run 20.0
    world.CableUp <- false
    sim.Run 20.0

    Assert.Equal<string list>(
        [ "ACTION: Ethernet=Disconnected; enabled Wi-Fi hardware from PnP 22 (adapter Status was Not Present)."
          requestLine
          connectingLine
          connectedLine
          standbyLine
          connectedLine ],
        wifiLines (sim.Since mark)
    )

    assertInvariants sim
