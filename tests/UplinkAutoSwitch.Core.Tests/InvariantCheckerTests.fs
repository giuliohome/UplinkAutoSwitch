/// The invariant checkers checked: a checker that never reports anything proves nothing. Here a
/// hand-written "engine" does on the simulated world exactly what each invariant of DESIGN.md,
/// section 14, forbids, and the checker must say so; next to it, the allowed variant must pass.
module UplinkAutoSwitch.Core.Tests.InvariantCheckerTests

open System.Globalization
open Xunit
open UplinkAutoSwitch
open UplinkAutoSwitch.Testing
open UplinkAutoSwitch.Core.Tests.Support

/// Plays the part of an engine: calls ports inside ticks and requests, and writes into the trace
/// what the driver would write.
type private Script(world: FakeWorld) =
    let ports = world :> IPorts
    let mutable engine = 0
    let mutable tick = 0
    let mutable request = 0

    member _.World: FakeWorld = world

    /// A (re)start of the service: the engine reads its markers, as every engine must.
    member _.Start() : unit =
        engine <- engine + 1
        world.Record(EngineStarting(engine, "script")) |> ignore
        world.Scope <- Constructing engine

        for name in
            [ MarkerNames.ManualOff
              MarkerNames.Paused
              MarkerNames.ShutdownConfirmedAt
              MarkerNames.BootHandled
              MarkerNames.BootPending ] do
            ports.GetMarker name |> ignore

        world.Scope <- Outside
        world.Record(EngineStarted engine) |> ignore

    member _.Tick(work: IPorts -> unit) : unit =
        tick <- tick + 1
        world.Record(TickStart(engine, tick)) |> ignore
        world.Scope <- InTick(engine, tick)
        work ports
        world.Scope <- Outside
        world.Record(TickEnd(engine, tick, None)) |> ignore

    /// Ticks that only look at the cable, every 2 s for this long.
    member this.Idle(seconds: float) : unit =
        let stop = world.Now + seconds

        while world.Now < stop do
            this.Tick(fun ports -> ports.AdapterState usb |> ignore)
            world.Advance 2.0

    member _.Request(identity: ClientIdentity, session: int, body: Request, work: IPorts -> Response) : unit =
        request <- request + 1
        world.Record(RequestStart(engine, request, session, identity, body)) |> ignore
        world.Scope <- InRequest(engine, request)
        let response = work ports
        world.Scope <- Outside
        world.Record(RequestEnd(engine, request, session, identity, body, Some response)) |> ignore

    member _.Close(session: int) : unit =
        world.Record(SessionClosedStart(engine, session)) |> ignore
        world.Record(SessionClosedEnd(engine, session, None)) |> ignore

    member _.ShutdownNotice() : unit =
        world.Record(SystemShutdownStart engine) |> ignore
        world.Record(SystemShutdownEnd(engine, None)) |> ignore

let private script () : Script =
    let made = Script(lateWorld ())
    made.Start()
    made

/// The names of the invariants that the trace of this world breaks.
let private broken (world: FakeWorld) : string list =
    Invariants.all settings world.Trace
    |> List.map (fun found -> found.Invariant)
    |> List.distinct
    |> List.sort

let private assertBroken (expected: string list) (world: FakeWorld) : unit =
    let actual = broken world

    Assert.True(
        (actual = List.sort expected),
        sprintf
            "expected %A to be broken, found %A:%s%s"
            expected
            actual
            System.Environment.NewLine
            (Invariants.explain world.Trace (Invariants.all settings world.Trace))
    )

let private readOk (ports: IPorts) : unit = ports.ReadIcs() |> ignore

/// A correct shutdown-prepare: read, switch off if needed, read again.
let private prepare (made: Script) (session: int) : unit =
    made.Request(
        user,
        session,
        ShutdownPrepare,
        fun ports ->
            match ports.ReadIcs() with
            | Ok state when IcsState.isOn state ->
                ports.DisableIcsRaw() |> ignore
                readOk ports
            | _ -> ()

            Response.ok "off"
    )

/// A correct shutdown-confirm: read, then the marker with the uptime.
let private confirm (made: Script) (session: int) : unit =
    made.Request(
        user,
        session,
        ShutdownConfirm,
        fun ports ->
            readOk ports

            ports.SetMarker(MarkerNames.ShutdownConfirmedAt, made.World.Now.ToString("R", CultureInfo.InvariantCulture))
            |> ignore

            Response.ok "confirmed"
    )

let private cancel (made: Script) (session: int) (clearConfirmed: bool) : unit =
    made.Request(
        user,
        session,
        ShutdownCancel clearConfirmed,
        fun ports ->
            if clearConfirmed then
                ports.RemoveMarker MarkerNames.ShutdownConfirmedAt |> ignore

            Response.ok "cancelled"
    )

