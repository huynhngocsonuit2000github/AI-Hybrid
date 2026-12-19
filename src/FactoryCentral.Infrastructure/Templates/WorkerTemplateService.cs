using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using FactoryCentral.Infrastructure.Persistence;
using FactoryCentral.Infrastructure.Workers;
using FactoryCentral.Infrastructure.Docker;
using FactoryCentral.Infrastructure.Workspace;
using FactoryCentral.Domain.Workers;
using FactoryCentral.Infrastructure.Security;

namespace FactoryCentral.Infrastructure.Templates;

public record CreateTemplateRequest(
    string Name,
    string? Description = null,
    string? Architecture = "linux/amd64",
    string? Provider = "agy",
    string? BaseImage = null,
    string[]? Packages = null,
    double CpuLimit = 2.0,
    long MemoryMiB = 4096,
    long? DiskMiB = null,
    string? LinuxUser = "worker",
    string? Shell = "/bin/bash",
    string? RestartPolicy = "unless-stopped",
    string? HealthProbeCommand = "/opt/awm/worker self-check",
    string? WorkspacePath = "/workspace",
    string? AuthStrategy = "PersistentHomeVolume",
    string? CacheStrategy = null,
    Dictionary<string, string>? DefaultEnv = null,
    string[]? SecretRefs = null,
    bool SshEnabled = true,
    string? SshUsername = "worker",
    string? NetworkName = "ai-workers",
    int SshInternalPort = 2222,
    bool BindHostLoopback = true,
    string[]? SshPublicKeys = null
);

public record UpdateTemplateRequest(
    string? Name = null,
    string? Description = null,
    string? Architecture = null,
    string? Provider = null,
    string? BaseImage = null,
    string[]? Packages = null,
    double? CpuLimit = null,
    long? MemoryMiB = null,
    long? DiskMiB = null,
    string? LinuxUser = null,
    string? Shell = null,
    string? RestartPolicy = null,
    string? HealthProbeCommand = null,
    string? WorkspacePath = null,
    string? AuthStrategy = null,
    string? CacheStrategy = null,
    Dictionary<string, string>? DefaultEnv = null,
    string[]? SecretRefs = null,
    bool? SshEnabled = null,
    string? SshUsername = null,
    string? NetworkName = null,
    int? SshInternalPort = null,
    bool? BindHostLoopback = null,
    string[]? SshPublicKeys = null
);

public record WorkerTemplateDto(
    Guid Id,
    string Name,
    string? Description,
    int Version,
    string Architecture,
    string Provider,
    string BaseImage,
    string ResolvedImage,
    bool BaseImageAvailable,
    string[] Packages,
    double CpuLimit,
    long MemoryMiB,
    long? DiskMiB,
    string LinuxUser,
    string Shell,
    string RestartPolicy,
    string HealthProbeCommand,
    string WorkspacePath,
    string AuthStrategy,
    string? CacheStrategy,
    Dictionary<string, string> DefaultEnv,
    string[] SecretRefs,
    bool SshEnabled,
    string SshUsername,
    string NetworkName,
    int SshInternalPort,
    bool BindHostLoopback,
    string[] SshPublicKeys,
    bool IsSeed,
    int UsageCount,
    long CreatedAtUtc,
    long UpdatedAtUtc
);

public partial class WorkerTemplateService
{
    private readonly FactoryCentralDbContext _db;
    private readonly EngineClient _docker;

    [GeneratedRegex(@"^[A-Za-z0-9][A-Za-z0-9_.\-]{0,63}$", RegexOptions.Compiled)]
    private static partial Regex NetworkNameRegex();

    private static readonly HashSet<string> AllowedArchitectures = new(StringComparer.OrdinalIgnoreCase)
    {
        "linux/amd64",
        "linux/arm64"
    };

    private static readonly HashSet<string> AllowedRestartPolicies = new(StringComparer.OrdinalIgnoreCase)
    {
        "unless-stopped",
        "always",
        "on-failure",
        "no"
    };

    private static readonly HashSet<string> AllowedShells = new(StringComparer.Ordinal)
    {
        "/bin/bash",
        "/bin/sh"
    };

    private static readonly HashSet<string> AllowedProviders = new(StringComparer.OrdinalIgnoreCase)
    {
        "agy",
        "codex"
    };

