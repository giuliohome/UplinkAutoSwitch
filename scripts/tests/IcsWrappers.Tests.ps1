# SetICS.ps1 and UnsetICS.ps1: thin wrappers around "UplinkAutoSwitch.exe ics on|off --json".
#
# Both scripts start with '#Requires -RunAsAdministrator', so they cannot be run as they are by the
# non-elevated user who runs the tests. Their logic lives in functions (Invoke-SetIcs, Invoke-UnsetIcs):
# only the function definitions are loaded here, through the parser, and called with a stand-in for
# UplinkAutoSwitch.exe: a .cmd file that records its arguments, prints a prepared line and exits with a
# prepared code. One check runs the real scripts non-elevated and verifies that PowerShell refuses them
# before the stand-in is started.

$ErrorActionPreference = 'Continue'   # as in the real scripts, which do not set it
$setPath = Join-Path $TestState.ScriptsDirectory 'SetICS.ps1'
$unsetPath = Join-Path $TestState.ScriptsDirectory 'UnsetICS.ps1'

function Write-Host {
    param([Parameter(Position = 0)]$Object, $ForegroundColor, $BackgroundColor, [switch]$NoNewline)
    Add-HostLine $Object $ForegroundColor
}

# A stand-in for UplinkAutoSwitch.exe in a folder of its own (with a space in the name, as in
# "C:\Program Files"). -Line: what it prints on stdout; -ErrorLine: what it prints on stderr.
function New-FakeUplinkExe {
    param([string]$Line = '', [int]$ExitCode = 0, [string]$ErrorLine = '')
    $directory = New-TestDirectory 'fake exe'
    $ascii = New-Object System.Text.ASCIIEncoding
    $script = @(
        '@echo off',
        '>>"%~dp0args.txt" echo(%*',
        'if exist "%~dp0line.txt" type "%~dp0line.txt"',
        'if exist "%~dp0error.txt" type "%~dp0error.txt" 1>&2',
        ('exit /b ' + $ExitCode)
    ) -join "`r`n"
    [System.IO.File]::WriteAllText((Join-Path $directory 'UplinkAutoSwitch.cmd'), $script + "`r`n", $ascii)
    if ($Line) { [System.IO.File]::WriteAllText((Join-Path $directory 'line.txt'), $Line + "`r`n", $ascii) }
    if ($ErrorLine) { [System.IO.File]::WriteAllText((Join-Path $directory 'error.txt'), $ErrorLine + "`r`n", $ascii) }
    New-Object psobject -Property @{ Path = (Join-Path $directory 'UplinkAutoSwitch.cmd'); ArgsPath = (Join-Path $directory 'args.txt') }
}

# The command lines the stand-in received, one per start. ONE array object: do not wrap in @().
function Get-FakeArguments($Fake) {
    if (-not (Test-Path -LiteralPath $Fake.ArgsPath)) { return , @() }
    , @([System.IO.File]::ReadAllLines($Fake.ArgsPath) | ForEach-Object { $_.Trim() })
}

function Get-ResponseLine {
    param([string]$Ok = 'true', [string]$Code = 'ok', [string]$Message = '', [string]$Ics = 'null', [string]$Changed = '[]', [string]$Warnings = '')
    $extra = ''
    if ($Warnings) { $extra = ',"warnings":' + $Warnings }
    '{"v":1,"ok":' + $Ok + ',"code":"' + $Code + '","message":"' + $Message + '","ics":' + $Ics + ',"changed":' + $Changed + $extra + ',"status":null}'
}

$IcsUsb = '{"public":["Ethernet_Uplink"],"private":["Ethernet_Private"]}'
$IcsWifi = '{"public":["Wi-Fi 9"],"private":["Ethernet_Private"]}'
$IcsOff = '{"public":[],"private":[]}'
$LineStaysOff = "|Resta spento finche' non esegui SetICS.ps1 o 'UplinkAutoSwitch.exe ics auto', o fino al riavvio di Windows."

