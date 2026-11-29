/// appsettings.json: built-in values, every key, and everything that must keep the service from
/// starting.
module UplinkAutoSwitch.App.Tests.ConfigTests

open System
open System.IO
open Microsoft.FSharp.Reflection
open Xunit
open UplinkAutoSwitch
open UplinkAutoSwitch.App
open UplinkAutoSwitch.App.Tests.Support

let private baseDirectory = @"C:\Program Files\UplinkAutoSwitch"

let private parsed (json: string) : AppConfig =
    match Config.parse baseDirectory json with
    | Ok config -> config
    | Error problems -> failwithf "refused: %s" (String.Join("; ", problems))

let private problems (json: string) : string list =
    match Config.parse baseDirectory json with
    | Ok config -> failwithf "accepted: %A" config
    | Error found -> found

/// The file with only this text inside the section.
let private section (body: string) : string =
    sprintf "{ \"UplinkAutoSwitch\": { %s } }" body

let private fieldNames: string list =
    FSharpType.GetRecordFields typeof<Settings>
    |> Array.map (fun field -> field.Name)
    |> List.ofArray

let private fieldValues (settings: Settings) : obj list =
    FSharpValue.GetRecordFields settings |> List.ofArray

// ---- built-in values -----------------------------------------------------------------------

[<Fact>]
let ``without a file the configuration is the built-in one, which does not name the PC`` () =
    use folder = new TestFolder()

    match Config.load folder.Path with
    | Ok config ->
        Assert.Equal(Settings.defaults, config.Settings)
        Assert.Equal(AppConfig.defaultLogDirectory (), config.LogDirectory)
        Assert.False config.LogDirectoryConfigured
        Assert.Equal(None, config.File)

        // Enough for the commands that talk to a running service, not for the service itself.
        Assert.Equal(
            Some(
                sprintf
                    "The configuration %s\\appsettings.json is not there, and UsbAdapter, WifiAdapter, PrivateAdapter, HomeSsid and WifiDeviceInstanceId have no built-in value: copy appsettings.sample.json to appsettings.json and set them."
                    folder.Path
            ),
            AppConfig.incomplete folder.Path config
        )
    | Error problem -> failwith problem

[<Fact>]
let ``a file that leaves machine keys out is read, and what it leaves out is named`` () =
    use folder = new TestFolder()

    let path =
        folder.File(
            "appsettings.json",
            section "\"UsbAdapter\": \"Cable\", \"WifiAdapter\": \"Radio\", \"PrivateAdapter\": \"Inside\""
        )

    match Config.load folder.Path with
    | Ok config ->
        Assert.Equal("Cable", config.Settings.UsbAdapter)

        Assert.Equal(
            Some(
                sprintf
                    "The configuration %s does not set HomeSsid and WifiDeviceInstanceId, which have no built-in value (appsettings.sample.json shows every key)."
                    path
            ),
            AppConfig.incomplete folder.Path config
        )
    | Error problem -> failwith problem

[<Fact>]
let ``one machine key left out is named alone, and an empty text is the same as leaving it out`` () =
    let config =
        { parsed (
              section
                  "\"UsbAdapter\": \"Cable\", \"WifiAdapter\": \"Radio\", \"PrivateAdapter\": \"Inside\", \"HomeSsid\": \"  \", \"WifiDeviceInstanceId\": \"PCI\\\\X\""
          ) with
            File = Some @"C:\Program Files\UplinkAutoSwitch\appsettings.json" }

    Assert.Equal(
        Some
            "The configuration C:\\Program Files\\UplinkAutoSwitch\\appsettings.json does not set HomeSsid, which has no built-in value (appsettings.sample.json shows every key).",
        AppConfig.incomplete baseDirectory config
    )

    Assert.Equal(
        Some
            "The configuration C:\\Program Files\\UplinkAutoSwitch\\appsettings.json is not there, and HomeSsid has no built-in value: copy appsettings.sample.json to appsettings.json and set it.",
        AppConfig.incomplete baseDirectory { config with File = None }
    )

[<Fact>]
let ``a configuration that names the three connections, the network and the device is complete`` () =
    Assert.Equal(None, AppConfig.incomplete baseDirectory (testConfig ()))

    let fromFile =
        parsed (
            section
                "\"UsbAdapter\": \"Cable\", \"WifiAdapter\": \"Radio\", \"PrivateAdapter\": \"Inside\", \"HomeSsid\": \"Home\", \"WifiDeviceInstanceId\": \"PCI\\\\X\""
        )

    Assert.Equal(None, AppConfig.incomplete baseDirectory fromFile)

