/// The shutdown protocol (DESIGN.md, section 8) and P1: after the confirmation ICS
/// stays off until Windows shuts down (invariants I2, I3, I4).
module UplinkAutoSwitch.Core.Tests.ShutdownTests

open System
open System.Globalization
open Xunit
open UplinkAutoSwitch
open UplinkAutoSwitch.Testing
open UplinkAutoSwitch.Core.Tests.Support

let private confirmedMarker (world: FakeWorld) : float option =
    world.Markers
    |> Map.tryFind MarkerNames.ShutdownConfirmedAt
    |> Option.map (fun text -> Double.Parse(text, CultureInfo.InvariantCulture))

/// Prepare and confirm on one connection, then close it, as the shutdown script does at Enter.
let private confirmAndClose (sim: Sim) (session: int) : unit =
    assertOk (sim.AsUser(session, ShutdownPrepare))
    assertOk (sim.AsUser(session, ShutdownConfirm))
    sim.CloseSession session

/// The operations a request made, in order.
let private requestOperations (sim: Sim) (mark: int) : string list = operations (sim.Since mark)

// ---- prepare, hold, confirm --------------------------------------------------------------------------

[<Fact>]
let ``prepare with ICS on: switched off and verified, the answer names what was switched off, and nothing enables while the connection is open, for two hours`` () =
    let sim = steady ()
    let world = sim.World
    let mark = sim.Mark
    let prepare = sim.AsUser(7, ShutdownPrepare)

    assertOk prepare
    Assert.Equal<string list>([ power; usb ], prepare.Changed)
    Assert.Equal(Some(offListing [ usb; power ]), prepare.Ics)
    Assert.Empty(prepare.Warnings)
    assertRoles icsOff sim

    // Read, switch off, read again; the restart of the private adapter comes after the proof.
    Assert.Equal<string list>(
        [ PortNames.ReadIcs; PortNames.DisableIcsRaw; PortNames.ReadIcs; PortNames.RestartAdapter ],
        requestOperations sim mark
    )

    let status = statusOf prepare
    Assert.True(status.HoldActive)
    Assert.Equal(1, status.HoldSessions)
    Assert.Equal(None, status.ConfirmedSecondsAgo)

    // No deadline while the connection is open.
    sim.Run 7200.0
    Assert.Empty(actions (sim.Since mark) |> List.filter (fun text -> text.StartsWith "EnableIcsRaw"))
    Assert.Empty(enabledSources (sim.Since mark))
    assertRoles icsOff sim
    Assert.True((statusOf (sim.AsUser(7, Status))).HoldActive)
    assertInvariants sim

[<Fact>]
let ``confirm: ok after a fresh read, the marker holds the uptime, and nothing enables for ConfirmedHoldSeconds; then automation resumes`` () =
    let sim = steady ()
    let world = sim.World
    assertOk (sim.AsUser(7, ShutdownPrepare))
    sim.Run 20.0

    let mark = sim.Mark
    let confirmedAt = world.Now
    let confirm = sim.AsUser(7, ShutdownConfirm)
    assertOk confirm
    Assert.Empty(confirm.Changed)
    Assert.Equal(Some(offListing [ usb; power ]), confirm.Ics)
    Assert.Equal<string list>([ PortNames.ReadIcs ], requestOperations sim mark)
    Assert.Equal(Some confirmedAt, confirmedMarker world)
    Assert.Equal(Some 0.0, (statusOf confirm).ConfirmedSecondsAgo)

    // The script closes right after the answer: the hold no longer depends on the connection.
    sim.CloseSession 7
    let status = statusOf (sim.AsUser(8, Status))
    Assert.True(status.HoldActive)
    Assert.Equal(0, status.HoldSessions)

    sim.Run(settings.ConfirmedHoldSeconds - 2.0)
    Assert.Empty(enabledSources (sim.Since mark))
    assertRoles icsOff sim

    // Windows did not shut down: the first tick after ConfirmedHoldSeconds resumes.
    sim.Run 4.0
    Assert.Equal<float list>([ confirmedAt + settings.ConfirmedHoldSeconds ], timesOf PortNames.EnableIcsRaw (sim.Since mark))
    assertRoles onCable sim
    Assert.Equal(None, confirmedMarker world)
    Assert.False((statusOf (sim.AsUser(8, Status))).HoldActive)
    assertInvariants sim

