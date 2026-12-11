param(
    [string]$DataDir = "D:\AI-Hybrid\.local-data",
    [string]$BackupRoot = "D:\AI-Hybrid\backups",
    [string]$DockerVolume = ""
)

$ErrorActionPreference = "Stop"
$stamp = Get-Date -Format "yyyyMMdd-HHmmss"
$dest = Join-Path $BackupRoot "backup-$stamp"
New-Item -ItemType Directory -Force -Path $dest | Out-Null

if (-not [string]::IsNullOrWhiteSpace($DockerVolume)) {
    Write-Host "Backing up Docker volume '$DockerVolume' to '$dest'..." -ForegroundColor Cyan
    docker run --rm -v "${DockerVolume}:/source:ro" -v "${dest}:/backup" alpine sh -c "cp -a /source/. /backup/"
}
else {
    $db = Join-Path $DataDir "factory-central.db"
    $keys = Join-Path $DataDir "keys"
    if (-not (Test-Path $db)) {
        throw "Database not found at '$db'."
    }
    Copy-Item $db (Join-Path $dest "factory-central.db") -Force
    if (Test-Path "$db-wal") { Copy-Item "$db-wal" (Join-Path $dest "factory-central.db-wal") -Force }
    if (Test-Path "$db-shm") { Copy-Item "$db-shm" (Join-Path $dest "factory-central.db-shm") -Force }
    if (Test-Path $keys) { Copy-Item $keys (Join-Path $dest "keys") -Recurse -Force }
}

Write-Host "Backup completed cleanly at: $dest" -ForegroundColor Green
