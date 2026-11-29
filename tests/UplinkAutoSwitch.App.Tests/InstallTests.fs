/// install, against a system that records: the exact sequence of what it does to the system,
/// what it refuses before touching anything, and what it reports and leaves when a step fails.
/// Nothing here runs sc.exe or changes a permission.
module UplinkAutoSwitch.App.Tests.InstallTests

open System
open System.IO
open Xunit
open UplinkAutoSwitch
open UplinkAutoSwitch.App
open UplinkAutoSwitch.App.Tests.Support

let private folder = @"C:\Program Files\UplinkAutoSwitch"
let private exe = @"C:\Program Files\UplinkAutoSwitch\UplinkAutoSwitch.exe"
let private stateFolder = AppConfig.stateDirectory ()
let private logFolder = AppConfig.defaultLogDirectory ()

/// A stage for one run of install.
type private Stage() =
    let mutable probes = 0
    member val System = FakeSystem() with get
    member val Console = TestConsole() with get
    member val Config: Result<AppConfig, string> = Ok(testConfig ()) with get, set
    /// What the service answers when install asks it for its status after the start.
    member val Probe: int -> Result<unit, string> = (fun _ -> Ok()) with get, set
    member _.Probes: int = probes

    member this.Install(allowUsers: string list) : int =
        let env =
            { testEnvironment this.System this.Console with
                LoadConfig = (fun () -> this.Config)
                ProbeService =
                    (fun _ ->
                        probes <- probes + 1
                        this.Probe probes) }

        Install.install env allowUsers

let private commandLine (users: string list) : string =
    CommandLine.serviceCommandLine exe users

let private registration (verb: string) (users: string list) : SystemCall =
    Sc
        [ verb
          "UplinkAutoSwitch"
          "binPath="
          commandLine users
          "start="
          "auto"
          "obj="
          "LocalSystem"
          "DisplayName="
          ServiceIdentity.DisplayName ]

let private describe: SystemCall =
    Sc [ "description"; "UplinkAutoSwitch"; ServiceIdentity.Description ]

let private failureActions: SystemCall =
    Sc
        [ "failure"
          "UplinkAutoSwitch"
          "reset="
          "86400"
          "actions="
          "restart/20000" ]

let private start: SystemCall = Sc [ "start"; "UplinkAutoSwitch" ]
let private stop: SystemCall = Sc [ "stop"; "UplinkAutoSwitch" ]

/// What install does to the folders, in order, with the built-in log folder.
let private folders: SystemCall list =
    [ LockTree folder
      PrepareFolder stateFolder
      PrepareFolder logFolder
      LockTree logFolder ]

// ---- a fresh install -----------------------------------------------------------------------

[<Fact>]
let ``a fresh install: lock the folder, create the log folder, register, describe, set the recovery, start`` () =
    let stage = Stage()
    Assert.Equal(0, stage.Install [ userOne ])

    Assert.Equal<SystemCall list>(
        folders @ [ registration "create" [ userOne ]; describe; failureActions; start ],
        stage.System.Calls
    )

    Assert.Empty stage.Console.Err
    // What the system ends up with.
    let service = stage.System.Service.Value
    Assert.Equal(ServiceState.Running, service.State)
    Assert.Equal(ServiceStartType.Automatic, service.StartType)
    Assert.Equal("LocalSystem", service.Account)
    Assert.Equal(sprintf "\"%s\" service --allow-user %s" exe userOne, service.CommandLine)

    Assert.Equal<FailureAction list>(
        [ { Kind = "restart"
            DelayMilliseconds = 20000 } ],
        service.FailureActions
    )

    Assert.Equal(86400, service.FailureResetSeconds)
    // The start was proved through the pipe.
    Assert.Equal(1, stage.Probes)