[<Fact>]
let ``prepare with ICS already off: ok, nothing switched off, nothing restarted`` () =
    let world = lateWorld ()
    world.PrivateLink <- false
    let sim = start world
    sim.Run 20.0
    let mark = sim.Mark
    let prepare = sim.AsUser(7, ShutdownPrepare)
    assertOk prepare
    Assert.Empty(prepare.Changed)
    Assert.Equal(Some(offListing [ usb; power ]), prepare.Ics)
    Assert.Equal<string list>([ PortNames.ReadIcs ], requestOperations sim mark)
    assertOk (sim.AsUser(7, ShutdownConfirm))
    assertInvariants sim

[<Fact>]
let ``prepare in the instant in which an activation is due: the activation does not happen`` () =
    // The tick at 5010 would enable ICS on the cable. The prepare gets there first.
    let sim = start (lateWorld ())
    sim.Run 10.0
    Assert.Equal(5010.0, sim.World.Now)
    assertOk (sim.AsUser(7, ShutdownPrepare))
    sim.Run 600.0
    Assert.Empty(enabledSources sim.World.Trace)
    assertRoles icsOff sim

    // Without the prepare it does happen, at that very tick.
    let other = start (lateWorld ())
    other.Run 12.0
    Assert.Equal<float list>([ 5010.0 ], timesOf PortNames.EnableIcsRaw other.World.Trace)
    assertInvariants sim

[<Fact>]
let ``prepare when ICS cannot be read: ics-unknown, and the client must not go on`` () =
    let sim = steady ()
    let world = sim.World
    world.SetFault(PortNames.ReadIcs, FailWith "simulated COM failure", WhileSet)
    let mark = sim.Mark
    let prepare = sim.AsUser(7, ShutdownPrepare)

    assertCode ResponseCode.IcsUnknown prepare
    Assert.Equal(None, prepare.Ics)
    Assert.Empty(prepare.Changed)
    // Nothing was changed on a state that could not be read.
    Assert.Equal<string list>([ PortNames.ReadIcs ], requestOperations sim mark)
    assertRoles onCable sim

    // A confirm on top of it is refused the same way.
    assertCode ResponseCode.IcsUnknown (sim.AsUser(7, ShutdownConfirm))
    Assert.Equal(None, confirmedMarker world)

    // The script cancels; the service goes back to its rules.
    assertOk (sim.AsUser(7, ShutdownCancel false))
    sim.CloseSession 7
    world.ClearFault PortNames.ReadIcs
    sim.Run 60.0
    assertRoles onCable sim
    assertInvariants sim

[<Fact>]
let ``prepare when the switch-off fails or has no effect: ics-failed, with the roles that were read`` () =
    // The switch-off reports success, the verifying read still shows ICS on.
    let sim = steady ()
    let world = sim.World
    world.DisableIcsMode <- NoEffect
    let mark = sim.Mark
    let prepare = sim.AsUser(7, ShutdownPrepare)
    assertCode ResponseCode.IcsFailed prepare
    Assert.Equal(Some(IcsState.create [ usb ] [ power ]), prepare.Ics)
    Assert.Empty(prepare.Changed)
    assertRoles onCable sim
    // A switch-off that was not verified does not restart the adapter.
    Assert.Equal<string list>([ PortNames.ReadIcs; PortNames.DisableIcsRaw; PortNames.ReadIcs ], requestOperations sim mark)
    assertCode ResponseCode.IcsFailed (sim.AsUser(7, ShutdownConfirm))
    Assert.Equal(None, confirmedMarker world)

    // The switch-off returns an error, or throws.
    for fault in [ FailWith "simulated DisableSharing failure"; ThrowWith "simulated COM exception" ] do
        let failing = steady ()
        failing.World.SetFault(PortNames.DisableIcsRaw, fault, WhileSet)
        let before = failing.Mark
        let answer = failing.AsUser(7, ShutdownPrepare)
        assertCode ResponseCode.IcsFailed answer
        Assert.Empty(answer.Changed)
        Assert.Equal(0, countOf PortNames.RestartAdapter (failing.Since before))
        assertRoles onCable failing
        assertInvariants failing

    // The verifying read fails: not known to be off, so not ok.
    let blind = steady ()

    blind.World.AddHook(fun event ->
        if Trace.isCall PortNames.DisableIcsRaw event then
            blind.World.SetFault(PortNames.ReadIcs, FailWith "simulated COM failure", ForCalls 1))

    let unverified = blind.AsUser(7, ShutdownPrepare)
    Assert.False(unverified.Ok)
    Assert.Equal(ResponseCode.IcsFailed, unverified.Code)
    assertInvariants blind
    assertInvariants sim

