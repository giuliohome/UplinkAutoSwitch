# End-to-end driver: calls the function of the real SetICS.ps1 / UnsetICS.ps1 (never the script
# body, which asks for an elevated prompt) with the real UplinkAutoSwitch.exe; ASCII only.
param(
    [Parameter(Mandatory = $true)][string]$ScriptPath,
    [Parameter(Mandatory = $true)][ValidateSet('Invoke-SetIcs', 'Invoke-UnsetIcs')][string]$Function,
    [Parameter(Mandatory = $true)][string]$Exe,
    [Parameter(Mandatory = $true)][string]$PipeName)

$tokens = $null
$errors = $null
$ast = [System.Management.Automation.Language.Parser]::ParseFile($ScriptPath, [ref]$tokens, [ref]$errors)
if ($errors.Count -gt 0) { Write-Output "E2E-ERROR parse: $($errors[0].Message)"; exit 90 }
$functions = $ast.FindAll({ param($node) $node -is [System.Management.Automation.Language.FunctionDefinitionAst] }, $false)
. ([scriptblock]::Create((($functions | ForEach-Object { $_.Extent.Text }) -join "`n`n")))

$code = & $Function -Exe $Exe -PipeName $PipeName
Write-Output ("E2E-RESULT code={0}" -f $code)
exit 0