# ---------------------------------------------------------------------------------------------
# SetICS.ps1

Test-Case 'set-ics: ok prints the roles the service read back and returns 0; the exe gets "ics on --json"' {
    . ([scriptblock]::Create((Get-ScriptFunctionText -Path $setPath)))
    $fake = New-FakeUplinkExe -ExitCode 0 -Line (Get-ResponseLine -Message 'ICS enabled and verified: Ethernet_Uplink -> Ethernet_Private.' -Ics $IcsUsb)
    $code = Invoke-SetIcs -Exe $fake.Path
    Assert-Equal 0 $code 'exit code'
    Assert-Equal @('|ICS attivo e verificato: Ethernet_Uplink -> Ethernet_Private.') (Get-HostLines) 'lines'
    Assert-Equal @('ics on --json') (Get-FakeArguments $fake) 'arguments of the exe'
}

Test-Case 'set-ics: ok with warnings: the success line, then one yellow line per warning, returns 0' {
    . ([scriptblock]::Create((Get-ScriptFunctionText -Path $setPath)))
    $fake = New-FakeUplinkExe -ExitCode 0 -Line (Get-ResponseLine -Message 'on' -Ics $IcsUsb -Warnings '["ICS is as requested, but the restart of Ethernet_Private failed: simulated","the change is in effect but could not be saved"]')
    Assert-Equal 0 (Invoke-SetIcs -Exe $fake.Path) 'exit code'
    Assert-Equal @('|ICS attivo e verificato: Ethernet_Uplink -> Ethernet_Private.',
        'Yellow|ATTENZIONE: ICS is as requested, but the restart of Ethernet_Private failed: simulated',
        'Yellow|ATTENZIONE: the change is in effect but could not be saved') (Get-HostLines) 'lines'
}

Test-Case 'set-ics: ok with the Wi-Fi as source names the Wi-Fi' {
    . ([scriptblock]::Create((Get-ScriptFunctionText -Path $setPath)))
    $fake = New-FakeUplinkExe -ExitCode 0 -Line (Get-ResponseLine -Message 'ICS enabled and verified: Wi-Fi 9 -> Ethernet_Private.' -Ics $IcsWifi)
    Assert-Equal 0 (Invoke-SetIcs -Exe $fake.Path) 'exit code'
    Assert-Equal @('|ICS attivo e verificato: Wi-Fi 9 -> Ethernet_Private.') (Get-HostLines) 'lines'
}

Test-Case 'set-ics: -PipeName is passed through as "--pipe <name>"' {
    . ([scriptblock]::Create((Get-ScriptFunctionText -Path $setPath)))
    $fake = New-FakeUplinkExe -ExitCode 0 -Line (Get-ResponseLine -Ics $IcsUsb)
    Assert-Equal 0 (Invoke-SetIcs -Exe $fake.Path -PipeName 'UplinkScriptTest-wrapper') 'exit code'
    Assert-Equal @('ics on --json --pipe UplinkScriptTest-wrapper') (Get-FakeArguments $fake) 'arguments of the exe'
}

Test-Case 'set-ics: refused during a shutdown (hold-active, exit 1): red line with code and message, returns 1, no state line' {
    . ([scriptblock]::Create((Get-ScriptFunctionText -Path $setPath)))
    $fake = New-FakeUplinkExe -ExitCode 1 -Line (Get-ResponseLine -Ok 'false' -Code 'hold-active' -Message 'a shutdown is in progress: ICS stays off.')
    Assert-Equal 1 (Invoke-SetIcs -Exe $fake.Path) 'exit code'
    Assert-Equal @('Red|ICS NON attivato (hold-active): a shutdown is in progress: ICS stays off.') (Get-HostLines) 'lines'
}

