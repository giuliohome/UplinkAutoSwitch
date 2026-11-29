/// End-to-end run. The real Engine, EngineRunner and PipeServer serve a random pipe name over a
/// simulated PC (World); the clients are the real ones: the functions of scripts/Pre-Shutdown.ps1,
/// SetICS.ps1 and UnsetICS.ps1 in PowerShell child processes, and UplinkAutoSwitch.exe.
/// Nothing here touches the real network, ICS, services or tasks.
module UplinkAutoSwitch.E2E.Program

open System
open System.Diagnostics
open System.IO
open System.Security.Principal
open System.Text.Json
open System.Threading
open UplinkAutoSwitch
open UplinkAutoSwitch.Ipc
open UplinkAutoSwitch.E2E

let settings = TestSettings.settings
let identity = WindowsIdentity.GetCurrent()
let me = identity.User.Value
let elevated = WindowsPrincipal(identity).IsInRole WindowsBuiltInRole.Administrator

/// Marks every client as an elevated administrator, so that the manual commands can be exercised
/// from a process that is not elevated. Only the simulated host uses it.
type AdminHandler(inner: IRequestHandler) =
    interface IRequestHandler with
        member _.HandleAsync(client: ClientIdentity, session: int, request: Request) =
            inner.HandleAsync({ client with IsElevatedAdmin = true }, session, request)

        member _.SessionClosed(session: int) = inner.SessionClosed session

/// The service, minus Windows: engine + engine thread + pipe server over the simulated PC.
/// Virtual time moves only when Steps is called; requests from the pipe run on the engine thread
/// between two steps, through the same queue the real service uses.
type Host(world: World, pipeName: string, clientsAreAdmin: bool) =
    let pipeLog = ResizeArray<string>()
    let note (line: string) = lock pipeLog (fun () -> pipeLog.Add line)
    let mutable generation = 0
    let mutable runner: EngineRunner = Unchecked.defaultof<EngineRunner>
    let mutable server: PipeServer = Unchecked.defaultof<PipeServer>

    let start () =
        generation <- generation + 1
        let engine = Engine(settings, world :> IPorts, sprintf "e2e-%d" generation)
        // The runner's own tick never comes (one at start): the test drives the ticks.
        runner <- new EngineRunner(engine, 1000000.0, (fun message -> note ("RUNNER: " + message)))
        runner.Start()

        let handler =
            if clientsAreAdmin then
                AdminHandler(runner) :> IRequestHandler
            else
                runner :> IRequestHandler

        let options =
            { PipeServerOptions.defaults with
                PipeName = pipeName
                AllowedUserSids = [ me ]
                ServerSidForTests = Some me }

        server <- new PipeServer(options, handler, note)

        match server.Start() with
        | Ok() -> ()
        | Error message -> failwithf "the pipe server did not start: %s" message

    let stop () =
        server.Stop(TimeSpan.FromSeconds 5.0) |> ignore
        runner.Stop(TimeSpan.FromSeconds 5.0) |> ignore

    do start ()

    member _.PipeName = pipeName

    /// Reads or changes the simulated PC on the engine thread.
    member _.On<'T>(work: World -> 'T) : 'T =
        runner.Submit(fun _ -> work world).Result

    member _.Steps(count: int) : unit =
        for _ in 1..count do
            runner
                .Submit(fun engine ->
                    world.Now <- world.Now + settings.TickSeconds
                    world.Settle()
                    engine.Tick())
                .Wait()

    /// Lets this many virtual seconds pass, one engine tick every TickSeconds.
    member this.Run(seconds: float) : unit =
        this.Steps(int (Math.Ceiling(seconds / settings.TickSeconds)))

    /// The service process "restarts": a new engine and a new pipe server on the same PC.
    member _.RestartService() : unit =
        stop ()
        start ()

    member _.PipeLog: string list = lock pipeLog (fun () -> List.ofSeq pipeLog)

    interface IDisposable with
        member _.Dispose() = stop ()

// ---- small helpers -------------------------------------------------------------------------

let passed = ref 0
let failed = ref 0