[<Fact>]
let ``the built-in log is UplinkAutoSwitch.log in the logs folder under ProgramData`` () =
    let programData =
        Environment.GetFolderPath Environment.SpecialFolder.CommonApplicationData

    let config = AppConfig.defaults ()
    Assert.Equal(Path.Combine(programData, "UplinkAutoSwitch", "logs"), config.LogDirectory)
    Assert.Equal(Path.Combine(programData, "UplinkAutoSwitch", "logs", "UplinkAutoSwitch.log"), AppConfig.logFile config)
    Assert.Equal(Path.Combine(programData, "UplinkAutoSwitch"), AppConfig.stateDirectory ())

[<Fact>]
let ``an empty object and an empty section keep every built-in value`` () =
    for json in [ "{}"; "{ \"UplinkAutoSwitch\": {} }" ] do
        let config = parsed json
        Assert.Equal(Settings.defaults, config.Settings)
        Assert.Equal(AppConfig.defaultLogDirectory (), config.LogDirectory)
        Assert.False config.LogDirectoryConfigured

// ---- every key -----------------------------------------------------------------------------

[<Fact>]
let ``the section has one key for every field of the settings, with the same name and order`` () =
    Assert.Equal<string list>(fieldNames, Config.keys)

[<Fact>]
let ``every key overridden gives exactly those settings`` () =
    let json =
        """
        {
          "UplinkAutoSwitch": {
            "UsbAdapter": "Cable",
            "WifiAdapter": "Radio",
            "PrivateAdapter": "Inside",
            "HomeSsid": "Home",
            "WifiDeviceInstanceId": "PCI\\VEN_1&DEV_2\\3",
            "TickSeconds": 1.5,
            "ConnectIntervalSeconds": 16,
            "EnableDelaySeconds": 11,
            "UplinkSwitchDelaySeconds": 181,
            "WifiOffDelaySeconds": 182,
            "DisableDelaySeconds": 601,
            "DisableUplinkDelaySeconds": 121,
            "IcsReadIntervalSeconds": 12,
            "ActionSpacingSeconds": 17,
            "FailureSpacingSeconds": 61,
            "MaxAttempts": 4,
            "AttemptWindowSeconds": 602,
            "SettleClearSeconds": 62,
            "BootRepairUptimeSeconds": 603,
            "BootRepairDelaySeconds": 63,
            "ConfirmedHoldSeconds": 1801,
            "MarkerRetrySeconds": 64,
            "OperationTimeoutSeconds": 21,
            "DisableIcsOnSystemShutdown": true,
            "LegacyLogPath": "D:\\old.log",
            "LegacyHeartbeatSeconds": 151,
            "LegacyCheckIntervalSeconds": 31,
            "StateLogIntervalSeconds": 65,
            "IcsStateLogIntervalSeconds": 604,
            "PipeName": "OtherPipe",
            "AllowedUserSids": [ "S-1-5-21-1111111111-2222222222-3333333333-1001", "S-1-5-21-1111111111-2222222222-3333333333-1002" ],
            "ProbeEnabled": true,
            "ProbeTargets": [ "9.9.9.9:53" ],
            "ProbeIntervalSeconds": 12,
            "ProbeTimeoutSeconds": 4,
            "ProbeFailCount": 4,
            "ProbeRecoverCount": 5,
            "DemotedMetric": 8000
          },
          "LogDirectory": "D:\\Logs\\Uplink"
        }
        """

    let expected: Settings =
        { UsbAdapter = "Cable"
          WifiAdapter = "Radio"
          PrivateAdapter = "Inside"
          HomeSsid = "Home"
          WifiDeviceInstanceId = @"PCI\VEN_1&DEV_2\3"
          TickSeconds = 1.5
          ConnectIntervalSeconds = 16.0
          EnableDelaySeconds = 11.0
          UplinkSwitchDelaySeconds = 181.0
          WifiOffDelaySeconds = 182.0
          DisableDelaySeconds = 601.0
          DisableUplinkDelaySeconds = 121.0
          IcsReadIntervalSeconds = 12.0
          ActionSpacingSeconds = 17.0
          FailureSpacingSeconds = 61.0
          MaxAttempts = 4
          AttemptWindowSeconds = 602.0
          SettleClearSeconds = 62.0
          BootRepairUptimeSeconds = 603.0
          BootRepairDelaySeconds = 63.0
          ConfirmedHoldSeconds = 1801.0
          MarkerRetrySeconds = 64.0
          OperationTimeoutSeconds = 21.0
          DisableIcsOnSystemShutdown = true
          LegacyLogPath = @"D:\old.log"
          LegacyHeartbeatSeconds = 151.0
          LegacyCheckIntervalSeconds = 31.0
          StateLogIntervalSeconds = 65.0
          IcsStateLogIntervalSeconds = 604.0
          PipeName = "OtherPipe"
          AllowedUserSids = [ userOne; userTwo ]
          ProbeEnabled = true
          ProbeTargets = [ "9.9.9.9:53" ]
          ProbeIntervalSeconds = 12.0
          ProbeTimeoutSeconds = 4.0
          ProbeFailCount = 4
          ProbeRecoverCount = 5
          DemotedMetric = 8000 }

    let config = parsed json
    Assert.Equal(expected, config.Settings)
    Assert.Equal(@"D:\Logs\Uplink", config.LogDirectory)
    Assert.True config.LogDirectoryConfigured

    // No field of the expected settings was left at its built-in value by mistake.
    for name, before, after in List.zip3 fieldNames (fieldValues Settings.defaults) (fieldValues expected) do
        Assert.False(before.Equals after, sprintf "%s is not overridden by this test" name)

