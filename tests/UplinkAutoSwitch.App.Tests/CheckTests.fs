/// check: one OK, WARNING or ERROR line for each thing it looks at, with every kind of problem,
/// and the exit code. Against a system that records: check must change nothing.
module UplinkAutoSwitch.App.Tests.CheckTests

open System
open System.IO
open Xunit
open UplinkAutoSwitch
open UplinkAutoSwitch.App
open UplinkAutoSwitch.App.Tests.Support

let private folder = @"C:\Program Files\UplinkAutoSwitch"
let private exe = @"C:\Program Files\UplinkAutoSwitch\UplinkAutoSwitch.exe"
let private logFolder = AppConfig.defaultLogDirectory ()
let private commandLine = CommandLine.serviceCommandLine exe [ userOne ]

/// A system in which everything is as install leaves it.
let private healthy () : FakeSystem =
    let system = FakeSystem()
    system.Elevated <- false
    system.Service <- Some(registeredService commandLine ServiceState.Running)
    system

let private check (system: FakeSystem) (config: Result<AppConfig, string>) : int * string list =
    let console = TestConsole()

    let env =
        { testEnvironment system console with
            LoadConfig = (fun () -> config) }

    let code = Check.run env
    Assert.Empty console.Err
    // Read-only: nothing that changes the system was asked of it.
    Assert.Empty system.Calls
    code, console.Out

/// The configuration of a PC where install has run: complete, read from appsettings.json.
let private defaults: Result<AppConfig, string> =
    Ok
        { testConfig () with
            File = Some(Path.Combine(folder, "appsettings.json")) }

/// The line about one topic.
let private lineOf (topic: string) (lines: string list) : string =
    lines |> List.find (fun line -> line.Substring(8).StartsWith(topic + ": "))

[<Fact>]
let ``everything as install leaves it: every line is OK and the exit code is 0`` () =
    let code, lines = check (healthy ()) defaults
    Assert.Equal(0, code)

    Assert.Equal<string list>(
        [ sprintf "OK      configuration: %s\\appsettings.json is valid" folder
          sprintf "OK      executable folder: %s can be changed by SYSTEM and administrators only" folder
          sprintf "OK      log folder: %s can be changed by SYSTEM and administrators only" logFolder
          sprintf "OK      service: UplinkAutoSwitch is registered (%s)" ServiceIdentity.DisplayName
          "OK      start type: automatic, not delayed"
          "OK      account: LocalSystem"
          sprintf "OK      binPath: %s" commandLine
          sprintf "OK      allowed users: %s (TEST\\1001)" userOne
          "OK      failure actions: restart after 20000 ms (failure count reset after 86400 s)"
          "OK      service state: running (process 4321)"
          "OK      legacy controller: not active (C:\\ProgramData\\AutoWiFi.log was not written in the last 150 s)" ],
        lines
    )

[<Fact>]
let ``check needs no elevation`` () =
    let system = healthy ()
    system.Elevated <- false
    Assert.Equal(0, fst (check system defaults))

[<Fact>]
let ``a configuration file that is valid is named`` () =
    let code, lines = check (healthy ()) defaults
    Assert.Equal(0, code)
    Assert.Equal(sprintf "OK      configuration: %s\\appsettings.json is valid" folder, lineOf "configuration" lines)

[<Fact>]
let ``without a configuration file nothing names the PC: an ERROR that says what to do, and the other checks go on`` () =
    // What Config.load gives when appsettings.json is not there.
    let code, lines = check (healthy ()) (Ok(AppConfig.defaults ()))
    Assert.Equal(1, code)

    Assert.Equal(
        sprintf
            "ERROR   configuration: The configuration %s\\appsettings.json is not there, and UsbAdapter, WifiAdapter, PrivateAdapter, HomeSsid and WifiDeviceInstanceId have no built-in value: copy appsettings.sample.json to appsettings.json and set them."
            folder,
        lineOf "configuration" lines
    )

    Assert.Equal(11, lines.Length)
    Assert.StartsWith("OK      log folder: ", lineOf "log folder" lines)
    Assert.StartsWith("OK      service state: ", lineOf "service state" lines)
    Assert.StartsWith("OK      legacy controller: ", lineOf "legacy controller" lines)

