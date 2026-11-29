/// The volatile markers (DESIGN.md, section 9.5): what happens when one cannot be written,
/// removed or read. A marker that cannot be read is not a marker that is not set.
module UplinkAutoSwitch.Core.Tests.MarkerTests

open System
open Xunit
open UplinkAutoSwitch
open UplinkAutoSwitch.Testing
open UplinkAutoSwitch.Core.Tests.Support

let private registryDown: Fault = FailWith "simulated registry failure 0x80070005"

let private modeOf (sim: Sim) : string = (statusOf (sim.AsUser(90, Status))).Mode

/// Marker writes and removals among the events, as "SetMarker:Name" and "RemoveMarker:Name".
let private markerWrites (events: TraceEvent seq) : string list =
    events
    |> Seq.choose (fun event ->
        match event.Body with
        | Port call when call.Kind = MarkerWrite && call.Succeeded -> Some(sprintf "%s:%s" call.Name (List.head call.Args))
        | _ -> None)
    |> List.ofSeq

let private assertWarned (response: Response) : unit =
    assertOk response
    Assert.NotEmpty(response.Warnings)

    for warning in response.Warnings do
        Assert.False(String.IsNullOrWhiteSpace warning)

// ---- markers that cannot be written ------------------------------------------------------------------

[<Fact>]
let ``ics-off whose marker cannot be written: ok with a warning, in force all the same, and written by a later tick`` () =
    let sim = steady ()
    let world = sim.World
    world.SetFault(PortNames.SetMarker, registryDown, WhileSet)
    let mark = sim.Mark
    let off = sim.AsAdmin(1, IcsOff)

    assertWarned off
    Assert.Equal<string list>([ power; usb ], off.Changed)
    Assert.Equal("manual-off", (statusOf off).Mode)
    Assert.False(world.HasMarker MarkerNames.ManualOff)
    assertRoles icsOff sim

    // The manual off holds in memory; the write is tried again at every tick.
    sim.Run 60.0
    Assert.Empty(enabledSources (sim.Since mark))
    Assert.False(world.HasMarker MarkerNames.ManualOff)
    Assert.True(countOf PortNames.SetMarker (sim.Since mark) >= 30, "the write was not retried at every tick")

    world.ClearFault PortNames.SetMarker
    sim.Run 2.0
    Assert.True(world.HasMarker MarkerNames.ManualOff)

    // From now on it survives a restart of the service.
    sim.RestartService()
    Assert.Equal("manual-off", modeOf sim)
    sim.Run 300.0
    Assert.Empty(enabledSources (sim.Since mark))
    assertInvariants sim

[<Fact>]
let ``until the marker is written a restart of the service loses the setting`` () =
    let sim = steady ()
    let world = sim.World
    world.SetFault(PortNames.SetMarker, registryDown, WhileSet)
    assertWarned (sim.AsAdmin(1, IcsOff))
    sim.Run 20.0

    sim.RestartService()
    let mark = sim.Mark
    Assert.Equal("auto", modeOf sim)
    sim.Run 30.0
    Assert.Equal(1, (enabledSources (sim.Since mark)).Length)
    assertInvariants sim

[<Fact>]
let ``a marker that keeps failing does not fill the log`` () =
    let sim = steady ()
    let world = sim.World
    world.SetFault(PortNames.SetMarker, registryDown, WhileSet)
    assertWarned (sim.AsAdmin(1, IcsOff))
    let mark = sim.Mark
    sim.Run 600.0
    Assert.Equal(300, countOf PortNames.SetMarker (sim.Since mark))

    // 300 failed writes in ten minutes; the log says so about once a minute.
    let about =
        logOf (sim.Since mark)
        |> List.filter (fun line -> line.Contains(MarkerNames.ManualOff, StringComparison.Ordinal))

    Assert.True(about.Length >= 1 && about.Length <= 12, sprintf "%d log lines about the marker in 600 s" about.Length)
    assertInvariants sim

[<Fact>]
let ``an ics-auto after an ics-off that was not saved cancels the write that was owed`` () =
    let sim = steady ()
    let world = sim.World
    world.SetFault(PortNames.SetMarker, registryDown, WhileSet)
    assertWarned (sim.AsAdmin(1, IcsOff))
    sim.Run 10.0

    let auto = sim.AsAdmin(1, IcsAuto)
    assertOk auto
    Assert.Equal("auto", (statusOf auto).Mode)

    // The registry works again: ManualOff must not appear, now or later.
    world.ClearFault PortNames.SetMarker
    let mark = sim.Mark
    sim.Run 120.0
    Assert.False(world.HasMarker MarkerNames.ManualOff)
    Assert.DoesNotContain("SetMarker:ManualOff", markerWrites (sim.Since mark))
    assertRoles onCable sim

    sim.RestartService()
    Assert.Equal("auto", modeOf sim)
    assertInvariants sim

