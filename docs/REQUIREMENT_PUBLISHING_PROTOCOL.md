# Requirement Publishing Protocol — Contract V2

## Workflow Overview

```text
ChatGPT Discussion → Solution Design → Human Approval → Approved Requirement committed to GitHub (`main`)
    → Factory Central Poller discovers `requirements/approved/{projectId}/{requirementId}/vNNNN.json`
    → Contract V2 Validation + Canonical SHA-256 + Publication Provenance Verification
    → Deterministic Jira Provisioning (Epic + Tasks + Dependency Links, initial review status)
    → Human Review in Jira → Mark Ready for AI → Existing n8n Workflow → Execution Queue → PR
```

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
