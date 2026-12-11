# Existing System Audit — Hybrid AI Application Factory

## 1. Scope & Sources Audited

This audit covers the three existing components inspected read-only prior to building **Factory Central V2.0** (`D:\AI-Hybrid`):

1. **`D:\Workers` — Docker Worker Manager** (`.NET 10`, EF Core SQLite, Angular 22 SPA, port `5080`)
2. **`D:\N8n-Workers` — Runner + Product Architect + n8n Workflows** (`.NET 10`, `Microsoft.Data.Sqlite` / EF Core SQLite, Vanilla JS + Angular SPA, ports `5081` / `5082` / `5679`)
3. **`huynhngocsonuit2000github/application-factory-knowledge`** (`main`, public projection knowledge repository)

---

## 2. `D:\Workers` (Docker Worker Manager) Audit

### Solution & Project Structure
- `WorkerManager.slnx` containing:
  - `src/backend/WorkerManager.Core` (Domain entities: `Worker`, `WorkerTemplate`, `WorkerOperation`, `WorkerClaim`, `ActivityLog`, `Admin`, `Setting`, `WorkspaceModels`, `IWorkerProvider`, plus read-only `LegacyArchiveModels`).
  - `src/backend/WorkerManager.Api` (ASP.NET Core 10 Minimal APIs, `ManagerDbContext`, `EngineClient`, `WorkerLifecycleService`, `WorkerTemplateService`, `WorkerConnectionService`, `ManagedSshKeyService`, `WorkerReconciler`, `StatsCollector`, `WorkspaceService`, `AgyProvider`, `CodexProvider`, `ManagerHub` SignalR).
  - `src/worker/WorkerManager.Worker` (In-container supervisor running as UID `10001` `worker`, supervising non-root `sshd` on port `2222`, workspace `fs` commands, `self-check`).
  - `src/frontend` (Angular 22 + `@angular/cdk` + `@microsoft/signalr` + `@xterm/xterm`, Vitest unit tests).
  - `tests/backend/WorkerManager.Tests` & `tests/e2e` (Playwright specs).

### Key Capabilities & Mechanisms
- **Docker Management (`EngineClient.cs`)**: Direct HTTP-over-Unix-socket / named-pipe / TCP Docker Engine API (`v1.44` negotiated). Enforces `CapDrop=ALL`, `SecurityOpt=["no-new-privileges:true"]`, `Privileged=false`, explicit `NanoCPUs` and `Memory` limits, dedicated volumes `awm_ws_<id>` (`/workspace`) and `awm_auth_<id>` (`/home/worker`), bridge network `ai-workers`, and dynamic package image layering (`WorkerPackageCatalog`: `agy`, `codex`, `git`, `nodejs`, `dotnet`, `python`, `openssh`).
- **Templates (`WorkerTemplateService.cs`)**: Seed templates (`AGY Developer`, `Codex Developer`), CRUD + duplicate + soft archive. Editing a template increments `Version` without mutating running workers (workers store `ResolvedConfigSnapshotJson`).
- **Terminal & WebSockets (`TerminalEndpoints.cs`)**: Authenticated WebSocket PTY bridge using `docker exec` TTY as `worker` or `root` with `TERM=xterm-256color`, `HOME=/home/worker`, resize control frames, origin allowlist, and `ActiveTerminalTracker`.
- **Connectivity & SSH (`WorkerConnectionService.cs`, `ManagedSshKeyService.cs`)**: Generates Ed25519 keypairs protected via ASP.NET Core DataProtection (`keys/`), exports `1.0` sanitized connection metadata and `1.0-bundle` JSON with private key (`Cache-Control: no-store`), probes toolchains (`agy`, `codex`, `git`, `nodejs`, `dotnet`, `python`, `openssh`), tests SSH banner/auth rejection, and supports opt-in container recreation preserving volumes.
- **Auth & Security**: Local Admin cookie (`.AWM.Session`), CSRF (`X-XSRF-TOKEN`), DataProtection key ring in `/data/keys`, `SecretRedactor`, `PathSafetyValidator`. Policy gates: `Manager:AuthorizedProviders:AgyHeadless` and `Manager:AuthorizedProviders:CodexExec`.
- **Database (`/data/manager.db`)**: EF Core SQLite with 7 active tables (`Workers`, `WorkerTemplates`, `WorkerOperations`, `WorkerClaims`, `Activity`, `Admins`, `Settings`) and 18 non-destructively archived legacy tables.

---

## 3. `D:\N8n-Workers` (Runner, Architect & n8n) Audit

