module UplinkAutoSwitch.Windows.Tests.Support

open System
open System.Collections.Generic
open System.Diagnostics
open System.IO
open System.Runtime.ExceptionServices
open System.Security.Principal
open System.Threading
open Microsoft.Win32
open UplinkAutoSwitch
open UplinkAutoSwitch.Windows

/// Tests that use the registry run one after the other: the name of their xunit collection.
[<Literal>]
let RegistryCollection = "Registry"

/// Runs a test body on a thread of its own and fails the test when the body is still running
/// after the limit, so that a test that starts threads or processes can never hang the run.
let within (seconds: float) (body: unit -> unit) : unit =
    let failure: exn option ref = ref None

    let run () =
        try
            body ()
        with error ->
            failure.Value <- Some error

    let thread = Thread(ThreadStart run, IsBackground = true, Name = "test body")
    thread.Start()

    if not (thread.Join(TimeSpan.FromSeconds seconds)) then
        failwithf "the test did not finish within %g s" seconds

    match failure.Value with
    | Some error -> ExceptionDispatchInfo.Capture(error).Throw()
    | None -> ()

/// Runs body the way the service runs a COM session: on an STA thread of an OperationGate,
/// under a time limit.
let onSta (body: unit -> unit) : unit =
    within 60.0 (fun () ->
        let gate = OperationGate("TEST", ApartmentState.STA, ignore)

        match
            gate.Run(
                "session",
                TimeSpan.FromSeconds 30.0,
                (fun () ->
                    body ()
                    Ok())
            )
        with
        | Ok() -> ()
        | Error message -> failwith message)

/// Polls until the condition holds; false when it still does not after the limit.
let waitUntil (seconds: float) (condition: unit -> bool) : bool =
    let clock = Stopwatch.StartNew()
    let mutable met = condition ()

    while not met && clock.Elapsed.TotalSeconds < seconds do
        Thread.Sleep 10
        met <- condition ()

    met

/// Counts calls from any thread.
type Counter() =
    let mutable count = 0
    member _.Increment() : unit = Interlocked.Increment(&count) |> ignore
    member _.Value: int = Volatile.Read(&count)

/// An exception that fails when it is asked for its message.
type UnreadableException() =
    inherit Exception()
    override _.Message: string = raise (InvalidOperationException "the message cannot be built")

/// True when this process runs elevated, as an administrator with the full token.
let isElevated () : bool =
    use identity = WindowsIdentity.GetCurrent()
    WindowsPrincipal(identity).IsInRole WindowsBuiltInRole.Administrator

/// A folder of its own for one test, below the test binaries; deleted when the test ends.
type TempFolder() =
    let path =
        Path.Combine(AppContext.BaseDirectory, "test-tmp", Guid.NewGuid().ToString("N"))

    do Directory.CreateDirectory path |> ignore

    member _.Path: string = path
    member _.File(name: string) : string = Path.Combine(path, name)

    interface IDisposable with
        member _.Dispose() =
            try
                Directory.Delete(path, true)
            with _ ->
                ()

/// A registry key of its own for one test: HKCU\Software\UplinkAutoSwitch.Tests\<guid>.
/// Nothing is created here; the key appears when a MarkerStore writes to it, volatile (and with
/// it, volatile too, its parent), and is deleted when the test ends together with the parent.
/// Tests that use it belong to the xunit collection RegistryCollection, so that no test deletes
/// the parent while another one is creating its key below it.
type TestKey() =
    static let parent = @"Software\UplinkAutoSwitch.Tests"
    let path = parent + @"\" + Guid.NewGuid().ToString("N")

    static member ParentPath: string = parent

    static member ParentExists() : bool =
        use key = Registry.CurrentUser.OpenSubKey parent
        not (isNull key)

    member _.Hive: RegistryHive = RegistryHive.CurrentUser
    member _.Path: string = path

    member _.Exists() : bool =
        use key = Registry.CurrentUser.OpenSubKey path
        not (isNull key)

    member _.OpenReadOnly() : RegistryKey = Registry.CurrentUser.OpenSubKey(path, false)

    member _.OpenWritable() : RegistryKey = Registry.CurrentUser.OpenSubKey(path, true)

    interface IDisposable with
        member _.Dispose() =
            (try
                Registry.CurrentUser.DeleteSubKeyTree(path, false)
             with _ ->
                 ())

            // Not recursive: it goes only when nothing is left below it.
            try
                Registry.CurrentUser.DeleteSubKey(parent, false)
            with _ ->
                ()

