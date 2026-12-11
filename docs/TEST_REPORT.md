# Test & Verification Report — Factory Central V2.0

## Observed Automated Test & Build Results

| Suite / Command | Scope | Result | Timing |
|---|---|---|---|
| `dotnet test D:\AI-Hybrid\FactoryCentral.slnx --verbosity minimal` (`FactoryCentral.UnitTests`) | Contract V2 canonical SHA-256 hashing, draft/null-approval rejection, tampering, dependency cycles, fail-closed provenance, immutability, SmartScheduler project scoping, exclusive lease, cooldowns, terminal guard | **7 Passed, 0 Failed, 0 Skipped** | ~1s |
| `dotnet test D:\AI-Hybrid\FactoryCentral.slnx --verbosity minimal` (`FactoryCentral.IntegrationTests`) | Runner `X-Runner-Api-Key` compat, task intake/duplicate, dependency sync, cancel/retry, restart recovery (`Recovery Required`), Admin session/CSRF, V2 AI Accounts & Quota, Mock Jira provisioning + manual review gate, lost HTTP response JQL reconciliation, invalid Jira mapping halt, V1 DB dry-run & live migration | **6 Passed, 0 Failed, 0 Skipped** | ~1m 3s |
| `npm test --prefix D:\AI-Hybrid\src\FactoryCentral.Web` | Workspace navigation boundaries & route exclusions | **2 Passed, 0 Failed** | 1.03s |
| `npm run build --prefix D:\AI-Hybrid\src\FactoryCentral.Web` | Angular 22 production bundle (`ng build`) | **Succeeded (0 warnings, 0 errors)** | 5.03s |
| `node D:\AI-Hybrid\contracts\contracts-v2.test.cjs` | Contract V2 schema & semantic validator + 14 mutation rejection cases | **PASS** | <1s |

## Browser UI Verification (Chrome DevTools MCP against `http://127.0.0.1:5095`)

- Verified Admin login, CSRF token issuance, and live SignalR WebSocket connection (`/hubs/factory` reporting `LIVE`).
- Tested Light & Dark themes, primary workspace rail, contextual sidebars across Overview, Workers, Control Center, Requirement Sync, and Settings, and confirmed **0 console errors**.
- Screenshots stored under `docs/screenshots/`:
  - `01-overview-dashboard-dark.png`
  - `02-system-health-light.png`
  - `03-workers-ai-accounts.png`
  - `04-control-center-queue.png`
  - `05-requirement-sync-overview.png`
  - `06-settings-general.png`

## Scope Notes & Mocked External Systems

- **Mock-tested external integrations**: Jira Cloud REST v3 (`/rest/api/3/*`), GitHub commit provenance inputs, and live V1 database migration were verified against isolated temporary SQLite databases and an in-memory mock `HttpMessageHandler` (`MockJiraHandler`). Live Jira mutations and remote pushes to GitHub `main` were intentionally kept disabled.
- **Unmodified existing systems**: `D:\Workers`, `D:\N8n-Workers`, live Docker containers, and DataProtection keys were left untouched.