### Runner (`D:\N8n-Workers\runner`)
- Single-project ASP.NET Core 10 Minimal API (`Runner.csproj`) using `Microsoft.Data.Sqlite` (`/data/runner.sqlite`) + `SSH.NET` (`Renci.SshNet`) + local `git` CLI.
- **Auth**: Dual boundary — external API clients/n8n authenticate via `X-Runner-Api-Key` (SHA-256 constant-time comparison); loopback dashboard UI uses `/api/v1/dashboard/*` (loopback/gateway check + Origin check).
- **Secret Storage (`SecretVault.cs`)**: AES-GCM (HKDF-SHA256 derived keys) for GitHub PATs (`credentials`), legacy repo tokens (`repositories`), and imported worker SSH private keys (`workers`).
- **Worker Integration & Leases**: Imports Worker Manager `1.0` / `1.0-bundle` JSON, verifies host fingerprint (`SHA256:...`), maintains in-memory `ExecutionPool` leases + SQLite partial unique index `uq_task_executions_active_worker`.
- **Git & Delivery (`RepositoryGit.cs`, `GitHubClient.cs`)**: **Zero GitHub write credentials inside worker containers.** Runner fetches from GitHub on the host/runner side, creates Git bundles, uploads over SFTP to `/tmp/*.bundle`, checks out isolated task directories (`/workspace/repositories/<repo>--jira-<key>-<hash>`), runs agent inside `bwrap` (`bubblewrap`) sandbox (`--ro-bind` for reviews/architect, `--bind` for coding), runs build/test checks, downloads bundle back to Runner, pushes branch, and creates/updates PR via GitHub REST API.
- **Execution Queue & Lifecycles (`TaskStore.cs`, `ExecutionStore.cs`, `JobStore.cs`, `TaskExecutionService.cs`)**:
  - Supports `ImplementTicket`, `ReviewPR`, `FixReview`, `ResolveConflict`, plus V4 Architect jobs (`InitializeKnowledge`, `GeneratePlan`, `RevisePlan`, `UpdateKnowledge`).
  - Durable SQLite partial unique indexes prevent duplicate active executions per task, per PR, or per worker, plus `job_identity` idempotency and `runner_merge_reservations`.
  - Priority ordering with aging (`MAX(1, priority - age/1800s)`).
  - Restart recovery moves interrupted active jobs to `Recovery Required` and validates process/git/PR state (`CanRecover`) before manual retry or cancellation.
  - Dependency gate (`DependencyStore.cs`): evaluates `task_dependencies` and `jira_dependency_states` (`Eligible`, `Waiting for Dependency`, `Blocked - Circular Dependency`, `Blocked - Missing Prerequisite`, `Blocked - Failed Prerequisite`).
- **AI Telemetry (`WorkerAi.cs`, `AgentTelemetry.cs`, `AgentPolicy.cs`)**:
  - `WorkerAiProbe` probes `agy` (`agy --version`, `agy usage --json`, `agy -p /model --output-format json`, `agy -p /credits --output-format json`, `agy models`, `agy -p /effort`) and `codex` (`codex app-server` JSON-RPC `account/read`, `account/rateLimits/read`, `model/list`).
  - `AgentTelemetry` parses JSONL stdout for model, effort, `input_tokens`, `output_tokens`.
  - Auto-pauses worker on `Quota` / `Authentication` / `ProviderUnavailable` errors rather than silently failing over.
- **Live State Observed (`http://127.0.0.1:5081`)**:
  - 3 connected workers (`Worker-01`, `Worker-02`, `Worker-03`) on `ai-workers`.
  - 1 mapped repository (`hello-ai` -> Jira project `HWT`, `authenticated_read_write`, build & test commands configured).
  - 162 historical jobs (`141 Completed`, `16 Failed`, `5 Cancelled`).

### Product Architect (`D:\N8n-Workers\architect`)
- Separate .NET 10 + Angular app (`architect.sqlite`), containing `JiraClient.cs` (Jira Cloud REST v3 Basic auth / Atlassian Cloud ID, ADF description generation, `arch-ref-{hash}` label recovery, `Blocks` issue links), `PlanValidator.cs` (task DAG + cycle detection), and knowledge base management.
- **Important Boundary Change in V2.0**: Product planning / Knowledge management / Requirement approval UIs move out of Factory Central (handled via ChatGPT + GitHub + Jira). Only deterministic **Requirement Sync** (GitHub approved requirement polling -> validation -> Jira ticket & dependency creation) and Jira client capabilities are carried forward into Factory Central.

