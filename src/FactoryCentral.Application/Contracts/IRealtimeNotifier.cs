namespace FactoryCentral.Application.Contracts;

public interface IRealtimeNotifier
{
    Task BroadcastAsync(string eventName, object payload, CancellationToken ct = default);
    Task SendToWorkerAsync(Guid workerId, string eventName, object payload, CancellationToken ct = default);
}

public sealed class NullRealtimeNotifier : IRealtimeNotifier
{
    public Task BroadcastAsync(string eventName, object payload, CancellationToken ct = default) => Task.CompletedTask;
    public Task SendToWorkerAsync(Guid workerId, string eventName, object payload, CancellationToken ct = default) => Task.CompletedTask;
}
