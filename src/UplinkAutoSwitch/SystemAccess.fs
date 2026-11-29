namespace UplinkAutoSwitch.App

open System
open System.IO
open System.Runtime.InteropServices
open System.Security.Principal
open System.Threading
open Microsoft.Extensions.Hosting.WindowsServices
open UplinkAutoSwitch.Windows

/// How a service is started, as the Service Control Manager has it.
[<RequireQualifiedAccess>]
type ServiceStartType =
    /// With Windows, as early as the manager starts services: what install registers.
    | Automatic
    /// With Windows, but about two minutes later.
    | AutomaticDelayed
    | Manual
    | Disabled
    /// Boot and system start (drivers), or a value this program does not know.
    | Other of code: int

module ServiceStartType =
    let text (startType: ServiceStartType) : string =
        match startType with
        | ServiceStartType.Automatic -> "automatic"
        | ServiceStartType.AutomaticDelayed -> "automatic (delayed)"
        | ServiceStartType.Manual -> "manual"
        | ServiceStartType.Disabled -> "disabled"
        | ServiceStartType.Other code -> sprintf "start type %d" code

[<RequireQualifiedAccess>]
type ServiceState =
    | Stopped
    | StartPending
    | StopPending
    | Running
    | ContinuePending
    | PausePending
    | Paused
    | Other of code: int

module ServiceState =
    let text (state: ServiceState) : string =
        match state with
        | ServiceState.Stopped -> "stopped"
        | ServiceState.StartPending -> "starting"
        | ServiceState.StopPending -> "stopping"
        | ServiceState.Running -> "running"
        | ServiceState.ContinuePending -> "resuming"
        | ServiceState.PausePending -> "pausing"
        | ServiceState.Paused -> "paused"
        | ServiceState.Other code -> sprintf "state %d" code

/// One recovery action of a service.
type FailureAction =
    { /// none | restart | reboot | run
      Kind: string
      DelayMilliseconds: int }

/// What the Service Control Manager knows about a registered service.
type ServiceInfo =
    { DisplayName: string
      StartType: ServiceStartType
      /// "LocalSystem" for the account the service of this program runs as.
      Account: string
      /// The registered command line (binPath): executable and arguments.
      CommandLine: string
      /// Seconds without a failure after which the failure count starts again; -1 when not set.
      FailureResetSeconds: int
      FailureActions: FailureAction list
      State: ServiceState
      /// Process of the running service; 0 when it has none.
      ProcessId: int }

/// What a command line program returned.
type CommandResult =
    { /// -1 when the program could not be run to its end.
      ExitCode: int
      Output: string }

/// Everything this program asks of Windows outside the engine: the Service Control Manager,
/// permissions of files and folders, elevation, and who started the process. install,
/// uninstall and check are written against this interface; tests give a fake that records.
type ISystem =
    /// The process runs as an elevated administrator (or as LocalSystem).
    abstract IsElevated: unit -> bool

    /// The process was started by the Service Control Manager.
    abstract StartedByServiceManager: unit -> bool

    /// Full path of the executable that is running.
    abstract ExecutablePath: unit -> string

    /// "DESKTOP\alice" for a SID; the SID itself when no account is found for it.
    abstract AccountName: sid: string -> string

    /// How a service is registered and what it is doing; Ok None when it is not registered.
    /// Reads only, and works without elevation.
    abstract QueryService: name: string -> Result<ServiceInfo option, string>

    /// Runs sc.exe of Windows with these arguments. With create, config, description, failure,
    /// start, stop and delete it CHANGES THE SYSTEM.
    abstract Sc: arguments: string list -> CommandResult

    abstract Sleep: milliseconds: int -> unit

    /// Milliseconds on a clock that only goes forward: for the waits of install and uninstall.
    abstract TickCount: unit -> int64

    /// Who, besides SYSTEM and administrators, can change the folder of the executable, what
    /// is in it or one of its parents; empty when nobody can. Reads only.
    abstract AuditInstallFolder: folder: string -> string list

    /// The same for the folder of the log file, its parents and the log files. Reads only.
    abstract AuditLogFolder: logFile: string -> string list

    abstract DirectoryExists: path: string -> bool

    /// Makes a folder and everything in it writable by SYSTEM and administrators only.
    /// CHANGES PERMISSIONS.
    abstract LockTree: folder: string -> Result<unit, string>

    /// Creates a folder writable by SYSTEM and administrators only, or gives an existing one
    /// those permissions. CHANGES PERMISSIONS.
    abstract PrepareFolder: folder: string -> Result<unit, string>

    /// True while the PowerShell controller (v2) still looks alive: the test the engine uses.
    abstract LegacyControllerActive: logPath: string * heartbeatSeconds: float -> bool

