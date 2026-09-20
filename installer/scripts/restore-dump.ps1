# Emergency restore of a pre-update backup (backups\pre-update\*.dump), for when an update has
# gone wrong and the app's own Restore page is not an option.
#
# Normal restores (.rpbak files) go through the Backup page in the app, not this script.
#
# Run from an elevated PowerShell on the server PC:
#   & "C:\Program Files\Quetech\RestaurantPos\setup\restore-dump.ps1" -DumpFile "C:\ProgramData\Quetech\RestaurantPos\backups\pre-update\pre-update-....dump"
#
# To roll an update back completely: run the PREVIOUS version's setup exe first, then this script
# with the dump taken just before the bad update. Doing it the other way round lets the old
# setup's migration step run against the newer schema.

param(
    [Parameter(Mandatory)][string]$DumpFile,
    [string]$AppDir = (Split-Path $PSScriptRoot -Parent),
    [string]$DataDir
)

. (Join-Path $PSScriptRoot 'common.ps1')

if (-not $DataDir) {
    $DataDir = (Get-ItemProperty -Path 'HKLM:\SOFTWARE\Quetech\RestaurantPos' -Name DataDir).DataDir
}

if (-not (Test-Path $DumpFile)) { throw "Not found: $DumpFile" }

Start-SetupLog $DataDir "restore-dump $DumpFile"

Write-Host ''
Write-Host 'This REPLACES everything in the RestaurantPos database with the contents of:' -ForegroundColor Yellow
Write-Host "  $DumpFile" -ForegroundColor Yellow
Write-Host 'Orders, stock and settings entered since that backup will be lost.' -ForegroundColor Yellow
Write-Host ''
if ((Read-Host 'Type RESTORE to continue') -cne 'RESTORE') {
    Write-Log 'Cancelled.'
    exit 1
}

$pgBin = Join-Path $AppDir 'pgsql\bin'
$conn  = Read-Connection $DataDir

Write-Log 'Stopping RestaurantPos.'
Stop-Service -Name $AppServiceName -Force -ErrorAction SilentlyContinue

Start-Service -Name $DbServiceName
Wait-DbReady $pgBin $conn.Port

$env:PGPASSWORD = $conn.Password
try {
    # Same flags as the app's PgToolRunner.RestoreAsync: all or nothing.
    Invoke-Tool (Join-Path $pgBin 'pg_restore.exe') @(
        '--clean', '--if-exists',
        '--no-owner', '--no-privileges',
        '--single-transaction', '--exit-on-error',
        '--host', $conn.Host, '--port', $conn.Port,
        '--username', $conn.Username, '--no-password',
        '--dbname', $conn.Database,
        $DumpFile
    ) -WorkingDirectory $pgBin | Out-Null
}
finally {
    Remove-Item Env:\PGPASSWORD -ErrorAction SilentlyContinue
}

Write-Log 'Restore finished. Starting RestaurantPos.'
Start-Service -Name $AppServiceName
Write-Log 'Done.'
