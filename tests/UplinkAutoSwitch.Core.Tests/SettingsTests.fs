/// The built-in values of DESIGN.md, section 4, what a configuration has to add to them, and
/// what makes a configuration unusable.
module UplinkAutoSwitch.Core.Tests.SettingsTests

open System
open Xunit
open UplinkAutoSwitch

let private builtIn: Settings = Settings.defaults

/// The built-in values plus the invented PC of the tests: a configuration that is complete.
let private defaults: Settings = TestSettings.settings

[<Fact>]
let ``the built-in values are those of section 4, and none of them names a connection, a network or a device`` () =
    Assert.Equal("", builtIn.UsbAdapter)
    Assert.Equal("", builtIn.WifiAdapter)
    Assert.Equal("", builtIn.PrivateAdapter)
    Assert.Equal("", builtIn.HomeSsid)
    Assert.Equal("", builtIn.WifiDeviceInstanceId)
    Assert.Equal(2.0, builtIn.TickSeconds)
    Assert.Equal(15.0, builtIn.ConnectIntervalSeconds)
    Assert.Equal(10.0, builtIn.EnableDelaySeconds)
    Assert.Equal(180.0, builtIn.UplinkSwitchDelaySeconds)
    Assert.Equal(180.0, builtIn.WifiOffDelaySeconds)
    Assert.Equal(600.0, builtIn.DisableDelaySeconds)
    Assert.Equal(120.0, builtIn.DisableUplinkDelaySeconds)
    Assert.Equal(10.0, builtIn.IcsReadIntervalSeconds)
    Assert.Equal(15.0, builtIn.ActionSpacingSeconds)
    Assert.Equal(60.0, builtIn.FailureSpacingSeconds)
    Assert.Equal(3, builtIn.MaxAttempts)
    Assert.Equal(600.0, builtIn.AttemptWindowSeconds)
    Assert.Equal(60.0, builtIn.SettleClearSeconds)
    Assert.Equal(600.0, builtIn.BootRepairUptimeSeconds)
    Assert.Equal(60.0, builtIn.BootRepairDelaySeconds)
    Assert.Equal(1800.0, builtIn.ConfirmedHoldSeconds)
    Assert.Equal(60.0, builtIn.MarkerRetrySeconds)
    Assert.Equal(20.0, builtIn.OperationTimeoutSeconds)
    Assert.False(builtIn.DisableIcsOnSystemShutdown)
    Assert.Equal(@"C:\ProgramData\AutoWiFi.log", builtIn.LegacyLogPath)
    Assert.Equal(150.0, builtIn.LegacyHeartbeatSeconds)
    Assert.Equal(30.0, builtIn.LegacyCheckIntervalSeconds)
    Assert.Equal(60.0, builtIn.StateLogIntervalSeconds)
    Assert.Equal(600.0, builtIn.IcsStateLogIntervalSeconds)
    Assert.Equal("UplinkAutoSwitch", builtIn.PipeName)
    Assert.Empty(builtIn.AllowedUserSids)

[<Fact>]
let ``the keys that describe one PC are its three connections, its home network and its Wi-Fi device`` () =
    Assert.Equal<string list>(
        [ "UsbAdapter"; "WifiAdapter"; "PrivateAdapter"; "HomeSsid"; "WifiDeviceInstanceId" ],
        Settings.machineKeys
    )

[<Fact>]
let ``the built-in values leave every machine key unset, and have nothing else wrong`` () =
    Assert.Equal<string list>(Settings.machineKeys, Settings.unset builtIn)
    Assert.Empty(Settings.validate builtIn)

[<Fact>]
let ``a configuration that names the PC is complete and valid`` () =
    Assert.Empty(Settings.unset defaults)
    Assert.Empty(Settings.validate defaults)

[<Fact>]
let ``allowed users do not make a configuration invalid`` () =
    Assert.Empty(Settings.validate { defaults with AllowedUserSids = [ "S-1-5-21-1-2-3-1001" ] })
    Assert.Empty(Settings.validate { defaults with DisableIcsOnSystemShutdown = true })

[<Fact>]
let ``a machine key that is empty or blank is unset, and unset is not a problem of the values`` () =
    let cases: (string * Settings) list =
        [ "UsbAdapter", { defaults with UsbAdapter = "" }
          "WifiAdapter", { defaults with WifiAdapter = "   " }
          "PrivateAdapter", { defaults with PrivateAdapter = "" }
          "HomeSsid", { defaults with HomeSsid = "" }
          "WifiDeviceInstanceId", { defaults with WifiDeviceInstanceId = "\t" } ]

    for key, broken in cases do
        Assert.Equal<string list>([ key ], Settings.unset broken)
        Assert.Empty(Settings.validate broken)

    // Several at once: in the order of the keys, whatever the order they were emptied in.
    Assert.Equal<string list>(
        [ "WifiAdapter"; "HomeSsid" ],
        Settings.unset { defaults with HomeSsid = null; WifiAdapter = "" }
    )

