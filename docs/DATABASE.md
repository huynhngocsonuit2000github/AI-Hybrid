# Unified Database Schema & Migration Architecture

Factory Central consolidates `manager.db` (AWM) and `runner.sqlite` (Runner) into a unified EF Core SQLite database (`/data/factory-central.db` in WAL mode) managed via `FactoryCentralDbContext` and EF Core migrations (`Persistence/Migrations`).

## Schema Tables

### Worker Infrastructure & Templates
- `Workers`: Container lifecycle (`RuntimeState`, `DesiredRuntime`, `AuthState`), `TemplateId` / `TemplateVersion` snapshot isolation, volume bindings, SSH endpoint & `ManagedSshPrivateKeyProtected` (ASP.NET DataProtection).
- `WorkerTemplates`: Versioned blueprints (`Architecture`, `Provider`, `BaseImage`, `PackagesJson`, `CpuLimit`, `MemoryMiB`, `IsArchived`).
- `WorkerOperations`: Idempotent async Docker provisioning/lifecycle/package-install operations.
- `WorkerClaims`: Exclusive leasing table used by worker lifecycle & terminal conflict guards.

### AI Accounts & Usage/Quota Telemetry
- `AiAccounts`: Provider account metadata (`codex`/`agy`), `MaxConcurrentExecutions`, `AuthStatus`, `CooldownUntilUtc`, `CooldownReason`.
- `AiAccountWorkerLinks`: Many-to-many link with `IsPrimary` flag synced to `WorkerPool.AiAccountId`.
- `AiQuotaSnapshots`: Timestamped telemetry snapshots tagged by `TelemetrySource` (`ProviderReported`, `LocallyMeasured`, `Estimated`, `Unknown`) and `RateLimitStatus`.
- `AiUsageLedger`: Per-execution request and token ledger (`LocallyMeasured`).

### Control Center & Execution Engine
- `Projects`: Execution configurations (`JiraProjectKey`, `GitHubUrl`, `DefaultBranch`, `WorkspaceStrategy`, `PreferredProvider`, `PreferredModel`, `MaxConcurrency`, `IsExecutionEnabled`).
- `WorkerPool`: Pool registration (`WorkerId`, `IsManagedWorker`, encrypted `ProtectedPrivateKey`, `SchedulingEnabled`, `IsPaused`, `IsDraining`, `Priority`, `SupportedModelsJson`, `AiAccountId`).
- `ProjectWorkerAssignments`: Explicit `(ProjectId, WorkerId)` many-to-many routing.
- `GitHubCredentials`, `JiraTasks`, `IntakeLogs`, `TaskExecutions` (with `AiAccountId`, `ScheduledForUtc`, `DispatchBlockedReason`), `AgentRuns`, `TaskDeliveries`, `PrReviews`, `PrConflicts`, `ExecutionChangeSummaries`, `TaskDependencies`, `JiraDependencyStates`, `MergeReservations`.

### Requirement Synchronization & Jira Provisioning
- `RequirementSources`: Allowlisted GitHub repo/branch/path, authorized publishers JSON, `RequireCommitSignature`, polling checkpoints (`LastPolledAtUtc`, `LastSuccessfulSyncAtUtc`).
- `IncomingRequirements`: Discovered requirements (`RequirementId`, `Version` unique index), immutable `PayloadHash`, provenance verification status, processing state machine (`Discovered`, `Validating`, `Validated`, `CreatingJiraIssues`, `LinkingDependencies`, `Completed`, `RetryPending`, `Rejected`, `Blocked`, `ManualInterventionRequired`).
- `RequirementJiraMappings`: App-to-Jira project/type/status/label/dependency configuration.
- `RequirementJiraTickets`: Unique index on `(RequirementId, RequirementVersion, TaskId)` and unique `CorrelationKey` index for duplicate prevention.
- `RequirementSyncEvents`: Local operational receipts and error logs.

## V1 Migration & Cutover Procedure

Tooling: `V1DatabaseMigrator` (invocable via `dotnet run --project src/FactoryCentral.Api -- migrate ...` or `scripts/migrate-from-v1.ps1`).

1. **Quiesce V1 schedulers before live cutover** so old Runner and Factory Central never dispatch the same task concurrently.
2. **Copy ASP.NET DataProtection keys** (`/data/keys/key-*.xml`) into Factory Central `--target-keys-dir` so `ManagedSshPrivateKeyProtected` values decrypt without key rotation.
3. **Run Dry-Run**:
   ```powershell
   .\scripts\migrate-from-v1.ps1 -ManagerDbPath <path>\manager.db -RunnerDbPath <path>\runner.sqlite -SourceKeysDir <path>\keys -DryRun
   ```
4. **Run Live Migration** (creates `.bak` timestamped backup automatically, reads sources `Mode=ReadOnly`, converts any in-flight `Preparing`/`Coding`/`Verifying`/`Delivering` execution safely to `Recovery Required`, and runs `PRAGMA integrity_check`).
5. **Verify Report**: Inspect `docs/last-migration-report.json`.
6. **Rollback**: Stop Factory Central, run `scripts/restore.ps1 -BackupDir <backup>`, and restart V1 containers (source databases/volumes remain completely untouched).
