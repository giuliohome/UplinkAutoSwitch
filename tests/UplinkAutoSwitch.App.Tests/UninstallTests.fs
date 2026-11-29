/// uninstall, against a system that records. Nothing here runs sc.exe.
module UplinkAutoSwitch.App.Tests.UninstallTests

open Xunit
open UplinkAutoSwitch.App
open UplinkAutoSwitch.App.Tests.Support

let private commandLine = "\"C:\\Program Files\\UplinkAutoSwitch\\UplinkAutoSwitch.exe\" service"
let private stop: SystemCall = Sc [ "stop"; "UplinkAutoSwitch" ]
let private delete: SystemCall = Sc [ "delete"; "UplinkAutoSwitch" ]

let private uninstall (system: FakeSystem) : int * TestConsole =
    let console = TestConsole()
    Install.uninstall (testEnvironment system console), console

[<Fact>]
let ``without elevation nothing is touched and the exit code is 2`` () =
    let system = FakeSystem()
    system.Elevated <- false
    system.Service <- Some(registeredService commandLine ServiceState.Running)
    let code, console = uninstall system
    Assert.Equal(2, code)
    Assert.Empty system.Calls
    Assert.Equal<string list>([ "'uninstall' needs an elevated (administrator) prompt. Nothing was changed." ], console.Err)
    Assert.True system.Service.IsSome

[<Fact>]
let ``a service that is not registered: nothing to do, exit code 0`` () =
    let system = FakeSystem()
    let code, console = uninstall system
    Assert.Equal(0, code)
    Assert.Empty system.Calls
    Assert.Equal<string list>([ "The service UplinkAutoSwitch is not registered: nothing to remove." ], console.Out)

[<Fact>]
let ``a stopped service is removed`` () =
    let system = FakeSystem()
    system.Service <- Some(registeredService commandLine ServiceState.Stopped)
    let code, console = uninstall system
    Assert.Equal(0, code)
    Assert.Equal<SystemCall list>([ delete ], system.Calls)
    Assert.Equal(None, system.Service)
    Assert.Empty console.Err

    Assert.Contains(
        "Service UplinkAutoSwitch removed. The log, the configuration and the markers were left where they are.",
        console.Out
    )

[<Fact>]
let ``a running service is stopped, then removed`` () =
    let system = FakeSystem()
    system.Service <- Some(registeredService commandLine ServiceState.Running)
    let code, console = uninstall system
    Assert.Equal(0, code)
    Assert.Equal<SystemCall list>([ stop; delete ], system.Calls)
    Assert.Equal(None, system.Service)
    Assert.Contains("> sc stop UplinkAutoSwitch", console.Out)
    Assert.Contains("> sc delete UplinkAutoSwitch", console.Out)

[<Fact>]
let ``a service that is already stopping is waited for, then removed`` () =
    let system = FakeSystem()
    system.Service <- Some(registeredService commandLine ServiceState.StopPending)
    // It refuses the stop command, and stops by itself.
    system.FailSc <- (fun arguments -> if List.head arguments = "stop" then Some 1061 else None)

    system.BeforeQuery <-
        (fun number ->
            if number = 4 then
                system.Service <- Some(registeredService commandLine ServiceState.Stopped))

    let code, console = uninstall system
    Assert.Equal(0, code)
    Assert.Equal<SystemCall list>([ stop; delete ], system.Calls)
    Assert.Equal(None, system.Service)
    Assert.Equal(2, system.Sleeps)
    Assert.Empty console.Err

[<Fact>]
let ``a service that does not stop is not removed`` () =
    let system = FakeSystem()
    system.Service <- Some(registeredService commandLine ServiceState.Running)
    system.StopWorks <- false
    let code, console = uninstall system
    Assert.Equal(1, code)
    Assert.Equal<SystemCall list>([ stop ], system.Calls)
    Assert.True system.Service.IsSome
    // Twice a second for thirty seconds.
    Assert.Equal(60, system.Sleeps)

    Assert.Equal<string list>(
        [ "The service UplinkAutoSwitch did not stop within 30 s: it was not removed. Try again." ],
        console.Err
    )

[<Fact>]
let ``sc delete fails: reported with its exit code, the service is stopped but still registered`` () =
    let system = FakeSystem()
    system.Service <- Some(registeredService commandLine ServiceState.Running)
    system.FailSc <- (fun arguments -> if List.head arguments = "delete" then Some 1072 else None)
    let code, console = uninstall system
    Assert.Equal(1, code)
    Assert.Equal<SystemCall list>([ stop; delete ], system.Calls)
    Assert.Equal(ServiceState.Stopped, system.Service.Value.State)

    Assert.Equal<string list>(
        [ "'sc delete' failed with exit code 1072: the service UplinkAutoSwitch is stopped but still registered." ],
        console.Err
    )

[<Fact>]
let ``a service that Windows keeps registered after accepting its removal is reported as marked for removal`` () =
    let system = FakeSystem()
    system.Service <- Some(registeredService commandLine ServiceState.Stopped)
    // Something keeps the service open (the Services console, for one).
    system.DeleteWorks <- false
    let code, console = uninstall system
    Assert.Equal(0, code)
    Assert.Equal<SystemCall list>([ delete ], system.Calls)
    // It was waited for, five seconds, twice a second.
    Assert.Equal(10, system.Sleeps)
    Assert.Empty console.Err

    Assert.Contains(
        "Service UplinkAutoSwitch is marked for removal: it disappears when the programs that keep it open (the Services console, for one) are closed. The log, the configuration and the markers were left where they are.",
        console.Out
    )

[<Fact>]
let ``a service that cannot be queried: nothing is touched, exit code 1`` () =
    let system = FakeSystem()
    system.QueryError <- Some "OpenSCManager failed with error 5 (Access is denied.)"
    let code, console = uninstall system
    Assert.Equal(1, code)
    Assert.Empty system.Calls

    Assert.Equal<string list>(
        [ "The service UplinkAutoSwitch cannot be queried: OpenSCManager failed with error 5 (Access is denied.)" ],
        console.Err
    )

[<Fact>]
let ``uninstall touches nothing but the service: no folder, no permission`` () =
    let system = FakeSystem()
    system.Service <- Some(registeredService commandLine ServiceState.Running)
    uninstall system |> ignore

    for call in system.Calls do
        match call with
        | Sc _ -> ()
        | other -> failwithf "unexpected: %A" other