[<Fact>]
let ``pause whose marker cannot be written: ok with a warning, paused all the same, and written by a tick although paused`` () =
    let sim = steady ()
    let world = sim.World
    world.SetFault(PortNames.SetMarker, registryDown, WhileSet)
    let pause = sim.AsAdmin(1, Pause)
    assertWarned pause
    Assert.Equal("paused", (statusOf pause).Mode)

    let mark = sim.Mark
    world.CableUp <- false
    sim.Run 20.0
    Assert.Empty(actions (sim.Since mark))
    Assert.False(world.HasMarker MarkerNames.Paused)

    world.ClearFault PortNames.SetMarker
    sim.Run 2.0
    Assert.True(world.HasMarker MarkerNames.Paused)
    Assert.Empty(actions (sim.Since mark))
    sim.RestartService()
    Assert.Equal("paused", modeOf sim)
    assertInvariants sim

// ---- markers that cannot be removed ------------------------------------------------------------------

[<Fact>]
let ``resume, ics-auto and a cancel with confirmed whose marker cannot be removed: ok with a warning, in force, removed by a later tick`` () =
    let sim = steady ()
    let world = sim.World
    assertOk (sim.AsAdmin(1, IcsOff))
    assertOk (sim.AsAdmin(1, Pause))
    assertOk (sim.AsUser(7, ShutdownPrepare))
    assertOk (sim.AsUser(7, ShutdownConfirm))
    sim.CloseSession 7
    Assert.True(world.HasMarker MarkerNames.ManualOff && world.HasMarker MarkerNames.Paused)
    Assert.True(world.HasMarker MarkerNames.ShutdownConfirmedAt)

    world.SetFault(PortNames.RemoveMarker, registryDown, WhileSet)
    let resume = sim.AsAdmin(1, Resume)
    assertWarned resume
    Assert.Equal("manual-off", (statusOf resume).Mode)

    let auto = sim.AsAdmin(1, IcsAuto)
    assertWarned auto
    Assert.Equal("auto", (statusOf auto).Mode)

    let cancel = sim.AsUser(20, ShutdownCancel true)
    assertWarned cancel
    Assert.False((statusOf cancel).HoldActive)

    // All three settings are in force although the three markers are still there.
    Assert.Equal(3, world.Markers |> Map.filter (fun name _ -> name <> MarkerNames.BootHandled) |> Map.count)
    let mark = sim.Mark
    sim.Run 30.0
    Assert.Equal(1, (enabledSources (sim.Since mark)).Length)
    assertRoles onCable sim

    world.ClearFault PortNames.RemoveMarker
    sim.Run 2.0
    Assert.Equal<string list>([ MarkerNames.BootHandled ], world.Markers |> Map.toList |> List.map fst)

    sim.RestartService()
    Assert.Equal("auto", modeOf sim)
    Assert.False((statusOf (sim.AsUser(1, Status))).HoldActive)
    assertInvariants sim

[<Fact>]
let ``until the marker is removed a restart of the service brings the old setting back`` () =
    let sim = steady ()
    let world = sim.World
    assertOk (sim.AsAdmin(1, Pause))
    world.SetFault(PortNames.RemoveMarker, registryDown, WhileSet)
    assertWarned (sim.AsAdmin(1, Resume))
    Assert.Equal("auto", modeOf sim)
    sim.RestartService()
    Assert.Equal("paused", modeOf sim)
    assertInvariants sim

[<Fact>]
let ``a confirmed hold that expires while its marker cannot be removed still expires, and the marker goes when it can`` () =
    let sim = steady ()
    let world = sim.World
    assertOk (sim.AsUser(7, ShutdownPrepare))
    assertOk (sim.AsUser(7, ShutdownConfirm))
    sim.CloseSession 7
    world.SetFault(PortNames.RemoveMarker, registryDown, WhileSet)
    let mark = sim.Mark
    sim.Run(settings.ConfirmedHoldSeconds + 30.0)
    Assert.Equal(1, (enabledSources (sim.Since mark)).Length)
    Assert.True(world.HasMarker MarkerNames.ShutdownConfirmedAt)
    world.ClearFault PortNames.RemoveMarker
    sim.Run 2.0
    Assert.False(world.HasMarker MarkerNames.ShutdownConfirmedAt)
    assertInvariants sim

// ---- markers that cannot be read at the start ----------------------------------------------------------

/// A PC with the cable away and the Wi-Fi device off: an engine that acts enables the Wi-Fi at
/// its first tick. The markers cannot be read.
let private unreadable (prepare: FakeWorld -> unit) : Sim =
    let world = lateWorld ()
    world.CableUp <- false
    prepare world
    world.SetFault(PortNames.GetMarker, registryDown, WhileSet)
    start world

