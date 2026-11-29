#Requires -RunAsAdministrator
# Attiva a mano ICS verso il lato privato. Non tocca ICS direttamente: lo chiede al servizio UplinkAutoSwitch,
# l'unico componente che modifica ICS, con "UplinkAutoSwitch.exe ics on --json".
# Il servizio sceglie la sorgente (il cavo se e' Up, altrimenti la Wi-Fi solo se e' Up sulla rete di casa),
# spegne lo sharing esistente, attiva quello nuovo, lo rilegge e riavvia la scheda del lato privato.
# Qui si stampa l'esito EFFETTIVO, cioe' quello che il servizio ha riletto, e si esce con il codice della CLI:
#   0 riuscito, 1 il servizio ha risposto di no (per esempio durante uno spegnimento: hold-active),
#   2 uso errato o prompt non elevato, 3 servizio non raggiungibile o eseguibile assente, 5 accesso negato.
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

# I nomi di un lato ("public" o "private") dell'oggetto "ics" della risposta, separati da virgola.
function Get-UplinkCliSide($Ics, [string]$Side) {
    if ($null -eq $Ics -or $null -eq $Ics.PSObject.Properties[$Side]) { return '' }
    (@($Ics.$Side | Where-Object { $_ }) -join ', ')
}

# Gli avvisi della risposta ("warnings"): la richiesta e' riuscita, ma qualcosa di contorno no
# (impostazione non salvata, riavvio della scheda fallito). Una riga gialla per avviso.
function Write-UplinkCliWarnings($Response) {
    if ($null -eq $Response -or $null -eq $Response.PSObject.Properties['warnings']) { return }
    foreach ($warning in @($Response.warnings | Where-Object { $_ })) {
        Write-Host "ATTENZIONE: $warning" -ForegroundColor Yellow
    }
}

# Chiede "ics on" al servizio, stampa l'esito effettivo e restituisce il codice di uscita.
function Invoke-SetIcs {
    param([string]$Exe, [string]$PipeName = '')
    if (-not (Test-Path -LiteralPath $Exe -PathType Leaf)) {
        Write-Host "ICS NON attivato (not-installed): $Exe non esiste. Il servizio UplinkAutoSwitch e' installato? (UplinkAutoSwitch.exe install)" -ForegroundColor Red
        return 3
    }
    $arguments = @('ics', 'on', '--json')
    if ($PipeName) { $arguments += @('--pipe', $PipeName) }
    $cli = Invoke-UplinkCli -Exe $Exe -Arguments $arguments
    $response = $cli.Response
    $ics = $null
    if ($null -ne $response -and $null -ne $response.PSObject.Properties['ics']) { $ics = $response.ics }

    if ($cli.ExitCode -eq 0 -and $null -ne $response -and $response.ok -is [bool] -and $response.ok) {
        $source = Get-UplinkCliSide $ics 'public'
        $target = Get-UplinkCliSide $ics 'private'
        if ($source -and $target) {
            Write-Host "ICS attivo e verificato: $source -> $target."
        } else {
            Write-Host "ICS attivo e verificato."
        }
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
    Write-Host "ICS NON attivato ($code): $message" -ForegroundColor Red
    if ($null -ne $ics) {
        Write-Host "Stato attuale: public=[$(Get-UplinkCliSide $ics 'public')] private=[$(Get-UplinkCliSide $ics 'private')]." -ForegroundColor Red
    }
    # Una CLI che esce con 0 senza una risposta riuscita non e' un successo.
    if ($cli.ExitCode -eq 0) { return 1 }
    return $cli.ExitCode
}

exit (Invoke-SetIcs -Exe $Exe -PipeName $PipeName)