[<Fact>]
let ``a fresh install says what it did`` () =
    let stage = Stage()
    Assert.Equal(0, stage.Install [ userOne ])
    let out = stage.Console.Out
    Assert.Contains(sprintf "%s: SYSTEM and Administrators full control, Users read." folder, out)
    Assert.Contains(sprintf "%s: log, administrators only." logFolder, out)
    Assert.Contains(sprintf "> sc create UplinkAutoSwitch binPath= %s start= auto obj= LocalSystem DisplayName= %s" (commandLine [ userOne ]) ServiceIdentity.DisplayName, out)
    Assert.Contains("[SC] CreateService SUCCESS", out)
    Assert.Contains("> sc failure UplinkAutoSwitch reset= 86400 actions= restart/20000", out)
    Assert.Contains("> sc start UplinkAutoSwitch", out)
    Assert.Contains("Service UplinkAutoSwitch installed and running (process 4321).", out)
    Assert.Contains(sprintf "Registered command line: %s" (commandLine [ userOne ]), out)
    Assert.Contains(sprintf "Users admitted on the control pipe without elevation: %s (TEST\\1001)." userOne, out)
    Assert.Contains(sprintf "Log: %s" (Path.Combine(logFolder, "UplinkAutoSwitch.log")), out)

[<Fact>]
let ``the start is automatic and not delayed, and the account is LocalSystem`` () =
    let stage = Stage()
    Assert.Equal(0, stage.Install [])

    let created =
        stage.System.Calls
        |> List.pick (fun call ->
            match call with
            | Sc("create" :: rest) -> Some rest
            | _ -> None)

    let valueAfter (key: string) : string =
        created |> List.pairwise |> List.pick (fun (name, value) -> if name = key then Some value else None)

    Assert.Equal("auto", valueAfter "start=")
    Assert.Equal("LocalSystem", valueAfter "obj=")
    Assert.DoesNotContain("delayed-auto", created)

[<Fact>]
let ``without a user the service is registered with no --allow-user`` () =
    let stage = Stage()
    Assert.Equal(0, stage.Install [])
    Assert.Equal<SystemCall list>(folders @ [ registration "create" []; describe; failureActions; start ], stage.System.Calls)
    Assert.Equal(sprintf "\"%s\" service" exe, stage.System.Service.Value.CommandLine)

    Assert.Contains(
        "Users admitted on the control pipe without elevation: none (only elevated administrators).",
        stage.Console.Out
    )

[<Fact>]
let ``with two users the service is registered with both, in the order given`` () =
    let stage = Stage()
    Assert.Equal(0, stage.Install [ userTwo; userOne ])

    Assert.Equal<SystemCall list>(
        folders @ [ registration "create" [ userTwo; userOne ]; describe; failureActions; start ],
        stage.System.Calls
    )

    Assert.Equal(
        sprintf "\"%s\" service --allow-user %s --allow-user %s" exe userTwo userOne,
        stage.System.Service.Value.CommandLine
    )

[<Fact>]
let ``a user given twice is registered once, in its canonical form`` () =
    let stage = Stage()
    Assert.Equal(0, stage.Install [ "s-1-5-18"; "S-1-5-18" ])
    Assert.Equal(sprintf "\"%s\" service --allow-user S-1-5-18" exe, stage.System.Service.Value.CommandLine)

[<Fact>]
let ``a service that takes a moment to start and to answer is waited for`` () =
    let stage = Stage()
    stage.System.AfterStart [ ServiceState.StartPending; ServiceState.StartPending; ServiceState.Running ]
    // Running, but its pipe is not there for the first two looks.
    stage.Probe <- (fun attempt -> if attempt < 3 then Error "the service is not running: there is no pipe" else Ok())
    Assert.Equal(0, stage.Install [ userOne ])
    Assert.Equal(3, stage.Probes)
    Assert.True(stage.System.Sleeps >= 4, sprintf "%d waits" stage.System.Sleeps)
    Assert.Contains("Service UplinkAutoSwitch installed and running (process 4321).", stage.Console.Out)

// ---- installing again ----------------------------------------------------------------------

[<Fact>]
let ``installing again over a stopped service updates the registration and starts it`` () =
    let stage = Stage()
    stage.System.Service <- Some(registeredService (commandLine [ userOne ]) ServiceState.Stopped)
    Assert.Equal(0, stage.Install [ userOne ])

    Assert.Equal<SystemCall list>(
        folders @ [ registration "config" [ userOne ]; describe; failureActions; start ],
        stage.System.Calls
    )

    Assert.Equal(ServiceState.Running, stage.System.Service.Value.State)