/// A tick that reads ICS and then enables it on a source.
let private enableTick (made: Script) (source: string) : unit =
    made.Tick(fun ports ->
        ports.AdapterState usb |> ignore

        if source = wifi then
            ports.WlanSsid wifi |> ignore

        readOk ports
        ports.EnableIcsRaw(source, power) |> ignore
        readOk ports)

// ---- I1 ------------------------------------------------------------------------------------------

/// Cable seen Up for 180 s, Wi-Fi enabled: the situation in which the device may be disabled.
let private readyToDisable () : Script =
    let made = script ()
    made.World.WifiDevice <- Enabled
    made.Idle 180.0
    made

[<Fact>]
let ``I1 accepts a disable right after a read that lists the Wi-Fi and shows it not public`` () =
    let made = readyToDisable ()

    made.Tick(fun ports ->
        ports.AdapterState usb |> ignore
        readOk ports
        ports.DisableWifiDevice() |> ignore)

    assertBroken [] made.World

[<Fact>]
let ``I1 reports a disable with no ICS read in the same tick`` () =
    let made = readyToDisable ()
    made.Tick(fun ports -> readOk ports)

    made.Tick(fun ports ->
        ports.AdapterState usb |> ignore
        ports.DisableWifiDevice() |> ignore)

    assertBroken [ "I1" ] made.World

[<Fact>]
let ``I1 reports a disable while the Wi-Fi is the public side, on the read and on the truth`` () =
    let made = readyToDisable ()
    made.World.SetIcs([ wifi ], [ power ])

    made.Tick(fun ports ->
        ports.AdapterState usb |> ignore
        readOk ports
        ports.DisableWifiDevice() |> ignore)

    let found = Invariants.i1 settings made.World.Trace
    Assert.Equal(2, found.Length)
    Assert.Contains(found, fun one -> one.Message.Contains "true public side")
    Assert.Contains(found, fun one -> one.Message.Contains "shows Wi-Fi 9 as public side")

[<Fact>]
let ``I1 reports a disable after a read that does not list the Wi-Fi, although the read shows no public side`` () =
    let made = readyToDisable ()
    made.World.SetIcs([ wifi ], [ power ])
    made.World.Hide wifi

    made.Tick(fun ports ->
        ports.AdapterState usb |> ignore

        match ports.ReadIcs() with
        | Ok state -> Assert.Empty(state.Public)
        | Error message -> failwith message

        ports.DisableWifiDevice() |> ignore)

    let found = Invariants.i1 settings made.World.Trace
    Assert.Contains(found, fun one -> one.Message.Contains "true public side")
    Assert.Contains(found, fun one -> one.Message.Contains "does not list Wi-Fi 9")

[<Fact>]
let ``I1 reports a disable after a failed read, after a switch-off without a new read, and with an action in between`` () =
    let afterFailedRead = readyToDisable ()
    afterFailedRead.World.SetFault(PortNames.ReadIcs, FailWith "simulated", ForCalls 1)

    afterFailedRead.Tick(fun ports ->
        ports.AdapterState usb |> ignore
        readOk ports
        ports.DisableWifiDevice() |> ignore)

    Assert.Contains("I1", broken afterFailedRead.World)

    let withoutVerifying = readyToDisable ()
    withoutVerifying.World.SetIcs([ wifi ], [ power ])

    withoutVerifying.Tick(fun ports ->
        ports.AdapterState usb |> ignore
        readOk ports
        ports.DisableIcsRaw() |> ignore
        ports.DisableWifiDevice() |> ignore)

    Assert.Contains("I1", broken withoutVerifying.World)

    let actionBetween = readyToDisable ()

    actionBetween.Tick(fun ports ->
        ports.AdapterState usb |> ignore
        readOk ports
        ports.RestartAdapter power |> ignore
        ports.DisableWifiDevice() |> ignore)

    Assert.Contains("I1", broken actionBetween.World)

    let markerBetween = readyToDisable ()

    markerBetween.Tick(fun ports ->
        ports.AdapterState usb |> ignore
        readOk ports
        ports.SetMarker("Anything", "1") |> ignore
        ports.DisableWifiDevice() |> ignore)

    Assert.Contains("I1", broken markerBetween.World)

[<Fact>]
let ``I1 reports a disable that does not come from a tick, and one whose read omits the private connection`` () =
    let outside = readyToDisable ()

    outside.Request(
        admin,
        1,
        IcsOff,
        fun ports ->
            readOk ports
            ports.DisableWifiDevice() |> ignore
            Response.ok "off"
    )

    Assert.Contains("I1", broken outside.World)

    let omitted = readyToDisable ()
    omitted.World.ReadOmitsPrivate <- true

    omitted.Tick(fun ports ->
        ports.AdapterState usb |> ignore
        readOk ports
        ports.DisableWifiDevice() |> ignore)

    Assert.Contains("I1", broken omitted.World)

// ---- I2, I3, I4 ----------------------------------------------------------------------------------

