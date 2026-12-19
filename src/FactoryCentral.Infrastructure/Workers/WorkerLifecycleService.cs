using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using FactoryCentral.Infrastructure.Connectivity;
using FactoryCentral.Infrastructure.Persistence;
using FactoryCentral.Infrastructure.Workers;
using FactoryCentral.Infrastructure.Docker;
using FactoryCentral.Infrastructure.Templates;
using FactoryCentral.Infrastructure.Workspace;
using FactoryCentral.Domain.System;
using FactoryCentral.Domain.Workers;
using FactoryCentral.Infrastructure.Security;

namespace FactoryCentral.Infrastructure.Workers;

public record CreateWorkerRequest(
    string DisplayName,
    Guid? TemplateId = null,
    string? Provider = null,
    double? CpuLimit = null,
    long? MemoryMiB = null,
    string[]? Packages = null,
    Dictionary<string, string>? Environment = null,
    string[]? SecretRefs = null,
    bool? SshEnabled = null,
    string? NetworkName = null,
    string? NetworkAlias = null,
    int? SshHostPort = null,
    bool? BindHostLoopback = null,
    string[]? SshAuthorizedKeys = null,
    string? RestartPolicy = null,
    string? Shell = null
);

public record RecreateWorkerRequest(
    bool Confirm = false,
    bool? SshEnabled = null,
    string? NetworkName = null,
    string? NetworkAlias = null,
    int? SshHostPort = null,
    bool? BindHostLoopback = null,
    string[]? SshAuthorizedKeys = null,
    string[]? Packages = null,
    double? CpuLimit = null,
    long? MemoryMiB = null,
    Dictionary<string, string>? Environment = null,
    string[]? SecretRefs = null,
    string? RestartPolicy = null
);

public record InstallPackagesRequest(string[] Packages);

public record PatchWorkerRequest(
    string? DisplayName,
    double? CpuLimit,
    long? MemoryMiB
);

public record AcceptedOperationResult(
    Guid WorkerId,
    Guid OperationId,
    string State
);

public record WorkerConfigPreviewDto(
    string DisplayName,
    Guid? TemplateId,
    string? TemplateName,
    int? TemplateVersion,
    string Provider,
    string BaseImage,
    string ResolvedImage,
    bool ImageCached,
    string[] Packages,
    double CpuLimit,
    long MemoryMiB,
    string LinuxUser,
    string Shell,
    string RestartPolicy,
    string NetworkName,
    string NetworkAlias,
    bool SshEnabled,
    string SshUsername,
    int SshInternalPort,
    string? HostBindAddress,
    int? SshHostPort,
    bool PortCollisionDetected,
    Dictionary<string, string> Environment,
    string[] SecretRefs,
    int AuthorizedKeysCount,
    string[] ValidationWarnings
);

public partial class WorkerLifecycleService
{
    private readonly FactoryCentralDbContext _dbContext;
    private readonly EngineClient _dockerClient;
    private readonly WorkerClaimStore _claimStore;
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly IConfiguration _configuration;
    private readonly ManagedSshKeyService _managedSshKeys;
    private readonly ILogger<WorkerLifecycleService> _logger;

    private static readonly HashSet<string> AllowedRestartPolicies = new(StringComparer.OrdinalIgnoreCase)
    {
        "unless-stopped", "always", "on-failure", "no"
    };

    private static readonly HashSet<string> AllowedProviders = new(StringComparer.OrdinalIgnoreCase)
    {
        "agy", "codex"
    };

    [GeneratedRegex(@"^[a-z0-9](?:[a-z0-9\-]{0,61}[a-z0-9])?$", RegexOptions.Compiled)]
    private static partial Regex AliasRegex();

    [GeneratedRegex(@"^[A-Za-z0-9][A-Za-z0-9_.\-]{0,63}$", RegexOptions.Compiled)]
    private static partial Regex NetworkNameRegex();

    public WorkerLifecycleService(
        FactoryCentralDbContext dbContext,
        EngineClient dockerClient,
        WorkerClaimStore claimStore,
        IServiceScopeFactory scopeFactory,
        IConfiguration configuration,
        ManagedSshKeyService managedSshKeys,
        ILogger<WorkerLifecycleService> logger)
    {
        _dbContext = dbContext;
        _dockerClient = dockerClient;
        _claimStore = claimStore;
        _scopeFactory = scopeFactory;
        _configuration = configuration;
        _managedSshKeys = managedSshKeys;
        _logger = logger;
    }

    public string GetBaseWorkerImage() =>
        _configuration["Manager:WorkerImage"] ?? "local/awm-worker:v1";

    public string GetDefaultWorkersNetwork() =>
        _configuration["Manager:Workers:NetworkName"] ?? "ai-workers";

    public async Task<WorkerConfigPreviewDto> PreviewCreateWorkerAsync(CreateWorkerRequest request, CancellationToken ct = default)
    {
        var resolved = await ResolveCreateSpecAsync(request, Guid.NewGuid(), allocatePort: true, ct);
        bool imageCached = false;
        try
        {
            imageCached = await _dockerClient.InspectImageAsync(resolved.ConfiguredImage, ct) != null;
        }
        catch { }

        return new WorkerConfigPreviewDto(
            DisplayName: resolved.DisplayName,
            TemplateId: resolved.TemplateId,
            TemplateName: resolved.TemplateName,
            TemplateVersion: resolved.TemplateVersion,
            Provider: resolved.Provider,
            BaseImage: resolved.BaseImage,
            ResolvedImage: resolved.ConfiguredImage,
            ImageCached: imageCached,
            Packages: resolved.Packages,
            CpuLimit: resolved.CpuLimit,
            MemoryMiB: resolved.MemoryMiB,
            LinuxUser: "worker",
            Shell: resolved.Shell,
            RestartPolicy: resolved.RestartPolicy,
            NetworkName: resolved.NetworkName,
            NetworkAlias: resolved.NetworkAlias,
            SshEnabled: resolved.SshEnabled,
            SshUsername: resolved.SshUsername,
            SshInternalPort: resolved.SshInternalPort,
            HostBindAddress: resolved.SshHostPort.HasValue ? (resolved.SshBindHost ?? "127.0.0.1") : null,
            SshHostPort: resolved.SshHostPort,
            PortCollisionDetected: resolved.PortCollision,
            Environment: resolved.Environment,
            SecretRefs: resolved.SecretRefs,
            AuthorizedKeysCount: resolved.SshAuthorizedKeys.Length,
            ValidationWarnings: resolved.Warnings.ToArray()
        );
    }

