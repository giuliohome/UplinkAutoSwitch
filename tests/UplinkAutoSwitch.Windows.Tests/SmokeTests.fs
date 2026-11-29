module UplinkAutoSwitch.Windows.Tests.SmokeTests

open System
open System.Diagnostics
open System.IO
open System.Management
open System.Net.NetworkInformation
open System.Threading
open Microsoft.Win32
open Xunit
open UplinkAutoSwitch
open UplinkAutoSwitch.Windows
open UplinkAutoSwitch.Windows.Tests.Support

// The real ports on this PC, reads only. The tests assert what holds whatever the state of the
// PC is at the moment: that a read answers, and that it answers without throwing.
// Everything that would change the system is replaced by a function that fails the test.
//
// The reads address the three connections and the Wi-Fi device of the settings. Those of the
// tests belong to no PC, so by default every read answers that nothing is there. To read the
// real hardware of a PC instead, name it in the environment before running the tests:
//   UPLINK_SMOKE_USB_ADAPTER, UPLINK_SMOKE_WIFI_ADAPTER, UPLINK_SMOKE_PRIVATE_ADAPTER  (names)
//   UPLINK_SMOKE_WIFI_DEVICE                                                       (instance id)
// A variable that is not set keeps the name of the tests.

let private settings: Settings =
    let named (variable: string) (fallback: string) : string =
        let value = Environment.GetEnvironmentVariable variable
        if String.IsNullOrWhiteSpace value then fallback else value.Trim()

    { TestSettings.settings with
        UsbAdapter = named "UPLINK_SMOKE_USB_ADAPTER" TestSettings.UsbAdapter
        WifiAdapter = named "UPLINK_SMOKE_WIFI_ADAPTER" TestSettings.WifiAdapter
        PrivateAdapter = named "UPLINK_SMOKE_PRIVATE_ADAPTER" TestSettings.PrivateAdapter
        WifiDeviceInstanceId = named "UPLINK_SMOKE_WIFI_DEVICE" TestSettings.WifiDeviceInstanceId }

/// The composition of the service, except that enabling or disabling ICS and every device,
/// adapter, service and WLAN action fail the test, and that the markers point to a key under
/// HKCU that nothing here creates.
let private realPorts (folder: TempFolder) : IPorts =
    let readOnly: IcsSessions =
        { IcsCom.sessions (IcsNames.ofSettings settings) with
            Enable = (fun _ -> forbidden "ICS enable")
            Disable = (fun () -> forbidden "ICS disable") }

    WindowsPorts(
        settings,
        folder.File "smoke.log",
        markers = MarkerStore(RegistryHive.CurrentUser, @"Software\UplinkAutoSwitch.Tests\never-created"),
        icsSessions = readOnly,
        actions = forbiddenActions
    )
    :> IPorts

let private configuredAdapters: string list =
    [ settings.UsbAdapter; settings.WifiAdapter; settings.PrivateAdapter ]

[<Fact>]
let ``the state of the configured Wi-Fi device is read from Plug and Play`` () =
    within 60.0 (fun () ->
        use folder = new TempFolder()

        match CfgMgr.deviceState settings.WifiDeviceInstanceId with
        | Ok _ -> ()
        | Error message -> failwithf "CfgMgr.deviceState: %s" message

        match (realPorts folder).WifiDeviceState() with
        | Ok _ -> ()
        | Error message -> failwithf "WifiDeviceState: %s" message)

[<Fact>]
let ``the instance id of a device is found whatever its case`` () =
    let asConfigured = CfgMgr.deviceState settings.WifiDeviceInstanceId
    Assert.True(Result.isOk asConfigured)
    Assert.Equal(asConfigured, CfgMgr.deviceState(settings.WifiDeviceInstanceId.ToLowerInvariant()))

[<Fact>]
let ``a device that this PC does not have is not present, which is not an error`` () =
    Assert.Equal(Ok NotPresent, CfgMgr.deviceState @"PCI\VEN_FFFF&DEV_0000\UPLINKAUTOSWITCH_TEST")

