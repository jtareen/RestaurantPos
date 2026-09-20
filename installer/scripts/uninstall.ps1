# Removes the services and the firewall rule before the uninstaller deletes the program files.
# The data folder is left alone; the uninstaller asks separately whether to delete it.
#
# Best effort throughout: an uninstall that stops half way is worse than one that skips a step.

param(
    [Parameter(Mandatory)][string]$AppDir,
    [string]$DataDir
)

. (Join-Path $PSScriptRoot 'common.ps1')
$ErrorActionPreference = 'Continue'

if ($DataDir -and (Test-Path $DataDir)) {
    try { Start-SetupLog $DataDir 'uninstall' } catch { }
}

if (Test-ServiceExists $AppServiceName) {
    Write-Log "Removing the $AppServiceName service."
    Stop-Service -Name $AppServiceName -Force -ErrorAction SilentlyContinue
    Invoke-Tool 'sc.exe' @('delete', $AppServiceName) -AllowFailure | Out-Null
}

if (Test-ServiceExists $DbServiceName) {
    Write-Log "Removing the $DbServiceName service."
    Stop-Service -Name $DbServiceName -Force -ErrorAction SilentlyContinue

    $pgCtl = Join-Path $AppDir 'pgsql\bin\pg_ctl.exe'
    $code = 1
    if (Test-Path $pgCtl) {
        $code = Invoke-Tool $pgCtl @('unregister', '-N', $DbServiceName) -AllowFailure
    }
    if ($code -ne 0) {
        Invoke-Tool 'sc.exe' @('delete', $DbServiceName) -AllowFailure | Out-Null
    }
}

Get-NetFirewallRule -DisplayName $FirewallRule -ErrorAction SilentlyContinue | Remove-NetFirewallRule

Write-Log 'Services and firewall rule removed.'
exit 0
