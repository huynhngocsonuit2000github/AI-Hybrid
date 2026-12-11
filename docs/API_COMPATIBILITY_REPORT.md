# API Compatibility Report — Factory Central V2.0

Factory Central preserves backward compatibility with existing **n8n Runner workflows** and **Docker Worker Manager** clients while exposing new V2 endpoints for Control Center, AI Accounts/Quota, and Requirement Synchronization.

## Authentication Compatibility

| Mechanism | Header / Cookie | Policy | Covered Routes |
|---|---|---|---|
| **Runner API Key** | `X-Runner-Api-Key` (`Factory:ApiKey` / `Runner:ApiKey`) | `AdminOrRunnerKey` | `/api/v1/tasks/*`, `/api/v1/jobs/*`, `/api/v1/executions/*`, `/api/v1/deliveries/*`, `/api/v1/reviews/*`, `/api/v1/conflicts/*`, `/api/v1/jira/*`, `/api/v1/repositories/*`, `/api/v1/credentials/*`, `/api/v1/pool/workers`, `/api/v1/workers/{id}/ai*`, `/api/v1/workers/{id}/pause\|resume`, `/api/v1/change-summaries/*` |
| **Admin Session Cookie + CSRF** | `.FC.Session` cookie + `X-XSRF-TOKEN` header | `AdminOnly` | `/api/v1/workers/*` (container lifecycle, PTY WebSocket terminal, workspace, templates), `/api/v2/*`, `/hubs/factory` |

## Preserved n8n Workflow Endpoints

- **Jira Intake & Dependencies**: `POST /api/v1/tasks/intake`, `GET /api/v1/tasks`, `GET /api/v1/tasks/{id}`, `POST /api/v1/tasks/dependencies/sync`, `GET /api/v1/tasks/dependencies`, `GET /api/v1/tasks/{issueKey}/dependencies/evaluate`
- **Execution Queue & Jobs**: `GET /api/v1/jobs`, `GET /api/v1/jobs/{executionId}`, `GET /api/v1/executions/{executionId}`, `POST /api/v1/jobs/execute`, `POST /api/v1/tasks/{id}/execute`, `POST /api/v1/jobs/{executionId}/cancel`, `POST /api/v1/jobs/{executionId}/retry`, `PATCH /api/v1/jobs/{executionId}/priority`
- **Delivery, Review, Conflict & Merge Gate**: `GET /api/v1/deliveries/pending-merge`, `GET /api/v1/deliveries/{taskIdOrIssueKey}`, `POST /api/v1/deliveries/{taskId}/merged`, `POST /api/v1/deliveries/{taskId}/closed`, `GET /api/v1/deliveries/{taskId}/merge-check`, `GET /api/v1/reviews`, `POST /api/v1/reviews/submit`, `POST /api/v1/reviews/{reviewId}/fix`, `GET /api/v1/conflicts`, `POST /api/v1/conflicts/{taskId}/resolve`
- **Jira Lifecycle Sync Polling**: `GET /api/v1/jira/pending-sync`, `POST /api/v1/jira/claim-synced`, `POST /api/v1/jira/execution-synced`, `POST /api/v1/jira/lifecycle/{taskId}/synced`, `POST /api/v1/jira/reviews/{id}/synced`, `POST /api/v1/jira/conflicts/{taskId}/synced`
- **Repositories & Credentials**: `/api/v1/repositories*`, `/api/v1/credentials*`, `/api/v1/change-summaries/{executionId}`

## Docker Worker Manager Compatibility

- Preserves `/api/v1/workers*`, `/api/v1/templates*`, `/api/v1/workers/{id}/environment`, `/api/v1/workers/{id}/connection*`, `/api/v1/workers/{id}/terminal/ws` (WebSocket PTY), `/api/v1/workers/{id}/workspace*`, `/api/v1/workers/{id}/auth`, `/api/v1/metrics/host`.
- Worker binary path inside containers remains `/opt/awm/worker` (`local/awm-worker:v1`), allowing existing worker containers and persistent workspace/auth volumes to operate without recreation.
- Managed worker pool registration uses explicit `POST /api/v2/pool/register-managed/{workerId}` to bind container SSH metadata into `WorkerPoolEntries`.
