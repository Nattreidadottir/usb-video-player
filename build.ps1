param(
    [switch]$SkipTests,
    [switch]$SkipHardwareTests
)
$ErrorActionPreference = 'Stop'
$root = $PSScriptRoot

function Resolve-Dotnet {
    $local = Join-Path $env:USERPROFILE '.dotnet\dotnet.exe'
    if (Test-Path $local) { return $local }
    $cmd = Get-Command dotnet -ErrorAction SilentlyContinue
    if ($cmd) { return $cmd.Source }
    throw 'dotnet SDK 8.0 was not found. Install .NET 8 SDK and run this script again.'
}

$dotnet = Resolve-Dotnet
Write-Host "Using dotnet: $dotnet" -ForegroundColor DarkGray
& $dotnet build (Join-Path $root 'Usb3VideoPlayer.sln') -c Release -v minimal
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }

if (-not $SkipTests) {
    & $dotnet run --project (Join-Path $root 'tests\CoreTests\CoreTests.csproj') -c Release --no-build
    if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
    if (-not $SkipHardwareTests) {
        & $dotnet run --project (Join-Path $root 'tests\MediaTests\MediaTests.csproj') -c Release --no-build
        if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
    }
}
Write-Host 'Build completed.' -ForegroundColor Green
