# Creates or reuses the PostgreSQL cluster and makes sure its service is registered and running.
#
# Fresh data folder: initdb, register RestaurantPos-DB, create the restaurantpos role and database
# with a random password, write config\appsettings.Production.json.
#
# Existing data folder (an update, or a reinstall that kept the data): leave the cluster and config
# alone, re-register the service if it is missing, start it.
#
# Fresh installs need the postgres superuser password in RP_DB_ADMIN_PASSWORD. It is used for
# initdb and for creating the app's role, and is not stored anywhere.

param(
    [Parameter(Mandatory)][string]$AppDir,
    [Parameter(Mandatory)][string]$DataDir,
    [int]$AppPort = 5080,
    [int]$DbPort = 5433
)

. (Join-Path $PSScriptRoot 'common.ps1')

Start-SetupLog $DataDir 'install-db'

try {
    $pgBin      = Join-Path $AppDir 'pgsql\bin'
    $pgData     = Join-Path $DataDir 'pgdata'
    $configPath = Get-ConfigPath $DataDir
    $existing   = Test-Path (Join-Path $pgData 'PG_VERSION')

    if ($existing) {
        Write-Log "Found an existing database cluster in $pgData; keeping it."

        if (-not (Test-Path $configPath)) {
            throw "The data folder has a database but no $configPath. Restore that file or use an empty data folder."
        }
    }
    else {
        $adminPassword = $env:RP_DB_ADMIN_PASSWORD
        if ([string]::IsNullOrEmpty($adminPassword)) {
            throw 'No database administrator password was provided.'
        }

        foreach ($folder in 'config', 'logs', 'media', 'backup-work', 'backups', 'keys', 'tickets', 'bills', 'previews', 'pgdata') {
            New-Item -ItemType Directory -Force -Path (Join-Path $DataDir $folder) | Out-Null
        }

        # ProgramData lets every local user read what is in it. This folder holds the connection
        # string and the whole database, so it is SYSTEM and Administrators only. The app service
        # runs as LocalSystem, so it keeps full access.
        Write-Log 'Locking down the data folder.'
        Invoke-Tool 'icacls.exe' @($DataDir, '/inheritance:r',
            '/grant:r', "${SidSystem}:(OI)(CI)F", "${SidAdministrators}:(OI)(CI)F", '/T', '/C', '/Q') | Out-Null

        # The database service runs as NetworkService, so it needs the cluster folder.
        #
        # initdb deliberately drops administrator rights when started from an elevated process,
        # and Administrators is the only group left on the folder after the lockdown. The
        # installing user gets explicit access for the duration of initdb, removed afterwards.
        $me = '*' + [Security.Principal.WindowsIdentity]::GetCurrent().User.Value
        Invoke-Tool 'icacls.exe' @($pgData, '/grant', "${SidNetworkService}:(OI)(CI)F", "${me}:(OI)(CI)F", '/T', '/C', '/Q') | Out-Null

        $pwFile = Join-Path $env:TEMP ('rp-' + [guid]::NewGuid().ToString('N') + '.txt')
        try {
            [IO.File]::WriteAllText($pwFile, $adminPassword)

            # UTF8 with the C locale: predictable on any Windows language, and no dependence on a
            # Windows locale name that might not exist on the client's machine.
            Invoke-Tool (Join-Path $pgBin 'initdb.exe') @(
                '-D', $pgData,
                '-U', 'postgres',
                "--pwfile=$pwFile",
                '-E', 'UTF8',
                '--locale=C',
                '--auth=scram-sha-256'
            ) -WorkingDirectory $pgBin | Out-Null
        }
        finally {
            Remove-Item $pwFile -Force -ErrorAction SilentlyContinue
        }

        Invoke-Tool 'icacls.exe' @($pgData, '/remove', $me, '/T', '/C', '/Q') | Out-Null

        # Localhost only: nothing but the app on this PC ever talks to the database. Waiters reach
        # the app over the LAN, never Postgres. Port 5433 so an existing PostgreSQL on 5432 is
        # left alone.
        Add-Content -Path (Join-Path $pgData 'postgresql.conf') -Encoding ASCII -Value @(
            '',
            '# ---- RestaurantPos ----',
            "port = $DbPort",
            "listen_addresses = 'localhost'",
            'logging_collector = on',
            "log_directory = 'log'",
            "log_filename = 'postgresql-%a.log'",
            'log_truncate_on_rotation = on',
            'log_rotation_age = 1d',
            'log_rotation_size = 0'
        )

        Write-Log 'Database cluster created.'
    }

    if (-not (Test-ServiceExists $DbServiceName)) {
        Write-Log "Registering the $DbServiceName service."
        Invoke-Tool (Join-Path $pgBin 'pg_ctl.exe') @(
            'register',
            '-N', $DbServiceName,
            '-U', 'NT AUTHORITY\NetworkService',
            '-D', $pgData,
            '-S', 'auto',
            '-w'
        ) -WorkingDirectory $pgBin | Out-Null

        Set-Service -Name $DbServiceName -DisplayName 'RestaurantPos Database'
    }

    Invoke-Tool 'sc.exe' @('failure', $DbServiceName, 'reset=', '86400', 'actions=', 'restart/5000/restart/10000/restart/30000') | Out-Null

    Start-Service -Name $DbServiceName
    Wait-DbReady $pgBin $DbPort

    if (-not $existing) {
        $appPassword = New-Secret 32
        $sqlFile = Join-Path $env:TEMP ('rp-' + [guid]::NewGuid().ToString('N') + '.sql')

        try {
            [IO.File]::WriteAllText($sqlFile, @"
CREATE ROLE restaurantpos LOGIN PASSWORD '$appPassword';
CREATE DATABASE restaurantpos OWNER restaurantpos ENCODING 'UTF8' TEMPLATE template0;
"@)

            $env:PGPASSWORD = $adminPassword
            Invoke-Tool (Join-Path $pgBin 'psql.exe') @(
                '-h', 'localhost', '-p', "$DbPort",
                '-U', 'postgres', '-d', 'postgres',
                '-v', 'ON_ERROR_STOP=1',
                '-f', $sqlFile
            ) -WorkingDirectory $pgBin | Out-Null
        }
        finally {
            Remove-Item Env:\PGPASSWORD -ErrorAction SilentlyContinue
            Remove-Item $sqlFile -Force -ErrorAction SilentlyContinue
        }

        Write-Log 'Created the restaurantpos role and database.'

        # Only what differs per machine. Everything else comes from the appsettings.json shipped
        # with the app, so a new setting added in a later version needs no change here.
        #
        # AutoMigrate stays on for the installed app: migrations are only ever pending right after
        # an update (already applied by the installer) or right after restoring an older backup,
        # where bringing the schema forward is exactly what has to happen.
        $config = [ordered]@{
            ConnectionStrings = [ordered]@{
                DefaultConnection = "Host=localhost;Port=$DbPort;Database=restaurantpos;Username=restaurantpos;Password=$appPassword"
            }
            Database = [ordered]@{ AutoMigrate = $true }
            Kestrel = [ordered]@{
                Endpoints = [ordered]@{
                    Http = [ordered]@{ Url = "http://0.0.0.0:$AppPort" }
                }
            }
            Backup = [ordered]@{
                PostgresBinPath = $pgBin
                WorkPath        = (Join-Path $DataDir 'backup-work')
                RestartMode     = 'Service'
            }
            Images = [ordered]@{
                RootPath = (Join-Path $DataDir 'media')
            }
            Printing = [ordered]@{
                # Index-matched onto the two placeholder file printers in appsettings.json, so
                # tickets land in the data folder until the owner picks real printers.
                Printers = @(
                    [ordered]@{ Directory = (Join-Path $DataDir 'tickets') },
                    [ordered]@{ Directory = (Join-Path $DataDir 'bills') }
                )
                Preview = [ordered]@{
                    SavePng   = $false
                    Directory = (Join-Path $DataDir 'previews')
                }
            }
        }

        $json = $config | ConvertTo-Json -Depth 10
        [IO.File]::WriteAllText($configPath, $json, (New-Object Text.UTF8Encoding $false))

        Write-Log "Wrote $configPath"
    }

    exit 0
}
catch {
    Write-Log "FAILED: $($_.Exception.Message)"
    Write-Log $_.ScriptStackTrace
    exit 1
}