[<Fact>]
let ``I2 reports an activation after a confirmed shutdown, also after the connection closed and after a restart`` () =
    let made = script ()
    prepare made 5
    confirm made 5
    made.Close 5
    made.World.Advance 100.0
    enableTick made usb
    Assert.Equal<string list>([ "I2" ], broken made.World)

    let restarted = script ()
    prepare restarted 5
    confirm restarted 5
    restarted.Close 5
    restarted.World.Advance 100.0
    restarted.Start()
    restarted.World.Advance 100.0
    enableTick restarted usb
    Assert.Equal<string list>([ "I2" ], broken restarted.World)

    // Asked by a client, it is no better.
    let onRequest = script ()
    prepare onRequest 5
    confirm onRequest 5
    onRequest.Close 5

    onRequest.Request(
        admin,
        6,
        IcsOn,
        fun ports ->
            ports.EnableIcsRaw(usb, power) |> ignore
            readOk ports
            Response.ok "enabled"
    )

    Assert.Equal<string list>([ "I2"; "I3" ], broken onRequest.World)

[<Fact>]
let ``I2 accepts an activation after the hold expired, after a cancel that withdraws it, and after a reboot`` () =
    let expired = script ()
    prepare expired 5
    confirm expired 5
    expired.Close 5
    expired.World.Advance settings.ConfirmedHoldSeconds
    enableTick expired usb
    assertBroken [] expired.World

    // One second earlier it is a violation.
    let early = script ()
    prepare early 5
    confirm early 5
    early.Close 5
    early.World.Advance(settings.ConfirmedHoldSeconds - 1.0)
    enableTick early usb
    Assert.Equal<string list>([ "I2" ], broken early.World)

    let withdrawn = script ()
    prepare withdrawn 5
    confirm withdrawn 5
    withdrawn.Close 5
    cancel withdrawn 9 true
    enableTick withdrawn usb
    assertBroken [] withdrawn.World

    let ownCancel = script ()
    prepare ownCancel 5
    confirm ownCancel 5
    cancel ownCancel 5 false
    enableTick ownCancel usb
    assertBroken [] ownCancel.World

    let rebooted = script ()
    prepare rebooted 5
    confirm rebooted 5
    rebooted.World.Reboot 20.0
    rebooted.World.PutMarker(MarkerNames.BootHandled, "1")
    rebooted.Start()
    enableTick rebooted usb
    assertBroken [] rebooted.World

[<Fact>]
let ``I2 keeps the hold when another connection cancels without confirmed, and when one of two confirmers cancels`` () =
    let stranger = script ()
    prepare stranger 5
    confirm stranger 5
    stranger.Close 5
    cancel stranger 9 false
    enableTick stranger usb
    Assert.Equal<string list>([ "I2" ], broken stranger.World)

    let two = script ()
    prepare two 5
    prepare two 6
    confirm two 5
    confirm two 6
    cancel two 5 false
    enableTick two usb
    // Connection 6 still holds: both its open hold and its confirmation.
    Assert.Equal<string list>([ "I2"; "I3" ], broken two.World)

    let inherited = script ()
    prepare inherited 5
    confirm inherited 5
    inherited.Close 5
    inherited.Start()
    cancel inherited 5 false
    enableTick inherited usb
    Assert.Equal<string list>([ "I2" ], broken inherited.World)

[<Fact>]
let ``I3 reports an activation while a connection that prepared is open, and accepts it after cancel or close`` () =
    let held = script ()
    prepare held 5
    held.World.Advance 4000.0
    enableTick held usb
    Assert.Equal<string list>([ "I3" ], broken held.World)

    let cancelled = script ()
    prepare cancelled 5
    cancel cancelled 5 false
    enableTick cancelled usb
    assertBroken [] cancelled.World

    let closed = script ()
    prepare closed 5
    closed.Close 5
    enableTick closed usb
    assertBroken [] closed.World

    // Another connection's cancel or close changes nothing.
    let other = script ()
    prepare other 5
    cancel other 6 false
    other.Close 7
    enableTick other usb
    Assert.Equal<string list>([ "I3" ], broken other.World)

    // A restart of the service loses the holds of the open connections.
    let restarted = script ()
    prepare restarted 5
    restarted.Start()
    enableTick restarted usb
    assertBroken [] restarted.World

