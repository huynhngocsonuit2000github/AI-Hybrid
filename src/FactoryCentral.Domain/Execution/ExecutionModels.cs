using System;

namespace FactoryCentral.Domain.Execution;

public class GitHubCredential
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Name { get; set; } = string.Empty;
    public string Username { get; set; } = string.Empty;
    public string ProtectedToken { get; set; } = string.Empty;
    public string AuthStatus { get; set; } = "untested"; // untested | authenticated | failed | invalid_token
    public string? CheckedAt { get; set; }
    public string? Detail { get; set; }
}

public class JiraTask
{
    public string Id { get; set; } = string.Empty;
    public string JiraSite { get; set; } = string.Empty;
    public string IssueId { get; set; } = string.Empty;
    public string IssueKey { get; set; } = string.Empty;
    public string Summary { get; set; } = string.Empty;
    public string JiraStatus { get; set; } = string.Empty;
    public string? Priority { get; set; }
    public string ReceivedAt { get; set; } = string.Empty;
    public string LastReceivedAt { get; set; } = string.Empty;
    public string ProcessingStatus { get; set; } = "received";
    public string JiraUpdatedAt { get; set; } = string.Empty;
    public string? LastUpdatedAt { get; set; }
    public string PayloadJson { get; set; } = "{}";
    public string? LifecycleStatus { get; set; }
    public string? LifecycleLabel { get; set; }
    public string? LifecycleReason { get; set; }
    public string? LifecyclePrUrl { get; set; }
    public string? LifecycleExecutionId { get; set; }
    public string? LifecycleWorkerName { get; set; }
    public string? LifecycleComment { get; set; }
    public long LifecycleVersion { get; set; }
    public long JiraSyncedVersion { get; set; }
    public string? JiraSyncError { get; set; }
}

public class IntakeLog
{
    public long Id { get; set; }
    public string Timestamp { get; set; } = string.Empty;
    public string Level { get; set; } = "Info";
    public string CorrelationId { get; set; } = string.Empty;
    public string? IssueKey { get; set; }
    public string Outcome { get; set; } = string.Empty;
    public string Message { get; set; } = string.Empty;
    public bool Success { get; set; }
    public string? Description { get; set; }
    public string? WorkerEventJson { get; set; }
}

public class TaskExecution
{
    public string ExecutionId { get; set; } = string.Empty;
    public string TaskId { get; set; } = string.Empty;
    public string IssueKey { get; set; } = string.Empty;
    public Guid? WorkerId { get; set; }
    public string? WorkerName { get; set; }
    public Guid? RepositoryId { get; set; }
    public string? RepositoryName { get; set; }
    public Guid? AiAccountId { get; set; }
    public string Provider { get; set; } = "agy";
    public string? Verification { get; set; }
    public int TimeoutSeconds { get; set; } = 180;
    public bool ApproveWithoutChecks { get; set; }
    public bool DraftPr { get; set; }
    public string Status { get; set; } = "Queued";
    public string Stage { get; set; } = "queued";
    public string? CheckoutPath { get; set; }
    public string? Branch { get; set; }
    public string? PreparationCorrelationId { get; set; }
    public Guid? AgentRunId { get; set; }
    public string? CommitSha { get; set; }
    public string? RemoteCommitSha { get; set; }
    public string? PrUrl { get; set; }
    public int? PrNumber { get; set; }
    public string? BuildStatus { get; set; }
    public string? TestStatus { get; set; }
    public string? ErrorMessage { get; set; }
    public string Logs { get; set; } = string.Empty;
    public string? JiraClaimedAt { get; set; }
    public string? JiraSyncedAt { get; set; }
    public string CreatedAt { get; set; } = string.Empty;
    public string? StartedAt { get; set; }
    public string? FinishedAt { get; set; }
    public string UpdatedAt { get; set; } = string.Empty;
    public string ExecutionType { get; set; } = "feature";
    public string? BaseBranch { get; set; }
    public string? ExpectedHeadSha { get; set; }
    public string? BaseSha { get; set; }
    public string? ConflictingFilesJson { get; set; }
    public int AttemptCount { get; set; }
    public int? Priority { get; set; }
    public string? AiSelectionJson { get; set; }
    public string? JobIdentity { get; set; }
    public string? ProviderFailure { get; set; }
    public string? JobPayloadJson { get; set; }
    public string? JobResultJson { get; set; }
    public string? DependencyStatus { get; set; }
    public string? BlockingIssueKeysJson { get; set; }
    public string? DependencyDetail { get; set; }
    public string? ScheduledForUtc { get; set; }
    public string? DispatchBlockedReason { get; set; }
}

public class AgentRunRecord
{
    public Guid RunId { get; set; }
    public string TaskId { get; set; } = string.Empty;
    public string IssueKey { get; set; } = string.Empty;
    public string PreparationCorrelationId { get; set; } = string.Empty;
    public Guid WorkerId { get; set; }
    public Guid RepositoryId { get; set; }
    public string CheckoutPath { get; set; } = string.Empty;
    public string Branch { get; set; } = string.Empty;
    public string Status { get; set; } = string.Empty;
    public string CreatedAt { get; set; } = string.Empty;
}