Test-Case 'set-ics: ics-failed with the state read back (exit 1): second line with the current roles' {
    . ([scriptblock]::Create((Get-ScriptFunctionText -Path $setPath)))
    $fake = New-FakeUplinkExe -ExitCode 1 -Line (Get-ResponseLine -Ok 'false' -Code 'ics-failed' -Message 'ICS could not be enabled: verification failed' -Ics $IcsWifi)
    Assert-Equal 1 (Invoke-SetIcs -Exe $fake.Path) 'exit code'
    Assert-Equal @('Red|ICS NON attivato (ics-failed): ICS could not be enabled: verification failed',
        'Red|Stato attuale: public=[Wi-Fi 9] private=[Ethernet_Private].') (Get-HostLines) 'lines'
}

Test-Case 'set-ics: ics-failed with ICS read back off: the state line shows empty roles' {
    . ([scriptblock]::Create((Get-ScriptFunctionText -Path $setPath)))
    $fake = New-FakeUplinkExe -ExitCode 1 -Line (Get-ResponseLine -Ok 'false' -Code 'ics-failed' -Message 'ICS could not be enabled: COM error' -Ics $IcsOff)
    Assert-Equal 1 (Invoke-SetIcs -Exe $fake.Path) 'exit code'
    Assert-Equal @('Red|ICS NON attivato (ics-failed): ICS could not be enabled: COM error',
        'Red|Stato attuale: public=[] private=[].') (Get-HostLines) 'lines'
}

Test-Case 'set-ics: no uplink (exit 1): the message of the service is shown' {
    . ([scriptblock]::Create((Get-ScriptFunctionText -Path $setPath)))
    $fake = New-FakeUplinkExe -ExitCode 1 -Line (Get-ResponseLine -Ok 'false' -Code 'no-uplink' -Message 'no home uplink: Ethernet_Uplink is not Up and Wi-Fi 9 is not connected to HomeNet-0042.')
    Assert-Equal 1 (Invoke-SetIcs -Exe $fake.Path) 'exit code'
    Assert-Equal @('Red|ICS NON attivato (no-uplink): no home uplink: Ethernet_Uplink is not Up and Wi-Fi 9 is not connected to HomeNet-0042.') (Get-HostLines) 'lines'
}

Test-Case 'set-ics: not elevated according to the exe (exit 2, JSON line): returns 2' {
    . ([scriptblock]::Create((Get-ScriptFunctionText -Path $setPath)))
    $fake = New-FakeUplinkExe -ExitCode 2 -Line (Get-ResponseLine -Ok 'false' -Code 'unauthorized' -Message "'ics-on' needs an elevated prompt (administrator).")
    Assert-Equal 2 (Invoke-SetIcs -Exe $fake.Path) 'exit code'
    Assert-Equal @("Red|ICS NON attivato (unauthorized): 'ics-on' needs an elevated prompt (administrator).") (Get-HostLines) 'lines'
}

Test-Case 'set-ics: usage error (exit 2, text that is not JSON, on stderr): returns 2 and shows the text' {
    . ([scriptblock]::Create((Get-ScriptFunctionText -Path $setPath)))
    $fake = New-FakeUplinkExe -ExitCode 2 -ErrorLine 'usage: UplinkAutoSwitch.exe ics on'
    Assert-Equal 2 (Invoke-SetIcs -Exe $fake.Path) 'exit code'
    Assert-Equal @('Red|ICS NON attivato (usage): usage: UplinkAutoSwitch.exe ics on') (Get-HostLines) 'lines'
}

Test-Case 'set-ics: service not reachable (exit 3: not-running, timeout, disconnected): returns 3 with code and message' {
    . ([scriptblock]::Create((Get-ScriptFunctionText -Path $setPath)))
    foreach ($case in @(@('not-running', 'the service is not running'), @('timeout', 'no answer within 60 s'), @('disconnected', 'the service closed the connection'))) {
        Clear-HostLines
        $fake = New-FakeUplinkExe -ExitCode 3 -Line ('{"ok":false,"code":"' + $case[0] + '","message":"' + $case[1] + '"}')
        Assert-Equal 3 (Invoke-SetIcs -Exe $fake.Path) ('exit code for ' + $case[0])
        Assert-Equal @(('Red|ICS NON attivato (' + $case[0] + '): ' + $case[1])) (Get-HostLines) ('lines for ' + $case[0])
    }
}