[<Fact>]
let ``installing again over a running service with the same registration leaves it running`` () =
    let stage = Stage()
    stage.System.Service <- Some(registeredService (commandLine [ userOne ]) ServiceState.Running)
    Assert.Equal(0, stage.Install [ userOne ])

    Assert.Equal<SystemCall list>(
        folders @ [ registration "config" [ userOne ]; describe; failureActions ],
        stage.System.Calls
    )

    Assert.Contains("The service is already running with this registration.", stage.Console.Out)
    Assert.Contains("Service UplinkAutoSwitch installed and running (process 4321).", stage.Console.Out)
    Assert.Equal(0, stage.Probes)

[<Fact>]
let ``installing again with other users restarts a running service, which keeps its old command line otherwise`` () =
    let stage = Stage()
    stage.System.Service <- Some(registeredService (commandLine [ userOne ]) ServiceState.Running)
    Assert.Equal(0, stage.Install [ userOne; userTwo ])

    Assert.Equal<SystemCall list>(
        folders
        @ [ registration "config" [ userOne; userTwo ]
            describe
            failureActions
            stop
            start ],
        stage.System.Calls
    )

    Assert.Equal(commandLine [ userOne; userTwo ], stage.System.Service.Value.CommandLine)
    Assert.Equal(ServiceState.Running, stage.System.Service.Value.State)
    Assert.Contains("The registration changed: the service is restarted to take it.", stage.Console.Out)

[<Fact>]
let ``installing again repairs a registration that was changed by hand`` () =
    let stage = Stage()

    stage.System.Service <-
        Some
            { registeredService (commandLine [ userOne ]) ServiceState.Stopped with
                StartType = ServiceStartType.AutomaticDelayed
                Account = "NT AUTHORITY\\LocalService"
                FailureActions = []
                FailureResetSeconds = -1 }

    Assert.Equal(0, stage.Install [ userOne ])
    let service = stage.System.Service.Value
    Assert.Equal(ServiceStartType.Automatic, service.StartType)
    Assert.Equal("LocalSystem", service.Account)
    Assert.Equal(1, service.FailureActions.Length)

[<Fact>]
let ``a running service that does not stop for the restart is reported, and nothing more is done`` () =
    let stage = Stage()
    stage.System.Service <- Some(registeredService (commandLine [ userOne ]) ServiceState.Running)
    stage.System.StopWorks <- false
    Assert.Equal(1, stage.Install [ userTwo ])
    Assert.Equal<SystemCall list>(folders @ [ registration "config" [ userTwo ]; describe; failureActions; stop ], stage.System.Calls)
    Assert.Contains("The registration was updated, but the service did not stop", stage.Console.ErrText)
    Assert.Contains("it still runs with the previous command line", stage.Console.ErrText)

// ---- refused before anything is touched ----------------------------------------------------

[<Fact>]
let ``without elevation nothing is touched and the exit code is 2`` () =
    let stage = Stage()
    stage.System.Elevated <- false
    Assert.Equal(2, stage.Install [ userOne ])
    Assert.Empty stage.System.Calls
    Assert.Equal<string list>([ "'install' needs an elevated (administrator) prompt. Nothing was changed." ], stage.Console.Err)

[<Fact>]
let ``from a folder that users can write nothing is touched`` () =
    let stage = Stage()

    stage.System.InstallFindings <-
        (fun checkedFolder ->
            [ sprintf "%s: BUILTIN\\Users can write or add files" checkedFolder
              sprintf "%s\\UplinkAutoSwitch.dll: owned by DESKTOP\\alice, who can change its permissions" checkedFolder ])

    Assert.Equal(1, stage.Install [ userOne ])
    Assert.Empty stage.System.Calls
    Assert.Equal(None, stage.System.Service)

    Assert.Equal<string list>(
        [ sprintf "Ordinary users can change %s, what is in it, or a folder above it:" folder
          sprintf "  %s: BUILTIN\\Users can write or add files" folder
          sprintf "  %s\\UplinkAutoSwitch.dll: owned by DESKTOP\\alice, who can change its permissions" folder
          "A service that runs as SYSTEM is not installed from there. Copy the files to a folder that only administrators can change, for example C:\\Program Files\\UplinkAutoSwitch."
          "Service not installed: nothing was changed." ],
        stage.Console.Err
    )

