using System.Text.Json;
using FactoryCentral.Application.Contracts;
using FactoryCentral.Domain.AiAccounts;
using FactoryCentral.Infrastructure.ControlCenter;
using FactoryCentral.Infrastructure.Execution;
using FactoryCentral.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace FactoryCentral.Infrastructure.AiAccounts;

public sealed record AiAccountUpsertInput(
    string DisplayName,
    string Provider,
    string? SubscriptionType = null,
    string? AccountEmail = null,
    string[]? SupportedModels = null,
    string? DefaultModel = null,
    string? DefaultEffort = null,
    int MaxConcurrentExecutions = 1,
    bool IsEnabled = true,
    string? Notes = null);

public sealed record AiAccountSummaryDto(
    Guid Id,
    string DisplayName,
    string Provider,
    string? SubscriptionType,
    string? AccountEmail,
    string[] SupportedModels,
    string? DefaultModel,
    string? DefaultEffort,
    int MaxConcurrentExecutions,
    int ActiveExecutions,
    string AuthStatus,
    long? LastVerifiedAtUtc,
    bool IsEnabled,
    long? CooldownUntilUtc,
    string? CooldownReason,
    string? Notes,
    long CreatedAtUtc,
    long UpdatedAtUtc,
    AiAccountWorkerRefDto[] LinkedWorkers,
    AiQuotaSnapshotDto? LatestQuota,
    AiUsageAggregateDto Usage24h,
    AiUsageAggregateDto UsageTotal);

public sealed record AiAccountWorkerRefDto(
    Guid WorkerId,
    string WorkerName,
    bool IsPrimary,
    bool Enabled,
    bool Paused,
    long LinkedAtUtc);

public sealed record AiQuotaSnapshotDto(
    Guid Id,
    Guid? AccountId,
    Guid? WorkerId,
    string Provider,
    string DataSource,
    long? RequestsUsed,
    long? RequestsLimit,
    long? TokensInput,
    long? TokensOutput,
    double? PrimaryRemainingPercent,
    double? SecondaryRemainingPercent,
    decimal? CreditsBalance,
    long? PrimaryResetAtUtc,
    long? SecondaryResetAtUtc,
    string RateLimitStatus,
    string? DiagnosticMessage,
    long CapturedAtUtc);

public sealed record AiUsageAggregateDto(
    int RequestCount,
    long InputTokens,
    long OutputTokens,
    string DataSource);

public sealed record AiAccountDetailDto(
    AiAccountSummaryDto Account,
    AiQuotaSnapshotDto[] QuotaHistory,
    AiUsageLedgerEntry[] RecentUsage);

public sealed record QuotaOverviewDto(
    AiAccountSummaryDto[] Accounts,
    AiQuotaSnapshotDto[] WorkerSnapshots,
    AiUsageLedgerEntry[] RecentUsage,
    int ActiveCooldownCount,
    int ExhaustedAccountCount,
    string Note);

public sealed class AiAccountService
{
    private readonly IDbContextFactory<FactoryCentralDbContext> _dbFactory;
    private readonly ControlCenterStore _store;
    private readonly WorkerAiProbeService _probe;
    private readonly IRealtimeNotifier _realtime;

    public AiAccountService(
        IDbContextFactory<FactoryCentralDbContext> dbFactory,
        ControlCenterStore store,
        WorkerAiProbeService probe,
        IRealtimeNotifier realtime)
    {
        _dbFactory = dbFactory;
        _store = store;
        _probe = probe;
        _realtime = realtime;
    }

