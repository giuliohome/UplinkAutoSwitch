module UplinkAutoSwitch.Windows.Tests.WmiTests

open System
open System.Management
open System.Reflection
open System.Runtime.InteropServices
open Xunit
open UplinkAutoSwitch
open UplinkAutoSwitch.Windows

// Nothing here invokes a provider method: the methods change devices and adapters.
// What is tested is what goes into a call and how its result is read.

[<Fact>]
let ``the object path of the Wi-Fi device doubles the backslashes of its instance id`` () =
    Assert.Equal(
        "Win32_PnPEntity.DeviceID=\"PCI\\\\VEN_1234&DEV_5678&SUBSYS_56781234&REV_00\\\\4&1A2B3C4D&0&00E0\"",
        Wmi.pnpEntityPath TestSettings.settings.WifiDeviceInstanceId
    )

[<Fact>]
let ``a double quote in an object path is escaped`` () =
    Assert.Equal("a\\\"b\\\\c", Wmi.pathEscape "a\"b\\c")
    Assert.Equal("Win32_PnPEntity.DeviceID=\"X\\\"Y\"", Wmi.pnpEntityPath "X\"Y")

[<Fact>]
let ``the query for an adapter selects it by name`` () =
    Assert.Equal("SELECT * FROM MSFT_NetAdapter WHERE Name = 'Wi-Fi 9'", Wmi.netAdapterQuery "Wi-Fi 9")

    Assert.Equal(
        "SELECT * FROM MSFT_NetAdapter WHERE Name = 'Ethernet_Private'",
        Wmi.netAdapterQuery TestSettings.settings.PrivateAdapter
    )

[<Fact>]
let ``a quote or a backslash in an adapter name cannot end the WQL literal`` () =
    Assert.Equal("it\\'s", Wmi.wqlEscape "it's")
    Assert.Equal("a\\\\b", Wmi.wqlEscape "a\\b")

    Assert.Equal(
        "SELECT * FROM MSFT_NetAdapter WHERE Name = 'x\\' OR Name <> \\''",
        Wmi.netAdapterQuery "x' OR Name <> '"
    )

[<Fact>]
let ``return value 0 is the only success, and it carries whether Windows asks for a restart`` () =
    Assert.Equal(Ok false, Wmi.outcome "Win32_PnPEntity.Disable(X)" 0u false)
    Assert.Equal(Ok true, Wmi.outcome "Win32_PnPEntity.Disable(X)" 0u true)

[<Theory>]
[<InlineData(5u, "Win32_PnPEntity.Disable(X) -> ReturnValue 5 (0x00000005)")>]
[<InlineData(1u, "Win32_PnPEntity.Disable(X) -> ReturnValue 1 (0x00000001)")>]
[<InlineData(2147749889u, "Win32_PnPEntity.Disable(X) -> ReturnValue 2147749889 (0x80041001)")>]
let ``a return value other than 0 is an error that carries the code`` (code: uint32, expected: string) =
    Assert.Equal(Error expected, Wmi.outcome "Win32_PnPEntity.Disable(X)" code false)
    Assert.Equal(Error expected, Wmi.outcome "Win32_PnPEntity.Disable(X)" code true)

/// The output parameters of a device method, by name. Asking for one that is not there fails,
/// as it does with WMI.
let private outputs (values: (string * obj) list) (name: string) : obj =
    match values |> List.tryFind (fun (key, _) -> key = name) with
    | Some(_, value) -> value
    | None -> raise (ManagementException "Not found")

[<Fact>]
let ``a device method that returned 0 succeeded, and tells whether Windows asks for a restart`` () =
    Assert.Equal(
        Ok false,
        Wmi.deviceOutcome "Win32_PnPEntity.Disable(X)" (outputs [ "ReturnValue", box 0u; "rebootNeeded", box false ])
    )

    Assert.Equal(
        Ok true,
        Wmi.deviceOutcome "Win32_PnPEntity.Disable(X)" (outputs [ "ReturnValue", box 0u; "rebootNeeded", box true ])
    )

[<Fact>]
let ``a device method that returned another value failed, whatever rebootNeeded says`` () =
    for rebootNeeded in [ box false; box true; null ] do
        Assert.Equal(
            Error "Win32_PnPEntity.Enable(X) -> ReturnValue 5 (0x00000005)",
            Wmi.deviceOutcome "Win32_PnPEntity.Enable(X)" (outputs [ "ReturnValue", box 5u; "rebootNeeded", rebootNeeded ])
        )