[<Fact>]
let ``many findings are cut to twelve`` () =
    let stage = Stage()
    stage.System.InstallFindings <- (fun _ -> [ for index in 1..20 -> sprintf "finding %d" index ])
    Assert.Equal(1, stage.Install [])
    Assert.Empty stage.System.Calls
    Assert.Contains("  finding 12", stage.Console.Err)
    Assert.DoesNotContain("  finding 13", stage.Console.Err)
    Assert.Contains("  ... and 8 more", stage.Console.Err)

[<Fact>]
let ``started through another program, or from a folder that is not its own, nothing is touched`` () =
    let viaDotnet = Stage()
    viaDotnet.System.Executable <- @"C:\Program Files\dotnet\dotnet.exe"
    Assert.Equal(1, viaDotnet.Install [])
    Assert.Empty viaDotnet.System.Calls
    Assert.Contains("Run UplinkAutoSwitch.exe install directly, not through dotnet.exe.", viaDotnet.Console.Err)

    // install replaces the permissions of everything in the folder: never a shared one.
    let shared = Stage()
    shared.System.Executable <- @"C:\Shared\UplinkAutoSwitch.exe"
    Assert.Equal(1, shared.Install [])
    Assert.Empty shared.System.Calls
    Assert.Contains(@"install replaces the permissions of everything in C:\Shared,", shared.Console.Err)
    Assert.Contains("Service not installed: nothing was changed.", shared.Console.Err)

[<Fact>]
let ``a folder whose name starts with the name of the service is accepted`` () =
    let stage = Stage()
    stage.System.Executable <- @"D:\Apps\UplinkAutoSwitch-1.0.1\UplinkAutoSwitch.exe"
    Assert.Equal(0, stage.Install [])
    Assert.Equal(LockTree @"D:\Apps\UplinkAutoSwitch-1.0.1", List.head stage.System.Calls)

[<Fact>]
let ``a service registered with another executable is not taken over`` () =
    let stage = Stage()

    stage.System.Service <-
        Some(registeredService "\"D:\\Old\\UplinkAutoSwitch\\UplinkAutoSwitch.exe\" service" ServiceState.Running)

    Assert.Equal(1, stage.Install [ userOne ])
    Assert.Empty stage.System.Calls

    Assert.Contains(
        @"The service is registered with another executable: D:\Old\UplinkAutoSwitch\UplinkAutoSwitch.exe",
        stage.Console.Err
    )

    Assert.Contains("Run 'uninstall' first (either copy works), then 'install' again from here.", stage.Console.Err)

[<Fact>]
let ``a configuration that is not valid stops install before anything is touched`` () =
    let stage = Stage()
    stage.Config <- Error "The configuration C:\\x\\appsettings.json is not valid: TickSeconds must be greater than zero."
    Assert.Equal(1, stage.Install [ userOne ])
    Assert.Empty stage.System.Calls

    Assert.Equal<string list>(
        [ "The configuration C:\\x\\appsettings.json is not valid: TickSeconds must be greater than zero."
          "Service not installed: nothing was changed." ],
        stage.Console.Err
    )

[<Fact>]
let ``without a configuration file nothing names the PC: install stops before anything is touched`` () =
    let stage = Stage()
    // What Config.load gives when appsettings.json is not there.
    stage.Config <- Ok(AppConfig.defaults ())
    Assert.Equal(1, stage.Install [ userOne ])
    Assert.Empty stage.System.Calls

    Assert.Equal<string list>(
        [ sprintf
              "The configuration %s\\appsettings.json is not there, and UsbAdapter, WifiAdapter, PrivateAdapter, HomeSsid and WifiDeviceInstanceId have no built-in value: copy appsettings.sample.json to appsettings.json and set them."
              folder
          "Service not installed: nothing was changed." ],
        stage.Console.Err
    )

[<Fact>]
let ``a configuration file that leaves out a key that describes the PC stops install before anything is touched`` () =
    let stage = Stage()
    let path = Path.Combine(folder, "appsettings.json")

    stage.Config <-
        Ok
            { testConfig () with
                Settings =
                    { TestSettings.settings with
                        WifiDeviceInstanceId = "" }
                File = Some path }

    Assert.Equal(1, stage.Install [ userOne ])
    Assert.Empty stage.System.Calls

    Assert.Equal<string list>(
        [ sprintf
              "The configuration %s does not set WifiDeviceInstanceId, which has no built-in value (appsettings.sample.json shows every key)."
              path
          "Service not installed: nothing was changed." ],
        stage.Console.Err
    )

