#Requires -RunAsAdministrator
# Disattiva a mano ICS sulle tre connessioni della configurazione. Non tocca ICS direttamente: lo chiede
# al servizio UplinkAutoSwitch, l'unico componente che modifica ICS, con "UplinkAutoSwitch.exe ics off --json".
# Il servizio spegne lo sharing, lo rilegge spento e da li' lo TIENE spento (sospensione manuale) finche' non
# arriva SetICS.ps1 o "UplinkAutoSwitch.exe ics auto", o fino al riavvio di Windows.
# Qui si stampa l'esito EFFETTIVO, cioe' quello che il servizio ha riletto, e si esce con il codice della CLI:
#   0 riuscito, 1 il servizio ha risposto di no, 2 uso errato o prompt non elevato,
#   3 servizio non raggiungibile o eseguibile assente, 5 accesso negato.
# -Exe: percorso di UplinkAutoSwitch.exe. -PipeName: passato come "--pipe <nome>" (serve ai test).
param(
    [string]$Exe = 'C:\Program Files\UplinkAutoSwitch\UplinkAutoSwitch.exe',
    [string]$PipeName = ''
)

# Lancia UplinkAutoSwitch.exe e ne legge la riga JSON. Restituisce ExitCode, Text (l'output cosi' com'e')
# e Response (la riga JSON come oggetto, oppure $null se l'output non e' un oggetto JSON con "ok").
# Eseguibile che non parte: ExitCode 3 e il motivo in Text.
function Invoke-UplinkCli {
    param([string]$Exe, [string[]]$Arguments)
    # Il testo su stderr non deve diventare un errore che ferma lo script.
    $ErrorActionPreference = 'Continue'
    $output = @()
    $code = 3
    try {
        $output = @(& $Exe @Arguments 2>&1 | ForEach-Object { "$_" })
        $code = [int]$LASTEXITCODE
    } catch {
        $output = @("$Exe non parte: $($_.Exception.Message)")
        $code = 3
    }
    $response = $null
    foreach ($line in $output) {
        $text = $line.Trim()
        if (-not $text.StartsWith('{')) { continue }
        try {
            $parsed = ConvertFrom-Json -InputObject $text -ErrorAction Stop
            if ($null -ne $parsed -and $null -ne $parsed.PSObject.Properties['ok']) { $response = $parsed }
        } catch { }
    }
    New-Object psobject -Property @{ ExitCode = $code; Text = (($output -join ' ').Trim()); Response = $response }
}

# Un campo di testo della risposta, oppure il valore di riserva.
function Get-UplinkCliText($Response, [string]$Name, [string]$Default) {
    if ($null -ne $Response -and $null -ne $Response.PSObject.Properties[$Name] -and $Response.$Name) { return [string]$Response.$Name }
    return $Default
}

# Gli avvisi della risposta ("warnings"): la richiesta e' riuscita, ma qualcosa di contorno no
# (impostazione non salvata, riavvio della scheda fallito). Una riga gialla per avviso.
function Write-UplinkCliWarnings($Response) {
    if ($null -eq $Response -or $null -eq $Response.PSObject.Properties['warnings']) { return }
    foreach ($warning in @($Response.warnings | Where-Object { $_ })) {
        Write-Host "ATTENZIONE: $warning" -ForegroundColor Yellow
    }
}

# Chiede "ics off" al servizio, stampa l'esito effettivo e restituisce il codice di uscita.
function Invoke-UnsetIcs {
    param([string]$Exe, [string]$PipeName = '')
    if (-not (Test-Path -LiteralPath $Exe -PathType Leaf)) {
        Write-Host "ICS NON spento (not-installed): $Exe non esiste. Il servizio UplinkAutoSwitch e' installato? (UplinkAutoSwitch.exe install)" -ForegroundColor Red
        return 3
    }
    $arguments = @('ics', 'off', '--json')
    if ($PipeName) { $arguments += @('--pipe', $PipeName) }
    $cli = Invoke-UplinkCli -Exe $Exe -Arguments $arguments
    $response = $cli.Response

    if ($cli.ExitCode -eq 0 -and $null -ne $response -and $response.ok -is [bool] -and $response.ok) {
        $changed = @()
        if ($null -ne $response.PSObject.Properties['changed']) { $changed = @($response.changed | Where-Object { $_ }) }
        if ($changed.Count -gt 0) {
            Write-Host "ICS spento e verificato. Era attivo su [$($changed -join ', ')]."
        } else {
            Write-Host "ICS spento e verificato."
        }
        Write-Host "Resta spento finche' non esegui SetICS.ps1 o 'UplinkAutoSwitch.exe ics auto', o fino al riavvio di Windows."
        Write-UplinkCliWarnings $response
        return 0
    }

    $fallback = "exit-$($cli.ExitCode)"
    switch ($cli.ExitCode) {
        1 { $fallback = 'error' }
        2 { $fallback = 'usage' }
        3 { $fallback = 'not-running' }
        5 { $fallback = 'access-denied' }
    }
    $code = Get-UplinkCliText $response 'code' $fallback
    $text = $cli.Text
    if (-not $text) { $text = 'nessun output da UplinkAutoSwitch.exe' }
    $message = Get-UplinkCliText $response 'message' $text
    Write-Host "ICS NON spento ($code): $message" -ForegroundColor Red
    # Una CLI che esce con 0 senza una risposta riuscita non e' un successo.
    if ($cli.ExitCode -eq 0) { return 1 }
    return $cli.ExitCode
}

exit (Invoke-UnsetIcs -Exe $Exe -PipeName $PipeName)