[<Fact>]
let ``an instance id that Windows cannot parse is an error that names the return code`` () =
    Assert.Equal(
        Error "no-backslash-here: CM_Locate_DevNodeW -> CONFIGRET 0x1E (CR_INVALID_DEVICE_ID)",
        CfgMgr.deviceState "no-backslash-here"
    )

[<Fact>]
let ``the root of the device tree is never taken for the device asked for`` () =
    // An empty id makes Windows answer with the root, which is started and has no problem.
    Assert.Equal(Error "the device instance id is empty", CfgMgr.deviceState "")
    // The root itself, asked for by name, is a device like any other.
    Assert.Equal(Ok Enabled, CfgMgr.deviceState @"HTREE\ROOT\0")

[<Fact>]
let ``the state of the three configured connections is read without throwing`` () =
    within 60.0 (fun () ->
        use folder = new TempFolder()
        let ports = realPorts folder

        for name in configuredAdapters do
            match IpHlp.adapterState name with
            | Ok _ -> ()
            | Error message -> failwithf "IpHlp.adapterState %s: %s" name message

            // Whatever the state is, it is one of the four.
            Assert.Contains(ports.AdapterState name, [ Absent; AdminDisabled; Disconnected; Up ]))

[<Fact>]
let ``a connection that does not exist is Absent`` () =
    within 60.0 (fun () ->
        use folder = new TempFolder()
        let nobody = "UplinkAutoSwitch no such connection " + Guid.NewGuid().ToString("N")
        Assert.Equal(Ok None, IpHlp.read nobody)
        Assert.Equal(Ok Absent, IpHlp.adapterState nobody)
        Assert.Equal(Absent, (realPorts folder).AdapterState nobody)
        Assert.Equal(Absent, (realPorts folder).AdapterState "")
        Assert.Equal(Absent, (realPorts folder).AdapterState null))

[<Fact>]
let ``for every interface of this PC, Up means the same to the IP Helper read and to .NET`` () =
    // Two independent readings of the operational status. A link that changes between the two
    // reads is read again.
    within 60.0 (fun () ->
        let agree (name: string) : bool =
            let dotnetUp =
                NetworkInterface.GetAllNetworkInterfaces()
                |> Array.tryFind (fun candidate -> candidate.Name = name)
                |> Option.map (fun candidate -> candidate.OperationalStatus = OperationalStatus.Up)

            match dotnetUp, IpHlp.adapterState name with
            | Some up, Ok state -> up = (state = Up)
            // Gone in the meantime: nothing to compare.
            | None, _ -> true
            | Some _, Error message -> failwithf "IpHlp.adapterState %s: %s" name message

        let interfaces = NetworkInterface.GetAllNetworkInterfaces()
        Assert.NotEmpty interfaces

        for candidate in interfaces do
            let name = candidate.Name
            Assert.True(agree name || agree name || agree name, sprintf "the two readings of '%s' differ" name))

[<Fact>]
let ``the gateway test answers for connections that exist and for one that does not`` () =
    within 60.0 (fun () ->
        use folder = new TempFolder()
        let ports = realPorts folder

        for name in configuredAdapters do
            // true or false: both are answers.
            ports.HasIPv4Gateway name |> ignore
            Gateway.hasIPv4Gateway name |> ignore

        let nobody = "UplinkAutoSwitch no such connection " + Guid.NewGuid().ToString("N")
        Assert.False(ports.HasIPv4Gateway nobody)
        Assert.False(Gateway.hasIPv4Gateway nobody)
        Assert.False(ports.HasIPv4Gateway "")
        Assert.False(ports.HasIPv4Gateway null))

[<Fact>]
let ``a connection that is not Up has no gateway for the engine`` () =
    // A link that changes between the two reads is read again.
    within 60.0 (fun () ->
        let consistent (name: string) : bool =
            not (Gateway.hasIPv4Gateway name) || IpHlp.adapterState name = Ok Up

        for name in configuredAdapters do
            Assert.True(
                consistent name || consistent name || consistent name,
                sprintf "'%s' has a gateway but is not Up" name
            ))