[<Fact>]
let ``markers unreadable at the start: mode starting, no action from the ticks, ics-on refused, other requests served`` () =
    let sim = unreadable ignore
    let world = sim.World
    Assert.Equal("starting", modeOf sim)
    sim.Run 40.0
    Assert.Empty(actions world.Trace)
    Assert.Equal(Disabled, world.WifiDevice)
    Assert.Equal("starting", modeOf sim)

    // It is not known whether a shutdown was confirmed: nothing may enable ICS.
    assertCode ResponseCode.HoldActive (sim.AsAdmin(1, IcsOn))
    Assert.Empty(enabledSources world.Trace)

    // The markers are read again at every tick and at every request.
    Assert.True(countOf PortNames.GetMarker world.Trace >= 60)

    // The shutdown script still works.
    world.SetIcs([ usb ], [ power ])
    let prepare = sim.AsUser(7, ShutdownPrepare)
    assertOk prepare
    Assert.Equal<string list>([ power; usb ], prepare.Changed)
    assertRoles icsOff sim
    assertInvariants sim

[<Fact>]
let ``a confirmed shutdown whose marker cannot be read at the start is not lost: when the read works the hold is there`` () =
    let sim = unreadable (fun world -> world.PutMarker(MarkerNames.ShutdownConfirmedAt, "4990"))
    let world = sim.World
    wifiOnHome world
    sim.Run 20.0
    Assert.Empty(actions world.Trace)

    world.ClearFault PortNames.GetMarker
    sim.Run 2.0
    let status = statusOf (sim.AsUser(1, Status))
    Assert.Equal("auto", status.Mode)
    Assert.True(status.HoldActive)
    Assert.Equal(Some 32.0, status.ConfirmedSecondsAgo)
    assertCode ResponseCode.HoldActive (sim.AsAdmin(1, IcsOn))

    // The engine acts again, but nothing enables ICS until the hold is over.
    world.CableUp <- true
    sim.Run(4990.0 + settings.ConfirmedHoldSeconds - 2.0 - world.Now)
    Assert.Empty(enabledSources world.Trace)
    sim.Run 30.0
    Assert.Equal(1, (enabledSources world.Trace).Length)
    assertInvariants sim

[<Fact>]
let ``one failed read at the start does not drop the hold either`` () =
    let world = lateWorld ()
    world.PutMarker(MarkerNames.ShutdownConfirmedAt, "4990")
    world.SetFaultFor(PortNames.GetMarker, MarkerNames.ShutdownConfirmedAt, registryDown, ForCalls 1)
    let sim = start world
    Assert.Equal("starting", (sim.Engine.Snapshot()).Mode)
    // Every request reads the missing markers again: this one finds it.
    Assert.Equal("auto", modeOf sim)
    Assert.True((statusOf (sim.AsUser(1, Status))).HoldActive)
    sim.Run 600.0
    Assert.Empty(enabledSources world.Trace)
    assertInvariants sim

[<Fact>]
let ``manual off and pause whose markers cannot be read at the start come back when the read works`` () =
    let manual = unreadable (fun world -> world.PutMarker(MarkerNames.ManualOff, "1"))
    manual.World.CableUp <- true
    manual.Run 20.0
    Assert.Empty(actions manual.World.Trace)
    manual.World.ClearFault PortNames.GetMarker
    manual.Run 300.0
    Assert.Equal("manual-off", modeOf manual)
    Assert.Empty(enabledSources manual.World.Trace)
    assertInvariants manual

    let paused = unreadable (fun world -> world.PutMarker(MarkerNames.Paused, "1"))
    paused.Run 20.0
    paused.World.ClearFault PortNames.GetMarker
    paused.Run 300.0
    Assert.Equal("paused", modeOf paused)
    Assert.Empty(actions paused.World.Trace)
    assertInvariants paused

[<Fact>]
let ``markers still unreadable after MarkerRetrySeconds count as not set: an ERROR line for each, and the engine starts acting`` () =
    let sim =
        unreadable (fun world ->
            world.PutMarker(MarkerNames.ManualOff, "1")
            world.PutMarker(MarkerNames.Paused, "1"))

    let world = sim.World
    sim.Run(settings.MarkerRetrySeconds - 2.0)
    Assert.Empty(actions world.Trace)
    Assert.Equal("starting", modeOf sim)

    let mark = sim.Mark
    sim.Run 4.0
    Assert.Equal<float list>([ 5000.0 + settings.MarkerRetrySeconds ], timesOf PortNames.EnableWifiDevice world.Trace)
    Assert.Equal("auto", modeOf sim)

    let errors = linesStarting "ERROR:" (sim.Since mark)

    for name in [ MarkerNames.ManualOff; MarkerNames.Paused; MarkerNames.ShutdownConfirmedAt ] do
        Assert.True(
            errors |> List.exists (fun line -> line.Contains(name, StringComparison.Ordinal)),
            sprintf "no ERROR line names %s: %A" name errors
        )

    // No further reads once the engine gave up.
    let reads = countOf PortNames.GetMarker world.Trace
    sim.Run 60.0
    Assert.Equal(reads, countOf PortNames.GetMarker world.Trace)
    assertInvariants sim