    public async Task<IReadOnlyList<AiAccountSummaryDto>> ListAccountsAsync(CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var accounts = await db.AiAccounts.AsNoTracking().OrderBy(a => a.DisplayName).ToListAsync(ct);
        var links = await db.AiAccountWorkerLinks.AsNoTracking().ToListAsync(ct);
        var poolWorkers = await db.WorkerPool.AsNoTracking().ToDictionaryAsync(w => w.WorkerId, ct);
        var managedWorkers = await db.Workers.AsNoTracking().ToDictionaryAsync(w => w.Id, ct);
        var activeExecutions = await db.TaskExecutions.AsNoTracking()
            .Where(e => e.AiAccountId != null && (e.Status == "preparing" || e.Status == "running" || e.Status == "agent_coding" || e.Status == "delivering" || e.Status == "ai_reviewing"))
            .GroupBy(e => e.AiAccountId!.Value)
            .Select(g => new { AccountId = g.Key, Count = g.Count() })
            .ToDictionaryAsync(x => x.AccountId, x => x.Count, ct);

        var snapshots = await db.AiQuotaSnapshots.AsNoTracking()
            .Where(s => s.AccountId != null)
            .OrderByDescending(s => s.CapturedAtUtc)
            .ToListAsync(ct);

        var latestByAccount = new Dictionary<Guid, AiQuotaSnapshot>();
        foreach (var snap in snapshots)
        {
            if (snap.AccountId.HasValue && !latestByAccount.ContainsKey(snap.AccountId.Value))
                latestByAccount[snap.AccountId.Value] = snap;
        }

        var since24h = DateTimeOffset.UtcNow.AddHours(-24).ToUnixTimeMilliseconds();
        var usageEntries = await db.AiUsageLedger.AsNoTracking()
            .Where(u => u.AccountId != null)
            .ToListAsync(ct);

        var result = new List<AiAccountSummaryDto>(accounts.Count);
        foreach (var account in accounts)
        {
            var acctLinks = links.Where(l => l.AccountId == account.Id)
                .Select(l =>
                {
                    var name = poolWorkers.TryGetValue(l.WorkerId, out var pw) ? pw.DisplayName
                        : managedWorkers.TryGetValue(l.WorkerId, out var mw) ? mw.DisplayName
                        : l.WorkerId.ToString("N")[..8];
                    return new AiAccountWorkerRefDto(
                        l.WorkerId,
                        name,
                        l.IsPrimary,
                        pw?.SchedulingEnabled ?? false,
                        pw?.IsPaused ?? false,
                        l.LinkedAtUtc);
                })
                .OrderBy(l => l.WorkerName)
                .ToArray();

            var acctUsage = usageEntries.Where(u => u.AccountId == account.Id).ToList();
            var usage24 = AggregateUsage(acctUsage.Where(u => u.RecordedAtUtc >= since24h));
            var usageTotal = AggregateUsage(acctUsage);

            latestByAccount.TryGetValue(account.Id, out var latest);
            result.Add(ToSummaryDto(
                account,
                activeExecutions.GetValueOrDefault(account.Id, 0),
                acctLinks,
                latest is null ? null : ToSnapshotDto(latest),
                usage24,
                usageTotal));
        }

        return result;
    }

    public async Task<AiAccountDetailDto?> GetAccountAsync(Guid accountId, CancellationToken ct = default)
    {
        var accounts = await ListAccountsAsync(ct);
        var summary = accounts.FirstOrDefault(a => a.Id == accountId);
        if (summary is null) return null;

        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var history = await db.AiQuotaSnapshots.AsNoTracking()
            .Where(s => s.AccountId == accountId)
            .OrderByDescending(s => s.CapturedAtUtc)
            .Take(50)
            .ToListAsync(ct);

        var usage = await db.AiUsageLedger.AsNoTracking()
            .Where(u => u.AccountId == accountId)
            .OrderByDescending(u => u.RecordedAtUtc)
            .Take(100)
            .ToListAsync(ct);

        return new AiAccountDetailDto(summary, history.Select(ToSnapshotDto).ToArray(), usage.ToArray());
    }