let check (name: string) (ok: bool) =
    if ok then
        passed.Value <- passed.Value + 1
        printfn "  PASS  %s" name
    else
        failed.Value <- failed.Value + 1
        printfn "  FAIL  %s" name

let newPipe () = "UplinkE2E-" + Guid.NewGuid().ToString("N")

let steadyWorld () =
    let world = World(5000.0)
    world.Markers.["BootHandled"] <- "1"
    world

let opsSince (host: Host) (from: float) : (float * string) list =
    host.On(fun world -> world.Ops |> Seq.filter (fun (at, _) -> at >= from) |> List.ofSeq)

let count (ops: (float * string) list) (prefix: string) : int =
    ops |> List.filter (fun (_, text) -> text.StartsWith prefix) |> List.length

let now (host: Host) : float = host.On(fun world -> world.Now)

let startProcess (file: string) (arguments: string list) : Process * ResizeArray<string> =
    let info = ProcessStartInfo(file)

    for argument in arguments do
        info.ArgumentList.Add argument

    info.UseShellExecute <- false
    info.RedirectStandardOutput <- true
    info.RedirectStandardError <- true
    info.RedirectStandardInput <- true
    info.CreateNoWindow <- true
    let lines = ResizeArray<string>()
    let child = new Process(StartInfo = info)

    child.OutputDataReceived.Add(fun data ->
        if not (isNull data.Data) then
            lock lines (fun () -> lines.Add data.Data))

    child.ErrorDataReceived.Add(fun data ->
        if not (isNull data.Data) then
            lock lines (fun () -> lines.Add("STDERR: " + data.Data)))

    child.Start() |> ignore
    child.BeginOutputReadLine()
    child.BeginErrorReadLine()
    child.StandardInput.Close()
    child, lines

let snapshot (lines: ResizeArray<string>) : string list = lock lines (fun () -> List.ofSeq lines)

/// The exit code, or None (and the process killed) when it does not end in time.
let waitExit (child: Process) (seconds: float) : int option =
    if child.WaitForExit(int (seconds * 1000.0)) then
        child.WaitForExit()
        Some child.ExitCode
    else
        (try
            child.Kill true
         with _ ->
             ())

        None

let waitUntil (seconds: float) (condition: unit -> bool) : bool =
    let watch = Stopwatch.StartNew()

    while not (condition ()) && watch.Elapsed.TotalSeconds < seconds do
        Thread.Sleep 25

    condition ()

let run (file: string) (arguments: string list) (seconds: float) : int option * string list =
    let child, lines = startProcess file arguments
    let code = waitExit child seconds
    code, snapshot lines

let lastJson (lines: string list) : JsonElement option =
    lines
    |> List.rev
    |> List.tryPick (fun line ->
        let text = line.Trim()

        if text.StartsWith "{" then
            try
                use document = JsonDocument.Parse text
                Some(document.RootElement.Clone())
            with _ ->
                None
        else
            None)

let field (name: string) (element: JsonElement option) : JsonElement option =
    match element with
    | Some value when value.ValueKind = JsonValueKind.Object ->
        match value.TryGetProperty name with
        | true, found -> Some found
        | _ -> None
    | _ -> None

let isTrue (element: JsonElement option) =
    match element with
    | Some value -> value.ValueKind = JsonValueKind.True
    | None -> false

let text (element: JsonElement option) : string =
    match element with
    | Some value when value.ValueKind = JsonValueKind.String -> value.GetString()
    | _ -> ""

let strings (element: JsonElement option) : string list =
    match element with
    | Some value when value.ValueKind = JsonValueKind.Array ->
        [ for item in value.EnumerateArray() do
              if item.ValueKind = JsonValueKind.String then
                  yield item.GetString() ]
    | _ -> []

let dump (title: string) (lines: string list) =
    printfn "    --- %s" title

    for line in lines do
        printfn "    | %s" line

type Shell =
    { Name: string
      Path: string
      Prefix: string list }

