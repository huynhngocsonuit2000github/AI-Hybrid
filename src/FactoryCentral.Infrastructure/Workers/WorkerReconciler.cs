using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using FactoryCentral.Infrastructure.Persistence;
using FactoryCentral.Infrastructure.Connectivity;
using FactoryCentral.Infrastructure.Execution;
using FactoryCentral.Infrastructure.Providers;
using FactoryCentral.Infrastructure.Security;
using FactoryCentral.Infrastructure.Workers;
using FactoryCentral.Infrastructure.Docker;
using FactoryCentral.Domain.Workers;

namespace FactoryCentral.Infrastructure.Workers;

public class WorkerReconciler : BackgroundService
{
    private readonly IServiceProvider _serviceProvider;
    private readonly ILogger<WorkerReconciler> _logger;
    private readonly IConfiguration _config;
    private readonly HashSet<Guid> _autoProbedWorkerIds = new();
    private readonly HashSet<Guid> _autoRotatedWorkerIds = new();
    private readonly HashSet<Guid> _autoCheckedBwrapWorkerIds = new();
    private readonly HashSet<Guid> _verifiedHostFingerprintWorkerIds = new();

    public WorkerReconciler(
        IServiceProvider serviceProvider,
        ILogger<WorkerReconciler> logger,
        IConfiguration config)
    {
        _serviceProvider = serviceProvider;
        _logger = logger;
        _config = config;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!_config.GetValue("Factory:EnableDockerReconciler", true))
        {
            _logger.LogInformation("WorkerReconciler disabled by configuration.");
            return;
        }
        _logger.LogInformation("WorkerReconciler started.");

