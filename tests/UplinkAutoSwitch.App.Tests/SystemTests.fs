/// The real ISystem, through what only reads: the query of the Service Control Manager, one
/// read-only run of sc.exe, elevation, and the audits. Nothing here registers, starts, stops or
/// removes a service, and nothing changes a permission.
module UplinkAutoSwitch.App.Tests.SystemTests

open System
open System.IO
open Xunit
open UplinkAutoSwitch.App
open UplinkAutoSwitch.App.Tests.Support

let private system: ISystem = WindowsSystem() :> ISystem

/// A service name that is registered on no computer.
let private noSuchService () : string =
    "UplinkAppTestNoSuchService" + Guid.NewGuid().ToString("N")

[<Fact>]
let ``a service that is not registered is reported as such, not as an error`` () =
    Assert.Equal(Ok None, system.QueryService(noSuchService ()))

[<Fact>]
let ``an empty service name is an error`` () =
    match system.QueryService " " with
    | Error problem -> Assert.Equal("the service name is empty", problem)
    | Ok found -> failwithf "unexpected: %A" found

[<Fact>]
let ``the registration and the state of a service every Windows has are read without elevation`` () =
    // The RPC endpoint mapper cannot be stopped and starts with Windows: the same on every
    // computer. Reading it proves the layout of what the Service Control Manager returns.
    match system.QueryService "RpcSs" with
    | Ok(Some info) ->
        Assert.Equal(ServiceState.Running, info.State)
        Assert.True(info.ProcessId > 0, sprintf "process %d" info.ProcessId)
        Assert.Equal(ServiceStartType.Automatic, info.StartType)
        Assert.Contains("svchost.exe", info.CommandLine, StringComparison.OrdinalIgnoreCase)
        Assert.Contains("NetworkService", info.Account, StringComparison.OrdinalIgnoreCase)
        Assert.False(String.IsNullOrWhiteSpace info.DisplayName)
        // The process the manager names is a real one.
        use running = Diagnostics.Process.GetProcessById info.ProcessId
        Assert.Equal("svchost", running.ProcessName, ignoreCase = true)
    | other -> failwithf "RpcSs was not read: %A" other

[<Fact>]
let ``a service that is not running has no process`` () =
    // Any registered service that is stopped will do; when there is none, nothing to check.
    let stopped =
        [ "RemoteRegistry"; "Fax"; "TrkWks"; "WSearch"; "msiserver"; "AppMgmt"; "SCardSvr" ]
        |> List.tryPick (fun name ->
            match system.QueryService name with
            | Ok(Some info) when info.State = ServiceState.Stopped -> Some info
            | _ -> None)

    match stopped with
    | Some info -> Assert.Equal(0, info.ProcessId)
    | None -> ()

[<Fact>]
let ``sc.exe is run from the Windows folder, and a query of a service that does not exist returns its error code`` () =
    within 60.0 (fun _ ->
        Assert.Equal(Path.Combine(Environment.SystemDirectory, "sc.exe"), WindowsSystem.ScPath)
        Assert.True(File.Exists WindowsSystem.ScPath)
        // Read-only: 'query' of a name that is not registered. 1060 is "the service does not exist".
        let result = system.Sc [ "query"; noSuchService () ]
        Assert.Equal(1060, result.ExitCode)
        Assert.Contains("1060", result.Output))

[<Fact>]
let ``elevation is the one of the account that runs the tests, and the tests are not a service`` () =
    Assert.Equal(Me.isElevated, system.IsElevated())
    Assert.False(system.StartedByServiceManager())

[<Fact>]
let ``the executable path is the program that is running`` () =
    let path = system.ExecutablePath()
    Assert.True(File.Exists path, path)
    Assert.Equal(Environment.ProcessPath, path)

[<Fact>]
let ``an account name is found for a well-known SID, and a SID without an account stays a SID`` () =
    Assert.Contains("SYSTEM", system.AccountName "S-1-5-18", StringComparison.OrdinalIgnoreCase)
    Assert.Equal(userOne, system.AccountName userOne)
    Assert.Equal("not a sid", system.AccountName "not a sid")

[<Fact>]
let ``the audit of a folder of an ordinary user finds its owner, and a folder that does not exist is a finding`` () =
    use folder = new TestFolder()
    folder.File("UplinkAutoSwitch.exe", "x") |> ignore

    if not Me.isElevated then
        let found = system.AuditInstallFolder folder.Path
        Assert.NotEmpty found
        Assert.Contains(found, fun line -> line.StartsWith(folder.Path + ": owned by "))

    let missing = Path.Combine(folder.Path, "missing")
    Assert.Contains(system.AuditInstallFolder missing, fun line -> line = missing + ": does not exist")

    Assert.Contains(
        system.AuditLogFolder(Path.Combine(missing, "UplinkAutoSwitch.log")),
        fun line -> line.StartsWith(missing + ": does not exist")
    )

[<Fact>]
let ``directories are told from what is not there`` () =
    use folder = new TestFolder()
    Assert.True(system.DirectoryExists folder.Path)
    Assert.False(system.DirectoryExists(Path.Combine(folder.Path, "missing")))
    Assert.False(system.DirectoryExists(folder.File("file.txt", "x")))

[<Fact>]
let ``the PowerShell controller looks active while its log keeps being written`` () =
    use folder = new TestFolder()
    let log = folder.File("AutoWiFi.log", "line")
    Assert.True(system.LegacyControllerActive(log, 150.0))
    File.SetLastWriteTimeUtc(log, DateTime.UtcNow.AddSeconds -600.0)
    Assert.False(system.LegacyControllerActive(log, 150.0))
    Assert.False(system.LegacyControllerActive(Path.Combine(folder.Path, "missing.log"), 150.0))
    Assert.False(system.LegacyControllerActive("", 150.0))

[<Fact>]
let ``waiting waits`` () =
    let clock = Diagnostics.Stopwatch.StartNew()
    system.Sleep 50
    Assert.True(clock.ElapsedMilliseconds >= 40L)
    system.Sleep(-5)

[<Fact>]
let ``the clock of the waits only goes forward`` () =
    let before = system.TickCount()
    system.Sleep 30
    let after = system.TickCount()
    Assert.True(after - before >= 15L, sprintf "%d ms" (after - before))
    Assert.True(before > 0L)