let findOnPath (file: string) : string option =
    (Environment.GetEnvironmentVariable "PATH").Split(';', StringSplitOptions.RemoveEmptyEntries)
    |> Seq.map (fun folder -> Path.Combine(folder.Trim(), file))
    |> Seq.tryFind File.Exists

// ---- shutdown and return of the cable, together -----------------------------------------------

/// mode "confirm": ICS on the Wi-Fi, the shutdown script holds, the cable comes back during the hold, the
/// user presses Enter (73), a cable flap, a restart of the service.
/// mode "cancel": the same up to the return of the cable, then Esc (2).
let holdScenario (shell: Shell) (mode: string) (scripts: string) (work: string) (driver: string) : unit =
    let tag = sprintf "[%s, %s]" shell.Name mode
    printfn "%s shutdown while ICS is on the Wi-Fi, the cable comes back during the hold" tag
    let before = failed.Value
    use host = new Host(steadyWorld (), newPipe (), false)
    host.Run 60.0
    check (tag + " start: ICS on the cable, Wi-Fi off") (host.On(fun w -> w.Public = [ Names.Usb ] && w.Device = Disabled))
    host.On(fun w -> w.Usb <- Disconnected)
    host.Run 240.0

    check
        (tag + " 240 s without cable: Wi-Fi on, ICS moved to the Wi-Fi")
        (host.On(fun w -> w.Device = Enabled && w.Public = [ Names.Wifi ]))

    let tHold = now host
    let ready = Path.Combine(work, Guid.NewGuid().ToString("N") + ".ready")
    let go = Path.Combine(work, Guid.NewGuid().ToString("N") + ".go")

    let child, lines =
        startProcess
            shell.Path
            (shell.Prefix
             @ [ "-File"
                 driver
                 "-ScriptPath"
                 Path.Combine(scripts, "Pre-Shutdown.ps1")
                 "-PipeName"
                 host.PipeName
                 "-Mode"
                 mode
                 "-GoFile"
                 go
                 "-ReadyFile"
                 ready
                 // The script accepts the pipe only from the process it expects: here, this one.
                 "-ServerProcessId"
                 string Environment.ProcessId ])

    try
        waitUntil 90.0 (fun () -> File.Exists ready || child.HasExited) |> ignore
        check (tag + " the functions of Pre-Shutdown.ps1 hold: prepare answered ok") (File.Exists ready)
        check (tag + " ICS is truly off after the hold") (host.On(fun w -> w.Public = [] && w.Private = []))
        host.Run 20.0

        let tBack =
            host.On(fun w ->
                w.Usb <- Up
                w.Now)

        if mode = "confirm" then
            host.Run 170.0
            let early = opsSince host tHold

            check
                (tag + " cable back for 170 s during the hold: no activation, Wi-Fi still on")
                (count early "EnableIcsRaw" = 0
                 && count early "DisableWifiDevice" = 0
                 && host.On(fun w -> w.Device = Enabled))

            host.Run 230.0
            let later = opsSince host tHold
            let offs = later |> List.filter (fun (_, op) -> op.StartsWith "DisableWifiDevice")

            check
                (tag + " Wi-Fi switched off once, not before 180 s of cable Up, with no public side")
                (offs.Length = 1 && fst offs.Head - tBack >= 180.0 && (snd offs.Head).EndsWith "public=[]")

            check (tag + " no activation in 400 s with the cable back and the hold open") (count later "EnableIcsRaw" = 0)
            File.WriteAllText(go, "go")
            let code = waitExit child 120.0
            let output = snapshot lines
            check (tag + " Enter: the functions of Pre-Shutdown.ps1 confirm, exit code 73") (code = Some 73)

            check
                (tag + " the script printed its confirmation line")
                (output
                 |> List.exists (fun line -> line.Contains "[ICS] spegnimento confermato al servizio: ICS resta spento."))

            check (tag + " the confirmation is recorded") (host.On(fun w -> w.Markers.ContainsKey "ShutdownConfirmedAt"))
            host.On(fun w -> w.Usb <- Disconnected)
            host.Run 12.0
            host.On(fun w -> w.Usb <- Up)
            host.Run 600.0

            check
                (tag + " after the confirm: a cable flap and 10 more minutes, no activation at all")
                (count (opsSince host tHold) "EnableIcsRaw" = 0 && host.On(fun w -> w.Public = []))

            host.RestartService()
            host.Run 300.0

            check
                (tag + " after a restart of the service: still no activation")
                (count (opsSince host tHold) "EnableIcsRaw" = 0 && host.On(fun w -> w.Public = []))
        else
            host.Run 30.0

            check
                (tag + " hold open, cable back for 30 s: ICS off, nothing enabled")
                (count (opsSince host tHold) "EnableIcsRaw" = 0 && host.On(fun w -> w.Public = []))

            let tCancel = now host
            File.WriteAllText(go, "go")
            let code = waitExit child 120.0
            check (tag + " Esc: the script leaves with 2 through its finally block") (code = Some 2)
            host.Run 60.0
            let after = opsSince host tCancel

            check
                (tag + " after the cancel ICS comes back with one activation, on the cable")
                (count after "EnableIcsRaw" = 1
                 && count after ("EnableIcsRaw " + Names.Usb) = 1
                 && host.On(fun w -> w.Public = [ Names.Usb ]))

            host.Run 200.0

            let offs =
                opsSince host tHold
                |> List.filter (fun (_, op) -> op.StartsWith "DisableWifiDevice")

            check
                (tag + " Wi-Fi switched off once, 180 s after the return, with the cable as public side")
                (offs.Length = 1
                 && fst offs.Head - tBack >= 180.0
                 && (snd offs.Head).Contains Names.Usb)

        if failed.Value > before then
            dump "output of the PowerShell child" (snapshot lines)
            dump "calls that changed the simulated PC" (opsSince host tHold |> List.map (fun (at, op) -> sprintf "t=%.0f %s" at op))
            dump "pipe server log" host.PipeLog
    finally
        if not child.HasExited then
            (try
                child.Kill true
             with _ ->
                 ())