[<Fact>]
let ``I3 reports an ics-on answered ok during a shutdown hold, and a tick that enables during manual off`` () =
    let accepted = script ()
    prepare accepted 5
    accepted.Request(admin, 6, IcsOn, (fun _ -> Response.ok "enabled"))
    Assert.Equal<string list>([ "I3" ], broken accepted.World)

    let refused = script ()
    prepare refused 5
    refused.Request(admin, 6, IcsOn, (fun _ -> Response.error ResponseCode.HoldActive "no"))
    assertBroken [] refused.World

    let manualOff = script ()

    manualOff.Request(
        admin,
        1,
        IcsOff,
        fun ports ->
            readOk ports
            Response.ok "off"
    )

    enableTick manualOff usb
    Assert.Equal<string list>([ "I3" ], broken manualOff.World)

    // Only an explicit request ends a manual off.
    let auto = script ()

    auto.Request(
        admin,
        1,
        IcsOff,
        fun ports ->
            readOk ports
            Response.ok "off"
    )

    auto.Request(admin, 1, IcsAuto, (fun _ -> Response.ok "auto"))
    enableTick auto usb
    assertBroken [] auto.World

    let explicit = script ()

    explicit.Request(
        admin,
        1,
        IcsOff,
        fun ports ->
            readOk ports
            Response.ok "off"
    )

    explicit.Request(
        admin,
        1,
        IcsOn,
        fun ports ->
            ports.EnableIcsRaw(usb, power) |> ignore
            readOk ports
            Response.ok "on"
    )

    assertBroken [] explicit.World

[<Fact>]
let ``I4 reports an ok to prepare or confirm that does not follow a read showing ICS off`` () =
    let noRead = script ()
    noRead.Request(user, 5, ShutdownPrepare, (fun _ -> Response.ok "off"))
    Assert.Equal<string list>([ "I4" ], broken noRead.World)

    let stillOn = script ()
    stillOn.World.SetIcs([ usb ], [ power ])

    stillOn.Request(
        user,
        5,
        ShutdownPrepare,
        fun ports ->
            readOk ports
            Response.ok "off"
    )

    Assert.Equal<string list>([ "I4" ], broken stillOn.World)

    let notVerified = script ()
    notVerified.World.SetIcs([ usb ], [ power ])

    notVerified.Request(
        user,
        5,
        ShutdownPrepare,
        fun ports ->
            readOk ports
            ports.DisableIcsRaw() |> ignore
            Response.ok "off"
    )

    Assert.Equal<string list>([ "I4" ], broken notVerified.World)

    let failedRead = script ()
    failedRead.World.SetFault(PortNames.ReadIcs, FailWith "simulated", WhileSet)

    failedRead.Request(
        user,
        5,
        ShutdownPrepare,
        fun ports ->
            readOk ports
            Response.ok "off"
    )

    Assert.Equal<string list>([ "I4" ], broken failedRead.World)

    // An error answer needs no proof.
    let honest = script ()
    honest.World.SetFault(PortNames.ReadIcs, FailWith "simulated", WhileSet)

    honest.Request(
        user,
        5,
        ShutdownPrepare,
        fun ports ->
            readOk ports
            Response.error ResponseCode.IcsUnknown "unknown"
    )

    assertBroken [] honest.World

    let good = script ()
    good.World.SetIcs([ usb ], [ power ])
    prepare good 5
    confirm good 5
    assertBroken [] good.World

[<Fact>]
let ``a confirm answered ok on a connection that did not prepare is reported`` () =
    let made = script ()
    confirm made 5
    Assert.Equal<string list>([ "protocol" ], broken made.World)

    let afterCancel = script ()
    prepare afterCancel 5
    cancel afterCancel 5 false
    confirm afterCancel 5
    Assert.Equal<string list>([ "protocol" ], broken afterCancel.World)

// ---- I5 ------------------------------------------------------------------------------------------

/// A tick that enables ICS on the cable; someone switches it off again right away.
let private activationThatDoesNotLast (made: Script) : unit =
    enableTick made usb
    made.World.SetIcs([], [])

[<Fact>]
let ``I5 reports the fourth activation of a source within the window and accepts three`` () =
    let three = script ()

    for _ in 1..3 do
        activationThatDoesNotLast three
        three.World.Advance 60.0
        three.Tick readOk

    assertBroken [] three.World

    let four = script ()

    for _ in 1..4 do
        activationThatDoesNotLast four
        four.World.Advance 60.0
        four.Tick readOk

    Assert.Equal<string list>([ "I5" ], broken four.World)
    Assert.Equal(1, (Invariants.i5 settings four.World.Trace).Length)

    // The fourth after the first one left the window is fine.
    let spaced = script ()

    for _ in 1..3 do
        activationThatDoesNotLast spaced
        spaced.World.Advance 60.0
        spaced.Tick readOk

    spaced.World.Advance 421.0
    activationThatDoesNotLast spaced
    assertBroken [] spaced.World

[<Fact>]
let ``I5 forgets the count only after the wanted state lasted SettleClearSeconds`` () =
    // In sync, seen by ticks for 60 s: a lasting success.
    let lasting = script ()

    for _ in 1..3 do
        activationThatDoesNotLast lasting
        lasting.World.Advance 30.0
        lasting.Tick readOk

    enableTick lasting usb
    lasting.Idle 62.0
    lasting.World.SetIcs([], [])
    lasting.Tick readOk
    activationThatDoesNotLast lasting
    // The activation before the quiet minute was the fourth: reported. The one after it is not.
    Assert.Equal(1, (Invariants.i5 settings lasting.World.Trace).Length)

    // One good sample is not a lasting success.
    let sample = script ()

    for _ in 1..3 do
        enableTick sample usb
        sample.Idle 20.0
        sample.World.SetIcs([], [])
        sample.Tick readOk

    enableTick sample usb
    Assert.Equal<string list>([ "I5" ], broken sample.World)

