namespace UplinkAutoSwitch.Testing

open System
open UplinkAutoSwitch

/// One request sent through the driver, and the answer it got.
type Exchange =
    { /// Number of the request, from 1, across all engines of this driver.
      Number: int
      /// Uptime when the request was handed to the engine.
      At: float
      Engine: int
      Session: int
      Identity: ClientIdentity
      Request: Request
      /// None when Handle threw.
      Response: Response option }

/// The identities a control connection can have.
module Identities =
    /// A user admitted to the pipe, not elevated.
    let user: ClientIdentity =
        { Sid = "S-1-5-21-1004336348-1177238915-682003330-1001"
          Name = @"Desktop\alice"
          IsElevatedAdmin = false
          IsSystem = false }

    /// The same user from an elevated prompt.
    let admin: ClientIdentity =
        { user with
            Name = @"Desktop\alice (elevated)"
            IsElevatedAdmin = true }

    /// LocalSystem. Not marked as elevated administrator: being SYSTEM must be enough.
    let system: ClientIdentity =
        { Sid = "S-1-5-18"
          Name = @"NT AUTHORITY\SYSTEM"
          IsElevatedAdmin = false
          IsSystem = true }

/// Drives an Engine on a FakeWorld the way EngineRunner does: ticks, and requests between ticks,
/// all from one thread. It writes into the trace of the world what it does (ticks, requests and
/// answers, closed sessions, restarts of the service), so the invariant checkers can read the
/// whole story from one place.
type Sim(settings: Settings, world: FakeWorld, version: string) =
    let ports = world :> IPorts
    let mutable engine: Engine option = None
    let mutable engineNumber = 0
    let mutable tickNumber = 0
    let mutable requestNumber = 0
    let mutable throwOnFailure = true
    let exchanges = ResizeArray<Exchange>()
    let failures = ResizeArray<float * string>()

    let current () : Engine =
        match engine with
        | Some known -> known
        | None -> invalidOp "no engine is running: call Start first"

    /// Runs one call into the engine with the scope set, and catches what it throws.
    let guarded (scope: Scope) (what: string) (work: unit -> 'T) : Result<'T, string> =
        let previous = world.Scope
        world.Scope <- scope

        try
            try
                Ok(work ())
            with ex ->
                let message = sprintf "%s threw %s: %s" what (ex.GetType().Name) ex.Message
                failures.Add((world.Now, message))
                Error message
        finally
            world.Scope <- previous

    let complain (outcome: Result<'T, string>) : unit =
        match outcome with
        | Error message when throwOnFailure -> failwith message
        | _ -> ()

    new(settings: Settings, world: FakeWorld) = Sim(settings, world, "test")

    member _.Settings: Settings = settings
    member _.World: FakeWorld = world

    /// The engine that is running now.
    member _.Engine: Engine = current ()

    /// False before the first Start, and after a Start whose constructor threw.
    member _.IsRunning: bool = engine.IsSome

    /// Number of the running engine: 1 for the first start, one more for every restart.
    member _.EngineNumber: int = engineNumber

    member _.TickNumber: int = tickNumber

    /// When true (the default) an exception out of the engine fails the test at once. When
    /// false it is only recorded: in the trace, and in EngineFailures.
    member _.ThrowOnEngineFailure
        with get (): bool = throwOnFailure
        and set (value: bool) = throwOnFailure <- value

    /// What the engine threw so far: uptime and a description.
    member _.EngineFailures: (float * string) list = List.ofSeq failures

    /// Starts the service: a new Engine on the same world and the same markers. Called again,
    /// it is a restart of the service: the connections of the old engine are gone with it.
    member _.Start() : unit =
        engineNumber <- engineNumber + 1
        let number = engineNumber
        world.Record(EngineStarting(number, version)) |> ignore

        let outcome =
            guarded (Constructing number) "the constructor of the engine" (fun () -> Engine(settings, ports, version))

        match outcome with
        | Ok started ->
            engine <- Some started
            world.Record(EngineStarted number) |> ignore
        | Error message ->
            engine <- None
            world.Record(EngineStartFailed(number, message)) |> ignore

        complain outcome

    /// A restart of the service within the same boot.
    member this.RestartService() : unit = this.Start()

    /// Windows restarts and the service starts again at this uptime. Markers are gone; the ICS
    /// roles are as they were.
    member this.Reboot(uptime: float) : unit =
        world.Reboot uptime
        this.Start()

    /// One tick at the current uptime; the clock does not move.
    member _.Tick() : unit =
        let running = current ()
        world.Settle()
        tickNumber <- tickNumber + 1
        let tick = tickNumber
        world.Record(TickStart(engineNumber, tick)) |> ignore
        let outcome = guarded (InTick(engineNumber, tick)) "Tick" (fun () -> running.Tick())

        let error =
            match outcome with
            | Ok() -> None
            | Error message -> Some message

        world.Record(TickEnd(engineNumber, tick, error)) |> ignore
        complain outcome

    /// Runs for this many seconds: a tick, then TickSeconds pass, and again. World changes that
    /// are scheduled for an instant take effect before the tick at or after it.
    member this.Run(seconds: float) : unit =
        let stop = world.Now + seconds

        while world.Now < stop - 1e-9 do
            this.Tick()
            world.Advance settings.TickSeconds

    /// Runs until the condition holds, checked before every tick; false if it never did within
    /// the limit.
    member this.RunUntil(condition: unit -> bool, limitSeconds: float) : bool =
        let stop = world.Now + limitSeconds
        let mutable reached = condition ()

        while not reached && world.Now < stop - 1e-9 do
            this.Tick()
            world.Advance settings.TickSeconds
            reached <- condition ()

        reached

    /// Sends a request between two ticks, as EngineRunner would. None when Handle threw and
    /// ThrowOnEngineFailure is off.
    member _.TrySend(identity: ClientIdentity, session: int, request: Request) : Response option =
        let running = current ()
        world.Settle()
        requestNumber <- requestNumber + 1
        let number = requestNumber
        let at = world.Now
        world.Record(RequestStart(engineNumber, number, session, identity, request)) |> ignore

        let outcome =
            guarded (InRequest(engineNumber, number)) (sprintf "Handle(%s)" (Protocol.commandName request)) (fun () ->
                running.Handle(identity, session, request))

        let response =
            match outcome with
            | Ok answer -> Some answer
            | Error _ -> None

        world.Record(RequestEnd(engineNumber, number, session, identity, request, response))
        |> ignore

        exchanges.Add
            { Number = number
              At = at
              Engine = engineNumber
              Session = session
              Identity = identity
              Request = request
              Response = response }

        complain outcome
        response

    /// Sends a request between two ticks and returns the answer.
    member this.Send(identity: ClientIdentity, session: int, request: Request) : Response =
        match this.TrySend(identity, session, request) with
        | Some answer -> answer
        | None -> failwithf "Handle(%s) threw" (Protocol.commandName request)

    /// A request from a user admitted to the pipe, not elevated.
    member this.AsUser(session: int, request: Request) : Response =
        this.Send(Identities.user, session, request)

    /// A request from an elevated administrator.
    member this.AsAdmin(session: int, request: Request) : Response =
        this.Send(Identities.admin, session, request)

    /// A request from LocalSystem.
    member this.AsSystem(session: int, request: Request) : Response =
        this.Send(Identities.system, session, request)

    /// The connection with this number is gone.
    member _.CloseSession(session: int) : unit =
        let running = current ()
        world.Settle()
        world.Record(SessionClosedStart(engineNumber, session)) |> ignore

        let outcome =
            guarded (InSessionClosed(engineNumber, session)) "SessionClosed" (fun () -> running.SessionClosed session)

        let error =
            match outcome with
            | Ok() -> None
            | Error message -> Some message

        world.Record(SessionClosedEnd(engineNumber, session, error)) |> ignore
        complain outcome

    /// Windows tells the service that it is shutting down.
    member _.SystemShutdown() : unit =
        let running = current ()
        world.Settle()
        world.Record(SystemShutdownStart engineNumber) |> ignore

        let outcome =
            guarded (InSystemShutdown engineNumber) "SystemShutdown" (fun () -> running.SystemShutdown())

        let error =
            match outcome with
            | Ok() -> None
            | Error message -> Some message

        world.Record(SystemShutdownEnd(engineNumber, error)) |> ignore
        complain outcome

    /// Every request sent so far, with its answer.
    member _.Exchanges: Exchange list = List.ofSeq exchanges

    /// The current end of the trace: pass it to Since later to get what happened in between.
    member _.Mark: int = world.TraceCount

    /// The events recorded from a mark on.
    member _.Since(mark: int) : TraceEvent array = world.TraceFrom mark

    /// A change of the world at this uptime (an external actor, a cable, an SSID).
    member _.At(uptime: float, description: string, action: FakeWorld -> unit) : unit =
        world.Schedule(uptime, description, action)

    /// A change of the world this many seconds from now.
    member _.After(seconds: float, description: string, action: FakeWorld -> unit) : unit =
        world.Schedule(world.Now + seconds, description, action)