// ---- the real executable and the manual scripts -----------------------------------------------

let exeChecks (exe: string) (scripts: string) (wrapperDriver: string) (shell: Shell) : unit =
    printfn "[exe] UplinkAutoSwitch.exe and the manual scripts against the simulated service"
    let exeRun (arguments: string list) = run exe arguments 90.0

    // The real identity of this process: status is for everybody, the manual commands are not.
    (use host = new Host(steadyWorld (), newPipe (), false)
     host.Run 60.0
     let code, output = exeRun [ "status"; "--json"; "--pipe"; host.PipeName ]
     let answer = lastJson output

     check
         "[exe] status --json: exit 0, ok, mode auto, ICS on the cable as in the simulated PC"
         (code = Some 0
          && isTrue (field "ok" answer)
          && text (field "mode" (field "status" answer)) = "auto"
          && strings (field "public" (field "ics" (field "status" answer))) = [ Names.Usb ])

     if failed.Value > 0 && code <> Some 0 then
         dump "status output" output

     if not elevated then
         let before = now host
         let code, output = exeRun [ "ics"; "off"; "--json"; "--pipe"; host.PipeName ]

         check
             "[exe] ics off from a non-elevated prompt: refused (unauthorized, exit 2), nothing changed"
             (code = Some 2
              && text (field "code" (lastJson output)) = "unauthorized"
              && (opsSince host before).IsEmpty
              && host.On(fun w -> w.Public = [ Names.Usb ]))

         if code <> Some 2 then
             dump "ics off output" output

     // A confirmed shutdown that did not happen: 'shutdown cancel' is the way out.
     match PipeClientSession.Open(host.PipeName, TimeSpan.FromSeconds 10.0) with
     | Error problem -> check (sprintf "[exe] a client can open the pipe (%s)" (PipeClientError.describe problem)) false
     | Ok session ->
         let prepared = session.Send(ShutdownPrepare, TimeSpan.FromSeconds 30.0)
         let confirmed = session.Send(ShutdownConfirm, TimeSpan.FromSeconds 30.0)
         (session :> IDisposable).Dispose()

         let ok (answer: Result<Response, PipeClientError>) =
             match answer with
             | Ok response -> response.Ok
             | Error _ -> false

         check "[exe] prepare and confirm through the pipe client of the service" (ok prepared && ok confirmed)
         host.Run 120.0
         check "[exe] confirmed hold: ICS stays off" (host.On(fun w -> w.Public = [] && w.Markers.ContainsKey "ShutdownConfirmedAt"))
         let code, output = exeRun [ "shutdown"; "cancel"; "--json"; "--pipe"; host.PipeName ]
         host.Run 60.0

         check
             "[exe] shutdown cancel: exit 0, the hold is released and ICS comes back on the cable"
             (code = Some 0
              && isTrue (field "ok" (lastJson output))
              && host.On(fun w -> w.Public = [ Names.Usb ] && not (w.Markers.ContainsKey "ShutdownConfirmedAt")))

         if code <> Some 0 then
             dump "shutdown cancel output" output)

    // The same service seen by an elevated administrator.
    (use host = new Host(steadyWorld (), newPipe (), true)
     host.Run 60.0
     let code, output = exeRun [ "ics"; "off"; "--json"; "--pipe"; host.PipeName ]
     let answer = lastJson output
     host.Run 120.0

     check
         "[exe] ics off: exit 0, ICS truly off and it stays off (manual off)"
         (code = Some 0
          && isTrue (field "ok" answer)
          && host.On(fun w -> w.Public = [] && w.Markers.ContainsKey "ManualOff"))

     if code <> Some 0 then
         dump "ics off output" output

     host.On(fun w -> w.RestartFails <- true)
     let code, output = exeRun [ "ics"; "on"; "--json"; "--pipe"; host.PipeName ]
     let answer = lastJson output

     check
         "[exe] ics on with the adapter restart failing: exit 0, roles read back, and a warning in the answer"
         (code = Some 0
          && isTrue (field "ok" answer)
          && strings (field "public" (field "ics" answer)) = [ Names.Usb ]
          && not (strings (field "warnings" answer)).IsEmpty
          && host.On(fun w -> w.Public = [ Names.Usb ] && not (w.Markers.ContainsKey "ManualOff")))

     if code <> Some 0 then
         dump "ics on output" output

     // The manual scripts: the functions of UnsetICS.ps1 and SetICS.ps1 with the real exe.
     let wrapper (script: string) (name: string) =
         run
             shell.Path
             (shell.Prefix
              @ [ "-File"
                  wrapperDriver
                  "-ScriptPath"
                  Path.Combine(scripts, script)
                  "-Function"
                  name
                  "-Exe"
                  exe
                  "-PipeName"
                  host.PipeName ])
             120.0

     let code, output = wrapper "UnsetICS.ps1" "Invoke-UnsetIcs"

     check
         "[scripts] UnsetICS.ps1: reports ICS switched off, the yellow warning, code 0; ICS truly off"
         (code = Some 0
          && output |> List.exists (fun line -> line.StartsWith "ICS spento e verificato. Era attivo su [")
          && output |> List.exists (fun line -> line.StartsWith "ATTENZIONE: ")
          && output |> List.contains "E2E-RESULT code=0"
          && host.On(fun w -> w.Public = []))

     if failed.Value > 0 then
         dump "UnsetICS output" output

     host.On(fun w -> w.RestartFails <- false)
     let code, output = wrapper "SetICS.ps1" "Invoke-SetIcs"

     check
         "[scripts] SetICS.ps1: reports the roles the service read back, code 0; ICS truly on the cable"
         (code = Some 0
          && output
             |> List.contains (sprintf "ICS attivo e verificato: %s -> %s." Names.Usb Names.Power)
          && output |> List.contains "E2E-RESULT code=0"
          && host.On(fun w -> w.Public = [ Names.Usb ]))

     if failed.Value > 0 then
         dump "SetICS output" output)

