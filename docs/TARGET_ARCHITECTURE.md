# Target Architecture — Factory Central V2.0

## 1. Architectural Style: Modular Monolith

Factory Central consolidates **Docker Worker Manager** (`D:\Workers`) and **Runner + Jira Provisioning** (`D:\N8n-Workers`) into a single ASP.NET Core 10 application backed by a unified SQLite database (`/data/factory-central.db`), a unified Angular 22 + Tailwind CSS + Angular CDK frontend (`FactoryCentral.Web`), SignalR real-time hub (`/hubs/v1/events`), and in-process `BackgroundService` workers.

Worker containers remain isolated Docker containers (`local/awm-worker:v1` / `local/runner-worker-bwrap:1`) running as UID `10001` (`worker`) on the `ai-workers` bridge network.

```text
  +---------------------+       Cookie + CSRF / SignalR       +----------------------------------------+
  |  Operator Browser   | <=================================> |           FactoryCentral.Api           |
  |  (Angular 22 SPA)   |       WS PTY .../terminal           |  - Auth: Admin Cookie + X-Runner-Api-Key
  +---------------------+                                     |  - SignalR: /hubs/v1/events            |
                                                              |  - Compatibility: /api/v1/* (Runner/AWM)
  +---------------------+       X-Runner-Api-Key              |                                        |
  |    Existing n8n     | <=================================> |  +----------------------------------+  |
  |     Workflows       |       Jira Sync Webhooks            |  |   FactoryCentral.Application     |  |
  +---------------------+                                     |  |   (Module Services & Scheduler)  |  |
                                                              |  +----------------------------------+  |
  +---------------------+       REST v3 (GitHub / Jira)       |  |   FactoryCentral.Infrastructure  |  |
  | GitHub & Jira Cloud | <=================================> |  |   (EF Core SQLite, Docker, SSH,  |  |
  +---------------------+                                     |  |    Git, GitHub, Jira, Crypto)    |  |
                                                              |  +----------------------------------+  |
                                                              +-------------------+--------------------+
                                                                                  | Docker Engine API & SSH/SFTP
                                                                                  v
                                                              +----------------------------------------+
                                                              |       Isolated Worker Containers       |
                                                              |  UID 10001 · bwrap · /workspace · sshd |
                                                              +----------------------------------------+
```

---

## 2. Solution Layout

```text
D:\AI-Hybrid\
  FactoryCentral.slnx
  src\
    FactoryCentral.Domain\          # Entities, Value Objects, Enums, State Machines, Canonical Hashing
    FactoryCentral.Application\     # Module Interfaces, Use Cases, Smart Scheduler, Requirement Handler, Validators
    FactoryCentral.Infrastructure\  # EF Core SQLite DbContext & Migrations, Docker EngineClient, SSH/SFTP, Git, GitHub, Jira, Crypto
    FactoryCentral.Api\             # Program.cs, Endpoints (AWM + Runner Compat + V2 Control Center + Requirement Sync), SignalR Hub
    FactoryCentral.Web\             # Angular 22 SPA (5 Workspaces, Light/Dark Theme, xterm.js, SignalR)
  tests\
    FactoryCentral.UnitTests\
    FactoryCentral.IntegrationTests\
    FactoryCentral.EndToEndTests\
  contracts\                        # Approved Requirement Contract V2 schemas, examples, validator & repo patch
  scripts\                          # Startup, backup/restore, migration CLI, host metrics
  deploy\                           # Production/dev compose overlays & docs
  docs\                             # Architecture, parity, migration, compatibility, Jira & publishing guides
```

---

## 3. Clear Module Boundaries

| Module | Ownership |
|---|---|
| **Worker Management** | Container provisioning, start/stop/restart/recreate/delete, Docker reconciliation, logs, metrics, terminal PTY, workspace file browser, connectivity & SSH key management. |
| **Worker Templates** | Reusable immutable-snapshot templates (`AGY Developer`, `Codex Developer`, custom), validation, cloning, archiving. |
| **AI Accounts** | Provider accounts (`agy`, `codex`), model catalogs, worker associations, auth probe status, per-account concurrency limits. |
| **Usage and Quota** | Provider telemetry adapters (`AgyQuotaAdapter`, `CodexQuotaAdapter`), local execution token/request ledger, data-source attribution (`ProviderReported`, `LocallyMeasured`, `Estimated`, `Unknown`), cooldown & recovery. |
| **Project Configuration** | GitHub repo binding, Jira project key mapping, default branch, workspace strategy, build/test commands, max concurrency, preferred provider/model, enable/disable execution. |
| **Worker Pool** | Infrastructure pool entries (auto-registered from managed workers or imported via SSH bundle), multi-project assignments, priority, supported models, pause/resume/drain state. |
| **Execution Queue** | Durable SQLite queue, priority + aging, delayed execution (`ScheduledForUtc`), dependency blocking, duplicate prevention (`job_identity` + partial unique indexes), pause/resume dispatch. |
| **Execution Engine** | Isolated `bwrap` coding, verification, Git bundle delivery, PR creation, PR review, review fix, conflict resolution, safe restart recovery (`Recovery Required` + `CanRecover`). |
| **Scheduling (Smart Scheduler)** | Deterministic evaluation of pool membership, project assignment, Docker health, SSH health, AI auth, exclusive lease, model compatibility, provider policy, quota/cooldown, account concurrency, worker priority, project concurrency, and starvation prevention with structured dispatch diagnostics. |
| **GitHub Integration** | Credential vault (`SecretVault` AES-GCM), repo verification, branch/PR APIs, merge & conflict checks, approved requirement file/commit/provenance fetching. |
| **Jira Integration** | Jira REST v3 client (field/issueType/transition discovery, ADF formatting, `Blocks` links, `fc-ref-{hash}` correlation recovery, non-executable review gate). |
| **Requirement Synchronization** | `RequirementSyncService` (`BackgroundService`), GitHub polling, provenance verification, canonical JSON + SHA-256 validation, DAG validation, durable state machine (`Discovered` -> `Completed`), Jira reconciliation. |
| **System Configuration & Observability** | Settings store, server-side DataProtection + AES-GCM secret vault, redacted system audit/activity logs, SignalR live events, `/health/live`, `/health/ready`. |

---

## 4. Security & Authentication Boundaries

1. **Operator UI & Management APIs**: Local Admin Cookie (`.FC.Session`, `SameSite=Strict`, `HttpOnly`) + Antiforgery (`X-XSRF-TOKEN`) + `AdminOnly` policy.
2. **External Automation (n8n / CI)**: `X-Runner-Api-Key` header verified with constant-time SHA-256 comparison (`ApiKeyOrAdmin` policy on compatibility endpoints).
3. **Secret Isolation**:
   - GitHub PATs, Jira API Tokens, and SSH Private Keys encrypted at rest via `SecretVault` (HKDF + AES-256-GCM) and ASP.NET Core DataProtection (`keys/`).
   - Zero secrets ever returned in API DTOs, SignalR events, logs, or public GitHub commits.
   - Worker containers never receive GitHub write tokens or Jira tokens.
4. **Public Requirement Repo Trust (Fail-Closed)**:
   - Only allowlisted `owner/repo` and `branch` (`main`) are polled.
   - Commits modifying `requirements/approved/**` must pass configured provenance policy (verified authorized GitHub pusher/author identity + optional commit signature verification) and exact SHA-256 canonical payload hash before Jira creation.
