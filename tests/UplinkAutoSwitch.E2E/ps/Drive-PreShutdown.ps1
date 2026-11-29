# End-to-end driver: uses the FUNCTIONS of the real Pre-Shutdown.ps1 (never its body) exactly as
# its main flow does around ICS: session, hold, pause, then confirm or leave through the finally
# block. Started by UplinkAutoSwitch.E2E against a simulated service; ASCII only.
param(
    [Parameter(Mandatory = $true)][string]$ScriptPath,
    [Parameter(Mandatory = $true)][string]$PipeName,
    [Parameter(Mandatory = $true)][ValidateSet('confirm', 'cancel')][string]$Mode,
    [Parameter(Mandatory = $true)][string]$GoFile,
    [Parameter(Mandatory = $true)][string]$ReadyFile,
    [Parameter(Mandatory = $true)][int]$ServerProcessId,
    [int]$TimeoutSeconds = 30)

$tokens = $null
$errors = $null
$ast = [System.Management.Automation.Language.Parser]::ParseFile($ScriptPath, [ref]$tokens, [ref]$errors)
if ($errors.Count -gt 0) { Write-Output "E2E-ERROR parse: $($errors[0].Message)"; exit 90 }
$functions = $ast.FindAll({ param($node) $node -is [System.Management.Automation.Language.FunctionDefinitionAst] }, $false)
. ([scriptblock]::Create((($functions | ForEach-Object { $_.Extent.Text }) -join "`n`n")))

$uplink = New-UplinkSession -PipeName $PipeName -ServerProcessId $ServerProcessId
$shutdownConfirmed = $false
try {
    $icsStep = Start-IcsShutdownHold -Session $uplink -TimeoutSeconds $TimeoutSeconds
    Write-Output ("E2E-HOLD ok={0} icsOn=[{1}]" -f $icsStep.Ok, (@($icsStep.IcsOn | Where-Object { $_ }) -join ','))
    if ($icsStep.Ok -isnot [bool] -or -not $icsStep.Ok) { exit 2 }

    # The pause of the real script (the Enter key): here the test says when to go on.
    [System.IO.File]::WriteAllText($ReadyFile, 'held')
    $watch = [System.Diagnostics.Stopwatch]::StartNew()
    while (-not (Test-Path -LiteralPath $GoFile)) {
        if ($watch.Elapsed.TotalSeconds -gt 180) { Write-Output 'E2E-ERROR no go within 180 s'; exit 91 }
        Start-Sleep -Milliseconds 50
    }
    if ($Mode -eq 'cancel') {
        # Esc, Ctrl+C or the failure of another step: the real script leaves with 2 from inside its try.
        Write-Output 'E2E-CANCEL'
        exit 2
    }

    $icsConfirmed = Confirm-IcsShutdown -Session $uplink -TimeoutSeconds $TimeoutSeconds
    Write-Output ("E2E-CONFIRM ok={0}" -f $icsConfirmed)
    if ($icsConfirmed -isnot [bool] -or -not $icsConfirmed) { exit 2 }
    $shutdownConfirmed = $true
    exit 73
} finally {
    Stop-IcsShutdownHold -Session $uplink -Confirmed $shutdownConfirmed
}