Test-Case 'set-ics: access denied (exit 5): returns 5; without a JSON line the code is access-denied' {
    . ([scriptblock]::Create((Get-ScriptFunctionText -Path $setPath)))
    $fake = New-FakeUplinkExe -ExitCode 5 -Line '{"ok":false,"code":"access-denied","message":"access to the pipe was denied"}'
    Assert-Equal 5 (Invoke-SetIcs -Exe $fake.Path) 'exit code'
    Assert-Equal @('Red|ICS NON attivato (access-denied): access to the pipe was denied') (Get-HostLines) 'lines'
    Clear-HostLines
    $fake = New-FakeUplinkExe -ExitCode 5
    Assert-Equal 5 (Invoke-SetIcs -Exe $fake.Path) 'exit code without output'
    Assert-Equal @('Red|ICS NON attivato (access-denied): nessun output da UplinkAutoSwitch.exe') (Get-HostLines) 'lines without output'
}

Test-Case 'set-ics: exe missing: clear message, returns 3, nothing is started' {
    . ([scriptblock]::Create((Get-ScriptFunctionText -Path $setPath)))
    $missing = Join-Path (New-TestDirectory 'no exe') 'UplinkAutoSwitch.exe'
    Assert-Equal 3 (Invoke-SetIcs -Exe $missing) 'exit code'
    Assert-Equal @(("Red|ICS NON attivato (not-installed): $missing non esiste. Il servizio UplinkAutoSwitch e' installato? (UplinkAutoSwitch.exe install)")) (Get-HostLines) 'lines'
}

Test-Case 'set-ics: exit code 0 without a successful answer is never reported as a success' {
    . ([scriptblock]::Create((Get-ScriptFunctionText -Path $setPath)))
    $fake = New-FakeUplinkExe -ExitCode 0 -Line 'ICS is on, trust me'
    Assert-Equal 1 (Invoke-SetIcs -Exe $fake.Path) 'garbage on stdout'
    Assert-Equal @('Red|ICS NON attivato (exit-0): ICS is on, trust me') (Get-HostLines) 'lines for garbage'
    Clear-HostLines
    $fake = New-FakeUplinkExe -ExitCode 0 -Line (Get-ResponseLine -Ok 'false' -Code 'ics-failed' -Message 'verification failed')
    Assert-Equal 1 (Invoke-SetIcs -Exe $fake.Path) 'ok=false with exit code 0'
    Assert-Equal @('Red|ICS NON attivato (ics-failed): verification failed') (Get-HostLines) 'lines for ok=false'
    Clear-HostLines
    $fake = New-FakeUplinkExe -ExitCode 0
    Assert-Equal 1 (Invoke-SetIcs -Exe $fake.Path) 'no output at all'
    Assert-Equal @('Red|ICS NON attivato (exit-0): nessun output da UplinkAutoSwitch.exe') (Get-HostLines) 'lines for no output'
}

Test-Case 'set-ics: an answer ok=true with a failing exit code is not a success and keeps the exit code' {
    . ([scriptblock]::Create((Get-ScriptFunctionText -Path $setPath)))
    $fake = New-FakeUplinkExe -ExitCode 1 -Line (Get-ResponseLine -Ics $IcsUsb)
    Assert-Equal 1 (Invoke-SetIcs -Exe $fake.Path) 'exit code'
    Assert-Match '^Red\|ICS NON attivato \(ok\): ' (Get-HostLines)[0] 'first line'
}

Test-Case 'set-ics: ok without the roles in the answer still reports the success' {
    . ([scriptblock]::Create((Get-ScriptFunctionText -Path $setPath)))
    $fake = New-FakeUplinkExe -ExitCode 0 -Line (Get-ResponseLine -Message 'ICS enabled and verified.')
    Assert-Equal 0 (Invoke-SetIcs -Exe $fake.Path) 'exit code'
    Assert-Equal @('|ICS attivo e verificato.') (Get-HostLines) 'lines'
}

