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