    public async Task<AcceptedOperationResult> CreateWorkerAsync(
        CreateWorkerRequest request,
        string idempotencyKey,
        CancellationToken ct = default)
    {
        var installationId = await GetOrCreateInstallationIdAsync(ct);

        var existingOp = await _dbContext.WorkerOperations
            .FirstOrDefaultAsync(o => o.InstallationId == installationId &&
                                      o.Action == "Create" &&
                                      o.IdempotencyKey == idempotencyKey, ct);
        if (existingOp != null && existingOp.WorkerId.HasValue)
        {
            return new AcceptedOperationResult(existingOp.WorkerId.Value, existingOp.Id, existingOp.State);
        }

        var workerId = Guid.NewGuid();
        var resolved = await ResolveCreateSpecAsync(request, workerId, allocatePort: true, ct);
        if (resolved.PortCollision)
        {
            throw new InvalidOperationException($"Requested SSH host port {request.SshHostPort} is already in use.");
        }

        var operationId = Guid.NewGuid();
        var snapshotObj = new
        {
            schemaVersion = "1.0",
            capturedAtUtc = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            templateId = resolved.TemplateId,
            templateName = resolved.TemplateName,
            templateVersion = resolved.TemplateVersion,
            provider = resolved.Provider,
            baseImage = resolved.BaseImage,
            configuredImage = resolved.ConfiguredImage,
            packages = resolved.Packages,
            cpuLimit = resolved.CpuLimit,
            memoryMiB = resolved.MemoryMiB,
            linuxUser = "worker",
            shell = resolved.Shell,
            restartPolicy = resolved.RestartPolicy,
            networkName = resolved.NetworkName,
            networkAlias = resolved.NetworkAlias,
            sshEnabled = resolved.SshEnabled,
            sshUsername = resolved.SshUsername,
            sshInternalPort = resolved.SshInternalPort,
            sshHostPort = resolved.SshHostPort,
            sshBindHost = resolved.SshBindHost
        };

        string? managedPrivateKeyProtected = null;
        var effectiveAuthorizedKeys = resolved.SshAuthorizedKeys;
        if (resolved.SshEnabled && effectiveAuthorizedKeys.Length == 0)
        {
            var generated = await _managedSshKeys.GenerateKeyPairAsync(workerId, ct);
            effectiveAuthorizedKeys = new[] { generated.PublicKey };
            managedPrivateKeyProtected = generated.ProtectedPrivateKey;
        }

        var worker = new Worker
        {
            Id = workerId,
            DisplayName = resolved.DisplayName,
            Provider = resolved.Provider,
            ConfiguredImage = resolved.ConfiguredImage,
            CpuNanoCpus = (long)(resolved.CpuLimit * 1_000_000_000L),
            MemoryBytes = resolved.MemoryMiB * 1024L * 1024L,
            RuntimeState = RuntimeState.Provisioning,
            DesiredRuntime = DesiredRuntime.Stopped,
            WorkspaceVolumeName = $"awm_ws_{workerId:N}",
            AuthVolumeName = $"awm_auth_{workerId:N}",
            TemplateId = resolved.TemplateId,
            TemplateName = resolved.TemplateName,
            TemplateVersion = resolved.TemplateVersion,
            ResolvedConfigSnapshotJson = JsonSerializer.Serialize(snapshotObj),
            LinuxUser = "worker",
            Shell = resolved.Shell,
            RestartPolicy = resolved.RestartPolicy,
            EnvironmentJson = JsonSerializer.Serialize(resolved.Environment),
            SecretRefsJson = JsonSerializer.Serialize(resolved.SecretRefs),
            NetworkMode = resolved.NetworkName,
            NetworkAlias = resolved.NetworkAlias,
            SshEnabled = resolved.SshEnabled,
            SshUsername = resolved.SshUsername,
            SshInternalPort = resolved.SshInternalPort,
            SshHostPort = resolved.SshHostPort,
            SshBindHost = resolved.SshHostPort.HasValue ? resolved.SshBindHost : null,
            SshAuthorizedKeysJson = JsonSerializer.Serialize(effectiveAuthorizedKeys),
            ManagedSshPrivateKeyProtected = managedPrivateKeyProtected
        };

        var operation = new WorkerOperation
        {
            Id = operationId,
            WorkerId = workerId,
            InstallationId = installationId,
            Action = "Create",
            IdempotencyKey = idempotencyKey,
            State = "Pending",
            ProgressStep = "Provisioning"
        };

        _dbContext.Workers.Add(worker);
        _dbContext.WorkerOperations.Add(operation);
        await _dbContext.SaveChangesAsync(ct);

        _ = Task.Run(async () =>
        {
            await ExecuteProvisioningAsync(workerId, operationId);
        });

        return new AcceptedOperationResult(workerId, operationId, "Pending");
    }

    public async Task<AcceptedOperationResult> StartWorkerAsync(
        Guid workerId,
        string idempotencyKey,
        CancellationToken ct = default)
    {
        var worker = await _dbContext.Workers.FindAsync(new object[] { workerId }, ct);
        if (worker == null || worker.IsDeleted)
        {
            throw new KeyNotFoundException($"Worker {workerId} not found.");
        }

        if (worker.RuntimeState == RuntimeState.Provisioning || string.IsNullOrEmpty(worker.ContainerId))
        {
            for (int i = 0; i < 60 && (string.IsNullOrEmpty(worker.ContainerId) || worker.RuntimeState == RuntimeState.Provisioning); i++)
            {
                await Task.Delay(500, ct);
                await _dbContext.Entry(worker).ReloadAsync(ct);
            }

            if (string.IsNullOrEmpty(worker.ContainerId))
            {
                throw new InvalidOperationException("Worker is still provisioning. Please try again shortly.");
            }
        }

        if (worker.RuntimeState == RuntimeState.Running)
        {
            return new AcceptedOperationResult(workerId, Guid.NewGuid(), "Succeeded");
        }

        var installationId = await GetOrCreateInstallationIdAsync(ct);
        var existingOp = await _dbContext.WorkerOperations
            .FirstOrDefaultAsync(o => o.InstallationId == installationId &&
                                      o.WorkerId == workerId &&
                                      o.Action == "Start" &&
                                      o.IdempotencyKey == idempotencyKey, ct);
        if (existingOp != null)
        {
            return new AcceptedOperationResult(workerId, existingOp.Id, existingOp.State);
        }

        var operationId = Guid.NewGuid();
        var operation = new WorkerOperation
        {
            Id = operationId,
            WorkerId = workerId,
            InstallationId = installationId,
            Action = "Start",
            IdempotencyKey = idempotencyKey,
            State = "Pending",
            ProgressStep = "Starting"
        };

        worker.RuntimeState = RuntimeState.Starting;
        worker.DesiredRuntime = DesiredRuntime.Running;
        _dbContext.WorkerOperations.Add(operation);
        await _dbContext.SaveChangesAsync(ct);

        _ = Task.Run(async () =>
        {
            using var scope = _scopeFactory.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<FactoryCentralDbContext>();
            var docker = scope.ServiceProvider.GetRequiredService<EngineClient>();
            var op = await db.WorkerOperations.FindAsync(operationId);
            var w = await db.Workers.FindAsync(workerId);

            try
            {
                if (string.IsNullOrEmpty(w?.ContainerId))
                {
                    for (int i = 0; i < 40 && string.IsNullOrEmpty(w?.ContainerId); i++)
                    {
                        await Task.Delay(500);
                        if (w != null) await db.Entry(w).ReloadAsync();
                    }
                }

                if (!string.IsNullOrEmpty(w?.ContainerId))
                {
                    await docker.StartContainerAsync(w.ContainerId);
                    if (w.SshEnabled)
                    {
                        await PostStartSyncSshAsync(docker, w);
                    }
                    w.RuntimeState = RuntimeState.Running;
                    w.LastHeartbeatUtc = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                    if (op != null) op.State = "Succeeded";
                }
                else
                {
                    if (w != null) w.RuntimeState = RuntimeState.Error;
                    if (op != null)
                    {
                        op.State = "Failed";
                        op.SafeFailureCode = "ContainerNotProvisioned";
                        op.SafeFailureDetail = "Worker container ID was null.";
                    }
                }
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to start worker container for {WorkerId}", workerId);
                if (w != null)
                {
                    w.RuntimeState = RuntimeState.Error;
                    w.ErrorDetail = ex.Message;
                }
                if (op != null)
                {
                    op.State = "Failed";
                    op.SafeFailureCode = "StartFailed";
                    op.SafeFailureDetail = ex.Message;
                }
            }
            finally
            {
                if (op != null) op.CompletedAtUtc = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                await db.SaveChangesAsync();
            }
        });

        return new AcceptedOperationResult(workerId, operationId, "Pending");
    }

