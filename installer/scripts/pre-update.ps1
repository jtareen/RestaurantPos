# Runs before an update touches any file.
#
# Stops the app, takes a pg_dump with the binaries currently installed, then stops the database so
# its binaries can be replaced. On any failure it starts everything again and exits 1, and the
# installer stops without changing anything.
#
# The dump is a plain pg_dump custom-format file, not an .rpbak, because it has to be readable by
# restore-dump.ps1 even when the new app version will not start.

param(
    [Parameter(Mandatory)][string]$AppDir,
    [Parameter(Mandatory)][string]$DataDir,
    [string]$NewVersion = 'new',
    [int]$Keep = 5
)

. (Join-Path $PSScriptRoot 'common.ps1')

Start-SetupLog $DataDir "pre-update to $NewVersion"

$stoppedApp = $false

try {
    $pgBin = Join-Path $AppDir 'pgsql\bin'
    $conn  = Read-Connection $DataDir

    $app = Get-Service -Name $AppServiceName -ErrorAction SilentlyContinue
    if ($app -and $app.Status -ne 'Stopped') {
        Write-Log 'Stopping RestaurantPos.'
        Stop-Service -Name $AppServiceName -Force
        $stoppedApp = $true
    }

    Start-Service -Name $DbServiceName
    Wait-DbReady $pgBin $conn.Port

    $folder = Join-Path $DataDir 'backups\pre-update'
    New-Item -ItemType Directory -Force -Path $folder | Out-Null

    $file = Join-Path $folder ('pre-update-{0:yyyyMMdd-HHmmss}-to-{1}.dump' -f (Get-Date), $NewVersion)

    # Same flags as the app's own PgToolRunner, so this dump restores the same way.
    $env:PGPASSWORD = $conn.Password
    try {
        Invoke-Tool (Join-Path $pgBin 'pg_dump.exe') @(
            '--format=custom',
            '--compress=6',
            '--no-owner',
            '--no-privileges',
            '--file', $file,
            '--host', $conn.Host,
            '--port', $conn.Port,
            '--username', $conn.Username,
            '--no-password',
            '--dbname', $conn.Database
        ) -WorkingDirectory $pgBin | Out-Null
    }
    finally {
        Remove-Item Env:\PGPASSWORD -ErrorAction SilentlyContinue
    }

    if (-not (Test-Path $file) -or (Get-Item $file).Length -eq 0) {
        throw "pg_dump reported success but $file is missing or empty."
    }

    Write-Log ("Backup written: {0} ({1:N1} MB)" -f $file, ((Get-Item $file).Length / 1MB))

    Get-ChildItem -Path $folder -Filter 'pre-update-*.dump' |
        Sort-Object LastWriteTime -Descending |
        Select-Object -Skip $Keep |
        ForEach-Object {
            Write-Log "Removing old pre-update backup $($_.Name)"
            Remove-Item $_.FullName -Force
        }

    Write-Log 'Stopping the database so its files can be replaced.'
    Stop-Service -Name $DbServiceName -Force

    exit 0
}
catch {
    Write-Log "FAILED: $($_.Exception.Message)"
    Write-Log $_.ScriptStackTrace

    # Leave the machine exactly as it was found.
    try { Start-Service -Name $DbServiceName } catch { Write-Log "Couldn't restart the database: $($_.Exception.Message)" }
    if ($stoppedApp) {
        try { Start-Service -Name $AppServiceName } catch { Write-Log "Couldn't restart RestaurantPos: $($_.Exception.Message)" }
    }

    exit 1
}