    public WorkerTemplateService(FactoryCentralDbContext db, EngineClient docker)
    {
        _db = db;
        _docker = docker;
    }

    public async Task SeedDefaultsAsync(string baseWorkerImage, CancellationToken ct = default)
    {
        var existingNames = (await _db.WorkerTemplates
            .AsNoTracking()
            .Select(t => t.Name)
            .ToListAsync(ct))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var toAdd = new List<WorkerTemplate>();

        if (!existingNames.Contains("AGY Developer"))
        {
            toAdd.Add(new WorkerTemplate
            {
                Id = Guid.Parse("11111111-1111-4111-8111-111111111101"),
                Name = "AGY Developer",
                Description = "Persistent AI coding container with Antigravity CLI, Git utilities, and non-root OpenSSH access for Runner connections.",
                Version = 1,
                Architecture = "linux/amd64",
                Provider = "agy",
                BaseImage = baseWorkerImage,
                PackagesJson = JsonSerializer.Serialize(new[] { "agy", "git", "openssh", "chromium" }),
                CpuLimit = 2.0,
                MemoryMiB = 4096,
                LinuxUser = "worker",
                Shell = "/bin/bash",
                RestartPolicy = "unless-stopped",
                HealthProbeCommand = "/opt/awm/worker self-check",
                WorkspacePath = "/workspace",
                AuthStrategy = "PersistentHomeVolume",
                DefaultEnvJson = "{}",
                SecretRefsJson = "[]",
                SshEnabled = true,
                SshUsername = "worker",
                NetworkName = "ai-workers",
                SshInternalPort = 2222,
                BindHostLoopback = true,
                SshPublicKeysJson = "[]",
                IsSeed = true,
                IsArchived = false,
                CreatedAtUtc = now,
                UpdatedAtUtc = now
            });
        }

        if (!existingNames.Contains("Codex Developer"))
        {
            toAdd.Add(new WorkerTemplate
            {
                Id = Guid.Parse("11111111-1111-4111-8111-111111111102"),
                Name = "Codex Developer",
                Description = "Persistent AI coding container with OpenAI Codex CLI, Node.js 22, Git utilities, and non-root OpenSSH access.",
                Version = 1,
                Architecture = "linux/amd64",
                Provider = "codex",
                BaseImage = baseWorkerImage,
                PackagesJson = JsonSerializer.Serialize(new[] { "codex", "git", "nodejs", "openssh", "chromium" }),
                CpuLimit = 2.0,
                MemoryMiB = 4096,
                LinuxUser = "worker",
                Shell = "/bin/bash",
                RestartPolicy = "unless-stopped",
                HealthProbeCommand = "/opt/awm/worker self-check",
                WorkspacePath = "/workspace",
                AuthStrategy = "PersistentHomeVolume",
                DefaultEnvJson = "{}",
                SecretRefsJson = "[]",
                SshEnabled = true,
                SshUsername = "worker",
                NetworkName = "ai-workers",
                SshInternalPort = 2222,
                BindHostLoopback = true,
                SshPublicKeysJson = "[]",
                IsSeed = true,
                IsArchived = false,
                CreatedAtUtc = now,
                UpdatedAtUtc = now
            });
        }

        if (toAdd.Count > 0)
        {
            _db.WorkerTemplates.AddRange(toAdd);
            await _db.SaveChangesAsync(ct);
        }
    }

    public async Task<List<WorkerTemplateDto>> ListTemplatesAsync(string defaultBaseImage, CancellationToken ct = default, bool includeArchived = false)
    {
        var query = _db.WorkerTemplates.AsNoTracking();
        if (!includeArchived)
            query = query.Where(t => !t.IsArchived);

        var templates = await query
            .OrderByDescending(t => t.IsSeed)
            .ThenBy(t => t.Name)
            .ToListAsync(ct);

        var usageCounts = await _db.Workers
            .AsNoTracking()
            .Where(w => !w.IsDeleted && w.TemplateId.HasValue)
            .GroupBy(w => w.TemplateId!.Value)
            .ToDictionaryAsync(g => g.Key, g => g.Count(), ct);

        var imageCache = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        var dtos = new List<WorkerTemplateDto>(templates.Count);

        foreach (var t in templates)
        {
            var baseImg = string.IsNullOrWhiteSpace(t.BaseImage) ? defaultBaseImage : t.BaseImage;
            if (!imageCache.TryGetValue(baseImg, out var available))
            {
                try
                {
                    using var inspectCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    inspectCts.CancelAfter(TimeSpan.FromSeconds(2));
                    available = await _docker.InspectImageAsync(baseImg, inspectCts.Token) != null;
                }
                catch
                {
                    available = false;
                }
                imageCache[baseImg] = available;
            }

            dtos.Add(ToDto(t, defaultBaseImage, available, usageCounts.GetValueOrDefault(t.Id, 0)));
        }

        return dtos;
    }