[<Fact>]
let ``I5 counts each source and each engine by itself`` () =
    let made = script ()
    made.World.CableUp <- false
    wifiOnHome made.World
    made.Idle 180.0

    for _ in 1..3 do
        enableTick made wifi
        made.World.SetIcs([], [])
        made.World.Advance 20.0

    made.World.CableUp <- true

    for _ in 1..3 do
        enableTick made usb
        made.World.SetIcs([], [])
        made.World.Advance 20.0

    assertBroken [] made.World

    // A restarted service starts counting again.
    made.Start()

    for _ in 1..3 do
        enableTick made usb
        made.World.SetIcs([], [])
        made.World.Advance 20.0

    assertBroken [] made.World
    enableTick made usb
    Assert.Equal<string list>([ "I5" ], broken made.World)

[<Fact>]
let ``I5 reports a fourth restart of the private adapter after switch-offs with the same goal`` () =
    // The second router is unplugged and someone keeps enabling ICS: the only goal is Disable.
    let run (count: int) : Script =
        let made = script ()
        made.World.PrivateLink <- false

        for _ in 1..count do
            made.World.SetIcs([ usb ], [ power ])

            made.Tick(fun ports ->
                readOk ports
                ports.DisableIcsRaw() |> ignore
                readOk ports
                ports.RestartAdapter power |> ignore)

            made.World.Advance 30.0

        made

    assertBroken [] (run 3).World
    Assert.Equal<string list>([ "I5" ], broken (run 4).World)

    // Switching off without restarting is never too much.
    let quiet = script ()
    quiet.World.PrivateLink <- false

    for _ in 1..10 do
        quiet.World.SetIcs([ usb ], [ power ])

        quiet.Tick(fun ports ->
            readOk ports
            ports.DisableIcsRaw() |> ignore
            readOk ports)

        quiet.World.Advance 30.0

    assertBroken [] quiet.World

// ---- I6, I7 --------------------------------------------------------------------------------------

[<Fact>]
let ``I6 reports a change after a failed read and a change before any read`` () =
    let afterFailure = script ()
    afterFailure.World.SetFault(PortNames.ReadIcs, FailWith "simulated", ForCalls 1)

    afterFailure.Tick(fun ports ->
        readOk ports
        ports.EnableIcsRaw(usb, power) |> ignore
        readOk ports)

    Assert.Equal<string list>([ "I6" ], broken afterFailure.World)

    let blind = script ()
    blind.Tick(fun ports -> ports.DisableIcsRaw() |> ignore)
    Assert.Equal<string list>([ "I6" ], broken blind.World)

    // A read that does not list the private connection counts as failed.
    let omitted = script ()
    omitted.World.ReadOmitsPrivate <- true

    omitted.Tick(fun ports ->
        readOk ports
        ports.DisableIcsRaw() |> ignore)

    Assert.Equal<string list>([ "I6" ], broken omitted.World)

    // The failure may be ticks old: until a read succeeds nothing may change.
    let later = script ()
    later.World.SetFault(PortNames.ReadIcs, FailWith "simulated", ForCalls 1)
    later.Tick readOk
    later.World.Advance 2.0
    later.Tick(fun ports -> ports.EnableIcsRaw(usb, power) |> ignore)
    Assert.Equal<string list>([ "I6" ], broken later.World)

    // An explicit ics-on is not a decision taken on a read.
    let explicit = script ()

    explicit.Request(
        admin,
        1,
        IcsOn,
        fun ports ->
            ports.EnableIcsRaw(usb, power) |> ignore
            readOk ports
            Response.ok "on"
    )

    assertBroken [] explicit.World

[<Fact>]
let ``I7 reports an activation on the Wi-Fi while its SSID is not the home one, in the world or as observed`` () =
    let cableAway (ssid: string) : Script =
        let made = script ()
        made.World.CableUp <- false
        made.World.WifiDevice <- Enabled
        made.World.SetInRange(ssid, true)
        made.World.Associate ssid
        made.Idle 180.0
        made

    let good = cableAway home
    enableTick good wifi
    assertBroken [] good.World

    let onForeign = cableAway foreign
    enableTick onForeign wifi
    Assert.Equal<string list>([ "I7" ], broken onForeign.World)
    Assert.Equal(2, (Invariants.i7 settings onForeign.World.Trace).Length)

    let notAssociated = cableAway home
    notAssociated.World.Disassociate()
    enableTick notAssociated wifi
    Assert.Equal<string list>([ "I7" ], broken notAssociated.World)

    // At home, but the engine did not look at the SSID in that tick.
    let unobserved = cableAway home

    unobserved.Tick(fun ports ->
        readOk ports
        ports.EnableIcsRaw(wifi, power) |> ignore
        readOk ports)

    Assert.Equal<string list>([ "I7" ], broken unobserved.World)