        await ReconcileAllAsync(stoppingToken);

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(10), stoppingToken);
                await ReconcileAllAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error occurred during worker reconciliation sweep.");
            }
        }

        _logger.LogInformation("WorkerReconciler stopped.");
    }

    public async Task ReconcileAllAsync(CancellationToken ct)
    {
        using var scope = _serviceProvider.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<FactoryCentralDbContext>();
        var docker = scope.ServiceProvider.GetRequiredService<EngineClient>();

        var activeOpWorkerIds = (await db.WorkerOperations
            .AsNoTracking()
            .Where(o => o.WorkerId.HasValue && (o.State == "Pending" || o.State == "Running"))
            .Select(o => o.WorkerId!.Value)
            .ToListAsync(ct))
            .ToHashSet();

        var workers = await db.Workers
            .AsNoTracking()
            .Where(w => !w.IsDeleted && w.ContainerId != null)
            .ToListAsync(ct);

        foreach (var worker in workers)
        {
            if (string.IsNullOrEmpty(worker.ContainerId)) continue;
            if (activeOpWorkerIds.Contains(worker.Id)) continue;
            if (worker.RuntimeState is RuntimeState.Provisioning or RuntimeState.Starting or RuntimeState.Deleting) continue;

            try
            {
                var inspect = await docker.InspectContainerAsync(worker.ContainerId, ct);
                if (inspect == null)
                {
                    if (worker.RuntimeState != RuntimeState.Error && worker.RuntimeState != RuntimeState.Provisioning)
                    {
                        await db.Workers
                            .Where(w => w.Id == worker.Id && !w.IsDeleted)
                            .ExecuteUpdateAsync(s => s
                                .SetProperty(w => w.RuntimeState, RuntimeState.Error)
                                .SetProperty(w => w.ErrorDetail, "Container missing from Docker daemon."), ct);
                    }
                    continue;
                }

                // Re-check for an active lifecycle operation started while Docker inspect was in flight
                var opStartedNow = await db.WorkerOperations.AsNoTracking()
                    .AnyAsync(o => o.WorkerId == worker.Id && (o.State == "Pending" || o.State == "Running"), ct);
                if (opStartedNow) continue;

                var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                if (inspect.Running)
                {
                    var becameRunning = worker.RuntimeState != RuntimeState.Running;
                    await db.Workers
                        .Where(w => w.Id == worker.Id && !w.IsDeleted)
                        .ExecuteUpdateAsync(s => s
                            .SetProperty(w => w.ObservedImageId, inspect.Image)
                            .SetProperty(w => w.RuntimeState, RuntimeState.Running)
                            .SetProperty(w => w.LastHeartbeatUtc, now), ct);

                    if (await TryScheduleBwrapUpgradeAsync(scope.ServiceProvider, db, docker, worker, ct))
                    {
                        continue;
                    }

                    var healed = await SyncManagedPoolWorkerAsync(scope.ServiceProvider, db, docker, worker, ct);

                    if (worker.AuthState == AuthState.Unknown && _autoProbedWorkerIds.Add(worker.Id))
                    {
                        healed |= await AutoProbeAuthAsync(scope.ServiceProvider, db, worker, ct);
                    }

                    if (healed || becameRunning)
                    {
                        scope.ServiceProvider.GetService<ControlCenter.ControlCenterStore>()?.NotifyPoolChanged();
                        scope.ServiceProvider.GetService<ExecutionOrchestratorService>()?.WakeUp();
                    }
                }
                else
                {
                    _autoProbedWorkerIds.Remove(worker.Id);
                    _autoRotatedWorkerIds.Remove(worker.Id);
                    _autoCheckedBwrapWorkerIds.Remove(worker.Id);
                    _verifiedHostFingerprintWorkerIds.Remove(worker.Id);
                    if (worker.RuntimeState == RuntimeState.Running)
                    {
                        await db.Workers
                            .Where(w => w.Id == worker.Id && !w.IsDeleted && w.RuntimeState == RuntimeState.Running)
                            .ExecuteUpdateAsync(s => s
                                .SetProperty(w => w.ObservedImageId, inspect.Image)
                                .SetProperty(w => w.RuntimeState, RuntimeState.Stopped), ct);
                        scope.ServiceProvider.GetService<ControlCenter.ControlCenterStore>()?.NotifyPoolChanged();
                        scope.ServiceProvider.GetService<ExecutionOrchestratorService>()?.WakeUp();
                    }
                }
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to reconcile container {ContainerId} for worker {WorkerId}", worker.ContainerId, worker.Id);
            }
        }
    }

    private async Task<bool> TryScheduleBwrapUpgradeAsync(
        IServiceProvider services,
        FactoryCentralDbContext db,
        EngineClient docker,
        Worker worker,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(worker.ContainerId)) return false;
        if (_autoCheckedBwrapWorkerIds.Contains(worker.Id)) return false;

        var sandboxProfile = _config["Manager:RunnerAgy:SandboxProfile"];
        var sandboxImage = _config["Manager:RunnerAgy:Image"];
        if (string.IsNullOrWhiteSpace(sandboxProfile) || string.IsNullOrWhiteSpace(sandboxImage))
        {
            _autoCheckedBwrapWorkerIds.Add(worker.Id);
            return false;
        }

        try
        {
            var probe = await docker.ExecCommandAsync(
                worker.ContainerId,
                new[]
                {
                    "sh",
                    "-lc",
                    "command -v bwrap >/dev/null 2>&1 && bwrap --unshare-all --share-net --die-with-parent --new-session --clearenv --ro-bind /usr /usr --ro-bind /bin /bin --ro-bind-try /lib /lib --ro-bind-try /lib64 /lib64 --proc /proc --dev /dev --tmpfs /tmp /bin/true >/dev/null 2>&1"
                },
                workingDir: "/workspace",
                user: worker.LinuxUser,
                timeoutSeconds: 8,
                maxOutputBytes: 1024,
                ct: ct);

            if (probe.ExitCode == 0)
            {
                _autoCheckedBwrapWorkerIds.Add(worker.Id);
                return false;
            }

            if (await docker.InspectImageAsync(sandboxImage, ct) is null)
            {
                _autoCheckedBwrapWorkerIds.Add(worker.Id);
                return false;
            }

            var terminals = services.GetService<ActiveTerminalTracker>();
            if (terminals?.HasActiveSession(worker.Id) == true)
                return false;

            if (await db.WorkerClaims.AsNoTracking().AnyAsync(c => c.WorkerId == worker.Id, ct))
                return false;

            var lifecycle = services.GetService<WorkerLifecycleService>();
            if (lifecycle is null) return false;

            _autoCheckedBwrapWorkerIds.Add(worker.Id);
            _autoProbedWorkerIds.Remove(worker.Id);
            _autoRotatedWorkerIds.Remove(worker.Id);

            await lifecycle.RecreateWorkerAsync(
                worker.Id,
                new RecreateWorkerRequest(Confirm: true),
                $"auto-bwrap-{worker.Id:N}",
                ct);

            _logger.LogInformation("Scheduled automatic Bubblewrap sandbox container recreation for worker {WorkerId} ({DisplayName}).", worker.Id, worker.DisplayName);
            return true;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Bubblewrap sandbox upgrade skipped for worker {WorkerId}.", worker.Id);
            return false;
        }
    }

    private async Task<bool> SyncManagedPoolWorkerAsync(
        IServiceProvider services,
        FactoryCentralDbContext db,
        EngineClient docker,
        Worker worker,
        CancellationToken ct)
    {
        if (!worker.SshEnabled) return false;

        try
        {
            var poolEntry = await db.WorkerPool.FirstOrDefaultAsync(p => p.WorkerId == worker.Id, ct);
            if (poolEntry is null) return false;

            var changed = false;
            var inContainer = string.Equals(Environment.GetEnvironmentVariable("DOTNET_RUNNING_IN_CONTAINER"), "true", StringComparison.OrdinalIgnoreCase);
            var useHostLoopback = !inContainer && worker.SshHostPort.HasValue;
            var expectedHost = useHostLoopback
                ? (string.IsNullOrWhiteSpace(worker.SshBindHost) || worker.SshBindHost == "0.0.0.0" ? "127.0.0.1" : worker.SshBindHost!)
                : (!string.IsNullOrWhiteSpace(worker.NetworkAlias) ? worker.NetworkAlias! : $"awm_{worker.Id:N}");
            var expectedPort = useHostLoopback ? worker.SshHostPort!.Value : worker.SshInternalPort;

            if (!string.Equals(poolEntry.Host, expectedHost, StringComparison.OrdinalIgnoreCase) || poolEntry.Port != expectedPort)
            {
                poolEntry.Host = expectedHost;
                poolEntry.Port = expectedPort;
                if (poolEntry.SshStatus == "unreachable")
                    poolEntry.SshStatus = "connected";
                changed = true;
            }

            if (!_verifiedHostFingerprintWorkerIds.Contains(worker.Id) ||
                string.IsNullOrWhiteSpace(worker.SshHostFingerprint) ||
                !string.Equals(poolEntry.HostFingerprint, worker.SshHostFingerprint, StringComparison.Ordinal) ||
                poolEntry.SshStatus == "fingerprint_mismatch")
            {
                var liveFp = await ReadLiveHostFingerprintAsync(docker, worker, ct);
                var fp = liveFp ?? worker.SshHostFingerprint;
                if (!string.IsNullOrWhiteSpace(liveFp))
                    _verifiedHostFingerprintWorkerIds.Add(worker.Id);
                if (!string.IsNullOrWhiteSpace(fp) && !string.Equals(worker.SshHostFingerprint, fp, StringComparison.Ordinal))
                {
                    await db.Workers
                        .Where(w => w.Id == worker.Id && !w.IsDeleted)
                        .ExecuteUpdateAsync(s => s.SetProperty(w => w.SshHostFingerprint, fp), ct);
                }
                if (!string.IsNullOrWhiteSpace(fp) && !string.Equals(poolEntry.HostFingerprint, fp, StringComparison.Ordinal))
                {
                    poolEntry.HostFingerprint = fp;
                    if (poolEntry.SshStatus == "fingerprint_mismatch")
                        poolEntry.SshStatus = "connected";
                    changed = true;
                }
            }

            var vaults = services.GetService<FactoryVaultRegistry>();
            var sshKeys = services.GetService<ManagedSshKeyService>();
            if (vaults is not null && sshKeys is not null)
            {
                var poolKeyValid = false;
                if (!string.IsNullOrWhiteSpace(poolEntry.ProtectedPrivateKey))
                {
                    try
                    {
                        var unwrapped = vaults.WorkerSshKeys.UnprotectString(worker.Id, poolEntry.ProtectedPrivateKey);
                        poolKeyValid = !string.IsNullOrWhiteSpace(unwrapped);
                    }
                    catch
                    {
                        poolKeyValid = false;
                    }
                }

                var needsAuthRepair = poolEntry.SshStatus == "authentication_failed";
                if (!poolKeyValid || poolEntry.SshStatus == "invalid_key" || needsAuthRepair)
                {
                    var plainKey = needsAuthRepair ? null : sshKeys.UnprotectPrivateKey(worker.ManagedSshPrivateKeyProtected);
                    if (!string.IsNullOrWhiteSpace(plainKey))
                    {
                        poolEntry.ProtectedPrivateKey = vaults.WorkerSshKeys.Protect(worker.Id, plainKey);
                        poolEntry.SshStatus = "connected";
                        poolEntry.Detail = null;
                        if (poolEntry.IsPaused && (poolEntry.PausedReason?.Contains("SSH", StringComparison.OrdinalIgnoreCase) ?? false))
                        {
                            poolEntry.IsPaused = false;
                            poolEntry.PausedReason = null;
                            poolEntry.PausedAt = null;
                        }
                        changed = true;
                    }
                    else if (_autoRotatedWorkerIds.Add(worker.Id))
                    {
                        var connSvc = services.GetService<WorkerConnectionService>();
                        if (connSvc is not null)
                        {
                            if (changed)
                            {
                                poolEntry.Revision = Guid.NewGuid().ToString("N");
                                poolEntry.UpdatedAtUtc = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                                await db.SaveChangesAsync(ct);
                                changed = false;
                            }
                            await connSvc.RotateManagedSshKeyAsync(worker.Id, ct);
                            services.GetService<ControlCenter.ControlCenterStore>()?.NotifyPoolChanged();
                            services.GetService<ExecutionOrchestratorService>()?.WakeUp();
                            _logger.LogInformation("Auto-repaired managed SSH key for worker {WorkerId} ({DisplayName}, previous SshStatus={SshStatus}).", worker.Id, worker.DisplayName, poolEntry.SshStatus);
                            return true;
                        }
                    }
                }
            }

            if (changed)
            {
                poolEntry.Revision = Guid.NewGuid().ToString("N");
                poolEntry.UpdatedAtUtc = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                await db.SaveChangesAsync(ct);
                _logger.LogInformation("Synchronized WorkerPool SSH configuration for {DisplayName} ({Host}:{Port}).", worker.DisplayName, poolEntry.Host, poolEntry.Port);
            }

            if (worker.AuthState != AuthState.Authenticated && !string.IsNullOrWhiteSpace(poolEntry.AiObservationJson))
            {
                try
                {
                    var obs = System.Text.Json.JsonSerializer.Deserialize<FactoryCentral.Application.Contracts.WorkerAiObservation>(
                        poolEntry.AiObservationJson, FactoryCentral.Application.Contracts.FactoryJson.Options);
                    if (obs?.Authentication == "Authenticated")
                    {
                        await db.Workers
                            .Where(w => w.Id == worker.Id && !w.IsDeleted)
                            .ExecuteUpdateAsync(s => s
                                .SetProperty(w => w.AuthState, AuthState.Authenticated)
                                .SetProperty(w => w.SafeAccountLabel,
                                    !string.IsNullOrWhiteSpace(obs.Account) ? obs.Account : worker.SafeAccountLabel), ct);
                        changed = true;
                    }
                }
                catch { }
            }

            return changed;
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Pool SSH sync skipped for worker {WorkerId}.", worker.Id);
            return false;
        }
    }

    private static async Task<string?> ReadLiveHostFingerprintAsync(EngineClient docker, Worker worker, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(worker.ContainerId)) return null;
        try
        {
            var res = await docker.ExecCommandAsync(
                worker.ContainerId,
                new[] { "sh", "-lc", "if [ -f /home/worker/.awm/ssh/ssh_host_ed25519_key.pub ]; then ssh-keygen -lf /home/worker/.awm/ssh/ssh_host_ed25519_key.pub; fi" },
                workingDir: "/home/worker",
                user: worker.LinuxUser,
                timeoutSeconds: 5,
                maxOutputBytes: 2048,
                ct: ct);
            foreach (var line in res.Stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries))
            {
                var tok = line.Split(' ', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault(t => t.StartsWith("SHA256:", StringComparison.Ordinal));
                if (!string.IsNullOrWhiteSpace(tok))
                    return tok.Trim();
            }
        }
        catch { }
        return null;
    }

    private async Task<bool> AutoProbeAuthAsync(
        IServiceProvider services,
        FactoryCentralDbContext db,
        Worker worker,
        CancellationToken ct)
    {
        try
        {
            var providers = services.GetService<ProviderRegistry>();
            if (providers is null || !providers.TryGetProvider(worker.Provider, out var prov) || prov is null)
                return false;

            var ctx = new WorkerContext(
                worker.Id,
                worker.DisplayName,
                worker.Provider,
                worker.WorkspaceVolumeName,
                worker.AuthVolumeName,
                worker.ContainerId,
                worker.CpuNanoCpus,
                worker.MemoryBytes);

            var probe = await prov.ProbeAsync(ctx, ct);
            if (!Enum.TryParse<AuthState>(probe.State, true, out var parsedState) || parsedState == AuthState.Unknown)
                return false;

            await db.Workers
                .Where(w => w.Id == worker.Id && !w.IsDeleted)
                .ExecuteUpdateAsync(s => s
                    .SetProperty(w => w.AuthState, parsedState)
                    .SetProperty(w => w.SafeAccountLabel,
                        !string.IsNullOrWhiteSpace(probe.AccountLabel) ? probe.AccountLabel : worker.SafeAccountLabel), ct);

            return parsedState == AuthState.Authenticated;
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Auto auth probe skipped for worker {WorkerId}.", worker.Id);
            return false;
        }
    }
}
