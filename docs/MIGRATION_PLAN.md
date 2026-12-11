# Migration Plan — `D:\Workers` & `D:\N8n-Workers` to Factory Central V2.0

## 1. Guiding Principles

- **Zero Modification to Source Directories**: `D:\Workers` and `D:\N8n-Workers` remain completely untouched and read-only.
- **Zero Container/Volume Loss**: Existing worker containers (`awm_*`) and persistent volumes (`awm_ws_*`, `awm_auth_*`) remain mounted and functional.
- **Non-Destructive & Repeatable**: Migration runs against copied/backed-up SQLite snapshots, generates an ID mapping & integrity report, and supports `--dry-run`.
- **Single Active Scheduler Cutover**: Old Runner (`n8n-workers-phase1-runner-1`) and Factory Central must never dispatch from the same queue simultaneously.

---

## 2. Source Databases Investigated

1. **`manager.db`** (from Docker volume `workers_manager-data:/data/manager.db` or `D:\Workers\src\backend\WorkerManager.Api\.local\manager.db`)
   - Tables migrated: `Workers`, `WorkerTemplates`, `WorkerOperations`, `WorkerClaims`, `Activity`, `Admins`, `Settings`.
   - Encryption dependency: `/data/keys/*.xml` (ASP.NET Core DataProtection keys used for `ManagedSshPrivateKeyProtected`). Migration script copies `/data/keys` into Factory Central's `/data/keys` so existing managed SSH private keys decrypt seamlessly.
2. **`runner.sqlite`** (from Docker volume `n8n-workers-phase1_runner-data:/data/runner.sqlite`)
   - Tables migrated: `credentials`, `repositories`, `workers`, `worker_ai`, `tasks`, `task_executions`, `task_deliveries`, `agent_runs`, `pr_reviews`, `pr_conflicts`, `execution_change_summaries`, `task_dependencies`, `jira_dependency_states`, `intake_logs`, `runner_job_controls`.
   - Encryption dependency: `RUNNER_API_KEY`, `RUNNER_WORKER_ENCRYPTION_KEY`, `RUNNER_CREDENTIAL_ENCRYPTION_KEY` used by `SecretVault`. Migration tool accepts source keys (via environment variables / interactive prompt, never stored in source control) and re-encrypts or preserves ciphertext compatibly into Factory Central's unified `SecretVault`.

---

## 3. Migration Steps & ID Mapping

1. **Automated Backup**:
   - Export timestamped snapshots of `manager.db`, `keys/`, and `runner.sqlite` to `backups/migration-<timestamp>/`.
2. **Dry-Run (`scripts/migrate-from-v1.ps1 -DryRun` / `FactoryCentral.Api migrate --dry-run`)**:
   - Inspects both SQLite files read-only.
   - Verifies schema compatibility, counts records (`Workers`, `WorkerTemplates`, `Credentials`, `Repositories`, `Tasks`, `TaskExecutions`, `TaskDeliveries`, `PrReviews`, `PrConflicts`), checks active/in-flight executions, and prints a collision/mapping preview.
3. **Entity Mapping**:
   - `Workers` (`manager.db`) <-> `workers` (`runner.sqlite`) are matched by `Guid Id` (already identical across both systems: e.g., `Worker-01` = `2d2a4b5f-ff90-4993-b5f8-85de8238a894`).
   - Each matched worker creates a `WorkerPoolEntry` preserving `PausedReason`, `HostFingerprint`, SSH credentials, and `WorkerAi` configuration/observations (`AiAccount` association + `WorkerAiSelection`).
   - `repositories` -> `Projects` (`ProjectId` = repository `Id`, `JiraProjectKey`, `GitHubUrl`, `DefaultBranch`, `AccessMode`, `BuildCommand`, `TestCommand`, `CredentialId`), plus `ProjectWorkerAssignment` links to active pool workers.
   - `task_executions` -> `Executions` preserving `ExecutionId`, `TaskId`, `IssueKey`, `Status`, `Stage`, `PrUrl`, `PrNumber`, `CommitSha`, `JobIdentity`, and `Logs`. Any job still in an active state (`Preparing`, `Coding`, `Verifying`, `Delivering`) at snapshot time is imported as `Recovery Required` so Factory Central never blindly replays side effects.
   - `Admins` & `Settings` preserved so existing admin login continues working.
4. **Integrity Verification & Migration Report**:
   - Emits `migration-report-<timestamp>.json` comparing source vs target row counts, orphan checks, and secret decryption verification.

---

## 4. Controlled Cutover Procedure (Manual Operator Action)

1. Run Factory Central alongside existing services on a non-conflicting port (`FC_PORT=5090`) in read-only/paused-dispatch mode (`DispatchPaused=true`) to verify UI and migrated history.
2. When ready for cutover:
   - Stop `n8n-workers-phase1-runner-1` and `workers-manager-1` (ensuring no active execution is mid-flight).
   - Take final backup + run live migration into `factory-central-data`.
   - Attach `FactoryCentral` to `ai-workers` and `n8n` networks, update `FC_PORT=5081` (or point n8n `runnerUrl` to `http://factory-central:8080`) with the same `RUNNER_API_KEY`.
   - Unpause dispatch in Control Center.
5. **Rollback**:
   - Stop Factory Central container, restore `manager-data` and `runner-data` backups if needed, and restart `workers-manager-1` and `n8n-workers-phase1-runner-1` (existing source directories and volumes were never modified).
