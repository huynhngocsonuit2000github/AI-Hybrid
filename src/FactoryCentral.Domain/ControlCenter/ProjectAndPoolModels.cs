using System;

namespace FactoryCentral.Domain.ControlCenter;

public class ProjectConfig
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Name { get; set; } = string.Empty;
    public string? KnowledgeProjectId { get; set; }
    public string GitHubUrl { get; set; } = string.Empty;
    public string DefaultBranch { get; set; } = "main";
    public string JiraProjectKey { get; set; } = string.Empty;
    public Guid? CredentialId { get; set; }
    public string AccessMode { get; set; } = "public"; // public | authenticated_read | authenticated_read_write
    public string WorkspaceStrategy { get; set; } = "isolated_worktree"; // isolated_worktree | clean_clone | shared_cache
    public string? PreferredProvider { get; set; } // agy | codex
    public string? PreferredModel { get; set; }
    public string? BuildCommand { get; set; }
    public string? TestCommand { get; set; }
    public int MaxConcurrency { get; set; } = 0; // 0 = Auto (use all eligible worker capacity)
    public bool IsExecutionEnabled { get; set; } = true;
    public string? ProtectedLegacyToken { get; set; }
    public string? PermissionStatus { get; set; }
    public string? PermissionDetail { get; set; }
    public string? PermissionCheckedAt { get; set; }
    public long CreatedAtUtc { get; set; } = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
    public long UpdatedAtUtc { get; set; } = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
}

public class WorkerPoolEntry
{
    public Guid WorkerId { get; set; }
    public string DisplayName { get; set; } = string.Empty;
    public bool IsManagedWorker { get; set; } = true;
    public string Host { get; set; } = string.Empty;
    public int Port { get; set; } = 2222;
    public string? Network { get; set; }
    public string Username { get; set; } = "worker";
    public string WorkspaceRoot { get; set; } = "/workspace";
    public string HostFingerprint { get; set; } = string.Empty;
    public string? ProtectedPrivateKey { get; set; }
    public string Revision { get; set; } = Guid.NewGuid().ToString("N");
    public string SshStatus { get; set; } = "registered"; // connected | unreachable | needs_key | authentication_failed | fingerprint_mismatch | registered
    public string? LastCheckedAt { get; set; }
    public string? Detail { get; set; }
    public bool SchedulingEnabled { get; set; } = true;
    public bool IsPaused { get; set; }
    public string? PausedReason { get; set; }
    public string? PausedAt { get; set; }
    public bool IsDraining { get; set; }
    public int Priority { get; set; } = 100; // lower number = higher priority
    public string SupportedModelsJson { get; set; } = "[]";
    public int MaxConcurrentExecutions { get; set; } = 1;
    public Guid? AiAccountId { get; set; }
    public string? AiSelectionJson { get; set; }
    public string? AiObservationJson { get; set; }
    public long RegisteredAtUtc { get; set; } = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
    public long UpdatedAtUtc { get; set; } = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
}

public class ProjectWorkerAssignment
{
    public Guid ProjectId { get; set; }
    public Guid WorkerId { get; set; }
    public int? PriorityOverride { get; set; }
    public long AssignedAtUtc { get; set; } = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
}