/// Fails the test when a call that would change the system is reached.
let forbidden (what: string) : 'T =
    failwithf "%s must never run in a test" what

/// Actions that fail the test when they are called.
let forbiddenActions: SystemActions =
    { EnableDevice = (fun _ -> forbidden "EnableDevice")
      DisableDevice = (fun _ -> forbidden "DisableDevice")
      EnableAdapter = (fun _ -> forbidden "EnableAdapter")
      RestartAdapter = (fun _ -> forbidden "RestartAdapter")
      StartWlanService = (fun () -> forbidden "StartWlanService")
      WlanConnect = (fun _ -> forbidden "WlanConnect")
      SetInterfaceMetric = (fun _ -> forbidden "SetInterfaceMetric") }

/// ICS sessions that fail the test when they are called.
let forbiddenSessions: IcsSessions =
    { Read = (fun () -> forbidden "ICS read")
      Enable = (fun _ -> forbidden "ICS enable")
      Disable = (fun () -> forbidden "ICS disable") }

/// The names of the PC.
let names: IcsNames = IcsNames.ofSettings TestSettings.settings

/// What a read gives when the enumeration contains the three connections of the PC: these
/// public and private sides, and all three connections examined (IcsState.Listed).
let allListed (publicSide: string list) (privateSide: string list) : IcsState =
    IcsState.createListed publicSide privateSide (IcsNames.all names)

/// The three connections of the PC examined, none sharing.
let allListedOff: IcsState = allListed [] []

/// HNetCfg in memory: connections with their sharing role, and every change that was made, in
/// order. It stands for the COM object in the tests of what a session does.
type FakeHNet() =
    let connections = ResizeArray<string * int option ref>()
    let changes = ResizeArray<string>()
    let reads = ResizeArray<string>()
    let failures = Dictionary<string, exn>()

    let check (call: string) : unit =
        match failures.TryGetValue call with
        | true, error -> raise error
        | _ -> ()

    /// Adds a connection that does not share.
    member _.Add(name: string) : unit = connections.Add((name, ref None))

    /// Adds a connection that shares: role 0 public, 1 private.
    member _.Add(name: string, role: int) : unit = connections.Add((name, ref (Some role)))

    /// Makes a call throw: "SharingEnabled <name>", "SharingConnectionType <name>",
    /// "DisableSharing <name>" or "EnableSharing(<type>) <name>".
    member _.FailOn(call: string, error: exn) : unit = failures.[call] <- error

    /// The changes made so far: "DisableSharing <name>" and "EnableSharing(<type>) <name>".
    member _.Changes: string list = List.ofSeq changes

    /// The property reads made so far: "SharingEnabled <name>" and "SharingConnectionType <name>".
    member _.Reads: string list = List.ofSeq reads

    /// Name and role of every connection now; None when it does not share.
    member _.Roles: (string * int option) list =
        [ for (name, role) in connections -> name, role.Value ]

    /// What an enumeration returns: the connections added, among seen connections in all.
    member _.Listing(seen: int) : IcsListing =
        { Seen = seen
          Connections =
            [ for (name, role) in connections ->
                  { Name = name
                    SharingEnabled =
                      (fun () ->
                          reads.Add("SharingEnabled " + name)
                          check ("SharingEnabled " + name)
                          role.Value.IsSome)
                    ConnectionType =
                      (fun () ->
                          reads.Add("SharingConnectionType " + name)
                          check ("SharingConnectionType " + name)
                          defaultArg role.Value 0)
                    DisableSharing =
                      (fun () ->
                          check ("DisableSharing " + name)
                          changes.Add("DisableSharing " + name)
                          role.Value <- None)
                    EnableSharing =
                      (fun kind ->
                          let call = sprintf "EnableSharing(%d) %s" kind name
                          check call
                          changes.Add call
                          role.Value <- Some kind) } ] }

    /// The enumeration of exactly the connections added.
    member this.Listing() : IcsListing = this.Listing connections.Count
