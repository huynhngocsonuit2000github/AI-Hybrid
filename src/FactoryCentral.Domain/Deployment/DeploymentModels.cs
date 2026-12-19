namespace FactoryCentral.Domain.Deployment;

public static class DeploymentModes
{
    public const string Pages = "GitHubPages";
    public const string Compose = "DockerCompose";
}

public sealed class DeploymentConfiguration
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid ProjectId { get; set; }
    public string RepositoryUrl { get; set; } = "";
    public string SourceBranch { get; set; } = "main";
    public string Mode { get; set; } = "";
    public string Environment { get; set; } = "production";
    public bool AutoDeploy { get; set; }
    public bool AutoBootstrap { get; set; }
    public bool AutoApprove { get; set; }
    public bool TargetAuthorized { get; set; }
    public bool PublishKnowledge { get; set; }
    public bool PublishUrl { get; set; }
    public Guid? PreferredWorkerId { get; set; }
    public string ReadinessFilesJson { get; set; } = "[]";
    public string ProbesJson { get; set; } = "[]";
    public string EnvironmentJson { get; set; } = "{}";
    public string SecretReferencesJson { get; set; } = "{}";
    public int LocalPort { get; set; }
    public int MaxRecoveryAttempts { get; set; } = 1;
    public string Status { get; set; } = "Pending";
    public string? CurrentCommitSha { get; set; }
    public string? PreviousCommitSha { get; set; }
    public Guid? CurrentJobId { get; set; }
    public string? ApprovedRuntimeHash { get; set; }
    public bool InitializingPagesSite { get; set; }
    public string? ApplicationUrl { get; set; }
    public long? LastDeploymentAt { get; set; }
    public long ObserveAfter { get; set; } = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
    public int Revision { get; set; }
}

public sealed class DeploymentJob
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid DeploymentId { get; set; }
    public Guid ProjectId { get; set; }
    public Guid? WorkerId { get; set; }
    public Guid? RecoveryOf { get; set; }
    public Guid? RestoreFrom { get; set; }
    public string Mode { get; set; } = "";
    public string Operation { get; set; } = "Deploy";
    public string Trigger { get; set; } = "Manual";
    public string? EventKey { get; set; }
    public string Status { get; set; } = "Pending";
    public string? TargetCommitSha { get; set; }
    public string? PreviousCommitSha { get; set; }
    public string? RuntimeHash { get; set; }
    public string? PlanJson { get; set; }
    public string? PreparedHeadSha { get; set; }
    public string? ReviewedHeadSha { get; set; }
    public string? ReviewSummary { get; set; }
    public string? ApplicationUrl { get; set; }
    public string? ErrorMessage { get; set; }
    public string? PullRequestUrl { get; set; }
    public int? PullRequestNumber { get; set; }
    public int? SourcePullRequestNumber { get; set; }
    public long? ExternalRunId { get; set; }
    public bool DispatchRequested { get; set; }
    public bool CancelRequested { get; set; }
    public bool PlanApproved { get; set; }
    public bool SnapshotBound { get; set; }
    public int RetryCount { get; set; }
    public int ConfigurationRevision { get; set; }
    public string BuildStatus { get; set; } = "Pending";
    public string DeploymentStatus { get; set; } = "Pending";
    public string VerificationStatus { get; set; } = "Incomplete";
    public string VerificationJson { get; set; } = "[]";
    public string ServicesJson { get; set; } = "[]";
    public string KnowledgeStatus { get; set; } = "None";
    public string? KnowledgePullRequestUrl { get; set; }
    public int? KnowledgePullRequestNumber { get; set; }
    public string? KnowledgeError { get; set; }
    public int KnowledgeAttempts { get; set; }
    public long KnowledgeRunAfter { get; set; }
    [global::System.Text.Json.Serialization.JsonIgnore]
    public string? KnowledgePayloadJson { get; set; }
    public string Logs { get; set; } = "";
    public long CreatedAt { get; set; } = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
    public long? StartedAt { get; set; }
    public long? CompletedAt { get; set; }
    public long RunAfter { get; set; }
}

public sealed class DeploymentSecret
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid DeploymentId { get; set; }
    public string Name { get; set; } = "";
    public string ProtectedValue { get; set; } = "";
}