[<Fact>]
let ``one key alone changes its field and no other`` () =
    let samples =
        [ "UsbAdapter", "\"Cable\""
          "WifiAdapter", "\"Radio\""
          "PrivateAdapter", "\"Inside\""
          "HomeSsid", "\"Home\""
          "WifiDeviceInstanceId", "\"PCI\\\\X\""
          "MaxAttempts", "7"
          "DisableIcsOnSystemShutdown", "true"
          "LegacyLogPath", "\"D:\\\\old.log\""
          "PipeName", "\"OtherPipe\""
          "AllowedUserSids", sprintf "[\"%s\"]" userOne
          "ProbeEnabled", "true"
          "ProbeTargets", "[\"9.9.9.9:53\"]"
          // Less than ProbeIntervalSeconds, as the settings ask.
          "ProbeTimeoutSeconds", "2.5"
          "ProbeFailCount", "7"
          "ProbeRecoverCount", "7"
          "DemotedMetric", "7000" ]
        |> Map.ofList

    for key in Config.keys do
        // Every key that is not listed above is a number of seconds.
        let value = samples |> Map.tryFind key |> Option.defaultValue "1234.5"
        let config = parsed (section (sprintf "\"%s\": %s" key value))

        for name, before, after in List.zip3 fieldNames (fieldValues Settings.defaults) (fieldValues config.Settings) do
            if name = key then
                Assert.False(before.Equals after, sprintf "%s did not change" name)
            else
                Assert.True(before.Equals after, sprintf "%s changed with %s" name key)

[<Fact>]
let ``whole numbers and decimals are both seconds`` () =
    Assert.Equal(3.0, (parsed (section "\"TickSeconds\": 3")).Settings.TickSeconds)
    Assert.Equal(0.25, (parsed (section "\"TickSeconds\": 0.25")).Settings.TickSeconds)
    Assert.Equal(2000.0, (parsed (section "\"TickSeconds\": 2e3")).Settings.TickSeconds)

[<Fact>]
let ``comments and a comma after the last entry are accepted`` () =
    let json =
        """
        {
          // the home network
          "UplinkAutoSwitch": {
            "HomeSsid": "Other", /* inline */
          },
        }
        """

    Assert.Equal("Other", (parsed json).Settings.HomeSsid)

[<Fact>]
let ``the allowed users are written in their canonical form, each once`` () =
    let config = parsed (section "\"AllowedUserSids\": [ \"s-1-5-18\", \"S-1-5-18\", \" S-1-5-32-544 \" ]")
    Assert.Equal<string list>([ "S-1-5-18"; "S-1-5-32-544" ], config.Settings.AllowedUserSids)

// ---- what is refused -----------------------------------------------------------------------

[<Fact>]
let ``an unknown key in the section is an error that names it`` () =
    Assert.Equal<string list>([ "unknown key \"TickSecond\" in \"UplinkAutoSwitch\"" ], problems (section "\"TickSecond\": 2"))