[<Fact>]
let ``an empty pipe name is a problem, reported with its key`` () =
    for blank in [ ""; "  " ] do
        Assert.Equal<string list>([ "PipeName is empty" ], Settings.validate { defaults with PipeName = blank })

    // The pipe name has a built-in value: it is never one of the unset keys.
    Assert.Empty(Settings.unset { defaults with PipeName = "" })

[<Fact>]
let ``the three connections must be different, ignoring case as Windows does`` () =
    // The only thing wrong in these configurations is that two connections have the same name.
    let same (problems: string list) : bool = problems.Length = 1

    Assert.True(same (Settings.validate { defaults with WifiAdapter = defaults.UsbAdapter }))
    Assert.True(same (Settings.validate { defaults with PrivateAdapter = defaults.UsbAdapter }))
    Assert.True(same (Settings.validate { defaults with PrivateAdapter = defaults.WifiAdapter }))
    Assert.True(same (Settings.validate { defaults with PrivateAdapter = "ETHERNET_upLINK" }))
    Assert.True(same (Settings.validate { defaults with WifiAdapter = "wi-fi 9"; PrivateAdapter = "WI-FI 9" }))
    Assert.False(same (Settings.validate { defaults with WifiAdapter = "Wi-Fi 3" }))
    // Two connections that are named count even while the third is not; connections that are
    // not named are not "the same connection".
    Assert.True(same (Settings.validate { builtIn with UsbAdapter = "Cable"; PrivateAdapter = "CABLE" }))
    Assert.Empty(Settings.validate { builtIn with UsbAdapter = "Cable" })

[<Fact>]
let ``every time must be greater than zero`` () =
    let cases: (string * (float -> Settings)) list =
        [ "TickSeconds", (fun value -> { defaults with TickSeconds = value })
          "ConnectIntervalSeconds", (fun value -> { defaults with ConnectIntervalSeconds = value })
          "EnableDelaySeconds", (fun value -> { defaults with EnableDelaySeconds = value })
          "UplinkSwitchDelaySeconds", (fun value -> { defaults with UplinkSwitchDelaySeconds = value })
          "WifiOffDelaySeconds", (fun value -> { defaults with WifiOffDelaySeconds = value })
          "DisableDelaySeconds", (fun value -> { defaults with DisableDelaySeconds = value })
          "DisableUplinkDelaySeconds", (fun value -> { defaults with DisableUplinkDelaySeconds = value })
          "IcsReadIntervalSeconds", (fun value -> { defaults with IcsReadIntervalSeconds = value })
          "ActionSpacingSeconds", (fun value -> { defaults with ActionSpacingSeconds = value })
          "FailureSpacingSeconds", (fun value -> { defaults with FailureSpacingSeconds = value })
          "AttemptWindowSeconds", (fun value -> { defaults with AttemptWindowSeconds = value })
          "SettleClearSeconds", (fun value -> { defaults with SettleClearSeconds = value })
          "BootRepairUptimeSeconds", (fun value -> { defaults with BootRepairUptimeSeconds = value })
          "BootRepairDelaySeconds", (fun value -> { defaults with BootRepairDelaySeconds = value })
          "ConfirmedHoldSeconds", (fun value -> { defaults with ConfirmedHoldSeconds = value })
          "MarkerRetrySeconds", (fun value -> { defaults with MarkerRetrySeconds = value })
          "OperationTimeoutSeconds", (fun value -> { defaults with OperationTimeoutSeconds = value })
          "LegacyHeartbeatSeconds", (fun value -> { defaults with LegacyHeartbeatSeconds = value })
          "LegacyCheckIntervalSeconds", (fun value -> { defaults with LegacyCheckIntervalSeconds = value })
          "StateLogIntervalSeconds", (fun value -> { defaults with StateLogIntervalSeconds = value })
          "IcsStateLogIntervalSeconds", (fun value -> { defaults with IcsStateLogIntervalSeconds = value }) ]

    for key, withValue in cases do
        for bad in [ 0.0; -1.0; Double.NaN ] do
            let problems = Settings.validate (withValue bad)

            Assert.True(
                (problems.Length = 1 && problems.Head.Contains(key, StringComparison.Ordinal)),
                sprintf "%s = %g: %A" key bad problems
            )

        Assert.Empty(Settings.validate (withValue 0.5))

[<Fact>]
let ``MaxAttempts must be at least one`` () =
    for bad in [ 0; -3 ] do
        let problems = Settings.validate { defaults with MaxAttempts = bad }

        Assert.True(
            (problems.Length = 1 && problems.Head.Contains("MaxAttempts", StringComparison.Ordinal)),
            sprintf "MaxAttempts = %d: %A" bad problems
        )

    Assert.Empty(Settings.validate { defaults with MaxAttempts = 1 })

[<Fact>]
let ``every problem is reported, not only the first, and so is every key that is unset`` () =
    let broken =
        { defaults with
            UsbAdapter = ""
            HomeSsid = ""
            TickSeconds = 0.0
            ConfirmedHoldSeconds = -5.0
            MaxAttempts = 0 }

    Assert.Equal(3, (Settings.validate broken).Length)
    Assert.Equal<string list>([ "UsbAdapter"; "HomeSsid" ], Settings.unset broken)