Test-Case 'set-ics: a stand-in that cannot be started at all is reported with exit code 3' {
    . ([scriptblock]::Create((Get-ScriptFunctionText -Path $setPath)))
    # A file that exists but is not a program.
    $notProgram = Join-Path (New-TestDirectory 'not a program') 'UplinkAutoSwitch.exe'
    Write-TestFile $notProgram 'this is not an executable'
    $code = Invoke-SetIcs -Exe $notProgram
    Assert-Equal 3 $code 'exit code'
    Assert-Match '^Red\|ICS NON attivato \(not-running\): .*UplinkAutoSwitch\.exe non parte: ' (Get-HostLines)[0] 'first line'
}

# ---------------------------------------------------------------------------------------------
# UnsetICS.ps1

Test-Case 'unset-ics: ok with ICS already off: two lines, returns 0; the exe gets "ics off --json"' {
    . ([scriptblock]::Create((Get-ScriptFunctionText -Path $unsetPath)))
    $fake = New-FakeUplinkExe -ExitCode 0 -Line (Get-ResponseLine -Message "ICS is off and stays off until 'ics auto', 'ics on' or a restart of Windows." -Ics $IcsOff)
    Assert-Equal 0 (Invoke-UnsetIcs -Exe $fake.Path) 'exit code'
    Assert-Equal @('|ICS spento e verificato.', $LineStaysOff) (Get-HostLines) 'lines'
    Assert-Equal @('ics off --json') (Get-FakeArguments $fake) 'arguments of the exe'
}

Test-Case 'unset-ics: ok with a warning (manual off not saved): the usual lines, then the yellow warning, returns 0' {
    . ([scriptblock]::Create((Get-ScriptFunctionText -Path $unsetPath)))
    $fake = New-FakeUplinkExe -ExitCode 0 -Line (Get-ResponseLine -Message 'off' -Ics $IcsOff -Warnings '["the change is in effect but could not be saved (marker ManualOff: simulated)"]')
    Assert-Equal 0 (Invoke-UnsetIcs -Exe $fake.Path) 'exit code'
    Assert-Equal @('|ICS spento e verificato.', $LineStaysOff,
        'Yellow|ATTENZIONE: the change is in effect but could not be saved (marker ManualOff: simulated)') (Get-HostLines) 'lines'
}

Test-Case 'unset-ics: ok after switching it off: the connections that were sharing are listed' {
    . ([scriptblock]::Create((Get-ScriptFunctionText -Path $unsetPath)))
    $fake = New-FakeUplinkExe -ExitCode 0 -Line (Get-ResponseLine -Message 'off' -Ics $IcsOff -Changed '["Wi-Fi 9","Ethernet_Private"]')
    Assert-Equal 0 (Invoke-UnsetIcs -Exe $fake.Path) 'exit code'
    Assert-Equal @('|ICS spento e verificato. Era attivo su [Wi-Fi 9, Ethernet_Private].', $LineStaysOff) (Get-HostLines) 'lines'
}

Test-Case 'unset-ics: -PipeName is passed through as "--pipe <name>"' {
    . ([scriptblock]::Create((Get-ScriptFunctionText -Path $unsetPath)))
    $fake = New-FakeUplinkExe -ExitCode 0 -Line (Get-ResponseLine -Ics $IcsOff)
    Assert-Equal 0 (Invoke-UnsetIcs -Exe $fake.Path -PipeName 'UplinkScriptTest-wrapper') 'exit code'
    Assert-Equal @('ics off --json --pipe UplinkScriptTest-wrapper') (Get-FakeArguments $fake) 'arguments of the exe'
}

