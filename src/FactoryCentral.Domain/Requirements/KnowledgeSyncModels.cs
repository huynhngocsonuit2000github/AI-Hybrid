using System;

namespace FactoryCentral.Domain.Requirements;

public static class KnowledgeSyncStates
{
    public const string Pending = "Pending";
    public const string Processing = "Processing";
    public const string Validating = "Validating";
    public const string Publishing = "Publishing";
    public const string Completed = "Completed";
    public const string RetryScheduled = "RetryScheduled";
    public const string Failed = "Failed";
    public const string Skipped = "Skipped";

    public static readonly HashSet<string> Active = new(StringComparer.OrdinalIgnoreCase)
    {
        Pending, Processing, Validating, Publishing, RetryScheduled
    };
}

public class KnowledgeSyncJob
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string ProjectId { get; set; } = string.Empty;
    public Guid RepositoryId { get; set; }
    public string? ProposalId { get; set; }
    public int? RequirementVersion { get; set; }
    public string JiraTicketId { get; set; } = string.Empty;
    public string? TaskId { get; set; }
    public string? ExecutionId { get; set; }
    public string Repository { get; set; } = string.Empty;
    public int PullRequestNumber { get; set; }
    public string? PullRequestUrl { get; set; }
    public string MergeCommitSha { get; set; } = string.Empty;
    public string? KnowledgeCommitSha { get; set; }
    public int? KnowledgePullRequestNumber { get; set; }
    public string? KnowledgePullRequestUrl { get; set; }
    public string Status { get; set; } = KnowledgeSyncStates.Pending;
    public string JiraSyncStatus { get; set; } = "Pending"; // Pending | Synced | Failed | Skipped
    public string? JiraSyncError { get; set; }
    public string TriggerSource { get; set; } = "auto_merge"; // auto_merge | manual_merge | api_merge | manual_reconcile
    public string? ChangedSectionsJson { get; set; }
    public string? SummaryNote { get; set; }
    public bool PagesVerified { get; set; }
    public string? PagesStatus { get; set; }
    public int RetryCount { get; set; }
    public long? NextRetryAtUtc { get; set; }
    public string? LastError { get; set; }
    public string CreatedAt { get; set; } = DateTimeOffset.UtcNow.ToString("O");
    public string? CompletedAt { get; set; }
    public long UpdatedAtUtc { get; set; } = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
}
