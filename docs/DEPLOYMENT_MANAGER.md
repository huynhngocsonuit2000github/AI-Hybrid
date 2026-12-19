# AI Deployment Manager

Factory Central manages GitHub Pages and Docker Compose targets for registered projects. Each project can have one target per mode. Targets default to manual deployment. Onboarding can authorize automatic first deployment, subsequent merged changes, and optional Atlas publication.

## Architecture

```mermaid
flowchart LR
  A[Project onboarding or deployment settings] --> B[SQLite deployment job]
  M[GitHub merged PR on configured branch] --> B
  B --> C[Managed AGY or Codex worker]
  C --> D[Validated deployment plan]
  D --> E[Configuration branch and reviewed PR]
  E --> F[Runner executes pinned commit]
  B -->|Previously approved configuration| F
  F --> G[GitHub Actions and Pages]
  F --> H[Local Docker Compose]
  G --> I[Application verification]
  H --> I
  I --> J[History and SignalR updates]
  I --> K[Atlas publication when authorized]
```

- The DevOps role uses the existing worker scheduler, execution leases and read-only AGY or Codex execution. Runner validates proposed files, writes them on a dedicated branch, and records the exact reviewed PR head. Configuration PRs use the existing GitHub check and merge policy.
- The deployment queue is independent of coding jobs. It persists approval, retry, cancellation, commit, workflow, log and verification state in SQLite. Runner recovers interrupted jobs and serializes operations by project. Automatic events are keyed by target and merge SHA.
- The merge observer checks closed PRs for confirmed merges into the target branch. It skips managed configuration PRs and documentation-only changes. First deployment also checks for source files and configured readiness paths.
- Pages uses a Runner-generated dispatch-only workflow, validates the workflow at the source SHA, and dispatches a tag pinned to that SHA. Success requires the workflow, the served commit marker, same-origin assets, and configured HTTP probes to pass. [GitHub Pages REST API](https://docs.github.com/en/rest/pages/pages) · [Workflow dispatch REST API](https://docs.github.com/en/rest/actions/workflows).
- Docker Compose builds from an isolated, pinned checkout under the Factory Central data directory. Projects use a unique Compose name, loopback ports, managed named volumes, container health checks, and application probes. The Services view queries live status and resource usage by project label.
- Atlas publication uses the configured Knowledge repository credential and the existing branch, PR, checks and merge operations. Outcome records use `docs/deployments/<project-id>/<mode>/<timestamp>-<job-id>.json`. Each published feature status depends on GitHub confirming that the verified deployed SHA contains the implementation commit. [Deployment knowledge schema](../contracts/deployment-knowledge.schema.json).

## Use

1. Open **Deployments** and select **Configure deployment**. Choose a registered project and a target mode.
2. Set the branch, worker policy and verification paths. Authorize the target before executing deployment operations. Enable automatic bootstrap or deployment according to the project policy.
3. Select **Save and analyze**. Review the generated files, reused configuration, required variables and reported risks. Approve, reject or regenerate the plan.
4. Use **Environment** to store encrypted credentials referenced by Compose. Use ordinary environment values for public configuration.
5. Review the configuration PR. Runner can merge the reviewed head when the configured PR policy and GitHub checks permit it. Watch **Logs** and **Verification** until the job completes.
6. Use **History** to retry failed deployments or select a verified version for rollback. Docker Compose also has start, stop and restart controls.

### Runner configuration

| Setting | Default or purpose |
| --- | --- |
| `Factory:Deployments:Enabled` | Enables the hosted deployment queue and merge observer. |
| `Factory:Deployments:Concurrency` | Two simultaneous projects. Operations for a project are serialized. |
| `Factory:Deployments:MergePollSeconds` | 30 seconds. |
| `Factory:Deployments:DockerExecutable` | `docker` on the Runner path. The Factory Central image includes Docker CLI, Compose and Buildx. |
| `Factory:Deployments:DockerTimeoutMinutes` | 20 minutes per Docker command. |
| `Factory:Deployments:LocalProbeHost` | Defaults to loopback for a native Runner and `host.docker.internal` for a containerized Runner. Set this when the Runner needs a different address to reach host-published ports. |
| `Factory:SystemEncryptionKey` | Uses the existing Factory Central vault key hierarchy. Deployment secrets require a configured encryption key. |

The Pages credential needs read access to source and checks, write access to branches and PRs for preparation, Workflows write access to commit a workflow, Actions write access for dispatch, and Pages write access for setup. A classic PAT must include the `workflow` scope to commit workflow files. Runner adds the `factory-pages-*` tag pattern when it initializes a new Pages site with a restricted deployment environment. Existing site policies must already permit these tags. GitHub continues to enforce required reviewers and other environment rules. [GitHub deployment environment rules](https://docs.github.com/en/actions/reference/workflows-and-actions/deployments-and-environments) · [Deployment tag policy API](https://docs.github.com/en/rest/deployments/branch-policies).

## Persistence and API

The `AiDeploymentManager` SQLite migration adds `DeploymentConfigurations`, `DeploymentJobs`, and `DeploymentSecrets`. Unique indexes enforce one mode per project, deployment event deduplication, and one stored secret per name and target. Workspace files are stored in the configured data directory, and Docker retains project-managed volumes across versions and rollback.

On startup, Factory Central also repairs missing deployment columns in databases that recorded the early `AiDeploymentManager` migration. The check is safe to repeat and preserves deployment rows. Run the API with the `upgrade-db` argument to apply the same upgrade to its configured SQLite database without starting another API instance.

All routes below use `/api/v2/deployments` and the admin session policy. Mutations use the existing CSRF checks.

| Method | Route suffix | Purpose |
| --- | --- | --- |
| GET | `/` | List targets and latest status. |
| PUT | `/projects/{projectId}` | Configure one deployment mode for a project. |
| PUT | `/{id}/secrets/{name}` | Set or rotate an encrypted Compose secret. |
| GET | `/{id}/jobs` | Read paginated deployment history. |
| POST | `/{id}/jobs` | Analyze, deploy, regenerate, redeploy, retry, roll back, start, stop, or restart. |
| GET | `/jobs/{id}` | Read a job and its plan, evidence and logs. |
| POST | `/jobs/{id}/approval` | Approve or reject a plan for the pinned SHA. |
| POST | `/jobs/{id}/cancel` | Request cancellation. |
| GET | `/{id}/runtime` | Read live Compose service state and resource usage. |
| SignalR | `deployment.changed` | Receive status and masked log updates through the existing hub. |

Onboarding accepts optional deployment settings in `POST /api/v2/onboarding/complete`.

## Scope and protections

- The Compose runner accepts project-local build contexts, a single published HTTP entry, and project-managed named volumes. Privileged containers, external volumes, host mounts, Docker socket access, custom build frontends and arbitrary workflow code are rejected. [Compose trust model](https://docs.docker.com/compose/trust-model/).
- Deployment credentials and secret values stay server-side. Atlas status and URL publication require separate consent. Local application URLs are withheld unless publication is explicitly enabled.
- Pages supports static output and npm-based builds, including Angular and Vite build settings. The workflow lives on the default branch and requires a site that can be verified without authentication. Existing independent Pages publishers must be reconciled before Factory Central manages the same site. History-based SPA routing depends on the application's routing configuration.
- Rollback restores a verified application commit and retains named volumes. Database schema recovery requires a separate reviewed recovery plan. Existing workspace and image retention follow the host operator's storage policy.
- Configuration recovery generates changes to deployment files. Application changes that require code fixes continue through the regular development and review workflow.
