# TestHelpers.ps1
# Shared by the script tests. Dot-sourced by Run-ScriptTests.ps1, which owns $TestState:
#   Results       list of { Outcome; Name; Detail }
#   Filter        wildcard on the check name, or ''
#   RunDirectory  folder for the temporary files of this run (removed at the end)
#   ReportDirectory  folder for the files that are kept (the diff report)
#   Processes     processes started by the tests: the runner kills what is left
#   Host          lines captured from Write-Host by the current check
#   Note          text the current check wants on its 'ok' line (Set-TestNote)
#   TestsDirectory, ScriptsDirectory   this folder and the folder of the scripts under test
# Works in Windows PowerShell 5.1 and in pwsh 7. ASCII only.

# ---------------------------------------------------------------------------------------------
# Running checks

function Add-TestResult([string]$Outcome, [string]$Name, [string]$Detail) {
    $TestState.Results.Add((New-Object psobject -Property @{ Outcome = $Outcome; Name = $Name; Detail = $Detail }))
    $line = $Name
    if ($Detail) { $line = $Name + ': ' + (($Detail -split "\r?\n") -join ' ; ') }
    switch ($Outcome) {
        'ok' { Microsoft.PowerShell.Utility\Write-Host ('ok   ' + $line) }
        'skip' { Microsoft.PowerShell.Utility\Write-Host ('skip ' + $line) }
        default { Microsoft.PowerShell.Utility\Write-Host ('FAIL ' + $line) }
    }
}

# One check: passes unless the body throws. A message starting with 'SKIP:' marks it as skipped.
function Test-Case {
    param([Parameter(Mandatory = $true)][string]$Name, [Parameter(Mandatory = $true)][scriptblock]$Body)
    if ($TestState.Filter -and ($Name -notlike $TestState.Filter)) { return }
    $TestState.Host = New-Object System.Collections.Generic.List[object]
    $TestState.Note = ''
    try {
        $null = & $Body
        Add-TestResult 'ok' $Name $TestState.Note
    } catch {
        $message = [string]$_.Exception.Message
        if ($message -like 'SKIP:*') {
            Add-TestResult 'skip' $Name $message.Substring(5).Trim()
        } else {
            $where = ''
            if ($_.InvocationInfo -and $_.InvocationInfo.ScriptName) {
                $where = ' [{0}:{1}]' -f (Split-Path -Leaf $_.InvocationInfo.ScriptName), $_.InvocationInfo.ScriptLineNumber
            }
            Add-TestResult 'FAIL' $Name ($message + $where)
        }
    }
}

function Skip-Test([string]$Reason) { throw ('SKIP: ' + $Reason) }

# Information for whoever reads the run: it is printed after the name on the 'ok' line of the check.
function Set-TestNote([string]$Text) { $TestState.Note = (($Text -split "\r?\n") -join ' ; ') }

# ---------------------------------------------------------------------------------------------
# Assertions

function Format-TestValue($Value) {
    if ($null -eq $Value) { return '<null>' }
    if ($Value -is [bool]) { if ($Value) { return '$true' } else { return '$false' } }
    if ($Value -is [string]) { return $Value }
    if ($Value -is [System.Collections.IDictionary]) {
        $pairs = @()
        foreach ($key in @($Value.Keys | Sort-Object)) { $pairs += ([string]$key + '=' + (Format-TestValue $Value[$key])) }
        return '{' + ($pairs -join '; ') + '}'
    }
    if ($Value -is [System.Collections.IEnumerable]) {
        $parts = @()
        foreach ($item in $Value) { $parts += (Format-TestValue $item) }
        return '[' + ($parts -join ' || ') + ']'
    }
    return [string]$Value
}

function Assert-True($Condition, [string]$Message) {
    if ($Condition -isnot [bool] -or -not $Condition) { throw ('expected $true: ' + $Message + ' (got ' + (Format-TestValue $Condition) + ')') }
}

function Assert-False($Condition, [string]$Message) {
    if ($Condition -isnot [bool] -or $Condition) { throw ('expected $false: ' + $Message + ' (got ' + (Format-TestValue $Condition) + ')') }
}

# Compares the printed form, case sensitive; arrays are compared element by element, in order.
function Assert-Equal($Expected, $Actual, [string]$Message) {
    $e = Format-TestValue $Expected
    $a = Format-TestValue $Actual
    if ($e -cne $a) { throw ($Message + "`n  expected: " + $e + "`n  actual:   " + $a) }
}