[<Fact>]
let ``a key that differs only in case is unknown, and the error gives the right spelling`` () =
    Assert.Equal<string list>(
        [ "unknown key \"tickseconds\" in \"UplinkAutoSwitch\" (the key is \"TickSeconds\": upper and lower case count)" ],
        problems (section "\"tickseconds\": 2")
    )

[<Fact>]
let ``an unknown key next to the section is an error`` () =
    Assert.Equal<string list>(
        [ "unknown key \"Logging\" (the file may contain \"UplinkAutoSwitch\" and \"LogDirectory\")" ],
        problems "{ \"Logging\": { \"LogLevel\": \"Debug\" } }"
    )

    // LogDirectory belongs next to the section, not inside it.
    Assert.Contains("unknown key \"LogDirectory\" in \"UplinkAutoSwitch\"", problems (section "\"LogDirectory\": \"D:\\\\Logs\""))

[<Fact>]
let ``a value of the wrong type is an error that says what was expected and what was found`` () =
    let one (body: string) : string =
        match problems (section body) with
        | [ problem ] -> problem
        | other -> failwithf "expected one problem, got %A" other

    Assert.Equal("TickSeconds must be a number of seconds (without quotes), found a text", one "\"TickSeconds\": \"2\"")
    Assert.Equal("TickSeconds must be a number of seconds (without quotes), found true or false", one "\"TickSeconds\": true")
    Assert.Equal("TickSeconds must be a number of seconds (without quotes), found null", one "\"TickSeconds\": null")
    Assert.Equal("UsbAdapter must be a text (in double quotes), found a number", one "\"UsbAdapter\": 5")
    Assert.Equal("UsbAdapter must be a text (in double quotes), found a list", one "\"UsbAdapter\": [\"a\"]")
    Assert.Equal("MaxAttempts must be a whole number (without quotes), found a text", one "\"MaxAttempts\": \"3\"")
    Assert.Equal("MaxAttempts must be a whole number", one "\"MaxAttempts\": 2.5")
    Assert.Equal("MaxAttempts must be a whole number", one "\"MaxAttempts\": 99999999999")

    Assert.Equal(
        "DisableIcsOnSystemShutdown must be true or false (without quotes), found a text",
        one "\"DisableIcsOnSystemShutdown\": \"true\""
    )

    Assert.Equal(
        "DisableIcsOnSystemShutdown must be true or false (without quotes), found a number",
        one "\"DisableIcsOnSystemShutdown\": 1"
    )

    Assert.Equal(
        "AllowedUserSids must be a list of texts ([\"...\", \"...\"]), found a text",
        one (sprintf "\"AllowedUserSids\": \"%s\"" userOne)
    )

    Assert.Equal("AllowedUserSids must be a list of texts, found a number in it", one "\"AllowedUserSids\": [ 5 ]")
    Assert.Equal("TickSeconds is not a usable number", one "\"TickSeconds\": 1e999")

[<Fact>]
let ``the section and the log folder must have the right type too`` () =
    Assert.Equal<string list>(
        [ "\"UplinkAutoSwitch\" must be an object ({ ... }), found a text" ],
        problems "{ \"UplinkAutoSwitch\": \"x\" }"
    )

    Assert.Equal<string list>(
        [ "LogDirectory must be a text (in double quotes), found a number" ],
        problems "{ \"LogDirectory\": 5 }"
    )

    Assert.Equal<string list>([ "the file must contain one JSON object, found a list" ], problems "[]")

[<Fact>]
let ``values that the settings reject are errors`` () =
    Assert.Equal<string list>([ "TickSeconds must be greater than zero" ], problems (section "\"TickSeconds\": 0"))
    Assert.Equal<string list>([ "EnableDelaySeconds must be greater than zero" ], problems (section "\"EnableDelaySeconds\": -5"))
    Assert.Equal<string list>([ "MaxAttempts must be at least 1" ], problems (section "\"MaxAttempts\": 0"))
    Assert.Equal<string list>([ "PipeName is empty" ], problems (section "\"PipeName\": \" \""))

    Assert.Equal<string list>(
        [ "UsbAdapter, WifiAdapter and PrivateAdapter must be three different connections" ],
        problems (section "\"UsbAdapter\": \"Ethernet_Uplink\", \"WifiAdapter\": \"ETHERNET_uplink\"")
    )

    // A machine key that is empty is not a wrong value: it is a key that is not set, and what
    // that means is said by AppConfig.incomplete.
    Assert.Equal("", (parsed (section "\"HomeSsid\": \"\"")).Settings.HomeSsid)

    Assert.Equal<string list>(
        [ "PipeName must be a plain name, without a path" ],
        problems (section "\"PipeName\": \"\\\\\\\\.\\\\pipe\\\\x\"")
    )

