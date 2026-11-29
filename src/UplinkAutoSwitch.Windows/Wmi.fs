namespace UplinkAutoSwitch.Windows

open System
open System.Management
open UplinkAutoSwitch

/// Device and adapter actions through WMI: the provider methods behind Enable-PnpDevice,
/// Disable-PnpDevice, Enable-NetAdapter and Restart-NetAdapter, which is what the PowerShell
/// controller used. They change the system and need SYSTEM or an elevated administrator.
///
/// Each action is one synchronous call on the calling thread, and WMI puts no time limit on a
/// method call: WindowsPorts runs every action through an OperationGate, which is what bounds it.
module Wmi =
    [<Literal>]
    let Cimv2 = @"\\.\root\cimv2"

    [<Literal>]
    let StandardCimv2 = @"\\.\root\StandardCimv2"

    /// The operation option PowerShell sends with every cmdlet of a CIM module. The provider of
    /// Win32_PnPEntity (cimwin32.dll) reads it; the provider of MSFT_NetAdapter does not.
    [<Literal>]
    let private CmdletNameOption = "MI_OPERATIONOPTIONS_POWERSHELL_CMDLETNAME"

    /// Text inside a WQL string literal: backslash and single quote are escaped with a backslash.
    let wqlEscape (text: string) : string =
        text.Replace("\\", "\\\\").Replace("'", "\\'")

    /// Key value inside the double quotes of a WMI object path.
    let pathEscape (text: string) : string =
        text.Replace("\\", "\\\\").Replace("\"", "\\\"")

    /// Object path of a device: DeviceID is the only key of Win32_PnPEntity.
    let pnpEntityPath (instanceId: string) : string =
        sprintf "Win32_PnPEntity.DeviceID=\"%s\"" (pathEscape instanceId)

    /// MSFT_NetAdapter has four keys: the adapter is selected by name, as the cmdlets do.
    let netAdapterQuery (name: string) : string =
        sprintf "SELECT * FROM MSFT_NetAdapter WHERE Name = '%s'" (wqlEscape name)

    /// Outcome of a provider method from its output parameters. Only ReturnValue 0 is a success,
    /// as for the cmdlets. Ok carries rebootNeeded: true when the provider says that the change
    /// takes effect at the next restart of Windows.
    let outcome (what: string) (returnValue: uint32) (rebootNeeded: bool) : Result<bool, string> =
        if returnValue <> 0u then
            Error(sprintf "%s -> ReturnValue %d (0x%08X)" what returnValue returnValue)
        else
            Ok rebootNeeded

    /// Outcome of a device method from its output parameters, which read gives by name (it may
    /// throw). ReturnValue decides, as for the cmdlets; one that is there without a value counts
    /// as 0, as it does for them. The cmdlets do not look at rebootNeeded: when it cannot be read
    /// it is false, so that it never turns a call that succeeded into a failure.
    let deviceOutcome (what: string) (read: string -> obj) : Result<bool, string> =
        let returnValue = Convert.ToUInt32(read "ReturnValue")

        let rebootNeeded =
            try
                match read "rebootNeeded" with
                | :? bool as needed -> needed
                | _ -> false
            with _ ->
                false

        outcome what returnValue rebootNeeded

    /// What to make of a device method that returned 0. Without "restart needed" it is done.
    /// With it, the cmdlets say nothing and carry on; here the device is read again, and the
    /// method counts as done only when the device is already in the wanted state: a change that
    /// waits for a restart of Windows has not happened.
    let settle
        (what: string)
        (wanted: DeviceState -> bool)
        (readState: unit -> Result<DeviceState, string>)
        (result: Result<bool, string>)
        : Result<unit, string> =
        match result with
        | Error message -> Error message
        | Ok false -> Ok()
        | Ok true ->
            match readState () with
            | Ok state when wanted state -> Ok()
            | Ok state ->
                Error(
                    sprintf
                        "%s -> ReturnValue 0, but Windows asks for a restart and the device is %s"
                        what
                        (DeviceState.text state)
                )
            | Error message ->
                Error(
                    sprintf
                        "%s -> ReturnValue 0, but Windows asks for a restart and the device state is unknown: %s"
                        what
                        message
                )

    /// A failed call, with the WMI status code when there is one.
    let describe (what: string) (error: exn) : string =
        match Errors.unwrap error with
        | :? ManagementException as failure ->
            sprintf
                "%s: ManagementException %O (0x%08X): %s"
                what
                failure.ErrorCode
                (int failure.ErrorCode)
                (Errors.singleLine failure.Message)
        | other -> sprintf "%s: %s" what (Errors.describe other)

    /// All the privileges of the caller are enabled for the calls made through the scope, so that
    /// a privilege the token holds but keeps disabled cannot make a provider refuse a change.
    let private connect (path: string) : ManagementScope =
        let options = ConnectionOptions()
        options.EnablePrivileges <- true
        let scope = ManagementScope(path, options)
        scope.Connect()
        scope

    /// The device as a WMI object, not yet read: Get() reads it, InvokeMethod calls a method.
    /// The caller disposes it.
    let pnpEntity (instanceId: string) : ManagementObject =
        new ManagementObject(connect Cimv2, ManagementPath(pnpEntityPath instanceId), null)

    /// The adapters with this name: one, or none. The caller disposes them.
    /// The time limit applies to the query, which only reads.
    let netAdapters (timeout: TimeSpan) (name: string) : ManagementObject list =
        let enumeration = EnumerationOptions()
        enumeration.Timeout <- timeout

        use searcher =
            new ManagementObjectSearcher(connect StandardCimv2, ObjectQuery(netAdapterQuery name), enumeration)

        use found = searcher.Get()
        [ for item in found -> item :?> ManagementObject ]

    let private returnValueOf (output: ManagementBaseObject) : uint32 =
        Convert.ToUInt32 output.["ReturnValue"]

    /// Calls a method that takes no input parameters on a WMI object and returns its output
    /// parameters, which the caller disposes. context is sent with the call as named values.
    /// Every provider method of this module is called through here, so that the way of calling
    /// can be exercised on a method that changes nothing. May throw.
    let invokeWithoutInput
        (target: ManagementObject)
        (methodName: string)
        (context: (string * string) list)
        : ManagementBaseObject =
        let options = InvokeMethodOptions()

        for (name, value) in context do
            options.Context.Add(name, value)

        target.InvokeMethod(methodName, null, options)

    let private pnpCall (methodName: string) (instanceId: string) : string =
        sprintf "Win32_PnPEntity.%s(%s)" methodName instanceId

    /// Win32_PnPEntity.DeviceID="<id>" . Enable() or Disable(): no input parameters. The call is
    /// made exactly as the cmdlet makes it, cmdlet name included. Ok carries rebootNeeded.
    let private invokePnp (methodName: string) (cmdlet: string) (instanceId: string) : Result<bool, string> =
        let what = pnpCall methodName instanceId

        try
            if String.IsNullOrWhiteSpace instanceId then
                Error(sprintf "%s: the device instance id is empty" what)
            else
                use device = pnpEntity instanceId
                use output = invokeWithoutInput device methodName [ CmdletNameOption, cmdlet ]

                if isNull output then
                    Error(sprintf "%s returned no output parameters" what)
                else
                    deviceOutcome what (fun name -> output.[name])
        with error ->
            Error(describe what error)

    /// MSFT_NetAdapter WHERE Name = '<name>' . Enable() or Restart(): no input parameters.
    let private invokeAdapter (methodName: string) (timeout: TimeSpan) (name: string) : Result<unit, string> =
        let what = sprintf "MSFT_NetAdapter.%s(%s)" methodName name

        try
            if String.IsNullOrWhiteSpace name then
                Error(sprintf "%s: the adapter name is empty" what)
            else
                let adapters = netAdapters timeout name

                try
                    match adapters with
                    | [] -> Error(sprintf "%s: no adapter has that name" what)
                    | [ adapter ] ->
                        use output = invokeWithoutInput adapter methodName []

                        if isNull output then
                            Error(sprintf "%s returned no output parameters" what)
                        else
                            outcome what (returnValueOf output) false |> Result.map ignore
                    | several -> Error(sprintf "%s: %d adapters have that name" what several.Length)
                finally
                    for adapter in adapters do
                        adapter.Dispose()
        with error ->
            Error(describe what error)

    /// Enable-PnpDevice -InstanceId <id> -Confirm:$false. CHANGES THE SYSTEM.
    let enablePnpDevice (instanceId: string) : Result<unit, string> =
        invokePnp "Enable" "Enable-PnpDevice" instanceId
        |> settle
            (pnpCall "Enable" instanceId)
            (fun state -> state <> Disabled && state <> NotPresent)
            (fun () -> CfgMgr.deviceState instanceId)

    /// Disable-PnpDevice -InstanceId <id> -Confirm:$false. CHANGES THE SYSTEM.
    let disablePnpDevice (instanceId: string) : Result<unit, string> =
        invokePnp "Disable" "Disable-PnpDevice" instanceId
        |> settle (pnpCall "Disable" instanceId) (fun state -> state = Disabled) (fun () -> CfgMgr.deviceState instanceId)

    /// Enable-NetAdapter -Name <name> -Confirm:$false. The time limit applies to finding the
    /// adapter. CHANGES THE SYSTEM.
    let enableNetAdapter (timeout: TimeSpan) (name: string) : Result<unit, string> =
        invokeAdapter "Enable" timeout name

    /// Restart-NetAdapter -Name <name> -Confirm:$false. The time limit applies to finding the
    /// adapter. CHANGES THE SYSTEM.
    let restartNetAdapter (timeout: TimeSpan) (name: string) : Result<unit, string> =
        invokeAdapter "Restart" timeout name