/// The body of the real Pre-Shutdown.ps1, the only way it may ever be run here: -DryRun.
let dryRunCheck (scripts: string) (shell: Shell) : unit =
    printfn "[%s] the real Pre-Shutdown.ps1 -DryRun against the simulated service" shell.Name
    use host = new Host(steadyWorld (), newPipe (), false)
    host.Run 60.0
    let before = now host

    let code, output =
        run
            shell.Path
            (shell.Prefix
             @ [ "-File"
                 Path.Combine(scripts, "Pre-Shutdown.ps1")
                 "-DryRun"
                 "-PipeName"
                 host.PipeName
                 "-ServiceName"
                 "EventLog"
                 "-ServiceTimeoutSeconds"
                 "20"
                 "-ServerProcessId"
                 string Environment.ProcessId ])
            180.0

    check
        (sprintf "[%s] -DryRun prints the ICS line of the simulated state and changes nothing" shell.Name)
        (code.IsSome
         && output |> List.exists (fun line -> line.Contains "[ICS] sharing al momento acceso su [")
         && (opsSince host before).IsEmpty
         && host.On(fun w -> w.Public = [ Names.Usb ]))

    if not (output |> List.exists (fun line -> line.Contains "[ICS] sharing al momento acceso su [")) then
        dump "Pre-Shutdown.ps1 -DryRun output" output

