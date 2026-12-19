using System;
using System.Collections.Concurrent;

namespace FactoryCentral.Infrastructure.Workers;

/// <summary>
/// Tracks active interactive WebSocket terminal sessions per worker so automated executions
/// never steal or conflict with a worker while an operator is actively working in its manual terminal.
/// </summary>
public sealed class ActiveTerminalTracker
{
    private readonly ConcurrentDictionary<Guid, int> _activeSessions = new();

    public event Action<Guid>? SessionEnded;

    public IDisposable EnterSession(Guid workerId)
    {
        _activeSessions.AddOrUpdate(workerId, 1, (_, current) => current + 1);
        return new SessionScope(this, workerId);
    }

    public bool HasActiveSession(Guid workerId)
    {
        return _activeSessions.TryGetValue(workerId, out var count) && count > 0;
    }

    public int GetActiveCount(Guid workerId)
    {
        return _activeSessions.TryGetValue(workerId, out var count) ? Math.Max(0, count) : 0;
    }

    private void ExitSession(Guid workerId)
    {
        var remaining = _activeSessions.AddOrUpdate(workerId, 0, (_, current) => Math.Max(0, current - 1));
        if (remaining <= 0)
        {
            _activeSessions.TryRemove(workerId, out _);
            SessionEnded?.Invoke(workerId);
        }
    }

    private sealed class SessionScope : IDisposable
    {
        private readonly ActiveTerminalTracker _tracker;
        private readonly Guid _workerId;
        private int _disposed;

        public SessionScope(ActiveTerminalTracker tracker, Guid workerId)
        {
            _tracker = tracker;
            _workerId = workerId;
        }

        public void Dispose()
        {
            if (System.Threading.Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                _tracker.ExitSession(_workerId);
            }
        }
    }
}