function Assert-Match([string]$Pattern, [string]$Actual, [string]$Message) {
    if ($Actual -cnotmatch $Pattern) { throw ($Message + "`n  pattern: " + $Pattern + "`n  actual:  " + $Actual) }
}

function Assert-NotMatch([string]$Pattern, [string]$Actual, [string]$Message) {
    if ($Actual -cmatch $Pattern) { throw ($Message + "`n  unwanted pattern: " + $Pattern + "`n  actual:  " + $Actual) }
}

function Assert-Contains($Collection, $Item, [string]$Message) {
    foreach ($candidate in @($Collection)) { if ($candidate -ceq $Item) { return } }
    throw ($Message + "`n  missing: " + (Format-TestValue $Item) + "`n  in:      " + (Format-TestValue @($Collection)))
}

# The body must throw; returns the message so that the caller can look at it.
function Assert-Throws([scriptblock]$Body, [string]$Pattern, [string]$Message) {
    $thrown = $null
    try { $null = & $Body } catch { $thrown = [string]$_.Exception.Message }
    if ($null -eq $thrown) { throw ('expected an error: ' + $Message) }
    if ($Pattern -and $thrown -notmatch $Pattern) { throw ($Message + "`n  pattern: " + $Pattern + "`n  error:   " + $thrown) }
    $thrown
}

# ---------------------------------------------------------------------------------------------
# Reading scripts without running them

function Get-ScriptAst([string]$Path) {
    $tokens = $null
    $errors = $null
    $ast = [System.Management.Automation.Language.Parser]::ParseFile($Path, [ref]$tokens, [ref]$errors)
    if ($errors -and $errors.Count -gt 0) {
        throw ('parse errors in ' + $Path + ': ' + (($errors | ForEach-Object { $_.Message }) -join '; '))
    }
    $ast
}

# The text of the function definitions of a script, read through the PowerShell parser: only the
# 'function' statements at the top level of the file, nothing else, so that the body of the script
# (which may change the system: a shutdown script does) is never executed.
# Use it as:   . ([scriptblock]::Create((Get-ScriptFunctionText -Path $path)))
function Get-ScriptFunctionText {
    param([Parameter(Mandatory = $true)][string]$Path, [string[]]$Name)
    $ast = Get-ScriptAst $Path
    $found = $ast.FindAll({ param($node) $node -is [System.Management.Automation.Language.FunctionDefinitionAst] }, $false)
    $texts = @()
    foreach ($function in $found) {
        if ($Name -and ($Name -notcontains $function.Name)) { continue }
        $texts += $function.Extent.Text
    }
    if ($texts.Count -eq 0) { throw ('no function definition found in ' + $Path) }
    $texts -join "`n`n"
}

function Get-ScriptFunctionNames([string]$Path) {
    $ast = Get-ScriptAst $Path
    @($ast.FindAll({ param($node) $node -is [System.Management.Automation.Language.FunctionDefinitionAst] }, $false) |
        ForEach-Object { $_.Name })
}

# ---------------------------------------------------------------------------------------------
# Captured Write-Host. A test file that wants the capture defines its own Write-Host function:
#   function Write-Host { param([Parameter(Position = 0)]$Object, $ForegroundColor, $BackgroundColor, [switch]$NoNewline)
#       Add-HostLine $Object $ForegroundColor }

function Add-HostLine($Object, $ForegroundColor) {
    $TestState.Host.Add((New-Object psobject -Property @{ Text = [string]$Object; Color = [string]$ForegroundColor }))
}

function Clear-HostLines { $TestState.Host.Clear() }

# 'Colour|text' for every captured line, in order. Returned as ONE array object, also when it is
# empty or has one line: do not wrap the call in @().
function Get-HostLines {
    , @($TestState.Host | ForEach-Object { $_.Color + '|' + $_.Text })
}

function Get-HostText {
    , @($TestState.Host | ForEach-Object { $_.Text })
}

# ---------------------------------------------------------------------------------------------
# Temporary files

function New-TestDirectory([string]$Label) {
    $path = Join-Path $TestState.RunDirectory ($Label + '-' + [guid]::NewGuid().ToString('N').Substring(0, 8))
    $null = New-Item -ItemType Directory -Path $path -Force
    $path
}

