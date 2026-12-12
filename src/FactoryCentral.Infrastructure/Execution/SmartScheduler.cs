using System.Globalization;
using System.Text.Json;
using FactoryCentral.Application.Contracts;
using FactoryCentral.Domain.AiAccounts;
using FactoryCentral.Domain.ControlCenter;
using FactoryCentral.Domain.Execution;
using FactoryCentral.Domain.Workers;
using FactoryCentral.Infrastructure.Connectivity;
using FactoryCentral.Infrastructure.ControlCenter;
using FactoryCentral.Infrastructure.Persistence;
using FactoryCentral.Infrastructure.Workers;
using Microsoft.EntityFrameworkCore;

namespace FactoryCentral.Infrastructure.Execution;

public sealed record SchedulerCandidateDiagnostic(
    Guid WorkerId,
    string WorkerName,
    bool Eligible,
    string? Reason,
    int EffectivePriority);

public sealed record SchedulerDispatchDecision(
    TaskExecution Job,
    WorkerPoolEntry? SelectedWorker,
    WorkerAiSelection? SelectedAi,
    Guid? SelectedAccountId,
    string? BlockedReason,
    SchedulerCandidateDiagnostic[] CandidateDiagnostics);

public sealed class SmartScheduler
{
    private readonly IDbContextFactory<FactoryCentralDbContext> _dbFactory;
    private readonly ControlCenterStore _store;
    private readonly ExecutionPool _pool;
    private readonly ActiveTerminalTracker _terminals;
    private readonly AgentPolicyService _policy;
    private readonly WorkerSshClient _ssh;

    public SmartScheduler(
        IDbContextFactory<FactoryCentralDbContext> dbFactory,
        ControlCenterStore store,
        ExecutionPool pool,
        ActiveTerminalTracker terminals,
        AgentPolicyService policy,
        WorkerSshClient ssh)
    {
        _dbFactory = dbFactory;
        _store = store;
        _pool = pool;
        _terminals = terminals;
        _policy = policy;
        _ssh = ssh;
    }