[<Fact>]
let ``an allowed user that is not a SID is an error`` () =
    Assert.Equal<string list>(
        [ "AllowedUserSids: 'alice' is not a SID (S-1-...)" ],
        problems (section "\"AllowedUserSids\": [ \"alice\" ]")
    )

    // An SDDL alias (Everyone) must not slip in.
    Assert.Equal<string list>(
        [ "AllowedUserSids: 'WD' is not a SID (S-1-...)" ],
        problems (section "\"AllowedUserSids\": [ \"WD\" ]")
    )

[<Fact>]
let ``everything that is wrong is reported, not only the first thing`` () =
    let found =
        problems
            """
            {
              "UplinkAutoSwitch": { "TickSeconds": "fast", "MaxAttempts": 0, "Nonsense": 1 },
              "LogDirectory": "",
              "Extra": true
            }
            """

    Assert.Equal<string list>(
        [ "TickSeconds must be a number of seconds (without quotes), found a text"
          "unknown key \"Nonsense\" in \"UplinkAutoSwitch\""
          "LogDirectory is empty"
          "unknown key \"Extra\" (the file may contain \"UplinkAutoSwitch\" and \"LogDirectory\")"
          "MaxAttempts must be at least 1" ],
        found
    )

[<Fact>]
let ``a key that appears twice is an error`` () =
    Assert.Equal<string list>(
        [ "TickSeconds appears more than once" ],
        problems (section "\"TickSeconds\": 2, \"TickSeconds\": 3")
    )

    Assert.Equal<string list>(
        [ "\"UplinkAutoSwitch\" appears more than once" ],
        problems "{ \"UplinkAutoSwitch\": {}, \"UplinkAutoSwitch\": {} }"
    )

[<Fact>]
let ``a file that is not JSON is an error`` () =
    for text in [ ""; "   "; "{"; "UplinkAutoSwitch"; "{ \"UplinkAutoSwitch\": { \"TickSeconds\": } }" ] do
        match problems text with
        | [ problem ] -> Assert.StartsWith("not valid JSON: ", problem)
        | other -> failwithf "expected one problem for '%s', got %A" text other

    Assert.StartsWith("not valid JSON: ", List.head (problems null))

// ---- the log folder ------------------------------------------------------------------------

