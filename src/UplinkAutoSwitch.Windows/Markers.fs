namespace UplinkAutoSwitch.Windows

open System
open System.Globalization
open System.Runtime.InteropServices
open Microsoft.Win32
open Microsoft.Win32.SafeHandles

/// What Windows knows about an open registry key.
module KeyFlags =
    module private Native =
        [<DllImport("ntdll.dll", ExactSpelling = true); DefaultDllImportSearchPaths(DllImportSearchPath.System32)>]
        extern int NtQueryKey(
            SafeRegistryHandle keyHandle,
            int keyInformationClass,
            byte[] keyInformation,
            int length,
            int& resultLength
        )

    /// KEY_INFORMATION_CLASS.KeyFlagsInformation
    [<Literal>]
    let private KeyFlagsInformation = 5

    /// KEY_FLAGS_INFORMATION is three ULONGs: Wow64Flags, KeyFlags, ControlFlags.
    [<Literal>]
    let private InformationLength = 12

    [<Literal>]
    let private KeyFlagsOffset = 4

    /// Lowest bit of KeyFlags: the key was created with REG_OPTION_VOLATILE.
    [<Literal>]
    let private Volatile = 1u

    /// Tells whether an open key is volatile, that is, whether it vanishes with its values when
    /// Windows restarts. Only reads: the key may be open for reading and nothing is changed.
    /// The key must be a real key, not one of the predefined roots (HKLM, HKCU).
    let isVolatile (key: RegistryKey) : Result<bool, string> =
        try
            if isNull key then
                Error "no registry key"
            else
                let information: byte[] = Array.zeroCreate InformationLength
                let mutable length = 0

                let status =
                    Native.NtQueryKey(key.Handle, KeyFlagsInformation, information, information.Length, &length)

                if status <> 0 then
                    Error(sprintf "NtQueryKey(KeyFlagsInformation) -> NTSTATUS 0x%08X" status)
                elif length < KeyFlagsOffset + 4 then
                    Error(sprintf "NtQueryKey(KeyFlagsInformation) returned %d bytes" length)
                else
                    Ok((BitConverter.ToUInt32(information, KeyFlagsOffset) &&& Volatile) <> 0u)
        with error ->
            Error(Errors.describe error)

/// Markers that outlive the service but not a restart of Windows: the values of a volatile
/// registry key (DESIGN.md, section 9.5). In production the key is
/// HKLM\SOFTWARE\UplinkAutoSwitch\Volatile, which only SYSTEM and administrators can write.
///
/// Windows honours "volatile" only when a key is created: a key that somebody created before as
/// an ordinary key keeps its values across a restart of Windows, and those values would then be
/// read as the state of this boot. The store therefore works only on a key that Windows itself
/// reports as volatile. On any other key every operation returns Error and nothing is read,
/// written or deleted: such a key has to be deleted by an administrator, after which the store
/// creates it again, volatile, at the next marker.
///
/// The store keeps no state: every operation opens the key, proves it and closes it.
/// isVolatile is the proof (KeyFlags.isVolatile in production); tests replace it.
type MarkerStore(hive: RegistryHive, path: string, isVolatile: RegistryKey -> Result<bool, string>) =
    let sync = obj ()

    let location =
        let root =
            match hive with
            | RegistryHive.LocalMachine -> "HKLM"
            | RegistryHive.CurrentUser -> "HKCU"
            | other -> string other

        sprintf "%s\\%s" root path

    /// 64-bit view: the service and the scripts that read the key are 64-bit.
    let openRoot () : RegistryKey =
        RegistryKey.OpenBaseKey(hive, RegistryView.Registry64)

    /// Ok only for a key that is proven volatile.
    let prove (key: RegistryKey) : Result<unit, string> =
        let answer =
            try
                isVolatile key
            with error ->
                Error(Errors.describe error)

        match answer with
        | Ok true -> Ok()
        | Ok false ->
            Error(
                sprintf
                    "%s is not a volatile key: its values would outlive a restart of Windows. Delete the key: it is created again, volatile, at the next marker"
                    location
            )
        | Error message -> Error(sprintf "cannot tell whether %s is volatile: %s" location message)

    let guarded (name: string) (work: RegistryKey -> Result<'T, string>) : Result<'T, string> =
        if String.IsNullOrWhiteSpace name then
            Error "the marker name is empty"
        elif String.IsNullOrWhiteSpace path then
            Error "the path of the marker key is empty"
        else
            lock sync (fun () ->
                try
                    use root = openRoot ()
                    work root
                with error ->
                    Error(sprintf "%s: %s" location (Errors.describe error)))

    /// The key of the service.
    static member ProductionHive: RegistryHive = RegistryHive.LocalMachine

    static member ProductionPath: string = @"SOFTWARE\UplinkAutoSwitch\Volatile"

    /// The store with the real proof.
    new(hive: RegistryHive, path: string) = MarkerStore(hive, path, KeyFlags.isVolatile)

    /// Hive and path, for messages.
    member _.Location: string = location

    /// The value of a marker; Ok None when it is not set. Never creates the key.
    member _.Get(name: string) : Result<string option, string> =
        guarded name (fun root ->
            use key = root.OpenSubKey(path, false)

            if isNull key then
                Ok None
            else
                prove key
                |> Result.map (fun () ->
                    match key.GetValue name with
                    | null -> None
                    | :? string as text -> Some text
                    | other -> Some(Convert.ToString(other, CultureInfo.InvariantCulture))))

    /// Sets a marker, creating the volatile key when it does not exist.
    member _.Set(name: string, value: string) : Result<unit, string> =
        guarded name (fun root ->
            // "Volatile" counts only if the key is created by this call: the proof tells.
            use key = root.CreateSubKey(path, true, RegistryOptions.Volatile)

            if isNull key then
                Error(sprintf "%s could not be created" location)
            else
                prove key
                |> Result.map (fun () ->
                    key.SetValue(name, (if isNull value then "" else value), RegistryValueKind.String)))

    /// Removes a marker; Ok also when it was not set. Never creates the key.
    member _.Remove(name: string) : Result<unit, string> =
        guarded name (fun root ->
            use key = root.OpenSubKey(path, true)

            if isNull key then
                Ok()
            else
                prove key |> Result.map (fun () -> key.DeleteValue(name, false)))
