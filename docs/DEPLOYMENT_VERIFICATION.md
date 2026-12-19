# AI Deployment Manager verification

Verification ran on 13 December 2026 using a separate Factory Central Runner, an isolated Docker application and an authorized public GitHub Pages fixture.

## Live deployments

| Target | URL | Verified result |
| --- | --- | --- |
| Local Docker Compose | [Local verification app](http://127.0.0.1:62588/) | Frontend and backend healthy. The application and `/health` responded. The SQLite counter remained at `1` after stop, start, restart, redeploy and rollback. |
| GitHub Pages | [Public verification site](https://huynhngocsonuit2000github.github.io/factory-central-pages-verification-5cca202d/) | Verified the public HTML, served commit marker, CSS, JavaScript and smoke test. Chrome also confirmed that the stylesheet applied and the JavaScript updated the page. |

The Docker fixture used real Docker builds, containers, networking and a named SQLite volume. A simulated GitHub source supplied its pinned repository snapshots. Runner used the normal deployment API and database queue.

### GitHub Pages evidence

| Event | GitHub link | Verified commit |
| --- | --- | --- |
| First deployable source merged | [Source PR 1](https://github.com/huynhngocsonuit2000github/factory-central-pages-verification-5cca202d/pull/1) | `3beb01832aae9b5fa0623dd1ac6f5c5b058f2199` |
| AGY-generated deployment configuration reviewed and merged | [Configuration PR 2](https://github.com/huynhngocsonuit2000github/factory-central-pages-verification-5cca202d/pull/2) | [`92db616`](https://github.com/huynhngocsonuit2000github/factory-central-pages-verification-5cca202d/commit/92db616a044cf7d9ced92465157b5c20ce194e12) |
| Initial public deployment verified | [Actions run 49091970735](https://github.com/huynhngocsonuit2000github/factory-central-pages-verification-5cca202d/actions/runs/49091970735) | `92db616a044cf7d9ced92465157b5c20ce194e12` |
| Automatic deployment reused the reviewed workflow | [Source PR 3](https://github.com/huynhngocsonuit2000github/factory-central-pages-verification-5cca202d/pull/3) · [Actions run 49092175599](https://github.com/huynhngocsonuit2000github/factory-central-pages-verification-5cca202d/actions/runs/49092175599) | [`c0f4cbb`](https://github.com/huynhngocsonuit2000github/factory-central-pages-verification-5cca202d/commit/c0f4cbb87039729949b5068570e70b701ab4e90a) |
| Rollback restored the first verified public version | [Actions run 49092250139](https://github.com/huynhngocsonuit2000github/factory-central-pages-verification-5cca202d/actions/runs/49092250139) | `92db616a044cf7d9ced92465157b5c20ce194e12` |

The first live attempt found three issues. The PR list sometimes omitted the merge SHA, AGY returned its review in a fenced JSON block, and the newly created Pages environment initially accepted branches only. The implementation now confirms omitted merge SHAs using PR details, parses fenced reviews, and authorizes the managed tag pattern when Runner initializes the site. The configured PAT lacked permission to write the workflow, so the GitHub connector staged the exact generated files on the prepared branch. Runner validated the branch contents, obtained the AGY review, merged the PR and performed verification. [First Actions run](https://github.com/huynhngocsonuit2000github/factory-central-pages-verification-5cca202d/actions/runs/49091665358).

### Deployment logs

Docker Compose reported both services healthy after rollback. An intentional port conflict in a second Compose project left the verified application available.

```text
Container fcapp-7a70dd4056f14ea3a11f51ab0fc840c4-backend-1 Healthy
Container fcapp-7a70dd4056f14ea3a11f51ab0fc840c4-frontend-1 Healthy
Bind for 127.0.0.1:62588 failed: port is already allocated
```

Pages verification recorded the workflow run, public response, source marker and loaded assets.

```text
Verified successful run 49092250139 for 92db616a044cf7d9ced92465157b5c20ce194e12.
Application endpoint  HTTP success with a response body.
Static asset  /factory-central-pages-verification-5cca202d/app.css
Static asset  /factory-central-pages-verification-5cca202d/app.js
Smoke test  /
```

The local verification artifacts are in `.local-data/deployment-verification/docker-final-results.json`, `pages-results.json`, `pages-continuous-results.json` and `pages-readiness-results.json`.

## Checks

| Scenario | Result | Evidence |
| --- | --- | --- |
| Compose deploy, health, start, stop, restart, redeploy and rollback | PASS | Real Docker services and verified HTTP responses. |
| Compose port conflict and database preservation | PASS | Docker reported that the occupied port was allocated. The counter survived subsequent operations and rollback. |
| Build failure and bounded recovery | PASS | An actual Docker build failed. The queue delivered its logs to a simulated DevOps agent and stopped when the agent returned no configuration fix. |
| Pages analysis, reviewed configuration, deployment and public verification | PASS | Live AGY analysis and review, merged configuration PR, and verified public application after the configuration prerequisite was resolved. |
| Automatic deployment after merge, workflow reuse and Pages rollback | PASS | Live source merge queued the next version automatically. The rollback restored the previous public content. |
| Incompatible project and empty implementation readiness | PASS | Live read-only source checks rejected `hello-ai` for Pages and skipped the README-only `toeic-vocabulary` branch. |
| Duplicate events, cancellation, restart recovery and secret storage | PASS | Automated integration tests. |
| Atlas record publication, commit ancestry and URL withholding | PASS | Integration test with simulated GitHub responses and a verified publication read-back. |
| Angular production build, navigation and Contract V2 regression | PASS | Angular test and build commands plus the existing contract test. |
| Factory Central Docker image and bundled Docker tools | PASS | Multi-stage image build with Docker CLI, Compose and Buildx. The container reached the host-published fixture through `host.docker.internal`. |
| Fully autonomous preparation using a Workflows-enabled PAT | NOT TESTED | The live test used the connector for the exact workflow commit, then continued through Runner. |
| Full-stack first deployment from a real onboarding and GitHub merge | NOT TESTED | The live Docker fixture began with reviewed Compose files. |
| Live Atlas publication to the central repository | NOT TESTED | Fixture deployments kept Atlas publication disabled. |

The full Release run passed 60 unit tests and 17 integration tests with Docker verification enabled. The Atlas publication integration test passed in a separate run. Angular navigation tests passed and the production bundle built successfully. The EF model check reported no pending changes.

## Screenshots

- [Deployments overview](screenshots/07-deployments-overview.png)
- [Docker verification evidence](screenshots/08-deployments-verification.png)
- [Deployment setup](screenshots/09-deployments-setup.png)
- [GitHub Pages verification](screenshots/10-deployments-pages.png)

## Workspace changes

| Area | Files |
| --- | --- |
| Queue, policy, verification, deployment engines and Atlas publication | `src/FactoryCentral.Infrastructure/Deployment/` |
| Deployment entities and SQLite migration | `src/FactoryCentral.Domain/Deployment/`, `FactoryCentralDbContext.cs`, `AiDeploymentManager` migration and model snapshot |
| Existing integrations | `GitHubClientService.Deployments.cs`, `SmartScheduler.cs`, `ProjectOnboardingService.cs` |
| API and SPA | `DeploymentEndpoints.cs`, `Program.cs`, Angular Deployments workspace, navigation, API and realtime client, onboarding form and embedded SPA assets |
| Packaging and contracts | `deploy/docker/api.Dockerfile`, `.dockerignore`, `contracts/deployment-knowledge.schema.json` |
| Automated verification | Deployment policy, Pages, deployment manager and knowledge publication tests |

The Factory Central checkout has no configured Git remote. The GitHub links above point to the authorized Pages fixture and its deployment evidence. The implementation remains in the Factory Central working tree. [Architecture, API and operating scope](DEPLOYMENT_MANAGER.md).