[<Fact>]
let ``uptime is positive, increases, and is the tick count of Windows in seconds`` () =
    within 60.0 (fun () ->
        use folder = new TempFolder()
        let ports = realPorts folder
        let before = float Environment.TickCount64 / 1000.0
        let first = ports.Uptime()
        let after = float Environment.TickCount64 / 1000.0
        Assert.True(first > 0.0)
        Assert.InRange(first, before, after)
        Thread.Sleep 100
        let second = ports.Uptime()
        Assert.True(second > first)
        Assert.InRange(second - first, 0.05, 30.0)
        Assert.InRange(Uptime.seconds () - second, 0.0, 30.0))

[<Fact>]
let ``the state of the WLAN service is read without throwing`` () =
    within 60.0 (fun () ->
        use folder = new TempFolder()
        // true or false: both are answers.
        (realPorts folder).WlanServiceRunning() |> ignore)

[<Fact>]
let ``the SSID is read with netsh, within the time limit, and is a text`` () =
    within 120.0 (fun () ->
        use folder = new TempFolder()

        // netsh runs, ends in time and its output is parsed; "" when not associated.
        match Wlan.ssid (TimeSpan.FromSeconds 60.0) settings.WifiAdapter with
        | Ok ssid -> Assert.NotNull ssid
        | Error message -> failwithf "Wlan.ssid: %s" message

        Assert.NotNull((realPorts folder).WlanSsid settings.WifiAdapter)
        Assert.Equal("", (realPorts folder).WlanSsid("UplinkAutoSwitch no such interface")))

[<Fact>]
let ``reading ICS without elevation is an error that says access denied, never an empty state`` () =
    within 120.0 (fun () ->
        use folder = new TempFolder()
        let result = (realPorts folder).ReadIcs()

        if not (isElevated ()) then
            match result with
            | Ok state -> failwithf "ReadIcs answered %s without elevation" (IcsState.describe state)
            | Error message ->
                Assert.True(
                    message.Contains("0x80070005", StringComparison.OrdinalIgnoreCase)
                    || message.Contains("access is denied", StringComparison.OrdinalIgnoreCase)
                    || message.Contains("access denied", StringComparison.OrdinalIgnoreCase),
                    message
                )
        else
            // Elevated, the read enumerates the real connections (it changes nothing). Whatever it
            // finds, a state must say what it examined: the private side always, and every
            // connection that shares.
            match result with
            | Ok state ->
                Assert.Contains(settings.PrivateAdapter, state.Listed)

                for name in state.Public @ state.Private do
                    Assert.Contains(name, state.Listed)
            | Error _ -> ())

[<Fact>]
let ``the ICS read is the same error each time, so that the engine logs it once`` () =
    within 120.0 (fun () ->
        use folder = new TempFolder()
        let ports = realPorts folder

        if not (isElevated ()) then
            let first = ports.ReadIcs()
            Assert.True(Result.isError first)
            Assert.Equal(first, ports.ReadIcs())
            Assert.Equal(first, ports.ReadIcs()))

[<Fact>]
let ``the liveness of the PowerShell controller is read from its log without throwing`` () =
    within 60.0 (fun () ->
        use folder = new TempFolder()
        // true while the controller runs on this PC, false otherwise: both are answers.
        (realPorts folder).LegacyControllerActive() |> ignore
        Legacy.controllerActive settings.LegacyLogPath settings.LegacyHeartbeatSeconds DateTime.UtcNow |> ignore)

[<Fact>]
let ``reading a marker from the key of the service never throws and never creates the key`` () =
    let exists () : bool =
        use key = Registry.LocalMachine.OpenSubKey(MarkerStore.ProductionPath, false)
        not (isNull key)

    let before = exists ()
    let production = MarkerStore(MarkerStore.ProductionHive, MarkerStore.ProductionPath)

    match production.Get MarkerNames.Paused with
    // No service has created the key on this PC yet: nothing is set.
    | Ok value when not before -> Assert.Equal(None, value)
    // The service exists: whatever it holds, or the reason why it cannot be read.
    | Ok _
    | Error _ -> ()

    Assert.Equal(before, exists ())

