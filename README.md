# Factory Central V2.0

Centralized AI Infrastructure, Execution Control Center, and Requirement Synchronization platform for the Hybrid AI Application Factory ecosystem.

## Architecture Overview

Factory Central consolidates **Docker Worker Manager** (`D:\Workers`) and **Runner & Orchestration** (`D:\N8n-Workers`) into a single ASP.NET Core 10 + EF Core SQLite Modular Monolith with an Angular 22 + Tailwind CSS Control Center UI:

- **Backend**: `src/FactoryCentral.{Domain,Application,Infrastructure,Api,Worker}`
- **Frontend**: `src/FactoryCentral.Web` (served from `src/FactoryCentral.Api/wwwroot` in production)
- **Contracts**: `contracts/` (Approved Requirement Contract V2 + reviewable knowledge-repo patch)
- **Tests**: `tests/FactoryCentral.{UnitTests,IntegrationTests}` + Vitest specs
- **Docs**: `docs/` (`EXISTING_SYSTEM_AUDIT.md`, `FEATURE_PARITY_MATRIX.md`, `TARGET_ARCHITECTURE.md`, `MIGRATION_PLAN.md`, `API_COMPATIBILITY_REPORT.md`, `DATABASE.md`, `JIRA_CONFIGURATION_GUIDE.md`, `REQUIREMENT_PUBLISHING_PROTOCOL.md`, `AI_FACTORY_ASSISTANT_GUIDE.md`)

## Quick Start (Local Development)

1. Copy `.env.example` to `.env` and populate secrets (`FC_API_KEY`, encryption keys, optional Jira settings).
2. Build frontend bundle:
   ```powershell
   npm install --prefix src\FactoryCentral.Web
   npm run build --prefix src\FactoryCentral.Web
   Copy-Item -Recurse -Force src\FactoryCentral.Web\dist\factory-central\browser\* src\FactoryCentral.Api\wwwroot\
   ```
3. Run Factory Central locally on non-conflicting port `5090`:
   ```powershell
   .\scripts\start.ps1 -LocalDev -Port 5090
   ```
4. Initialize admin account via `http://127.0.0.1:5090` setup screen or CLI:
   ```powershell
   dotnet run --project src\FactoryCentral.Api -- admin setup --username admin
   ```

## Docker Deployment

```powershell
.\scripts\start.ps1
```

See [docs/DATABASE.md](docs/DATABASE.md) for safe V1 database migration, DataProtection key transfer, backup/restore scripts, and rollback procedures.

## Design Artifact Upload Bridge

In **Requirement Sync → Design Artifacts**, upload the original staging ZIP once, with the project/design IDs and ZIP/manifest SHA-256 from the assistant checkpoint. Authorize public-safe candidate publication only. The queued job survives restarts, uses the existing Knowledge repository configuration (numeric repository ID, credential and authorized publisher/actor allowlists), validates all bytes with the official design validator, creates/reconciles a design-only PR, checks exact-head/current-base official CI, then squash merges and reads back the full package at the merged commit and main. Download the receipt when Published; the assistant must independently verify the remote evidence before freezing the requirement. No approval, Jira, worker or deployment activation occurs here.

Only the exact repository-relative ZIP members `knowledge/design-artifacts/<projectId>/<designId>/manifest.json`, its listed `images/*.png`, and the bound `knowledge/design-targets/<id>/spec.json` + reference HTML/PNG are accepted. No project source, extra files, secrets, scripts to run, or private artifacts. Max ZIP 80 MiB, 100 PNGs / 64 MiB of image bytes. Existing identical target files can be reused; existing design bundles cannot be overwritten. Use a new design ID for materially different bytes. Never submit a private or unreviewed design to public GitHub.

Runtime: Python 3 and Node.js on PATH (installed in the API Docker image); the Knowledge GitHub PAT in the encrypted existing credential needs Contents/Pull requests write and Actions read. Do not put credentials in ZIP, chat, or command-line arguments. Ensure only locally authorized administrators can reach Central. A Pending job polls automatically for bounded attempts; Blocked jobs preserve package, PR and checkpoint; retry the same job after correcting the blocker. No force push, bypass, or direct main write. GitHub may require fresh PR CI if main advances. For repository-level race prevention enable strict up-to-date branch protection and required CI; the bridge checks base/head immediately before merge and checks actual squash parent again after merge, failing closed if evidence is stale. The separate design candidate merge never attests user requirement approval.

Developer verification: `python3 tests/design-bridge/test_bridge.py`, `dotnet test FactoryCentral.slnx`, Angular tests/build. The vendored `DesignBridge/design-artifacts.cjs` and `visual-qa.cjs` are identical to the reviewed Knowledge source commit `ad3589ccf5e3e1fce7d99b4274babda4165f371d` (Git blobs `1075f694c8a1494333f1886cd92125da2a5332a4` and `f424911600e9ad49243d302336b645f1649ffdb9`). Update them only from reviewed Knowledge contract changes; verify hashes and rerun regression tests. The mock REST tests are not proof of authorized live GitHub publishing or deployed Central operation.
