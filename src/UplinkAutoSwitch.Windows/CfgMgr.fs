namespace UplinkAutoSwitch.Windows

open System
open System.Runtime.InteropServices
open UplinkAutoSwitch

/// State of a device as Plug and Play sees it, from CfgMgr32: the Present and Problem that
/// Get-PnpDevice shows, in about 0.03 ms instead of about 1.8 s.
module CfgMgr =
    module private Native =
        [<DllImport("CfgMgr32.dll", CharSet = CharSet.Unicode, ExactSpelling = true);
          DefaultDllImportSearchPaths(DllImportSearchPath.System32)>]
        extern uint32 CM_Locate_DevNodeW(uint32& deviceNode, string deviceId, uint32 flags)

        [<DllImport("CfgMgr32.dll", ExactSpelling = true); DefaultDllImportSearchPaths(DllImportSearchPath.System32)>]
        extern uint32 CM_Get_DevNode_Status(uint32& status, uint32& problem, uint32 deviceNode, uint32 flags)

        [<DllImport("CfgMgr32.dll", CharSet = CharSet.Unicode, ExactSpelling = true);
          DefaultDllImportSearchPaths(DllImportSearchPath.System32)>]
        extern uint32 CM_Get_Device_IDW(uint32 deviceNode, char[] buffer, uint32 bufferLength, uint32 flags)

    /// CR_SUCCESS
    [<Literal>]
    let Success = 0x00u

    /// CR_NO_SUCH_DEVNODE: the device is not in the live device tree.
    [<Literal>]
    let NoSuchDevNode = 0x0Du

    /// DN_HAS_PROBLEM
    [<Literal>]
    let HasProblem = 0x00000400u

    /// CM_PROB_DISABLED
    [<Literal>]
    let ProblemDisabled = 22u

    /// CM_LOCATE_DEVNODE_NORMAL: only devices that are present. A disabled device is present.
    [<Literal>]
    let private LocateNormal = 0u

    /// MAX_DEVICE_ID_LEN is 200 characters.
    [<Literal>]
    let private IdBufferLength = 256

    let private configRet (code: uint32) : string =
        let name =
            match code with
            | 0x0Du -> " (CR_NO_SUCH_DEVNODE)"
            | 0x13u -> " (CR_FAILURE)"
            | 0x1Eu -> " (CR_INVALID_DEVICE_ID)"
            | 0x32u -> " (CR_NO_CM_SERVICES)"
            | 0x33u -> " (CR_ACCESS_DENIED)"
            | _ -> ""

        sprintf "CONFIGRET 0x%02X%s" code name

    /// What CM_Get_DevNode_Status says about a device node that was located: its return code, the
    /// DN_* status flags and the CM_PROB_* problem number. The flags and the number mean nothing
    /// unless the return code is CR_SUCCESS.
    let classify (code: uint32) (status: uint32) (problem: uint32) : Result<DeviceState, string> =
        match code with
        | Success ->
            if status &&& HasProblem = 0u then Ok Enabled
            elif problem = ProblemDisabled then Ok Disabled
            else Ok(OtherProblem(int problem))
        // Removed between the two calls.
        | NoSuchDevNode -> Ok NotPresent
        | other -> Error(sprintf "CM_Get_DevNode_Status -> %s" (configRet other))

    let private idOf (deviceNode: uint32) : Result<string, uint32> =
        let buffer: char[] = Array.zeroCreate IdBufferLength

        match Native.CM_Get_Device_IDW(deviceNode, buffer, uint32 (IdBufferLength - 1), 0u) with
        | Success ->
            let text = String buffer

            match text.IndexOf '\000' with
            | -1 -> Ok text
            | index -> Ok(text.Substring(0, index))
        | other -> Error other

    /// State of the device with this instance id.
    /// The node that Windows locates must be the device that was asked for: for an empty id
    /// CM_Locate_DevNodeW answers with the root of the device tree, which is started and has no
    /// problem, and would read as an enabled device.
    let deviceState (instanceId: string) : Result<DeviceState, string> =
        if String.IsNullOrWhiteSpace instanceId then
            Error "the device instance id is empty"
        else
            let mutable located = 0u

            let result =
                match Native.CM_Locate_DevNodeW(&located, instanceId, LocateNormal) with
                | Success ->
                    let deviceNode = located

                    match idOf deviceNode with
                    | Ok actual when String.Equals(actual, instanceId, StringComparison.OrdinalIgnoreCase) ->
                        let mutable status = 0u
                        let mutable problem = 0u
                        let code = Native.CM_Get_DevNode_Status(&status, &problem, deviceNode, 0u)
                        classify code status problem
                    | Ok actual -> Error(sprintf "CM_Locate_DevNodeW located the device '%s'" actual)
                    | Error NoSuchDevNode -> Ok NotPresent
                    | Error other -> Error(sprintf "CM_Get_Device_IDW -> %s" (configRet other))
                | NoSuchDevNode -> Ok NotPresent
                | other -> Error(sprintf "CM_Locate_DevNodeW -> %s" (configRet other))

            result |> Result.mapError (fun message -> sprintf "%s: %s" instanceId message)