[<Fact>]
let ``a request that decides a setting settles its unreadable marker`` () =
    let sim = unreadable ignore
    let world = sim.World
    sim.Run 4.0
    Assert.Equal("starting", modeOf sim)

    // ManualOff: decided by ics-auto. Paused: by resume. The confirmation: by a confirm.
    assertOk (sim.AsAdmin(1, IcsAuto))
    Assert.Equal("starting", modeOf sim)
    assertOk (sim.AsAdmin(1, Resume))
    Assert.Equal("starting", modeOf sim)
    assertOk (sim.AsUser(7, ShutdownPrepare))
    assertOk (sim.AsUser(7, ShutdownConfirm))
    sim.CloseSession 7
    Assert.Equal("auto", modeOf sim)

    // Long before MarkerRetrySeconds the engine acts again; the confirmed hold is in force.
    sim.Run 4.0
    Assert.Equal<float list>([ 5004.0 ], timesOf PortNames.EnableWifiDevice world.Trace)
    Assert.True((statusOf (sim.AsUser(1, Status))).HoldActive)
    assertInvariants sim

[<Fact>]
let ``ics-off and pause settle their unreadable markers as set`` () =
    let sim = unreadable ignore
    let world = sim.World
    sim.Run 4.0
    assertOk (sim.AsAdmin(1, IcsOff))
    assertOk (sim.AsAdmin(1, Pause))
    assertOk (sim.AsUser(7, ShutdownPrepare))
    assertOk (sim.AsUser(7, ShutdownConfirm))
    Assert.Equal("paused", modeOf sim)
    assertOk (sim.AsAdmin(1, Resume))
    Assert.Equal("manual-off", modeOf sim)
    Assert.True(world.HasMarker MarkerNames.ManualOff)
    assertInvariants sim

[<Fact>]
let ``a cancel with confirmed settles an unreadable confirmation marker: no hold, and it does not come back when the read works`` () =
    // A shutdown was confirmed a moment before the service restarted; its marker cannot be read.
    // The user runs 'shutdown cancel': that request decides the value (section 9.5).
    let sim = unreadable (fun world -> world.PutMarker(MarkerNames.ShutdownConfirmedAt, "4990"))
    let world = sim.World
    world.CableUp <- true
    sim.Run 4.0
    assertOk (sim.AsAdmin(1, IcsAuto))
    assertOk (sim.AsAdmin(1, Resume))
    let cancel = sim.AsUser(20, ShutdownCancel true)
    assertOk cancel

    // Nothing is undecided any more.
    Assert.Equal("auto", modeOf sim)
    Assert.False((statusOf (sim.AsUser(1, Status))).HoldActive)

    world.ClearFault PortNames.GetMarker
    sim.Run 30.0
    Assert.False((statusOf (sim.AsUser(1, Status))).HoldActive, "the withdrawn confirmation came back when the marker became readable")
    Assert.Equal(1, (enabledSources world.Trace).Length)
    Assert.False(world.HasMarker MarkerNames.ShutdownConfirmedAt, "the marker of the withdrawn confirmation is still there")
    assertInvariants sim

[<Fact>]
let ``BootHandled and BootPending that cannot be read count as not set at once: the engine is not held back`` () =
    let world = lateWorld ()
    world.CableUp <- false
    world.SetFaultFor(PortNames.GetMarker, MarkerNames.BootHandled, registryDown, WhileSet)
    world.SetFaultFor(PortNames.GetMarker, MarkerNames.BootPending, registryDown, WhileSet)
    let sim = start world
    Assert.Equal("auto", modeOf sim)
    sim.Run 4.0
    Assert.Equal<float list>([ 5000.0 ], timesOf PortNames.EnableWifiDevice world.Trace)
    assertInvariants sim

[<Fact>]
let ``an unreadable BootHandled early in the boot means the repair is open again`` () =
    let world = bootWorld ()
    world.SetIcs([ usb ], [ power ])
    let sim = start world
    sim.Run 80.0
    Assert.Equal(1, countOf PortNames.DisableIcsRaw world.Trace)
    assertRoles onCable sim

    world.SetFaultFor(PortNames.GetMarker, MarkerNames.BootHandled, registryDown, WhileSet)
    sim.RestartService()
    sim.Run 80.0
    // Not readable counts as not set: ICS is on, so the new engine repairs once more.
    Assert.Equal(2, countOf PortNames.DisableIcsRaw world.Trace)
    assertRoles onCable sim
    assertInvariants sim