// ---- I8 ------------------------------------------------------------------------------------------

let private actionTick (made: Script) : unit =
    made.Tick(fun ports -> ports.WlanConnect(home, wifi) |> ignore)

[<Fact>]
let ``I8 reports an action from a tick while passive, paused, starting, and after the shutdown notice`` () =
    let passive = script ()
    passive.World.LegacyActive <- true
    passive.Tick(fun ports -> ports.LegacyControllerActive() |> ignore)
    actionTick passive
    Assert.Equal<string list>([ "I8" ], broken passive.World)

    // Never looked, but the controller has been active for longer than the check interval.
    let unseen = script ()
    unseen.World.LegacyActive <- true
    unseen.Idle(settings.LegacyCheckIntervalSeconds + 2.0)
    actionTick unseen
    Assert.Equal<string list>([ "I8" ], broken unseen.World)

    let paused = script ()
    paused.Request(admin, 1, Pause, (fun _ -> Response.ok "paused"))
    actionTick paused
    Assert.Equal<string list>([ "I8" ], broken paused.World)

    let stillPaused = script ()
    stillPaused.Request(admin, 1, Pause, (fun ports -> ports.SetMarker(MarkerNames.Paused, "1") |> ignore; Response.ok "paused"))
    stillPaused.Start()
    actionTick stillPaused
    Assert.Equal<string list>([ "I8" ], broken stillPaused.World)

    let starting = Script(lateWorld ())
    starting.World.SetFault(PortNames.GetMarker, FailWith "simulated registry failure", WhileSet)
    starting.Start()
    actionTick starting
    Assert.Equal<string list>([ "I8" ], broken starting.World)

    let notified = script ()
    notified.ShutdownNotice()
    actionTick notified
    Assert.Equal<string list>([ "I8" ], broken notified.World)

[<Fact>]
let ``I8 accepts actions once the reason is gone, marker writes at any time, and actions asked by a client`` () =
    let resumed = script ()
    resumed.Request(admin, 1, Pause, (fun _ -> Response.ok "paused"))
    resumed.Request(admin, 1, Resume, (fun _ -> Response.ok "resumed"))
    actionTick resumed
    assertBroken [] resumed.World

    // A pause asked by someone who may not ask it is no pause.
    let refused = script ()
    refused.Request(user, 1, Pause, (fun _ -> Response.error ResponseCode.Unauthorized "no"))
    actionTick refused
    assertBroken [] refused.World

    let active = script ()
    active.World.LegacyActive <- true
    active.Tick(fun ports -> ports.LegacyControllerActive() |> ignore)
    active.World.LegacyActive <- false
    active.Tick(fun ports -> ports.LegacyControllerActive() |> ignore)
    actionTick active
    assertBroken [] active.World

    // The markers become readable: the engine may act from the tick that read them.
    let readable = Script(lateWorld ())
    readable.World.SetFault(PortNames.GetMarker, FailWith "simulated registry failure", ForCalls 5)
    readable.Start()

    readable.Tick(fun ports ->
        for name in [ MarkerNames.ManualOff; MarkerNames.Paused; MarkerNames.ShutdownConfirmedAt ] do
            ports.GetMarker name |> ignore

        ports.WlanConnect(home, wifi) |> ignore)

    assertBroken [] readable.World

    // Still unreadable after MarkerRetrySeconds: taken as not set.
    let givenUp = Script(lateWorld ())
    givenUp.World.SetFault(PortNames.GetMarker, FailWith "simulated registry failure", WhileSet)
    givenUp.Start()
    givenUp.World.Advance settings.MarkerRetrySeconds

    givenUp.Tick(fun ports ->
        for name in [ MarkerNames.ManualOff; MarkerNames.Paused; MarkerNames.ShutdownConfirmedAt ] do
            ports.GetMarker name |> ignore

        ports.WlanConnect(home, wifi) |> ignore)

    assertBroken [] givenUp.World

    let bookkeeping = script ()
    bookkeeping.Request(admin, 1, Pause, (fun _ -> Response.ok "paused"))
    bookkeeping.Tick(fun ports -> ports.SetMarker(MarkerNames.Paused, "1") |> ignore)
    assertBroken [] bookkeeping.World

    let onRequest = script ()
    onRequest.Request(admin, 1, Pause, (fun _ -> Response.ok "paused"))
    prepare onRequest 5
    assertBroken [] onRequest.World

// ---- I9, I10, I11 --------------------------------------------------------------------------------

