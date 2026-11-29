/// What the tests of the executable share: a time limit for every test that starts something,
/// stand-ins for the system, the ports and the service behind the pipe, folders for files, and
/// the only way the built executable is ever started.
module UplinkAutoSwitch.App.Tests.Support

open System
open System.Collections.Generic
open System.Diagnostics
open System.IO
open System.IO.Pipes
open System.Runtime.ExceptionServices
open System.Security.AccessControl
open System.Security.Principal
open System.Threading
open System.Threading.Tasks
open UplinkAutoSwitch
open UplinkAutoSwitch.App
open UplinkAutoSwitch.Ipc

/// Prefix of every pipe name the tests use. Never the name of the real service.
[<Literal>]
let PipePrefix = "UplinkAppTest-"

/// A pipe name nobody else uses.
let newPipeName () : string = PipePrefix + Guid.NewGuid().ToString("N")

/// The account the tests run as.
module Me =
    let private identity = WindowsIdentity.GetCurrent()

    let sid: string = identity.User.Value

    /// Administrators enabled in the token: the tests run elevated.
    let isElevated: bool =
        WindowsPrincipal(identity).IsInRole WindowsBuiltInRole.Administrator

/// Two well-formed SIDs that belong to no account of this computer.
let userOne: string = "S-1-5-21-1111111111-2222222222-3333333333-1001"
let userTwo: string = "S-1-5-21-1111111111-2222222222-3333333333-1002"

let seconds (value: float) : TimeSpan = TimeSpan.FromSeconds value

// ---- time limit and clean-up -------------------------------------------------------------