[<Fact>]
let ``a user that is not a SID stops install before anything is touched`` () =
    let stage = Stage()
    Assert.Equal(1, stage.Install [ userOne; "alice" ])
    Assert.Empty stage.System.Calls
    Assert.Contains("--allow-user: 'alice' is not a SID (S-1-...)", stage.Console.Err)

[<Fact>]
let ``a service that cannot be queried stops install before anything is touched`` () =
    let stage = Stage()
    stage.System.QueryError <- Some "OpenSCManager failed with error 5 (Access is denied.)"
    Assert.Equal(1, stage.Install [])
    Assert.Empty stage.System.Calls
    Assert.Contains("The service UplinkAutoSwitch cannot be queried: OpenSCManager failed with error 5 (Access is denied.)", stage.Console.Err)

// ---- a log folder named in the configuration -----------------------------------------------

let private customLog = @"D:\Logs\Uplink"

let private withCustomLog: Result<AppConfig, string> =
    Ok
        { testConfig () with
            LogDirectory = customLog
            LogDirectoryConfigured = true }

[<Fact>]
let ``a log folder of the configuration that exists is left as it is`` () =
    let stage = Stage()
    stage.Config <- withCustomLog
    stage.System.ExistingDirectories <- [ customLog ]
    Assert.Equal(0, stage.Install [ userOne ])

    Assert.Equal<SystemCall list>(
        [ LockTree folder; registration "create" [ userOne ]; describe; failureActions; start ],
        stage.System.Calls
    )

    Assert.Contains(sprintf "Log: %s" (Path.Combine(customLog, "UplinkAutoSwitch.log")), stage.Console.Out)

[<Fact>]
let ``a log folder of the configuration that does not exist is created for administrators only`` () =
    let stage = Stage()
    stage.Config <- withCustomLog
    Assert.Equal(0, stage.Install [ userOne ])

    Assert.Equal<SystemCall list>(
        [ LockTree folder
          PrepareFolder customLog
          registration "create" [ userOne ]
          describe
          failureActions
          start ],
        stage.System.Calls
    )

[<Fact>]
let ``a log folder of the configuration that users can write stops install before anything is touched`` () =
    let stage = Stage()
    stage.Config <- withCustomLog
    stage.System.ExistingDirectories <- [ customLog ]
    stage.System.LogFindings <- (fun _ -> [ sprintf "%s: BUILTIN\\Users can write or add files" customLog ])
    Assert.Equal(1, stage.Install [ userOne ])
    Assert.Empty stage.System.Calls
    Assert.Contains(sprintf "Ordinary users can change the log folder %s of the configuration:" customLog, stage.Console.Err)

// ---- a step fails --------------------------------------------------------------------------

[<Fact>]
let ``the folder cannot be locked: reported, nothing else is done`` () =
    let stage = Stage()
    stage.System.FailLockTree <- (fun _ -> Some @"C:\Program Files\UplinkAutoSwitch\link is a link (reparse point): remove it, then run install again")
    Assert.Equal(1, stage.Install [ userOne ])
    Assert.Equal<SystemCall list>([ LockTree folder ], stage.System.Calls)
    Assert.Equal(None, stage.System.Service)

    Assert.Equal<string list>(
        [ sprintf "Could not set the permissions of %s: %s\\link is a link (reparse point): remove it, then run install again" folder folder
          "Service not installed; only folder permissions may have been tightened." ],
        stage.Console.Err
    )

[<Fact>]
let ``the log folder cannot be prepared: reported, the service is not registered`` () =
    let stage = Stage()

    stage.System.FailPrepare <-
        (fun prepared ->
            if prepared = logFolder then
                Some(sprintf "%s belongs to DESKTOP\\alice: delete it, then run install again" logFolder)
            else
                None)

    Assert.Equal(1, stage.Install [ userOne ])
    Assert.Equal<SystemCall list>([ LockTree folder; PrepareFolder stateFolder; PrepareFolder logFolder ], stage.System.Calls)
    Assert.Equal(None, stage.System.Service)

    Assert.Contains(
        sprintf "Could not prepare the log folder %s: %s belongs to DESKTOP\\alice: delete it, then run install again" logFolder logFolder,
        stage.Console.Err
    )