### Existing n8n Workflows (`D:\N8n-Workers\workflows`)
- `jira-ready-for-ai-to-pr.json`: Polls Jira for `status = "To Do" AND labels = "ready-for-ai"`, posts to `/api/v1/tasks/intake` then `/api/v1/jobs` (`ImplementTicket`).
- `jira-lifecycle-sync.json`: Polls/webhook-triggered from Runner (`Runner__JiraSyncWebhookUrl`), fetches `/api/v1/jira/pending-sync`, updates Jira labels/status/comments, acks `/api/v1/jira/{taskId}/mark-synced`.
- `jira-dependency-sync.json`: Fetches `/api/v1/tasks/dependencies`, queries Jira `issuelinks`, posts back to `/api/v1/tasks/dependencies/sync`.
- `github-pr-ai-review.json`: Searches Jira `AI Pull Request` + `ai-pr-created`/`ai-review-fixed`, submits `ReviewPR` to `/api/v1/jobs`.
- `github-pr-review-fix.json`: Searches Jira `AI Reviewed` + `need-fix`, submits `FixReview` to `/api/v1/jobs`.
- `github-pr-conflict-resolver.json`: Calls `/api/v1/deliveries/check-conflicts`, submits `ResolveConflict` to `/api/v1/jobs`.
- `github-pr-auto-merge.json`: Searches Jira `AI Reviewed` + `ready-for-merge`, calls `/api/v1/deliveries/merge`.
- `github-pr-merged-to-done.json`: Calls `/api/v1/deliveries/check-merged`, transitions Jira to `Done`, calls `/api/v1/deliveries/{taskId}/mark-merged`.

---

## 4. `application-factory-knowledge` Audit

- **Public Repo**: `https://github.com/huynhngocsonuit2000github/application-factory-knowledge` (`main`).
- **Existing Files**:
  - `AGENTS.md`, `PROJECTS.json` (`application-factory`, `entertainment` with `executionEnabled: false`, `sourceCommit`, `knowledgeRevision`).
  - `schemas/requirement.schema.json` (Draft-only V1.0 schema: `version: 1`, `status: "draft"`, `approval: null`, `additionalProperties: false`).
  - `scripts/validate-requirement.cjs` & `tests/contracts.cjs` (Enforces draft-only, known project/commit/revision, module membership, unique task IDs, DAG acyclicity).
  - `docs/knowledge.json` & `docs/index.html` (Public Atlas).
- **Compatibility Finding**: Existing `schemas/requirement.schema.json` and `scripts/validate-requirement.cjs` intentionally reject `status: "approved"` and non-null `approval`. Contract V2 must add `schemas/approved-requirement.schema.json`, `templates/requirement.approved.example.json`, `requirements/approved/{projectId}/{requirementId}/v0001.json` structure, and V2 validation without weakening V1 draft validation.

---

## 5. Overlapping Functionality, Technical Debt & Risks

| Area | Finding | Resolution in Factory Central |
|---|---|---|
| **Worker Identity & SSH Key Handoff** | Worker Manager generates/stores `ManagedSshPrivateKeyProtected` in `manager.db`; Runner previously required manual bundle JSON export/import into `runner.sqlite` and HTTP calls to `/api/v1/workers/{id}/auth` using a cookie file or `ManagerAgyKey`. | **Unified**: Both live in one Modular Monolith (`FactoryCentralDbContext`). Direct in-process worker registration into Worker Pool reuses `ManagedSshKeyService` / `Worker` records directly, while preserving `1.0` / `1.0-bundle` export/import APIs for backward compatibility. |
| **Dual Auth Schemes** | Manager used Admin Cookie + Antiforgery (`/api/v1/session/*`); Runner used `X-Runner-Api-Key` + loopback `/api/v1/dashboard/*`. | **Preserved & Unified**: Browser UI uses Cookie + CSRF (`AdminOnly`); external n8n integrations continue using `X-Runner-Api-Key` on all existing Runner routes; loopback `/api/v1/dashboard/*` preserved for compatibility if needed. |
| **Raw `SqliteConnection` vs EF Core** | `D:\Workers` uses EF Core Migrations; `D:\N8n-Workers\runner` uses raw `Microsoft.Data.Sqlite` SQL with partial unique indexes and atomic transactions. | **Modular Monolith**: Use EF Core `FactoryCentralDbContext` with migrations for unified schema, plus explicit raw SQL/transactional helpers where SQLite `BEGIN IMMEDIATE` + partial unique index atomic claiming is critical for lease safety. |
| **Cross-App Polling** | Runner previously polled Manager over HTTP and fired webhooks to Architect. | **In-Process Events + SignalR**: Real-time SignalR updates for UI, direct service calls between Worker Management, AI Accounts, Scheduler, and Execution Engine. Webhook to external n8n (`JiraSyncWebhookUrl`) preserved. |
| **Public GitHub Trust** | ChatGPT GitHub Connector or direct commits to public `application-factory-knowledge` cannot by themselves prove human identity cryptographically unless commit/tag signature or GitHub App/verified actor provenance is configured. | **Fail-Closed Policy**: Enforce allowlisted repo/branch, authorized GitHub pusher/committer login (via GitHub API commit/actor verification + optional GPG/SSH signature verification), canonical SHA-256 payload hash check, and strict `Fail-Closed` rejection when provenance cannot be verified. |