[<Fact>]
let ``a rebootNeeded that is missing, empty or not a Boolean never turns a success into a failure`` () =
    // The cmdlets do not look at rebootNeeded at all.
    Assert.Equal(Ok false, Wmi.deviceOutcome "X" (outputs [ "ReturnValue", box 0u ]))
    Assert.Equal(Ok false, Wmi.deviceOutcome "X" (outputs [ "ReturnValue", box 0u; "rebootNeeded", null ]))
    Assert.Equal(Ok false, Wmi.deviceOutcome "X" (outputs [ "ReturnValue", box 0u; "rebootNeeded", box "yes" ]))

[<Fact>]
let ``a ReturnValue without a value counts as 0, as it does for the cmdlets`` () =
    Assert.Equal(Ok false, Wmi.deviceOutcome "X" (outputs [ "ReturnValue", null; "rebootNeeded", box false ]))

[<Fact>]
let ``a ReturnValue that cannot be read at all is a failure of the call`` () =
    // The exception reaches the action, which returns it as Error.
    Assert.Throws<ManagementException>(fun () -> Wmi.deviceOutcome "X" (outputs [ "rebootNeeded", box false ]) |> ignore)
    |> ignore

/// A device state reader that must not be called.
let private unread () : Result<DeviceState, string> =
    failwith "the device state must not be read"

let private isDisabled (state: DeviceState) : bool = state = Disabled

[<Fact>]
let ``a method that returned 0 without asking for a restart is done, and the device is not read again`` () =
    Assert.Equal(Ok(), Wmi.settle "Win32_PnPEntity.Disable(X)" isDisabled unread (Ok false))

[<Fact>]
let ``a method that failed stays failed, and the device is not read again`` () =
    Assert.Equal(
        Error "Win32_PnPEntity.Disable(X) -> ReturnValue 5 (0x00000005)",
        Wmi.settle "Win32_PnPEntity.Disable(X)" isDisabled unread (Error "Win32_PnPEntity.Disable(X) -> ReturnValue 5 (0x00000005)")
    )

[<Fact>]
let ``a method that asks for a restart is done only when the device is already in the wanted state`` () =
    Assert.Equal(Ok(), Wmi.settle "Win32_PnPEntity.Disable(X)" isDisabled (fun () -> Ok Disabled) (Ok true))

    Assert.Equal(
        Error "Win32_PnPEntity.Disable(X) -> ReturnValue 0, but Windows asks for a restart and the device is enabled",
        Wmi.settle "Win32_PnPEntity.Disable(X)" isDisabled (fun () -> Ok Enabled) (Ok true)
    )

    Assert.Equal(
        Error "Win32_PnPEntity.Disable(X) -> ReturnValue 0, but Windows asks for a restart and the device is problem 14",
        Wmi.settle "Win32_PnPEntity.Disable(X)" isDisabled (fun () -> Ok(OtherProblem 14)) (Ok true)
    )

[<Fact>]
let ``a method that asks for a restart is an error when the device cannot be read`` () =
    Assert.Equal(
        Error
            "Win32_PnPEntity.Enable(X) -> ReturnValue 0, but Windows asks for a restart and the device state is unknown: X: CM_Locate_DevNodeW -> CONFIGRET 0x13 (CR_FAILURE)",
        Wmi.settle
            "Win32_PnPEntity.Enable(X)"
            (fun state -> state <> Disabled)
            (fun () -> Error "X: CM_Locate_DevNodeW -> CONFIGRET 0x13 (CR_FAILURE)")
            (Ok true)
    )

[<Fact>]
let ``a WMI failure is described with its status code`` () =
    let text = Wmi.describe "MSFT_NetAdapter.Restart(X)" (ManagementException "The call failed.")
    Assert.Equal("MSFT_NetAdapter.Restart(X): ManagementException Failed (0x80041001): The call failed.", text)

[<Fact>]
let ``any other failure is described with its type and HRESULT`` () =
    Assert.Equal(
        "MSFT_NetAdapter.Restart(X): UnauthorizedAccessException 0x80070005: Access is denied.",
        Wmi.describe "MSFT_NetAdapter.Restart(X)" (UnauthorizedAccessException "Access is denied.")
    )

    let rpc = COMException("The RPC server is unavailable.", 0x800706BA |> int)

    Assert.Equal(
        "X: COMException 0x800706BA: The RPC server is unavailable.",
        Wmi.describe "X" (TargetInvocationException("wrapped", rpc))
    )

[<Fact>]
let ``the namespaces are those of the cmdlets`` () =
    Assert.Equal(@"\\.\root\cimv2", Wmi.Cimv2)
    Assert.Equal(@"\\.\root\StandardCimv2", Wmi.StandardCimv2)