[<Fact>]
let ``a prepare that failed still keeps the connection in the hold until it cancels or closes`` () =
    let sim = start (lateWorld ())
    let world = sim.World
    sim.Run 4.0
    world.SetFault(PortNames.ReadIcs, FailWith "simulated COM failure", ForCalls 1)
    assertCode ResponseCode.IcsUnknown (sim.AsUser(7, ShutdownPrepare))

    // The activation that was due at 5010 does not happen while the connection is open.
    sim.Run 120.0
    Assert.Empty(enabledSources world.Trace)
    sim.CloseSession 7
    sim.Run 20.0
    Assert.Equal(1, (enabledSources world.Trace).Length)
    assertInvariants sim

[<Fact>]
let ``confirm without prepare on the same connection: not-prepared, and nothing happens`` () =
    let sim = steady ()
    let world = sim.World
    let mark = sim.Mark
    assertCode ResponseCode.NotPrepared (sim.AsUser(7, ShutdownConfirm))

    // Another connection prepared: that does not make this one prepared.
    assertOk (sim.AsUser(8, ShutdownPrepare))
    assertCode ResponseCode.NotPrepared (sim.AsUser(7, ShutdownConfirm))
    Assert.Equal(None, confirmedMarker world)

    // After its own cancel a connection is not prepared any more.
    assertOk (sim.AsUser(8, ShutdownCancel false))
    assertCode ResponseCode.NotPrepared (sim.AsUser(8, ShutdownConfirm))
    Assert.Equal(None, confirmedMarker world)
    Assert.Equal(0, countOf PortNames.SetMarker (sim.Since mark))
    assertInvariants sim

[<Fact>]
let ``confirm when the marker cannot be written: not ok, no confirmation, and it is not written later either`` () =
    let sim = steady ()
    let world = sim.World
    assertOk (sim.AsUser(7, ShutdownPrepare))
    sim.Run 10.0

    // Someone turned ICS on again a moment ago: the confirm switches it off, then fails on the marker.
    world.SetIcs([ usb ], [ power ])
    world.SetFault(PortNames.SetMarker, FailWith "simulated registry failure", WhileSet)
    let confirm = sim.AsUser(7, ShutdownConfirm)

    assertCode ResponseCode.Internal confirm
    // ICS is off all the same, and the answer says what was read and what was switched off.
    Assert.Equal(Some(offListing [ usb; power ]), confirm.Ics)
    Assert.Equal<string list>([ power; usb ], confirm.Changed)
    assertRoles icsOff sim
    Assert.Equal(None, (statusOf confirm).ConfirmedSecondsAgo)

    // The script cancels and closes: no confirmed hold is left behind.
    assertOk (sim.AsUser(7, ShutdownCancel false))
    sim.CloseSession 7
    world.ClearFault PortNames.SetMarker
    let mark = sim.Mark
    sim.Run 60.0
    Assert.Equal(None, confirmedMarker world)
    Assert.Equal(1, (enabledSources (sim.Since mark)).Length)
    assertRoles onCable sim
    assertInvariants sim

// ---- cancel and closed connections -------------------------------------------------------------------

