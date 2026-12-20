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
using Microsoft.Extensions.Configuration;

namespace FactoryCentral.Infrastructure.Execution;

public sealed record WorkerIdleDiagnostic(
    string Category,
    string Reason);

public sealed record ExecutionDashboardSummary(
    int TotalWorkers,
    int EligibleWorkers,
    int BusyWorkers,
    int IdleEligibleWorkers,
    int UnavailableWorkers,
    int RunnableTasks,
    int DependencyBlockedTasks,
    int EffectiveConcurrencyLimit,
    int? ConfiguredConcurrencyLimit,
    string ConcurrencyMode,
    double WorkerUtilizationPercent,
    bool DispatchPaused,
    Dictionary<Guid, WorkerIdleDiagnostic> WorkerIdleReasons);

public sealed record WorkerEligibilityAssessment(
    bool SchedulingEnabled,
    bool IsPaused,
    bool IsDraining,
    bool DispatchReady,
    string SchedulingState,
    string EligibilityState,
    string Reason,
    bool HasCapacity);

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

public sealed record QueueJobDiagnostic(
    string State,
    bool Dispatchable,
    string? SelectedWorker,
    string? Reason,
    string? RootBlockingIssue,
    int? RequirementVersion,
    string? BaselineClassification,
    string? RecoveryActionReason,
    IEnumerable<SchedulerCandidateDiagnostic> Candidates);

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

    public Task<SchedulerDispatchDecision?> EvaluateJobAsync(
        TaskExecution job,
        bool probeLiveSsh,
        CancellationToken ct) =>
        EvaluateJobAsync(job, probeLiveSsh, preVerifiedSshWorkerIds: null, reservedWorkerIds: null, additionalProjectActiveCount: null, additionalAccountActiveCount: null, ct: ct);

    public async Task<SchedulerDispatchDecision?> EvaluateJobAsync(
        TaskExecution job,
        bool probeLiveSsh,
        IReadOnlySet<Guid>? preVerifiedSshWorkerIds,
        IReadOnlySet<Guid>? reservedWorkerIds,
        IReadOnlyDictionary<Guid, int>? additionalProjectActiveCount,
        IReadOnlyDictionary<Guid, int>? additionalAccountActiveCount,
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
            if (!project.IsExecutionEnabled && job.ExecutionType != "devops")
                return new(job, null, null, null, $"Project '{project.Name}' execution is disabled.", []);

            var projSlug = (project.KnowledgeProjectId ?? project.Name ?? "").Trim();
            if (_store.IsProjectReconciling(projSlug) ||
                await IsProjectAwaitingReconciliationInDbAsync(db, projSlug, job.IssueKey, ct))
            {
                return new(job, null, null, null,
                    $"Awaiting Requirement Reconciliation: requirement revision sync/reconciliation is in progress for '{project.Name}'.", []);
            }

            if (job.ExecutionType == "feature" &&
                await GetTicketBaselineMismatchAsync(db, job.IssueKey, ct) is { } baselineReason)
            {
                return new(job, null, null, null, baselineReason, []);
            }
        }

        if (job.ExecutionType == "feature" &&
            !string.IsNullOrWhiteSpace(job.DependencyStatus) &&
            job.DependencyStatus != "Eligible")
        {
            return new(job, null, null, null, job.DependencyDetail ?? $"Blocked by dependency status: {job.DependencyStatus}.", []);
        }

        if (ControlCenterStore.JobResourceBusyInDb(db, job, includeQueued: false))
        {
            return new(job, null, null, null,
                $"Repository conflict: active execution or merge reservation already holds '{job.Branch ?? job.IssueKey}'.", []);
        }

        if (project is not null && project.MaxConcurrency > 0)
        {
            var projectActiveCount = await db.TaskExecutions.AsNoTracking()
                .CountAsync(e => e.RepositoryId == project.Id &&
                    (e.Status == "Preparing" || e.Status == "Coding" || e.Status == "Verifying" || e.Status == "Delivering"), ct);
            if (additionalProjectActiveCount is not null && additionalProjectActiveCount.TryGetValue(project.Id, out var extraProj))
                projectActiveCount += extraProj;
            if (projectActiveCount >= project.MaxConcurrency)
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
        var eligibleCandidates = new List<(WorkerPoolEntry Pool, WorkerAiSelection Selection, Guid? AccountId, int EffectivePriority, bool IsPinned, double RemainingQuotaPercent)>();

        var requiresMultimodal = await DoesJobRequireMultimodalAsync(db, job, ct);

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
            if (job.ExecutionType == "devops" && (!candidate.IsManagedWorker || !managedWorkers.ContainsKey(wid)))
            {
                diagnostics.Add(new(wid, candidate.DisplayName, false, "DevOps requires an isolated managed AGY or Codex worker.", effectivePrio));
                continue;
            }

            var isPinnedToProject = false;
            if (project is not null)
            {
                var workerProjects = workerAssignedProjectIds.GetValueOrDefault(wid);
                isPinnedToProject = workerProjects is not null && workerProjects.Contains(project.Id);
                // Workers pinned to specific other projects cannot run this project;
                // workers with no project assignments are "Shared (All Projects)" and remain eligible as fallback.
                if (workerProjects is { Count: > 0 } && !isPinnedToProject)
                {
                    diagnostics.Add(new(wid, candidate.DisplayName, false, $"Not assigned to project '{project.Name}'.", effectivePrio));
                    continue;
                }
            }

            managedWorkers.TryGetValue(wid, out var mw);
            var aiState = _store.GetWorkerAi(wid);
            AiAccount? account = null;
            QuotaRateLimitStatus? quotaStatus = null;
            int? acctActive = null;
            if (candidate.AiAccountId is { } acctId && accounts.TryGetValue(acctId, out account))
            {
                if (latestSnapshots.TryGetValue(acctId, out var snap))
                    quotaStatus = snap.RateLimitStatus;
                acctActive = activeByAccount.GetValueOrDefault(acctId, 0) +
                             (additionalAccountActiveCount?.GetValueOrDefault(acctId, 0) ?? 0);
            }

            var hasLease = _pool.IsWorkerBusy(wid) || busyWorkerIds.Contains(wid) || (reservedWorkerIds?.Contains(wid) ?? false);
            var hasTerm = _terminals.HasActiveSession(wid);
            var assessment = EvaluateWorkerEligibility(candidate, mw, aiState, account, quotaStatus,
                hasLease, hasTerm, nowMs, acctActive, requiresMultimodal);

            if (!assessment.DispatchReady || !assessment.HasCapacity)
            {
                diagnostics.Add(new(wid, candidate.DisplayName, false, assessment.Reason, effectivePrio));
                continue;
            }

            var selection = aiState.Selection!;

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

            var policyReason = await _policy.CheckAsync(selection.Provider, wid, ct);
            if (policyReason is not null)
            {
                diagnostics.Add(new(wid, candidate.DisplayName, false, policyReason, effectivePrio));
                continue;
            }

            if (probeLiveSsh && (preVerifiedSshWorkerIds is null || !preVerifiedSshWorkerIds.Contains(wid)))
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

            var obsQuota = AssessObservationQuota(aiState.Observation, nowMs);

            diagnostics.Add(new(wid, candidate.DisplayName, true, "Eligible", effectivePrio));
            eligibleCandidates.Add((candidate, selection, candidate.AiAccountId, effectivePrio, isPinnedToProject, obsQuota.MinRemainingPercent));
        }

        if (eligibleCandidates.Count == 0)
        {
            var summary = string.Join(" | ", diagnostics.Take(4).Select(d => $"{d.WorkerName}: {d.Reason}"));
            return new(job, null, null, null,
                string.IsNullOrWhiteSpace(summary) ? "No eligible workers available." : summary,
                diagnostics.ToArray());
        }

        // Enforce Developer != Reviewer role separation and reassign failing fix loops when alternative workers exist.
        var selectionPool = eligibleCandidates;
        if (string.Equals(job.ExecutionType, "pr_review", StringComparison.OrdinalIgnoreCase) && !job.WorkerId.HasValue)
        {
            var devWorkerId = _store.GetDeveloperWorkerIdForTask(job.TaskId);
            if (devWorkerId.HasValue)
            {
                var independentReviewers = selectionPool.Where(c => c.Pool.WorkerId != devWorkerId.Value).ToList();
                if (independentReviewers.Count > 0)
                {
                    diagnostics.Add(new(devWorkerId.Value, "developer-self-review", false,
                        "Excluded authoring worker from independent PR review.", 999));
                    selectionPool = independentReviewers;
                }
            }
        }
        else if (string.Equals(job.ExecutionType, "review_fix", StringComparison.OrdinalIgnoreCase) &&
                 !job.WorkerId.HasValue &&
                 (job.AttemptCount > 0 || _store.CountReviewFixRounds(job.TaskId) >= 2))
        {
            var prevFixWorkerId = _store.GetLatestFixWorkerIdForTask(job.TaskId);
            if (prevFixWorkerId.HasValue)
            {
                var altFixWorkers = selectionPool.Where(c => c.Pool.WorkerId != prevFixWorkerId.Value).ToList();
                if (altFixWorkers.Count > 0)
                {
                    diagnostics.Add(new(prevFixWorkerId.Value, "previous-fix-worker", false,
                        "Reassigned review-fix job after prior failure/loop to break ineffective correction loop.", 999));
                    selectionPool = altFixWorkers;
                }
            }
        }

        var chosen = selectionPool
            .OrderByDescending(c => c.IsPinned)
            .ThenBy(c => c.EffectivePriority)
            .ThenByDescending(c => c.RemainingQuotaPercent)
            .ThenBy(c => c.Pool.DisplayName, StringComparer.OrdinalIgnoreCase)
            .First();

        return new(job, chosen.Pool, chosen.Selection, chosen.AccountId, null, diagnostics.ToArray());
    }

    public async Task<Dictionary<Guid, WorkerEligibilityAssessment>> EvaluatePoolEligibilityAsync(CancellationToken ct = default)
    {
        var nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var poolWorkers = await db.WorkerPool.AsNoTracking().ToListAsync(ct);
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

        var result = new Dictionary<Guid, WorkerEligibilityAssessment>();

        foreach (var candidate in poolWorkers)
        {
            var wid = candidate.WorkerId;
            managedWorkers.TryGetValue(wid, out var mw);
            var aiState = _store.GetWorkerAi(wid);
            AiAccount? account = null;
            QuotaRateLimitStatus? quotaStatus = null;
            int? acctActive = null;
            if (candidate.AiAccountId is { } acctId && accounts.TryGetValue(acctId, out account))
            {
                if (latestSnapshots.TryGetValue(acctId, out var snap))
                    quotaStatus = snap.RateLimitStatus;
                acctActive = activeByAccount.GetValueOrDefault(acctId, 0);
            }
            var hasLease = _pool.IsWorkerBusy(wid) || busyWorkerIds.Contains(wid);
            var hasTerm = _terminals.HasActiveSession(wid);
            result[wid] = EvaluateWorkerEligibility(candidate, mw, aiState, account, quotaStatus,
                hasLease, hasTerm, nowMs, acctActive);
        }
        return result;
    }

    public static WorkerEligibilityAssessment EvaluateWorkerEligibility(
        WorkerPoolEntry candidate,
        FactoryCentral.Domain.Workers.Worker? managedWorker,
        WorkerAiState aiState,
        AiAccount? account,
        QuotaRateLimitStatus? quotaStatus,
        bool hasActiveExecutionLease,
        bool hasActiveTerminalSession,
        long nowMs,
        int? accountActiveCount = null,
        bool requiresMultimodal = false)
    {
        var schedState = !candidate.SchedulingEnabled ? "Disabled"
            : candidate.IsDraining ? "Draining"
            : candidate.IsPaused ? "Paused"
            : "Enabled";

        if (!candidate.SchedulingEnabled)
            return new(false, candidate.IsPaused, candidate.IsDraining, false, schedState, "Disabled", "Scheduling disabled in Worker Pool.", false);
        if (candidate.IsDraining)
            return new(true, candidate.IsPaused, true, false, schedState, "Draining", "Worker is draining.", false);
        if (candidate.IsPaused)
        {
            if (!string.IsNullOrWhiteSpace(candidate.PausedReason) &&
                (candidate.PausedReason.Contains("[CooldownUntil=", StringComparison.OrdinalIgnoreCase) ||
                 candidate.PausedReason.StartsWith("Quota", StringComparison.OrdinalIgnoreCase)))
            {
                return new(true, true, false, false, schedState, "Cooldown", candidate.PausedReason, false);
            }
            if (managedWorker is not null && managedWorker.AuthState != AuthState.Authenticated)
            {
                return new(true, true, false, false, schedState, $"Auth {managedWorker.AuthState}",
                    $"AI authentication is '{managedWorker.AuthState}' ({candidate.PausedReason ?? "authenticate and verify AI CLI before dispatch"}).", false);
            }
            return new(true, true, false, false, schedState, "Paused", $"Worker paused: {candidate.PausedReason ?? "manual pause"}.", false);
        }

        if (managedWorker is not null && managedWorker.RuntimeState != RuntimeState.Running)
            return new(true, false, false, false, schedState, $"Runtime {managedWorker.RuntimeState}",
                $"Container runtime is '{managedWorker.RuntimeState}' (not Running).", false);

        if (candidate.ProtectedPrivateKey is null || string.Equals(candidate.SshStatus, "needs_key", StringComparison.OrdinalIgnoreCase))
            return new(true, false, false, false, schedState, "SSH Key Missing", "Worker SSH key missing.", false);

        if (!string.Equals(candidate.SshStatus, "connected", StringComparison.OrdinalIgnoreCase))
        {
            var detailSuffix = string.IsNullOrWhiteSpace(candidate.Detail) ? "" : $": {candidate.Detail}";
            var state = candidate.SshStatus?.ToLowerInvariant() switch
            {
                "authentication_failed" or "invalid_key" => "SSH Auth Failed",
                "fingerprint_mismatch" => "SSH Host Mismatch",
                _ => "SSH Offline"
            };
            return new(true, false, false, false, schedState, state,
                $"Worker SSH '{candidate.SshStatus}'{detailSuffix}", false);
        }

        if (managedWorker is not null && managedWorker.AuthState != AuthState.Authenticated)
            return new(true, false, false, false, schedState, $"Auth {managedWorker.AuthState}",
                $"AI authentication is '{managedWorker.AuthState}' (authenticate and verify AI CLI before dispatch).", false);

        if (aiState.Selection is null)
            return new(true, false, false, false, schedState, "No AI Provider", "No AI provider configured on worker.", false);

        if (aiState.Observation is { Authentication: var obsAuth } &&
            !string.IsNullOrWhiteSpace(obsAuth) &&
            !string.Equals(obsAuth, "Authenticated", StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(obsAuth, "Unknown", StringComparison.OrdinalIgnoreCase))
        {
            return new(true, false, false, false, schedState, $"CLI {obsAuth}",
                $"AI CLI observation reports '{obsAuth}'.", false);
        }

        if (account is not null)
        {
            if (!account.IsEnabled)
                return new(true, false, false, false, schedState, "Account Disabled", $"AI account '{account.DisplayName}' is disabled.", false);
            if (account.CooldownUntilUtc.HasValue && account.CooldownUntilUtc.Value > nowMs)
            {
                var until = DateTimeOffset.FromUnixTimeMilliseconds(account.CooldownUntilUtc.Value).ToString("HH:mm:ss 'UTC'");
                return new(true, false, false, false, schedState, "Cooldown", $"AI account '{account.DisplayName}' in cooldown until {until}.", false);
            }
            if (quotaStatus == QuotaRateLimitStatus.Exhausted)
                return new(true, false, false, false, schedState, "Quota Exhausted", $"AI account '{account.DisplayName}' quota exhausted.", false);
        }

        var observationQuota = AssessObservationQuota(aiState.Observation, nowMs);
        if (observationQuota.IsExhausted)
            return new(true, false, false, false, schedState, "Quota Exhausted", observationQuota.Reason!, false);

        if (requiresMultimodal)
        {
            var (mmOk, mmReason) = AssessMultimodalCapability(candidate, managedWorker, aiState);
            if (!mmOk)
                return new(true, false, false, false, schedState, "Non-Multimodal",
                    $"[{DesignArtifactErrorCodes.MultimodalRequired}] {mmReason}", false);
        }

        if (hasActiveTerminalSession)
            return new(true, false, false, true, schedState, "Terminal Active", "Interactive terminal session is active.", false);

        if (hasActiveExecutionLease)
            return new(true, false, false, true, schedState, "Busy", "Worker holds an active execution lease.", false);

        if (account is not null && accountActiveCount.HasValue &&
            accountActiveCount.Value >= Math.Max(1, account.MaxConcurrentExecutions))
        {
            return new(true, false, false, true, schedState, "Account Concurrency",
                $"AI account '{account.DisplayName}' concurrency limit ({accountActiveCount.Value}/{account.MaxConcurrentExecutions}) reached.", false);
        }

        return new(true, false, false, true, schedState, "Dispatch Ready", "Eligible", true);
    }

    public static (bool Supported, string Reason) AssessMultimodalCapability(
        WorkerPoolEntry candidate,
        FactoryCentral.Domain.Workers.Worker? managedWorker,
        WorkerAiState aiState)
    {
        if (managedWorker is not null && !string.IsNullOrWhiteSpace(managedWorker.EnvironmentJson))
        {
            try
            {
                using var envDoc = System.Text.Json.JsonDocument.Parse(managedWorker.EnvironmentJson);
                if (envDoc.RootElement.ValueKind == System.Text.Json.JsonValueKind.Object &&
                    envDoc.RootElement.TryGetProperty("FC_MULTIMODAL_CAPABLE", out var mmEl))
                {
                    var val = mmEl.ValueKind == System.Text.Json.JsonValueKind.True ? "true"
                        : mmEl.ValueKind == System.Text.Json.JsonValueKind.False ? "false"
                        : mmEl.GetString();
                    if (string.Equals(val, "false", StringComparison.OrdinalIgnoreCase) || val == "0")
                        return (false, "Worker environment disables multimodal image capability (FC_MULTIMODAL_CAPABLE=false).");
                }
            }
            catch { }
        }

        if (aiState.Observation?.SupportsMultimodal == false)
            return (false, aiState.Observation.MultimodalReason ?? "Worker AI CLI observation indicates non-multimodal capability.");

        var selectedModel = aiState.Selection?.Model ?? aiState.Observation?.ActiveModel;
        if (!string.IsNullOrWhiteSpace(selectedModel))
        {
            var matchedModel = aiState.Observation?.Models?.FirstOrDefault(m =>
                string.Equals(m.Id, selectedModel, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(m.Name, selectedModel, StringComparison.OrdinalIgnoreCase));
            if (matchedModel?.SupportsMultimodal == false)
                return (false, $"Selected model '{selectedModel}' does not support multimodal image inputs.");

            var lowerModel = selectedModel.ToLowerInvariant();
            if (lowerModel.Contains("text-only") || lowerModel.Contains("non-multimodal") || lowerModel.Contains("no-vision"))
                return (false, $"Selected model '{selectedModel}' is text-only / non-multimodal.");
        }

        if (!string.IsNullOrWhiteSpace(candidate.SupportedModelsJson) &&
            candidate.SupportedModelsJson.Contains("non-multimodal", StringComparison.OrdinalIgnoreCase) &&
            aiState.Observation?.SupportsMultimodal != true)
        {
            return (false, "Worker model catalog indicates non-multimodal capability.");
        }

        var provider = (aiState.Selection?.Provider ?? aiState.Observation?.Provider ?? "").Trim().ToLowerInvariant();
        if (provider is "agy" or "codex")
            return (true, $"Provider '{provider}' supports multimodal image inspection.");

        if (aiState.Observation?.SupportsMultimodal == true)
            return (true, aiState.Observation.MultimodalReason ?? $"Provider '{provider}' supports multimodal image inspection.");

        return (false, $"Provider '{provider}' does not advertise multimodal image inspection capability.");
    }

    public static async Task<bool> DoesJobRequireMultimodalAsync(
        FactoryCentralDbContext db,
        TaskExecution job,
        CancellationToken ct)
    {
        if (job.ExecutionType is not ("feature" or "pr_review" or "review_fix"))
            return false;

        var ticket = !string.IsNullOrWhiteSpace(job.IssueKey)
            ? await db.RequirementJiraTickets.AsNoTracking()
                .Where(t => t.JiraIssueKey == job.IssueKey)
                .OrderByDescending(t => t.RequirementVersion)
                .FirstOrDefaultAsync(ct)
            : null;

        if (ticket is not null)
        {
            var artifact = await db.ApprovedDesignArtifacts.AsNoTracking()
                .Where(a => a.RequirementId == ticket.RequirementId && a.RequirementVersion == ticket.RequirementVersion)
                .FirstOrDefaultAsync(ct);

            if (artifact is not null)
            {
                if (!artifact.HasImageAssets)
                    return false;

                if (!string.IsNullOrWhiteSpace(artifact.ManifestJson))
                {
                    try
                    {
                        var manifest = System.Text.Json.JsonSerializer.Deserialize<FactoryCentral.Domain.Execution.DesignArtifactManifest>(
                            artifact.ManifestJson, FactoryJson.Options);
                        if (manifest is not null)
                        {
                            var boundScreens = manifest.ResolveScreensForTask(ticket.TaskId, null);
                            return boundScreens.SelectMany(s => s.SafeAssets).Any(a => a.IsRasterImage);
                        }
                    }
                    catch { }
                }

                return artifact.HasImageAssets;
            }
        }

        if (!string.IsNullOrWhiteSpace(job.TaskId))
        {
            var jiraTask = await db.JiraTasks.AsNoTracking()
                .FirstOrDefaultAsync(t => t.Id == job.TaskId || t.IssueKey == job.IssueKey, ct);
            if (jiraTask is not null && !string.IsNullOrWhiteSpace(jiraTask.PayloadJson))
            {
                if (jiraTask.PayloadJson.Contains("DESIGN_SCREENS none", StringComparison.OrdinalIgnoreCase))
                    return false;
                if (jiraTask.PayloadJson.Contains("DESIGN_ARTIFACT_MANIFEST", StringComparison.OrdinalIgnoreCase) ||
                    jiraTask.PayloadJson.Contains(".png", StringComparison.OrdinalIgnoreCase) ||
                    jiraTask.PayloadJson.Contains(".jpg", StringComparison.OrdinalIgnoreCase) ||
                    jiraTask.PayloadJson.Contains(".webp", StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
        }

        return false;
    }

    private static async Task<bool> IsProjectAwaitingReconciliationInDbAsync(
        FactoryCentralDbContext db,
        string? projectSlug,
        string? issueKey,
        CancellationToken ct)
    {
        var reqIds = new HashSet<string>(StringComparer.Ordinal);
        if (!string.IsNullOrWhiteSpace(issueKey))
        {
            var ticketReqIds = await db.RequirementJiraTickets.AsNoTracking()
                .Where(t => t.JiraIssueKey == issueKey)
                .Select(t => t.RequirementId)
                .ToListAsync(ct);
            foreach (var r in ticketReqIds) reqIds.Add(r);
        }

        var normSlug = projectSlug?.Trim().ToLowerInvariant();
        var pendingRevisions = await db.IncomingRequirements.AsNoTracking()
            .Where(r => r.Version > 1 && r.SupersededByVersion == null &&
                        (r.ProcessingState == Domain.Requirements.RequirementProcessingState.CreatingJiraIssues ||
                         r.ProcessingState == Domain.Requirements.RequirementProcessingState.LinkingDependencies ||
                         r.ProcessingState == Domain.Requirements.RequirementProcessingState.RetryPending))
            .ToListAsync(ct);

        return pendingRevisions.Any(r =>
            reqIds.Contains(r.RequirementId) ||
            (!string.IsNullOrWhiteSpace(normSlug) && string.Equals(r.ProjectId, normSlug, StringComparison.OrdinalIgnoreCase)));
    }

    private static async Task<string?> GetTicketBaselineMismatchAsync(
        FactoryCentralDbContext db,
        string? issueKey,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(issueKey)) return null;
        var ticket = await db.RequirementJiraTickets.AsNoTracking()
            .Where(t => t.JiraIssueKey == issueKey)
            .OrderByDescending(t => t.RequirementVersion)
            .FirstOrDefaultAsync(ct);
        if (ticket is null) return null;

        var req = await db.IncomingRequirements.AsNoTracking()
            .FirstOrDefaultAsync(r => r.RequirementId == ticket.RequirementId && r.Version == ticket.RequirementVersion, ct);
        if (req is null) return null;

        if (!string.IsNullOrWhiteSpace(req.LastError) &&
            req.LastError.Contains("Baseline mismatch", StringComparison.OrdinalIgnoreCase) &&
            req.SupersededByVersion == null)
        {
            return $"Blocked by Baseline Mismatch: {req.LastError}";
        }
        return null;
    }

    public async Task<QueueJobDiagnostic> BuildQueueDiagnosticAsync(TaskExecution job, CancellationToken ct = default)
    {
        var eval = await EvaluateJobAsync(job, probeLiveSsh: false, ct);
        await using var db = await _dbFactory.CreateDbContextAsync(ct);

        int? reqVersion = null;
        if (!string.IsNullOrWhiteSpace(job.JobIdentity) && job.JobIdentity.StartsWith("rev:", StringComparison.Ordinal))
        {
            var parts = job.JobIdentity.Split(':');
            if (parts.Length >= 3 && parts[2].StartsWith("v", StringComparison.OrdinalIgnoreCase) &&
                int.TryParse(parts[2][1..], out var v))
                reqVersion = v;
        }
        var ticketRow = !string.IsNullOrWhiteSpace(job.IssueKey)
            ? await db.RequirementJiraTickets.AsNoTracking()
                .Where(t => t.JiraIssueKey == job.IssueKey)
                .OrderByDescending(t => t.RequirementVersion)
                .FirstOrDefaultAsync(ct)
            : null;
        if (!reqVersion.HasValue && ticketRow is not null)
            reqVersion = ticketRow.RequirementVersion;

        string? rootBlockingIssue = null;
        if (!string.IsNullOrWhiteSpace(job.BlockingIssueKeysJson))
        {
            try
            {
                var keys = JsonSerializer.Deserialize<string[]>(job.BlockingIssueKeysJson, FactoryJson.Options);
                rootBlockingIssue = keys?.FirstOrDefault();
            }
            catch { }
        }

        string? baselineClassification = null;
        if (ticketRow is not null)
        {
            var req = await db.IncomingRequirements.AsNoTracking()
                .FirstOrDefaultAsync(r => r.RequirementId == ticketRow.RequirementId && r.Version == ticketRow.RequirementVersion, ct);
            if (req is not null)
            {
                if (!string.IsNullOrWhiteSpace(req.LastError) && req.LastError.Contains("README-only", StringComparison.OrdinalIgnoreCase))
                    baselineClassification = "NEW_PROJECT";
                else if (string.IsNullOrWhiteSpace(req.ResolvedSourceCommit))
                    baselineClassification = "UNKNOWN";
                else
                {
                    var parsed = Requirements.ApprovedRequirementValidator.ValidatePayload(req.PayloadJson).Parsed;
                    baselineClassification = parsed is not null && Requirements.RequirementSyncService.RequiresExistingSourceBaseline(parsed)
                        ? "EXISTING_PROJECT"
                        : "NEW_PROJECT";
                }
            }
        }

        var blockedReason = eval?.BlockedReason ?? job.DispatchBlockedReason ?? job.DependencyDetail;
        string state;
        string? recoveryReason = null;

        if (eval?.SelectedWorker is not null)
        {
            state = "Ready for Dispatch";
            recoveryReason = $"Eligible to run on {eval.SelectedWorker.DisplayName}.";
        }
        else if (!string.IsNullOrWhiteSpace(blockedReason) &&
                 blockedReason.Contains("Awaiting Requirement Reconciliation", StringComparison.OrdinalIgnoreCase))
        {
            state = "Awaiting Requirement Reconciliation";
            recoveryReason = "Wait for approved requirement revision reconciliation to finish; stale V1 payloads will be superseded automatically.";
        }
        else if (!string.IsNullOrWhiteSpace(blockedReason) &&
                 blockedReason.Contains("Baseline mismatch", StringComparison.OrdinalIgnoreCase))
        {
            state = "Blocked by Baseline Mismatch";
            baselineClassification = "NEW_PROJECT";
            recoveryReason = "Publish and reconcile a greenfield requirement revision, or push the expected baseline source repository commit.";
        }
        else if (string.Equals(job.DependencyStatus, "Blocked - Failed Prerequisite", StringComparison.OrdinalIgnoreCase) ||
                 string.Equals(job.DependencyStatus, "Blocked - Circular Dependency", StringComparison.OrdinalIgnoreCase) ||
                 string.Equals(job.DependencyStatus, "Blocked - Missing Prerequisite", StringComparison.OrdinalIgnoreCase))
        {
            state = "Blocked by Failed Prerequisite";
            recoveryReason = rootBlockingIssue is not null
                ? $"Resolve or reconcile prerequisite {rootBlockingIssue} first; dependent jobs re-evaluate automatically once {rootBlockingIssue} completes and merges."
                : "Resolve or reconcile the failed prerequisite ticket first.";
        }
        else if (!string.IsNullOrWhiteSpace(job.DependencyStatus) &&
                 !string.Equals(job.DependencyStatus, "Eligible", StringComparison.OrdinalIgnoreCase))
        {
            state = "Waiting for Dependency";
            recoveryReason = rootBlockingIssue is not null
                ? $"Waiting for {rootBlockingIssue} PR to complete and merge."
                : "Waiting for prerequisite tasks to complete and merge.";
        }
        else if (!string.IsNullOrWhiteSpace(blockedReason) &&
                 blockedReason.Contains("Repository conflict", StringComparison.OrdinalIgnoreCase))
        {
            state = "Repository conflict";
            recoveryReason = "Wait for the active task, PR, or merge reservation on this branch/PR to finish.";
        }
        else if (!string.IsNullOrWhiteSpace(blockedReason) &&
                 blockedReason.Contains("concurrency limit", StringComparison.OrdinalIgnoreCase))
        {
            state = "Concurrency Limited";
            recoveryReason = "Waiting for an active execution slot in this project to finish.";
        }
        else
        {
            state = "No Eligible Worker";
            recoveryReason = "Ensure at least one assigned or shared worker has SSH connected, valid AI authentication, and free quota/capacity.";
        }

        return new QueueJobDiagnostic(
            State: state,
            Dispatchable: eval?.SelectedWorker is not null,
            SelectedWorker: eval?.SelectedWorker?.DisplayName,
            Reason: blockedReason,
            RootBlockingIssue: rootBlockingIssue,
            RequirementVersion: reqVersion,
            BaselineClassification: baselineClassification,
            RecoveryActionReason: recoveryReason,
            Candidates: eval?.CandidateDiagnostics.Take(5) ?? []);
    }

    private int _roundRobinOffset;

    public async Task<HashSet<Guid>> ProbeReadyWorkersSshAsync(CancellationToken ct)
    {
        var verified = new HashSet<Guid>();
        var eligibility = await EvaluatePoolEligibilityAsync(ct);
        var insideDocker = Environment.GetEnvironmentVariable("DOTNET_RUNNING_IN_CONTAINER") == "true";

        foreach (var (wid, assessment) in eligibility)
        {
            if (ct.IsCancellationRequested) break;
            if (!assessment.DispatchReady || !assessment.HasCapacity) continue;

            var storedRef = _store.GetWorker(wid);
            if (storedRef is null) continue;
            if (insideDocker && string.IsNullOrWhiteSpace(storedRef.Public.Connection.Network))
                continue;

            var sshCheck = await _ssh.Run(storedRef, null, null, 8, ct);
            if (sshCheck.Success && sshCheck.SshStatus == "connected")
            {
                verified.Add(wid);
            }
            else
            {
                _store.RecordWorkerEvent(storedRef, Guid.NewGuid().ToString("N"), null,
                    new(wid, storedRef.Public.Connection.Name, null, null, null, sshCheck));
            }
        }
        return verified;
    }

    public async Task<(List<SchedulerDispatchDecision> Decisions, List<(string ExecutionId, string? BlockedReason)> BlockedUpdates, int EffectiveConcurrencyLimit)>
        PlanWorkConservingDispatchesAsync(
            IConfiguration? config,
            bool probeLiveSsh,
            int inMemoryRunningCount,
            CancellationToken ct)
    {
        HashSet<Guid>? verifiedSsh = probeLiveSsh ? await ProbeReadyWorkersSshAsync(ct) : null;

        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var eligibility = await EvaluatePoolEligibilityAsync(ct);
        var eligibleCapacity = eligibility.Values.Count(v => v.DispatchReady && (v.HasCapacity || v.EligibilityState == "Busy"));
        var policy = _store.GetConcurrencyPolicy(config);
        var effectiveLimit = policy.IsAuto
            ? eligibleCapacity
            : Math.Min(policy.ConfiguredLimit ?? 4, eligibleCapacity);

        var activeExecs = await db.TaskExecutions.AsNoTracking()
            .Where(e => e.Status == "Preparing" || e.Status == "Coding" || e.Status == "Verifying" || e.Status == "Delivering")
            .ToListAsync(ct);
        var activeCount = Math.Max(inMemoryRunningCount, activeExecs.Count);
        if (activeCount >= effectiveLimit)
            return ([], [], effectiveLimit);

        var projects = await db.Projects.AsNoTracking().ToListAsync(ct);
        var projectByKey = projects
            .Where(p => !string.IsNullOrWhiteSpace(p.JiraProjectKey))
            .ToDictionary(p => p.JiraProjectKey.ToUpperInvariant(), p => p.Id, StringComparer.OrdinalIgnoreCase);

        var queued = _store.ListQueuedJobsOrdered();
        if (queued.Count == 0)
            return ([], [], effectiveLimit);

        string ResolveBucket(TaskExecution job)
        {
            if (job.RepositoryId.HasValue) return job.RepositoryId.Value.ToString("N");
            if (!string.IsNullOrWhiteSpace(job.IssueKey) && job.IssueKey.Contains('-'))
            {
                var prefix = job.IssueKey[..job.IssueKey.LastIndexOf('-')].ToUpperInvariant();
                if (projectByKey.TryGetValue(prefix, out var pid)) return pid.ToString("N");
                return prefix;
            }
            return "_unscoped";
        }

        var activeByBucket = activeExecs
            .GroupBy(ResolveBucket, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.Count(), StringComparer.OrdinalIgnoreCase);

        var now = DateTimeOffset.UtcNow;
        var urgentBuckets = new Dictionary<string, Queue<TaskExecution>>(StringComparer.OrdinalIgnoreCase);
        var featureBuckets = new Dictionary<string, Queue<TaskExecution>>(StringComparer.OrdinalIgnoreCase);

        foreach (var job in queued)
        {
            var bucket = ResolveBucket(job);
            var effPrio = ControlCenterStore.EffectivePriority(job, now);
            var target = effPrio <= 3 ? urgentBuckets : featureBuckets;
            if (!target.TryGetValue(bucket, out var q))
            {
                q = new Queue<TaskExecution>();
                target[bucket] = q;
            }
            q.Enqueue(job);
        }

        var decisions = new List<SchedulerDispatchDecision>();
        var blockedUpdates = new List<(string ExecutionId, string? BlockedReason)>();
        var reservedWorkers = new HashSet<Guid>();
        var addedProjActive = new Dictionary<Guid, int>();
        var addedAcctActive = new Dictionary<Guid, int>();

        var waitingDeployments = await db.DeploymentJobs.AsNoTracking()
            .AnyAsync(j => j.Status == "WaitingForWorker", ct);
        var featureTierLimit = waitingDeployments ? Math.Max(0, effectiveLimit - 1) : effectiveLimit;

        async Task RunRoundRobinTierAsync(Dictionary<string, Queue<TaskExecution>> tierBuckets, int tierLimit)
        {
            if (tierBuckets.Count == 0 || activeCount >= tierLimit) return;

            var orderedKeys = tierBuckets.Keys
                .OrderBy(k => activeByBucket.GetValueOrDefault(k, 0))
                .ThenBy(k => k, StringComparer.OrdinalIgnoreCase)
                .ToList();

            var startOffset = orderedKeys.Count > 0 ? Math.Abs(Interlocked.Increment(ref _roundRobinOffset) - 1) % orderedKeys.Count : 0;
            var ring = new Queue<string>(orderedKeys.Skip(startOffset).Concat(orderedKeys.Take(startOffset)));

            while (ring.Count > 0 && activeCount < tierLimit && !ct.IsCancellationRequested)
            {
                var bucket = ring.Dequeue();
                if (!tierBuckets.TryGetValue(bucket, out var jobs) || jobs.Count == 0)
                    continue;

                var dispatchedForBucket = false;
                while (jobs.Count > 0 && !ct.IsCancellationRequested)
                {
                    var job = jobs.Dequeue();
                    var decision = await EvaluateJobAsync(
                        job,
                        probeLiveSsh: false,
                        preVerifiedSshWorkerIds: verifiedSsh,
                        reservedWorkerIds: reservedWorkers,
                        additionalProjectActiveCount: addedProjActive,
                        additionalAccountActiveCount: addedAcctActive,
                        ct: ct);

                    if (decision is null)
                        continue;

                    if (decision.SelectedWorker is null || decision.SelectedAi is null)
                    {
                        blockedUpdates.Add((job.ExecutionId, decision.BlockedReason));
                        continue;
                    }

                    decisions.Add(decision);
                    reservedWorkers.Add(decision.SelectedWorker.WorkerId);
                    if (job.RepositoryId.HasValue)
                        addedProjActive[job.RepositoryId.Value] = addedProjActive.GetValueOrDefault(job.RepositoryId.Value, 0) + 1;
                    else if (!string.IsNullOrWhiteSpace(job.IssueKey) && job.IssueKey.Contains('-'))
                    {
                        var prefix = job.IssueKey[..job.IssueKey.LastIndexOf('-')].ToUpperInvariant();
                        if (projectByKey.TryGetValue(prefix, out var pid))
                            addedProjActive[pid] = addedProjActive.GetValueOrDefault(pid, 0) + 1;
                    }
                    if (decision.SelectedAccountId.HasValue)
                        addedAcctActive[decision.SelectedAccountId.Value] = addedAcctActive.GetValueOrDefault(decision.SelectedAccountId.Value, 0) + 1;

                    activeByBucket[bucket] = activeByBucket.GetValueOrDefault(bucket, 0) + 1;
                    activeCount++;
                    dispatchedForBucket = true;
                    break;
                }

                if (dispatchedForBucket && jobs.Count > 0 && activeCount < tierLimit)
                    ring.Enqueue(bucket);
            }
        }

        await RunRoundRobinTierAsync(urgentBuckets, effectiveLimit);
        await RunRoundRobinTierAsync(featureBuckets, featureTierLimit);

        return (decisions, blockedUpdates, effectiveLimit);
    }

    public async Task<ExecutionDashboardSummary> GetDashboardSummaryAsync(IConfiguration? config, CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var pool = await db.WorkerPool.AsNoTracking().ToListAsync(ct);
        var projects = await db.Projects.AsNoTracking().ToListAsync(ct);
        var assignments = await db.ProjectWorkerAssignments.AsNoTracking().ToListAsync(ct);
        var executions = await db.TaskExecutions.AsNoTracking().ToListAsync(ct);
        var eligibilityMap = await EvaluatePoolEligibilityAsync(ct);
        var dispatchPaused = _store.GetDispatchPaused();
        var concurrencyPolicy = _store.GetConcurrencyPolicy(config);

        var activeExecs = executions
            .Where(e => e.Status is "Preparing" or "Coding" or "Verifying" or "Delivering" or "preparing" or "running" or "agent_coding" or "delivering" or "ai_reviewing")
            .ToList();
        var busyWorkerIds = activeExecs.Where(e => e.WorkerId.HasValue).Select(e => e.WorkerId!.Value).ToHashSet();
        foreach (var p in pool)
        {
            if (_pool.IsWorkerBusy(p.WorkerId))
                busyWorkerIds.Add(p.WorkerId);
        }

        var busyWorkers = pool.Count(p => busyWorkerIds.Contains(p.WorkerId));
        var idleEligibleWorkers = pool.Count(p =>
            !busyWorkerIds.Contains(p.WorkerId) &&
            eligibilityMap.TryGetValue(p.WorkerId, out var elig) &&
            elig.DispatchReady &&
            elig.HasCapacity);
        var eligibleWorkers = busyWorkers + idleEligibleWorkers;
        var unavailableWorkers = Math.Max(0, pool.Count - eligibleWorkers);
        var effectiveLimit = concurrencyPolicy.IsAuto
            ? eligibleWorkers
            : Math.Min(concurrencyPolicy.ConfiguredLimit ?? 4, eligibleWorkers);
        var utilization = eligibleWorkers > 0 ? Math.Round(busyWorkers * 100.0 / eligibleWorkers, 1) : 0.0;

        var queuedJobs = executions.Where(e => string.Equals(e.Status, "Queued", StringComparison.OrdinalIgnoreCase)).ToList();
        var now = DateTimeOffset.UtcNow;

        var projectById = projects.ToDictionary(p => p.Id);
        var projectByKey = projects
            .Where(p => !string.IsNullOrWhiteSpace(p.JiraProjectKey))
            .ToDictionary(p => p.JiraProjectKey.ToUpperInvariant(), p => p, StringComparer.OrdinalIgnoreCase);

        ProjectConfig? ResolveProject(TaskExecution j)
        {
            if (j.RepositoryId.HasValue && projectById.TryGetValue(j.RepositoryId.Value, out var byId)) return byId;
            if (!string.IsNullOrWhiteSpace(j.IssueKey) && j.IssueKey.Contains('-'))
            {
                var prefix = j.IssueKey[..j.IssueKey.LastIndexOf('-')].ToUpperInvariant();
                if (projectByKey.TryGetValue(prefix, out var byKey)) return byKey;
            }
            return null;
        }

        var activeByProject = activeExecs
            .Where(e => e.RepositoryId.HasValue)
            .GroupBy(e => e.RepositoryId!.Value)
            .ToDictionary(g => g.Key, g => g.Count());

        var dependencyBlockedCount = 0;
        var runnableCount = 0;
        var queuedClassified = new List<(TaskExecution Job, ProjectConfig? Project, string Category, string Reason)>(queuedJobs.Count);

        foreach (var job in queuedJobs)
        {
            var proj = ResolveProject(job);
            if (!string.IsNullOrWhiteSpace(job.ScheduledForUtc) &&
                DateTimeOffset.TryParse(job.ScheduledForUtc, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var schedAt) &&
                schedAt > now)
            {
                queuedClassified.Add((job, proj, "Scheduled delay", $"Delayed until {schedAt:O}."));
                continue;
            }
            if (proj is not null && !proj.IsExecutionEnabled && job.ExecutionType != "devops")
            {
                queuedClassified.Add((job, proj, "Project disabled", $"Project '{proj.Name}' execution is disabled."));
                continue;
            }
            if (proj is not null)
            {
                var projSlug = (proj.KnowledgeProjectId ?? proj.Name ?? "").Trim();
                if (_store.IsProjectReconciling(projSlug) || await IsProjectAwaitingReconciliationInDbAsync(db, projSlug, job.IssueKey, ct))
                {
                    queuedClassified.Add((job, proj, "Waiting for reconciliation", $"Requirement reconciliation in progress for '{proj.Name}'."));
                    continue;
                }
            }
            if (job.ExecutionType == "feature" && await GetTicketBaselineMismatchAsync(db, job.IssueKey, ct) is { } baselineReason)
            {
                queuedClassified.Add((job, proj, "Baseline mismatch", baselineReason));
                continue;
            }
            if (job.ExecutionType == "feature" && !string.IsNullOrWhiteSpace(job.DependencyStatus) && job.DependencyStatus != "Eligible")
            {
                dependencyBlockedCount++;
                queuedClassified.Add((job, proj, "Waiting for dependency", job.DependencyDetail ?? job.DependencyStatus));
                continue;
            }
            if (ControlCenterStore.JobResourceBusyInDb(db, job, includeQueued: false))
            {
                queuedClassified.Add((job, proj, "Repository conflict", $"Active execution or merge reservation holds '{job.Branch ?? job.IssueKey}'."));
                continue;
            }
            if (proj is not null && proj.MaxConcurrency > 0 && activeByProject.GetValueOrDefault(proj.Id, 0) >= proj.MaxConcurrency)
            {
                queuedClassified.Add((job, proj, "Repository conflict", $"Project '{proj.Name}' concurrency limit ({proj.MaxConcurrency}) reached."));
                continue;
            }

            runnableCount++;
            queuedClassified.Add((job, proj, "Runnable", $"Task {job.IssueKey} is runnable."));
        }

        var workerAssignedProjects = assignments
            .GroupBy(a => a.WorkerId)
            .ToDictionary(g => g.Key, g => g.Select(x => x.ProjectId).ToHashSet());

        var idleReasons = new Dictionary<Guid, WorkerIdleDiagnostic>();
        foreach (var p in pool)
        {
            var wid = p.WorkerId;
            if (busyWorkerIds.Contains(wid)) continue;

            eligibilityMap.TryGetValue(wid, out var elig);
            if (elig is null)
            {
                idleReasons[wid] = new("Unavailable", "Pending eligibility evaluation");
                continue;
            }

            if (!elig.DispatchReady || !elig.HasCapacity)
            {
                var cat = elig.EligibilityState switch
                {
                    "SSH Auth Failed" or "Auth LoginRequired" or "Auth Expired" or "Auth Unknown" or "Auth None"
                        or "CLI LoginRequired" or "CLI Expired" or "CLI Unavailable" => "Authentication required",
                    "Cooldown" or "Quota Exhausted" => "Quota cooldown",
                    "Terminal Active" => "Interactive terminal active",
                    "Account Concurrency" => "Account concurrency limit",
                    _ => elig.EligibilityState
                };
                idleReasons[wid] = new(cat, elig.Reason);
                continue;
            }

            if (dispatchPaused)
            {
                idleReasons[wid] = new("Dispatch paused", "Global execution dispatch is paused.");
                continue;
            }

            if (activeExecs.Count >= effectiveLimit)
            {
                idleReasons[wid] = new("Global concurrency limit reached",
                    $"Global concurrency limit reached ({activeExecs.Count}/{effectiveLimit}).");
                continue;
            }

            var assignedSet = workerAssignedProjects.GetValueOrDefault(wid);
            var workerProvider = _store.GetWorkerAi(wid).Selection?.Provider;
            var workerModels = DeserializeModels(p.SupportedModelsJson);

            var compatible = queuedClassified.Where(q =>
            {
                if (q.Job.WorkerId.HasValue && q.Job.WorkerId.Value != wid) return false;
                if (q.Job.ExecutionType == "devops" && !p.IsManagedWorker) return false;
                if (q.Project is not null)
                {
                    if (assignedSet is { Count: > 0 } && !assignedSet.Contains(q.Project.Id)) return false;
                    if (!string.IsNullOrWhiteSpace(q.Project.PreferredProvider) &&
                        !string.IsNullOrWhiteSpace(workerProvider) &&
                        !string.Equals(q.Project.PreferredProvider, workerProvider, StringComparison.OrdinalIgnoreCase))
                        return false;
                    if (!string.IsNullOrWhiteSpace(q.Project.PreferredModel) &&
                        workerModels.Length > 0 &&
                        !workerModels.Contains(q.Project.PreferredModel, StringComparer.OrdinalIgnoreCase))
                        return false;
                }
                return true;
            }).ToList();

            if (compatible.Count == 0)
            {
                idleReasons[wid] = new("No eligible task", "No eligible task");
                continue;
            }

            var runnableMatch = compatible.FirstOrDefault(c => c.Category == "Runnable");
            if (runnableMatch.Job is not null)
            {
                idleReasons[wid] = new("Dispatch pending", $"Ready to dispatch {runnableMatch.Job.IssueKey}");
                continue;
            }

            var conflictMatch = compatible.FirstOrDefault(c => c.Category == "Repository conflict");
            if (conflictMatch.Job is not null)
            {
                idleReasons[wid] = new("Repository conflict", conflictMatch.Reason);
                continue;
            }

            var depMatch = compatible.FirstOrDefault(c => c.Category == "Waiting for dependency");
            if (depMatch.Job is not null)
            {
                idleReasons[wid] = new("Waiting for dependency", depMatch.Reason);
                continue;
            }

            var first = compatible[0];
            idleReasons[wid] = new(first.Category, first.Reason);
        }

        return new ExecutionDashboardSummary(
            TotalWorkers: pool.Count,
            EligibleWorkers: eligibleWorkers,
            BusyWorkers: busyWorkers,
            IdleEligibleWorkers: idleEligibleWorkers,
            UnavailableWorkers: unavailableWorkers,
            RunnableTasks: runnableCount,
            DependencyBlockedTasks: dependencyBlockedCount,
            EffectiveConcurrencyLimit: effectiveLimit,
            ConfiguredConcurrencyLimit: concurrencyPolicy.ConfiguredLimit,
            ConcurrencyMode: concurrencyPolicy.Mode,
            WorkerUtilizationPercent: utilization,
            DispatchPaused: dispatchPaused,
            WorkerIdleReasons: idleReasons);
    }

    internal sealed record ObservationQuotaAssessment(
        bool IsExhausted,
        double MinRemainingPercent,
        DateTimeOffset? ExhaustedResetsAt,
        string? Reason);

    internal static ObservationQuotaAssessment AssessObservationQuota(WorkerAiObservation? observation, long nowMs)
    {
        if (observation?.Quota is not { ValueKind: JsonValueKind.Object } q)
            return new(false, 100.0, null, null);

        decimal creditsBalance = 0m;
        if (q.TryGetProperty("credits", out var creditsEl) && creditsEl.ValueKind == JsonValueKind.Object &&
            creditsEl.TryGetProperty("balance", out var balEl) && balEl.ValueKind == JsonValueKind.Number &&
            balEl.TryGetDecimal(out var bal))
        {
            creditsBalance = bal;
        }

        var minRemaining = 100.0;
        var isExhausted = false;
        DateTimeOffset? exhaustedReset = null;
        string? exhaustedLabel = null;
        var obsAgeMs = nowMs - observation.RefreshedAt.ToUnixTimeMilliseconds();

        void CheckBucket(string propertyName, string label)
        {
            if (!q.TryGetProperty(propertyName, out var bucket) || bucket.ValueKind != JsonValueKind.Object)
                return;
            if (!bucket.TryGetProperty("usedPercent", out var usedEl) || usedEl.ValueKind != JsonValueKind.Number ||
                !usedEl.TryGetDouble(out var usedPct))
                return;

            long? resetsAtMs = null;
            if (bucket.TryGetProperty("resetsAt", out var resetEl) && resetEl.ValueKind == JsonValueKind.Number &&
                resetEl.TryGetInt64(out var resetSec) && resetSec > 0)
                resetsAtMs = resetSec * 1000L;

            if (resetsAtMs.HasValue && resetsAtMs.Value <= nowMs)
                return;

            var rem = Math.Clamp(100.0 - usedPct, 0.0, 100.0);
            if (rem < minRemaining)
                minRemaining = rem;

            if (usedPct >= 100.0 && creditsBalance <= 0m &&
                (resetsAtMs.HasValue || obsAgeMs < TimeSpan.FromMinutes(30).TotalMilliseconds))
            {
                isExhausted = true;
                exhaustedLabel ??= label;
                if (resetsAtMs.HasValue)
                {
                    var resetDto = DateTimeOffset.FromUnixTimeMilliseconds(resetsAtMs.Value);
                    if (exhaustedReset is null || resetDto > exhaustedReset.Value)
                    {
                        exhaustedReset = resetDto;
                        exhaustedLabel = label;
                    }
                }
            }
        }

        CheckBucket("primary", "5h");
        CheckBucket("secondary", "weekly");

        if (!isExhausted)
            return new(false, minRemaining, null, null);

        var reason = exhaustedReset.HasValue
            ? $"AI provider quota exhausted ({exhaustedLabel} 0% remaining, resets at {exhaustedReset.Value:yyyy-MM-dd HH:mm:ss 'UTC'})."
            : $"AI provider quota exhausted ({exhaustedLabel} 0% remaining).";
        return new(true, minRemaining, exhaustedReset, reason);
    }

    private static string[] DeserializeModels(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return [];
        try { return JsonSerializer.Deserialize<string[]>(json, FactoryJson.Options) ?? []; }
        catch { return []; }
    }
}
