# The time limit of the test run itself: Stop-StuckTestRun.ps1 against a pretend run started here.
# Only processes started by these checks are stopped.

$watchdogPath = Join-Path $TestState.TestsDirectory 'Stop-StuckTestRun.ps1'

# A pretend test run: a PowerShell that starts a process of its own, prints the number of that process
# and then sleeps. Returns Run (the pretend run) and Child (the process it started).
function Start-PretendRun([int]$SleepSeconds) {
    $script = Join-Path (New-TestDirectory 'pretend run') 'Pretend-Run.ps1'
    Write-TestFile $script (@(
            'param([int]$SleepSeconds)',
            '$info = New-Object System.Diagnostics.ProcessStartInfo',
            '$info.FileName = (Get-Process -Id $PID).Path',
            '$info.Arguments = ''-NoProfile -Command "Start-Sleep -Seconds 120"''',
            '$info.UseShellExecute = $false',
            '$info.CreateNoWindow = $true',
            '$child = [System.Diagnostics.Process]::Start($info)',
            '[Console]::Out.WriteLine($child.Id)',
            '[Console]::Out.Flush()',
            'Start-Sleep -Seconds $SleepSeconds') -join "`n")
    $info = New-Object System.Diagnostics.ProcessStartInfo
    $info.FileName = Get-TestHostPath
    $info.Arguments = ConvertTo-ArgumentText @('-NoProfile', '-ExecutionPolicy', 'Bypass', '-File', $script, '-SleepSeconds', [string]$SleepSeconds)
    $info.UseShellExecute = $false
    $info.CreateNoWindow = $true
    $info.RedirectStandardOutput = $true
    $run = [System.Diagnostics.Process]::Start($info)
    $TestState.Processes.Add($run)
    $read = $run.StandardOutput.ReadLineAsync()
    if (-not $read.Wait(60000)) { throw 'the pretend run did not start its process within 60 s' }
    $number = [string]$read.Result
    if ($number -notmatch '^[1-9]\d*$') { throw ('the pretend run printed "' + $number + '" instead of a process number') }
    $child = [System.Diagnostics.Process]::GetProcessById([int]$number)
    # Opened now, while that process is certainly the one just started: the number cannot go to another
    # process as long as this handle is open.
    $null = $child.Handle
    if ($child.StartTime -lt $run.StartTime) { throw 'the process found is older than the pretend run: it is not the one it started' }
    $TestState.Processes.Add($child)
    New-Object psobject -Property @{ Run = $run; Child = $child }
}

function Stop-PretendRun($Pretend) {
    if ($null -eq $Pretend) { return }
    foreach ($process in @($Pretend.Run, $Pretend.Child)) {
        try {
            if (-not $process.HasExited) {
                $process.Kill()
                $null = $process.WaitForExit(5000)
            }
        } catch { }
    }
}

function Invoke-Watchdog([int]$ParentId, [int]$Seconds) {
    Invoke-TestProcess -FilePath (Get-TestHostPath) -TimeoutSeconds 90 -Arguments @(
        '-NoProfile', '-ExecutionPolicy', 'Bypass', '-File', $watchdogPath, '-ParentId', [string]$ParentId, '-Seconds', [string]$Seconds)
}

Test-Case 'runner: the watchdog stops a run that is still going at its time limit, together with the process the run started' {
    $pretend = $null
    try {
        $pretend = Start-PretendRun 120
        $watchdog = Invoke-Watchdog $pretend.Run.Id 1
        Assert-False $watchdog.TimedOut 'the watchdog ended'
        Assert-Equal 1 $watchdog.ExitCode 'exit code of the watchdog'
        Assert-Equal @('FAIL the test run was still going after 1 s and has been stopped') @($watchdog.Output) 'what the watchdog prints'
        Assert-True ($pretend.Run.WaitForExit(10000)) 'the run was stopped'
        Assert-True ($pretend.Child.WaitForExit(10000)) 'the process started by the run was stopped'
    } finally { Stop-PretendRun $pretend }
}

Test-Case 'runner: the watchdog ends by itself and stops nothing when the run ends before the time limit' {
    $pretend = $null
    try {
        $pretend = Start-PretendRun 2
        $watch = [System.Diagnostics.Stopwatch]::StartNew()
        $watchdog = Invoke-Watchdog $pretend.Run.Id 600
        Assert-False $watchdog.TimedOut 'the watchdog ended'
        Assert-Equal 0 $watchdog.ExitCode 'exit code of the watchdog'
        Assert-Equal @() @($watchdog.Output) 'the watchdog prints nothing'
        Assert-True ($watch.Elapsed.TotalSeconds -lt 60) 'it ended soon after the run, not at the time limit'
        Assert-True ($pretend.Run.WaitForExit(5000)) 'the run ended by itself'
        Assert-False $pretend.Child.HasExited 'the process started by the run is left alone'
    } finally { Stop-PretendRun $pretend }
}

Test-Case 'runner: the watchdog does nothing when the run is already gone' {
    # A process number that is not in use: the one of a process that has just ended.
    $info = New-Object System.Diagnostics.ProcessStartInfo
    $info.FileName = Get-TestHostPath
    $info.Arguments = '-NoProfile -Command "exit 0"'
    $info.UseShellExecute = $false
    $info.CreateNoWindow = $true
    $gone = [System.Diagnostics.Process]::Start($info)
    $TestState.Processes.Add($gone)
    Assert-True ($gone.WaitForExit(60000)) 'the short process ended'
    # $gone keeps its handle, so its number is not given to another process while the watchdog runs.
    $watchdog = Invoke-Watchdog $gone.Id 600
    Assert-False $watchdog.TimedOut 'the watchdog ended'
    Assert-Equal 0 $watchdog.ExitCode 'exit code of the watchdog'
    Assert-Equal @() @($watchdog.Output) 'the watchdog prints nothing'
}
