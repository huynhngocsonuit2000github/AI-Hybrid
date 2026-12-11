using System.Collections.Concurrent;

namespace FactoryCentral.Infrastructure.Execution;

public sealed record ActiveExecutionLease(
    Guid LeaseId,
    string Operation,
    string? TaskId,
    string? IssueKey,
    Guid WorkerId,
    DateTimeOffset StartedAtUtc);

public sealed class ExecutionPool
{
    private readonly ConcurrentDictionary<Guid, ActiveExecutionLease> _activeByWorker = new();
    private readonly ConcurrentDictionary<string, CancellationTokenSource> _cancellations = new(StringComparer.Ordinal);

    public bool IsWorkerBusy(Guid workerId) => _activeByWorker.ContainsKey(workerId);

    public ActiveExecutionLease? GetActive(Guid workerId) =>
        _activeByWorker.TryGetValue(workerId, out var lease) ? lease : null;

    public bool TryAcquire(
        string operation,
        string? taskId,
        string? issueKey,
        Guid workerId,
        out ActiveExecutionLease? existing,
        out Guid leaseId)
    {
        leaseId = Guid.NewGuid();
        var next = new ActiveExecutionLease(leaseId, operation, taskId, issueKey, workerId, DateTimeOffset.UtcNow);
        if (_activeByWorker.TryAdd(workerId, next))
        {
            existing = null;
            return true;
        }
        _activeByWorker.TryGetValue(workerId, out existing);
        leaseId = Guid.Empty;
        return false;
    }

    public void Release(Guid leaseId)
    {
        if (leaseId == Guid.Empty) return;
        foreach (var pair in _activeByWorker)
        {
            if (pair.Value.LeaseId == leaseId)
            {
                _activeByWorker.TryRemove(new KeyValuePair<Guid, ActiveExecutionLease>(pair.Key, pair.Value));
                break;
            }
        }
    }

    public void RegisterCancellation(string executionId, CancellationTokenSource cts) =>
        _cancellations[executionId] = cts;

    public void UnregisterCancellation(string executionId) =>
        _cancellations.TryRemove(executionId, out _);

    public bool TryCancel(string executionId)
    {
        if (!_cancellations.TryGetValue(executionId, out var cts)) return false;
        try { cts.Cancel(); return true; }
        catch (ObjectDisposedException) { return false; }
    }
}
