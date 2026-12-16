#requires -Version 5.1
[CmdletBinding()]
param(
    [Parameter(Mandatory)][ValidateSet('Restore','Check')][string]$Operation,
    [Parameter(Mandatory)][string]$Root,
    [Parameter(Mandatory)][string]$ResultPath,
    [ValidateSet('restore','mirror','routes','user')][string]$Mode = 'restore'
)
$ErrorActionPreference = 'Stop'

# The operation has its own process. Its SSH proxies are cleaned up before this
# console waits for the owner to finish reading.
$code = 1
try {
    $script = if ($Operation -eq 'Restore') { 'Restore-Machine.ps1' } else { 'Test-RestoredRoutes.ps1' }
    $arguments = @('-NoLogo', '-NoProfile', '-ExecutionPolicy', 'Bypass', '-File', (Join-Path $PSScriptRoot $script),
        '-Root', $Root, '-ResultPath', $ResultPath)
    if ($Operation -eq 'Restore' -and $Mode -eq 'mirror') { $arguments += '-Mirror' }
    if ($Operation -eq 'Restore' -and $Mode -eq 'routes') { $arguments += '-RestoreConfig' }
    if ($Operation -eq 'Restore' -and $Mode -eq 'user') { $arguments += '-UserOnly' }
    $PSNativeCommandUseErrorActionPreference = $false
    & (Get-Process -Id $PID).Path @arguments
    $code = $LASTEXITCODE
} catch { Write-Host ('Cannot run the operation: ' + $_.Exception.Message) -ForegroundColor Red }

# SETUP reads the completion marker as soon as the worker exits, even with
# the console still open. Publishing by rename prevents a partial read.
$done = $ResultPath + '.done'
$temp = $done + '.tmp'
try {
    [IO.File]::WriteAllText($temp, [string]$code, [Text.Encoding]::ASCII)
    [IO.File]::Move($temp, $done)
} catch {
    Write-Warning 'Cannot send the result to SETUP'
    exit $code
} finally {
    if (Test-Path -LiteralPath $temp) { Remove-Item -LiteralPath $temp -Force -ErrorAction SilentlyContinue }
}

Write-Host ''
try { [void](Read-Host 'Press Enter to close') } catch { }
exit $code
