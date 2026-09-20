# Builds installer\output\RestaurantPos-Setup-<version>.exe
#
#   .\build.ps1 -Version 1.0.0
#   .\build.ps1 -Version 1.0.1 -SkipTests
#
# Bump the version for every build that goes to a client. It appears in Programs and Features, in
# the pre-update backup's file name and in the setup file name, and it is how you tell which
# build a restaurant is running.

param(
    [Parameter(Mandatory)]
    [ValidatePattern('^\d+\.\d+\.\d+$')]
    [string]$Version,

    [switch]$SkipTests
)

$ErrorActionPreference = 'Stop'

$root    = Split-Path $PSScriptRoot -Parent
$staging = Join-Path $PSScriptRoot 'staging'

foreach ($required in 'vendor\pgsql\bin\postgres.exe', 'vendor\vc_redist.x64.exe') {
    if (-not (Test-Path (Join-Path $PSScriptRoot $required))) {
        throw "Missing installer\$required. Run .\prepare-vendor.ps1 first."
    }
}

$iscc = @(
    "${env:ProgramFiles(x86)}\Inno Setup 6\ISCC.exe",
    "$env:ProgramFiles\Inno Setup 6\ISCC.exe",
    "$env:LOCALAPPDATA\Programs\Inno Setup 6\ISCC.exe"
) | Where-Object { Test-Path $_ } | Select-Object -First 1

if (-not $iscc) { throw 'Inno Setup 6 not found. Install it from https://jrsoftware.org/isdl.php' }

if (-not $SkipTests) {
    Write-Host '== Tests' -ForegroundColor Cyan
    dotnet test (Join-Path $root 'RestaurantPos.slnx') -c Release
    if ($LASTEXITCODE -ne 0) { throw 'Tests failed; not building a setup from this code.' }
}

Write-Host "== Publishing $Version" -ForegroundColor Cyan
if (Test-Path $staging) { Remove-Item $staging -Recurse -Force }

# Self-contained: the client PC needs no .NET install, and the runtime version is the one tested.
dotnet publish (Join-Path $root 'RestaurantPos.Web\RestaurantPos.Web.csproj') `
    -c Release -r win-x64 --self-contained true `
    -p:Version=$Version `
    -o (Join-Path $staging 'app')
if ($LASTEXITCODE -ne 0) { throw 'dotnet publish failed.' }

Write-Host '== Compiling setup' -ForegroundColor Cyan
& $iscc "/DAppVersion=$Version" "/DStagingDir=$staging" (Join-Path $PSScriptRoot 'RestaurantPos.iss')
if ($LASTEXITCODE -ne 0) { throw 'Inno Setup failed.' }

$setup = Join-Path $PSScriptRoot "output\RestaurantPos-Setup-$Version.exe"
Write-Host ("== Done: {0} ({1:N0} MB)" -f $setup, ((Get-Item $setup).Length / 1MB)) -ForegroundColor Green