[<Fact>]
let ``a whole observation round of the engine costs milliseconds`` () =
    // Three connections and the device, read natively: measured at about 0.6 ms on this PC.
    // The bound leaves room for a busy machine and still tells a native read from a WMI query.
    within 120.0 (fun () ->
        use folder = new TempFolder()
        let ports = realPorts folder
        let rounds = 100
        let clock = Stopwatch.StartNew()

        for _ in 1..rounds do
            for name in configuredAdapters do
                ports.AdapterState name |> ignore

            ports.WifiDeviceState() |> ignore

        Assert.InRange(clock.Elapsed.TotalSeconds, 0.0, 10.0))

[<Fact>]
let ``the reads leave no failure in the log of the ports`` () =
    within 120.0 (fun () ->
        use folder = new TempFolder()
        let ports = realPorts folder

        for name in configuredAdapters do
            ports.AdapterState name |> ignore
            ports.HasIPv4Gateway name |> ignore

        ports.WifiDeviceState() |> ignore
        ports.WlanSsid settings.WifiAdapter |> ignore
        ports.Uptime() |> ignore
        // A read that failed would have left a "PORT: ... failed" line.
        let log = folder.File "smoke.log"

        if File.Exists log then
            Assert.DoesNotContain("PORT:", File.ReadAllText log))

// ---- WMI: definitions and reads only ----------------------------------------------------------
// The device and adapter actions change the system and are never run here: no method of
// Win32_PnPEntity or MSFT_NetAdapter is invoked. What can be checked without running them is
// that what they address is there, as the code expects it (the methods in the definitions of the
// classes, and the objects the methods would be called on), and that the way they invoke a
// provider method works, shown on a method of another class that only reads.

/// The input and the output parameters of a method, as "name:type", from the definition of its
/// class. Nothing is invoked.
let private methodParameters (scopePath: string) (className: string) (methodName: string) : string list * string list =
    let scope = ManagementScope scopePath
    scope.Connect()
    use definition = new ManagementClass(scope, ManagementPath className, null)
    let methodData = definition.Methods.[methodName]

    let describe (parameters: ManagementBaseObject) : string list =
        if isNull parameters then
            []
        else
            [ for property in parameters.Properties -> sprintf "%s:%O" property.Name property.Type ]

    describe methodData.InParameters, describe methodData.OutParameters

[<Theory>]
[<InlineData("Enable")>]
[<InlineData("Disable")>]
let ``the device method an action calls is defined: no input, ReturnValue and rebootNeeded as output`` (methodName: string) =
    within 120.0 (fun () ->
        let inputs, outputs = methodParameters Wmi.Cimv2 "Win32_PnPEntity" methodName
        Assert.Empty inputs
        Assert.Contains("ReturnValue:UInt32", outputs)
        Assert.Contains("rebootNeeded:Boolean", outputs))

[<Theory>]
[<InlineData("Enable")>]
[<InlineData("Restart")>]
let ``the adapter method an action calls is defined: no input, ReturnValue as output`` (methodName: string) =
    within 120.0 (fun () ->
        let inputs, outputs = methodParameters Wmi.StandardCimv2 "MSFT_NetAdapter" methodName
        Assert.Empty inputs
        Assert.Contains("ReturnValue:UInt32", outputs))

[<Fact>]
let ``the device an action addresses is found through WMI whenever Plug and Play says it is present`` () =
    // Get() only reads the object.
    within 120.0 (fun () ->
        match CfgMgr.deviceState settings.WifiDeviceInstanceId with
        | Ok NotPresent
        | Error _ -> ()
        | Ok _ ->
            use device = Wmi.pnpEntity settings.WifiDeviceInstanceId
            // A method is called on the object by its path: it must be the path of an instance.
            Assert.True(device.Path.IsInstance, device.Path.Path)
            Assert.Equal("Win32_PnPEntity", device.Path.ClassName)
            device.Get()
            let found = string device.["DeviceID"]
            Assert.True(String.Equals(settings.WifiDeviceInstanceId, found, StringComparison.OrdinalIgnoreCase), found))

[<Fact>]
let ``a device that this PC does not have is not found through WMI, and the failure carries the WMI status`` () =
    within 120.0 (fun () ->
        use device = Wmi.pnpEntity @"PCI\VEN_FFFF&DEV_0000\UPLINKAUTOSWITCH_TEST"
        let failure = Assert.Throws<ManagementException>(fun () -> device.Get())
        Assert.Equal(ManagementStatus.NotFound, failure.ErrorCode)
        // The beginning of the Error an action would return for it.
        Assert.StartsWith("X: ManagementException NotFound (0x80041002): ", Wmi.describe "X" failure))