    public async Task<AiAccountSummaryDto> UpsertAccountAsync(Guid? accountId, AiAccountUpsertInput input, CancellationToken ct = default)
    {
        ValidateInput(input);
        var nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var normalizedProvider = input.Provider.Trim().ToLowerInvariant();
        var modelsJson = JsonSerializer.Serialize(
            (input.SupportedModels ?? []).Where(m => !string.IsNullOrWhiteSpace(m)).Select(m => m.Trim()).Distinct().ToArray(),
            FactoryJson.Options);

        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        AiAccount? entity = accountId.HasValue
            ? await db.AiAccounts.FirstOrDefaultAsync(a => a.Id == accountId.Value, ct)
            : null;

        if (entity is null)
        {
            entity = new AiAccount
            {
                Id = accountId ?? Guid.NewGuid(),
                DisplayName = input.DisplayName.Trim(),
                Provider = normalizedProvider,
                SubscriptionType = CleanOptional(input.SubscriptionType),
                AccountEmail = CleanOptional(input.AccountEmail),
                SupportedModelsJson = modelsJson,
                DefaultModel = CleanOptional(input.DefaultModel),
                DefaultEffort = CleanOptional(input.DefaultEffort),
                MaxConcurrentExecutions = Math.Clamp(input.MaxConcurrentExecutions, 1, 16),
                IsEnabled = input.IsEnabled,
                Notes = CleanOptional(input.Notes),
                CreatedAtUtc = nowMs,
                UpdatedAtUtc = nowMs
            };
            db.AiAccounts.Add(entity);
        }
        else
        {
            entity.DisplayName = input.DisplayName.Trim();
            entity.Provider = normalizedProvider;
            entity.SubscriptionType = CleanOptional(input.SubscriptionType);
            entity.AccountEmail = CleanOptional(input.AccountEmail);
            if (input.SupportedModels is not null)
                entity.SupportedModelsJson = modelsJson;
            entity.DefaultModel = CleanOptional(input.DefaultModel);
            entity.DefaultEffort = CleanOptional(input.DefaultEffort);
            entity.MaxConcurrentExecutions = Math.Clamp(input.MaxConcurrentExecutions, 1, 16);
            entity.IsEnabled = input.IsEnabled;
            entity.Notes = CleanOptional(input.Notes);
            entity.UpdatedAtUtc = nowMs;
        }

        await db.SaveChangesAsync(ct);
        _store.RecordAuditLog(entity.Id.ToString("N"), "ai_account_saved", $"Saved AI account '{entity.DisplayName}' ({entity.Provider}).", true);
        await _realtime.BroadcastAsync("ai_accounts.changed", new { accountId = entity.Id }, ct);
        return (await ListAccountsAsync(ct)).First(a => a.Id == entity.Id);
    }

    public async Task<bool> DeleteAccountAsync(Guid accountId, CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var entity = await db.AiAccounts.FirstOrDefaultAsync(a => a.Id == accountId, ct);
        if (entity is null) return false;

        var poolEntries = await db.WorkerPool.Where(p => p.AiAccountId == accountId).ToListAsync(ct);
        foreach (var entry in poolEntries)
            entry.AiAccountId = null;

        var links = await db.AiAccountWorkerLinks.Where(l => l.AccountId == accountId).ToListAsync(ct);
        db.AiAccountWorkerLinks.RemoveRange(links);
        db.AiAccounts.Remove(entity);
        await db.SaveChangesAsync(ct);

        _store.RecordAuditLog(accountId.ToString("N"), "ai_account_deleted", $"Deleted AI account '{entity.DisplayName}'.", true);
        await _realtime.BroadcastAsync("ai_accounts.changed", new { accountId }, ct);
        return true;
    }

    public async Task<AiAccountSummaryDto?> LinkWorkerAsync(Guid accountId, Guid workerId, bool isPrimary = true, CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var account = await db.AiAccounts.FirstOrDefaultAsync(a => a.Id == accountId, ct);
        if (account is null) return null;

        var workerExists = await db.WorkerPool.AnyAsync(p => p.WorkerId == workerId, ct) ||
                           await db.Workers.AnyAsync(w => w.Id == workerId, ct);
        if (!workerExists)
            throw new InvalidOperationException($"Worker '{workerId}' was not found.");

        var nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        if (isPrimary)
        {
            var existingForWorker = await db.AiAccountWorkerLinks.Where(l => l.WorkerId == workerId && l.AccountId != accountId).ToListAsync(ct);
            foreach (var link in existingForWorker) link.IsPrimary = false;
        }

        var existingLink = await db.AiAccountWorkerLinks.FirstOrDefaultAsync(l => l.AccountId == accountId && l.WorkerId == workerId, ct);
        if (existingLink is null)
        {
            db.AiAccountWorkerLinks.Add(new AiAccountWorkerLink
            {
                AccountId = accountId,
                WorkerId = workerId,
                IsPrimary = isPrimary,
                LinkedAtUtc = nowMs
            });
        }
        else
        {
            existingLink.IsPrimary = isPrimary;
        }

        if (isPrimary)
        {
            var poolEntry = await db.WorkerPool.FirstOrDefaultAsync(p => p.WorkerId == workerId, ct);
            if (poolEntry is not null)
            {
                poolEntry.AiAccountId = accountId;
                poolEntry.UpdatedAtUtc = nowMs;
            }
        }

        await db.SaveChangesAsync(ct);
        _store.RecordAuditLog(accountId.ToString("N"), "ai_account_worker_linked", $"Linked worker {workerId} to '{account.DisplayName}' (primary={isPrimary}).", true);
        await _realtime.BroadcastAsync("ai_accounts.changed", new { accountId, workerId }, ct);
        return (await ListAccountsAsync(ct)).FirstOrDefault(a => a.Id == accountId);
    }

