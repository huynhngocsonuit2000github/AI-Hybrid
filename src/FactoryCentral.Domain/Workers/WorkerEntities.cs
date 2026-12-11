using System;

namespace FactoryCentral.Domain.Workers;

public enum RuntimeState
{
    Provisioning,
    Starting,
    Running,
    Stopped,
    Error,
    Deleting
}

public enum AuthState
{
    Unknown,
    LoginRequired,
    Authenticating,
    Authenticated,
    Expired,
    Error
}

public enum DesiredRuntime
{
    Stopped,
    Running
}

public class Worker
{
    public Guid Id { get; set; } = Guid.NewGuid();

    private string _displayName = string.Empty;
    public string DisplayName
    {
        get => _displayName;
        set
        {
            var trimmed = (value ?? string.Empty).Trim();
            if (string.IsNullOrEmpty(trimmed) || trimmed.Length > 80)
                throw new ArgumentException("Display name must be between 1 and 80 characters after trim.", nameof(value));
            _displayName = trimmed;
        }
    }

    public string Provider { get; set; } = "agy";
    public string? ContainerId { get; set; }
    public string ConfiguredImage { get; set; } = string.Empty;
    public string? ObservedImageId { get; set; }
    public string? AgyVersion { get; set; }

    public string LogicalWorkspacePath { get; set; } = "/workspace";
    public string WorkspaceVolumeName { get; set; } = string.Empty;
    public string AuthVolumeName { get; set; } = string.Empty;

    public long CpuNanoCpus { get; set; } = 1_000_000_000L;
    public long MemoryBytes { get; set; } = 1024L * 1024L * 1024L;

    public DesiredRuntime DesiredRuntime { get; set; } = DesiredRuntime.Stopped;
    public RuntimeState RuntimeState { get; set; } = RuntimeState.Provisioning;
    public AuthState AuthState { get; set; } = AuthState.Unknown;

    public string? SafeAccountLabel { get; set; }
    public long CreatedAtUtc { get; set; } = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
    public long? LastHeartbeatUtc { get; set; }
    public long? LastExecutionUtc { get; set; }

    public int Revision { get; set; } = 1;
    public bool IsDeleted { get; set; }
    public long? DeletedAtUtc { get; set; }
    public string? ErrorDetail { get; set; }

    public Guid? TemplateId { get; set; }
    public string? TemplateName { get; set; }
    public int? TemplateVersion { get; set; }
    public string? ResolvedConfigSnapshotJson { get; set; }

    public string LinuxUser { get; set; } = "worker";
    public string Shell { get; set; } = "/bin/bash";
    public string RestartPolicy { get; set; } = "unless-stopped";
    public string EnvironmentJson { get; set; } = "{}";
    public string SecretRefsJson { get; set; } = "[]";

    public string? NetworkMode { get; set; }
    public string? NetworkAlias { get; set; }
    public bool SshEnabled { get; set; }
    public string SshUsername { get; set; } = "worker";
    public int SshInternalPort { get; set; } = 2222;
    public int? SshHostPort { get; set; }
    public string? SshBindHost { get; set; }
    public string? SshHostFingerprint { get; set; }
    public string SshAuthorizedKeysJson { get; set; } = "[]";
    public string? ManagedSshPrivateKeyProtected { get; set; }
    public string? LastConnectivityCheckJson { get; set; }
}

public class WorkerTemplate
{
    public Guid Id { get; set; } = Guid.NewGuid();

    private string _name = string.Empty;
    public string Name
    {
        get => _name;
        set
        {
            var trimmed = (value ?? string.Empty).Trim();
            if (string.IsNullOrEmpty(trimmed) || trimmed.Length > 80)
                throw new ArgumentException("Template name must be between 1 and 80 characters.", nameof(value));
            _name = trimmed;
        }
    }

    public string? Description { get; set; }
    public int Version { get; set; } = 1;
    public string Architecture { get; set; } = "linux/amd64";
    public string Provider { get; set; } = "agy";

    public string BaseImage { get; set; } = "local/awm-worker:v1";
    public string PackagesJson { get; set; } = "[]";

    public double CpuLimit { get; set; } = 2.0;
    public long MemoryMiB { get; set; } = 4096;
    public long? DiskMiB { get; set; }
    public string LinuxUser { get; set; } = "worker";
    public string Shell { get; set; } = "/bin/bash";
    public string RestartPolicy { get; set; } = "unless-stopped";
    public string HealthProbeCommand { get; set; } = "/opt/awm/worker self-check";

    public string WorkspacePath { get; set; } = "/workspace";
    public string AuthStrategy { get; set; } = "PersistentHomeVolume";
    public string? CacheStrategy { get; set; }

    public string DefaultEnvJson { get; set; } = "{}";
    public string SecretRefsJson { get; set; } = "[]";

    public bool SshEnabled { get; set; } = true;
    public string SshUsername { get; set; } = "worker";
    public string NetworkName { get; set; } = "ai-workers";
    public int SshInternalPort { get; set; } = 2222;
    public bool BindHostLoopback { get; set; } = true;
    public string SshPublicKeysJson { get; set; } = "[]";

    public bool IsSeed { get; set; }
    public bool IsArchived { get; set; }
    public long CreatedAtUtc { get; set; } = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
    public long UpdatedAtUtc { get; set; } = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
}

public class WorkerOperation
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid? WorkerId { get; set; }
    public string InstallationId { get; set; } = string.Empty;
    public string Action { get; set; } = string.Empty;
    public string IdempotencyKey { get; set; } = string.Empty;
    public string RequestFingerprint { get; set; } = string.Empty;
    public string ProgressStep { get; set; } = string.Empty;
    public string State { get; set; } = "Pending";
    public int Revision { get; set; } = 1;
    public long CreatedAtUtc { get; set; } = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
    public long? CompletedAtUtc { get; set; }
    public string? SafeFailureCode { get; set; }
    public string? SafeFailureDetail { get; set; }
}

public class WorkerClaim
{
    public Guid WorkerId { get; set; }
    public string OwnerKind { get; set; } = string.Empty;
    public Guid OwnerId { get; set; }
    public long AcquiredAtUtc { get; set; } = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
    public long? HeartbeatAtUtc { get; set; }
}
