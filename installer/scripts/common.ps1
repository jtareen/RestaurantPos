# Shared by every setup script. Dot-source it: . (Join-Path $PSScriptRoot 'common.ps1')
#
# Written for Windows PowerShell 5.1, which is what every Windows 10 machine has. No PowerShell 7
# syntax (??, ternaries, &&) anywhere in these scripts.

$ErrorActionPreference = 'Stop'

$AppServiceName = 'RestaurantPos'
$DbServiceName  = 'RestaurantPos-DB'
$FirewallRule   = 'RestaurantPos'

# SIDs rather than names, so this works on a Windows installed in any language.
$SidSystem         = '*S-1-5-18'
$SidAdministrators = '*S-1-5-32-544'
$SidNetworkService = '*S-1-5-20'

function Start-SetupLog([string]$DataDir, [string]$Name) {
    $logDir = Join-Path $DataDir 'logs'
    New-Item -ItemType Directory -Force -Path $logDir | Out-Null
    $script:LogFile = Join-Path $logDir 'installer.log'
    Write-Log ''
    Write-Log "===== $Name ====="
}

function Write-Log([string]$Message) {
    $line = '{0:yyyy-MM-dd HH:mm:ss}  {1}' -f (Get-Date), $Message
    Write-Host $line
    if ($script:LogFile) {
        Add-Content -Path $script:LogFile -Value $line -Encoding UTF8
    }
}

function Format-Argument([string]$Value) {
    if ($Value -notmatch '[\s"]') { return $Value }

    # Backslashes before a closing quote must be doubled, or they escape the quote.
    $escaped = ($Value -replace '"', '\"') -replace '(\\+)$', '$1$1'
    return '"' + $escaped + '"'
}

# Runs a native tool and fails loudly on a non-zero exit code.
#
# Start-Process with redirected files, not `& tool 2>&1`: in PowerShell 5.1 with
# ErrorActionPreference=Stop, any line a tool writes to stderr becomes a terminating error, and the
# Postgres tools write ordinary progress messages to stderr.
#
# Never pass a secret as an argument. Arguments are logged here and are visible to every process
# on the machine. Secrets go in environment variables (PGPASSWORD) or temp files.
function Invoke-Tool {
    param(
        [Parameter(Mandatory)][string]$FilePath,
        [string[]]$Arguments = @(),
        [string]$WorkingDirectory = $env:SystemRoot,
        [switch]$AllowFailure,
        [switch]$Quiet
    )

    $argLine = ($Arguments | ForEach-Object { Format-Argument $_ }) -join ' '
    $name = Split-Path $FilePath -Leaf

    if (-not $Quiet) { Write-Log "> $name $argLine" }

    $out = [IO.Path]::GetTempFileName()
    $err = [IO.Path]::GetTempFileName()

    try {
        $process = Start-Process -FilePath $FilePath -ArgumentList $argLine `
            -WorkingDirectory $WorkingDirectory -NoNewWindow -Wait -PassThru `
            -RedirectStandardOutput $out -RedirectStandardError $err

        $text = [string](Get-Content $out -Raw) + [string](Get-Content $err -Raw)
        if ($text -and -not $Quiet) { Write-Log $text.TrimEnd() }

        if ($process.ExitCode -ne 0 -and -not $AllowFailure) {
            throw "$name exited with code $($process.ExitCode)"
        }

        return $process.ExitCode
    }
    finally {
        Remove-Item $out, $err -Force -ErrorAction SilentlyContinue
    }
}

function Get-ConfigPath([string]$DataDir) {
    Join-Path $DataDir 'config\appsettings.Production.json'
}

# The installer writes the connection string itself, so its shape is known: Key=Value pairs, no
# quoting, and a password made of letters and digits only.
function Read-Connection([string]$DataDir) {
    $config = Get-Content (Get-ConfigPath $DataDir) -Raw | ConvertFrom-Json
    $parts = @{}

    foreach ($pair in $config.ConnectionStrings.DefaultConnection.Split(';')) {
        if ($pair -match '^\s*([^=]+?)\s*=\s*(.*)$') {
            $parts[$Matches[1].ToLowerInvariant()] = $Matches[2]
        }
    }

    [pscustomobject]@{
        Host     = $parts['host']
        Port     = $parts['port']
        Database = $parts['database']
        Username = $parts['username']
        Password = $parts['password']
    }
}

function Wait-DbReady([string]$PgBin, [string]$Port, [int]$TimeoutSeconds = 90) {
    $deadline = (Get-Date).AddSeconds($TimeoutSeconds)

    do {
        $code = Invoke-Tool (Join-Path $PgBin 'pg_isready.exe') @('-h', 'localhost', '-p', "$Port") -AllowFailure -Quiet
        if ($code -eq 0) {
            Write-Log "PostgreSQL is accepting connections on port $Port."
            return
        }
        Start-Sleep -Seconds 2
    } while ((Get-Date) -lt $deadline)

    throw "PostgreSQL did not accept connections on port $Port within $TimeoutSeconds seconds."
}

# Letters and digits only, and no look-alikes (0/O, 1/l/I). The value lands in a connection string
# and in SQL, where anything else would need escaping.
function New-Secret([int]$Length = 32) {
    $chars = 'ABCDEFGHJKLMNPQRSTUVWXYZabcdefghijkmnopqrstuvwxyz23456789'
    $bytes = New-Object byte[] $Length
    $rng = [Security.Cryptography.RandomNumberGenerator]::Create()
    try { $rng.GetBytes($bytes) } finally { $rng.Dispose() }
    -join ($bytes | ForEach-Object { $chars[$_ % $chars.Length] })
}

# Hides a folder's contents from ordinary Windows users. Best effort, by design.
#
# Inheritance is converted to explicit entries rather than removed, so SYSTEM and Administrators
# keep the access they already have from ProgramData and only the Users entries are taken away.
# Every step tolerates failure, and the result is proven by writing a probe file: a permissions
# tweak must never be able to lock the installer, an update, or a support session out of the
# folder it is working in. If the probe fails, the inherited permissions are put back.
function Protect-Folder([string]$Path) {
    Invoke-Tool 'icacls.exe' @($Path, '/inheritance:d', '/T', '/C', '/Q') -AllowFailure | Out-Null

    # Users, Authenticated Users, Power Users.
    foreach ($sid in '*S-1-5-32-545', '*S-1-5-11', '*S-1-5-32-546') {
        Invoke-Tool 'icacls.exe' @($Path, '/remove:g', $sid, '/T', '/C', '/Q') -AllowFailure | Out-Null
    }

    $probe = Join-Path $Path ('probe-' + [guid]::NewGuid().ToString('N'))

    try {
        Set-Content -Path $probe -Value 'ok'
        Remove-Item $probe -Force
        Write-Log "Restricted $Path to administrators and the system."
    }
    catch {
        Write-Log "Couldn't restrict $Path, so its permissions were left as they were. $($_.Exception.Message)"
        Invoke-Tool 'icacls.exe' @($Path, '/reset', '/T', '/C', '/Q') -AllowFailure | Out-Null
    }
}

function Test-ServiceExists([string]$Name) {
    $null -ne (Get-Service -Name $Name -ErrorAction SilentlyContinue)
}