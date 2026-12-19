# Requirement Publishing Protocol — Contract V2

## Workflow Overview

```text
ChatGPT Discussion → Solution Design → Human Approval → Approved Requirement committed to GitHub (`main`)
    → Factory Central Poller discovers `requirements/approved/{projectId}/{requirementId}/vNNNN.json`
    → Contract V2 Validation + Canonical SHA-256 + Publication Provenance Verification
    → Internal Dry-Run Validation (manual Dry Run + Sync when Auto Sync is OFF; standing authorization when Auto Sync is ON)
    → Deterministic Jira Provisioning (Epic + Tasks + Dependency Links, initial review status)
    → Ready for AI Gate (manual review in Jira/UI when Auto Mark Ready for AI is OFF; automatic Ready for AI labeling on eligible new tasks when Auto Mark Ready for AI is ON)
    → Jira Intake Workflow → Execution Queue (master Execution Queue Dispatch control) → PR → Review → Merge → Atlas Knowledge Sync
```

## Standing Authorization & Automation Policies (`Settings -> General`)

Factory Central supports two independent global automation toggles (both disabled by default to preserve the manual review workflow):

1. **Auto Sync Approved Requirements**:
   - When enabled, serves as explicit standing operator authorization for eligible approved requirements (`status: "approved"`, non-null valid `approval` metadata, verified GitHub provenance, valid SHA-256 `payloadHash`, active project Jira mapping, and passing internal dry-run validation).
   - Unapproved proposals, `requirements/drafts/`, invalid schemas, untrusted provenance, and missing project mappings are never authorized and never trigger Jira creation.
   - Removes only the manual Dry Run and Sync button clicks; all validation, provenance, idempotency, and dependency checks remain mandatory.
2. **Auto Mark Ready for AI**:
   - When enabled, automatically applies the project's configured `ReadyForAiLabel` (default `ready-for-ai`) to eligible newly provisioned `To Do` task tickets after Jira creation and dependency linking succeed, subject to project execution policy (`IsExecutionEnabled = true`).
   - Historical, superseded, rejected, cancelled, completed, Epic, or already-worked tickets are never relabeled automatically.
   - **Execution Queue Dispatch** remains the master control for starting queued development jobs; pausing dispatch does not interrupt currently running jobs.

## Public Repository Layout (`huynhngocsonuit2000github/application-factory-knowledge`)

- `requirements/drafts/`: Non-executable draft requirements (`schemaVersion: "1.0"`).
- `requirements/approved/{projectId}/{requirementId}/v0001.json`: Immutable approved executable requirements (`schemaVersion: "2.0"`).
- `schemas/approved-requirement.schema.json`: Strict JSON Schema validating approved payloads (`additionalProperties: false`).
- `scripts/validate-approved-requirement.cjs`: Deterministic validator verifying schema, `payloadHash`, `supersedesVersion`, module membership, and task DAG acyclicity.

## Canonical JSON & Payload Integrity (`payloadHash`)

Both Node.js (`contracts/validate-approved-requirement.cjs`) and C# (`CanonicalJsonHasher.cs`) compute identical SHA-256 digests:

1. Exclude top-level `"payloadHash"` and detached `"approval"` metadata from hashing.
2. Recursively sort all JSON object property keys lexicographically (`Ordinal` / UTF-16 code unit order), preserving array order.
3. Serialize without extra whitespace or unnecessary character escaping (`UnsafeRelaxedJsonEscaping` matching JS `JSON.stringify`).
4. Lowercase hex SHA-256 must match `payloadHash`.

## Publication Trust & Provenance Policy

Public visibility never authorizes execution. `RequirementSyncService` enforces fail-closed provenance verification:

1. Exact repository (`RepoOwner/RepoName`) and branch (`main`) allowlist match.
2. Latest commit modifying the requirement file must resolve to an authenticated GitHub account login (`author.login`) present in `AuthorizedPublishersJson` (git `author.name` and email strings are ignored).
3. `approval.publisherLogin` must match the authenticated commit author login.
4. When `RequireCommitSignature = true`, GitHub's `commit.verification.verified` must be `true`.
5. Public forks, pull requests, issues, and comments are never ingested.

## ChatGPT GitHub Connector Provenance Note & Limitation

If requirements are committed indirectly through an automated bot/connector account or squashed PR whose GitHub API `author.login` differs from the human operator, add that verified connector actor to `AuthorizedPublishersJson` only if your organization trusts every commit from that identity, OR enable branch protection requiring human maintainer approval + commit signing (`RequireCommitSignature = true`) on `main`. Human approval inside ChatGPT conversation history is external to GitHub; GitHub provenance verifies *who published the artifact to the allowlisted branch*, while `approval` metadata records who approved the plan in ChatGPT.
