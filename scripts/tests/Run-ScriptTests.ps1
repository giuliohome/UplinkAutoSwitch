# Run-ScriptTests.ps1
# Runs the tests of the PowerShell side of UplinkAutoSwitch: every *.Tests.ps1 next to this file.
# Prints one line per check ("ok   <name>" / "FAIL <name>: ...", "skip <name>: ..." when the PC lacks
# what a check needs), then a totals line. Exit code 0 when nothing failed, 1 otherwise.
#
#   powershell.exe -NoProfile -ExecutionPolicy Bypass -File Run-ScriptTests.ps1
#   pwsh -NoProfile -File Run-ScriptTests.ps1
#
# The tests run as the current, non-elevated user and change nothing on the PC: the scripts are never
# executed as a whole (only Pre-Shutdown.ps1 -DryRun is), their functions are loaded through the parser
# and called with a mock service on a random pipe name, a stand-in for UplinkAutoSwitch.exe and temporary
# folders.
#
# -Filter '<wildcard>'   run only the checks whose name matches
# -WorkDirectory <path>  where temporary files go; default: environment variable UPLINK_SCRIPT_TESTS_WORK,
#                        else %TEMP%\UplinkAutoSwitch.ScriptTests. The temporary files are removed at the
#                        end; the diff report Pre-Shutdown.diff.txt is left there.
# -TimeLimitSeconds <n>  the whole run is stopped after this long (default 900): see Stop-StuckTestRun.ps1
param([string]$Filter = '', [string]$WorkDirectory = '', [int]$TimeLimitSeconds = 900)

Set-StrictMode -Version 2
$ErrorActionPreference = 'Stop'

$testsDirectory = Split-Path -Parent $MyInvocation.MyCommand.Path
if (-not $WorkDirectory) { $WorkDirectory = $env:UPLINK_SCRIPT_TESTS_WORK }
if (-not $WorkDirectory) { $WorkDirectory = Join-Path ([System.IO.Path]::GetTempPath()) 'UplinkAutoSwitch.ScriptTests' }
$null = New-Item -ItemType Directory -Path $WorkDirectory -Force
$WorkDirectory = (Resolve-Path -LiteralPath $WorkDirectory).Path
$runDirectory = Join-Path $WorkDirectory ('run-' + $PID + '-' + [guid]::NewGuid().ToString('N').Substring(0, 8))
$null = New-Item -ItemType Directory -Path $runDirectory -Force

$TestState = @{
    Results = New-Object System.Collections.Generic.List[object]
    Filter = $Filter
    TestsDirectory = $testsDirectory
    ScriptsDirectory = Split-Path -Parent $testsDirectory
    RunDirectory = $runDirectory
    ReportDirectory = $WorkDirectory
    Processes = New-Object System.Collections.Generic.List[object]
    Host = New-Object System.Collections.Generic.List[object]
    Note = ''
}

. (Join-Path $testsDirectory 'TestHelpers.ps1')

$watch = [System.Diagnostics.Stopwatch]::StartNew()
try {
    # No run may last forever: a separate process stops this one, and what it started, at the time limit.
    $guard = New-Object System.Diagnostics.ProcessStartInfo
    $guard.FileName = Get-TestHostPath
    $guard.Arguments = ConvertTo-ArgumentText @('-NoProfile', '-ExecutionPolicy', 'Bypass', '-File',
        (Join-Path $testsDirectory 'Stop-StuckTestRun.ps1'), '-ParentId', [string]$PID, '-Seconds', [string]$TimeLimitSeconds)
    $guard.UseShellExecute = $false
    $guard.CreateNoWindow = $true
    $TestState.Processes.Add([System.Diagnostics.Process]::Start($guard))

    foreach ($file in @(Get-ChildItem -LiteralPath $testsDirectory -Filter '*.Tests.ps1' | Sort-Object Name)) {
        try {
            & $file.FullName
        } catch {
            Add-TestResult 'FAIL' ('[' + $file.Name + '] the test file stopped') ([string]$_.Exception.Message)
        }
    }
} finally {
    # Nothing started by the tests may outlive them.
    foreach ($process in $TestState.Processes) {
        try {
            if (-not $process.HasExited) {
                $process.Kill()
                $null = $process.WaitForExit(5000)
            }
        } catch { }
    }
    foreach ($attempt in 1..5) {
        try {
            if (Test-Path -LiteralPath $runDirectory) { Remove-Item -LiteralPath $runDirectory -Recurse -Force -ErrorAction Stop }
            break
        } catch {
            Start-Sleep -Milliseconds 200
        }
    }
}

$passed = @($TestState.Results | Where-Object { $_.Outcome -eq 'ok' }).Count
$failed = @($TestState.Results | Where-Object { $_.Outcome -eq 'FAIL' }).Count
$skipped = @($TestState.Results | Where-Object { $_.Outcome -eq 'skip' }).Count
$total = $TestState.Results.Count
Microsoft.PowerShell.Utility\Write-Host ('Totals: total={0} passed={1} failed={2} skipped={3} - PowerShell {4} ({5}), {6:N0} s' -f `
        $total, $passed, $failed, $skipped, $PSVersionTable.PSVersion, $PSVersionTable.PSEdition, $watch.Elapsed.TotalSeconds)
if ($failed -gt 0 -or $total -eq 0) { exit 1 }
exit 0