/// Everything a test started, taken down in reverse order whatever happens.
type Scope() =
    let gate = obj ()
    let actions = Stack<unit -> unit>()

    member _.Defer(action: unit -> unit) : unit =
        lock gate (fun () -> actions.Push action)

    member this.Use<'T when 'T :> IDisposable>(item: 'T) : 'T =
        this.Defer(fun () -> item.Dispose())
        item

    interface IDisposable with
        member _.Dispose() =
            let next () =
                lock gate (fun () -> if actions.Count > 0 then Some(actions.Pop()) else None)

            let mutable action = next ()

            while action.IsSome do
                try
                    action.Value()
                with _ ->
                    ()

                action <- next ()

let private poolReady: Lazy<unit> =
    lazy
        (
         // The tests block threads on purpose (a client waiting for its answer); the pool must
         // not be slow to hand the servers under test the threads they need meanwhile.
         ThreadPool.SetMinThreads(32, 32) |> ignore)

/// Runs a test with a time limit, on a thread of its own. Whatever the test registered in its
/// scope is taken down when it ends; when the limit passes that is also what unblocks it, and
/// the test fails. No test can keep the run from finishing.
let within (limitSeconds: float) (body: Scope -> unit) : unit =
    poolReady.Force()
    let scope = new Scope()
    let failure: exn ref = ref null
    // Not disposed: a test that overruns still signals it when it finally returns.
    let finished = new ManualResetEventSlim(false)

    let run () =
        try
            try
                body scope
            with error ->
                failure.Value <- error
        finally
            finished.Set()

    let thread = Thread(ThreadStart run, IsBackground = true, Name = "test body")
    thread.Start()
    let completed = finished.Wait(TimeSpan.FromSeconds limitSeconds)
    (scope :> IDisposable).Dispose()

    if not completed then
        failwithf "the test did not finish within %g s" limitSeconds

    if not (isNull failure.Value) then
        ExceptionDispatchInfo.Capture(failure.Value).Throw()

/// Polls a condition; true as soon as it holds.
let eventually (timeoutMs: int) (condition: unit -> bool) : bool =
    let clock = Stopwatch.StartNew()
    let mutable holds = condition ()

    while not holds && clock.ElapsedMilliseconds < int64 timeoutMs do
        Thread.Sleep 10
        holds <- condition ()

    holds

// ---- what gets written -------------------------------------------------------------------

/// Lines in the order they were written, from any thread.
type LineCapture() =
    let gate = obj ()
    let lines = List<string>()

    member _.Write(line: string) : unit =
        lock gate (fun () ->
            lines.Add line
            Monitor.PulseAll gate)

    member _.Lines: string list = lock gate (fun () -> List.ofSeq lines)

    /// Everything written, for the message of a failed assertion.
    member this.Text: string = String.Join("\n", this.Lines)

    /// Position of the first line that contains the text; -1 when there is none.
    member this.IndexOf(text: string) : int =
        this.Lines |> List.tryFindIndex (fun line -> line.Contains text) |> Option.defaultValue -1

    member _.WaitFor(wanted: string -> bool, timeoutMs: int) : bool =
        lock gate (fun () ->
            let clock = Stopwatch.StartNew()
            let mutable found = lines.Exists(Predicate wanted)

            while not found && clock.ElapsedMilliseconds < int64 timeoutMs do
                Monitor.Wait(gate, max 1 (timeoutMs - int clock.ElapsedMilliseconds)) |> ignore
                found <- lines.Exists(Predicate wanted)

            found)

    member this.WaitForText(text: string, timeoutMs: int) : bool =
        this.WaitFor((fun line -> line.Contains text), timeoutMs)

/// The two output streams of a command.
type TestConsole() =
    let out = LineCapture()
    let err = LineCapture()
    member _.WriteOut(line: string) : unit = out.Write line
    member _.WriteErr(line: string) : unit = err.Write line
    member _.Out: string list = out.Lines
    member _.Err: string list = err.Lines
    member _.OutText: string = out.Text
    member _.ErrText: string = err.Text

// ---- the system ----------------------------------------------------------------------------

/// What a command did to the system, in order. Queries are not recorded: they change nothing.
type SystemCall =
    | Sc of string list
    | LockTree of string
    | PrepareFolder of string

/// A registration as install leaves it.
let registeredService (commandLine: string) (state: ServiceState) : ServiceInfo =
    { DisplayName = ServiceIdentity.DisplayName
      StartType = ServiceStartType.Automatic
      Account = "LocalSystem"
      CommandLine = commandLine
      FailureResetSeconds = 86400
      FailureActions =
        [ { Kind = "restart"
            DelayMilliseconds = 20000 } ]
      State = state
      ProcessId = (if state = ServiceState.Running then 4321 else 0) }

/// ISystem without Windows: it records what would change the system, and plays the Service
/// Control Manager for the commands install and uninstall send to sc.exe.
type FakeSystem() =
    let gate = obj ()
    let calls = List<SystemCall>()
    let afterStart = Queue<ServiceState>()
    let mutable started = false
    let mutable ticks = 0L
    let mutable sleeps = 0
    let mutable queries = 0

    let record (call: SystemCall) = lock gate (fun () -> calls.Add call)

    /// The value that follows a key such as "binPath=" among the arguments of sc.exe.
    let valueOf (key: string) (arguments: string list) : string option =
        arguments
        |> List.pairwise
        |> List.tryPick (fun (name, value) -> if name = key then Some value else None)

    member val Elevated = true with get, set
    member val ByServiceManager = false with get, set
    member val Executable = @"C:\Program Files\UplinkAutoSwitch\UplinkAutoSwitch.exe" with get, set
    member val Service: ServiceInfo option = None with get, set
    member val QueryError: string option = None with get, set
    member val InstallFindings: string -> string list = (fun _ -> []) with get, set
    member val LogFindings: string -> string list = (fun _ -> []) with get, set
    member val ExistingDirectories: string list = [] with get, set
    /// Exit code of an sc.exe command that must fail; None lets it succeed.
    member val FailSc: string list -> int option = (fun _ -> None) with get, set
    member val FailLockTree: string -> string option = (fun _ -> None) with get, set
    member val FailPrepare: string -> string option = (fun _ -> None) with get, set
    member val LegacyActive = false with get, set
    /// False: 'sc stop' is accepted but the service never stops.
    member val StopWorks = true with get, set
    /// False: 'sc delete' is accepted but the service stays registered (something keeps it open).
    member val DeleteWorks = true with get, set
    /// Runs before every query of the service, with the number of the query, starting at 1.
    member val BeforeQuery: int -> unit = ignore with get, set
    member val AccountNames: string -> string = (fun sid -> sprintf "TEST\\%s" (sid.Substring(sid.LastIndexOf '-' + 1))) with get, set

    /// The states the service goes through after 'sc start': the first one at once, the next
    /// ones with every query of its state; the last one stays. Without this it runs at once.
    member _.AfterStart(states: ServiceState list) : unit =
        lock gate (fun () ->
            afterStart.Clear()

            for state in states do
                afterStart.Enqueue state)

    member _.Calls: SystemCall list = lock gate (fun () -> List.ofSeq calls)
    member _.Sleeps: int = lock gate (fun () -> sleeps)

    /// Lets time pass on the clock of the fake without a wait: what a slow call costs.
    member _.Advance(milliseconds: int) : unit =
        lock gate (fun () -> ticks <- ticks + int64 milliseconds)
    member _.Queries: int = lock gate (fun () -> queries)

    member private this.Update(change: ServiceInfo -> ServiceInfo) : unit =
        this.Service <- this.Service |> Option.map change

    member private this.Run(arguments: string list) : CommandResult =
        let ok (text: string) = { ExitCode = 0; Output = text }

        match arguments with
        | "create" :: _ :: rest ->
            this.Service <-
                Some
                    { DisplayName = valueOf "DisplayName=" rest |> Option.defaultValue ""
                      StartType =
                        (match valueOf "start=" rest with
                         | Some "auto" -> ServiceStartType.Automatic
                         | Some "delayed-auto" -> ServiceStartType.AutomaticDelayed
                         | _ -> ServiceStartType.Manual)
                      Account = valueOf "obj=" rest |> Option.defaultValue "LocalSystem"
                      CommandLine = valueOf "binPath=" rest |> Option.defaultValue ""
                      FailureResetSeconds = -1
                      FailureActions = []
                      State = ServiceState.Stopped
                      ProcessId = 0 }

            ok "[SC] CreateService SUCCESS"
        | "config" :: _ :: rest ->
            this.Update(fun info ->
                { info with
                    DisplayName = valueOf "DisplayName=" rest |> Option.defaultValue info.DisplayName
                    StartType =
                        (match valueOf "start=" rest with
                         | Some "auto" -> ServiceStartType.Automatic
                         | Some "delayed-auto" -> ServiceStartType.AutomaticDelayed
                         | Some _ -> ServiceStartType.Manual
                         | None -> info.StartType)
                    Account = valueOf "obj=" rest |> Option.defaultValue info.Account
                    CommandLine = valueOf "binPath=" rest |> Option.defaultValue info.CommandLine })

            ok "[SC] ChangeServiceConfig SUCCESS"
        | "failure" :: _ :: rest ->
            this.Update(fun info ->
                { info with
                    FailureResetSeconds = (valueOf "reset=" rest |> Option.map int |> Option.defaultValue -1)
                    FailureActions =
                        (match valueOf "actions=" rest with
                         | Some text ->
                             match text.Split '/' with
                             | [| kind; delay |] ->
                                 [ { Kind = kind
                                     DelayMilliseconds = int delay } ]
                             | _ -> []
                         | None -> []) })

            ok "[SC] ChangeServiceConfig2 SUCCESS"
        | "start" :: _ ->
            let first =
                lock gate (fun () ->
                    started <- true
                    if afterStart.Count > 0 then afterStart.Peek() else ServiceState.Running)

            this.Update(fun info ->
                { info with
                    State = first
                    ProcessId = (if first = ServiceState.Stopped then 0 else 4321) })

            ok "SERVICE_NAME: UplinkAutoSwitch  STATE: 2 START_PENDING"
        | "stop" :: _ ->
            if this.StopWorks then
                lock gate (fun () -> started <- false)

                this.Update(fun info ->
                    { info with
                        State = ServiceState.Stopped
                        ProcessId = 0 })

            ok "SERVICE_NAME: UplinkAutoSwitch  STATE: 3 STOP_PENDING"
        | "delete" :: _ ->
            if this.DeleteWorks then
                this.Service <- None

            ok "[SC] DeleteService SUCCESS"
        | _ -> ok ""

    interface ISystem with
        member this.IsElevated() : bool = this.Elevated
        member this.StartedByServiceManager() : bool = this.ByServiceManager
        member this.ExecutablePath() : string = this.Executable
        member this.AccountName(sid: string) : string = this.AccountNames sid

        member this.QueryService(_name: string) : Result<ServiceInfo option, string> =
            let number =
                lock gate (fun () ->
                    queries <- queries + 1
                    queries)

            this.BeforeQuery number

            lock gate (fun () ->

                // After 'sc start' the service moves through the states the test asked for.
                if started && afterStart.Count > 0 then
                    let next = if afterStart.Count > 1 then afterStart.Dequeue() else afterStart.Peek()

                    this.Service <-
                        this.Service
                        |> Option.map (fun info ->
                            { info with
                                State = next
                                ProcessId = (if next = ServiceState.Stopped then 0 else 4321) }))

            match this.QueryError with
            | Some problem -> Error problem
            | None -> Ok this.Service

        member this.Sc(arguments: string list) : CommandResult =
            record (Sc arguments)

            match this.FailSc arguments with
            | Some code ->
                { ExitCode = code
                  Output = sprintf "[SC] failed %d" code }
            | None -> this.Run arguments

        // Waiting costs no real time: it moves the clock of the fake.
        member _.Sleep(milliseconds: int) : unit =
            lock gate (fun () ->
                sleeps <- sleeps + 1
                ticks <- ticks + int64 milliseconds)

        member _.TickCount() : int64 = lock gate (fun () -> ticks)

        member this.AuditInstallFolder(folder: string) : string list = this.InstallFindings folder
        member this.AuditLogFolder(logFile: string) : string list = this.LogFindings logFile

        member this.DirectoryExists(path: string) : bool =
            this.ExistingDirectories
            |> List.exists (fun known -> String.Equals(known, path, StringComparison.OrdinalIgnoreCase))

        member this.LockTree(folder: string) : Result<unit, string> =
            record (LockTree folder)

            match this.FailLockTree folder with
            | Some problem -> Error problem
            | None -> Ok()

        member this.PrepareFolder(folder: string) : Result<unit, string> =
            record (PrepareFolder folder)

            match this.FailPrepare folder with
            | Some problem -> Error problem
            | None -> Ok()

        member this.LegacyControllerActive(_logPath: string, _heartbeatSeconds: float) : bool = this.LegacyActive

/// The configuration of the tests: the built-in values plus the invented PC of TestSettings, as
/// if it came from no file. Complete: the service, install and check accept it.
let testConfig () : AppConfig =
    { AppConfig.defaults () with
        Settings = TestSettings.settings }

/// The environment of a command under test: the fake system, a captured console, the
/// configuration of the tests, and a service that must not be started.
let testEnvironment (system: ISystem) (console: TestConsole) : AppEnvironment =
    { System = system
      Out = console.WriteOut
      Err = console.WriteErr
      Version = "9.9.9-test"
      BaseDirectory = @"C:\Program Files\UplinkAutoSwitch"
      LoadConfig = (fun () -> Ok(testConfig ()))
      RunService = (fun _ -> failwith "this test must not run the service")
      ProbeService = (fun _ -> Ok())
      ReportStartFailure = ignore }

// ---- the ports -----------------------------------------------------------------------------

/// IPorts without Windows, for the tests of the composition: the cable is up, the Wi-Fi device
/// is disabled, the private side is down and ICS is off, so the engine has nothing to change.
/// Its clock is the real one, shifted to an uptime at which no boot repair is due.
type FakePorts(log: string -> unit) =
    let gate = obj ()
    let clock = Stopwatch.StartNew()
    let markers = Dictionary<string, string>()
    let defaults = TestSettings.settings
    let topology = [ defaults.UsbAdapter; defaults.WifiAdapter; defaults.PrivateAdapter ]
    let mutable ics = IcsState.createListed [] [] topology
    let mutable failClock = false
    let mutable icsFailure: string option = None
    let mutable restartFailure: string option = None
    let mutable adapterReads = 0
    let mutable icsChanges = 0

    /// From now on the clock throws: every tick of the engine fails.
    member _.FailClock
        with get (): bool = lock gate (fun () -> failClock)
        and set (value: bool) = lock gate (fun () -> failClock <- value)

    /// While set, ICS can neither be read nor changed: every ICS call fails with this text.
    member _.IcsFailure
        with get (): string option = lock gate (fun () -> icsFailure)
        and set (value: string option) = lock gate (fun () -> icsFailure <- value)

    /// While set, the restart of an adapter fails with this text.
    member _.RestartFailure
        with get (): string option = lock gate (fun () -> restartFailure)
        and set (value: string option) = lock gate (fun () -> restartFailure <- value)

    /// How many times the state of an adapter was read: grows with every tick.
    member _.AdapterReads: int = lock gate (fun () -> adapterReads)

    /// How many times ICS was switched on or off.
    member _.IcsChanges: int = lock gate (fun () -> icsChanges)

    /// Makes ICS share the cable, as if somebody had enabled it.
    member _.ShareCable() : unit =
        lock gate (fun () -> ics <- IcsState.createListed [ defaults.UsbAdapter ] [ defaults.PrivateAdapter ] topology)

    member _.Ics: IcsState = lock gate (fun () -> ics)

    interface IPorts with
        member _.Uptime() : float =
            if lock gate (fun () -> failClock) then
                failwith "the clock failed (test)"

            100000.0 + clock.Elapsed.TotalSeconds

        member _.AdapterState(name: string) : AdapterState =
            lock gate (fun () -> adapterReads <- adapterReads + 1)
            if name = defaults.UsbAdapter then Up else Disconnected

        member _.HasIPv4Gateway(name: string) : bool = (name = defaults.UsbAdapter)
        member _.WifiDeviceState() : Result<DeviceState, string> = Ok Disabled
        member _.EnableWifiDevice() : Result<unit, string> = Ok()
        member _.DisableWifiDevice() : Result<unit, string> = Ok()
        member _.EnableAdapter(_name: string) : Result<unit, string> = Ok()
        member _.RestartAdapter(_name: string) : Result<unit, string> =
            match lock gate (fun () -> restartFailure) with
            | Some problem -> Error problem
            | None -> Ok()
        member _.WlanServiceRunning() : bool = true
        member _.StartWlanService() : Result<unit, string> = Ok()
        member _.WlanSsid(_interfaceName: string) : string = ""
        member _.WlanConnect(_profile: string, _interfaceName: string) : string = "exit=0; test"
        member _.ReadIcs() : Result<IcsState, string> =
            lock gate (fun () ->
                match icsFailure with
                | Some problem -> Error problem
                | None -> Ok ics)

        member _.EnableIcsRaw(publicName: string, privateName: string) : Result<unit, string> =
            lock gate (fun () ->
                match icsFailure with
                | Some problem -> Error problem
                | None ->
                    icsChanges <- icsChanges + 1
                    ics <- IcsState.createListed [ publicName ] [ privateName ] topology
                    Ok())

        member _.DisableIcsRaw() : Result<string list, string> =
            lock gate (fun () ->
                match icsFailure with
                | Some problem -> Error problem
                | None ->
                    icsChanges <- icsChanges + 1
                    let changed = ics.Public @ ics.Private
                    ics <- IcsState.createListed [] [] topology
                    Ok changed)

        member _.Probe(names: string list) : (string * ProbeOutcome) list =
            names |> List.map (fun name -> name, ProbePassed)

        member _.ShareIPv4Subnet(_first: string, _second: string) : bool = true
        member _.ReadInterfaceMetric(_name: string) : Result<InterfaceMetric, string> = Ok AutomaticMetric
        member _.SetInterfaceMetric(_name: string, _metric: InterfaceMetric) : Result<unit, string> = Ok()
        member _.LegacyControllerActive() : bool = false

        member _.GetMarker(name: string) : Result<string option, string> =
            lock gate (fun () ->
                match markers.TryGetValue name with
                | true, value -> Ok(Some value)
                | _ -> Ok None)

        member _.SetMarker(name: string, value: string) : Result<unit, string> =
            lock gate (fun () -> markers.[name] <- value)
            Ok()

        member _.RemoveMarker(name: string) : Result<unit, string> =
            lock gate (fun () -> markers.Remove name |> ignore)
            Ok()

        member _.Log(line: string) : unit = log line

// ---- the service behind the pipe -----------------------------------------------------------

/// A request handler that answers as the test says and records what it was asked.
type ScriptedHandler(answer: Request -> Response) =
    let gate = obj ()
    let requests = List<Request>()
    let identities = List<ClientIdentity>()

    /// Milliseconds before every answer.
    member val DelayMilliseconds = 0 with get, set

    /// The requests received, in order.
    member _.Requests: Request list = lock gate (fun () -> List.ofSeq requests)

    member _.Identities: ClientIdentity list = lock gate (fun () -> List.ofSeq identities)

    interface IRequestHandler with
        member this.HandleAsync(identity: ClientIdentity, _session: int, request: Request) : Task<Response> =
            lock gate (fun () ->
                requests.Add request
                identities.Add identity)

            let delay = this.DelayMilliseconds

            task {
                if delay > 0 then
                    do! Task.Delay delay

                return answer request
            }

        member _.SessionClosed(_session: int) : unit = ()

/// Options for a pipe server that a test process, which is not LocalSystem, can run with
/// several connections, and that the account of the tests may open without elevation.
let testPipeOptions (pipeName: string) : PipeServerOptions =
    { PipeServerOptions.defaults with
        PipeName = pipeName
        AllowedUserSids = [ Me.sid ]
        ServerSidForTests = Some Me.sid }

/// Starts the real pipe server in front of a handler; it is stopped when the test ends.
let startPipeServer (scope: Scope) (options: PipeServerOptions) (handler: IRequestHandler) : PipeServer =
    let server = new PipeServer(options, handler, ignore)
    scope.Defer(fun () -> server.Stop(seconds 2.0) |> ignore)

    match server.Start() with
    | Ok() -> server
    | Error problem -> failwithf "the test server did not start: %s" problem

/// A fake service on a new pipe name that answers every request with answer.
let startFakeService (scope: Scope) (answer: Request -> Response) : string * ScriptedHandler =
    let pipeName = newPipeName ()
    let handler = ScriptedHandler answer
    startPipeServer scope (testPipeOptions pipeName) handler |> ignore
    pipeName, handler

/// A pipe that takes one connection, reads the request line and closes without answering.
let startClosingPipe (scope: Scope) (pipeName: string) : unit =
    let pipe =
        new NamedPipeServerStream(pipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous)

    scope.Use pipe |> ignore

    let serve () =
        try
            pipe.WaitForConnection()
            let mutable value = pipe.ReadByte()

            while value >= 0 && value <> int '\n' do
                value <- pipe.ReadByte()

            pipe.Dispose()
        with _ ->
            ()

    Thread(ThreadStart serve, IsBackground = true, Name = "closing pipe").Start()

/// A status snapshot with every field set to something recognisable.
let sampleStatus: StatusSnapshot =
    { Version = "1.2.3"
      Uptime = 12345.678
      Mode = "auto"
      HoldActive = true
      HoldSessions = 2
      ConfirmedSecondsAgo = Some 1.5
      IcsKnown = true
      Ics = IcsState.create [ "Ethernet_Uplink" ] [ "Ethernet_Private" ]
      IcsAgeSeconds = None
      IcsError = ""
      Uplink = "Ethernet_Uplink"
      UplinkStableSeconds = 99.5
      PrivateUp = true
      PrivateSeconds = 10.0
      UsbState = "Up"
      WifiDevice = "disabled (PnP 22)"
      WifiAdapter = "Not Present"
      Ssid = "HomeNet-0042"
      BootRepair = "none"
      LastError = ""
      Probe = "off"
      CableProbe = "unknown"
      WifiProbe = "unknown"
      CableDemoted = false }

// ---- files ---------------------------------------------------------------------------------

/// Gives the current user full control back, so that a tree a test locked can be deleted. Links
/// are skipped: changing them would change what they point to.
let rec private unlock (info: FileSystemInfo) : unit =
    if not (info.Attributes.HasFlag FileAttributes.ReparsePoint) then
        try
            match info with
            | :? DirectoryInfo as directory ->
                let security = DirectorySecurity()

                security.SetSecurityDescriptorSddlForm(
                    sprintf "D:PAI(A;OICI;FA;;;%s)" Me.sid,
                    AccessControlSections.Access
                )

                FileSystemAclExtensions.SetAccessControl(directory, security)

                for child in directory.GetFileSystemInfos() do
                    unlock child
            | :? FileInfo as file ->
                let security = FileSecurity()
                security.SetSecurityDescriptorSddlForm(sprintf "D:PAI(A;;FA;;;%s)" Me.sid, AccessControlSections.Access)
                FileSystemAclExtensions.SetAccessControl(file, security)
            | _ -> ()
        with _ ->
            ()

/// A new folder below the output folder of the tests (never the temporary folder of the user:
/// some tests change permissions in it), deleted with everything in it at the end.
type TestFolder() =
    let path =
        Path.Combine(AppContext.BaseDirectory, "TestData", Guid.NewGuid().ToString "N")

    do Directory.CreateDirectory path |> ignore

    member _.Path: string = path

    /// Writes a file below the folder and returns its path.
    member _.File(name: string, content: string) : string =
        let file = Path.Combine(path, name)
        Directory.CreateDirectory(Path.GetDirectoryName file) |> ignore
        File.WriteAllText(file, content)
        file

    interface IDisposable with
        member _.Dispose() =
            unlock (DirectoryInfo path)
            // Deleting a junction removes the link, not what it points to. A few tries: a file
            // just deleted can stay "delete pending" while an antivirus still has it open.
            let mutable tries = 5

            while tries > 0 && Directory.Exists path do
                try
                    Directory.Delete(path, true)
                with _ ->
                    Thread.Sleep 200

                tries <- tries - 1

// ---- the built executable ------------------------------------------------------------------

/// What a child process printed and returned.
type ProcessOutcome =
    { ExitCode: int
      Out: string list
      Err: string list }

/// UplinkAutoSwitch.exe as built with the tests: the project reference copies it, with what it
/// needs to run, into the output folder of the tests.
let executablePath: string =
    Path.Combine(AppContext.BaseDirectory, ServiceIdentity.ExecutableName)

/// The built executable contains the real controller. It may be started only to print its help
/// or its version, to run the read-only 'check', or as a client of a pipe of these tests:
/// never as the service, never as a client of the real pipe, never to install anything.
let private mayStart (arguments: string list) : bool =
    match arguments with
    | [ "--help" ]
    | [ "--version" ]
    | [ "check" ] -> true
    | _ ->
        let pipe =
            arguments
            |> List.pairwise
            |> List.tryPick (fun (name, value) -> if name = "--pipe" then Some value else None)

        let forbidden = [ "service"; "install"; "uninstall"; "--console" ]

        match pipe with
        | Some name ->
            name.StartsWith(PipePrefix, StringComparison.Ordinal)
            && not (arguments |> List.exists (fun argument -> List.contains argument forbidden))
        | None -> false

let private lines (text: string) : string list =
    text.Split([| "\r\n"; "\n" |], StringSplitOptions.None)
    |> List.ofArray
    |> List.rev
    |> List.skipWhile String.IsNullOrEmpty
    |> List.rev

/// Starts a program without a window, waits for it for at most the limit and kills it, with
/// what it started, if it is still running then.
let private runChild (fileName: string) (arguments: string list) (limitSeconds: float) : ProcessOutcome =
    let info = ProcessStartInfo fileName
    info.UseShellExecute <- false
    info.CreateNoWindow <- true
    info.RedirectStandardInput <- true
    info.RedirectStandardOutput <- true
    info.RedirectStandardError <- true

    for argument in arguments do
        info.ArgumentList.Add argument

    use child = new Process()
    child.StartInfo <- info

    if not (child.Start()) then
        failwith "the executable was not started"

    try
        child.StandardInput.Close()
        let output = child.StandardOutput.ReadToEndAsync()
        let errors = child.StandardError.ReadToEndAsync()

        if not (child.WaitForExit(int (limitSeconds * 1000.0))) then
            child.Kill true
            child.WaitForExit 5000 |> ignore
            failwithf "the executable did not end within %g s with %A" limitSeconds arguments

        Task.WaitAll([| output :> Task; errors :> Task |], 5000) |> ignore

        { ExitCode = child.ExitCode
          Out = lines output.Result
          Err = lines errors.Result }
    finally
        if not child.HasExited then
            try
                child.Kill true
            with _ ->
                ()

/// Starts the built executable with these arguments, waits for it for at most the limit and
/// kills it if it is still running then.
let runExecutable (arguments: string list) (limitSeconds: float) : ProcessOutcome =
    if not (mayStart arguments) then
        failwithf "the tests must not start the executable with these arguments: %A" arguments

    if not (File.Exists executablePath) then
        failwithf "%s is not in the output folder of the tests" executablePath

    runChild executablePath arguments limitSeconds

/// Windows PowerShell 5.1, the shell the shutdown script and the wrapper scripts run in.
let windowsPowerShellPath: string =
    Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe")

/// Calls the wrapper function of SetICS.ps1 or UnsetICS.ps1 (the copies next to the tests) in
/// Windows PowerShell, with the built executable and a pipe of the tests. Only the functions
/// of the script are loaded, never its body. Returns what the function wrote, as
/// "<colour>|<text>" lines, and what it returned as the exit code.
let runWrapperFunction (script: string) (functionName: string) (pipeName: string) (limitSeconds: float) : ProcessOutcome =
    if not (pipeName.StartsWith(PipePrefix, StringComparison.Ordinal)) then
        failwithf "the tests must not use the pipe '%s'" pipeName

    let driver =
        Path.Combine(AppContext.BaseDirectory, "ps", "Invoke-IcsWrapperFunction.ps1")

    let scriptPath = Path.Combine(AppContext.BaseDirectory, "scripts", script)

    for needed in [ driver; scriptPath; executablePath ] do
        if not (File.Exists needed) then
            failwithf "%s is not in the output folder of the tests" needed

    runChild
        windowsPowerShellPath
        [ "-NoProfile"
          "-NonInteractive"
          "-ExecutionPolicy"
          "Bypass"
          "-File"
          driver
          "-Script"
          scriptPath
          "-Function"
          functionName
          "-Exe"
          executablePath
          "-PipeName"
          pipeName ]
        limitSeconds