function Write-TestFile([string]$Path, [string]$Content) {
    $directory = Split-Path -Parent $Path
    if ($directory -and -not (Test-Path -LiteralPath $directory)) { $null = New-Item -ItemType Directory -Path $directory -Force }
    [System.IO.File]::WriteAllText($Path, $Content, (New-Object System.Text.UTF8Encoding($false)))
}

function Get-TestFileHash([string]$Path) {
    (Get-FileHash -LiteralPath $Path -Algorithm SHA256).Hash
}

# 'relative path = SHA-256' for every file below a folder, sorted: the state of a folder as one comparable list.
function Get-TestTreeState([string]$Root) {
    if (-not (Test-Path -LiteralPath $Root -PathType Container)) { return @('<missing>') }
    $rootFull = (Resolve-Path -LiteralPath $Root).Path.TrimEnd('\')
    $lines = @()
    foreach ($file in @(Get-ChildItem -LiteralPath $rootFull -Recurse -File -Force)) {
        $lines += ($file.FullName.Substring($rootFull.Length + 1) + ' = ' + (Get-TestFileHash $file.FullName))
    }
    foreach ($directory in @(Get-ChildItem -LiteralPath $rootFull -Recurse -Directory -Force)) {
        if (@(Get-ChildItem -LiteralPath $directory.FullName -Force).Count -eq 0) {
            $lines += ($directory.FullName.Substring($rootFull.Length + 1) + '\ = <empty folder>')
        }
    }
    @($lines | Sort-Object)
}

# ---------------------------------------------------------------------------------------------
# Processes

# The PowerShell that runs the tests (powershell.exe for 5.1, pwsh.exe for 7).
function Get-TestHostPath { (Get-Process -Id $PID).Path }

function Get-WindowsPowerShellPath { Join-Path $env:SystemRoot 'System32\WindowsPowerShell\v1.0\powershell.exe' }

function ConvertTo-ArgumentText([string[]]$Arguments) {
    $parts = @()
    foreach ($argument in $Arguments) {
        if ($argument -match '[\s"]' -or $argument -eq '') { $parts += ('"' + $argument.Replace('"', '\"') + '"') }
        else { $parts += $argument }
    }
    $parts -join ' '
}

# Runs a program to its end with a time limit; the process is killed when the limit expires.
# Returns ExitCode, Output (stdout lines), ErrorOutput, TimedOut.
# -OutputFile: the bytes of stdout go to that file exactly as written (Output is then empty).
function Invoke-TestProcess {
    param([string]$FilePath, [string[]]$Arguments, [int]$TimeoutSeconds = 60, [string]$OutputFile = '', [string]$WorkingDirectory = '')
    $info = New-Object System.Diagnostics.ProcessStartInfo
    $info.FileName = $FilePath
    $info.Arguments = ConvertTo-ArgumentText $Arguments
    $info.UseShellExecute = $false
    $info.CreateNoWindow = $true
    $info.RedirectStandardOutput = $true
    $info.RedirectStandardError = $true
    $info.RedirectStandardInput = $true
    if ($WorkingDirectory) { $info.WorkingDirectory = $WorkingDirectory }
    $process = [System.Diagnostics.Process]::Start($info)
    $TestState.Processes.Add($process)
    $process.StandardInput.Close()
    $file = $null
    $copy = $null
    $stdout = $null
    if ($OutputFile) {
        $file = [System.IO.File]::Create($OutputFile)
        $copy = $process.StandardOutput.BaseStream.CopyToAsync($file)
    } else {
        $stdout = $process.StandardOutput.ReadToEndAsync()
    }
    $stderr = $process.StandardError.ReadToEndAsync()
    $timedOut = -not $process.WaitForExit($TimeoutSeconds * 1000)
    if ($timedOut) {
        try { $process.Kill() } catch { }
        $null = $process.WaitForExit(5000)
    } else {
        $process.WaitForExit()
    }
    $exitCode = -1
    if (-not $timedOut) { $exitCode = $process.ExitCode }
    $outText = ''
    $errText = ''
    if ($null -ne $copy) {
        try { $null = $copy.Wait(5000) } catch { }
        $file.Dispose()
    } elseif ($stdout.Wait(5000)) {
        $outText = $stdout.Result
    }
    if ($stderr.Wait(5000)) { $errText = $stderr.Result }
    New-Object psobject -Property @{
        ExitCode = $exitCode
        Output = @($outText -split "\r?\n" | Where-Object { $_ -ne '' })
        ErrorOutput = $errText
        TimedOut = $timedOut
    }
}