    public async Task<AcceptedOperationResult> StopWorkerAsync(
        Guid workerId,
        string idempotencyKey,
        CancellationToken ct = default)
    {
        var worker = await _dbContext.Workers.FindAsync(new object[] { workerId }, ct);
        if (worker == null || worker.IsDeleted)
        {
            throw new KeyNotFoundException($"Worker {workerId} not found.");
        }

        if (worker.RuntimeState == RuntimeState.Stopped)
        {
            return new AcceptedOperationResult(workerId, Guid.NewGuid(), "Succeeded");
        }

        var installationId = await GetOrCreateInstallationIdAsync(ct);
        var operationId = Guid.NewGuid();
        var operation = new WorkerOperation
        {
            Id = operationId,
            WorkerId = workerId,
            InstallationId = installationId,
            Action = "Stop",
            IdempotencyKey = idempotencyKey,
            State = "Pending",
            ProgressStep = "Stopping"
        };

        worker.DesiredRuntime = DesiredRuntime.Stopped;
        _dbContext.WorkerOperations.Add(operation);
        await _dbContext.SaveChangesAsync(ct);

        _ = Task.Run(async () =>
        {
            using var scope = _scopeFactory.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<FactoryCentralDbContext>();
            var docker = scope.ServiceProvider.GetRequiredService<EngineClient>();
            var op = await db.WorkerOperations.FindAsync(operationId);
            var w = await db.Workers.FindAsync(workerId);

            try
            {
                if (w?.ContainerId != null)
                {
                    await docker.StopContainerAsync(w.ContainerId, 5);
                    w.RuntimeState = RuntimeState.Stopped;
                    if (op != null) op.State = "Succeeded";
                }
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to stop worker container for {WorkerId}", workerId);
                if (op != null)
                {
                    op.State = "Failed";
                    op.SafeFailureCode = "StopFailed";
                    op.SafeFailureDetail = ex.Message;
                }
            }
            finally
            {
                if (op != null) op.CompletedAtUtc = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                await db.SaveChangesAsync();
            }
        });

        return new AcceptedOperationResult(workerId, operationId, "Pending");
    }