[<Fact>]
let ``cancel, or a connection that closes: the hold ends and ICS comes back by the normal rules`` () =
    for ending in [ "cancel"; "close"; "cancel and close" ] do
        let sim = steady ()
        assertOk (sim.AsUser(7, ShutdownPrepare))
        sim.Run 300.0
        let mark = sim.Mark
        let ended = sim.World.Now

        if ending <> "close" then
            assertOk (sim.AsUser(7, ShutdownCancel false))

        if ending <> "cancel" then
            sim.CloseSession 7

        sim.Run 20.0
        // Everything the rules ask for has been true for long: enabled at the next tick.
        Assert.Equal<float list>([ ended ], timesOf PortNames.EnableIcsRaw (sim.Since mark))
        assertRoles onCable sim
        Assert.False((statusOf (sim.AsUser(9, Status))).HoldActive, ending)
        assertInvariants sim

[<Fact>]
let ``a cancel that changes nothing answers ok, writes no log line, and says what still holds`` () =
    let sim = steady ()
    let world = sim.World

    // Nothing holds at all.
    let lines = world.LogCount
    let idle = sim.AsUser(9, ShutdownCancel false)
    assertOk idle
    Assert.Equal(lines, world.LogCount)

    // Another connection holds a shutdown.
    assertOk (sim.AsUser(7, ShutdownPrepare))
    let held = world.LogCount
    let other = sim.AsUser(9, ShutdownCancel false)
    assertOk other
    Assert.Equal(held, world.LogCount)
    Assert.True((statusOf other).HoldActive)
    Assert.Equal(1, (statusOf other).HoldSessions)
    Assert.NotEqual<string>(idle.Message, other.Message)

    // A confirmation of another connection holds.
    assertOk (sim.AsUser(7, ShutdownConfirm))
    sim.CloseSession 7
    let confirmed = world.LogCount
    let afterConfirm = sim.AsUser(9, ShutdownCancel false)
    assertOk afterConfirm
    Assert.Equal(confirmed, world.LogCount)
    Assert.True((statusOf afterConfirm).HoldActive)
    Assert.NotEqual<string>(idle.Message, afterConfirm.Message)
    Assert.NotEqual<string>(other.Message, afterConfirm.Message)

    // A thousand more change nothing and write nothing.
    for _ in 1..1000 do
        sim.AsUser(9, ShutdownCancel false) |> ignore

    Assert.Equal(confirmed, world.LogCount)
    Assert.True(world.HasMarker MarkerNames.ShutdownConfirmedAt)
    sim.Run 60.0
    assertRoles icsOff sim
    assertInvariants sim

[<Fact>]
let ``a cancel that changes nothing names a manual off and a pause too`` () =
    let sim = steady ()
    let idle = sim.AsUser(9, ShutdownCancel false)
    assertOk (sim.AsAdmin(1, IcsOff))
    let manual = sim.AsUser(9, ShutdownCancel false)
    assertOk manual
    Assert.NotEqual<string>(idle.Message, manual.Message)
    assertOk (sim.AsAdmin(1, Pause))
    let paused = sim.AsUser(9, ShutdownCancel false)
    assertOk paused
    Assert.NotEqual<string>(manual.Message, paused.Message)
    assertInvariants sim

[<Fact>]
let ``closing a connection that holds nothing changes nothing`` () =
    let sim = steady ()
    assertOk (sim.AsUser(7, ShutdownPrepare))
    let lines = sim.World.LogCount
    sim.CloseSession 99
    Assert.Equal(lines, sim.World.LogCount)
    sim.Run 60.0
    assertRoles icsOff sim
    assertInvariants sim

// ---- a long wait at the final prompt -----------------------------------------------------------------