[<Fact>]
let ``a configuration file that leaves out a key that describes the PC is an ERROR that names the key`` () =
    let path = Path.Combine(folder, "appsettings.json")

    let config =
        { testConfig () with
            Settings =
                { TestSettings.settings with
                    HomeSsid = ""
                    PipeName = "OtherPipe" }
            File = Some path }

    let code, lines = check (healthy ()) (Ok config)
    Assert.Equal(1, code)

    Assert.Equal(
        sprintf
            "ERROR   configuration: The configuration %s does not set HomeSsid, which has no built-in value (appsettings.sample.json shows every key)."
            path,
        lineOf "configuration" lines
    )

    // The other checks use what the file does say.
    Assert.Equal(11, lines.Length)

[<Fact>]
let ``a complete configuration that came from no file is not an error`` () =
    // Not something the executable meets (without a file nothing names the PC), but check does
    // not depend on where a complete configuration comes from.
    let code, lines = check (healthy ()) (Ok(testConfig ()))
    Assert.Equal(0, code)

    Assert.Equal(
        sprintf "OK      configuration: %s\\appsettings.json is not there: built-in values" folder,
        lineOf "configuration" lines
    )

[<Fact>]
let ``a configuration that is not valid is an ERROR, and the other checks go on with the built-in values`` () =
    let problem =
        sprintf "The configuration %s\\appsettings.json is not valid: unknown key \"Nonsense\" in \"UplinkAutoSwitch\"." folder

    let code, lines = check (healthy ()) (Error problem)
    Assert.Equal(1, code)
    Assert.Equal(sprintf "ERROR   configuration: %s" problem, lineOf "configuration" lines)
    Assert.Equal(11, lines.Length)
    Assert.StartsWith("OK      log folder: ", lineOf "log folder" lines)
    Assert.StartsWith("OK      legacy controller: ", lineOf "legacy controller" lines)

[<Fact>]
let ``an executable folder that users can change is an ERROR`` () =
    let system = healthy ()

    system.InstallFindings <-
        (fun checkedFolder -> [ sprintf "%s: BUILTIN\\Users can write or add files" checkedFolder ])

    let code, lines = check system defaults
    Assert.Equal(1, code)

    Assert.Equal(
        sprintf
            "ERROR   executable folder: ordinary users can change what the service runs as SYSTEM: %s: BUILTIN\\Users can write or add files"
            folder,
        lineOf "executable folder" lines
    )

[<Fact>]
let ``many findings stay on one line, the first three and how many more`` () =
    let system = healthy ()
    system.InstallFindings <- (fun _ -> [ "one"; "two"; "three"; "four"; "five" ])
    let _, lines = check system defaults

    Assert.Equal(
        "ERROR   executable folder: ordinary users can change what the service runs as SYSTEM: one; two; three; ... and 2 more",
        lineOf "executable folder" lines
    )

[<Fact>]
let ``a log folder that is missing or that users can change is an ERROR`` () =
    let system = healthy ()

    system.LogFindings <-
        (fun logFile ->
            [ sprintf "%s: does not exist (install creates the default log folder)" (Path.GetDirectoryName logFile) ])

    let code, lines = check system defaults
    Assert.Equal(1, code)

    Assert.Equal(
        sprintf "ERROR   log folder: %s: does not exist (install creates the default log folder)" logFolder,
        lineOf "log folder" lines
    )

[<Fact>]
let ``the log folder that is checked is the one of the configuration`` () =
    let system = healthy ()
    let asked = ref ""

    system.LogFindings <-
        (fun logFile ->
            asked.Value <- logFile
            [])

    let config =
        Ok
            { testConfig () with
                LogDirectory = @"D:\Logs\Uplink"
                LogDirectoryConfigured = true }

    let _, lines = check system config
    Assert.Equal(@"D:\Logs\Uplink\UplinkAutoSwitch.log", asked.Value)
    Assert.Equal(@"OK      log folder: D:\Logs\Uplink can be changed by SYSTEM and administrators only", lineOf "log folder" lines)

