using System;

namespace FactoryCentral.Domain.Requirements;

public enum RequirementProcessingState
{
    Discovered,
    Validating,
    Validated,
    CreatingJiraIssues,
    LinkingDependencies,
    Completed,
    RetryPending,
    Rejected,
    Blocked,
    ManualInterventionRequired
}

public enum RequirementValidationStatus
{
    Pending,
    Valid,
    Invalid,
    Rejected
}

public class RequirementSourceConfig
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string RepoOwner { get; set; } = "huynhngocsonuit2000github";
    public string RepoName { get; set; } = "application-factory-knowledge";
    public long? ExpectedRepositoryId { get; set; } = 1488766833;
    public string Branch { get; set; } = "main";
    public string ApprovedPathPrefix { get; set; } = "requirements/approved";
    public string AuthorizedPublishersJson { get; set; } = "[\"huynhngocsonuit2000github\"]";
    public string AuthorizedActorIdsJson { get; set; } = "[120291698]";
    public string AllowedProjectIdsJson { get; set; } = "[]";
    public bool RequireMergedPrProvenance { get; set; } = true;
    public bool RequireCommitSignature { get; set; } = false;
    public int PollingIntervalSeconds { get; set; } = 120;
    public bool IsEnabled { get; set; } = false;
    public Guid? CredentialId { get; set; }
    public long? LastPolledAtUtc { get; set; }
    public long? LastSuccessfulSyncAtUtc { get; set; }
    public long? NextScheduledSyncAtUtc { get; set; }
    public string? LastPolledCommitSha { get; set; }
    public string? LastError { get; set; }
    public long UpdatedAtUtc { get; set; } = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
}

public class IncomingRequirement
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string RequirementId { get; set; } = string.Empty; // REQ-<uuid>
    public int Version { get; set; } = 1;
    public string ProjectId { get; set; } = string.Empty;
    public string SchemaVersion { get; set; } = "2.0";
    public string SourceRepository { get; set; } = string.Empty;
    public string SourceBranch { get; set; } = "main";
    public string SourceCommit { get; set; } = string.Empty;
    public string? ResolvedSourceRepository { get; set; }
    public string? ResolvedSourceBranch { get; set; }
    public string? ResolvedSourceCommit { get; set; }
    public string KnowledgeCommit { get; set; } = string.Empty;
    public int KnowledgeRevision { get; set; }
    public int? PublicationPrNumber { get; set; }
    public string? MergeCommitSha { get; set; }
    public string? BlobSha { get; set; }
    public string Title { get; set; } = string.Empty;
    public string PayloadJson { get; set; } = "{}";
    public string PayloadHash { get; set; } = string.Empty;
    public string ApprovalJson { get; set; } = "{}";
    public string GitHubPath { get; set; } = string.Empty;
    public string GitHubCommitSha { get; set; } = string.Empty;
    public string GitHubBlobUrl { get; set; } = string.Empty;
    public string? PublisherIdentity { get; set; }
    public bool ProvenanceVerified { get; set; }
    public string? ProvenanceDetail { get; set; }
    public RequirementValidationStatus ValidationStatus { get; set; } = RequirementValidationStatus.Pending;
    public string ValidationErrorsJson { get; set; } = "[]";
    public RequirementProcessingState ProcessingState { get; set; } = RequirementProcessingState.Discovered;
    public string UnifiedStatus { get; set; } = "Ready for Review";
    public string? ReviewedDryRunFingerprint { get; set; }
    public string? ReviewedMappingDigest { get; set; }
    public string? ReviewedPlanDigest { get; set; }
    public long? ReviewedAtUtc { get; set; }
    public int? SupersededByVersion { get; set; }
    public int? SupersedesVersion { get; set; }
    public int TaskCount { get; set; }
    public int AttemptCount { get; set; }
    public long? NextRetryAtUtc { get; set; }
    public string? LastError { get; set; }
    public long DiscoveredAtUtc { get; set; } = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
    public long? CompletedAtUtc { get; set; }
    public long UpdatedAtUtc { get; set; } = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
}

public class RequirementJiraMapping
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string ProjectId { get; set; } = string.Empty;
    public string JiraProjectKey { get; set; } = string.Empty;
    public string EpicIssueType { get; set; } = "Epic";
    public string TaskIssueType { get; set; } = "Task";
    public string StoryIssueType { get; set; } = "Story";
    public string SubTaskIssueType { get; set; } = "Sub-task";
    public string ComponentsJson { get; set; } = "[]";
    public string LabelsJson { get; set; } = "[\"factory-requirement\"]";
    public string InitialStatus { get; set; } = "To Do";
    public string DependencyLinkType { get; set; } = "Blocks";
    public string ReadyForAiStatus { get; set; } = "To Do";
    public string ReadyForAiLabel { get; set; } = "ready-for-ai";
    public string CorrelationLabelPrefix { get; set; } = "fc-ref-";
    public string? CorrelationFieldId { get; set; }
    public bool CreateParentEpic { get; set; } = false;
    public bool IsActive { get; set; } = true;
    public long? ValidatedAtUtc { get; set; }
    public string? ValidationDetail { get; set; }
    public long UpdatedAtUtc { get; set; } = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
}

public class RequirementJiraTicket
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string RequirementId { get; set; } = string.Empty;
    public int RequirementVersion { get; set; }
    public string ProjectId { get; set; } = string.Empty;
    public string TaskId { get; set; } = string.Empty; // TASK-001 or __EPIC__
    public string CorrelationKey { get; set; } = string.Empty; // sha256(projectId:reqId:vN:taskId)[..24]
    public string JiraIssueId { get; set; } = string.Empty;
    public string JiraIssueKey { get; set; } = string.Empty;
    public string JiraBrowseUrl { get; set; } = string.Empty;
    public string IssueType { get; set; } = string.Empty;
    public string InitialStatus { get; set; } = string.Empty;
    public long CreatedAtUtc { get; set; } = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
}

public class RequirementSyncEvent
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string RequirementId { get; set; } = string.Empty;
    public int RequirementVersion { get; set; }
    public string EventType { get; set; } = string.Empty;
    public string State { get; set; } = string.Empty;
    public string Message { get; set; } = string.Empty;
    public string? ReceiptJson { get; set; }
    public long CreatedAtUtc { get; set; } = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
}