    public async Task<WorkerTemplateDto?> GetTemplateAsync(Guid id, string defaultBaseImage, CancellationToken ct = default)
    {
        var t = await _db.WorkerTemplates.AsNoTracking().FirstOrDefaultAsync(x => x.Id == id && !x.IsArchived, ct);
        if (t == null) return null;

        var usageCount = await _db.Workers.AsNoTracking().CountAsync(w => !w.IsDeleted && w.TemplateId == id, ct);
        bool available;
        try
        {
            using var inspectCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            inspectCts.CancelAfter(TimeSpan.FromSeconds(2));
            available = await _docker.InspectImageAsync(string.IsNullOrWhiteSpace(t.BaseImage) ? defaultBaseImage : t.BaseImage, inspectCts.Token) != null;
        }
        catch
        {
            available = false;
        }

        return ToDto(t, defaultBaseImage, available, usageCount);
    }

    public async Task<WorkerTemplateDto> CreateTemplateAsync(CreateTemplateRequest req, string defaultBaseImage, CancellationToken ct = default)
    {
        var name = (req.Name ?? string.Empty).Trim();
        if (string.IsNullOrEmpty(name) || name.Length > 80)
        {
            throw new ArgumentException("Template name must be between 1 and 80 characters.");
        }

        var exists = await _db.WorkerTemplates.AsNoTracking().AnyAsync(t => !t.IsArchived && t.Name == name, ct);
        if (exists)
        {
            throw new InvalidOperationException($"An active template named '{name}' already exists.");
        }

        var packages = WorkerPackageCatalog.NormalizeAndResolve(req.Packages);
        var provider = ValidateProvider(req.Provider ?? "agy");
        var arch = ValidateArchitecture(req.Architecture ?? "linux/amd64");
        var restart = ValidateRestartPolicy(req.RestartPolicy ?? "unless-stopped");
        var shell = ValidateShell(req.Shell ?? "/bin/bash");
        var cpu = ValidateCpu(req.CpuLimit);
        var mem = ValidateMemory(req.MemoryMiB);
        var env = PathSafetyValidator.ValidateNonSecretEnvironment(req.DefaultEnv);
        var secretRefs = PathSafetyValidator.ValidateSecretRefs(req.SecretRefs);
        var sshKeys = PathSafetyValidator.ValidateSshPublicKeys(req.SshPublicKeys);
        var sshUser = ValidateLinuxUser(req.SshUsername ?? req.LinuxUser ?? "worker");
        var netName = ValidateNetworkName(req.NetworkName ?? "ai-workers");
        var sshPort = ValidateSshPort(req.SshInternalPort);
        var baseImg = string.IsNullOrWhiteSpace(req.BaseImage) ? defaultBaseImage : req.BaseImage.Trim();

        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var entity = new WorkerTemplate
        {
            Id = Guid.NewGuid(),
            Name = name,
            Description = req.Description?.Trim(),
            Version = 1,
            Architecture = arch,
            Provider = provider,
            BaseImage = baseImg,
            PackagesJson = JsonSerializer.Serialize(packages),
            CpuLimit = cpu,
            MemoryMiB = mem,
            DiskMiB = req.DiskMiB,
            LinuxUser = ValidateLinuxUser(req.LinuxUser ?? "worker"),
            Shell = shell,
            RestartPolicy = restart,
            HealthProbeCommand = string.IsNullOrWhiteSpace(req.HealthProbeCommand) ? "/opt/awm/worker self-check" : req.HealthProbeCommand.Trim(),
            WorkspacePath = "/workspace",
            AuthStrategy = "PersistentHomeVolume",
            CacheStrategy = req.CacheStrategy?.Trim(),
            DefaultEnvJson = JsonSerializer.Serialize(env),
            SecretRefsJson = JsonSerializer.Serialize(secretRefs),
            SshEnabled = req.SshEnabled,
            SshUsername = sshUser,
            NetworkName = netName,
            SshInternalPort = sshPort,
            BindHostLoopback = req.BindHostLoopback,
            SshPublicKeysJson = JsonSerializer.Serialize(sshKeys),
            IsSeed = false,
            IsArchived = false,
            CreatedAtUtc = now,
            UpdatedAtUtc = now
        };

        _db.WorkerTemplates.Add(entity);
        await _db.SaveChangesAsync(ct);

        return (await GetTemplateAsync(entity.Id, defaultBaseImage, ct))!;
    }