    public async Task<bool> UnlinkWorkerAsync(Guid accountId, Guid workerId, CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var link = await db.AiAccountWorkerLinks.FirstOrDefaultAsync(l => l.AccountId == accountId && l.WorkerId == workerId, ct);
        if (link is null) return false;

        db.AiAccountWorkerLinks.Remove(link);
        var poolEntry = await db.WorkerPool.FirstOrDefaultAsync(p => p.WorkerId == workerId && p.AiAccountId == accountId, ct);
        if (poolEntry is not null)
        {
            poolEntry.AiAccountId = null;
            poolEntry.UpdatedAtUtc = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        }

        await db.SaveChangesAsync(ct);
        _store.RecordAuditLog(accountId.ToString("N"), "ai_account_worker_unlinked", $"Unlinked worker {workerId}.", true);
        await _realtime.BroadcastAsync("ai_accounts.changed", new { accountId, workerId }, ct);
        return true;
    }

    public async Task<AiAccountSummaryDto?> ClearCooldownAsync(Guid accountId, CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var account = await db.AiAccounts.FirstOrDefaultAsync(a => a.Id == accountId, ct);
        if (account is null) return null;

        account.CooldownUntilUtc = null;
        account.CooldownReason = null;
        account.UpdatedAtUtc = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        await db.SaveChangesAsync(ct);

        _store.RecordAuditLog(accountId.ToString("N"), "ai_account_cooldown_cleared", $"Cleared cooldown for '{account.DisplayName}'.", true);
        await _realtime.BroadcastAsync("ai_accounts.changed", new { accountId }, ct);
        return (await ListAccountsAsync(ct)).FirstOrDefault(a => a.Id == accountId);
    }

    public async Task<AiAccountSummaryDto?> SetCooldownAsync(Guid accountId, int minutes, string reason, CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var account = await db.AiAccounts.FirstOrDefaultAsync(a => a.Id == accountId, ct);
        if (account is null) return null;

        var now = DateTimeOffset.UtcNow;
        account.CooldownUntilUtc = now.AddMinutes(Math.Clamp(minutes, 1, 10080)).ToUnixTimeMilliseconds();
        account.CooldownReason = string.IsNullOrWhiteSpace(reason) ? "Manual cooldown" : reason.Trim();
        account.UpdatedAtUtc = now.ToUnixTimeMilliseconds();
        await db.SaveChangesAsync(ct);

        _store.RecordAuditLog(accountId.ToString("N"), "ai_account_cooldown_set", $"Set cooldown ({minutes}m) for '{account.DisplayName}': {account.CooldownReason}.", true);
        await _realtime.BroadcastAsync("ai_accounts.changed", new { accountId }, ct);
        return (await ListAccountsAsync(ct)).FirstOrDefault(a => a.Id == accountId);
    }

    public async Task<AiAccountSummaryDto?> VerifyAccountViaWorkerAsync(Guid accountId, Guid? preferredWorkerId = null, CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var account = await db.AiAccounts.FirstOrDefaultAsync(a => a.Id == accountId, ct);
        if (account is null) return null;

        var linkIds = await db.AiAccountWorkerLinks
            .Where(l => l.AccountId == accountId)
            .OrderByDescending(l => l.IsPrimary)
            .Select(l => l.WorkerId)
            .ToListAsync(ct);

        var targetWorkerId = preferredWorkerId ?? linkIds.FirstOrDefault();
        if (targetWorkerId == Guid.Empty)
            throw new InvalidOperationException("No worker is linked to this AI account yet. Link a worker before verifying.");

        var worker = _store.GetWorker(targetWorkerId);
        if (worker is null)
            throw new InvalidOperationException($"Linked worker '{targetWorkerId}' is not registered in the Worker Pool.");

        var selection = new WorkerAiSelection(account.Provider, account.DefaultModel, account.DefaultEffort);
        var obs = await _probe.RefreshAsync(worker, selection, models: true, ct);
        _store.SaveWorkerAiObservation(targetWorkerId, obs);
        _store.RecordAuditLog(accountId.ToString("N"), "ai_account_verified",
            $"Verified '{account.DisplayName}' via worker '{worker.Public.Connection.Name}': auth={obs.Authentication}.", true);
        await _realtime.BroadcastAsync("ai_accounts.changed", new { accountId, workerId = targetWorkerId }, ct);
        return (await ListAccountsAsync(ct)).FirstOrDefault(a => a.Id == accountId);
    }