/// Reads the registration and the state of a service from the Service Control Manager.
/// Only queries: the handles are opened with the rights to read, which every interactive user has.
module ServiceQuery =
    module private Native =
        [<DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode, ExactSpelling = true)>]
        extern nativeint OpenSCManagerW(string machineName, string databaseName, uint32 desiredAccess)

        [<DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode, ExactSpelling = true)>]
        extern nativeint OpenServiceW(nativeint manager, string serviceName, uint32 desiredAccess)

        [<DllImport("advapi32.dll", SetLastError = true, ExactSpelling = true)>]
        extern bool CloseServiceHandle(nativeint handle)

        [<DllImport("advapi32.dll", SetLastError = true, ExactSpelling = true)>]
        extern bool QueryServiceConfigW(nativeint service, nativeint buffer, uint32 bufferSize, uint32& bytesNeeded)

        [<DllImport("advapi32.dll", SetLastError = true, ExactSpelling = true)>]
        extern bool QueryServiceConfig2W(
            nativeint service,
            uint32 infoLevel,
            nativeint buffer,
            uint32 bufferSize,
            uint32& bytesNeeded
        )

        [<DllImport("advapi32.dll", SetLastError = true, ExactSpelling = true)>]
        extern bool QueryServiceStatusEx(
            nativeint service,
            int infoLevel,
            nativeint buffer,
            uint32 bufferSize,
            uint32& bytesNeeded
        )

    [<Literal>]
    let private ManagerConnect = 0x0001u

    [<Literal>]
    let private ServiceQueryConfig = 0x0001u

    [<Literal>]
    let private ServiceQueryStatus = 0x0004u

    [<Literal>]
    let private ErrorServiceDoesNotExist = 1060

    /// The documented upper limit of what the three queries return.
    [<Literal>]
    let private BufferSize = 8192

    [<Literal>]
    let private ConfigFailureActions = 2u

    [<Literal>]
    let private ConfigDelayedAutoStart = 3u

    let private failed (what: string) : string =
        let code = Marshal.GetLastPInvokeError()
        sprintf "%s failed with error %d (%s)" what code (Marshal.GetPInvokeErrorMessage code)

    let private textAt (buffer: nativeint) (offset: int) : string =
        match Marshal.PtrToStringUni(Marshal.ReadIntPtr(buffer, offset)) with
        | null -> ""
        | text -> text

    let private startType (code: int) (delayed: bool) : ServiceStartType =
        match code with
        | 2 when delayed -> ServiceStartType.AutomaticDelayed
        | 2 -> ServiceStartType.Automatic
        | 3 -> ServiceStartType.Manual
        | 4 -> ServiceStartType.Disabled
        | other -> ServiceStartType.Other other

    let private state (code: int) : ServiceState =
        match code with
        | 1 -> ServiceState.Stopped
        | 2 -> ServiceState.StartPending
        | 3 -> ServiceState.StopPending
        | 4 -> ServiceState.Running
        | 5 -> ServiceState.ContinuePending
        | 6 -> ServiceState.PausePending
        | 7 -> ServiceState.Paused
        | other -> ServiceState.Other other

    let private actionKind (code: int) : string =
        match code with
        | 0 -> "none"
        | 1 -> "restart"
        | 2 -> "reboot"
        | 3 -> "run"
        | other -> sprintf "action %d" other

    /// Offsets of the 64-bit layouts (QUERY_SERVICE_CONFIGW, SERVICE_FAILURE_ACTIONSW,
    /// SERVICE_STATUS_PROCESS): the program is published for win-x64 only.
    let private read (service: nativeint) (buffer: nativeint) : Result<ServiceInfo, string> =
        let size = uint32 BufferSize
        let mutable needed = 0u

        if not (Native.QueryServiceConfigW(service, buffer, size, &needed)) then
            Error(failed "QueryServiceConfig")
        else
            let startCode = Marshal.ReadInt32(buffer, 4)
            let commandLine = textAt buffer 16
            let account = textAt buffer 48
            let displayName = textAt buffer 56

            // Not every kind of service has this setting: a failure reads as "not delayed".
            let delayed =
                Native.QueryServiceConfig2W(service, ConfigDelayedAutoStart, buffer, size, &needed)
                && Marshal.ReadInt32(buffer, 0) <> 0

            let resetSeconds, actions =
                if Native.QueryServiceConfig2W(service, ConfigFailureActions, buffer, size, &needed) then
                    let count = Marshal.ReadInt32(buffer, 24)
                    let list = Marshal.ReadIntPtr(buffer, 32)

                    let found =
                        if list = 0n || count <= 0 then
                            []
                        else
                            [ for index in 0 .. count - 1 do
                                  yield
                                      { Kind = actionKind (Marshal.ReadInt32(list, index * 8))
                                        DelayMilliseconds = Marshal.ReadInt32(list, index * 8 + 4) } ]

                    Marshal.ReadInt32(buffer, 0), found
                else
                    -1, []

            if not (Native.QueryServiceStatusEx(service, 0, buffer, size, &needed)) then
                Error(failed "QueryServiceStatusEx")
            else
                Ok
                    { DisplayName = displayName
                      StartType = startType startCode delayed
                      Account = account
                      CommandLine = commandLine
                      FailureResetSeconds = resetSeconds
                      FailureActions = actions
                      State = state (Marshal.ReadInt32(buffer, 4))
                      ProcessId = Marshal.ReadInt32(buffer, 28) }

    /// How the service is registered and what it is doing; Ok None when no service has that
    /// name. Never throws.
    let query (name: string) : Result<ServiceInfo option, string> =
        try
            if IntPtr.Size <> 8 then
                Error "the service query needs a 64-bit process"
            elif String.IsNullOrWhiteSpace name then
                Error "the service name is empty"
            else
                let manager = Native.OpenSCManagerW(null, null, ManagerConnect)

                if manager = 0n then
                    Error(failed "OpenSCManager")
                else
                    try
                        let service = Native.OpenServiceW(manager, name, ServiceQueryConfig ||| ServiceQueryStatus)

                        if service = 0n then
                            if Marshal.GetLastPInvokeError() = ErrorServiceDoesNotExist then
                                Ok None
                            else
                                Error(failed (sprintf "OpenService(%s)" name))
                        else
                            try
                                let buffer = Marshal.AllocHGlobal BufferSize

                                try
                                    read service buffer |> Result.map Some
                                finally
                                    Marshal.FreeHGlobal buffer
                            finally
                                Native.CloseServiceHandle service |> ignore
                    finally
                        Native.CloseServiceHandle manager |> ignore
        with error ->
            Error(Errors.describe error)