    public async Task<WorkerTemplateDto> UpdateTemplateAsync(Guid id, UpdateTemplateRequest req, string defaultBaseImage, CancellationToken ct = default)
    {
        var entity = await _db.WorkerTemplates.FirstOrDefaultAsync(t => t.Id == id && !t.IsArchived, ct);
        if (entity == null)
        {
            throw new KeyNotFoundException($"Template {id} not found.");
        }

        if (!string.IsNullOrWhiteSpace(req.Name))
        {
            var newName = req.Name.Trim();
            if (!string.Equals(newName, entity.Name, StringComparison.OrdinalIgnoreCase))
            {
                var dup = await _db.WorkerTemplates.AsNoTracking().AnyAsync(t => !t.IsArchived && t.Id != id && t.Name == newName, ct);
                if (dup)
                {
                    throw new InvalidOperationException($"An active template named '{newName}' already exists.");
                }
            }
            entity.Name = newName;
        }

        if (req.Description != null) entity.Description = req.Description.Trim();
        if (!string.IsNullOrWhiteSpace(req.Architecture)) entity.Architecture = ValidateArchitecture(req.Architecture);
        if (!string.IsNullOrWhiteSpace(req.Provider)) entity.Provider = ValidateProvider(req.Provider);
        if (!string.IsNullOrWhiteSpace(req.BaseImage)) entity.BaseImage = req.BaseImage.Trim();
        if (req.Packages != null) entity.PackagesJson = JsonSerializer.Serialize(WorkerPackageCatalog.NormalizeAndResolve(req.Packages));
        if (req.CpuLimit.HasValue) entity.CpuLimit = ValidateCpu(req.CpuLimit.Value);
        if (req.MemoryMiB.HasValue) entity.MemoryMiB = ValidateMemory(req.MemoryMiB.Value);
        if (req.DiskMiB.HasValue) entity.DiskMiB = req.DiskMiB.Value > 0 ? req.DiskMiB.Value : null;
        if (!string.IsNullOrWhiteSpace(req.LinuxUser)) entity.LinuxUser = ValidateLinuxUser(req.LinuxUser);
        if (!string.IsNullOrWhiteSpace(req.Shell)) entity.Shell = ValidateShell(req.Shell);
        if (!string.IsNullOrWhiteSpace(req.RestartPolicy)) entity.RestartPolicy = ValidateRestartPolicy(req.RestartPolicy);
        if (!string.IsNullOrWhiteSpace(req.HealthProbeCommand)) entity.HealthProbeCommand = req.HealthProbeCommand.Trim();
        if (req.CacheStrategy != null) entity.CacheStrategy = string.IsNullOrWhiteSpace(req.CacheStrategy) ? null : req.CacheStrategy.Trim();
        if (req.DefaultEnv != null) entity.DefaultEnvJson = JsonSerializer.Serialize(PathSafetyValidator.ValidateNonSecretEnvironment(req.DefaultEnv));
        if (req.SecretRefs != null) entity.SecretRefsJson = JsonSerializer.Serialize(PathSafetyValidator.ValidateSecretRefs(req.SecretRefs));
        if (req.SshEnabled.HasValue) entity.SshEnabled = req.SshEnabled.Value;
        if (!string.IsNullOrWhiteSpace(req.SshUsername)) entity.SshUsername = ValidateLinuxUser(req.SshUsername);
        if (!string.IsNullOrWhiteSpace(req.NetworkName)) entity.NetworkName = ValidateNetworkName(req.NetworkName);
        if (req.SshInternalPort.HasValue) entity.SshInternalPort = ValidateSshPort(req.SshInternalPort.Value);
        if (req.BindHostLoopback.HasValue) entity.BindHostLoopback = req.BindHostLoopback.Value;
        if (req.SshPublicKeys != null) entity.SshPublicKeysJson = JsonSerializer.Serialize(PathSafetyValidator.ValidateSshPublicKeys(req.SshPublicKeys));

        // Bump template revision; existing provisioned workers keep their own ResolvedConfigSnapshotJson untouched.
        entity.Version++;
        entity.UpdatedAtUtc = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        await _db.SaveChangesAsync(ct);

        return (await GetTemplateAsync(id, defaultBaseImage, ct))!;
    }

