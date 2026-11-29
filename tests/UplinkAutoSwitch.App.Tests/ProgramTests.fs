/// The dispatch of the command line, with stand-ins for the system and for "run the service":
/// above all, when the controller may start and when it must not.
module UplinkAutoSwitch.App.Tests.ProgramTests

open System.Collections.Generic
open Xunit
open UplinkAutoSwitch
open UplinkAutoSwitch.App
open UplinkAutoSwitch.App.Tests.Support

/// An environment that records every request to run the service instead of running it.
type private Stage() =
    let runs = List<ServiceRun>()
    let failures = List<string>()
    member val System = FakeSystem() with get
    member val Console = TestConsole() with get
    member val Config: Result<AppConfig, string> = Ok(testConfig ()) with get, set
    member _.Runs: ServiceRun list = List.ofSeq runs
    member _.StartFailures: string list = List.ofSeq failures

    member this.Environment: AppEnvironment =
        { testEnvironment this.System this.Console with
            LoadConfig = (fun () -> this.Config)
            RunService =
                (fun run ->
                    runs.Add run
                    0)
            ReportStartFailure = failures.Add }

    member this.Run(arguments: string list) : int = Program.run this.Environment arguments

let private usageHead = "UplinkAutoSwitch <command> [options]"

// ---- no arguments --------------------------------------------------------------------------

[<Fact>]
let ``without arguments and by hand: the usage text on standard error, exit code 2, the controller does not start`` () =
    let stage = Stage()
    Assert.Equal(2, stage.Run [])
    Assert.Empty stage.Runs
    Assert.Empty stage.Console.Out
    Assert.Equal(usageHead, List.head stage.Console.Err)

[<Fact>]
let ``without arguments under the Service Control Manager: the service runs, admitting nobody`` () =
    let stage = Stage()
    stage.System.ByServiceManager <- true
    Assert.Equal(0, stage.Run [])

    Assert.Equal<ServiceRun list>(
        [ { Config = testConfig ()
            AllowUsers = []
            AsService = true } ],
        stage.Runs
    )

    Assert.Empty stage.Console.Err

// ---- service -------------------------------------------------------------------------------

[<Fact>]
let ``service under the Service Control Manager runs with the users of its command line`` () =
    let stage = Stage()
    stage.System.ByServiceManager <- true
    // Not elevated in the sense of the fake: under the manager nobody asks.
    stage.System.Elevated <- false
    Assert.Equal(0, stage.Run [ "service"; "--allow-user"; userOne; "--allow-user"; userTwo ])

    Assert.Equal<ServiceRun list>(
        [ { Config = testConfig ()
            AllowUsers = [ userOne; userTwo ]
            AsService = true } ],
        stage.Runs
    )

[<Fact>]
let ``the registered command line starts the service with the registered users`` () =
    let stage = Stage()
    stage.System.ByServiceManager <- true

    let registered =
        CommandLine.serviceCommandLine @"C:\Program Files\UplinkAutoSwitch\UplinkAutoSwitch.exe" [ userOne ]

    Assert.Equal(0, stage.Run(List.tail (CommandLine.split registered)))
    Assert.Equal<string list>([ userOne ], (List.exactlyOne stage.Runs).AllowUsers)

[<Fact>]
let ``service by hand without --console is refused: exit code 2, the controller does not start`` () =
    let stage = Stage()
    Assert.Equal(2, stage.Run [ "service" ])
    Assert.Equal(2, stage.Run [ "service"; "--allow-user"; userOne ])
    Assert.Empty stage.Runs
    Assert.Contains("'service' is what the Service Control Manager starts", stage.Console.ErrText)
    Assert.Contains("service --console", stage.Console.ErrText)

[<Fact>]
let ``service --console needs an elevated prompt`` () =
    let stage = Stage()
    stage.System.Elevated <- false
    Assert.Equal(2, stage.Run [ "service"; "--console" ])
    Assert.Empty stage.Runs
    Assert.Equal<string list>([ "'service --console' needs an elevated (administrator) prompt." ], stage.Console.Err)

[<Fact>]
let ``service --console is refused while the service is not stopped`` () =
    for state in
        [ ServiceState.Running
          ServiceState.StartPending
          ServiceState.StopPending
          ServiceState.Paused ] do
        let stage = Stage()
        stage.System.Service <- Some(registeredService "\"C:\\x\\UplinkAutoSwitch.exe\" service" state)
        Assert.Equal(2, stage.Run [ "service"; "--console" ])
        Assert.Empty stage.Runs
        Assert.Contains(sprintf "The service UplinkAutoSwitch is %s: stop it first" (ServiceState.text state), stage.Console.ErrText)

[<Fact>]
let ``service --console is refused when the state of the service cannot be read`` () =
    let stage = Stage()
    stage.System.QueryError <- Some "access denied (test)"
    Assert.Equal(2, stage.Run [ "service"; "--console" ])
    Assert.Empty stage.Runs
    Assert.Contains("cannot be queried (access denied (test))", stage.Console.ErrText)