/// ISystem on Windows. Sc, LockTree and PrepareFolder CHANGE THE SYSTEM and are only ever
/// reached from install and uninstall, which need an elevated prompt.
[<Sealed>]
type WindowsSystem() =
    /// sc.exe of Windows, by full path: a bare name would be looked up next to the executable first.
    static member ScPath: string = Path.Combine(Environment.SystemDirectory, "sc.exe")

    interface ISystem with
        member _.IsElevated() : bool =
            try
                use identity = WindowsIdentity.GetCurrent()
                WindowsPrincipal(identity).IsInRole WindowsBuiltInRole.Administrator
            with _ ->
                false

        member _.StartedByServiceManager() : bool =
            try
                WindowsServiceHelpers.IsWindowsService()
            with _ ->
                false

        member _.ExecutablePath() : string =
            match Environment.ProcessPath with
            | null -> ""
            | path -> path

        member _.AccountName(sid: string) : string =
            try
                Security.accountName (SecurityIdentifier sid)
            with _ ->
                sid

        member _.QueryService(name: string) : Result<ServiceInfo option, string> = ServiceQuery.query name

        member _.Sc(arguments: string list) : CommandResult =
            let result = Proc.run WindowsSystem.ScPath arguments (TimeSpan.FromSeconds 120.0)

            match result.ExitCode with
            | Some code ->
                { ExitCode = code
                  Output = result.Output }
            | None when result.TimedOut ->
                { ExitCode = -1
                  Output = (result.Output + " sc.exe did not end in time and was stopped.").Trim() }
            | None ->
                { ExitCode = -1
                  Output = sprintf "sc.exe could not be run: %s" result.Error }

        member _.Sleep(milliseconds: int) : unit = Thread.Sleep(max 0 milliseconds)

        member _.TickCount() : int64 = Environment.TickCount64

        member _.AuditInstallFolder(folder: string) : string list =
            try
                Security.auditInstall folder |> List.map Security.text
            with error ->
                [ sprintf "%s: not checkable (%s)" folder error.Message ]

        member _.AuditLogFolder(logFile: string) : string list =
            Security.auditLog logFile |> List.map Security.text

        member _.DirectoryExists(path: string) : bool =
            try
                Directory.Exists path
            with _ ->
                false

        member _.LockTree(folder: string) : Result<unit, string> =
            Security.lockTree Security.LockedSddl Security.InheritSddl folder

        member _.PrepareFolder(folder: string) : Result<unit, string> =
            Security.prepareFolder Security.LockedSddl folder

        member _.LegacyControllerActive(logPath: string, heartbeatSeconds: float) : bool =
            Legacy.controllerActive logPath heartbeatSeconds DateTime.UtcNow
