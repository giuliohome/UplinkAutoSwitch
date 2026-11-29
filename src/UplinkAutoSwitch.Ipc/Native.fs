namespace UplinkAutoSwitch.Ipc

open System.Runtime.InteropServices
open System.Text
open Microsoft.Win32.SafeHandles

/// Win32 calls that System.IO.Pipes does not expose.
module internal Native =
    [<DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode, ExactSpelling = true)>]
    extern bool WaitNamedPipeW(string name, uint32 timeoutMilliseconds)

    [<DllImport("kernel32.dll", SetLastError = true, ExactSpelling = true)>]
    extern bool GetNamedPipeServerProcessId(SafePipeHandle pipe, uint32& serverProcessId)

    [<DllImport("kernel32.dll", SetLastError = true, ExactSpelling = true)>]
    extern bool GetNamedPipeClientProcessId(SafePipeHandle pipe, uint32& clientProcessId)

    [<DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode, ExactSpelling = true)>]
    extern bool GetNamedPipeClientComputerNameW(SafePipeHandle pipe, StringBuilder clientComputerName, uint32 length)

    [<Literal>]
    let ErrorFileNotFound = 2

    /// True when at least one server instance of the pipe exists, free or busy. It does not open
    /// the pipe, so the server sees no connection (File.Exists and Test-Path would open one).
    /// Connect(timeout) alone cannot tell a missing pipe from a busy one: both end in a timeout.
    let pipeExists (pipeName: string) : bool =
        if WaitNamedPipeW(@"\\.\pipe\" + pipeName, 1u) then
            true
        else
            Marshal.GetLastPInvokeError() <> ErrorFileNotFound

    let serverProcessId (pipe: SafePipeHandle) : Result<int, string> =
        let mutable processId = 0u

        if GetNamedPipeServerProcessId(pipe, &processId) then
            Ok(int processId)
        else
            Error(sprintf "GetNamedPipeServerProcessId failed with error %d" (Marshal.GetLastPInvokeError()))

    /// Process that opened the client end. For the log only: by the time it is read that process
    /// may be gone, and it says nothing about the token that passed the access check.
    let clientProcessId (pipe: SafePipeHandle) : int option =
        let mutable processId = 0u

        if GetNamedPipeClientProcessId(pipe, &processId) then
            Some(int processId)
        else
            None

    /// Name or address of the computer a client connected from, when it reached the pipe
    /// through the file sharing of Windows (\\computer\pipe\name, also from this computer itself).
    /// None for a client that opened the pipe locally: Windows then has no such name to give
    /// (ERROR_PIPE_LOCAL). Call it on the server end of a connected pipe.
    let remoteClientName (pipe: SafePipeHandle) : string option =
        let name = StringBuilder 260

        if GetNamedPipeClientComputerNameW(pipe, name, uint32 name.Capacity) then
            Some(name.ToString())
        else
            None