    public async Task<QuotaOverviewDto> GetQuotaOverviewAsync(CancellationToken ct = default)
    {
        var accounts = (await ListAccountsAsync(ct)).ToArray();
        await using var db = await _dbFactory.CreateDbContextAsync(ct);

        var latestSnapshots = await db.AiQuotaSnapshots.AsNoTracking()
            .Where(s => s.WorkerId != null)
            .OrderByDescending(s => s.CapturedAtUtc)
            .Take(200)
            .ToListAsync(ct);

        var dedupWorkerSnapshots = new List<AiQuotaSnapshotDto>();
        var seenWorkers = new HashSet<Guid>();
        foreach (var snap in latestSnapshots)
        {
            if (snap.WorkerId.HasValue && seenWorkers.Add(snap.WorkerId.Value))
                dedupWorkerSnapshots.Add(ToSnapshotDto(snap));
        }

        var recentUsage = await db.AiUsageLedger.AsNoTracking()
            .OrderByDescending(u => u.RecordedAtUtc)
            .Take(100)
            .ToArrayAsync(ct);

        var nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var activeCooldowns = accounts.Count(a => a.CooldownUntilUtc.HasValue && a.CooldownUntilUtc.Value > nowMs);
        var exhausted = accounts.Count(a =>
            a.LatestQuota?.RateLimitStatus is nameof(QuotaRateLimitStatus.Exhausted) or nameof(QuotaRateLimitStatus.Cooldown));

        return new QuotaOverviewDto(
            accounts,
            dedupWorkerSnapshots.ToArray(),
            recentUsage,
            activeCooldowns,
            exhausted,
            "Provider-reported values come directly from worker CLI probes; locally measured values are counted from executions. Unknown fields reflect unsupported provider telemetry and are never fabricated.");
    }

    private static void ValidateInput(AiAccountUpsertInput input)
    {
        if (string.IsNullOrWhiteSpace(input.DisplayName) || input.DisplayName.Trim().Length > 100)
            throw new ArgumentException("Display name is required (1-100 chars).");
        if (input.Provider.Trim().ToLowerInvariant() is not ("agy" or "codex"))
            throw new ArgumentException("Provider must be 'agy' or 'codex'.");
    }

    private static string? CleanOptional(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static string[] ParseModels(string json)
    {
        try
        {
            return JsonSerializer.Deserialize<string[]>(json, FactoryJson.Options) ?? [];
        }
        catch
        {
            return [];
        }
    }

    private static AiUsageAggregateDto AggregateUsage(IEnumerable<AiUsageLedgerEntry> entries)
    {
        var list = entries.ToList();
        return list.Count == 0
            ? new AiUsageAggregateDto(0, 0, 0, nameof(TelemetrySource.LocallyMeasured))
            : new AiUsageAggregateDto(
                list.Sum(e => e.RequestCount),
                list.Sum(e => e.InputTokens),
                list.Sum(e => e.OutputTokens),
                nameof(TelemetrySource.LocallyMeasured));
    }

    private static AiQuotaSnapshotDto ToSnapshotDto(AiQuotaSnapshot s) => new(
        s.Id,
        s.AccountId,
        s.WorkerId,
        s.Provider,
        s.DataSource.ToString(),
        s.RequestsUsed,
        s.RequestsLimit,
        s.TokensInput,
        s.TokensOutput,
        s.PrimaryRemainingPercent,
        s.SecondaryRemainingPercent,
        s.CreditsBalance,
        s.PrimaryResetAtUtc,
        s.SecondaryResetAtUtc,
        s.RateLimitStatus.ToString(),
        s.DiagnosticMessage,
        s.CapturedAtUtc);

    private static AiAccountSummaryDto ToSummaryDto(
        AiAccount a,
        int activeExecutions,
        AiAccountWorkerRefDto[] linkedWorkers,
        AiQuotaSnapshotDto? latestQuota,
        AiUsageAggregateDto usage24h,
        AiUsageAggregateDto usageTotal) => new(
            a.Id,
            a.DisplayName,
            a.Provider,
            a.SubscriptionType,
            a.AccountEmail,
            ParseModels(a.SupportedModelsJson),
            a.DefaultModel,
            a.DefaultEffort,
            a.MaxConcurrentExecutions,
            activeExecutions,
            a.AuthStatus,
            a.LastVerifiedAtUtc,
            a.IsEnabled,
            a.CooldownUntilUtc,
            a.CooldownReason,
            a.Notes,
            a.CreatedAtUtc,
            a.UpdatedAtUtc,
            linkedWorkers,
            latestQuota,
            usage24h,
            usageTotal);
}
