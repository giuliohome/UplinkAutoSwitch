# Test driver for UplinkPipeClient.ps1: runs one scenario against a pipe server started by an
# xunit test and prints one "key: value" line per fact. Windows PowerShell 5.1, pure ASCII.
# It talks to the pipe it is given and to nothing else.
param(
    [Parameter(Mandatory = $true)][string]$PipeName,
    [Parameter(Mandatory = $true)][string]$Scenario,
    [int]$TimeoutSeconds = 5,
    [int]$HoldSeconds = 120
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

. (Join-Path $PSScriptRoot 'UplinkPipeClient.ps1')

function Say([string]$Text) {
    [Console]::Out.WriteLine($Text)
    [Console]::Out.Flush()
}

function Show-Answer([string]$Label, $Answer) {
    Say ('{0}: status={1} ok={2} code={3} id={4} message={5}' -f $Label, $Answer.Status, $Answer.Ok, $Answer.Code, $Answer.Id, $Answer.Message)
}

# A property of an answer, or $null when the answer has none of that name.
function Get-Field($Object, [string]$Name) {
    if ($null -eq $Object) { return $null }
    $property = $Object.PSObject.Properties[$Name]
    if ($null -eq $property) { return $null }
    return $property.Value
}

# Number of items of a list of an answer; 0 for a missing or empty one.
function Get-Count($Value) {
    if ($null -eq $Value) { return 0 }
    return @($Value).Count
}

function Open-Checked {
    $watch = [System.Diagnostics.Stopwatch]::StartNew()
    $opened = Open-UplinkSession -PipeName $PipeName -TimeoutSeconds $TimeoutSeconds
    Say ('open: status={0} ms={1} message={2}' -f $opened.Status, $watch.ElapsedMilliseconds, $opened.Message)
    return $opened
}

Say ('powershell: {0}' -f $PSVersionTable.PSVersion)

switch ($Scenario) {

    # What Pre-Shutdown.ps1 does: prepare, a slow confirm with progress, more requests on the
    # same connection, then the process ends without closing anything.
    'session' {
        $session = Open-Checked
        if ($session.Status -ne 'ok') { exit 3 }

        $prepare = Invoke-UplinkRequest -Session $session -Command 'shutdown-prepare' -TimeoutSeconds 20
        Show-Answer 'prepare' $prepare
        $ics = Get-Field $prepare.Response 'ics'
        $changed = Get-Field $prepare.Response 'changed'
        Say ('prepare-details: public={0} private={1} changed={2}' -f (Get-Count (Get-Field $ics 'public')), (Get-Count (Get-Field $ics 'private')), (@($changed) -join '+'))

        $watch = [System.Diagnostics.Stopwatch]::StartNew()
        $confirm = Invoke-UplinkRequest -Session $session -Command 'shutdown-confirm' -TimeoutSeconds 30 -ProgressSeconds 1 -Progress {
            param($seconds)
            Say ('progress: {0}' -f $seconds)
        }
        Show-Answer 'confirm' $confirm
        Say ('confirm-ms: {0}' -f $watch.ElapsedMilliseconds)

        $status = Invoke-UplinkRequest -Session $session -Command 'status' -TimeoutSeconds 20
        Show-Answer 'status' $status
        $snapshot = Get-Field $status.Response 'status'
        Say ('status-details: mode={0} holdSessions={1} icsKnown={2} ssid={3}' -f (Get-Field $snapshot 'mode'), (Get-Field $snapshot 'holdSessions'), (Get-Field $snapshot 'icsKnown'), (Get-Field $snapshot 'ssid'))

        $cancel = Invoke-UplinkRequest -Session $session -Command 'shutdown-cancel' -Confirmed -TimeoutSeconds 20
        Show-Answer 'cancel' $cancel

        Say ('alive: {0}' -f (Test-UplinkSession -Session $session))
        Say 'done'
        exit 0
    }

    # Connects, sends one request and sleeps until it is killed.
    'hold' {
        $session = Open-Checked
        if ($session.Status -ne 'ok') { exit 3 }
        $status = Invoke-UplinkRequest -Session $session -Command 'status' -TimeoutSeconds 20
        Show-Answer 'status' $status
        Say 'READY'
        Start-Sleep -Seconds $HoldSeconds
        exit 0
    }

    # Only connects: for a missing pipe, a busy one, one this account may not open.
    'open' {
        $session = Open-Checked
        Close-UplinkSession -Session $session
        Close-UplinkSession -Session $session
        Say ('closed: status={0}' -f $session.Status)
        $late = Invoke-UplinkRequest -Session $session -Command 'status' -TimeoutSeconds 1
        Show-Answer 'after-close' $late
        exit 0
    }

    # A request that times out here; the next one must get its own answer, not the late one.
    'timeout' {
        $session = Open-Checked
        if ($session.Status -ne 'ok') { exit 3 }
        $watch = [System.Diagnostics.Stopwatch]::StartNew()
        $slow = Invoke-UplinkRequest -Session $session -Command 'shutdown-prepare' -TimeoutSeconds 1
        Show-Answer 'slow' $slow
        Say ('slow-ms: {0}' -f $watch.ElapsedMilliseconds)
        Say ('alive: {0}' -f (Test-UplinkSession -Session $session))
        $next = Invoke-UplinkRequest -Session $session -Command 'status' -TimeoutSeconds 20
        Show-Answer 'next' $next
        Close-UplinkSession -Session $session
        exit 0
    }

    # The server stops while the session is idle: seen without sending anything, then by a request.
    'server-stop' {
        $session = Open-Checked
        if ($session.Status -ne 'ok') { exit 3 }
        $status = Invoke-UplinkRequest -Session $session -Command 'status' -TimeoutSeconds 20
        Show-Answer 'status' $status
        Say ('alive-before: {0}' -f (Test-UplinkSession -Session $session))
        Say 'READY'
        $watch = [System.Diagnostics.Stopwatch]::StartNew()
        while ((Test-UplinkSession -Session $session) -and $watch.ElapsedMilliseconds -lt 20000) {
            Start-Sleep -Milliseconds 20
        }
        Say ('alive-after: {0}' -f (Test-UplinkSession -Session $session))
        $late = Invoke-UplinkRequest -Session $session -Command 'status' -TimeoutSeconds 5
        Show-Answer 'late' $late
        $again = Invoke-UplinkRequest -Session $session -Command 'status' -TimeoutSeconds 5
        Show-Answer 'again' $again
        Close-UplinkSession -Session $session
        exit 0
    }

    # One request on a connection the server may refuse (too many connections).
    'once' {
        $session = Open-Checked
        if ($session.Status -ne 'ok') { exit 3 }
        $status = Invoke-UplinkRequest -Session $session -Command 'status' -TimeoutSeconds 10
        Show-Answer 'status' $status
        $again = Invoke-UplinkRequest -Session $session -Command 'status' -TimeoutSeconds 2
        Show-Answer 'again' $again
        Close-UplinkSession -Session $session
        exit 0
    }

    default {
        Say ('unknown scenario: {0}' -f $Scenario)
        exit 2
    }
}