[<Fact>]
let ``service --console from an elevated prompt runs in the console when the service is stopped or not registered`` () =
    for service in [ None; Some(registeredService "\"C:\\x\\UplinkAutoSwitch.exe\" service" ServiceState.Stopped) ] do
        let stage = Stage()
        stage.System.Service <- service
        Assert.Equal(0, stage.Run [ "service"; "--console"; "--allow-user"; userOne ])

        Assert.Equal<ServiceRun list>(
            [ { Config = testConfig ()
                AllowUsers = [ userOne ]
                AsService = false } ],
            stage.Runs
        )

[<Fact>]
let ``the exit code of the service is the exit code of the program`` () =
    let stage = Stage()
    stage.System.ByServiceManager <- true

    let env =
        { stage.Environment with
            RunService = (fun _ -> 1) }

    Assert.Equal(1, Program.run env [ "service" ])

// ---- a configuration that is not valid -----------------------------------------------------

[<Fact>]
let ``under the Service Control Manager a configuration that is not valid keeps the service from starting`` () =
    let stage = Stage()
    stage.System.ByServiceManager <- true
    stage.Config <- Error "The configuration C:\\x\\appsettings.json is not valid: unknown key \"Nonsense\" in \"UplinkAutoSwitch\"."
    let code = stage.Run [ "service"; "--allow-user"; userOne ]
    Assert.NotEqual(0, code)
    Assert.Equal(2, code)
    Assert.Empty stage.Runs

    let message =
        "The configuration C:\\x\\appsettings.json is not valid: unknown key \"Nonsense\" in \"UplinkAutoSwitch\". The service does not start."

    // On standard error, and where a service without a console can leave it: the log.
    Assert.Equal<string list>([ message ], stage.Console.Err)
    Assert.Equal<string list>([ message ], stage.StartFailures)

[<Fact>]
let ``in a console a configuration that is not valid is reported on standard error only`` () =
    let stage = Stage()
    stage.Config <- Error "The configuration is not valid."
    Assert.Equal(2, stage.Run [ "service"; "--console" ])
    Assert.Empty stage.Runs
    Assert.Equal<string list>([ "The configuration is not valid. The service does not start." ], stage.Console.Err)
    Assert.Empty stage.StartFailures

// ---- a configuration that does not name the PC ---------------------------------------------

/// What Config.load gives when appsettings.json is not there: the built-in values.
let private noFile: Result<AppConfig, string> = Ok(AppConfig.defaults ())

let private noFileMessage: string =
    "The configuration C:\\Program Files\\UplinkAutoSwitch\\appsettings.json is not there, and UsbAdapter, WifiAdapter, PrivateAdapter, HomeSsid and WifiDeviceInstanceId have no built-in value: copy appsettings.sample.json to appsettings.json and set them. The service does not start."

[<Fact>]
let ``under the Service Control Manager, without a configuration file the service does not start: nothing names the PC`` () =
    for arguments in [ []; [ "service"; "--allow-user"; userOne ] ] do
        let stage = Stage()
        stage.System.ByServiceManager <- true
        stage.Config <- noFile
        Assert.Equal(2, stage.Run arguments)
        Assert.Empty stage.Runs
        // On standard error, and where a service without a console can leave it: the log.
        Assert.Equal<string list>([ noFileMessage ], stage.Console.Err)
        Assert.Equal<string list>([ noFileMessage ], stage.StartFailures)

[<Fact>]
let ``in a console, without a configuration file the controller does not start, and nothing is left in the log`` () =
    let stage = Stage()
    stage.Config <- noFile
    Assert.Equal(2, stage.Run [ "service"; "--console" ])
    Assert.Empty stage.Runs
    Assert.Equal<string list>([ noFileMessage ], stage.Console.Err)
    Assert.Empty stage.StartFailures

[<Fact>]
let ``a configuration file that leaves out one key that describes the PC keeps the service from starting, and names the key`` () =
    let stage = Stage()
    stage.System.ByServiceManager <- true

    stage.Config <-
        Ok
            { testConfig () with
                Settings =
                    { TestSettings.settings with
                        PrivateAdapter = " " }
                File = Some @"C:\Program Files\UplinkAutoSwitch\appsettings.json" }

    Assert.Equal(2, stage.Run [ "service" ])
    Assert.Empty stage.Runs

    let message =
        "The configuration C:\\Program Files\\UplinkAutoSwitch\\appsettings.json does not set PrivateAdapter, which has no built-in value (appsettings.sample.json shows every key). The service does not start."

    Assert.Equal<string list>([ message ], stage.Console.Err)
    Assert.Equal<string list>([ message ], stage.StartFailures)

