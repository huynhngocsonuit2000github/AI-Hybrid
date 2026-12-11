param(
    [string]$ManagerDbPath,
    [string]$RunnerDbPath,
    [string]$SourceKeysDir,
    [string]$TargetDbPath = "D:\AI-Hybrid\.local-data\factory-central.db",
    [string]$TargetKeysDir = "D:\AI-Hybrid\.local-data\keys",
    [string]$ReportOut = "D:\AI-Hybrid\docs\last-migration-report.json",
    [switch]$DryRun
)

$ErrorActionPreference = "Stop"
$root = Split-Path -Parent $PSScriptRoot
$apiProj = Join-Path $root "src\FactoryCentral.Api\FactoryCentral.Api.csproj"

$cmdArgs = @("run", "--project", $apiProj, "--", "migrate", "--target-db", $TargetDbPath, "--target-keys-dir", $TargetKeysDir, "--report-out", $ReportOut)
if ($ManagerDbPath) { $cmdArgs += @("--manager-db", $ManagerDbPath) }
if ($RunnerDbPath) { $cmdArgs += @("--runner-db", $RunnerDbPath) }
if ($SourceKeysDir) { $cmdArgs += @("--keys-dir", $SourceKeysDir) }
if ($DryRun) { $cmdArgs += "--dry-run" }

Write-Host "Executing V1 -> Factory Central database migration (DryRun=$DryRun)..." -ForegroundColor Cyan
& dotnet @cmdArgs
if ($LASTEXITCODE -ne 0) {
    throw "Migration command failed with exit code $LASTEXITCODE."
}
Write-Host "Migration finished. Report saved to: $ReportOut" -ForegroundColor Green
