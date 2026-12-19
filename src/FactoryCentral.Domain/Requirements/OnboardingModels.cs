using System;

namespace FactoryCentral.Domain.Requirements;

public class GreenfieldIntakeRecord
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string RequirementId { get; set; } = string.Empty;
    public int Version { get; set; } = 1;
    public string ProjectId { get; set; } = string.Empty;
    public string ProjectName { get; set; } = string.Empty;
    public string KnowledgeCommit { get; set; } = string.Empty;
    public int KnowledgeRevision { get; set; }
    public string Title { get; set; } = string.Empty;
    public string Objective { get; set; } = string.Empty;
    public string PayloadJson { get; set; } = "{}";
    public string PayloadHash { get; set; } = string.Empty;
    public string ApprovalJson { get; set; } = "{}";
    public string GitHubPath { get; set; } = string.Empty;
    public string GitHubCommitSha { get; set; } = string.Empty;
    public string GitHubBlobUrl { get; set; } = string.Empty;
    public string? PublisherIdentity { get; set; }
    public bool ProvenanceVerified { get; set; }
    public string? ProvenanceDetail { get; set; }
    public int TaskCount { get; set; }
    public int DependencyLinkCount { get; set; }
    public int WaveCount { get; set; }
    public string OnboardingStatus { get; set; } = "AwaitingOnboarding"; // AwaitingOnboarding | AwaitingExecutionApproval | Promoted
    public bool ExecutionEligible { get; set; } = false; // Always false for Greenfield
    public string? PromotedRequirementId { get; set; }
    public int? PromotedVersion { get; set; }
    public string CorrelationToken { get; set; } = string.Empty;
    public long DiscoveredAtUtc { get; set; } = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
    public long UpdatedAtUtc { get; set; } = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
}

public class ProjectOnboardingCheckpoint
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string ProjectId { get; set; } = string.Empty;
    public Guid? KnowledgeSourceId { get; set; }
    public Guid? LocalProjectConfigId { get; set; }
    public Guid? JiraMappingId { get; set; }
    public string State { get; set; } = "Discovered"; // Discovered | GitHubProvisioning | GitHubAmbiguous | GitHubVerified | JiraProvisioning | JiraAmbiguous | JiraVerified | Completed | ManualInterventionRequired

    // GitHub Source
    public string GitHubMode { get; set; } = "create"; // create | link
    public string GitHubOwner { get; set; } = string.Empty;
    public string GitHubRepo { get; set; } = string.Empty;
    public string GitHubVisibility { get; set; } = "private"; // public | private
    public string GitHubBranch { get; set; } = "main";
    public Guid? GitHubCredentialId { get; set; }
    public bool GitHubInitializeReadme { get; set; } = true;
    public long? GitHubNumericId { get; set; }
    public string? GitHubCanonicalUrl { get; set; }
    public string? GitHubHeadSha { get; set; }
    public bool GitHubVerified { get; set; }

    // Jira Project
    public string JiraMode { get; set; } = "create"; // create | link
    public string? JiraBaseUrl { get; set; }
    public string JiraProjectName { get; set; } = string.Empty;
    public string JiraProjectKey { get; set; } = string.Empty;
    public string? JiraProjectId { get; set; }
    public string? JiraProjectTypeKey { get; set; } = "software";
    public string? JiraTemplateKey { get; set; }
    public string? JiraLeadAccountId { get; set; }
    public string JiraIssueTypesJson { get; set; } = "[]";
    public bool JiraVerified { get; set; }

    // Explicit Public Disclosure Consent
    public bool AllowPublicStatusDisclosure { get; set; }
    public bool AllowPublicSourceUrl { get; set; }
    public bool AllowPublicJiraUrl { get; set; }

    // Recovery & Audit
    public string? PendingOperation { get; set; }
    public int AttemptCount { get; set; }
    public string? LastError { get; set; }
    public string? ReceiptJson { get; set; }
    public long CreatedAtUtc { get; set; } = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
    public long UpdatedAtUtc { get; set; } = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
}

public class ProjectMetadataOutbox
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string ProjectId { get; set; } = string.Empty;
    public string TargetPath { get; set; } = string.Empty; // docs/project-links/{projectId}.json
    public string State { get; set; } = "Pending"; // Pending | Publishing | Published | RetryPending | Conflict | ManualInterventionRequired
    public int Revision { get; set; } = 0; // Increments on each published/staged revision starting at 1
    public string? ExpectedBlobSha { get; set; }
    public string? ExpectedHeadSha { get; set; }
    public string? LastPublishedHash { get; set; }
    public string? LastPublishedPayloadJson { get; set; }
    public string? PendingPayloadJson { get; set; }
    public string? PendingHash { get; set; }
    public int? PullRequestNumber { get; set; }
    public string? PullRequestUrl { get; set; }
    public string? MergeCommitSha { get; set; }
    public int AttemptCount { get; set; }
    public long? NextRetryAtUtc { get; set; }
    public string? LastError { get; set; }
    public long? LastSyncedAtUtc { get; set; }
    public long UpdatedAtUtc { get; set; } = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
}

public class JiraSyncOutbox
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string ProjectId { get; set; } = string.Empty;
    public string RequirementId { get; set; } = string.Empty;
    public int RequirementVersion { get; set; } = 1;
    public string PayloadHash { get; set; } = string.Empty;
    public string TargetPath { get; set; } = string.Empty; // docs/jira-sync/{projectId}/{requirementId}/vNNNN.json
    public string State { get; set; } = "Pending"; // Pending | Publishing | Published | RetryPending | Conflict | ManualInterventionRequired
    public int Revision { get; set; } = 0;
    public string ProvisioningState { get; set; } = "awaiting"; // awaiting | partial | created | failed | complete
    public int MappedTaskCount { get; set; }
    public int VerifiedLinkCount { get; set; }
    public string? ExpectedBlobSha { get; set; }
    public string? ExpectedHeadSha { get; set; }
    public string? LastPublishedHash { get; set; }
    public string? LastPublishedPayloadJson { get; set; }
    public string? PendingPayloadJson { get; set; }
    public string? PendingHash { get; set; }
    public int? PullRequestNumber { get; set; }
    public string? PullRequestUrl { get; set; }
    public string? MergeCommitSha { get; set; }
    public int AttemptCount { get; set; }
    public string? LastError { get; set; }
    public string? LastObservedAtUtc { get; set; }
    public long? LastSyncedAtUtc { get; set; }
    public long UpdatedAtUtc { get; set; } = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
}