[<Fact>]
let ``a service that is not registered is an ERROR, and nothing is said about how it is registered`` () =
    let system = FakeSystem()
    let code, lines = check system defaults
    Assert.Equal(1, code)

    Assert.Equal<string list>(
        [ sprintf "OK      configuration: %s\\appsettings.json is valid" folder
          sprintf "OK      executable folder: %s can be changed by SYSTEM and administrators only" folder
          sprintf "OK      log folder: %s can be changed by SYSTEM and administrators only" logFolder
          "ERROR   service: UplinkAutoSwitch is not registered (UplinkAutoSwitch.exe install, from an elevated prompt)"
          "OK      legacy controller: not active (C:\\ProgramData\\AutoWiFi.log was not written in the last 150 s)" ],
        lines
    )

[<Fact>]
let ``a service that cannot be queried is an ERROR`` () =
    let system = healthy ()
    system.QueryError <- Some "OpenSCManager failed with error 5 (Access is denied.)"
    let code, lines = check system defaults
    Assert.Equal(1, code)

    Assert.Equal(
        "ERROR   service: UplinkAutoSwitch cannot be queried: OpenSCManager failed with error 5 (Access is denied.)",
        lineOf "service" lines
    )

    Assert.Equal(5, lines.Length)

let private withService (change: ServiceInfo -> ServiceInfo) : FakeSystem =
    let system = healthy ()
    system.Service <- system.Service |> Option.map change
    system

[<Fact>]
let ``a delayed start is a WARNING: the service would start two minutes after Windows`` () =
    let code, lines =
        check
            (withService (fun info ->
                { info with
                    StartType = ServiceStartType.AutomaticDelayed }))
            defaults

    Assert.Equal(0, code)

    Assert.Equal(
        "WARNING start type: automatic (delayed): the service starts about two minutes after Windows; run install again",
        lineOf "start type" lines
    )

[<Fact>]
let ``a start that is not automatic is an ERROR`` () =
    for startType, text in
        [ ServiceStartType.Manual, "manual"
          ServiceStartType.Disabled, "disabled"
          ServiceStartType.Other 0, "start type 0" ] do
        let code, lines = check (withService (fun info -> { info with StartType = startType })) defaults
        Assert.Equal(1, code)

        Assert.Equal(
            sprintf "ERROR   start type: %s: the service does not start with Windows; run install again" text,
            lineOf "start type" lines
        )

[<Fact>]
let ``an account that is not LocalSystem is an ERROR`` () =
    let code, lines =
        check
            (withService (fun info ->
                { info with
                    Account = "NT AUTHORITY\\LocalService" }))
            defaults

    Assert.Equal(1, code)

    Assert.Equal(
        "ERROR   account: NT AUTHORITY\\LocalService: the service needs LocalSystem; run install again",
        lineOf "account" lines
    )

    // The spelling of the manager does not matter.
    Assert.Equal(0, fst (check (withService (fun info -> { info with Account = "localsystem" })) defaults))

[<Fact>]
let ``a command line that is not the one of the service is an ERROR, and no users are listed`` () =
    let wrong = sprintf "\"%s\" status --json" exe
    let code, lines = check (withService (fun info -> { info with CommandLine = wrong })) defaults
    Assert.Equal(1, code)

    Assert.Equal(
        sprintf "ERROR   binPath: %s: the arguments are not 'service [--allow-user <SID>]...'" wrong,
        lineOf "binPath" lines
    )

    Assert.DoesNotContain(lines, fun line -> line.Contains "allowed users")

[<Fact>]
let ``a command line with a user that is not a SID is an ERROR`` () =
    let wrong = sprintf "\"%s\" service --allow-user alice" exe
    let code, lines = check (withService (fun info -> { info with CommandLine = wrong })) defaults
    Assert.Equal(1, code)
    Assert.Contains("--allow-user: 'alice' is not a SID (S-1-...)", lineOf "binPath" lines)

[<Fact>]
let ``a service registered with another copy of the executable is a WARNING`` () =
    let other =
        CommandLine.serviceCommandLine @"D:\Old\UplinkAutoSwitch\UplinkAutoSwitch.exe" [ userOne ]

    let code, lines = check (withService (fun info -> { info with CommandLine = other })) defaults
    Assert.Equal(0, code)

    Assert.Equal(
        sprintf "WARNING binPath: %s (this is another copy of the executable: %s)" other exe,
        lineOf "binPath" lines
    )

    Assert.StartsWith("OK      allowed users: ", lineOf "allowed users" lines)

