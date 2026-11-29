/// What every scenario test needs: the names of the PC, the usual simulated PCs, queries over
/// the trace, and the final check that every invariant of DESIGN.md, section 14, holds.
module UplinkAutoSwitch.Core.Tests.Support

open System
open Xunit
open UplinkAutoSwitch
open UplinkAutoSwitch.Testing

let settings: Settings = TestSettings.settings
let usb: string = settings.UsbAdapter
let wifi: string = settings.WifiAdapter
let power: string = settings.PrivateAdapter
let home: string = settings.HomeSsid

/// The Wi-Fi of the second router: sharing it back to the second router would loop.
let foreign: string = "Second Router-A1B2C3"

let user: ClientIdentity = Identities.user
let admin: ClientIdentity = Identities.admin
let system: ClientIdentity = Identities.system

// ---- simulated PCs -------------------------------------------------------------------------------

/// A PC that booted long ago (uptime 5000 s) with these settings: cable Up with gateway, second router
/// plugged in, Wi-Fi device disabled, ICS off, and the boot repair of this boot already settled.
let lateWorldWith (custom: Settings) : FakeWorld =
    let world = FakeWorld(custom, 5000.0)
    world.PutMarker(MarkerNames.BootHandled, "1")
    world

let lateWorld () : FakeWorld = lateWorldWith settings

/// A PC that has just booted: uptime 20 s, no marker.
let bootWorld () : FakeWorld = FakeWorld(settings, 20.0)

/// Starts the service on a world.
let startWith (custom: Settings) (world: FakeWorld) : Sim =
    let sim = Sim(custom, world)
    sim.Start()
    sim

let start (world: FakeWorld) : Sim = startWith settings world

/// The PC on a quiet day: on the cable for a while, second router connected, ICS shared from the
/// cable, Wi-Fi device off. The service has been running for 60 s.
let steady () : Sim =
    let sim = start (lateWorld ())
    sim.Run 60.0
    sim

/// The Wi-Fi is enabled and already on the home network.
let wifiOnHome (world: FakeWorld) : unit =
    world.WifiDevice <- Enabled
    world.Associate home

/// ICS shared from the Wi-Fi to the second router, as it is after a long time without the cable.
let shareFromWifi (world: FakeWorld) : unit =
    wifiOnHome world
    world.SetIcs([ wifi ], [ power ])

// ---- queries -------------------------------------------------------------------------------------

/// The calls of a port among the events.
let callsOf (name: string) (events: TraceEvent seq) : TraceEvent list = Trace.calls name events

let countOf (name: string) (events: TraceEvent seq) : int = Trace.count name events

/// The uptimes of the calls of a port.
let timesOf (name: string) (events: TraceEvent seq) : float list =
    Trace.calls name events |> List.map (fun event -> event.Uptime)

/// The activations among the events, as the public side each one asked for.
let enabledSources (events: TraceEvent seq) : string list =
    Trace.calls PortNames.EnableIcsRaw events
    |> List.choose (fun event ->
        match event.Body with
        | Port call -> List.tryHead call.Args
        | _ -> None)

/// ICS operations and system actions, by name, in the order they happened.
let operations (events: TraceEvent seq) : string list = Trace.operations events

/// System actions only, as "Name(args)".
let actions (events: TraceEvent seq) : string list = Trace.systemActions events

let logOf (events: TraceEvent seq) : string list = Trace.logLines events

/// True when some log line among the events contains the text.
let logged (text: string) (events: TraceEvent seq) : bool =
    Trace.logLines events |> List.exists (fun line -> line.Contains(text, StringComparison.Ordinal))

/// The log lines among the events that start with the text.
let linesStarting (prefix: string) (events: TraceEvent seq) : string list =
    Trace.logLines events
    |> List.filter (fun line -> line.StartsWith(prefix, StringComparison.Ordinal))

/// The true ICS roles of the world, as "public=[..] private=[..]".
let roles (world: FakeWorld) : string =
    sprintf "public=[%s] private=[%s]" (String.Join(",", world.TruePublic)) (String.Join(",", world.TruePrivate))

let rolesOf (publicNames: string list) (privateNames: string list) : string =
    sprintf "public=[%s] private=[%s]" (String.Join(",", publicNames)) (String.Join(",", privateNames))

let icsOff: string = rolesOf [] []
let onCable: string = rolesOf [ usb ] [ power ]
let onWifi: string = rolesOf [ wifi ] [ power ]

/// The state a read reports when ICS is off and the whole topology is listed.
let offListing (names: string list) : IcsState = IcsState.createListed [] [] names

/// Everything that happened in the same call into the engine (the same tick, the same request).
let sameScope (events: TraceEvent seq) (event: TraceEvent) : TraceEvent list =
    events |> Seq.filter (fun other -> other.Scope = event.Scope) |> List.ofSeq

/// The log lines of the Wi-Fi block of section 5: everything that is not about ICS, the start of
/// the engine, the shutdown protocol, the markers or the modes.
let wifiLines (events: TraceEvent seq) : string list =
    let prefixes =
        [ "WAIT:"
          "STATE:"
          "STANDBY:"
          "CONNECTED:"
          "CONNECT REQUEST:"
          "ACTION:"
          "ERROR:" ]

    Trace.logLines events
    |> List.filter (fun line -> prefixes |> List.exists (fun prefix -> line.StartsWith(prefix, StringComparison.Ordinal)))

/// The uptimes at which a log line with this exact text was written.
let timesOfLine (text: string) (events: TraceEvent seq) : float list =
    events
    |> Seq.choose (fun event ->
        match event.Body with
        | LogLine line when line = text -> Some event.Uptime
        | _ -> None)
    |> List.ofSeq

// ---- assertions ----------------------------------------------------------------------------------

let private storyOf (events: TraceEvent array) (last: int) : string =
    let lines =
        events
        |> Array.filter (fun event ->
            match event.Body with
            | TickStart _
            | TickEnd(_, _, None) -> false
            | _ -> true)

    let shown = lines |> Array.skip (max 0 (lines.Length - last))
    String.Join(Environment.NewLine, shown |> Array.map Trace.describe)

/// Fails with the end of the trace when the condition does not hold.
let check (sim: Sim) (condition: bool) (message: string) : unit =
    if not condition then
        Assert.Fail(sprintf "%s%s--- end of the trace ---%s%s" message Environment.NewLine Environment.NewLine (storyOf sim.World.Trace 60))

/// Every invariant checker must be silent on the whole trace of this run.
let assertInvariants (sim: Sim) : unit =
    let events = sim.World.Trace
    let violations = Invariants.all sim.Settings events

    if not (List.isEmpty violations) then
        Assert.Fail(
            sprintf
                "%d invariant violation(s):%s%s"
                violations.Length
                Environment.NewLine
                (Invariants.explain events violations)
        )

/// The true ICS roles are these.
let assertRoles (expected: string) (sim: Sim) : unit =
    let actual = roles sim.World

    if actual <> expected then
        check sim false (sprintf "ICS roles: expected %s, found %s" expected actual)

let assertOk (response: Response) : unit =
    Assert.True(response.Ok, sprintf "expected ok, got %s: %s" response.Code response.Message)
    Assert.Equal(ResponseCode.Ok, response.Code)

let assertCode (code: string) (response: Response) : unit =
    Assert.Equal(code, response.Code)
    Assert.Equal((code = ResponseCode.Ok), response.Ok)

/// The status every answer carries.
let statusOf (response: Response) : StatusSnapshot =
    match response.Status with
    | Some status -> status
    | None -> failwith "the answer carries no status"