public class TaskDelivery
{
    public string TaskId { get; set; } = string.Empty;
    public string IssueKey { get; set; } = string.Empty;
    public Guid WorkerId { get; set; }
    public Guid RepositoryId { get; set; }
    public string PreparationCorrelationId { get; set; } = string.Empty;
    public Guid AgentRunId { get; set; }
    public string Branch { get; set; } = string.Empty;
    public string CommitSha { get; set; } = string.Empty;
    public string RemoteCommitSha { get; set; } = string.Empty;
    public string PrUrl { get; set; } = string.Empty;
    public int PrNumber { get; set; }
    public string CreatedAt { get; set; } = string.Empty;
    public string? MergedAt { get; set; }
    public string? MergeCommitSha { get; set; }
    public string? ClosedWithoutMergeAt { get; set; }
    public string? PipelineStage { get; set; }
    public string? LatestGateDecision { get; set; }
    public string? LatestGateRunId { get; set; }
    public string? LatestVisualQaRunId { get; set; }
    public int RetryCount { get; set; }
    public int MaxRetryLimit { get; set; } = 4;
    public string? BlockedReason { get; set; }
    public string? DeployedVerifiedAt { get; set; }
    public string? DeployedCommitSha { get; set; }
}

public class PrReview
{
    public string Id { get; set; } = string.Empty;
    public string TaskId { get; set; } = string.Empty;
    public string IssueKey { get; set; } = string.Empty;
    public Guid RepositoryId { get; set; }
    public int PrNumber { get; set; }
    public string PrUrl { get; set; } = string.Empty;
    public string Branch { get; set; } = string.Empty;
    public string BaseBranch { get; set; } = string.Empty;
    public string HeadSha { get; set; } = string.Empty;
    public string Status { get; set; } = string.Empty;
    public string? Verdict { get; set; }
    public string? ReviewComment { get; set; }
    public string? WorkerName { get; set; }
    public string? ExecutionId { get; set; }
    public string? GitHubCommentedAt { get; set; }
    public string? JiraSyncedAt { get; set; }
    public string CreatedAt { get; set; } = string.Empty;
    public string UpdatedAt { get; set; } = string.Empty;
    public string? FixStatus { get; set; }
    public string? FixExecutionId { get; set; }
    public string? FixSyncedAt { get; set; }
    public string? BaseSha { get; set; }
    public int ReviewRound { get; set; } = 1;
    public string? DeveloperWorkerId { get; set; }
    public string? ReviewerWorkerId { get; set; }
    public string? FindingsJson { get; set; }
    public string? PriorFindingsVerificationJson { get; set; }
    public bool VisualQaRequired { get; set; }
    public string? RequirementId { get; set; }
    public string? PayloadHash { get; set; }
}

public class PrConflict
{
    public string Id { get; set; } = string.Empty;
    public string TaskId { get; set; } = string.Empty;
    public string IssueKey { get; set; } = string.Empty;
    public Guid RepositoryId { get; set; }
    public int PrNumber { get; set; }
    public string PrUrl { get; set; } = string.Empty;
    public string Branch { get; set; } = string.Empty;
    public string BaseBranch { get; set; } = string.Empty;
    public string HeadSha { get; set; } = string.Empty;
    public string BaseSha { get; set; } = string.Empty;
    public string Status { get; set; } = string.Empty;
    public int AttemptCount { get; set; }
    public string? ExecutionId { get; set; }
    public string ConflictingFilesJson { get; set; } = "[]";
    public string? ErrorMessage { get; set; }
    public string? JiraSyncedAt { get; set; }
    public string CreatedAt { get; set; } = string.Empty;
    public string UpdatedAt { get; set; } = string.Empty;
}

public class ExecutionChangeSummary
{
    public string Id { get; set; } = string.Empty;
    public string ExecutionId { get; set; } = string.Empty;
    public string TaskId { get; set; } = string.Empty;
    public string IssueKey { get; set; } = string.Empty;
    public Guid RepositoryId { get; set; }
    public string ExecutionType { get; set; } = string.Empty;
    public int? PrNumber { get; set; }
    public string? PrUrl { get; set; }
    public string? PrHeadSha { get; set; }
    public string? CommitSha { get; set; }
    public string JiraIssueKey { get; set; } = string.Empty;
    public string SummaryJson { get; set; } = "{}";
    public string SummarySource { get; set; } = "ai_parsed";
    public string CreatedAt { get; set; } = string.Empty;
    public string UpdatedAt { get; set; } = string.Empty;
}

public class TaskDependencyEdge
{
    public string Id { get; set; } = string.Empty;
    public string IssueKey { get; set; } = string.Empty;
    public string DependsOnIssueKey { get; set; } = string.Empty;
    public string LinkType { get; set; } = "is_blocked_by";
    public string Source { get; set; } = "jira";
    public string CreatedAt { get; set; } = string.Empty;
    public string UpdatedAt { get; set; } = string.Empty;
}

public class JiraDependencyState
{
    public string IssueKey { get; set; } = string.Empty;
    public string? JiraStatus { get; set; }
    public string LabelsJson { get; set; } = "[]";
    public bool? IsCodeTask { get; set; }
    public bool IsAccessible { get; set; } = true;
    public string? LastError { get; set; }
    public string SyncedAt { get; set; } = string.Empty;
}

public class MergeReservation
{
    public string Resource { get; set; } = string.Empty;
    public string ExpectedSha { get; set; } = string.Empty;
    public string CreatedAt { get; set; } = string.Empty;
}