[<Fact>]
let ``no user admitted without elevation is a WARNING: the shutdown script is not elevated`` () =
    let none = CommandLine.serviceCommandLine exe []
    let code, lines = check (withService (fun info -> { info with CommandLine = none })) defaults
    Assert.Equal(0, code)

    Assert.Equal(
        "WARNING allowed users: none: only elevated administrators reach the service, and a shutdown script runs without elevation; run install --allow-user <SID>",
        lineOf "allowed users" lines
    )

[<Fact>]
let ``the users of the configuration are admitted in addition to those of the command line`` () =
    let config =
        Ok
            { testConfig () with
                Settings =
                    { TestSettings.settings with
                        AllowedUserSids = [ userTwo; userOne ] } }

    let _, lines = check (healthy ()) config

    Assert.Equal(
        sprintf "OK      allowed users: %s (TEST\\1001), %s (TEST\\1002)" userOne userTwo,
        lineOf "allowed users" lines
    )

    // And they are enough when the command line admits nobody.
    let none = CommandLine.serviceCommandLine exe []
    let _, others = check (withService (fun info -> { info with CommandLine = none })) config

    Assert.Equal(
        sprintf "OK      allowed users: %s (TEST\\1002), %s (TEST\\1001)" userTwo userOne,
        lineOf "allowed users" others
    )

[<Fact>]
let ``missing or other failure actions are a WARNING`` () =
    let code, lines = check (withService (fun info -> { info with FailureActions = [] })) defaults
    Assert.Equal(0, code)

    Assert.Equal(
        "WARNING failure actions: none: the service is not restarted after a failure; run install again",
        lineOf "failure actions" lines
    )

    let reboot =
        withService (fun info ->
            { info with
                FailureActions =
                    [ { Kind = "reboot"
                        DelayMilliseconds = 1000 } ] })

    Assert.Equal(
        "WARNING failure actions: the first action is 'reboot', not 'restart'; run install again",
        lineOf "failure actions" (snd (check reboot defaults))
    )

[<Fact>]
let ``a stopped service is an ERROR, one that is starting or stopping a WARNING`` () =
    let state (value: ServiceState) : int * string =
        let code, lines =
            check
                (withService (fun info ->
                    { info with
                        State = value
                        ProcessId = 0 }))
                defaults

        code, lineOf "service state" lines

    Assert.Equal((1, "ERROR   service state: stopped"), state ServiceState.Stopped)
    Assert.Equal((0, "WARNING service state: starting"), state ServiceState.StartPending)
    Assert.Equal((0, "WARNING service state: stopping"), state ServiceState.StopPending)
    Assert.Equal((0, "WARNING service state: paused"), state ServiceState.Paused)

[<Fact>]
let ``a PowerShell controller that still looks active is a WARNING: the service stays passive`` () =
    let system = healthy ()
    system.LegacyActive <- true
    let code, lines = check system defaults
    Assert.Equal(0, code)

    Assert.Equal(
        "WARNING legacy controller: the PowerShell controller (v2) still looks active (C:\\ProgramData\\AutoWiFi.log was written in the last 150 s): the service stays passive",
        lineOf "legacy controller" lines
    )

[<Fact>]
let ``warnings alone do not fail the check, one error does`` () =
    let system =
        withService (fun info ->
            { info with
                StartType = ServiceStartType.AutomaticDelayed
                FailureActions = [] })

    system.LegacyActive <- true
    Assert.Equal(0, fst (check system defaults))
    system.Service <- system.Service |> Option.map (fun info -> { info with State = ServiceState.Stopped })
    Assert.Equal(1, fst (check system defaults))

[<Fact>]
let ``every line is a level padded to seven, a topic and a detail`` () =
    Assert.Equal(
        "OK      topic: detail",
        Check.text
            { Level = CheckOk
              Topic = "topic"
              Detail = "detail" }
    )

    Assert.Equal(
        "WARNING topic: detail",
        Check.text
            { Level = CheckWarning
              Topic = "topic"
              Detail = "detail" }
    )

    Assert.Equal(
        "ERROR   topic: detail",
        Check.text
            { Level = CheckError
              Topic = "topic"
              Detail = "detail" }
    )