    public async Task<SchedulerDispatchDecision?> EvaluateJobAsync(
        TaskExecution job,
        bool probeLiveSsh,
        CancellationToken ct)
    {
        var now = DateTimeOffset.UtcNow;
        var nowMs = now.ToUnixTimeMilliseconds();

        if (!string.IsNullOrWhiteSpace(job.ScheduledForUtc) &&
            DateTimeOffset.TryParse(job.ScheduledForUtc, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var schedAt) &&
            schedAt > now)
        {
            return new(job, null, null, null, $"Delayed until {schedAt:O}.", []);
        }

        if (job.ExecutionType == "feature" &&
            !string.IsNullOrWhiteSpace(job.DependencyStatus) &&
            job.DependencyStatus != "Eligible")
        {
            return new(job, null, null, null, job.DependencyDetail ?? $"Blocked by dependency status: {job.DependencyStatus}.", []);
        }

        await using var db = await _dbFactory.CreateDbContextAsync(ct);

        ProjectConfig? project = null;
        if (job.RepositoryId.HasValue)
            project = await db.Projects.AsNoTracking().FirstOrDefaultAsync(p => p.Id == job.RepositoryId.Value, ct);
        else if (!string.IsNullOrWhiteSpace(job.IssueKey) && job.IssueKey.Contains('-'))
        {
            var projKey = job.IssueKey[..job.IssueKey.LastIndexOf('-')].ToUpperInvariant();
            project = await db.Projects.AsNoTracking().FirstOrDefaultAsync(p => p.JiraProjectKey == projKey, ct);
        }

        if (project is not null)
        {
            if (!project.IsExecutionEnabled)
                return new(job, null, null, null, $"Project '{project.Name}' execution is disabled.", []);

            var projectActiveCount = await db.TaskExecutions.AsNoTracking()
                .CountAsync(e => e.RepositoryId == project.Id &&
                    (e.Status == "Preparing" || e.Status == "Coding" || e.Status == "Verifying" || e.Status == "Delivering"), ct);
            if (projectActiveCount >= Math.Max(1, project.MaxConcurrency))
                return new(job, null, null, null,
                    $"Project '{project.Name}' concurrency limit reached ({projectActiveCount}/{project.MaxConcurrency}).", []);
        }

        var poolWorkers = await db.WorkerPool.AsNoTracking().OrderBy(p => p.Priority).ThenBy(p => p.DisplayName).ToListAsync(ct);
        if (poolWorkers.Count == 0)
            return new(job, null, null, null, "No workers are registered in the Worker Pool.", []);

        var assignments = await db.ProjectWorkerAssignments.AsNoTracking().ToListAsync(ct);
        var projectAssignedWorkerIds = project is null
            ? new HashSet<Guid>()
            : assignments.Where(a => a.ProjectId == project.Id).Select(a => a.WorkerId).ToHashSet();
        var workerAssignedProjectIds = assignments.GroupBy(a => a.WorkerId)
            .ToDictionary(g => g.Key, g => g.Select(x => x.ProjectId).ToHashSet());

        var managedWorkers = await db.Workers.AsNoTracking().Where(w => !w.IsDeleted).ToDictionaryAsync(w => w.Id, ct);
        var accounts = await db.AiAccounts.AsNoTracking().ToDictionaryAsync(a => a.Id, ct);
        var latestSnapshots = (await db.AiQuotaSnapshots.AsNoTracking()
            .OrderByDescending(s => s.CapturedAtUtc)
            .ToListAsync(ct))
            .Where(s => s.AccountId.HasValue)
            .GroupBy(s => s.AccountId!.Value)
            .ToDictionary(g => g.Key, g => g.First());

        var activeExecutions = await db.TaskExecutions.AsNoTracking()
            .Where(e => e.Status == "Preparing" || e.Status == "Coding" || e.Status == "Verifying" ||
                        e.Status == "Delivering" || e.Status == "Recovery Required")
            .ToListAsync(ct);
        var busyWorkerIds = activeExecutions.Where(e => e.WorkerId.HasValue).Select(e => e.WorkerId!.Value).ToHashSet();
        var activeByAccount = activeExecutions.Where(e => e.AiAccountId.HasValue)
            .GroupBy(e => e.AiAccountId!.Value)
            .ToDictionary(g => g.Key, g => g.Count());

        var insideDocker = Environment.GetEnvironmentVariable("DOTNET_RUNNING_IN_CONTAINER") == "true";
        var diagnostics = new List<SchedulerCandidateDiagnostic>();
        var eligibleCandidates = new List<(WorkerPoolEntry Pool, WorkerAiSelection Selection, Guid? AccountId, int EffectivePriority)>();

        foreach (var candidate in poolWorkers)
        {
            var wid = candidate.WorkerId;
            var prioOverride = project is null ? null
                : assignments.FirstOrDefault(a => a.ProjectId == project.Id && a.WorkerId == wid)?.PriorityOverride;
            var effectivePrio = prioOverride ?? candidate.Priority;

            if (job.WorkerId.HasValue && job.WorkerId.Value != wid)
            {
                diagnostics.Add(new(wid, candidate.DisplayName, false, "Pinned to another worker.", effectivePrio));
                continue;
            }
            if (!candidate.SchedulingEnabled)
            {
                diagnostics.Add(new(wid, candidate.DisplayName, false, "Scheduling disabled in Worker Pool.", effectivePrio));
                continue;
            }
            if (candidate.IsDraining)
            {
                diagnostics.Add(new(wid, candidate.DisplayName, false, "Worker is draining.", effectivePrio));
                continue;
            }
            if (candidate.IsPaused)
            {
                diagnostics.Add(new(wid, candidate.DisplayName, false, $"Worker paused: {candidate.PausedReason ?? "manual pause"}.", effectivePrio));
                continue;
            }
            if (candidate.ProtectedPrivateKey is null || candidate.SshStatus == "needs_key")
            {
                diagnostics.Add(new(wid, candidate.DisplayName, false, "Worker SSH key missing.", effectivePrio));
                continue;
            }
            if (managedWorkers.TryGetValue(wid, out var mw))
            {
                if (mw.RuntimeState != RuntimeState.Running)
                {
                    diagnostics.Add(new(wid, candidate.DisplayName, false, $"Container runtime is '{mw.RuntimeState}' (not Running).", effectivePrio));
                    continue;
                }
                if (mw.AuthState != AuthState.Authenticated)
                {
                    diagnostics.Add(new(wid, candidate.DisplayName, false, $"AI authentication is '{mw.AuthState}' (authenticate and verify AI CLI before dispatch).", effectivePrio));
                    continue;
                }
            }
            if (_pool.IsWorkerBusy(wid) || busyWorkerIds.Contains(wid))
            {
                diagnostics.Add(new(wid, candidate.DisplayName, false, "Worker holds an active execution lease.", effectivePrio));
                continue;
            }
            if (_terminals.HasActiveSession(wid))
            {
                diagnostics.Add(new(wid, candidate.DisplayName, false, "Interactive terminal session is active.", effectivePrio));
                continue;
            }

            if (project is not null)
            {
                var workerProjects = workerAssignedProjectIds.GetValueOrDefault(wid);
                if (projectAssignedWorkerIds.Count > 0 && !projectAssignedWorkerIds.Contains(wid))
                {
                    diagnostics.Add(new(wid, candidate.DisplayName, false, $"Not assigned to project '{project.Name}'.", effectivePrio));
                    continue;
                }
                if (workerProjects is { Count: > 0 } && !workerProjects.Contains(project.Id))
                {
                    diagnostics.Add(new(wid, candidate.DisplayName, false, $"Assigned to other projects (excludes '{project.Name}').", effectivePrio));
                    continue;
                }
            }

            var aiState = _store.GetWorkerAi(wid);
            var selection = aiState.Selection;
            if (selection is null)
            {
                diagnostics.Add(new(wid, candidate.DisplayName, false, "No AI provider configured on worker.", effectivePrio));
                continue;
            }

            if (project?.PreferredProvider is { Length: > 0 } reqProv &&
                !string.Equals(selection.Provider, reqProv, StringComparison.OrdinalIgnoreCase))
            {
                diagnostics.Add(new(wid, candidate.DisplayName, false, $"Provider '{selection.Provider}' does not match project preferred '{reqProv}'.", effectivePrio));
                continue;
            }

            if (project?.PreferredModel is { Length: > 0 } reqModel)
            {
                var supported = DeserializeModels(candidate.SupportedModelsJson);
                if (supported.Length > 0 && !supported.Contains(reqModel, StringComparer.OrdinalIgnoreCase))
                {
                    diagnostics.Add(new(wid, candidate.DisplayName, false, $"Model '{reqModel}' is not in worker's supported models.", effectivePrio));
                    continue;
                }
                selection = selection with { Model = reqModel };
            }

            if (candidate.AiAccountId is { } acctId && accounts.TryGetValue(acctId, out var account))
            {
                if (!account.IsEnabled)
                {
                    diagnostics.Add(new(wid, candidate.DisplayName, false, $"AI account '{account.DisplayName}' is disabled.", effectivePrio));
                    continue;
                }
                if (account.CooldownUntilUtc.HasValue && account.CooldownUntilUtc.Value > nowMs)
                {
                    var until = DateTimeOffset.FromUnixTimeMilliseconds(account.CooldownUntilUtc.Value).ToString("HH:mm:ss 'UTC'");
                    diagnostics.Add(new(wid, candidate.DisplayName, false, $"AI account '{account.DisplayName}' in cooldown until {until}.", effectivePrio));
                    continue;
                }
                if (latestSnapshots.TryGetValue(acctId, out var snap) && snap.RateLimitStatus == QuotaRateLimitStatus.Exhausted)
                {
                    diagnostics.Add(new(wid, candidate.DisplayName, false, $"AI account '{account.DisplayName}' quota exhausted.", effectivePrio));
                    continue;
                }
                var acctActive = activeByAccount.GetValueOrDefault(acctId, 0);
                if (acctActive >= Math.Max(1, account.MaxConcurrentExecutions))
                {
                    diagnostics.Add(new(wid, candidate.DisplayName, false, $"AI account '{account.DisplayName}' concurrency limit ({acctActive}/{account.MaxConcurrentExecutions}) reached.", effectivePrio));
                    continue;
                }
            }

            var policyReason = await _policy.CheckAsync(selection.Provider, wid, ct);
            if (policyReason is not null)
            {
                diagnostics.Add(new(wid, candidate.DisplayName, false, policyReason, effectivePrio));
                continue;
            }

            if (probeLiveSsh)
            {
                var storedRef = _store.GetWorker(wid);
                if (storedRef is null)
                {
                    diagnostics.Add(new(wid, candidate.DisplayName, false, "Worker connection entry missing.", effectivePrio));
                    continue;
                }
                if (insideDocker && string.IsNullOrWhiteSpace(storedRef.Public.Connection.Network))
                {
                    diagnostics.Add(new(wid, candidate.DisplayName, false, "Worker is not on Docker bridge network.", effectivePrio));
                    continue;
                }
                var sshCheck = await _ssh.Run(storedRef, null, null, 8, ct);
                if (!sshCheck.Success || sshCheck.SshStatus != "connected")
                {
                    _store.RecordWorkerEvent(storedRef, Guid.NewGuid().ToString("N"), null,
                        new(wid, candidate.DisplayName, null, null, null, sshCheck));
                    diagnostics.Add(new(wid, candidate.DisplayName, false, $"SSH check failed: {sshCheck.Message}", effectivePrio));
                    continue;
                }
            }

            diagnostics.Add(new(wid, candidate.DisplayName, true, "Eligible", effectivePrio));
            eligibleCandidates.Add((candidate, selection, candidate.AiAccountId, effectivePrio));
        }

        if (eligibleCandidates.Count == 0)
        {
            var summary = string.Join(" | ", diagnostics.Take(4).Select(d => $"{d.WorkerName}: {d.Reason}"));
            return new(job, null, null, null,
                string.IsNullOrWhiteSpace(summary) ? "No eligible workers available." : summary,
                diagnostics.ToArray());
        }

        var chosen = eligibleCandidates
            .OrderBy(c => c.EffectivePriority)
            .ThenBy(c => c.Pool.DisplayName, StringComparer.OrdinalIgnoreCase)
            .First();

        return new(job, chosen.Pool, chosen.Selection, chosen.AccountId, null, diagnostics.ToArray());
    }

    private static string[] DeserializeModels(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return [];
        try { return JsonSerializer.Deserialize<string[]>(json, FactoryJson.Options) ?? []; }
        catch { return []; }
    }
}