[<Fact>]
let ``more than 30 minutes between prepare and confirm, with someone turning ICS on meanwhile: switched off again, and the confirm verifies`` () =
    let sim = steady ()
    let world = sim.World
    let mark = sim.Mark
    assertOk (sim.AsUser(7, ShutdownPrepare))
    sim.Run 1000.0

    // Someone enables ICS from ncpa.cpl: the engine switches it off at its next read.
    let first = world.Now
    world.SetIcs([ usb ], [ power ])
    sim.Run 20.0
    assertRoles icsOff sim
    let enforced = timesOf PortNames.DisableIcsRaw (Trace.since first world.Trace)
    Assert.Equal(1, enforced.Length)
    Assert.True(List.head enforced - first <= settings.IcsReadIntervalSeconds)

    sim.Run 1000.0
    Assert.True(world.Now - (first - 1000.0) > settings.ConfirmedHoldSeconds)

    // And again two seconds before Enter: the engine has not noticed yet, the confirm does.
    world.SetIcs([ usb ], [ power ])
    let beforeConfirm = sim.Mark
    let confirm = sim.AsUser(7, ShutdownConfirm)
    assertOk confirm
    Assert.Equal<string list>([ power; usb ], confirm.Changed)
    Assert.Equal<string list>(
        [ PortNames.ReadIcs; PortNames.DisableIcsRaw; PortNames.ReadIcs; PortNames.RestartAdapter ],
        requestOperations sim beforeConfirm
    )
    assertRoles icsOff sim
    sim.CloseSession 7

    // And once more after the confirmation.
    sim.Run 100.0
    let later = world.Now
    world.SetIcs([ usb ], [ power ])
    sim.Run 20.0
    assertRoles icsOff sim
    Assert.Equal(1, (timesOf PortNames.DisableIcsRaw (Trace.since later world.Trace)).Length)

    Assert.Empty(enabledSources (sim.Since mark))
    assertInvariants sim

[<Fact>]
let ``someone who keeps enabling ICS during the hold loses every time, and the adapter is restarted three times per window only`` () =
    let sim = steady ()
    let world = sim.World
    assertOk (sim.AsUser(7, ShutdownPrepare))
    let mark = sim.Mark

    for _ in 1..40 do
        world.SetIcs([ usb ], [ power ])
        sim.Run 30.0
        assertRoles icsOff sim

    let events = sim.Since mark
    Assert.Equal(40, countOf PortNames.DisableIcsRaw events)
    Assert.Equal(3, countOf PortNames.RestartAdapter events)
    Assert.Empty(enabledSources events)

    Assert.True(
        logged "ICS LIMIT: 'Enforce' ran 3 times in 600 s: ICS is switched off again, Ethernet_Private is not restarted." events
    )

    assertInvariants sim

// ---- two connections, and who may withdraw a confirmation ---------------------------------------------

[<Fact>]
let ``two shutdown scripts at once: the cancel of one does not touch the hold of the other`` () =
    let sim = steady ()
    let world = sim.World
    let mark = sim.Mark
    assertOk (sim.AsUser(7, ShutdownPrepare))
    assertOk (sim.AsUser(8, ShutdownPrepare))
    Assert.Equal(2, (statusOf (sim.AsUser(8, Status))).HoldSessions)

    assertOk (sim.AsUser(7, ShutdownCancel false))
    sim.CloseSession 7
    sim.Run 600.0
    Assert.Empty(enabledSources (sim.Since mark))
    Assert.Equal(1, (statusOf (sim.AsUser(8, Status))).HoldSessions)

    let closed = world.Now
    sim.CloseSession 8
    sim.Run 20.0
    Assert.Equal<float list>([ closed ], timesOf PortNames.EnableIcsRaw (sim.Since mark))
    assertInvariants sim

[<Fact>]
let ``one connection confirms and the other closes or cancels: the confirmation stands by itself`` () =
    let sim = steady ()
    let world = sim.World
    let mark = sim.Mark
    assertOk (sim.AsUser(7, ShutdownPrepare))
    assertOk (sim.AsUser(8, ShutdownPrepare))
    assertOk (sim.AsUser(7, ShutdownConfirm))
    sim.CloseSession 7

    // The other window is closed with Esc: a plain cancel from a connection that did not confirm.
    assertOk (sim.AsUser(8, ShutdownCancel false))
    sim.CloseSession 8
    Assert.True(world.HasMarker MarkerNames.ShutdownConfirmedAt)
    sim.Run 1700.0
    Assert.Empty(enabledSources (sim.Since mark))
    assertRoles icsOff sim
    assertInvariants sim