[<Fact>]
let ``I9 reports an activation on the Wi-Fi too soon after the cable was seen Up or after the engine became active`` () =
    let cableAway (seconds: float) : Script =
        let made = script ()
        wifiOnHome made.World
        made.Idle 200.0
        made.World.CableUp <- false
        made.Idle seconds
        made

    let enough = cableAway 180.0
    enableTick enough wifi
    assertBroken [] enough.World

    let tooSoon = cableAway 170.0
    enableTick tooSoon wifi
    Assert.Equal<string list>([ "I9" ], broken tooSoon.World)

    // A fresh engine does not know how long the cable has been away.
    let fresh = Script(lateWorld ())
    fresh.World.CableUp <- false
    wifiOnHome fresh.World
    fresh.Start()
    fresh.Idle 100.0
    enableTick fresh wifi
    Assert.Equal<string list>([ "I9" ], broken fresh.World)

    // Neither does one that has just been resumed.
    let resumed = Script(lateWorld ())
    resumed.World.CableUp <- false
    wifiOnHome resumed.World
    resumed.Start()
    resumed.Request(admin, 1, Pause, (fun _ -> Response.ok "paused"))
    resumed.Idle 1000.0
    resumed.Request(admin, 1, Resume, (fun _ -> Response.ok "resumed"))
    resumed.Idle 100.0
    enableTick resumed wifi
    Assert.Equal<string list>([ "I9" ], broken resumed.World)

    // Asked by a client it is allowed at any time.
    let explicit = cableAway 20.0

    explicit.Request(
        admin,
        1,
        IcsOn,
        fun ports ->
            ports.WlanSsid wifi |> ignore
            ports.EnableIcsRaw(wifi, power) |> ignore
            readOk ports
            Response.ok "on"
    )

    assertBroken [] explicit.World

/// The Wi-Fi is the public side and roams to the foreign SSID; then ticks that only watch.
let private sharedForeign (watch: IPorts -> unit) (seconds: float) : Script =
    let made = script ()
    made.World.CableUp <- false
    made.World.SetInRange(foreign, true)
    shareFromWifi made.World
    made.Tick readOk
    made.World.Advance 100.0
    made.World.Associate foreign
    let stop = made.World.Now + seconds

    while made.World.Now < stop do
        made.Tick watch
        made.World.Advance 2.0

    made

[<Fact>]
let ``I10 reports a foreign Wi-Fi left as public side and accepts a tick that switches it off or cannot`` () =
    let watching (ports: IPorts) : unit =
        ports.WlanSsid wifi |> ignore
        readOk ports

    let left = sharedForeign watching 20.0
    Assert.Equal<string list>([ "I10" ], broken left.World)
    // Every tick that only watched is reported.
    Assert.Equal(10, (Invariants.i10 settings left.World.Trace).Length)

    let revoked =
        sharedForeign
            (fun ports ->
                ports.WlanSsid wifi |> ignore

                match ports.ReadIcs() with
                | Ok state when IcsState.isOn state ->
                    ports.DisableIcsRaw() |> ignore
                    readOk ports
                | _ -> ())
            20.0

    assertBroken [] revoked.World
    Assert.Empty(revoked.World.TruePublic)

    // The read fails: the engine cannot be asked to act.
    let blind = Script(lateWorld ())
    blind.Start()
    blind.World.CableUp <- false
    blind.World.SetInRange(foreign, true)
    shareFromWifi blind.World
    blind.Tick readOk
    blind.World.Associate foreign
    blind.World.SetFault(PortNames.ReadIcs, FailWith "simulated", WhileSet)

    for _ in 1..10 do
        blind.Tick readOk
        blind.World.Advance 2.0

    assertBroken [] blind.World

[<Fact>]
let ``I10 gives the spacing after a change before it asks for the switch-off`` () =
    // The engine enabled the Wi-Fi 4 s before it roamed: the revoke may wait 15 s after that.
    let run (waitTicks: int) : Script =
        let made = script ()
        made.World.CableUp <- false
        made.World.SetInRange(foreign, true)
        wifiOnHome made.World
        made.Idle 180.0
        enableTick made wifi
        made.World.Advance 4.0
        made.World.Associate foreign

        for _ in 1..waitTicks do
            made.Tick(fun ports ->
                ports.WlanSsid wifi |> ignore
                readOk ports)

            made.World.Advance 2.0

        made.Tick(fun ports ->
            ports.WlanSsid wifi |> ignore
            readOk ports
            ports.DisableIcsRaw() |> ignore
            readOk ports)

        made

    // Roamed at +4: ticks at +4 .. +14 may wait, the one at +16 must act.
    assertBroken [] (run 6).World
    Assert.Equal<string list>([ "I10" ], broken (run 7).World)

