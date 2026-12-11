using System;
using System.Collections.Concurrent;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using FactoryCentral.Infrastructure.Persistence;
using FactoryCentral.Infrastructure.Workers;
using FactoryCentral.Infrastructure.Docker;
using FactoryCentral.Domain.Workers;

namespace FactoryCentral.Infrastructure.Monitoring;

public class WorkerMetricSample
{
    public Guid WorkerId { get; set; }
    public double? CpuPercent { get; set; }
    public long? MemoryUsageBytes { get; set; }
    public long? MemoryLimitBytes { get; set; }
    public long TimestampUtc { get; set; }
    public bool IsStale => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - TimestampUtc > 15_000;
}

public class HostMetricSample
{
    public string Scope { get; set; } = "physical-host"; // linux-host, docker-vm, physical-host
    public double CpuPercent { get; set; }
    public long MemoryUsedBytes { get; set; }
    public long MemoryTotalBytes { get; set; }
    public long TimestampUtc { get; set; }
    public bool IsStale => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - TimestampUtc > 30_000;
}

public class StatsCollector : BackgroundService
{
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly EngineClient _dockerClient;
    private readonly ILogger<StatsCollector> _logger;

    private readonly ConcurrentDictionary<Guid, WorkerMetricSample> _workerSamples = new();
    private HostMetricSample? _latestHostSample;
    private readonly object _hostLock = new();

    public StatsCollector(
        IServiceScopeFactory scopeFactory,
        EngineClient dockerClient,
        ILogger<StatsCollector> logger)
    {
        _scopeFactory = scopeFactory;
        _dockerClient = dockerClient;
        _logger = logger;
    }

    public WorkerMetricSample? GetWorkerMetrics(Guid workerId)
    {
        if (_workerSamples.TryGetValue(workerId, out var sample))
        {
            return sample;
        }
        return null;
    }

    public HostMetricSample? GetHostMetrics()
    {
        lock (_hostLock)
        {
            return _latestHostSample;
        }
    }

    public void RecordHostSample(HostMetricSample sample)
    {
        // Validation: range, freshness
        if (sample.CpuPercent < 0 || sample.CpuPercent > 100)
        {
            throw new ArgumentOutOfRangeException(nameof(sample.CpuPercent), "CPU percent must be between 0 and 100.");
        }
        if (sample.MemoryUsedBytes < 0 || sample.MemoryTotalBytes <= 0 || sample.MemoryUsedBytes > sample.MemoryTotalBytes)
        {
            throw new ArgumentException("MemoryUsedBytes must be positive and not exceed MemoryTotalBytes.");
        }
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        if (Math.Abs(now - sample.TimestampUtc) > 60_000)
        {
            throw new ArgumentException("Sample timestamp is stale or in the future (> 60 seconds diff).");
        }

        lock (_hostLock)
        {
            _latestHostSample = sample;
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _logger.LogInformation("StatsCollector background service started.");

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await CollectWorkerStatsAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Error occurred while collecting stats.");
            }

            try
            {
                await Task.Delay(TimeSpan.FromSeconds(5), stoppingToken);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }

        _logger.LogInformation("StatsCollector background service stopped.");
    }

    private async Task CollectWorkerStatsAsync(CancellationToken ct)
    {
        using var scope = _scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<FactoryCentralDbContext>();

        var runningWorkers = await db.Workers
            .AsNoTracking()
            .Where(w => !w.IsDeleted && w.RuntimeState == RuntimeState.Running && !string.IsNullOrEmpty(w.ContainerId))
            .ToListAsync(ct);

        if (runningWorkers.Count == 0) return;

        // Bounded concurrency (up to 4 parallel inspections)
        using var semaphore = new SemaphoreSlim(4);
        var tasks = runningWorkers.Select(async w =>
        {
            await semaphore.WaitAsync(ct);
            try
            {
                var stats = await _dockerClient.GetContainerStatsAsync(w.ContainerId!, ct);
                if (stats != null)
                {
                    _workerSamples[w.Id] = new WorkerMetricSample
                    {
                        WorkerId = w.Id,
                        CpuPercent = stats.CpuPercent,
                        MemoryUsageBytes = stats.MemoryUsageBytes,
                        MemoryLimitBytes = stats.MemoryLimitBytes,
                        TimestampUtc = stats.TimestampUtc
                    };
                }
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Could not fetch stats for worker {WorkerId} container {ContainerId}", w.Id, w.ContainerId);
            }
            finally
            {
                semaphore.Release();
            }
        });

        await Task.WhenAll(tasks);
    }
}