[<Fact>]
let ``still unsafe after locking: the service is not registered`` () =
    let stage = Stage()
    // Something install cannot fix: the log file itself is a link.
    stage.System.LogFindings <- (fun logFile -> [ sprintf "%s: is a link (reparse point)" logFile ])
    Assert.Equal(1, stage.Install [ userOne ])
    Assert.Equal<SystemCall list>(folders, stage.System.Calls)
    Assert.Equal(None, stage.System.Service)
    Assert.Contains("Still unsafe: ordinary users can change what the service runs as SYSTEM:", stage.Console.Err)
    Assert.Contains("Service not installed; only folder permissions may have been tightened.", stage.Console.Err)

[<Fact>]
let ``still unsafe after locking, with the service registered before: its registration is not changed`` () =
    let stage = Stage()
    let before = registeredService (commandLine [ userOne ]) ServiceState.Running
    stage.System.Service <- Some before
    stage.System.LogFindings <- (fun logFile -> [ sprintf "%s: is a link (reparse point)" logFile ])
    Assert.Equal(1, stage.Install [ userTwo ])
    Assert.Equal<SystemCall list>(folders, stage.System.Calls)
    Assert.Equal(Some before, stage.System.Service)

    Assert.Contains(
        "The registration of the service was not changed; only folder permissions may have been tightened.",
        stage.Console.Err
    )

let private failing (verb: string) (code: int) : string list -> int option =
    fun arguments -> if List.head arguments = verb then Some code else None

[<Fact>]
let ``sc create fails: reported with its exit code, nothing is registered, nothing is started`` () =
    let stage = Stage()
    stage.System.FailSc <- failing "create" 5
    Assert.Equal(1, stage.Install [ userOne ])
    Assert.Equal<SystemCall list>(folders @ [ registration "create" [ userOne ] ], stage.System.Calls)
    Assert.Equal(None, stage.System.Service)
    Assert.Equal<string list>([ "'sc create' failed with exit code 5: the service is not registered." ], stage.Console.Err)
    Assert.Contains("[SC] failed 5", stage.Console.Out)

[<Fact>]
let ``sc config fails: the registration is not changed and the service is not restarted`` () =
    let stage = Stage()
    let before = registeredService (commandLine [ userOne ]) ServiceState.Running
    stage.System.Service <- Some before
    stage.System.FailSc <- failing "config" 1072
    Assert.Equal(1, stage.Install [ userTwo ])
    Assert.Equal<SystemCall list>(folders @ [ registration "config" [ userTwo ] ], stage.System.Calls)
    Assert.Equal(Some before, stage.System.Service)

    Assert.Equal<string list>(
        [ "'sc config' failed with exit code 1072: the registration of the service was not changed." ],
        stage.Console.Err
    )

[<Fact>]
let ``sc description or sc failure fails on a fresh install: the service is registered, not complete and not started`` () =
    for verb, calls in
        [ "description", [ registration "create" [ userOne ]; describe ]
          "failure", [ registration "create" [ userOne ]; describe; failureActions ] ] do
        let stage = Stage()
        stage.System.FailSc <- failing verb 87
        Assert.Equal(1, stage.Install [ userOne ])
        Assert.Equal<SystemCall list>(folders @ calls, stage.System.Calls)
        Assert.Equal(ServiceState.Stopped, stage.System.Service.Value.State)

        Assert.Equal<string list>(
            [ sprintf "'sc %s' failed with exit code 87." verb
              "The service is registered but not complete, and was not started. Run install again, or uninstall." ],
            stage.Console.Err
        )

[<Fact>]
let ``sc failure fails on an installed service: it is not restarted`` () =
    let stage = Stage()
    stage.System.Service <- Some(registeredService (commandLine [ userOne ]) ServiceState.Running)
    stage.System.FailSc <- failing "failure" 87
    Assert.Equal(1, stage.Install [ userTwo ])
    Assert.Equal<SystemCall list>(folders @ [ registration "config" [ userTwo ]; describe; failureActions ], stage.System.Calls)
    Assert.Equal(ServiceState.Running, stage.System.Service.Value.State)

    Assert.Equal<string list>(
        [ "'sc failure' failed with exit code 87."
          "The registration of the service was only partly updated, and the service was not started or restarted. Run install again." ],
        stage.Console.Err
    )