[<Fact>]
let ``the log folder may be a full path, a path with an environment variable, or a path relative to the executable`` () =
    let directory (value: string) : AppConfig =
        parsed (sprintf "{ \"LogDirectory\": \"%s\" }" (value.Replace("\\", "\\\\")))

    Assert.Equal(@"D:\Logs", (directory @"D:\Logs").LogDirectory)
    Assert.Equal(@"D:\Logs", (directory @"D:\Logs\").LogDirectory)
    Assert.Equal(@"D:\Logs", (directory @"D:\Other\..\Logs").LogDirectory)

    let programData =
        Environment.GetFolderPath Environment.SpecialFolder.CommonApplicationData

    Assert.Equal(Path.Combine(programData, "Uplink", "logs"), (directory @"%ProgramData%\Uplink\logs").LogDirectory)
    // Never the current directory: a service starts in System32.
    Assert.Equal(Path.Combine(baseDirectory, "logs"), (directory "logs").LogDirectory)
    Assert.True (directory "logs").LogDirectoryConfigured

[<Fact>]
let ``naming the built-in log folder is the same as not naming one`` () =
    let config =
        parsed "{ \"LogDirectory\": \"%ProgramData%\\\\UplinkAutoSwitch\\\\logs\" }"

    Assert.Equal(AppConfig.defaultLogDirectory (), config.LogDirectory)
    Assert.False config.LogDirectoryConfigured

[<Fact>]
let ``a log folder that cannot be resolved is an error`` () =
    Assert.Equal<string list>([ "LogDirectory is empty" ], problems "{ \"LogDirectory\": \"  \" }")

    Assert.Equal<string list>(
        [ "LogDirectory: '%NoSuchVariableForUplinkTests%\\logs' names an environment variable that is not defined" ],
        problems "{ \"LogDirectory\": \"%NoSuchVariableForUplinkTests%\\\\logs\" }"
    )

    // Rooted without a drive, or relative to a drive: where it lands would depend on the
    // current directory.
    for value in [ "\\\\logs"; "C:logs" ] do
        match problems (sprintf "{ \"LogDirectory\": \"%s\" }" value) with
        | [ problem ] -> Assert.Contains("must be a full path (C:\\...) or a path relative to the executable", problem)
        | other -> failwithf "expected one problem, got %A" other

// ---- the file ------------------------------------------------------------------------------

[<Fact>]
let ``a valid file is loaded and remembered as the source`` () =
    use folder = new TestFolder()
    let path = folder.File("appsettings.json", section "\"HomeSsid\": \"FromFile\", \"TickSeconds\": 5")

    match Config.load folder.Path with
    | Ok config ->
        Assert.Equal("FromFile", config.Settings.HomeSsid)
        Assert.Equal(5.0, config.Settings.TickSeconds)
        Assert.Equal(Settings.defaults.UsbAdapter, config.Settings.UsbAdapter)
        Assert.Equal(Some path, config.File)
    | Error problem -> failwith problem

[<Fact>]
let ``a file with a byte order mark is read`` () =
    use folder = new TestFolder()
    let path = Path.Combine(folder.Path, "appsettings.json")
    File.WriteAllText(path, section "\"HomeSsid\": \"WithMark\"", Text.UTF8Encoding(true))

    match Config.load folder.Path with
    | Ok config -> Assert.Equal("WithMark", config.Settings.HomeSsid)
    | Error problem -> failwith problem

[<Fact>]
let ``a relative log folder in the file is relative to the folder of the file`` () =
    use folder = new TestFolder()
    folder.File("appsettings.json", "{ \"LogDirectory\": \"mylogs\" }") |> ignore

    match Config.load folder.Path with
    | Ok config -> Assert.Equal(Path.Combine(folder.Path, "mylogs"), config.LogDirectory)
    | Error problem -> failwith problem

[<Fact>]
let ``an invalid file is one error line that names the file and everything wrong in it`` () =
    use folder = new TestFolder()
    let path = folder.File("appsettings.json", section "\"TickSeconds\": 0, \"Nonsense\": 1")

    match Config.load folder.Path with
    | Ok config -> failwithf "accepted: %A" config
    | Error problem ->
        Assert.Equal(
            sprintf
                "The configuration %s is not valid: unknown key \"Nonsense\" in \"UplinkAutoSwitch\"; TickSeconds must be greater than zero."
                path,
            problem
        )

// ---- what is shipped -----------------------------------------------------------------------

let private samplePath: string =
    Path.Combine(AppContext.BaseDirectory, AppConfig.SampleFileName)

[<Fact>]
let ``the sample that is shipped is valid: a placeholder for every machine key, the built-in value for every other`` () =
    Assert.Equal("appsettings.sample.json", AppConfig.SampleFileName)
    let config = parsed (File.ReadAllText samplePath)
    // Complete, so that it shows what the file of a PC looks like.
    Assert.Empty(Settings.unset config.Settings)
    Assert.Equal(None, AppConfig.incomplete baseDirectory config)

    // Apart from the five keys that describe a PC, the values are exactly the built-in ones.
    let withoutThePc =
        { config.Settings with
            UsbAdapter = ""
            WifiAdapter = ""
            PrivateAdapter = ""
            HomeSsid = ""
            WifiDeviceInstanceId = "" }

    Assert.Equal(Settings.defaults, withoutThePc)
    Assert.Equal(AppConfig.defaultLogDirectory (), config.LogDirectory)
    Assert.False config.LogDirectoryConfigured

[<Fact>]
let ``the sample that is shipped shows every key`` () =
    let text = File.ReadAllText samplePath

    for key in Config.keys @ [ AppConfig.LogDirectoryKey; AppConfig.Section ] do
        Assert.Contains(sprintf "\"%s\":" key, text)

[<Fact>]
let ``no appsettings.json is shipped: an update must not overwrite the one of the owner`` () =
    Assert.True(File.Exists samplePath, samplePath)
    Assert.False(File.Exists(Path.Combine(AppContext.BaseDirectory, "appsettings.json")))
