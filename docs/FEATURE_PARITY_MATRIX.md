# Feature Parity Matrix — Factory Central V2.0

## Legend
- **Preserved**: Migrated with full functional & contract compatibility.
- **Enhanced**: Migrated and upgraded per V2.0 requirements.
- **New**: Newly implemented in Factory Central V2.0.
- **Retired (Scope Exclusion)**: Intentionally omitted as UI pages per V2.0 boundaries (external systems own these).

---

| Capability | Source System | Factory Central Target | Status | Notes |
|---|---|---|---|---|
| **Worker Templates CRUD, Clone, Archive, Seed** | `D:\Workers` | Workers -> Worker Templates | Enhanced | Version increments on edit; running workers keep immutable config snapshot |
| **Worker Provisioning Preview & Async Provisioning** | `D:\Workers` | Workers -> Worker Instances | Preserved | `Idempotency-Key`, dynamic package Dockerfile layering, volume creation |
| **Worker Start / Stop / Restart / Recreate / Delete** | `D:\Workers` | Workers -> Worker Instances | Preserved | Preserves `awm_ws_<id>` and `awm_auth_<id>` volumes; confirmId validation |
| **Live WebSocket Terminal (`xterm.js` PTY)** | `D:\Workers` | Workers -> Worker Details -> Terminal | Preserved | `user=worker|root`, resize frames, origin validation |
| **Container Logs & Resource Metrics** | `D:\Workers` | Workers -> Worker Details | Enhanced | Docker stats + container stdout/stderr log viewer |
| **Workspace File Explorer / Preview / Upload / Download** | `D:\Workers` | Workers -> Worker Details -> Workspace | Preserved | Uses `worker fs` commands with `PathSafetyValidator` |
| **Environment & Toolchain Probe** | `D:\Workers` | Workers -> Environment & Tools | Preserved | Live probe as UID `10001` (`agy`, `codex`, `git`, `nodejs`, `dotnet`, `python`, `openssh`) |
| **SSH Connectivity, Key Rotation, Connection Export/Bundle** | `D:\Workers` | Workers -> Worker Details / API | Preserved | Keeps `/api/v1/workers/{id}/connection/export` & `bundle` |
| **Provider Policy & Auth Probe (`agy`, `codex`)** | `D:\Workers` + `Runner` | Workers -> AI Accounts | Enhanced | First-class `AiAccount` entity + Worker association + safe metadata |
| **AI Usage & Quota Telemetry (`agy` / `codex` adapters)** | `D:\N8n-Workers` (`WorkerAi.cs`) | Workers -> Usage & Quota | Enhanced | Distinguishes ProviderReported vs LocallyMeasured vs Estimated vs Unknown; cooldown & recovery |
| **GitHub Credentials Vault (AES-GCM)** | `D:\N8n-Workers` (`CredentialStore`) | Settings -> Credentials | Preserved | Never returns plaintext tokens; tests PAT via GitHub API |
| **Projects / Repositories Mapping & Verify** | `D:\N8n-Workers` (`RepositoryStore`) | Control Center -> Projects | Enhanced | Adds project-level concurrency limit, preferred provider/model, enable/disable execution, workspace strategy |
| **Worker Pool Registration, Pause/Resume, Drain** | `D:\N8n-Workers` (`WorkerStore`) | Control Center -> Worker Pool | Enhanced | Direct registration of managed workers + external SSH import; multi-project assignment, priority, drain mode |
| **Jira Task Intake (`POST /api/v1/tasks/intake`)** | `D:\N8n-Workers` (`TaskStore`) | Execution Engine / n8n API | Preserved | Exact schema, status codes (`201`/`200`/`400`/`401`/`503`), `X-Correlation-ID` |
| **Execution Queue & Priority Aging** | `D:\N8n-Workers` (`JobStore`) | Control Center -> Execution Queue | Enhanced | Adds delayed execution (`ScheduledForUtc`), queue position, dispatch blocker diagnostics |
| **Smart Scheduler** | `D:\N8n-Workers` (`TaskExecutionService`) | Control Center -> Scheduler | Enhanced | Pool membership, project assignment, health, auth, lease, model, quota/cooldown, account concurrency, worker priority, project concurrency, starvation prevention |
| **Execution Lifecycle (`ImplementTicket`, `ReviewPR`, `FixReview`, `ResolveConflict`)** | `D:\N8n-Workers` (`TaskExecutionService`) | Control Center -> Executions | Preserved | Isolated `bwrap` execution, Git bundle transfer, build/test gates, PR creation, AI review, restart recovery |
| **n8n Jira Lifecycle Sync & Dependency Sync APIs** | `D:\N8n-Workers` | Compatibility API Layer | Preserved | `/api/v1/jira/*`, `/api/v1/tasks/dependencies/*`, `/api/v1/deliveries/*`, `/api/v1/reviews/*`, `/api/v1/conflicts/*`, `/api/v1/jobs/*`, `/api/v1/executions/*` |
| **GitHub Approved Requirement Contract V2** | New | `contracts/` + Repo Patch | New | `approved-requirement.schema.json`, canonical JSON + SHA-256 hashing, backward compatible with V1 drafts |
| **Requirement Handler Background Engine** | New | Requirement Sync Workspace | New | GitHub polling, provenance verification, DAG/hash/version checks, durable state machine |
| **Jira Ticket & Dependency Provisioning + Reconciliation** | `D:\N8n-Workers\architect` (`JiraClient`) | Requirement Sync -> Jira Provisioner | Enhanced | Epics, tasks, parent-child, `Blocks` links, `fc-ref-{hash}` reconciliation, non-executable review gate |
| **UI Workspaces (5-workspace Developer Control Center)** | Both SPAs | `FactoryCentral.Web` | New | Overview, Workers, Control Center, Requirement Sync, Settings (Linear/GitHub/Vercel aesthetic, light/dark) |
| **Jira Task Mgmt / Planning / Knowledge / PR Mgmt / Chatbot UIs** | `D:\N8n-Workers\architect` | N/A | Retired | Explicitly excluded per V2.0 boundaries |
