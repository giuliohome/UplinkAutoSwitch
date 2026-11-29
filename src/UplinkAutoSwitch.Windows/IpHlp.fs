namespace UplinkAutoSwitch.Windows

open System
open System.Runtime.InteropServices
open UplinkAutoSwitch

/// What GetIfEntry2 says about one interface: the fields behind the Status column of
/// Get-NetAdapter.
type IfStatus =
    { /// IF_OPER_STATUS: 1 up, 2 down, 3 testing, 4 unknown, 5 dormant, 6 not present,
      /// 7 lower layer down.
      Operational: int
      /// NET_IF_ADMIN_STATUS: 1 up, 2 down, 3 testing.
      Administrative: int
      /// InterfaceAndOperStatusFlags: bit 3 not authenticated, bit 4 not media connected, bit 6 low
      /// power. They only say why an interface is down, which the controller does not distinguish.
      Flags: byte }

/// State of a connection from the IP Helper API: ConvertInterfaceAliasToLuid + GetIfEntry2.
/// No WMI: one read costs about 0.2 ms, against about 100 ms for MSFT_NetAdapter.
module IpHlp =
    module private Native =
        [<DllImport("iphlpapi.dll", CharSet = CharSet.Unicode, ExactSpelling = true);
          DefaultDllImportSearchPaths(DllImportSearchPath.System32)>]
        extern uint32 ConvertInterfaceAliasToLuid(string interfaceAlias, uint64& interfaceLuid)

        [<DllImport("iphlpapi.dll", ExactSpelling = true); DefaultDllImportSearchPaths(DllImportSearchPath.System32)>]
        extern uint32 GetIfEntry2(nativeint row)

    // MIB_IF_ROW2 (netioapi.h): 1352 bytes. Its 8-byte members keep the same offsets on every
    // Windows architecture.
    [<Literal>]
    let private RowSize = 1352

    [<Literal>]
    let private AliasOffset = 28

    /// Alias is WCHAR[IF_MAX_STRING_SIZE + 1].
    [<Literal>]
    let private AliasLength = 257

    [<Literal>]
    let private FlagsOffset = 1152

    [<Literal>]
    let private OperStatusOffset = 1156

    [<Literal>]
    let private AdminStatusOffset = 1160

    [<Literal>]
    let private ErrorFileNotFound = 2u

    [<Literal>]
    let private ErrorInvalidParameter = 87u

    [<Literal>]
    let private ErrorNotFound = 1168u

    /// The state the controller works with (DESIGN.md, section 11): "Not Present" is Absent,
    /// operational 1 is Up, operational 2 with administrative 2 is AdminDisabled, anything else
    /// is Disconnected. These are the conditions the PowerShell controller tested on the Status
    /// and AdminStatus of Get-NetAdapter.
    let classify (status: IfStatus) : AdapterState =
        match status.Operational, status.Administrative with
        | 6, _ -> Absent
        | 1, _ -> Up
        | 2, 2 -> AdminDisabled
        | _ -> Disconnected

    let private aliasOf (row: nativeint) : string =
        let text = Marshal.PtrToStringUni(row + nativeint AliasOffset, AliasLength)

        match text.IndexOf '\000' with
        | -1 -> text
        | index -> text.Substring(0, index)

    /// The interface with this alias; Ok None when there is none.
    /// The row returned by Windows must carry the alias that was asked for. That check is not a
    /// formality: an empty alias, for one, is converted without error to the identifier of some
    /// filter interface that is up. It also proves the offsets above against the running system
    /// at every read.
    let read (alias: string) : Result<IfStatus option, string> =
        if String.IsNullOrEmpty alias then
            Ok None
        else
            let mutable luid = 0UL

            match Native.ConvertInterfaceAliasToLuid(alias, &luid) with
            | 0u ->
                let row = Marshal.AllocHGlobal RowSize

                try
                    for offset in 0 .. 8 .. RowSize - 8 do
                        Marshal.WriteInt64(row, offset, 0L)

                    Marshal.WriteInt64(row, 0, int64 luid)

                    match Native.GetIfEntry2 row with
                    | 0u ->
                        let actual = aliasOf row

                        if String.Equals(actual, alias, StringComparison.OrdinalIgnoreCase) then
                            Ok(
                                Some
                                    { Operational = Marshal.ReadInt32(row, OperStatusOffset)
                                      Administrative = Marshal.ReadInt32(row, AdminStatusOffset)
                                      Flags = Marshal.ReadByte(row, FlagsOffset) }
                            )
                        else
                            Error(sprintf "GetIfEntry2(%s) returned the interface '%s'" alias actual)
                    | ErrorFileNotFound
                    | ErrorNotFound -> Ok None
                    | code -> Error(sprintf "GetIfEntry2(%s) -> Win32 error %d" alias code)
                finally
                    Marshal.FreeHGlobal row
            // ERROR_INVALID_PARAMETER is the answer for an alias no interface has.
            | ErrorInvalidParameter
            | ErrorFileNotFound
            | ErrorNotFound -> Ok None
            | code -> Error(sprintf "ConvertInterfaceAliasToLuid(%s) -> Win32 error %d" alias code)

    /// State of the connection with this name; Absent when no interface has it.
    let adapterState (alias: string) : Result<AdapterState, string> =
        read alias
        |> Result.map (fun found ->
            match found with
            | Some status -> classify status
            | None -> Absent)
