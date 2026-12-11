using FactoryCentral.Api.Auth;
using FactoryCentral.Application.Contracts;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.SignalR;

namespace FactoryCentral.Api.Realtime;

[Authorize(Policy = AuthSchemes.AdminOnlyPolicy)]
public sealed class FactoryHub : Hub
{
}

public sealed class SignalRRealtimeNotifier : IRealtimeNotifier
{
    private readonly IHubContext<FactoryHub> _hub;

    public SignalRRealtimeNotifier(IHubContext<FactoryHub> hub)
    {
        _hub = hub;
    }

    public Task BroadcastAsync(string eventName, object payload, CancellationToken ct = default) =>
        _hub.Clients.All.SendAsync(eventName, payload, ct);

    public Task SendToWorkerAsync(Guid workerId, string eventName, object payload, CancellationToken ct = default) =>
        _hub.Clients.All.SendAsync($"worker.{workerId}.{eventName}", payload, ct);
}
