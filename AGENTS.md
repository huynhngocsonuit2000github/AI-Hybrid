# AGENTS.md — Factory Central V2.0 Workspace Guide

## Repository Structure
- `src/FactoryCentral.Domain` — Pure entities, canonical JSON SHA-256 hasher, provider interfaces.
- `src/FactoryCentral.Application` — DTOs, input validators (`RepositoryValidation`, `CredentialValidation`, `WorkerInputValidation`), realtime abstraction.
- `src/FactoryCentral.Infrastructure` — EF Core SQLite `FactoryCentralDbContext`, Docker `EngineClient`, SSH client, `WorkerLifecycleService`, `WorkerTemplateService`, `ControlCenterStore`, `SmartScheduler`, `ExecutionOrchestratorService`, `AiAccountService`, `ApprovedRequirementValidator`, `JiraProvisionerService`, `RequirementSyncService`, `V1DatabaseMigrator`.
- `src/FactoryCentral.Api` — Minimal API endpoints (`/api/v1/*` backward-compatible + `/api/v2/*`), SignalR `FactoryHub`, cookie+CSRF and `X-Runner-Api-Key` dual authentication, embedded SPA `wwwroot`.
- `src/FactoryCentral.Worker` — In-container worker supervisor (`/opt/awm/worker`).
- `src/FactoryCentral.Web` — Angular 22 + Tailwind CSS + Angular CDK + xterm.js + SignalR SPA across 5 workspaces (`Overview`, `Workers`, `Control Center`, `Requirement Sync`, `Settings`).
- `contracts/` — Contract V2 JSON Schema, validator, tests, and reviewable knowledge-repo patch (`application-factory-knowledge-v2.patch`).

## Critical Rules
- Treat `D:\Workers` and `D:\N8n-Workers` as strictly read-only. Never modify or stop existing production containers/volumes without authorization.
- Never copy plaintext secrets, tokens, or passwords into git.
- Never bypass `ApprovedRequirementValidator` fail-closed provenance checks or auto-transition Jira tickets past the manual review gate.
- Preserve backward compatibility with existing n8n `/api/v1/*` webhook routes and `X-Runner-Api-Key`.

## Verification Commands
```powershell
dotnet test D:\AI-Hybrid\FactoryCentral.slnx
npm test --prefix D:\AI-Hybrid\src\FactoryCentral.Web
npm run build --prefix D:\AI-Hybrid\src\FactoryCentral.Web
node D:\AI-Hybrid\contracts\contracts-v2.test.cjs
```