[<Fact>]
let ``a confirm followed only by the end of the connection keeps the hold`` () =
    let sim = steady ()
    let mark = sim.Mark
    confirmAndClose sim 7
    sim.Run 1700.0
    Assert.Empty(enabledSources (sim.Since mark))
    Assert.True(sim.World.HasMarker MarkerNames.ShutdownConfirmedAt)
    assertInvariants sim

[<Fact>]
let ``cancel with confirmed clears a confirmed hold, whoever sends it`` () =
    let sim = steady ()
    let world = sim.World
    confirmAndClose sim 7
    sim.Run 100.0
    let mark = sim.Mark
    let cleared = world.Now

    // The CLI, from a connection of its own, as a plain user.
    assertOk (sim.AsUser(20, ShutdownCancel true))
    Assert.False(world.HasMarker MarkerNames.ShutdownConfirmedAt)
    Assert.False((statusOf (sim.AsUser(20, Status))).HoldActive)
    sim.CloseSession 20
    sim.Run 20.0
    Assert.Equal<float list>([ cleared ], timesOf PortNames.EnableIcsRaw (sim.Since mark))
    assertRoles onCable sim
    assertInvariants sim

[<Fact>]
let ``cancel with confirmed does not release the open hold of another connection`` () =
    let sim = steady ()
    confirmAndClose sim 7
    assertOk (sim.AsUser(8, ShutdownPrepare))
    let mark = sim.Mark
    assertOk (sim.AsUser(20, ShutdownCancel true))
    Assert.False(sim.World.HasMarker MarkerNames.ShutdownConfirmedAt)
    sim.Run 600.0
    Assert.Empty(enabledSources (sim.Since mark))
    Assert.True((statusOf (sim.AsUser(20, Status))).HoldActive)
    assertInvariants sim

[<Fact>]
let ``the plain cancel of the connection that confirmed withdraws its confirmation: a confirm that arrived late does not hold ICS for 30 minutes`` () =
    // Pre-Shutdown.ps1 gave up waiting for the answer to its confirm and cancels while it closes.
    let sim = steady ()
    let world = sim.World
    assertOk (sim.AsUser(7, ShutdownPrepare))
    assertOk (sim.AsUser(7, ShutdownConfirm))
    Assert.True(world.HasMarker MarkerNames.ShutdownConfirmedAt)

    let mark = sim.Mark
    let cancel = sim.AsUser(7, ShutdownCancel false)
    assertOk cancel
    sim.CloseSession 7
    Assert.False(world.HasMarker MarkerNames.ShutdownConfirmedAt)
    Assert.False((statusOf cancel).HoldActive)

    sim.Run 30.0
    Assert.Equal(1, (enabledSources (sim.Since mark)).Length)
    assertRoles onCable sim
    assertInvariants sim

[<Fact>]
let ``the plain cancel of another connection does not withdraw a confirmation`` () =
    let sim = steady ()
    let world = sim.World
    let mark = sim.Mark
    confirmAndClose sim 7
    let other = sim.AsUser(9, ShutdownCancel false)
    assertOk other
    Assert.True(world.HasMarker MarkerNames.ShutdownConfirmedAt)
    Assert.True((statusOf other).HoldActive)

    // Not even when that connection holds a prepare of its own.
    assertOk (sim.AsUser(10, ShutdownPrepare))
    assertOk (sim.AsUser(10, ShutdownCancel false))
    Assert.True(world.HasMarker MarkerNames.ShutdownConfirmedAt)
    sim.Run 1700.0
    Assert.Empty(enabledSources (sim.Since mark))
    assertInvariants sim

[<Fact>]
let ``with two connections that confirmed, the plain cancel of one leaves the hold`` () =
    let sim = steady ()
    let world = sim.World
    let mark = sim.Mark
    assertOk (sim.AsUser(7, ShutdownPrepare))
    assertOk (sim.AsUser(8, ShutdownPrepare))
    assertOk (sim.AsUser(7, ShutdownConfirm))
    assertOk (sim.AsUser(8, ShutdownConfirm))

    let cancel = sim.AsUser(7, ShutdownCancel false)
    assertOk cancel
    sim.CloseSession 7
    sim.CloseSession 8
    Assert.True(world.HasMarker MarkerNames.ShutdownConfirmedAt)
    Assert.True((statusOf cancel).HoldActive)
    sim.Run 1700.0
    Assert.Empty(enabledSources (sim.Since mark))
    assertRoles icsOff sim
    assertInvariants sim

