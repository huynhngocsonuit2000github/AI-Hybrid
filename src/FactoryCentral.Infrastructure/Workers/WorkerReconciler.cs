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
using FactoryCentral.Infrastructure.Workers;
using FactoryCentral.Infrastructure.Docker;
using FactoryCentral.Domain.Workers;

namespace FactoryCentral.Infrastructure.Workers;

public class WorkerReconciler : BackgroundService
{
    private readonly IServiceProvider _serviceProvider;
    private readonly ILogger<WorkerReconciler> _logger;
    private readonly IConfiguration _config;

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
                    await db.Workers
                        .Where(w => w.Id == worker.Id && !w.IsDeleted)
                        .ExecuteUpdateAsync(s => s
                            .SetProperty(w => w.ObservedImageId, inspect.Image)
                            .SetProperty(w => w.RuntimeState, RuntimeState.Running)
                            .SetProperty(w => w.LastHeartbeatUtc, now), ct);
                }
                else if (worker.RuntimeState == RuntimeState.Running)
                {
                    await db.Workers
                        .Where(w => w.Id == worker.Id && !w.IsDeleted && w.RuntimeState == RuntimeState.Running)
                        .ExecuteUpdateAsync(s => s
                            .SetProperty(w => w.ObservedImageId, inspect.Image)
                            .SetProperty(w => w.RuntimeState, RuntimeState.Stopped), ct);
                }
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to reconcile container {ContainerId} for worker {WorkerId}", worker.ContainerId, worker.Id);
            }
        }
    }
}
