# Test driver for SetICS.ps1 and UnsetICS.ps1.
# Loads only the function definitions of the script, through the parser: the body of the script
# is never run (it needs an elevated prompt and would talk to the real service). Then it calls
# the wrapper function with the executable under test and a pipe of the tests, prints what the
# function wrote with Write-Host as "<colour>|<text>" lines, and exits with what it returned.
param(
    [Parameter(Mandatory = $true)][string]$Script,
    [Parameter(Mandatory = $true)][string]$Function,
    [Parameter(Mandatory = $true)][string]$Exe,
    [Parameter(Mandatory = $true)][string]$PipeName
)

$ErrorActionPreference = 'Stop'

# Never the pipe of the real service: without a pipe name the wrappers use the default one.
if ($PipeName -notlike 'UplinkAppTest-*') { throw "refused: '$PipeName' is not a pipe of the tests" }
if ($Function -ne 'Invoke-SetIcs' -and $Function -ne 'Invoke-UnsetIcs') { throw "refused: '$Function'" }

$tokens = $null
$errors = $null
$ast = [System.Management.Automation.Language.Parser]::ParseFile($Script, [ref]$tokens, [ref]$errors)
if ($errors -and $errors.Count -gt 0) {
    throw ('parse errors in ' + $Script + ': ' + (($errors | ForEach-Object { $_.Message }) -join '; '))
}
$definitions = $ast.FindAll({ param($node) $node -is [System.Management.Automation.Language.FunctionDefinitionAst] }, $false)
if ($definitions.Count -eq 0) { throw ('no function definition found in ' + $Script) }
. ([scriptblock]::Create((($definitions | ForEach-Object { $_.Extent.Text }) -join "`n`n")))

function Write-Host {
    param([Parameter(Position = 0)]$Object, $ForegroundColor, $BackgroundColor, [switch]$NoNewline)
    [Console]::Out.WriteLine(('{0}|{1}' -f $ForegroundColor, $Object))
}

# As in the real scripts, which do not set it.
$ErrorActionPreference = 'Continue'
$code = & $Function -Exe $Exe -PipeName $PipeName
exit ([int]$code)
