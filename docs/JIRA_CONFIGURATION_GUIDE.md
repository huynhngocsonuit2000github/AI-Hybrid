# Jira Configuration Guide — Factory Central V2.0

## 1. Server-Side Jira Credentials

Set Jira REST API credentials via environment variables (never store plaintext credentials in git):

- `FC_JIRA_BASE_URL` (e.g. `https://your-org.atlassian.net`)
- `FC_JIRA_CLOUD_ID` (optional Atlassian OAuth/API Gateway Cloud ID; omit for standard Jira Cloud Basic Auth directly against `FC_JIRA_BASE_URL`)
- `FC_JIRA_EMAIL` (service account email)
- `FC_JIRA_API_TOKEN` (Atlassian API token)

## 2. Discovering & Validating Project Mappings

In **Requirement Sync → Jira Mapping**, create a mapping per application `projectId`:

| Field | Recommended Default | Description |
|---|---|---|
| `ProjectId` | `entertainment` | Must match approved requirement `projectId` |
| `JiraProjectKey` | `HWT` | Target Jira project key (uppercase) |
| `EpicIssueType` | `Epic` | Parent issue type created when `CreateParentEpic = true` |
| `TaskIssueType` | `Task` | Child implementation ticket issue type |
| `InitialStatus` | `To Do` | Expected initial workflow status; verified against Jira metadata |
| `ReadyForAiLabel` | `ready-for-ai` | Label that triggers n8n dispatch after human review; **explicitly stripped during provisioning** |
| `DependencyLinkType` | `Blocks` | Jira issue link type linking prerequisites to blocked tickets |
| `CorrelationLabelPrefix` | `fc-ref-` | Deterministic correlation label attached to every provisioned issue for crash-safe JQL reconciliation |

Click **Validate Jira** on each mapping to query `/rest/api/3/project/{key}`, `/rest/api/3/project/{key}/statuses`, and `/rest/api/3/issueLinkType` dynamically without hardcoding Jira internal IDs.

## 3. Review Gate & Automation Policies Enforcement

Factory Central guarantees created Jira tickets remain non-executable until authorized:

1. `JiraProvisionerService` always creates issues in the Jira project's workflow initial status and explicitly strips `ReadyForAiLabel` prior to `POST /rest/api/3/issue`.
2. When **Auto Sync Approved Requirements** is disabled (default), Dry Run review and manual Sync are required before Jira creation. When enabled, it acts as standing authorization for eligible approved requirements that pass full internal dry-run validation.
3. When **Auto Mark Ready for AI** is disabled (default), tickets remain in the manual review gate until an operator marks them Ready for AI in Jira or Requirement Sync. When enabled, Factory Central automatically applies `ReadyForAiLabel` to eligible newly provisioned `To Do` task tickets after Jira creation and dependency links succeed (when project execution is enabled), then feeds the existing Jira intake workflow (`JiraTaskPollingService` → `ExecutionOrchestratorService`), while never relabeling historical, rejected, cancelled, or completed tickets.
4. Before creating any ticket, `JiraProvisionerService` searches Jira via JQL (`labels = "fc-ref-{correlationKey}"`) to reconcile partial failures or lost HTTP responses, halting into `ManualInterventionRequired` if reconciliation is inconclusive.