[<EntryPoint>]
let main (argv: string array) : int =
    let option (name: string) : string option =
        argv
        |> Array.tryFindIndex (fun argument -> argument = name)
        |> Option.bind (fun index -> if index + 1 < argv.Length then Some argv.[index + 1] else None)

    match option "--scripts" with
    | None ->
        eprintfn "usage: UplinkAutoSwitch.E2E --scripts <folder of the scripts> [--exe <UplinkAutoSwitch.exe>]"
        2
    | Some scriptsArgument ->
        let scripts = Path.GetFullPath scriptsArgument
        let exe = option "--exe" |> Option.map Path.GetFullPath
        let work = Path.Combine(Path.GetTempPath(), "UplinkAutoSwitch.E2E", Guid.NewGuid().ToString("N"))
        Directory.CreateDirectory work |> ignore
        let driver = Path.Combine(AppContext.BaseDirectory, "ps", "Drive-PreShutdown.ps1")
        let wrapperDriver = Path.Combine(AppContext.BaseDirectory, "ps", "Drive-IcsWrapper.ps1")

        let windowsPowerShell =
            { Name = "Windows PowerShell 5.1"
              Path = Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe")
              Prefix = [ "-NoProfile"; "-ExecutionPolicy"; "Bypass" ] }

        let shells =
            [ if File.Exists windowsPowerShell.Path then
                  yield windowsPowerShell
              match findOnPath "pwsh.exe" with
              | Some path ->
                  yield
                      { Name = "PowerShell 7"
                        Path = path
                        Prefix = [ "-NoProfile" ] }
              | None -> () ]

        printfn "scripts: %s" scripts
        printfn "exe:     %s" (defaultArg exe "(not given: the checks of the executable are skipped)")
        printfn "shells:  %s" (String.Join(", ", shells |> List.map (fun shell -> shell.Name)))

        // The shutdown script belongs to the PC it shuts down, and is not always next to the two
        // manual scripts: without it the run covers the executable and the manual scripts only.
        let preShutdown = Path.Combine(scripts, "Pre-Shutdown.ps1")

        try
            if File.Exists preShutdown then
                for shell in shells do
                    holdScenario shell "confirm" scripts work driver
                    holdScenario shell "cancel" scripts work driver
                    dryRunCheck scripts shell
            else
                printfn "skipped: the shutdown scenarios, because %s is not there" preShutdown

            match exe, shells with
            | Some path, shell :: _ when File.Exists path -> exeChecks path scripts wrapperDriver shell
            | Some path, _ when not (File.Exists path) -> check (sprintf "[exe] %s exists" path) false
            | _ -> ()
        finally
            try
                Directory.Delete(work, true)
            with _ ->
                ()

        printfn ""
        printfn "E2E: %d passed, %d failed" passed.Value failed.Value
        if failed.Value = 0 && passed.Value > 0 then 0 else 1