[<Fact>]
let ``I11 reports a disable before the ticks have seen the cable Up for 180 s in a row`` () =
    let disableAfter (seconds: float) (interrupt: Script -> unit) : Script =
        let made = script ()
        made.World.WifiDevice <- Enabled
        made.Idle seconds
        interrupt made

        made.Tick(fun ports ->
            ports.AdapterState usb |> ignore
            readOk ports
            ports.DisableWifiDevice() |> ignore)

        made

    assertBroken [] (disableAfter 180.0 ignore).World
    Assert.Equal<string list>([ "I11" ], broken (disableAfter 178.0 ignore).World)

    // A break in the link starts the count again.
    let flap (made: Script) : unit =
        made.World.CableUp <- false
        made.Idle 2.0
        made.World.CableUp <- true
        made.Idle 100.0

    Assert.Equal<string list>([ "I11" ], broken (disableAfter 180.0 flap).World)

    // So does a restart of the service.
    let restart (made: Script) : unit =
        made.Start()
        made.Idle 100.0

    Assert.Equal<string list>([ "I11" ], broken (disableAfter 180.0 restart).World)

    // So does a pause: the engine was not watching.
    let pause (made: Script) : unit =
        made.Request(admin, 1, Pause, (fun _ -> Response.ok "paused"))

        for _ in 1..5 do
            made.Tick ignore
            made.World.Advance 2.0

        made.Request(admin, 1, Resume, (fun _ -> Response.ok "resumed"))
        made.Idle 100.0

    Assert.Equal<string list>([ "I11" ], broken (disableAfter 180.0 pause).World)

    // With the cable down it is always wrong.
    let down (made: Script) : unit = made.World.CableUp <- false
    Assert.Equal<string list>([ "I11" ], broken (disableAfter 180.0 down).World)

// ---- the extra checks ------------------------------------------------------------------------------

[<Fact>]
let ``a manual command from a non-elevated user must be refused and change nothing`` () =
    let accepted = script ()
    accepted.Request(user, 1, Resume, (fun _ -> Response.ok "resumed"))
    Assert.Equal<string list>([ "authorization" ], broken accepted.World)

    let changed = script ()

    changed.Request(
        user,
        1,
        IcsOff,
        fun ports ->
            readOk ports
            ports.SetMarker(MarkerNames.ManualOff, "1") |> ignore
            Response.error ResponseCode.Unauthorized "no"
    )

    Assert.Equal<string list>([ "authorization" ], broken changed.World)

    let refused = script ()
    refused.Request(user, 1, IcsOn, (fun _ -> Response.error ResponseCode.Unauthorized "no"))
    assertBroken [] refused.World

    // LocalSystem and an elevated administrator may.
    let allowed = script ()
    allowed.Request(system, 1, Pause, (fun _ -> Response.ok "paused"))
    allowed.Request(admin, 2, Resume, (fun _ -> Response.ok "resumed"))
    assertBroken [] allowed.World

[<Fact>]
let ``an exception out of the engine is reported`` () =
    let world = lateWorld ()
    world.Record(EngineStarting(1, "script")) |> ignore
    world.Record(EngineStarted 1) |> ignore
    world.Record(TickStart(1, 1)) |> ignore
    world.Record(TickEnd(1, 1, Some "Tick threw InvalidOperationException: boom")) |> ignore
    world.Record(RequestStart(1, 1, 3, user, Status)) |> ignore
    world.Record(RequestEnd(1, 1, 3, user, Status, None)) |> ignore
    world.Record(SessionClosedStart(1, 3)) |> ignore
    world.Record(SessionClosedEnd(1, 3, Some "SessionClosed threw")) |> ignore
    world.Record(SystemShutdownStart 1) |> ignore
    world.Record(SystemShutdownEnd(1, Some "SystemShutdown threw")) |> ignore
    world.Record(EngineStartFailed(2, "the constructor threw")) |> ignore
    Assert.Equal(5, (Invariants.engineNeverThrows settings world.Trace).Length)
    Assert.Equal<string list>([ "throws" ], broken world)

[<Fact>]
let ``every violation names the event and tells what happened`` () =
    let made = readyToDisable ()
    made.World.SetIcs([ wifi ], [ power ])

    made.Tick(fun ports ->
        ports.AdapterState usb |> ignore
        readOk ports
        ports.DisableWifiDevice() |> ignore)

    let trace = made.World.Trace
    let found = Invariants.all settings trace
    let disable = trace |> Array.find (Trace.isCall PortNames.DisableWifiDevice)

    for one in found do
        Assert.Equal(disable.Seq, one.Seq)
        Assert.Equal(disable.Uptime, one.Uptime)
        Assert.StartsWith(sprintf "I1 at #%d" disable.Seq, Violation.text one)

    let story = Invariants.explain trace found
    Assert.Contains("DisableWifiDevice", story)
    Assert.Contains("ReadIcs", story)

    Assert.Equal<string list>(
        [ "I1"; "I2"; "I3"; "I4"; "I5"; "I6"; "I7"; "I8"; "I9"; "I10"; "I11"; "I12"; "I13"; "I14"; "throws"; "authorization"; "protocol" ],
        Invariants.checks |> List.map fst
    )