Test-Case 'unset-ics: the service could not switch ICS off (exit 1): red line, returns 1, no "stays off" line' {
    . ([scriptblock]::Create((Get-ScriptFunctionText -Path $unsetPath)))
    $fake = New-FakeUplinkExe -ExitCode 1 -Line (Get-ResponseLine -Ok 'false' -Code 'ics-failed' -Message 'ICS could not be switched off: still shared after the change')
    Assert-Equal 1 (Invoke-UnsetIcs -Exe $fake.Path) 'exit code'
    Assert-Equal @('Red|ICS NON spento (ics-failed): ICS could not be switched off: still shared after the change') (Get-HostLines) 'lines'
}

Test-Case 'unset-ics: state not readable (ics-unknown, exit 1): red line, returns 1' {
    . ([scriptblock]::Create((Get-ScriptFunctionText -Path $unsetPath)))
    $fake = New-FakeUplinkExe -ExitCode 1 -Line (Get-ResponseLine -Ok 'false' -Code 'ics-unknown' -Message 'the ICS state cannot be read: timeout')
    Assert-Equal 1 (Invoke-UnsetIcs -Exe $fake.Path) 'exit code'
    Assert-Equal @('Red|ICS NON spento (ics-unknown): the ICS state cannot be read: timeout') (Get-HostLines) 'lines'
}

Test-Case 'unset-ics: exit codes 2, 3 and 5 are passed on with code and message' {
    . ([scriptblock]::Create((Get-ScriptFunctionText -Path $unsetPath)))
    $cases = @(
        @(2, 'unauthorized', "'ics-off' needs an elevated prompt (administrator)."),
        @(3, 'not-running', 'the service is not running'),
        @(3, 'timeout', 'no answer within 60 s'),
        @(3, 'disconnected', 'the service closed the connection'),
        @(5, 'access-denied', 'access to the pipe was denied'))
    foreach ($case in $cases) {
        Clear-HostLines
        $fake = New-FakeUplinkExe -ExitCode $case[0] -Line ('{"ok":false,"code":"' + $case[1] + '","message":"' + $case[2] + '"}')
        Assert-Equal $case[0] (Invoke-UnsetIcs -Exe $fake.Path) ('exit code for ' + $case[1])
        Assert-Equal @(('Red|ICS NON spento (' + $case[1] + '): ' + $case[2])) (Get-HostLines) ('lines for ' + $case[1])
    }
}

Test-Case 'unset-ics: exe missing: clear message, returns 3' {
    . ([scriptblock]::Create((Get-ScriptFunctionText -Path $unsetPath)))
    $missing = Join-Path (New-TestDirectory 'no exe') 'UplinkAutoSwitch.exe'
    Assert-Equal 3 (Invoke-UnsetIcs -Exe $missing) 'exit code'
    Assert-Equal @(("Red|ICS NON spento (not-installed): $missing non esiste. Il servizio UplinkAutoSwitch e' installato? (UplinkAutoSwitch.exe install)")) (Get-HostLines) 'lines'
}

Test-Case 'unset-ics: exit code 0 without a successful answer is never reported as a success' {
    . ([scriptblock]::Create((Get-ScriptFunctionText -Path $unsetPath)))
    $fake = New-FakeUplinkExe -ExitCode 0 -Line 'done'
    Assert-Equal 1 (Invoke-UnsetIcs -Exe $fake.Path) 'garbage on stdout'
    Assert-Equal @('Red|ICS NON spento (exit-0): done') (Get-HostLines) 'lines'
    Clear-HostLines
    $fake = New-FakeUplinkExe -ExitCode 0 -Line (Get-ResponseLine -Ok 'false' -Code 'internal' -Message 'boom')
    Assert-Equal 1 (Invoke-UnsetIcs -Exe $fake.Path) 'ok=false with exit code 0'
    Assert-Equal @('Red|ICS NON spento (internal): boom') (Get-HostLines) 'lines for ok=false'
}

# ---------------------------------------------------------------------------------------------
# The script files themselves

