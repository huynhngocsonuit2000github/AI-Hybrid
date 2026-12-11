using FactoryCentral.Domain.Workers;
using FactoryCentral.Infrastructure.Persistence;
using FactoryCentral.Infrastructure.Providers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;

namespace FactoryCentral.Infrastructure.Execution;

public sealed class AgentPolicyService
{
    private readonly IConfiguration _config;
    private readonly ProviderRegistry _providers;
    private readonly IDbContextFactory<FactoryCentralDbContext> _dbFactory;

    public AgentPolicyService(
        IConfiguration config,
        ProviderRegistry providers,
        IDbContextFactory<FactoryCentralDbContext> dbFactory)
    {
        _config = config;
        _providers = providers;
        _dbFactory = dbFactory;
    }

    public async Task<string?> CheckAsync(string provider, Guid workerId, CancellationToken cancellation)
    {
        var norm = provider.Trim().ToLowerInvariant();
        var isAgy = norm == "agy";

        var runnerEnabled = _config.GetValue(isAgy ? "Runner:Agents:AgyEnabled" : "Runner:Agents:CodexEnabled", false) ||
                            _config.GetValue(isAgy ? "Factory:Agents:AgyEnabled" : "Factory:Agents:CodexEnabled", false);
        var managerAuth = string.Equals(
            _config[isAgy ? "Manager:AuthorizedProviders:AgyHeadless" : "Manager:AuthorizedProviders:CodexExec"],
            "true",
            StringComparison.OrdinalIgnoreCase);

        if (!runnerEnabled && !managerAuth)
            return isAgy ? "ConsumerPlanApplicationWrappingUnsupported" : "CodexExecDisabledByPolicy";

        await using var db = await _dbFactory.CreateDbContextAsync(cancellation);

        var worker = await db.Workers.AsNoTracking().FirstOrDefaultAsync(w => w.Id == workerId && !w.IsDeleted, cancellation);
        if (worker is not null && _providers.TryGetProvider(norm, out var prov) && prov is not null)
        {
            var caps = prov.GetCapabilities(new WorkerContext(
                worker.Id, worker.DisplayName, norm,
                worker.WorkspaceVolumeName, worker.AuthVolumeName,
                worker.ContainerId, worker.CpuNanoCpus, worker.MemoryBytes));
            if (!caps.Execute)
                return caps.Reason ?? (isAgy ? "ConsumerPlanApplicationWrappingUnsupported" : "CodexExecDisabledByPolicy");

            if (norm == "codex" && worker.AuthState != AuthState.Authenticated)
            {
                var probe = await prov.ProbeAsync(new WorkerContext(
                    worker.Id, worker.DisplayName, norm,
                    worker.WorkspaceVolumeName, worker.AuthVolumeName,
                    worker.ContainerId, worker.CpuNanoCpus, worker.MemoryBytes), cancellation);
                if (probe.State != "Authenticated")
                    return "Codex login is required in this worker's terminal.";
            }
        }

        var pool = await db.WorkerPool.AsNoTracking().FirstOrDefaultAsync(p => p.WorkerId == workerId, cancellation);
        if (pool?.AiAccountId is { } accountId)
        {
            var account = await db.AiAccounts.AsNoTracking().FirstOrDefaultAsync(a => a.Id == accountId, cancellation);
            if (account is not null)
            {
                if (!account.IsEnabled)
                    return $"Linked AI account '{account.DisplayName}' is disabled.";
                var nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                if (account.CooldownUntilUtc.HasValue && account.CooldownUntilUtc.Value > nowMs)
                    return $"Linked AI account '{account.DisplayName}' is in cooldown: {account.CooldownReason ?? "quota exhausted"}.";
            }
        }

        return null;
    }
}