[<Fact>]
let ``the commands that talk to a running service do not need the keys that describe the PC`` () =
    within 30.0 (fun scope ->
        let pipeName, handler = startFakeService scope (fun _ -> Response.ok "paused.")
        let stage = Stage()
        stage.Config <- noFile
        Assert.Equal(0, stage.Run [ "pause"; "--json"; "--pipe"; pipeName; "--timeout"; "10" ])
        Assert.Equal<Request list>([ Pause ], handler.Requests)
        Assert.Empty stage.Console.Err)

[<Fact>]
let ``--help and --version work without a configuration file`` () =
    let stage = Stage()
    stage.Config <- noFile
    Assert.Equal(0, stage.Run [ "--help" ])
    Assert.Equal(usageHead, List.head stage.Console.Out)
    Assert.Equal(0, stage.Run [ "--version" ])
    Assert.Empty stage.Console.Err

// ---- help, version, usage errors -----------------------------------------------------------

[<Fact>]
let ``--help prints the usage text on standard output and returns 0`` () =
    let stage = Stage()
    Assert.Equal(0, stage.Run [ "--help" ])
    Assert.Empty stage.Console.Err
    Assert.Equal(usageHead, List.head stage.Console.Out)
    Assert.Contains(@"Configuration: C:\Program Files\UplinkAutoSwitch\appsettings.json", stage.Console.OutText)
    Assert.Contains(sprintf "Log: %s" (AppConfig.logFile (testConfig ())), stage.Console.OutText)

[<Fact>]
let ``--help works with a configuration that is not valid`` () =
    let stage = Stage()
    stage.Config <- Error "broken"
    Assert.Equal(0, stage.Run [ "--help" ])
    Assert.Equal(usageHead, List.head stage.Console.Out)

[<Fact>]
let ``--version prints the name and the version`` () =
    let stage = Stage()
    Assert.Equal(0, stage.Run [ "--version" ])
    Assert.Equal<string list>([ "UplinkAutoSwitch 9.9.9-test" ], stage.Console.Out)

[<Fact>]
let ``a wrong command line: the reason and where the usage text is, on standard error, exit code 2`` () =
    let stage = Stage()
    stage.System.ByServiceManager <- true
    Assert.Equal(2, stage.Run [ "frobnicate" ])
    Assert.Empty stage.Console.Out
    Assert.Empty stage.Runs

    Assert.Equal<string list>(
        [ "UplinkAutoSwitch.exe: unknown command 'frobnicate'"
          "Usage: UplinkAutoSwitch.exe --help" ],
        stage.Console.Err
    )

[<Fact>]
let ``a wrong option of the service command line keeps the controller from starting, also under the Service Control Manager`` () =
    let stage = Stage()
    stage.System.ByServiceManager <- true
    Assert.Equal(2, stage.Run [ "service"; "--allow-user"; "alice" ])
    Assert.Equal(2, stage.Run [ "service"; "--verbose" ])
    Assert.Empty stage.Runs

    // Nobody reads the standard error of a service: the reason goes where the log is.
    Assert.Equal<string list>(
        [ "The command line of the service is not valid (--allow-user: 'alice' is not a SID (S-1-...)). The service does not start."
          "The command line of the service is not valid (unknown option '--verbose'). The service does not start." ],
        stage.StartFailures
    )

[<Fact>]
let ``a wrong command line typed by hand leaves nothing in the log`` () =
    let stage = Stage()
    Assert.Equal(2, stage.Run [ "service"; "--verbose" ])
    Assert.Empty stage.StartFailures

// ---- the other commands reach their code ---------------------------------------------------

[<Fact>]
let ``install, uninstall and check are dispatched`` () =
    let stage = Stage()
    stage.System.Elevated <- false
    Assert.Equal(2, stage.Run [ "install"; "--allow-user"; userOne ])
    Assert.Contains("'install' needs an elevated (administrator) prompt", stage.Console.ErrText)
    Assert.Equal(2, stage.Run [ "uninstall" ])
    Assert.Contains("'uninstall' needs an elevated (administrator) prompt", stage.Console.ErrText)
    // check needs no elevation; with nothing registered it ends with an error.
    Assert.Equal(1, stage.Run [ "check" ])
    Assert.Contains("is not registered", stage.Console.OutText)
    Assert.Empty stage.System.Calls
    Assert.Empty stage.Runs

[<Fact>]
let ``a client command is dispatched with its options`` () =
    within 30.0 (fun scope ->
        let pipeName, handler = startFakeService scope (fun _ -> Response.ok "paused.")
        let stage = Stage()
        Assert.Equal(0, stage.Run [ "pause"; "--json"; "--pipe"; pipeName; "--timeout"; "10" ])
        Assert.Equal<string list>([ Protocol.encodeResponse (Response.ok "paused.") ], stage.Console.Out)
        Assert.Equal<Request list>([ Pause ], handler.Requests))