// ---- restarts of the service and of Windows -----------------------------------------------------------

[<Fact>]
let ``after a confirm a restarted service starts inside the hold, until ConfirmedHoldSeconds after the original confirmation`` () =
    let sim = steady ()
    let world = sim.World
    let mark = sim.Mark
    let confirmedAt = world.Now
    confirmAndClose sim 7
    sim.Run 200.0

    sim.RestartService()
    let status = statusOf (sim.AsUser(1, Status))
    Assert.True(status.HoldActive)
    Assert.Equal(Some 200.0, status.ConfirmedSecondsAgo)
    Assert.Equal(0, status.HoldSessions)

    // A second restart, later.
    sim.Run 600.0
    sim.RestartService()
    sim.Run(confirmedAt + settings.ConfirmedHoldSeconds - 2.0 - world.Now)
    Assert.Empty(enabledSources (sim.Since mark))
    assertRoles icsOff sim

    sim.Run 30.0
    Assert.Equal(1, (enabledSources (sim.Since mark)).Length)
    Assert.True((timesOf PortNames.EnableIcsRaw (sim.Since mark) |> List.head) >= confirmedAt + settings.ConfirmedHoldSeconds)
    Assert.False(world.HasMarker MarkerNames.ShutdownConfirmedAt)
    assertRoles onCable sim
    assertInvariants sim

[<Fact>]
let ``a confirmation inherited from before a restart of the service is not cleared by a plain cancel, only by one with confirmed`` () =
    let sim = steady ()
    let world = sim.World
    let mark = sim.Mark
    confirmAndClose sim 7
    sim.RestartService()

    // The pipe server of the new process numbers its connections from 1 again.
    assertOk (sim.AsUser(7, ShutdownCancel false))
    assertOk (sim.AsUser(1, ShutdownCancel false))
    Assert.True(world.HasMarker MarkerNames.ShutdownConfirmedAt)
    sim.Run 600.0
    Assert.Empty(enabledSources (sim.Since mark))

    assertOk (sim.AsUser(1, ShutdownCancel true))
    Assert.False(world.HasMarker MarkerNames.ShutdownConfirmedAt)
    sim.Run 30.0
    Assert.Equal(1, (enabledSources (sim.Since mark)).Length)
    assertInvariants sim

[<Fact>]
let ``a restart of the service between prepare and confirm loses the hold, and a new prepare and confirm work`` () =
    let sim = steady ()
    let world = sim.World
    assertOk (sim.AsUser(7, ShutdownPrepare))
    sim.Run 100.0
    assertRoles icsOff sim

    // The connection dies with the service: the new engine knows nothing of the prepare.
    sim.RestartService()
    let mark = sim.Mark
    sim.Run 30.0
    Assert.Equal(1, (enabledSources (sim.Since mark)).Length)
    assertRoles onCable sim

    // At Enter the script reconnects: a confirm alone is refused, prepare and confirm work.
    assertCode ResponseCode.NotPrepared (sim.AsUser(1, ShutdownConfirm))
    let prepare = sim.AsUser(1, ShutdownPrepare)
    assertOk prepare
    Assert.Equal<string list>([ power; usb ], prepare.Changed)
    assertOk (sim.AsUser(1, ShutdownConfirm))
    sim.CloseSession 1
    let confirmed = sim.Mark
    sim.Run 600.0
    Assert.Empty(enabledSources (sim.Since confirmed))
    assertRoles icsOff sim
    assertInvariants sim