/// This process as a WMI object: Win32_Process.Handle="<process id>".
let private thisProcess (processId: uint32) : ManagementObject =
    let scope = ManagementScope Wmi.Cimv2
    scope.Connect()
    new ManagementObject(scope, ManagementPath(sprintf "Win32_Process.Handle=\"%d\"" processId), null)

[<Fact>]
let ``the way an action invokes a provider method works here, shown on a method that only reads`` () =
    // Win32_Process.GetOwner of this very process: like the device methods it takes no input, it
    // returns ReturnValue among its output parameters, and the same provider serves it. It only
    // reads. The call goes through the function every action uses, with and without the named
    // value that the device actions send, and its outcome is read as theirs is.
    within 120.0 (fun () ->
        use own = thisProcess (uint32 Environment.ProcessId)

        for context in [ []; [ ("MI_OPERATIONOPTIONS_POWERSHELL_CMDLETNAME", "Get-Process") ] ] do
            use output = Wmi.invokeWithoutInput own "GetOwner" context
            Assert.NotNull output
            Assert.IsType<uint32>(output.["ReturnValue"]) |> ignore
            // ReturnValue 0, and no rebootNeeded among the output parameters: done, no restart.
            Assert.Equal(Ok false, Wmi.deviceOutcome "Win32_Process.GetOwner" (fun name -> output.[name]))
            Assert.False(String.IsNullOrEmpty(string output.["User"])))

[<Fact>]
let ``a provider method that cannot be called fails with the WMI status, never with a silent success`` () =
    within 120.0 (fun () ->
        // A method the class does not have.
        use own = thisProcess (uint32 Environment.ProcessId)

        let noMethod =
            Assert.Throws<ManagementException>(fun () -> Wmi.invokeWithoutInput own "NoSuchMethod" [] |> ignore)

        Assert.Equal(ManagementStatus.InvalidMethod, noMethod.ErrorCode)
        Assert.StartsWith("X: ManagementException InvalidMethod (0x8004102E): ", Wmi.describe "X" noMethod)

        // An object that does not exist: process ids are multiples of four, this one is not.
        use nobody = thisProcess 4294967294u

        let noObject =
            Assert.Throws<ManagementException>(fun () -> Wmi.invokeWithoutInput nobody "GetOwner" [] |> ignore)

        Assert.Equal(ManagementStatus.NotFound, noObject.ErrorCode)
        Assert.StartsWith("X: ManagementException NotFound (0x80041002): ", Wmi.describe "X" noObject))

[<Fact>]
let ``a connection an action addresses is found through WMI by its exact name, at most once`` () =
    // The query only reads.
    within 120.0 (fun () ->
        let find (name: string) : string list =
            let adapters = Wmi.netAdapters (TimeSpan.FromSeconds 30.0) name

            try
                [ for adapter in adapters do
                      // A method is called on the object by its path: the path must be that of
                      // an instance, and must lead back to the same adapter.
                      Assert.True(adapter.Path.IsInstance, adapter.Path.Path)
                      Assert.Equal("MSFT_NetAdapter", adapter.Path.ClassName)
                      use again = new ManagementObject(adapter.Scope, ManagementPath adapter.Path.RelativePath, null)
                      again.Get()
                      Assert.Equal(string adapter.["Name"], string again.["Name"])
                      yield string adapter.["Name"] ]
            finally
                for adapter in adapters do
                    adapter.Dispose()

        for name in configuredAdapters do
            let found = find name
            Assert.InRange(found.Length, 0, 1)

            for actual in found do
                Assert.True(String.Equals(name, actual, StringComparison.OrdinalIgnoreCase), actual)

        Assert.Empty(find ("UplinkAutoSwitch no such connection " + Guid.NewGuid().ToString("N")))
        // A quote in a name does not widen the query to the other adapters.
        Assert.Empty(find "x' OR Name <> '"))
