module UplinkAutoSwitch.Windows.Tests.CfgMgrTests

open Xunit
open UplinkAutoSwitch
open UplinkAutoSwitch.Windows

// CM_Get_DevNode_Status as the probe measured it on the PC: return code, DN_* flags, problem.

[<Fact>]
let ``the Wi-Fi device disabled by the controller - status 0x01802400 with problem 22 - is Disabled`` () =
    Assert.Equal(Ok Disabled, CfgMgr.classify 0x00u 0x01802400u 22u)

[<Fact>]
let ``a started network card - status 0x0180200A without problem - is Enabled`` () =
    Assert.Equal(Ok Enabled, CfgMgr.classify 0x00u 0x0180200Au 0u)

[<Fact>]
let ``a device removed between locating it and reading it is NotPresent`` () =
    Assert.Equal(Ok NotPresent, CfgMgr.classify 0x0Du 0u 0u)

[<Fact>]
let ``the status and the problem mean nothing unless the return code is CR_SUCCESS`` () =
    // A phantom device node answers 0x0D with zeroes; garbage must not change the outcome.
    Assert.Equal(Ok NotPresent, CfgMgr.classify 0x0Du 0x01802400u 22u)
    Assert.Equal(Ok NotPresent, CfgMgr.classify 0x0Du 0x0180200Au 0u)

[<Theory>]
[<InlineData(10)>] // CM_PROB_FAILED_START
[<InlineData(28)>] // CM_PROB_FAILED_INSTALL
[<InlineData(45)>] // CM_PROB_PHANTOM
[<InlineData(1)>]
let ``a problem other than 22 is reported with its number`` (problem: int) =
    Assert.Equal(Ok(OtherProblem problem), CfgMgr.classify 0x00u 0x01802400u (uint32 problem))

[<Fact>]
let ``the problem number counts only when the DN_HAS_PROBLEM flag is set`` () =
    Assert.Equal(Ok Enabled, CfgMgr.classify 0x00u 0x0180200Au 22u)
    Assert.Equal(Ok Disabled, CfgMgr.classify 0x00u 0x00000400u 22u)
    Assert.Equal(Ok(OtherProblem 0), CfgMgr.classify 0x00u 0x00000400u 0u)

[<Theory>]
[<InlineData(0x13u, "CONFIGRET 0x13 (CR_FAILURE)")>]
[<InlineData(0x33u, "CONFIGRET 0x33 (CR_ACCESS_DENIED)")>]
[<InlineData(0x05u, "CONFIGRET 0x05")>]
[<InlineData(0x32u, "CONFIGRET 0x32 (CR_NO_CM_SERVICES)")>]
let ``any other return code is an error that names the code`` (code: uint32, expected: string) =
    Assert.Equal(Error("CM_Get_DevNode_Status -> " + expected), CfgMgr.classify code 0x0180200Au 0u)

[<Fact>]
let ``the texts in the log match the cases`` () =
    Assert.Equal("disabled (PnP 22)", DeviceState.text Disabled)
    Assert.Equal(Ok "disabled (PnP 22)", CfgMgr.classify 0x00u 0x01802400u 22u |> Result.map DeviceState.text)

[<Theory>]
[<InlineData("")>]
[<InlineData("   ")>]
[<InlineData(null)>]
let ``an empty instance id is an error, without asking Windows`` (instanceId: string) =
    // Windows would answer with the root of the device tree, which looks like an enabled device.
    Assert.Equal(Error "the device instance id is empty", CfgMgr.deviceState instanceId)
