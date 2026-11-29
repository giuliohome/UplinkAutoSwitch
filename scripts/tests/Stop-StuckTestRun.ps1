# Stop-StuckTestRun.ps1
# Started by Run-ScriptTests.ps1 as a separate process. It ends by itself as soon as the test run ends.
# If the run is still going after -Seconds, it stops the processes the run started and then the run
# itself: a check that hangs cannot keep the run, or what the run started, alive forever.
param(
    [Parameter(Mandatory = $true)][int]$ParentId,
    [Parameter(Mandatory = $true)][int]$Seconds
)

$ErrorActionPreference = 'SilentlyContinue'
$parent = Get-Process -Id $ParentId
if ($null -eq $parent) { exit 0 }
# The start time tells this process from another one that got the same number later.
$started = $parent.StartTime
$deadline = [DateTime]::UtcNow.AddSeconds($Seconds)
while ([DateTime]::UtcNow -lt $deadline) {
    $current = Get-Process -Id $ParentId
    if ($null -eq $current -or $current.StartTime -ne $started) { exit 0 }
    Start-Sleep -Milliseconds 500
}
$current = Get-Process -Id $ParentId
if ($null -eq $current -or $current.StartTime -ne $started) { exit 0 }

[Console]::Out.WriteLine(('FAIL the test run was still going after {0} s and has been stopped' -f $Seconds))
foreach ($child in @(Get-CimInstance Win32_Process -Filter "ParentProcessId = $ParentId")) {
    if ($child.ProcessId -eq $PID) { continue }
    # Process numbers are reused: a process older than the run only has, as the number of its parent,
    # the number the run got later. It was not started by the run and is left alone.
    if ($null -eq $child.CreationDate -or $child.CreationDate -lt $started) { continue }
    Stop-Process -Id $child.ProcessId -Force
}
Stop-Process -Id $ParentId -Force
exit 1