[<Fact>]
let ``a confirmation marker that is not a time of this boot is ignored and removed`` () =
    let cases: (string * (float -> string)) list =
        [ "garbage", (fun _ -> "yesterday")
          "empty", (fun _ -> "")
          "not a number", (fun _ -> "NaN")
          "infinite", (fun _ -> "Infinity")
          "in the future", (fun now -> (now + 500.0).ToString("R", CultureInfo.InvariantCulture))
          "expired", (fun now -> (now - settings.ConfirmedHoldSeconds - 1.0).ToString("R", CultureInfo.InvariantCulture))
          "expired just now", (fun now -> (now - settings.ConfirmedHoldSeconds).ToString("R", CultureInfo.InvariantCulture)) ]

    for name, text in cases do
        let world = lateWorld ()
        world.PutMarker(MarkerNames.ShutdownConfirmedAt, text world.Now)
        let sim = start world
        Assert.False(world.HasMarker MarkerNames.ShutdownConfirmedAt, name)
        Assert.False((statusOf (sim.AsUser(1, Status))).HoldActive, name)
        sim.Run 20.0
        Assert.Equal<float list>([ 5010.0 ], timesOf PortNames.EnableIcsRaw world.Trace)
        assertInvariants sim

[<Fact>]
let ``a confirmation marker of this boot is honoured for what is left of its time`` () =
    let world = lateWorld ()
    world.PutMarker(MarkerNames.ShutdownConfirmedAt, "4700")
    let sim = start world
    let status = statusOf (sim.AsUser(1, Status))
    Assert.True(status.HoldActive)
    Assert.Equal(Some 300.0, status.ConfirmedSecondsAgo)
    assertCode ResponseCode.HoldActive (sim.AsAdmin(1, IcsOn))

    sim.Run 1498.0
    Assert.Empty(enabledSources world.Trace)
    sim.Run 4.0
    Assert.Equal<float list>([ 6500.0 ], timesOf PortNames.EnableIcsRaw world.Trace)
    assertInvariants sim

[<Fact>]
let ``after a restart of Windows the hold is gone`` () =
    let sim = steady ()
    let world = sim.World
    confirmAndClose sim 7
    sim.Run 60.0
    assertRoles icsOff sim

    let mark = sim.Mark
    sim.Reboot 20.0
    Assert.False(world.HasMarker MarkerNames.ShutdownConfirmedAt)
    Assert.False((statusOf (sim.AsUser(1, Status))).HoldActive)
    sim.Run 20.0
    Assert.Equal<float list>([ 30.0 ], timesOf PortNames.EnableIcsRaw (sim.Since mark))
    assertRoles onCable sim
    assertInvariants sim

// ---- Windows shuts down without the shutdown script (section 9.4) ----------------------------------------------

[<Fact>]
let ``after the notice that Windows is shutting down the ticks change nothing, and requests are still served`` () =
    let sim = steady ()
    let world = sim.World
    let mark = sim.Mark
    sim.SystemShutdown()
    // By default the service does not touch ICS at shutdown.
    Assert.Empty(operations (sim.Since mark))
    assertRoles onCable sim

    world.CableUp <- false
    world.PrivateLink <- false
    sim.Run 900.0
    Assert.Empty(actions (sim.Since mark))
    Assert.Equal(Disabled, world.WifiDevice)

    assertOk (sim.AsUser(1, Status))
    let prepare = sim.AsUser(1, ShutdownPrepare)
    assertOk prepare
    assertRoles icsOff sim
    assertInvariants sim

[<Fact>]
let ``with DisableIcsOnSystemShutdown the notice switches ICS off once, and no tick enables it again`` () =
    let custom = { settings with DisableIcsOnSystemShutdown = true }
    let sim = startWith custom (lateWorldWith custom)
    sim.Run 60.0
    assertRoles onCable sim
    let mark = sim.Mark
    sim.SystemShutdown()
    Assert.Equal<string list>([ PortNames.ReadIcs; PortNames.DisableIcsRaw ], operations (sim.Since mark))
    assertRoles icsOff sim

    sim.Run 300.0
    Assert.Empty(enabledSources (sim.Since mark))
    assertRoles icsOff sim
    assertInvariants sim

[<Fact>]
let ``a stop of the service alone leaves ICS as it is`` () =
    // Nothing is called on the engine when only the service stops: the next engine finds ICS on.
    let sim = steady ()
    let mark = sim.Mark
    sim.RestartService()
    sim.Run 120.0
    Assert.Empty(actions (sim.Since mark))
    assertRoles onCable sim
    assertInvariants sim
