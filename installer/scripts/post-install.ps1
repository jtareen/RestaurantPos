# Runs after the files are in place, on fresh installs and updates alike.
#
#   1. Migrates and seeds the database by running the app once with --MigrateOnly=true. A failure
#      is caught here, while someone is watching the installer, rather than as a service that
#      silently will not start. On a fresh install the seeder reads the owner account from the
#      Seed__* environment variables the installer set.
#   2. Registers (or re-points) the RestaurantPos service with restart-on-failure.
#   3. Opens the firewall port, applies power settings, starts the app and waits for it to answer.
#   4. Writes the LAN addresses waiters should use, for the installer's finish page.
#
# Exit codes: 0 fine, 10 migration failed (app left stopped), 11 app did not answer, 1 anything else.

param(
    [Parameter(Mandatory)][string]$AppDir,
    [Parameter(Mandatory)][string]$DataDir,
    [int]$AppPort = 5080,
    [int]$DbPort = 5433,
    [switch]$NoSleep
)

. (Join-Path $PSScriptRoot 'common.ps1')

Start-SetupLog $DataDir 'post-install'

try {
    $appFolder = Join-Path $AppDir 'app'
    $exe       = Join-Path $appFolder 'RestaurantPos.Web.exe'
    $pgBin     = Join-Path $AppDir 'pgsql\bin'

    # ---- database up ------------------------------------------------------------------------

    Start-Service -Name $DbServiceName
    Wait-DbReady $pgBin $DbPort

    # ---- migrate and seed -------------------------------------------------------------------

    Write-Log 'Applying database migrations and seed data.'
    $code = Invoke-Tool $exe @("--DataRoot=$DataDir", '--MigrateOnly=true') -WorkingDirectory $appFolder -AllowFailure

    if ($code -ne 0) {
        Write-Log "Migration failed with exit code $code. RestaurantPos has not been started."
        exit 10
    }

    # ---- app service ------------------------------------------------------------------------

    $binPath = "`"$exe`" --DataRoot=`"$DataDir`""

    if (-not (Test-ServiceExists $AppServiceName)) {
        Write-Log "Registering the $AppServiceName service."
        New-Service -Name $AppServiceName `
            -BinaryPathName $binPath `
            -DisplayName 'RestaurantPos Server' `
            -Description 'Serves RestaurantPos to the counter and to waiter devices on the local network.' `
            -StartupType Automatic `
            -DependsOn $DbServiceName | Out-Null
    }
    else {
        # Written straight to the registry: sc.exe's handling of nested quotes is not worth the risk.
        Set-ItemProperty -Path "HKLM:\SYSTEM\CurrentControlSet\Services\$AppServiceName" -Name ImagePath -Value $binPath
    }

    # Restart on failure. failureflag 1 also counts "stopped with a non-zero exit code" as a
    # failure, which is how the restore page's restart works (AppRestarter exits with code 1).
    Invoke-Tool 'sc.exe' @('failure', $AppServiceName, 'reset=', '86400', 'actions=', 'restart/5000/restart/5000/restart/30000') | Out-Null
    Invoke-Tool 'sc.exe' @('failureflag', $AppServiceName, '1') | Out-Null

    # ---- firewall ---------------------------------------------------------------------------

    # Profile Any: plenty of restaurant routers leave the network marked Public, and a
    # Private-only rule would silently lock every waiter out.
    Get-NetFirewallRule -DisplayName $FirewallRule -ErrorAction SilentlyContinue | Remove-NetFirewallRule
    New-NetFirewallRule -DisplayName $FirewallRule `
        -Description 'RestaurantPos: lets waiter devices on the LAN reach the server.' `
        -Direction Inbound -Protocol TCP -LocalPort $AppPort -Action Allow -Profile Any | Out-Null
    Write-Log "Firewall open for TCP $AppPort."

    # ---- power and updates ------------------------------------------------------------------

    if ($NoSleep) {
        foreach ($setting in 'standby-timeout-ac', 'hibernate-timeout-ac') {
            Invoke-Tool 'powercfg.exe' @('/change', $setting, '0') -AllowFailure | Out-Null
        }
        Write-Log 'Sleep and hibernate disabled on mains power.'
    }

    # Keep Windows Update from restarting the PC during service hours (10:00 to 04:00, the
    # longest window Windows allows). Best effort: a policy on the machine can override it.
    try {
        $wu = 'HKLM:\SOFTWARE\Microsoft\WindowsUpdate\UX\Settings'
        New-Item -Path $wu -Force | Out-Null
        Set-ItemProperty -Path $wu -Name ActiveHoursStart -Value 10 -Type DWord
        Set-ItemProperty -Path $wu -Name ActiveHoursEnd -Value 4 -Type DWord
        Set-ItemProperty -Path $wu -Name SmartActiveHoursState -Value 0 -Type DWord
        Write-Log 'Windows Update active hours set to 10:00-04:00.'
    }
    catch {
        Write-Log "Couldn't set Windows Update active hours: $($_.Exception.Message)"
    }

    # ---- start and check --------------------------------------------------------------------

    Write-Log 'Starting RestaurantPos.'
    Start-Service -Name $AppServiceName

    $answered = $false
    $deadline = (Get-Date).AddSeconds(90)

    while (-not $answered -and (Get-Date) -lt $deadline) {
        try {
            $response = Invoke-WebRequest -Uri "http://localhost:$AppPort/" -UseBasicParsing -TimeoutSec 5
            $answered = $response.StatusCode -lt 500
        }
        catch {
            Start-Sleep -Seconds 2
        }
    }

    # ---- addresses for the finish page ------------------------------------------------------

    $addresses = Get-NetIPAddress -AddressFamily IPv4 -ErrorAction SilentlyContinue |
        Where-Object {
            $_.IPAddress -notlike '127.*' -and
            $_.IPAddress -notlike '169.254.*' -and
            $_.InterfaceAlias -notmatch 'vEthernet|VirtualBox|VMware|Loopback'
        } |
        ForEach-Object { "http://$($_.IPAddress):$AppPort" }

    Set-Content -Path (Join-Path $DataDir 'logs\lan-addresses.txt') -Value $addresses -Encoding ASCII
    Write-Log ('Waiter addresses: ' + ($addresses -join ', '))

    if (-not $answered) {
        Write-Log "RestaurantPos did not answer on http://localhost:$AppPort within 90 seconds."
        exit 11
    }

    Write-Log 'RestaurantPos is up.'
    exit 0
}
catch {
    Write-Log "FAILED: $($_.Exception.Message)"
    Write-Log $_.ScriptStackTrace
    exit 1
}
