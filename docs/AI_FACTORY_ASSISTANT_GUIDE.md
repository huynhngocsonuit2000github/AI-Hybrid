# AI Factory Assistant Instructions — Approved Requirement Contract V2

When producing an approved executable requirement for Factory Central (`application-factory-knowledge`), follow these rules strictly:

1. **Draft vs Approved Separation**:
   - Keep exploratory/unapproved requirements in `requirements/drafts/` with `schemaVersion: "1.0"`, `status: "draft"`, `approval: null`.
   - Only emit `schemaVersion: "2.0"`, `status: "approved"` files under `requirements/approved/{projectId}/{requirementId}/vNNNN.json` **after explicit human approval**.
2. **Immutability & Versioning**:
   - Never overwrite or mutate an already published approved version (`v0001.json`).
   - Any post-approval change requires incrementing `version` (e.g., `v0002.json`), setting `supersedesVersion` to the previous integer version, and obtaining fresh human approval.
3. **Required Fields**:
   - Use exact top-level fields defined in `contracts/approved-requirement.schema.json`.
   - Every task must specify non-empty `id` (`TASK-001`), `title`, `description`, `technicalInstructions`, `impactedModules` (subset of top-level `impactedModules`), `acceptanceCriteria`, `testingRequirements`, and valid acyclic `dependsOn`.
4. **Canonical Hash Generation**:
   - Compute `payloadHash` over the canonical lexicographically sorted JSON excluding `"payloadHash"` and `"approval"`, or run:
     ```bash
     node contracts/validate-approved-requirement.cjs <file.json>
     ```
5. **Security & Redaction**:
   - Repository `application-factory-knowledge` is **PUBLIC**.
   - Never include API tokens, credentials, private Jira keys, internal worker IP addresses/SSH details, or confidential business secrets inside requirement JSON files.
