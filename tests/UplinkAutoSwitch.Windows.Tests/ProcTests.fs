module UplinkAutoSwitch.Windows.Tests.ProcTests

open System
open System.Diagnostics
open System.IO
open Xunit
open UplinkAutoSwitch.Windows
open UplinkAutoSwitch.Windows.Tests.Support

// The commands run here are cmd.exe, sort.exe and ping.exe towards 127.0.0.1: they change nothing.

let private system (name: string) : string =
    Path.Combine(Environment.SystemDirectory, name)

let private stillRunning (processId: int) (name: string) : bool =
    try
        use found = Process.GetProcessById processId
        (not found.HasExited) && found.ProcessName.Equals(name, StringComparison.OrdinalIgnoreCase)
    with _ ->
        false

[<Fact>]
let ``the output and the exit code of a command are returned`` () =
    within 60.0 (fun () ->
        let result = Proc.run (system "cmd.exe") [ "/c"; "echo hello" ] (TimeSpan.FromSeconds 30.0)
        Assert.Equal(Some 0, result.ExitCode)
        Assert.Equal("hello\r\n", result.Output)
        Assert.False result.TimedOut
        Assert.Equal("", result.Error)
        Assert.True(result.ProcessId > 0))

[<Fact>]
let ``what a command writes to standard error follows its standard output, and a failing exit code is kept`` () =
    within 60.0 (fun () ->
        let result =
            Proc.run (system "cmd.exe") [ "/c"; "echo to-output& echo to-error 1>&2& exit /b 3" ] (TimeSpan.FromSeconds 30.0)

        Assert.Equal(Some 3, result.ExitCode)
        Assert.False result.TimedOut
        let output = result.Output.IndexOf("to-output", StringComparison.Ordinal)
        let error = result.Output.IndexOf("to-error", StringComparison.Ordinal)
        Assert.True(output >= 0, result.Output)
        Assert.True(error > output, result.Output))

[<Fact>]
let ``a command that does not end within the time limit is killed`` () =
    within 60.0 (fun () ->
        let clock = Stopwatch.StartNew()
        // About a minute of pings to this computer, cut short after one second.
        let result = Proc.run (system "PING.EXE") [ "-n"; "60"; "127.0.0.1" ] (TimeSpan.FromSeconds 1.0)
        let elapsed = clock.Elapsed.TotalSeconds

        try
            Assert.True result.TimedOut
            Assert.Equal(None, result.ExitCode)
            Assert.Equal("", result.Error)
            Assert.InRange(elapsed, 0.9, 30.0)
            Assert.True(result.ProcessId > 0)
            // What it had printed before it was killed is not lost.
            Assert.Contains("127.0.0.1", result.Output)
            Assert.True(waitUntil 10.0 (fun () -> not (stillRunning result.ProcessId "PING")))
        finally
            // Whatever the assertions say, nothing started here is left running.
            if result.ProcessId > 0 && stillRunning result.ProcessId "PING" then
                try
                    use leftover = Process.GetProcessById result.ProcessId
                    leftover.Kill true
                with _ ->
                    ())

[<Fact>]
let ``a command that waits for input gets none and ends at once`` () =
    within 60.0 (fun () ->
        // sort.exe without arguments reads its input to the end.
        let result = Proc.run (system "sort.exe") [] (TimeSpan.FromSeconds 30.0)
        Assert.False result.TimedOut
        Assert.Equal(Some 0, result.ExitCode)
        Assert.Equal("", result.Output))

[<Fact>]
let ``a command that cannot be started gives its reason, not an exception`` () =
    within 60.0 (fun () ->
        use folder = new TempFolder()
        let result = Proc.run (folder.File "no-such-command.exe") [ "x" ] (TimeSpan.FromSeconds 5.0)
        Assert.Equal(None, result.ExitCode)
        Assert.False result.TimedOut
        Assert.Equal(0, result.ProcessId)
        Assert.Equal("", result.Output)
        Assert.StartsWith("Win32Exception 0x80004005:", result.Error))

[<Fact>]
let ``no file name at all gives a reason, not an exception`` () =
    within 60.0 (fun () ->
        for fileName in [ null; "" ] do
            let result = Proc.run fileName [] (TimeSpan.FromSeconds 5.0)
            Assert.Equal(None, result.ExitCode)
            Assert.NotEqual<string>("", result.Error))

[<Fact>]
let ``an argument with spaces reaches the command as one argument`` () =
    within 60.0 (fun () ->
        use folder = new TempFolder()
        let file = folder.File "name with spaces.txt"
        File.WriteAllText(file, "b\r\na\r\n")
        // sort.exe <file>: a path split at its spaces would not be found.
        let result = Proc.run (system "sort.exe") [ file ] (TimeSpan.FromSeconds 30.0)
        Assert.Equal(Some 0, result.ExitCode)
        Assert.Equal("a\r\nb\r\n", result.Output))
