# One-time (and whenever you move to a new PostgreSQL minor version): downloads the PostgreSQL
# binaries and the Visual C++ runtime into installer\vendor, which build.ps1 packs into the setup.
#
#   .\prepare-vendor.ps1                          # default version below
#   .\prepare-vendor.ps1 -PostgresVersion 18.7-1  # a later build, as named on EDB's download page
#
# Stay on major version 18. A minor bump (18.6 -> 18.7) is a drop-in binary swap that updates
# handle by themselves. A major bump (18 -> 19) changes the on-disk format and needs pg_upgrade or
# a dump and restore; the installer does NOT do that.

param(
    [string]$PostgresVersion = '18.6-3'
)

$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'   # Invoke-WebRequest is many times slower with the progress bar
[Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12

$vendor = Join-Path $PSScriptRoot 'vendor'
New-Item -ItemType Directory -Force -Path $vendor | Out-Null

# ---- PostgreSQL ---------------------------------------------------------------------------

$zipName = "postgresql-$PostgresVersion-windows-x64-binaries.zip"
$zip = Join-Path $vendor $zipName

if (-not (Test-Path $zip)) {
    $url = "https://get.enterprisedb.com/postgresql/$zipName"
    Write-Host "Downloading $url"
    Invoke-WebRequest -Uri $url -OutFile $zip -UseBasicParsing
}

$pgsql = Join-Path $vendor 'pgsql'
if (Test-Path $pgsql) { Remove-Item $pgsql -Recurse -Force }

# tar.exe ships with Windows 10 and reads zips. It is used instead of Expand-Archive because it can
# skip pgAdmin while extracting: pgAdmin's paths are deep enough to break Expand-Archive, and the
# restaurant does not need a database GUI on the till.
Write-Host 'Extracting server binaries (skipping pgAdmin, StackBuilder, docs, headers, symbols)'
& tar.exe -xf $zip -C $vendor `
    --exclude 'pgsql/pgAdmin 4' `
    --exclude 'pgsql/StackBuilder' `
    --exclude 'pgsql/doc' `
    --exclude 'pgsql/include' `
    --exclude 'pgsql/symbols'
if ($LASTEXITCODE -ne 0) { throw "tar failed with exit code $LASTEXITCODE" }

foreach ($tool in 'postgres', 'initdb', 'pg_ctl', 'psql', 'pg_dump', 'pg_restore', 'pg_isready') {
    if (-not (Test-Path (Join-Path $pgsql "bin\$tool.exe"))) { throw "Extracted binaries are missing $tool.exe" }
}

$size = (Get-ChildItem $pgsql -Recurse -File | Measure-Object Length -Sum).Sum / 1MB
Write-Host ("PostgreSQL ready: {0} ({1:N0} MB)" -f (& (Join-Path $pgsql 'bin\postgres.exe') --version), $size)

# ---- Visual C++ runtime -------------------------------------------------------------------

$redist = Join-Path $vendor 'vc_redist.x64.exe'
if (-not (Test-Path $redist)) {
    Write-Host 'Downloading the Visual C++ 2015-2022 x64 runtime'
    Invoke-WebRequest -Uri 'https://aka.ms/vs/17/release/vc_redist.x64.exe' -OutFile $redist -UseBasicParsing
}

Write-Host 'Vendor folder ready.'