    public async Task<WorkerTemplateDto> DuplicateTemplateAsync(Guid id, string? customName, string defaultBaseImage, CancellationToken ct = default)
    {
        var source = await _db.WorkerTemplates.AsNoTracking().FirstOrDefaultAsync(t => t.Id == id && !t.IsArchived, ct);
        if (source == null)
        {
            throw new KeyNotFoundException($"Template {id} not found.");
        }

        var candidateBase = string.IsNullOrWhiteSpace(customName) ? $"{source.Name} Copy" : customName.Trim();
        var name = candidateBase;
        var suffix = 2;
        while (await _db.WorkerTemplates.AsNoTracking().AnyAsync(t => !t.IsArchived && t.Name == name, ct))
        {
            name = $"{candidateBase} ({suffix++})";
        }

        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var copy = new WorkerTemplate
        {
            Id = Guid.NewGuid(),
            Name = name.Length > 80 ? name[..80] : name,
            Description = source.Description,
            Version = 1,
            Architecture = source.Architecture,
            Provider = source.Provider,
            BaseImage = source.BaseImage,
            PackagesJson = source.PackagesJson,
            CpuLimit = source.CpuLimit,
            MemoryMiB = source.MemoryMiB,
            DiskMiB = source.DiskMiB,
            LinuxUser = source.LinuxUser,
            Shell = source.Shell,
            RestartPolicy = source.RestartPolicy,
            HealthProbeCommand = source.HealthProbeCommand,
            WorkspacePath = source.WorkspacePath,
            AuthStrategy = source.AuthStrategy,
            CacheStrategy = source.CacheStrategy,
            DefaultEnvJson = source.DefaultEnvJson,
            SecretRefsJson = source.SecretRefsJson,
            SshEnabled = source.SshEnabled,
            SshUsername = source.SshUsername,
            NetworkName = source.NetworkName,
            SshInternalPort = source.SshInternalPort,
            BindHostLoopback = source.BindHostLoopback,
            SshPublicKeysJson = source.SshPublicKeysJson,
            IsSeed = false,
            IsArchived = false,
            CreatedAtUtc = now,
            UpdatedAtUtc = now
        };

        _db.WorkerTemplates.Add(copy);
        await _db.SaveChangesAsync(ct);

        return (await GetTemplateAsync(copy.Id, defaultBaseImage, ct))!;
    }

    public async Task DeleteTemplateAsync(Guid id, CancellationToken ct = default)
    {
        var entity = await _db.WorkerTemplates.FirstOrDefaultAsync(t => t.Id == id && !t.IsArchived, ct);
        if (entity == null)
        {
            throw new KeyNotFoundException($"Template {id} not found.");
        }

        // Archive/delete template metadata ONLY — never modifies or tears down existing workers provisioned from it.
        entity.IsArchived = true;
        entity.UpdatedAtUtc = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        await _db.SaveChangesAsync(ct);
    }