    public async Task<AcceptedOperationResult> RestartWorkerAsync(
        Guid workerId,
        string idempotencyKey,
        CancellationToken ct = default)
    {
        var worker = await _dbContext.Workers.FindAsync(new object[] { workerId }, ct);
        if (worker == null || worker.IsDeleted)
        {
            throw new KeyNotFoundException($"Worker {workerId} not found.");
        }

        var installationId = await GetOrCreateInstallationIdAsync(ct);
        var operationId = Guid.NewGuid();
        var operation = new WorkerOperation
        {
            Id = operationId,
            WorkerId = workerId,
            InstallationId = installationId,
            Action = "Restart",
            IdempotencyKey = idempotencyKey,
            State = "Pending",
            ProgressStep = "Restarting"
        };

        worker.DesiredRuntime = DesiredRuntime.Running;
        worker.RuntimeState = RuntimeState.Starting;
        _dbContext.WorkerOperations.Add(operation);
        await _dbContext.SaveChangesAsync(ct);

        _ = Task.Run(async () =>
        {
            using var scope = _scopeFactory.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<FactoryCentralDbContext>();
            var docker = scope.ServiceProvider.GetRequiredService<EngineClient>();
            var op = await db.WorkerOperations.FindAsync(operationId);
            var w = await db.Workers.FindAsync(workerId);

            try
            {
                if (w?.ContainerId != null)
                {
                    await docker.RestartContainerAsync(w.ContainerId, 5);
                    var inspect = await docker.InspectContainerAsync(w.ContainerId);
                    if (inspect?.Running == true && w.SshEnabled)
                    {
                        await PostStartSyncSshAsync(docker, w);
                    }
                    w.RuntimeState = inspect?.Running == true ? RuntimeState.Running : RuntimeState.Error;
                    w.LastHeartbeatUtc = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                    if (op != null)
                    {
                        op.State = inspect?.Running == true ? "Succeeded" : "Failed";
                        if (inspect?.Running != true)
                        {
                            op.SafeFailureCode = "RestartDidNotStayRunning";
                            op.SafeFailureDetail = $"Container status after restart: {inspect?.Status ?? "unknown"}";
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to restart worker container for {WorkerId}", workerId);
                if (w != null) w.RuntimeState = RuntimeState.Error;
                if (op != null)
                {
                    op.State = "Failed";
                    op.SafeFailureCode = "RestartFailed";
                    op.SafeFailureDetail = ex.Message;
                }
            }
            finally
            {
                if (op != null) op.CompletedAtUtc = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                await db.SaveChangesAsync();
            }
        });

        return new AcceptedOperationResult(workerId, operationId, "Pending");
    }

    public async Task DeleteWorkerAsync(
        Guid workerId,
        string confirmId,
        string disposition,
        int? expectedRevision,
        CancellationToken ct = default)
    {
        if (confirmId != workerId.ToString())
        {
            throw new ArgumentException("confirmId must match worker ID.", nameof(confirmId));
        }

        var worker = await _dbContext.Workers.FindAsync(new object[] { workerId }, ct);
        if (worker == null || worker.IsDeleted)
        {
            throw new KeyNotFoundException($"Worker {workerId} not found.");
        }

        if (expectedRevision.HasValue && worker.Revision != expectedRevision.Value)
        {
            throw new InvalidOperationException($"Revision mismatch. Stored: {worker.Revision}, Expected: {expectedRevision.Value}");
        }

        var operationOwnerId = Guid.NewGuid();
        var acquired = await _claimStore.TryAcquireAsync(workerId, "Operation", operationOwnerId, ct);
        if (!acquired)
        {
            throw new InvalidOperationException("Worker is currently busy with another operation.");
        }

        try
        {
            worker.RuntimeState = RuntimeState.Deleting;
            await _dbContext.SaveChangesAsync(ct);

            if (!string.IsNullOrEmpty(worker.ContainerId))
            {
                try
                {
                    await _dockerClient.StopContainerAsync(worker.ContainerId, 2, ct);
                    await _dockerClient.DeleteContainerAsync(worker.ContainerId, ct);
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Failed to remove container {ContainerId} during deletion", worker.ContainerId);
                }
            }

            // Only remove legacy per-worker isolated network (never remove shared ai-workers network!)
            if (string.IsNullOrWhiteSpace(worker.NetworkMode) ||
                worker.NetworkMode.StartsWith("awm_net_", StringComparison.OrdinalIgnoreCase))
            {
                try
                {
                    await _dockerClient.DeleteNetworkAsync($"awm_net_{workerId:N}", ct);
                }
                catch { }
            }

            if (!string.IsNullOrEmpty(worker.AuthVolumeName))
            {
                try { await _dockerClient.DeleteVolumeAsync(worker.AuthVolumeName, ct); } catch { }
            }

            if (disposition.Equals("purge", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrEmpty(worker.WorkspaceVolumeName))
            {
                try { await _dockerClient.DeleteVolumeAsync(worker.WorkspaceVolumeName, ct); } catch { }
            }

            worker.IsDeleted = true;
            worker.SshHostPort = null;
            worker.DeletedAtUtc = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            worker.Revision++;
            await _dbContext.SaveChangesAsync(ct);
        }
        finally
        {
            await _claimStore.ReleaseAsync(workerId, operationOwnerId, ct);
        }
    }

    public async Task<Worker> PatchWorkerAsync(
        Guid workerId,
        PatchWorkerRequest request,
        int? expectedRevision,
        CancellationToken ct = default)
    {
        var worker = await _dbContext.Workers.FindAsync(new object[] { workerId }, ct);
        if (worker == null || worker.IsDeleted)
        {
            throw new KeyNotFoundException($"Worker {workerId} not found.");
        }

        if (expectedRevision.HasValue && worker.Revision != expectedRevision.Value)
        {
            throw new InvalidOperationException($"Revision mismatch. Stored: {worker.Revision}, Expected: {expectedRevision.Value}");
        }

        if (!string.IsNullOrWhiteSpace(request.DisplayName))
        {
            var trimmed = request.DisplayName.Trim();
            if (trimmed.Length > 80)
                throw new ArgumentException("Display name must be 80 characters or fewer.");
            var duplicate = await _dbContext.Workers.AsNoTracking()
                .AnyAsync(w => !w.IsDeleted && w.Id != workerId && w.DisplayName == trimmed, ct);
            if (duplicate)
                throw new InvalidOperationException($"Another active worker is already named '{trimmed}'.");

            worker.DisplayName = trimmed;

            var poolEntry = await _dbContext.WorkerPool.FirstOrDefaultAsync(p => p.WorkerId == workerId, ct);
            if (poolEntry is not null)
            {
                poolEntry.DisplayName = trimmed;
            }
        }

        if (request.CpuLimit.HasValue)
        {
            if (request.CpuLimit.Value < 0.1 || request.CpuLimit.Value > 32.0)
            {
                throw new ArgumentException("CPU limit must be between 0.1 and 32.0.");
            }
            worker.CpuNanoCpus = (long)(request.CpuLimit.Value * 1_000_000_000L);
        }

        if (request.MemoryMiB.HasValue)
        {
            if (request.MemoryMiB.Value < 256)
            {
                throw new ArgumentException("Memory must be at least 256 MiB.");
            }
            worker.MemoryBytes = request.MemoryMiB.Value * 1024L * 1024L;
        }

        worker.Revision++;
        await _dbContext.SaveChangesAsync(ct);
        return worker;
    }

    public async Task<object> PreviewRecreateWorkerAsync(Guid workerId, RecreateWorkerRequest req, CancellationToken ct = default)
    {
        var worker = await _dbContext.Workers.AsNoTracking().FirstOrDefaultAsync(w => w.Id == workerId && !w.IsDeleted, ct);
        if (worker == null) throw new KeyNotFoundException($"Worker {workerId} not found.");

        var baseImage = GetBaseWorkerImage();
        var currentPackages = WorkerPackageCatalog.ParseInstalledPackages(worker.ConfiguredImage, baseImage);
        var nextPackages = req.Packages != null
            ? WorkerPackageCatalog.NormalizeAndResolve(req.Packages)
            : currentPackages;

        var nextSsh = req.SshEnabled ?? worker.SshEnabled;
        if (nextSsh && !nextPackages.Contains("openssh", StringComparer.OrdinalIgnoreCase))
        {
            nextPackages = WorkerPackageCatalog.NormalizeAndResolve(nextPackages.Append("openssh"));
        }

        var nextImage = WorkerPackageCatalog.ComputeImageTag(baseImage, nextPackages);
        var nextNetwork = string.IsNullOrWhiteSpace(req.NetworkName)
            ? (string.IsNullOrWhiteSpace(worker.NetworkMode) ? GetDefaultWorkersNetwork() : worker.NetworkMode!)
            : ValidateNetworkName(req.NetworkName);
        var nextAlias = string.IsNullOrWhiteSpace(req.NetworkAlias)
            ? (string.IsNullOrWhiteSpace(worker.NetworkAlias) ? BuildNetworkAlias(worker.DisplayName, workerId) : worker.NetworkAlias!)
            : ValidateNetworkAlias(req.NetworkAlias);
        var nextCpu = req.CpuLimit ?? (worker.CpuNanoCpus / 1_000_000_000.0);
        var nextMem = req.MemoryMiB ?? (worker.MemoryBytes / (1024L * 1024L));
        var nextRestart = string.IsNullOrWhiteSpace(req.RestartPolicy) ? worker.RestartPolicy : ValidateRestartPolicy(req.RestartPolicy);

        var keepingOwnPort = worker.SshEnabled && worker.SshHostPort.HasValue &&
            (!req.SshHostPort.HasValue || req.SshHostPort.Value == worker.SshHostPort.Value);
        var (port, collision) = !nextSsh
            ? ((int?)null, false)
            : keepingOwnPort
                ? (worker.SshHostPort, false)
                : await ResolvePortCandidateAsync(req.SshHostPort ?? worker.SshHostPort, req.BindHostLoopback ?? true, excludeWorkerId: workerId, ct);

        return new
        {
            workerId,
            requiresContainerRecreation = true,
            preservesWorkspaceVolume = worker.WorkspaceVolumeName,
            preservesAuthVolume = worker.AuthVolumeName,
            current = new
            {
                image = worker.ConfiguredImage,
                packages = currentPackages,
                sshEnabled = worker.SshEnabled,
                networkName = worker.NetworkMode ?? $"awm_net_{worker.Id:N}",
                networkAlias = worker.NetworkAlias,
                sshHostPort = worker.SshHostPort,
                cpuLimit = worker.CpuNanoCpus / 1_000_000_000.0,
                memoryMiB = worker.MemoryBytes / (1024L * 1024L),
                restartPolicy = worker.RestartPolicy
            },
            proposed = new
            {
                image = nextImage,
                packages = nextPackages,
                sshEnabled = nextSsh,
                networkName = nextNetwork,
                networkAlias = nextAlias,
                sshHostPort = port,
                portCollision = collision,
                cpuLimit = nextCpu,
                memoryMiB = nextMem,
                restartPolicy = nextRestart
            }
        };
    }

    public async Task<AcceptedOperationResult> RecreateWorkerAsync(
        Guid workerId,
        RecreateWorkerRequest req,
        string idempotencyKey,
        CancellationToken ct = default)
    {
        if (!req.Confirm)
        {
            throw new ArgumentException("Explicit confirmation (confirm=true) is required before recreating a container.");
        }

        var worker = await _dbContext.Workers.FindAsync(new object[] { workerId }, ct);
        if (worker == null || worker.IsDeleted)
        {
            throw new KeyNotFoundException($"Worker {workerId} not found.");
        }

        var baseImage = GetBaseWorkerImage();
        var currentPackages = WorkerPackageCatalog.ParseInstalledPackages(worker.ConfiguredImage, baseImage);
        var nextPackages = req.Packages != null
            ? WorkerPackageCatalog.NormalizeAndResolve(req.Packages)
            : currentPackages;
        var nextSsh = req.SshEnabled ?? worker.SshEnabled;
        if (nextSsh && !nextPackages.Contains("openssh", StringComparer.OrdinalIgnoreCase))
        {
            nextPackages = WorkerPackageCatalog.NormalizeAndResolve(nextPackages.Append("openssh"));
        }

        var targetImage = WorkerPackageCatalog.ComputeImageTag(baseImage, nextPackages);
        var nextNetwork = string.IsNullOrWhiteSpace(req.NetworkName)
            ? (string.IsNullOrWhiteSpace(worker.NetworkMode) ? GetDefaultWorkersNetwork() : worker.NetworkMode!)
            : ValidateNetworkName(req.NetworkName);
        var nextAlias = string.IsNullOrWhiteSpace(req.NetworkAlias)
            ? (string.IsNullOrWhiteSpace(worker.NetworkAlias) ? BuildNetworkAlias(worker.DisplayName, workerId) : worker.NetworkAlias!)
            : ValidateNetworkAlias(req.NetworkAlias);

        var keepingOwnPort = worker.SshEnabled && worker.SshHostPort.HasValue &&
            (!req.SshHostPort.HasValue || req.SshHostPort.Value == worker.SshHostPort.Value);
        var (port, collision) = !nextSsh
            ? ((int?)null, false)
            : keepingOwnPort
                ? (worker.SshHostPort, false)
                : await ResolvePortCandidateAsync(req.SshHostPort ?? worker.SshHostPort, req.BindHostLoopback ?? true, excludeWorkerId: workerId, ct);
        if (collision)
        {
            throw new InvalidOperationException($"Requested SSH host port {req.SshHostPort} is already in use.");
        }

        if (req.CpuLimit.HasValue)
        {
            if (req.CpuLimit.Value < 0.1 || req.CpuLimit.Value > 32.0) throw new ArgumentException("CPU limit must be between 0.1 and 32.0.");
            worker.CpuNanoCpus = (long)(req.CpuLimit.Value * 1_000_000_000L);
        }
        if (req.MemoryMiB.HasValue)
        {
            if (req.MemoryMiB.Value < 256) throw new ArgumentException("Memory must be at least 256 MiB.");
            worker.MemoryBytes = req.MemoryMiB.Value * 1024L * 1024L;
        }
        if (req.Environment != null)
        {
            worker.EnvironmentJson = JsonSerializer.Serialize(PathSafetyValidator.ValidateNonSecretEnvironment(req.Environment));
        }
        if (req.SecretRefs != null)
        {
            worker.SecretRefsJson = JsonSerializer.Serialize(PathSafetyValidator.ValidateSecretRefs(req.SecretRefs));
        }
        var currentKeys = WorkerTemplateService.DeserializeStringArray(worker.SshAuthorizedKeysJson);
        IReadOnlyList<string> requestedKeys = req.SshAuthorizedKeys != null
            ? PathSafetyValidator.ValidateSshPublicKeys(req.SshAuthorizedKeys)
            : currentKeys;
        if (nextSsh && requestedKeys.Count == 0 && string.IsNullOrWhiteSpace(worker.ManagedSshPrivateKeyProtected))
        {
            var generated = await _managedSshKeys.GenerateKeyPairAsync(workerId, ct);
            requestedKeys = new[] { generated.PublicKey };
            worker.ManagedSshPrivateKeyProtected = generated.ProtectedPrivateKey;
        }
        if (req.SshAuthorizedKeys != null || (nextSsh && currentKeys.Length == 0 && requestedKeys.Count > 0))
        {
            worker.SshAuthorizedKeysJson = JsonSerializer.Serialize(requestedKeys);
        }
        if (!string.IsNullOrWhiteSpace(req.RestartPolicy))
        {
            worker.RestartPolicy = ValidateRestartPolicy(req.RestartPolicy);
        }

        worker.SshEnabled = nextSsh;
        worker.NetworkMode = nextNetwork;
        worker.NetworkAlias = nextAlias;
        worker.SshHostPort = port;
        worker.SshBindHost = port.HasValue ? "127.0.0.1" : null;
        worker.Revision++;

        var installationId = await GetOrCreateInstallationIdAsync(ct);
        var operationId = Guid.NewGuid();
        var operation = new WorkerOperation
        {
            Id = operationId,
            WorkerId = workerId,
            InstallationId = installationId,
            Action = "Recreate",
            IdempotencyKey = idempotencyKey,
            State = "Pending",
            ProgressStep = "Queued"
        };
        _dbContext.WorkerOperations.Add(operation);
        await _dbContext.SaveChangesAsync(ct);

        _ = Task.Run(async () =>
        {
            await ExecuteInstallPackagesAsync(workerId, operationId, baseImage, targetImage, nextPackages);
        });

        return new AcceptedOperationResult(workerId, operationId, "Pending");
    }

    public async Task<AcceptedOperationResult> InstallPackagesAsync(
        Guid workerId,
        string[]? requestedPackages,
        string idempotencyKey,
        CancellationToken ct = default)
    {
        var worker = await _dbContext.Workers.FindAsync(new object[] { workerId }, ct);
        if (worker == null || worker.IsDeleted)
        {
            throw new KeyNotFoundException($"Worker {workerId} not found.");
        }

        var normalizedNew = WorkerPackageCatalog.NormalizeAndResolve(requestedPackages);
        if (normalizedNew.Count == 0)
        {
            throw new ArgumentException("At least one package must be specified.", nameof(requestedPackages));
        }

        var installationId = await GetOrCreateInstallationIdAsync(ct);
        var existingOp = await _dbContext.WorkerOperations
            .FirstOrDefaultAsync(o => o.InstallationId == installationId &&
                                      o.WorkerId == workerId &&
                                      o.Action == "InstallPackages" &&
                                      o.IdempotencyKey == idempotencyKey, ct);
        if (existingOp != null)
        {
            return new AcceptedOperationResult(workerId, existingOp.Id, existingOp.State);
        }

        var baseImage = GetBaseWorkerImage();
        var currentPackages = WorkerPackageCatalog.ParseInstalledPackages(worker.ConfiguredImage, baseImage);
        var mergedPackages = WorkerPackageCatalog.NormalizeAndResolve(currentPackages.Concat(normalizedNew));
        var targetImage = WorkerPackageCatalog.ComputeImageTag(baseImage, mergedPackages);

        var operationId = Guid.NewGuid();
        var operation = new WorkerOperation
        {
            Id = operationId,
            WorkerId = workerId,
            InstallationId = installationId,
            Action = "InstallPackages",
            IdempotencyKey = idempotencyKey,
            State = "Pending",
            ProgressStep = "Queued"
        };

        _dbContext.WorkerOperations.Add(operation);
        await _dbContext.SaveChangesAsync(ct);

        _ = Task.Run(async () =>
        {
            await ExecuteInstallPackagesAsync(workerId, operationId, baseImage, targetImage, mergedPackages);
        });

        return new AcceptedOperationResult(workerId, operationId, "Pending");
    }

    private async Task ExecuteInstallPackagesAsync(
        Guid workerId,
        Guid operationId,
        string baseImage,
        string targetImage,
        IReadOnlyList<string> mergedPackages)
    {
        using var scope = _scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<FactoryCentralDbContext>();
        var docker = scope.ServiceProvider.GetRequiredService<EngineClient>();
        var claimStore = scope.ServiceProvider.GetRequiredService<WorkerClaimStore>();

        var operation = await db.WorkerOperations.FindAsync(operationId);
        var worker = await db.Workers.FindAsync(workerId);
        if (operation == null || worker == null) return;

        var claimOwnerId = Guid.NewGuid();
        var acquired = await claimStore.TryAcquireAsync(workerId, "Operation", claimOwnerId);
        if (!acquired)
        {
            operation.State = "Failed";
            operation.SafeFailureCode = "WorkerBusy";
            operation.SafeFailureDetail = "Worker is currently busy with another operation.";
            operation.CompletedAtUtc = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            await db.SaveChangesAsync();
            return;
        }

        try
        {
            operation.State = "Running";

            var existingImg = await docker.InspectImageAsync(targetImage);
            if (existingImg == null)
            {
                operation.ProgressStep = "BuildingImage";
                await db.SaveChangesAsync();

                var dockerfile = WorkerPackageCatalog.GenerateDockerfile(baseImage, mergedPackages);
                await docker.BuildImageFromDockerfileAsync(targetImage, dockerfile);
            }

            var wasRunning = worker.RuntimeState == RuntimeState.Running || worker.DesiredRuntime == DesiredRuntime.Running;
            if (!string.IsNullOrEmpty(worker.ContainerId))
            {
                try
                {
                    var inspectOld = await docker.InspectContainerAsync(worker.ContainerId);
                    if (inspectOld != null) wasRunning = inspectOld.Running;
                }
                catch { }
            }

            operation.ProgressStep = "RecreatingContainer";
            await db.SaveChangesAsync();

            if (!string.IsNullOrEmpty(worker.ContainerId))
            {
                try { await docker.StopContainerAsync(worker.ContainerId, 5); } catch { }
                await docker.DeleteContainerAsync(worker.ContainerId);
            }

            var labels = new Dictionary<string, string>
            {
                ["awm.installation"] = operation.InstallationId,
                ["awm.worker"] = workerId.ToString(),
                ["awm.role"] = "worker"
            };

            var netName = string.IsNullOrWhiteSpace(worker.NetworkMode) ? $"awm_net_{workerId:N}" : worker.NetworkMode!;
            var networkId = await docker.EnsureNetworkAsync(netName, labels);
            var containerName = $"awm_{workerId:N}";
            var aliases = !string.IsNullOrWhiteSpace(worker.NetworkAlias)
                ? new[] { worker.NetworkAlias, containerName }
                : new[] { containerName };

            var newContainerId = await docker.CreateContainerAsync(
                name: containerName,
                image: targetImage,
                cmd: new[] { "serve" },
                workspaceVolume: worker.WorkspaceVolumeName,
                authVolume: worker.AuthVolumeName,
                networkId: networkId,
                nanoCpus: worker.CpuNanoCpus,
                memoryBytes: worker.MemoryBytes,
                labels: labels,
                user: worker.SshEnabled ? "10001:10001" : null,
                env: BuildWorkerEnvArray(worker),
                exposedSshPort: worker.SshEnabled ? worker.SshInternalPort : null,
                hostSshPort: worker.SshEnabled ? worker.SshHostPort : null,
                bindHost: worker.SshBindHost ?? "127.0.0.1",
                networkAliases: netName.StartsWith("awm_net_", StringComparison.OrdinalIgnoreCase) ? null : aliases,
                restartPolicy: worker.RestartPolicy);

            worker.ContainerId = newContainerId;
            worker.ConfiguredImage = targetImage;

            var inspectNew = await docker.InspectContainerAsync(newContainerId);
            if (inspectNew != null)
            {
                worker.ObservedImageId = inspectNew.Image;
            }

            if (wasRunning)
            {
                operation.ProgressStep = "Starting";
                await db.SaveChangesAsync();

                await docker.StartContainerAsync(newContainerId);
                if (worker.SshEnabled)
                {
                    await PostStartSyncSshAsync(docker, worker);
                }
                worker.RuntimeState = RuntimeState.Running;
                worker.LastHeartbeatUtc = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            }
            else
            {
                worker.RuntimeState = RuntimeState.Stopped;
            }

            worker.Revision++;
            operation.State = "Succeeded";
            operation.ProgressStep = "Complete";
            operation.CompletedAtUtc = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            await db.SaveChangesAsync();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Container recreation / package install failed for worker {WorkerId} (target image {Image})", workerId, targetImage);
            worker.RuntimeState = RuntimeState.Error;
            worker.ErrorDetail = ex.Message;
            operation.State = "Failed";
            operation.SafeFailureCode = "PackageInstallFailed";
            operation.SafeFailureDetail = ex.Message;
            operation.CompletedAtUtc = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            await db.SaveChangesAsync();
        }
        finally
        {
            await claimStore.ReleaseAsync(workerId, claimOwnerId);
        }
    }

    private async Task ExecuteProvisioningAsync(Guid workerId, Guid operationId)
    {
        using var scope = _scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<FactoryCentralDbContext>();
        var docker = scope.ServiceProvider.GetRequiredService<EngineClient>();

        var operation = await db.WorkerOperations.FindAsync(operationId);
        var worker = await db.Workers.FindAsync(workerId);
        if (operation == null || worker == null) return;

        bool createdWsVol = false;
        bool createdAuthVol = false;
        string? createdContainerId = null;

        try
        {
            var labels = new Dictionary<string, string>
            {
                ["awm.installation"] = operation.InstallationId,
                ["awm.worker"] = workerId.ToString(),
                ["awm.role"] = "worker"
            };

            operation.ProgressStep = "Volumes";
            await db.SaveChangesAsync();

            await docker.CreateVolumeAsync(worker.WorkspaceVolumeName, labels);
            createdWsVol = true;
            await docker.CreateVolumeAsync(worker.AuthVolumeName, labels);
            createdAuthVol = true;

            operation.ProgressStep = "Network";
            await db.SaveChangesAsync();

            var netName = string.IsNullOrWhiteSpace(worker.NetworkMode) ? $"awm_net_{workerId:N}" : worker.NetworkMode!;
            var networkId = await docker.EnsureNetworkAsync(netName, labels);

            var baseImage = GetBaseWorkerImage();
            var requestedPackages = WorkerPackageCatalog.ParseInstalledPackages(worker.ConfiguredImage, baseImage);
            if (requestedPackages.Count > 0)
            {
                var existingImage = await docker.InspectImageAsync(worker.ConfiguredImage);
                if (existingImage == null)
                {
                    operation.ProgressStep = "BuildingImage";
                    await db.SaveChangesAsync();

                    var dockerfile = WorkerPackageCatalog.GenerateDockerfile(baseImage, requestedPackages);
                    await docker.BuildImageFromDockerfileAsync(worker.ConfiguredImage, dockerfile);
                }
            }

            operation.ProgressStep = "Container";
            await db.SaveChangesAsync();

            var containerName = $"awm_{workerId:N}";
            var aliases = !string.IsNullOrWhiteSpace(worker.NetworkAlias)
                ? new[] { worker.NetworkAlias, containerName }
                : new[] { containerName };

            createdContainerId = await docker.CreateContainerAsync(
                name: containerName,
                image: worker.ConfiguredImage,
                cmd: new[] { "serve" },
                workspaceVolume: worker.WorkspaceVolumeName,
                authVolume: worker.AuthVolumeName,
                networkId: networkId,
                nanoCpus: worker.CpuNanoCpus,
                memoryBytes: worker.MemoryBytes,
                labels: labels,
                user: worker.SshEnabled ? "10001:10001" : null,
                env: BuildWorkerEnvArray(worker),
                exposedSshPort: worker.SshEnabled ? worker.SshInternalPort : null,
                hostSshPort: worker.SshEnabled ? worker.SshHostPort : null,
                bindHost: worker.SshBindHost ?? "127.0.0.1",
                networkAliases: netName.StartsWith("awm_net_", StringComparison.OrdinalIgnoreCase) ? null : aliases,
                restartPolicy: worker.RestartPolicy);

            worker.ContainerId = createdContainerId;

            operation.ProgressStep = "Inspect";
            await db.SaveChangesAsync();

            var inspect = await docker.InspectContainerAsync(createdContainerId);
            if (inspect != null)
            {
                worker.ObservedImageId = inspect.Image;
            }

            worker.RuntimeState = RuntimeState.Stopped;
            operation.State = "Succeeded";
            operation.ProgressStep = "Complete";
            operation.CompletedAtUtc = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            await db.SaveChangesAsync();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Provisioning failed for worker {WorkerId}; cleaning up newly created unused resources.", workerId);

            // Cleanup only newly created, unused resources on provisioning failure.
            if (!string.IsNullOrEmpty(createdContainerId))
            {
                try { await docker.DeleteContainerAsync(createdContainerId); } catch { }
            }
            if (createdAuthVol)
            {
                try { await docker.DeleteVolumeAsync(worker.AuthVolumeName); } catch { }
            }
            if (createdWsVol)
            {
                try { await docker.DeleteVolumeAsync(worker.WorkspaceVolumeName); } catch { }
            }

            worker.ContainerId = null;
            worker.SshHostPort = null;
            worker.RuntimeState = RuntimeState.Error;
            worker.ErrorDetail = ex.Message;
            operation.State = "Failed";
            operation.SafeFailureCode = "ProvisioningError";
            operation.SafeFailureDetail = ex.Message;
            operation.CompletedAtUtc = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            await db.SaveChangesAsync();
        }
    }

    private sealed record ResolvedCreateSpec(
        string DisplayName,
        Guid? TemplateId,
        string? TemplateName,
        int? TemplateVersion,
        string Provider,
        string BaseImage,
        string ConfiguredImage,
        string[] Packages,
        double CpuLimit,
        long MemoryMiB,
        string Shell,
        string RestartPolicy,
        string NetworkName,
        string NetworkAlias,
        bool SshEnabled,
        string SshUsername,
        int SshInternalPort,
        string SshBindHost,
        int? SshHostPort,
        bool PortCollision,
        Dictionary<string, string> Environment,
        string[] SecretRefs,
        string[] SshAuthorizedKeys,
        List<string> Warnings
    );

    private async Task<ResolvedCreateSpec> ResolveCreateSpecAsync(
        CreateWorkerRequest request,
        Guid workerId,
        bool allocatePort,
        CancellationToken ct)
    {
        var displayName = (request.DisplayName ?? string.Empty).Trim();
        if (string.IsNullOrEmpty(displayName) || displayName.Length > 80)
        {
            throw new ArgumentException("DisplayName must be between 1 and 80 characters.");
        }

        WorkerTemplate? template = null;
        if (request.TemplateId.HasValue)
        {
            template = await _dbContext.WorkerTemplates
                .AsNoTracking()
                .FirstOrDefaultAsync(t => t.Id == request.TemplateId.Value && !t.IsArchived, ct);
            if (template == null)
            {
                throw new KeyNotFoundException($"Template {request.TemplateId.Value} not found.");
            }
        }

        var warnings = new List<string>();
        var baseImage = !string.IsNullOrWhiteSpace(template?.BaseImage)
            ? template.BaseImage
            : GetBaseWorkerImage();

        var provider = !string.IsNullOrWhiteSpace(request.Provider)
            ? request.Provider.Trim().ToLowerInvariant()
            : (template?.Provider ?? "agy").ToLowerInvariant();
        if (!AllowedProviders.Contains(provider))
        {
            throw new ArgumentException($"Unsupported provider '{provider}'. Supported: agy, codex.");
        }

        var cpuLimit = request.CpuLimit ?? template?.CpuLimit ?? 1.0;
        if (cpuLimit < 0.1 || cpuLimit > 32.0)
        {
            throw new ArgumentException("CPU limit must be between 0.1 and 32.0.", nameof(request.CpuLimit));
        }

        var memoryMiB = request.MemoryMiB ?? template?.MemoryMiB ?? 1024L;
        if (memoryMiB < 256)
        {
            throw new ArgumentException("Memory must be at least 256 MiB.", nameof(request.MemoryMiB));
        }

        var templatePackages = template != null
            ? WorkerTemplateService.DeserializeStringArray(template.PackagesJson)
            : Array.Empty<string>();
        var rawPackages = request.Packages ?? templatePackages;
        var sshEnabled = request.SshEnabled ?? template?.SshEnabled ?? false;

        var normalizedPackages = WorkerPackageCatalog.NormalizeAndResolve(rawPackages).ToList();
        if (sshEnabled && !normalizedPackages.Contains("openssh", StringComparer.OrdinalIgnoreCase))
        {
            // Base image local/awm-worker:v1 already bundles openssh; only append if custom packages or keep clean
            if (normalizedPackages.Count > 0)
            {
                normalizedPackages = WorkerPackageCatalog.NormalizeAndResolve(normalizedPackages.Append("openssh")).ToList();
            }
        }

        var configuredImage = WorkerPackageCatalog.ComputeImageTag(baseImage, normalizedPackages);
        var env = request.Environment != null
            ? PathSafetyValidator.ValidateNonSecretEnvironment(request.Environment)
            : WorkerTemplateService.DeserializeEnv(template?.DefaultEnvJson);
        var secretRefs = request.SecretRefs != null
            ? PathSafetyValidator.ValidateSecretRefs(request.SecretRefs).ToArray()
            : WorkerTemplateService.DeserializeStringArray(template?.SecretRefsJson);

        var sshKeys = request.SshAuthorizedKeys != null
            ? PathSafetyValidator.ValidateSshPublicKeys(request.SshAuthorizedKeys).ToArray()
            : WorkerTemplateService.DeserializeStringArray(template?.SshPublicKeysJson);

        var networkName = !string.IsNullOrWhiteSpace(request.NetworkName)
            ? ValidateNetworkName(request.NetworkName)
            : (template?.NetworkName ?? (sshEnabled ? GetDefaultWorkersNetwork() : $"awm_net_{workerId:N}"));

        var networkAlias = !string.IsNullOrWhiteSpace(request.NetworkAlias)
            ? ValidateNetworkAlias(request.NetworkAlias)
            : BuildNetworkAlias(displayName, workerId);

        var shell = string.IsNullOrWhiteSpace(request.Shell) ? (template?.Shell ?? "/bin/bash") : request.Shell.Trim();
        if (shell != "/bin/bash" && shell != "/bin/sh")
        {
            throw new ArgumentException("Shell must be '/bin/bash' or '/bin/sh'.");
        }

        var restartPolicy = string.IsNullOrWhiteSpace(request.RestartPolicy)
            ? (template?.RestartPolicy ?? "unless-stopped")
            : ValidateRestartPolicy(request.RestartPolicy);

        var bindLoopback = request.BindHostLoopback ?? template?.BindHostLoopback ?? true;
        int? hostPort = null;
        bool collision = false;

        if (sshEnabled && allocatePort)
        {
            (hostPort, collision) = await ResolvePortCandidateAsync(request.SshHostPort, bindLoopback, null, ct);
            if (collision)
            {
                warnings.Add($"Requested host port {request.SshHostPort} is already allocated or bound.");
            }
            if (sshKeys.Length == 0)
            {
                warnings.Add("No SSH authorized public keys provided yet; password authentication stays disabled until you add a Runner public key.");
            }
        }

        return new ResolvedCreateSpec(
            DisplayName: displayName,
            TemplateId: template?.Id,
            TemplateName: template?.Name,
            TemplateVersion: template?.Version,
            Provider: provider,
            BaseImage: baseImage,
            ConfiguredImage: configuredImage,
            Packages: normalizedPackages.ToArray(),
            CpuLimit: cpuLimit,
            MemoryMiB: memoryMiB,
            Shell: shell,
            RestartPolicy: restartPolicy,
            NetworkName: networkName,
            NetworkAlias: networkAlias,
            SshEnabled: sshEnabled,
            SshUsername: "worker",
            SshInternalPort: template?.SshInternalPort ?? 2222,
            SshBindHost: "127.0.0.1",
            SshHostPort: hostPort,
            PortCollision: collision,
            Environment: env,
            SecretRefs: secretRefs,
            SshAuthorizedKeys: sshKeys,
            Warnings: warnings
        );
    }

    private async Task<(int? Port, bool Collision)> ResolvePortCandidateAsync(
        int? requestedPort,
        bool bindLoopback,
        Guid? excludeWorkerId,
        CancellationToken ct)
    {
        if (!bindLoopback && !requestedPort.HasValue)
        {
            return (null, false);
        }

        var dbUsedPorts = (await _dbContext.Workers
            .AsNoTracking()
            .Where(w => !w.IsDeleted && w.SshHostPort.HasValue && (!excludeWorkerId.HasValue || w.Id != excludeWorkerId.Value))
            .Select(w => w.SshHostPort!.Value)
            .ToListAsync(ct))
            .ToHashSet();

        var dockerUsedPorts = new HashSet<int>();
        try
        {
            dockerUsedPorts = await _dockerClient.ListContainerHostPortsAsync(ct);
        }
        catch { }

        if (requestedPort.HasValue)
        {
            var p = requestedPort.Value;
            if (p < 1024 || p > 65535)
            {
                throw new ArgumentException("SSH host port must be between 1024 and 65535.");
            }

            if (dbUsedPorts.Contains(p) || dockerUsedPorts.Contains(p) || IsLocalPortBound(p))
            {
                return (p, true);
            }

            return (p, false);
        }

        for (int candidate = 22201; candidate <= 22999; candidate++)
        {
            if (!dbUsedPorts.Contains(candidate) &&
                !dockerUsedPorts.Contains(candidate) &&
                !IsLocalPortBound(candidate))
            {
                return (candidate, false);
            }
        }

        throw new InvalidOperationException("No available SSH host ports remain in range 22201-22999.");
    }

    private static bool IsLocalPortBound(int port)
    {
        try
        {
            using var listener = new TcpListener(IPAddress.Loopback, port);
            listener.Start();
            listener.Stop();
            return false;
        }
        catch (SocketException)
        {
            return true;
        }
    }

    private static string[] BuildWorkerEnvArray(Worker worker)
    {
        var env = new List<string>
        {
            $"HOME=/home/{worker.LinuxUser}",
            $"USER={worker.LinuxUser}",
            "LANG=C.UTF-8",
            "DOTNET_ROOT=/usr/share/dotnet",
            "PATH=/usr/local/bin:/home/worker/.local/bin:/usr/share/dotnet:/usr/local/sbin:/usr/sbin:/usr/bin:/sbin:/bin"
        };

        var customEnv = WorkerTemplateService.DeserializeEnv(worker.EnvironmentJson);
        foreach (var (k, v) in customEnv)
        {
            if (!string.Equals(k, "HOME", StringComparison.Ordinal) &&
                !string.Equals(k, "PATH", StringComparison.Ordinal) &&
                !string.Equals(k, "USER", StringComparison.Ordinal))
            {
                env.Add($"{k}={v}");
            }
        }

        if (worker.SshEnabled)
        {
            env.Add("AWM_SSH_ENABLED=true");
            env.Add($"AWM_SSH_PORT={worker.SshInternalPort}");

            var keys = WorkerTemplateService.DeserializeStringArray(worker.SshAuthorizedKeysJson);
            if (keys.Length > 0)
            {
                var joined = string.Join('\n', keys);
                env.Add($"AWM_SSH_AUTHORIZED_KEYS_B64={Convert.ToBase64String(Encoding.UTF8.GetBytes(joined))}");
            }

            if (customEnv.Count > 0)
            {
                var customJson = JsonSerializer.Serialize(customEnv);
                env.Add($"AWM_WORKER_ENV_B64={Convert.ToBase64String(Encoding.UTF8.GetBytes(customJson))}");
            }
        }

        return env.ToArray();
    }

    private async Task PostStartSyncSshAsync(EngineClient docker, Worker worker)
    {
        try
        {
            var keys = WorkerTemplateService.DeserializeStringArray(worker.SshAuthorizedKeysJson);
            var normalized = string.Join('\n', keys.Where(k => !string.IsNullOrWhiteSpace(k))).Trim();
            var content = string.IsNullOrEmpty(normalized) ? string.Empty : normalized + "\n";
            var b64 = Convert.ToBase64String(Encoding.UTF8.GetBytes(content));

            var script = $"mkdir -p /home/worker/.awm/ssh && chmod 700 /home/worker/.awm /home/worker/.awm/ssh && printf '%s' '{b64}' | base64 -d > /home/worker/.awm/ssh/authorized_keys && chmod 600 /home/worker/.awm/ssh/authorized_keys; sleep 0.3; if [ -f /home/worker/.awm/ssh/ssh_host_ed25519_key.pub ]; then ssh-keygen -lf /home/worker/.awm/ssh/ssh_host_ed25519_key.pub; fi";
            var res = await docker.ExecCommandAsync(
                worker.ContainerId!,
                new[] { "sh", "-lc", script },
                workingDir: "/home/worker",
                user: worker.LinuxUser,
                timeoutSeconds: 10,
                maxOutputBytes: 4096);

            foreach (var line in res.Stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries))
            {
                var tok = line.Split(' ', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault(t => t.StartsWith("SHA256:", StringComparison.Ordinal));
                if (!string.IsNullOrWhiteSpace(tok))
                {
                    worker.SshHostFingerprint = tok.Trim();
                    break;
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Post-start SSH sync skipped for worker {WorkerId}", worker.Id);
        }
    }

    private static string BuildNetworkAlias(string displayName, Guid workerId)
    {
        var lower = displayName.ToLowerInvariant();
        var sb = new StringBuilder();
        bool lastDash = false;
        foreach (var ch in lower)
        {
            if (char.IsAsciiLetterOrDigit(ch))
            {
                sb.Append(ch);
                lastDash = false;
            }
            else if (!lastDash && sb.Length > 0)
            {
                sb.Append('-');
                lastDash = true;
            }
        }
        var slug = sb.ToString().Trim('-');
        if (string.IsNullOrEmpty(slug)) slug = "worker";
        if (slug.Length > 40) slug = slug[..40].TrimEnd('-');
        var shortId = workerId.ToString("N")[..6];
        return $"{slug}-{shortId}";
    }

    private static string ValidateNetworkAlias(string alias)
    {
        var a = alias.Trim().ToLowerInvariant();
        if (!AliasRegex().IsMatch(a))
            throw new ArgumentException("Network alias must be 1-63 lowercase letters, digits, or hyphens.");
        return a;
    }

    private static string ValidateNetworkName(string name)
    {
        var n = name.Trim();
        if (!NetworkNameRegex().IsMatch(n))
            throw new ArgumentException("Invalid Docker network name.");
        return n;
    }

    private static string ValidateRestartPolicy(string policy)
    {
        var rp = policy.Trim().ToLowerInvariant();
        if (!AllowedRestartPolicies.Contains(rp))
            throw new ArgumentException($"Unsupported restart policy '{policy}'.");
        return rp;
    }

    private async Task<string> GetOrCreateInstallationIdAsync(CancellationToken ct)
    {
        var AppSetting = await _dbContext.Settings.FindAsync(new object[] { "InstallationId" }, ct);
        if (AppSetting != null)
        {
            return AppSetting.Value;
        }

        var newId = Guid.NewGuid().ToString("N");
        _dbContext.Settings.Add(new AppSetting
        {
            Key = "InstallationId",
            Value = newId,
            UpdatedAtUtc = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
        });
        await _dbContext.SaveChangesAsync(ct);
        return newId;
    }
}
