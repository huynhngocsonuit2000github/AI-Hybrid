param(
    [switch]$LocalDev,
    [int]$Port = 5090
)

$ErrorActionPreference = "Stop"
$root = Split-Path -Parent $PSScriptRoot

if ($LocalDev) {
    Write-Host "Starting Factory Central locally on http://127.0.0.1:$Port ..." -ForegroundColor Cyan
    $env:ASPNETCORE_URLS = "http://127.0.0.1:$Port"
    if (-not $env:Factory__DataDir) {
        $env:Factory__DataDir = Join-Path $root ".local-data"
    }
    $env:Factory__DbPath = Join-Path $env:Factory__DataDir "factory-central.db"
    $env:Factory__KeysDir = Join-Path $env:Factory__DataDir "keys"
    dotnet run --project (Join-Path $root "src\FactoryCentral.Api\FactoryCentral.Api.csproj")
    exit $LASTEXITCODE
}

Write-Host "Ensuring 'ai-workers' Docker network exists..." -ForegroundColor Cyan
$net = docker network ls --filter "name=^ai-workers$" --format "{{.Name}}"
if (-not $net) {
    docker network create ai-workers | Out-Null
}

Write-Host "Starting Factory Central via Docker Compose..." -ForegroundColor Cyan
Push-Location $root
try {
    docker compose up -d --build
}
finally {
    Pop-Location
}