[<Fact>]
let ``sc start fails: the service stays registered and the failure is reported`` () =
    let stage = Stage()
    stage.System.FailSc <- failing "start" 1053
    Assert.Equal(1, stage.Install [ userOne ])
    Assert.Equal<SystemCall list>(folders @ [ registration "create" [ userOne ]; describe; failureActions; start ], stage.System.Calls)
    Assert.Equal(ServiceState.Stopped, stage.System.Service.Value.State)

    Assert.Equal<string list>(
        [ "The service is registered, but 'sc start' failed with exit code 1053: it is not running."
          sprintf
              "See %s and the Windows Event Log; then run install again, or uninstall."
              (Path.Combine(logFolder, "UplinkAutoSwitch.log")) ],
        stage.Console.Err
    )

[<Fact>]
let ``a service that stops again right after the start is reported at once`` () =
    let stage = Stage()
    // It failed while starting, for example on a pipe name that is taken.
    stage.System.AfterStart [ ServiceState.Stopped ]
    Assert.Equal(1, stage.Install [ userOne ])
    Assert.Equal(start, List.last stage.System.Calls)
    Assert.Equal(0, stage.Probes)
    Assert.True(stage.System.Sleeps <= 1, "no point in waiting for a service that is gone")

    Assert.Equal(
        "The service is registered and was started, but it is stopped again right after the start.",
        List.head stage.Console.Err
    )

[<Fact>]
let ``a service that runs but never answers on its pipe is reported after thirty seconds`` () =
    let stage = Stage()
    stage.Probe <- (fun _ -> Error "the service is not running: there is no pipe \\\\.\\pipe\\UplinkAutoSwitch")
    Assert.Equal(1, stage.Install [ userOne ])
    // Twice a second for thirty seconds.
    Assert.Equal(60, stage.System.Sleeps)
    Assert.Equal(61, stage.Probes)

    Assert.Equal(
        "The service is registered and was started, but it does not answer on its pipe (the service is not running: there is no pipe \\\\.\\pipe\\UplinkAutoSwitch).",
        List.head stage.Console.Err
    )

    // It is left registered and running: the owner looks at the log.
    Assert.Equal(ServiceState.Running, stage.System.Service.Value.State)

[<Fact>]
let ``a service whose pipe is there but takes five seconds to refuse every time is still given up after thirty seconds`` () =
    let stage = Stage()

    stage.Probe <-
        (fun _ ->
            // What a probe that waits for its whole time limit costs.
            stage.System.Advance 5000
            Error "the service did not answer within 5 s")

    Assert.Equal(1, stage.Install [ userOne ])
    // Thirty seconds on the clock, not sixty probes of five seconds each.
    Assert.Equal(6, stage.Probes)
    Assert.Equal(5, stage.System.Sleeps)

    Assert.Equal(
        "The service is registered and was started, but it does not answer on its pipe (the service did not answer within 5 s).",
        List.head stage.Console.Err
    )

[<Fact>]
let ``a service that never leaves the start is reported after thirty seconds`` () =
    let stage = Stage()
    stage.System.AfterStart [ ServiceState.StartPending ]
    Assert.Equal(1, stage.Install [ userOne ])
    Assert.Equal(60, stage.System.Sleeps)
    Assert.Equal(0, stage.Probes)
    Assert.Equal("The service is registered and was started, but it is still starting.", List.head stage.Console.Err)

// ---- the plan ------------------------------------------------------------------------------

[<Fact>]
let ``the plan of an install names the executable, its folder, the users and the command line, and touches nothing`` () =
    let system = FakeSystem()
    let console = TestConsole()

    match Install.plan (testEnvironment system console) [ userOne; userOne; userTwo ] with
    | Error problems -> failwithf "%A" problems
    | Ok plan ->
        Assert.Equal(exe, plan.Executable)
        Assert.Equal(folder, plan.Folder)
        Assert.Equal<string list>([ userOne; userTwo ], plan.AllowUsers)
        Assert.Equal(commandLine [ userOne; userTwo ], plan.CommandLine)
        Assert.Equal(None, plan.Existing)

    Assert.Empty system.Calls
    Assert.Empty console.Out
    Assert.Empty console.Err