    public static WorkerTemplateDto ToDto(WorkerTemplate t, string defaultBaseImage, bool baseImageAvailable, int usageCount)
    {
        var packages = DeserializeStringArray(t.PackagesJson);
        var baseImg = string.IsNullOrWhiteSpace(t.BaseImage) ? defaultBaseImage : t.BaseImage;
        var resolvedImage = WorkerPackageCatalog.ComputeImageTag(baseImg, packages);
        var env = DeserializeEnv(t.DefaultEnvJson);
        var refs = DeserializeStringArray(t.SecretRefsJson);
        var keys = DeserializeStringArray(t.SshPublicKeysJson);

        return new WorkerTemplateDto(
            Id: t.Id,
            Name: t.Name,
            Description: t.Description,
            Version: t.Version,
            Architecture: t.Architecture,
            Provider: t.Provider,
            BaseImage: baseImg,
            ResolvedImage: resolvedImage,
            BaseImageAvailable: baseImageAvailable,
            Packages: packages,
            CpuLimit: t.CpuLimit,
            MemoryMiB: t.MemoryMiB,
            DiskMiB: t.DiskMiB,
            LinuxUser: t.LinuxUser,
            Shell: t.Shell,
            RestartPolicy: t.RestartPolicy,
            HealthProbeCommand: t.HealthProbeCommand,
            WorkspacePath: t.WorkspacePath,
            AuthStrategy: t.AuthStrategy,
            CacheStrategy: t.CacheStrategy,
            DefaultEnv: env,
            SecretRefs: refs,
            SshEnabled: t.SshEnabled,
            SshUsername: t.SshUsername,
            NetworkName: t.NetworkName,
            SshInternalPort: t.SshInternalPort,
            BindHostLoopback: t.BindHostLoopback,
            SshPublicKeys: keys,
            IsSeed: t.IsSeed,
            UsageCount: usageCount,
            CreatedAtUtc: t.CreatedAtUtc,
            UpdatedAtUtc: t.UpdatedAtUtc
        );
    }

    public static string[] DeserializeStringArray(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return Array.Empty<string>();
        try { return JsonSerializer.Deserialize<string[]>(json) ?? Array.Empty<string>(); }
        catch { return Array.Empty<string>(); }
    }

    public static Dictionary<string, string> DeserializeEnv(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return new Dictionary<string, string>();
        try { return JsonSerializer.Deserialize<Dictionary<string, string>>(json) ?? new Dictionary<string, string>(); }
        catch { return new Dictionary<string, string>(); }
    }

    private static string ValidateProvider(string provider)
    {
        var p = provider.Trim().ToLowerInvariant();
        if (!AllowedProviders.Contains(p))
            throw new ArgumentException($"Unsupported provider '{provider}'. Allowed: agy, codex.");
        return p;
    }

    private static string ValidateArchitecture(string arch)
    {
        var a = arch.Trim().ToLowerInvariant();
        if (!AllowedArchitectures.Contains(a))
            throw new ArgumentException($"Unsupported architecture '{arch}'. Allowed: linux/amd64, linux/arm64.");
        return a;
    }

    private static string ValidateRestartPolicy(string policy)
    {
        var rp = policy.Trim().ToLowerInvariant();
        if (!AllowedRestartPolicies.Contains(rp))
            throw new ArgumentException($"Unsupported restart policy '{policy}'.");
        return rp;
    }

    private static string ValidateShell(string shell)
    {
        var s = shell.Trim();
        if (!AllowedShells.Contains(s))
            throw new ArgumentException("Shell must be '/bin/bash' or '/bin/sh'.");
        return s;
    }

    private static double ValidateCpu(double cpu)
    {
        if (cpu < 0.1 || cpu > 32.0)
            throw new ArgumentException("CPU limit must be between 0.1 and 32.0 vCPU.");
        return cpu;
    }

    private static long ValidateMemory(long memMiB)
    {
        if (memMiB < 256 || memMiB > 262144)
            throw new ArgumentException("Memory limit must be between 256 MiB and 262144 MiB.");
        return memMiB;
    }

    private static string ValidateLinuxUser(string user)
    {
        var u = user.Trim();
        if (!string.Equals(u, "worker", StringComparison.Ordinal))
            throw new ArgumentException("Non-root worker containers must use Linux user 'worker'.");
        return u;
    }

    private static string ValidateNetworkName(string name)
    {
        var n = name.Trim();
        if (!NetworkNameRegex().IsMatch(n))
            throw new ArgumentException("Invalid Docker network name.");
        return n;
    }

    private static int ValidateSshPort(int port)
    {
        if (port != 22 && (port < 1024 || port > 65535))
            throw new ArgumentException("SSH internal port must be 22 or an unprivileged port (1024-65535). Recommended: 2222.");
        return port;
    }
}
