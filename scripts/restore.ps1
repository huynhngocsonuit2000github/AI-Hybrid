param(
    [Parameter(Mandatory = $true)][string]$BackupDir,
    [string]$DataDir = "D:\AI-Hybrid\.local-data",
    [string]$DockerVolume = ""
)

$ErrorActionPreference = "Stop"
if (-not (Test-Path $BackupDir)) {
    throw "Backup directory not found: '$BackupDir'."
}

if (-not [string]::IsNullOrWhiteSpace($DockerVolume)) {
    Write-Host "Restoring Docker volume '$DockerVolume' from '$BackupDir'..." -ForegroundColor Yellow
    docker run --rm -v "${DockerVolume}:/target" -v "${BackupDir}:/backup:ro" alpine sh -c "rm -rf /target/* && cp -a /backup/. /target/"
}
else {
    New-Item -ItemType Directory -Force -Path $DataDir | Out-Null
    $dbSrc = Join-Path $BackupDir "factory-central.db"
    if (-not (Test-Path $dbSrc)) {
        throw "Backup missing factory-central.db in '$BackupDir'."
    }
    Copy-Item $dbSrc (Join-Path $DataDir "factory-central.db") -Force
    $keysSrc = Join-Path $BackupDir "keys"
    if (Test-Path $keysSrc) {
        Copy-Item $keysSrc (Join-Path $DataDir "keys") -Recurse -Force
    }
}

Write-Host "Restore completed from '$BackupDir'. Restart Factory Central to load restored state." -ForegroundColor Green