Test-Case 'wrappers: both scripts require an elevated prompt, default to the installed exe and only call the exe (no COM, no adapter cmdlets)' {
    $allowed = @('Write-Host', 'Test-Path', 'ConvertFrom-Json', 'ForEach-Object', 'Where-Object', 'New-Object',
        'Invoke-UplinkCli', 'Get-UplinkCliText', 'Get-UplinkCliSide', 'Write-UplinkCliWarnings', 'Invoke-SetIcs', 'Invoke-UnsetIcs')
    foreach ($path in @($setPath, $unsetPath)) {
        $name = Split-Path -Leaf $path
        $text = [System.IO.File]::ReadAllText($path)
        Assert-Match '\A#Requires -RunAsAdministrator\r?\n' $text.Substring(0, 40) ($name + ' starts with #Requires -RunAsAdministrator')
        $ast = Get-ScriptAst $path
        Assert-True ([bool]$ast.ScriptRequirements.IsElevationRequired) ($name + ' requires elevation according to the parser')
        Assert-NotMatch '(?i)HNetCfg|ComObject|EnableSharing|DisableSharing|NetAdapter|PnpDevice|netsh' $text ($name + ' has no COM and no adapter code')
        $parameters = @{}
        foreach ($parameter in $ast.ParamBlock.Parameters) { $parameters[$parameter.Name.VariablePath.UserPath] = $parameter.DefaultValue.Extent.Text }
        Assert-Equal "'C:\Program Files\UplinkAutoSwitch\UplinkAutoSwitch.exe'" $parameters['Exe'] ($name + ' default of -Exe')
        Assert-Equal "''" $parameters['PipeName'] ($name + ' default of -PipeName')
        $commands = @($ast.FindAll({ param($node) $node -is [System.Management.Automation.Language.CommandAst] }, $true))
        foreach ($command in $commands) {
            $commandName = $command.GetCommandName()
            if ($null -eq $commandName) {
                # The only command that is not a name: the call of the exe.
                Assert-Equal '& $Exe @Arguments 2>&1' $command.Extent.Text ($name + ' command without a name')
            } else {
                Assert-Contains $allowed $commandName ($name + ' uses only the expected commands')
            }
        }
        # The body of the script is one statement: exit with what the function returns.
        $statements = @($ast.EndBlock.Statements | Where-Object { $_ -isnot [System.Management.Automation.Language.FunctionDefinitionAst] })
        Assert-Equal 1 $statements.Count ($name + ' has one statement besides the functions')
        if ($name -eq 'SetICS.ps1') {
            Assert-Equal 'exit (Invoke-SetIcs -Exe $Exe -PipeName $PipeName)' $statements[0].Extent.Text 'SetICS.ps1 body'
        } else {
            Assert-Equal 'exit (Invoke-UnsetIcs -Exe $Exe -PipeName $PipeName)' $statements[0].Extent.Text 'UnsetICS.ps1 body'
        }
    }
}

Test-Case 'wrappers: run as they are by a non-elevated user, PowerShell refuses both scripts before the exe is started' {
    $principal = [Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()
    if ($principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
        Skip-Test 'this session is elevated: #Requires -RunAsAdministrator would let the scripts run'
    }
    foreach ($path in @($setPath, $unsetPath)) {
        $name = Split-Path -Leaf $path
        $fake = New-FakeUplinkExe -ExitCode 0 -Line (Get-ResponseLine -Ics $IcsUsb)
        $run = Invoke-TestProcess -FilePath (Get-TestHostPath) -TimeoutSeconds 60 -Arguments @(
            '-NoProfile', '-NonInteractive', '-ExecutionPolicy', 'Bypass', '-File', $path, '-Exe', $fake.Path)
        Assert-False $run.TimedOut ($name + ' ended in time')
        Assert-True ($run.ExitCode -ne 0) ($name + ' must fail, exit code was ' + $run.ExitCode)
        Assert-Match '(?i)#requires' ($run.ErrorOutput + ($run.Output -join ' ')) ($name + ' is refused because of #Requires')
        Assert-Equal @() (Get-FakeArguments $fake) ($name + ' did not start the exe')
    }
}
