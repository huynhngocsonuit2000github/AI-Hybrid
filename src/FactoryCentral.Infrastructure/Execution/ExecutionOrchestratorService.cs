using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using FactoryCentral.Application.Contracts;
using FactoryCentral.Domain.AiAccounts;
using FactoryCentral.Domain.Execution;
using FactoryCentral.Infrastructure.Connectivity;
using FactoryCentral.Infrastructure.ControlCenter;
using FactoryCentral.Infrastructure.Git;
using FactoryCentral.Infrastructure.GitHub;
using FactoryCentral.Infrastructure.Persistence;
using FactoryCentral.Infrastructure.Security;
using FactoryCentral.Infrastructure.Workers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace FactoryCentral.Infrastructure.Execution;

public sealed partial class ExecutionOrchestratorService : BackgroundService
{
    private readonly ControlCenterStore _store;
    private readonly SmartScheduler _scheduler;
    private readonly RepositoryGitService _git;
    private readonly GitHubClientService _github;
    private readonly SecretVault _credentialVault;
    private readonly AgentRunnerService _agents;
    private readonly WorkerSshClient _ssh;
    private readonly ExecutionPool _pool;
    private readonly WorkerAiProbeService _aiProbe;
    private readonly IDbContextFactory<FactoryCentralDbContext> _dbFactory;
    private readonly IRealtimeNotifier _realtime;
    private readonly ActiveTerminalTracker? _terminals;
    private readonly VisualTargetResolver? _visualTargetResolver;
    private readonly WorkerDesignStagingService? _designStager;
    private readonly IConfiguration _configuration;
    private readonly ILogger<ExecutionOrchestratorService> _logger;
    private readonly IHostApplicationLifetime? _lifetime;
    private readonly SemaphoreSlim _wakeSignal = new(0, int.MaxValue);
    private readonly SemaphoreSlim _dispatchLock = new(1, 1);
    private readonly ConcurrentDictionary<string, Task> _runningTasks = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<Guid, DateTimeOffset> _aiProbeRequestedAt = new();
    private readonly ConcurrentDictionary<Guid, Task> _runningAiProbes = new();
    private readonly string? _jiraSyncWebhookUrl;
    private readonly HttpClient _syncHttp = new() { Timeout = TimeSpan.FromSeconds(5) };
    private int _jiraSyncQueued;

    public int MaxConcurrency => _store.GetConcurrencyPolicy(_configuration).ConfiguredLimit ?? 0;
    public int MaxReviewFixCycles { get; }
    public int MaxConflictAttempts { get; }
    public int MaxTransientRetries { get; }

    public ExecutionOrchestratorService(
        ControlCenterStore store,
        SmartScheduler scheduler,
        RepositoryGitService git,
        GitHubClientService github,
        FactoryVaultRegistry vaults,
        AgentRunnerService agents,
        WorkerSshClient ssh,
        ExecutionPool pool,
        WorkerAiProbeService aiProbe,
        IDbContextFactory<FactoryCentralDbContext> dbFactory,
        IRealtimeNotifier realtime,
        IConfiguration configuration,
        ILogger<ExecutionOrchestratorService> logger,
        ActiveTerminalTracker? terminals = null,
        IHostApplicationLifetime? lifetime = null,
        VisualTargetResolver? visualTargetResolver = null,
        WorkerDesignStagingService? designStager = null)
    {
        _store = store;
        _scheduler = scheduler;
        _git = git;
        _github = github;
        _credentialVault = vaults.GitHubCredentials;
        _agents = agents;
        _ssh = ssh;
        _pool = pool;
        _aiProbe = aiProbe;
        _dbFactory = dbFactory;
        _realtime = realtime;
        _configuration = configuration;
        _logger = logger;
        _terminals = terminals;
        _lifetime = lifetime;
        _visualTargetResolver = visualTargetResolver;
        _designStager = designStager;
        _jiraSyncWebhookUrl = configuration["Factory:JiraSyncWebhookUrl"] ?? configuration["Runner:JiraSyncWebhookUrl"];
        MaxReviewFixCycles = Math.Clamp(configuration.GetValue("Factory:PrAutomation:MaxReviewFixCycles",
            configuration.GetValue("Factory:MaxReviewFixCycles",
                configuration.GetValue("Runner:MaxReviewFixCycles", 3))), 1, 10);
        MaxConflictAttempts = Math.Clamp(configuration.GetValue("Factory:PrAutomation:MaxConflictAttempts",
            configuration.GetValue("Factory:MaxConflictAttempts",
                configuration.GetValue("Runner:MaxConflictAttempts", 2))), 1, 5);
        MaxTransientRetries = Math.Clamp(configuration.GetValue("Factory:MaxTransientRetries",
            configuration.GetValue("Runner:MaxTransientRetries", 3)), 1, 5);
        _store.LifecycleChanged += _ => RequestJiraSync();
        _store.QueueChanged += () =>
        {
            WakeUp();
            _ = _realtime.BroadcastAsync("executions.updated", new { timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() });
        };
        _store.PoolChanged += () =>
        {
            WakeUp();
            _ = _realtime.BroadcastAsync("workers.updated", new { timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() });
        };
        if (_terminals is not null)
        {
            _terminals.SessionEnded += _ =>
            {
                _store.NotifyPoolChanged();
                WakeUp();
            };
        }
    }

    public void WakeUp()
    {
        if (_wakeSignal.CurrentCount == 0)
        {
            try { _wakeSignal.Release(); }
            catch (SemaphoreFullException) { }
        }
    }

    public void RequestWorkerAiRefresh(Guid workerId)
    {
        _aiProbeRequestedAt.TryRemove(workerId, out _);
        WakeUp();
    }

    public void RequestJiraSync()
    {
        if (string.IsNullOrWhiteSpace(_jiraSyncWebhookUrl)) return;
        if (Interlocked.CompareExchange(ref _jiraSyncQueued, 1, 0) != 0) return;
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(120);
                Interlocked.Exchange(ref _jiraSyncQueued, 0);
                using var content = new StringContent("{}", Encoding.UTF8, "application/json");
                using var _ = await _syncHttp.PostAsync(_jiraSyncWebhookUrl, content);
            }
            catch (Exception ex)
            {
                Interlocked.Exchange(ref _jiraSyncQueued, 0);
                _logger.LogDebug(ex, "Instant Jira sync webhook push failed; schedule fallback will retry.");
            }
        });
    }

    public async Task<bool> CanRecoverAsync(TaskExecution job, CancellationToken ct)
    {
        if (job.Status != "Recovery Required") return true;
        if (job.WorkerId is not { } id) return true;
        if (_pool.IsWorkerBusy(id)) return false;

        var worker = _store.GetWorker(id);
        if (worker is null)
            return job.AgentRunId is null && (job.PrNumber is null || await CurrentPullRequestAsync(job, ct) is null);

        var idle = await _ssh.Run(worker, "set -eu; ps -eo comm= | awk '$1 ~ /^(agy|codex|bwrap|git|timeout|node|dotnet|python3)$/ { if ($1 != \"dotnet\" && $1 != \"node\") busy=1 } END { exit busy }'", "/", 8, ct);
        if (!idle.Success)
        {
            // If the previous worker is offline/unreachable (not actively running an AI process) and there is
            // no completed AgentRun to resume delivery from, allow re-queueing onto any available worker.
            if (job.AgentRunId is null &&
                (worker.Public.Status != "connected" || idle.SshStatus is "unreachable" or "needs_key" or "authentication_failed" or "fingerprint_mismatch"))
            {
                return job.PrNumber is null || await CurrentPullRequestAsync(job, ct) is null;
            }
            return false;
        }
        if (job.CheckoutPath is { } path)
        {
            var qPath = "'" + path.Replace("'", "'\\''") + "'";
            var check = await _ssh.Run(worker, $"if [ -d {qPath} ]; then git -C {qPath} -c core.fsmonitor=false status --porcelain; fi", "/", 10, ct);
            if (!check.Success) return false;
        }
        return job.PrNumber is null || await CurrentPullRequestAsync(job, ct) is null;
    }

    private async Task<string?> CurrentPullRequestAsync(TaskExecution job, CancellationToken ct)
    {
        if (job.PrNumber is not { } number || job.RepositoryId is not { } repoId ||
            _store.GetRepository(repoId) is not { } repo || repo.Config.CredentialId is not { } credentialId ||
            _store.GetCredential(credentialId) is not { } credential)
            return "PR or GitHub credentials are missing.";
        string token;
        try { token = _credentialVault.UnprotectString(credentialId, credential.ProtectedToken); }
        catch (Exception error) when (error is CryptographicException or FormatException)
        {
            return "GitHub credentials could not be decrypted.";
        }
        var info = await _github.GetPullRequestConflictInfo(repo.Config.Url, number, token, ct);
        if (!info.Found || !info.IsOpen || info.Merged || info.HeadSha is null || info.BaseSha is null)
            return "The job no longer has a verifiable open PR.";
        if ((job.ExpectedHeadSha is not null && info.HeadSha != job.ExpectedHeadSha) ||
            (job.BaseSha is not null && info.BaseSha != job.BaseSha)) return "The PR head or base SHA has changed.";
        if (job.ExecutionType == "conflict_resolution" && info.Classification != "conflicted")
            return "The PR no longer has a confirmed merge conflict.";
        return null;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (_lifetime is not null && !_lifetime.ApplicationStarted.IsCancellationRequested)
        {
            var startedTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var regStarted = _lifetime.ApplicationStarted.Register(() => startedTcs.TrySetResult());
            using var regStop = stoppingToken.Register(() => startedTcs.TrySetCanceled(stoppingToken));
            try { await startedTcs.Task; }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { return; }
        }

        var cleaned = _store.CleanupCompletedDeliveryExecutions();
        if (cleaned > 0)
            _logger.LogInformation("Cancelled {Count} obsolete execution(s) for already-merged/closed PRs.", cleaned);

        var recovered = _store.RecoverInterruptedExecutions();
        if (recovered > 0)
            _logger.LogWarning("Recovered {Count} interrupted execution(s) into Recovery Required state.", recovered);

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await RecoverExpiredCooldownsAsync(stoppingToken);
                await RecoverStaleAndFailedJobsAsync(stoppingToken);
                await DispatchAvailableAsync(stoppingToken);
                ScheduleWorkerAiProbes(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error in ExecutionOrchestratorService dispatch loop.");
            }

            try
            {
                await _wakeSignal.WaitAsync(TimeSpan.FromSeconds(2), stoppingToken);
                while (_wakeSignal.CurrentCount > 0)
                    await _wakeSignal.WaitAsync(0, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
        }

        if (!_runningTasks.IsEmpty)
            await Task.WhenAll(_runningTasks.Values);
        if (!_runningAiProbes.IsEmpty)
            await Task.WhenAll(_runningAiProbes.Values);
    }

    private async Task RecoverExpiredCooldownsAsync(CancellationToken ct)
    {
        try
        {
            if (_store.ResumeExpiredCooldownWorkers() > 0)
            {
                _logger.LogInformation("Automatically resumed worker(s) whose provider quota cooldown expired.");
            }

            var nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            await using var db = await _dbFactory.CreateDbContextAsync(ct);
            var expired = await db.AiAccounts
                .Where(a => a.CooldownUntilUtc != null && a.CooldownUntilUtc <= nowMs)
                .ToListAsync(ct);
            if (expired.Count == 0) return;
            foreach (var acct in expired)
            {
                acct.CooldownUntilUtc = null;
                acct.CooldownReason = null;
                acct.UpdatedAtUtc = nowMs;
            }
            await db.SaveChangesAsync(ct);
            _store.NotifyPoolChanged();
        }
        catch { }
    }

    private async Task RecoverStaleAndFailedJobsAsync(CancellationToken ct)
    {
        try
        {
            _store.CleanupCompletedDeliveryExecutions();
            if (_store.GetDispatchPaused()) return;

            var now = DateTimeOffset.UtcNow;
            await using var db = await _dbFactory.CreateDbContextAsync(ct);

            var recoveryJobs = await db.TaskExecutions.AsNoTracking()
                .Where(e => e.Status == "Recovery Required")
                .ToListAsync(ct);

            foreach (var job in recoveryJobs)
            {
                if (ct.IsCancellationRequested) break;
                if (DateTimeOffset.TryParse(job.UpdatedAt, out var updatedAt) && now - updatedAt < TimeSpan.FromSeconds(10))
                    continue;
                if (job.WorkerId is { } wid && _pool.IsWorkerBusy(wid))
                    continue;

                if (job.PrNumber is not null && await CurrentPullRequestAsync(job, ct) is not null)
                {
                    var (_, cancelled, _, _, _) = _store.CancelExecution(job.ExecutionId, recovered: true);
                    if (cancelled)
                        _logger.LogInformation("Cancelled obsolete Recovery Required PR execution {ExecutionId} for {IssueKey}.", job.ExecutionId, job.IssueKey);
                    continue;
                }

                if (job.WorkerId is null || await CanRecoverAsync(job, ct))
                {
                    var (_, retried, _, _) = _store.RetryExecution(job.ExecutionId, recovered: true);
                    if (retried)
                        _logger.LogInformation("Automatically re-queued Recovery Required execution {ExecutionId} for {IssueKey}.", job.ExecutionId, job.IssueKey);
                }
            }

            // Re-queue recoverable Failed tasks (feature, review_fix, pr_review, conflict_resolution)
            // bounded by MaxTransientRetries after a 15s cooldown.
            var failedCandidates = await db.TaskExecutions.AsNoTracking()
                .Where(e => e.Status == "Failed" && e.AttemptCount < MaxTransientRetries && e.RepositoryId != null)
                .ToListAsync(ct);

            foreach (var failed in failedCandidates)
            {
                if (ct.IsCancellationRequested) break;
                if (DateTimeOffset.TryParse(failed.UpdatedAt, out var updatedAt) && now - updatedAt < TimeSpan.FromSeconds(15))
                    continue;
                if (failed.RepositoryId is not { } repoId || _store.GetRepository(repoId)?.Config.IsExecutionEnabled != true)
                    continue;
                if (!IsRecoverableFailure(failed.ErrorMessage))
                    continue;

                var hasNewerSameType = await db.TaskExecutions.AsNoTracking()
                    .AnyAsync(e => e.TaskId == failed.TaskId && e.ExecutionType == failed.ExecutionType &&
                                   e.ExecutionId != failed.ExecutionId &&
                                   string.Compare(e.CreatedAt, failed.CreatedAt) > 0, ct);
                if (hasNewerSameType) continue;

                if (failed.ExecutionType == "feature")
                {
                    var hasDelivery = await db.TaskDeliveries.AsNoTracking()
                        .AnyAsync(d => d.TaskId == failed.TaskId || d.IssueKey == failed.IssueKey, ct);
                    if (hasDelivery) continue;
                }
                else
                {
                    if (failed.PrNumber is null || await CurrentPullRequestAsync(failed, ct) is not null)
                        continue;
                    if (failed.ExecutionType == "review_fix")
                    {
                        var totalFixes = await db.TaskExecutions.AsNoTracking()
                            .CountAsync(e => e.TaskId == failed.TaskId && e.ExecutionType == "review_fix", ct);
                        if (totalFixes >= MaxReviewFixCycles * MaxTransientRetries)
                            continue;
                    }
                }

                var (_, retried, newExec, _) = _store.RetryExecution(failed.ExecutionId, maxAttempts: MaxTransientRetries);
                if (retried && newExec is not null)
                {
                    _store.RecordAuditLog(newExec.ExecutionId, "recoverable_retry",
                        $"Automatically queued retry #{newExec.AttemptCount} for failed {failed.ExecutionType} {failed.ExecutionId} ({failed.IssueKey}).",
                        true, failed.IssueKey);
                    _logger.LogInformation("Automatically retried recoverable failed {ExecutionType} execution {ExecutionId} -> {NewExecutionId} for {IssueKey} (attempt {Attempt}/{Max}).",
                        failed.ExecutionType, failed.ExecutionId, newExec.ExecutionId, failed.IssueKey, newExec.AttemptCount, MaxTransientRetries);
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "RecoverStaleAndFailedJobsAsync encountered an error.");
        }
    }

    private void ScheduleWorkerAiProbes(CancellationToken stoppingToken)
    {
        var now = DateTimeOffset.UtcNow;
        foreach (var worker in _store.ListStoredWorkers())
        {
            if (stoppingToken.IsCancellationRequested) break;
            var conn = worker.Public.Connection;
            if (worker.ProtectedKey is null || worker.Public.Status != "connected") continue;
            if (_pool.IsWorkerBusy(conn.Id) || _store.WorkerReserved(conn.Id)) continue;
            if (_runningAiProbes.ContainsKey(conn.Id)) continue;

            var state = _store.GetWorkerAi(conn.Id);
            var obs = state.Observation;
            var unauthenticated = obs is not null && obs.Authentication != "Authenticated";
            if (_aiProbeRequestedAt.TryGetValue(conn.Id, out var lastAttempt) &&
                now - lastAttempt < (unauthenticated ? TimeSpan.FromSeconds(30) : TimeSpan.FromMinutes(2)))
                continue;

            var needsRefresh = obs is null || obs.Models.Length == 0 ||
                (obs.Provider == "agy" && obs.Quota is null && obs.Authentication == "Unknown") ||
                (obs.Authentication != "Authenticated" && now - obs.RefreshedAt >= TimeSpan.FromSeconds(30)) ||
                now - obs.RefreshedAt >= TimeSpan.FromMinutes(5);
            if (!needsRefresh) continue;

            _aiProbeRequestedAt[conn.Id] = now;
            var probeTask = ProbeWorkerAiAsync(worker, stoppingToken);
            _runningAiProbes[conn.Id] = probeTask;
            _ = probeTask.ContinueWith(_ => _runningAiProbes.TryRemove(conn.Id, out Task? _), TaskScheduler.Default);
        }
    }

    private async Task ProbeWorkerAiAsync(StoredWorkerRef worker, CancellationToken ct)
    {
        var id = worker.Public.Connection.Id;
        if (_store.WorkerReserved(id) || !_pool.TryAcquire("ai_refresh", null, null, id, out _, out var lease))
            return;
        try
        {
            var before = _store.GetWorkerAi(id);
            var selection = before.Selection ?? new WorkerAiSelection("agy");
            var fetchModels = before.Observation is null || before.Observation.Provider != selection.Provider ||
                              before.Observation.Models.Length == 0;
            var status = await _aiProbe.RefreshAsync(worker, selection, fetchModels, ct);
            if (before.Selection is null && status.Authentication == "Unavailable")
            {
                var codexStatus = await _aiProbe.RefreshAsync(worker, new WorkerAiSelection("codex"), true, ct);
                if (codexStatus.Authentication != "Unavailable" && codexStatus.Models.Length > 0)
                    status = codexStatus;
            }
            if (!fetchModels && before.Observation is { } prior && prior.Provider == status.Provider)
                status = status with { Models = prior.Models };
            if (before.Configuration is null && (status.Authentication == "Authenticated" || status.Models.Length > 0))
                _store.SaveWorkerAi(id, new(new(status.Provider)), status);
            else
                _store.SaveWorkerAiObservation(id, status);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Background AI probe skipped for worker {WorkerName}.", worker.Public.Connection.Name);
        }
        finally
        {
            _pool.Release(lease);
        }
    }

    private Task DispatchAvailableAsync(CancellationToken stoppingToken) =>
        RunDispatchCycleOnceAsync(probeLiveSsh: true, stoppingToken);

    public async Task<int> RunDispatchCycleOnceAsync(bool probeLiveSsh, CancellationToken stoppingToken)
    {
        if (_store.GetDispatchPaused()) return 0;

        await _dispatchLock.WaitAsync(stoppingToken);
        try
        {
            if (_store.GetDispatchPaused()) return 0;
            _store.RefreshQueuedDependencies();

            var (decisions, blockedUpdates, _) = await _scheduler.PlanWorkConservingDispatchesAsync(
                _configuration, probeLiveSsh, _runningTasks.Count, stoppingToken);

            foreach (var (execId, blockedReason) in blockedUpdates)
            {
                _store.UpdateExecutionBlockedReason(execId, blockedReason);
            }

            var dispatched = 0;
            foreach (var decision in decisions)
            {
                if (stoppingToken.IsCancellationRequested) break;
                if (decision.SelectedWorker is null || decision.SelectedAi is null) continue;

                var job = decision.Job;
                var workerId = decision.SelectedWorker.WorkerId;
                var workerRef = _store.GetWorker(workerId);
                if (workerRef is null) continue;

                if (!_pool.TryAcquire("queued_execution", job.TaskId, job.IssueKey, workerId, out _, out var leaseId))
                    continue;

                TaskExecution? claimed = null;
                try
                {
                    claimed = _store.ClaimQueuedExecution(workerId, decision.SelectedWorker.DisplayName,
                        job.ExecutionId, decision.SelectedAi, decision.SelectedAccountId);
                    if (claimed is null)
                    {
                        _pool.Release(leaseId);
                        continue;
                    }

                    var taskHandle = RunExecutionLifecycleAsync(claimed, workerRef, leaseId, stoppingToken);
                    _runningTasks[claimed.ExecutionId] = taskHandle;
                    dispatched++;
                }
                catch
                {
                    _pool.Release(leaseId);
                    throw;
                }
            }

            return dispatched;
        }
        finally
        {
            _dispatchLock.Release();
        }
    }

    private async Task RunExecutionLifecycleAsync(
        TaskExecution exec,
        StoredWorkerRef worker,
        Guid leaseId,
        CancellationToken serviceStopping)
    {
        using var execCts = CancellationTokenSource.CreateLinkedTokenSource(serviceStopping);
        _pool.RegisterCancellation(exec.ExecutionId, execCts);
        var ct = execCts.Token;

        try
        {
            if (exec.ExecutionType != "feature" && await CurrentPullRequestAsync(exec, ct) is { } staleReason)
            {
                SkipStale(exec, staleReason);
                return;
            }

            switch (exec.ExecutionType)
            {
                case "conflict_resolution":
                    await RunConflictResolutionLifecycleAsync(exec, worker, ct);
                    break;
                case "review_fix":
                    await RunReviewFixLifecycleAsync(exec, worker, ct);
                    break;
                case "pr_review":
                    await RunPrReviewLifecycleAsync(exec, worker, ct);
                    break;
                default:
                    await RunImplementTicketLifecycleAsync(exec, worker, ct);
                    break;
            }
        }
        catch (OperationCanceledException)
        {
            if (serviceStopping.IsCancellationRequested)
            {
                _store.UpdateExecution(exec.ExecutionId,
                    status: "Recovery Required",
                    stage: "recovery_required",
                    errorMessage: "Factory Central is shutting down while execution was active.",
                    appendLog: "Execution interrupted by shutdown.");
            }
            else
            {
                Cancel(exec.ExecutionId, "Execution cancelled.");
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Unhandled error in execution {ExecutionId} ({IssueKey})", exec.ExecutionId, exec.IssueKey);
            Fail(exec.ExecutionId, ex.Message, $"Unhandled error: {ex.Message}");
        }
        finally
        {
            _pool.UnregisterCancellation(exec.ExecutionId);
            _pool.Release(leaseId);
            _runningTasks.TryRemove(exec.ExecutionId, out _);
            RequestWorkerAiRefresh(worker.Public.Connection.Id);
            WakeUp();
        }
    }

    private async Task<string?> CheckExecutionBaselineMismatchAsync(
        TaskExecution exec,
        StoredRepositoryRef repository,
        CancellationToken ct)
    {
        try
        {
            await using var db = await _dbFactory.CreateDbContextAsync(ct);
            var ticket = await db.RequirementJiraTickets.AsNoTracking()
                .Where(t => t.JiraIssueKey == exec.IssueKey)
                .OrderByDescending(t => t.RequirementVersion)
                .FirstOrDefaultAsync(ct);
            if (ticket is null) return null;

            var req = await db.IncomingRequirements.AsNoTracking()
                .FirstOrDefaultAsync(r => r.RequirementId == ticket.RequirementId && r.Version == ticket.RequirementVersion, ct);
            if (req is null) return null;

            var parsed = Requirements.ApprovedRequirementValidator.ValidatePayload(req.PayloadJson).Parsed;
            if (parsed is null || string.Equals(parsed.SchemaVersion, "greenfield-1.0", StringComparison.OrdinalIgnoreCase) ||
                !Requirements.RequirementSyncService.RequiresExistingSourceBaseline(parsed))
            {
                return null;
            }

            if (!GitHubClientService.TryParseOwnerRepo(repository.Config.Url, out var owner, out var repoName))
                return null;

            string? token = null;
            if (repository.Config.CredentialId is { } cid && _store.GetCredential(cid) is { } cred)
            {
                try { token = _credentialVault.UnprotectString(cid, cred.ProtectedToken); }
                catch { }
            }

            var branch = string.IsNullOrWhiteSpace(repository.Config.DefaultBranch) ? "main" : repository.Config.DefaultBranch;
            var (shaOk, headSha, _) = await _github.VerifyRemoteBranch(repository.Config.Url, branch, token, ct);
            if (!shaOk || string.IsNullOrWhiteSpace(headSha))
                return null;

            var (treeOk, entries, _, _) = await _github.GetTreeRecursiveAsync(owner, repoName, headSha, token, ct);
            if (!treeOk || !entries.Any())
                return null;

            var hasCodeBaseline = entries.Any(e => e.Type == "blob" && !IsDocumentationOrMetaFile(e.Path));
            if (hasCodeBaseline)
                return null;

            return $"Blocked by Baseline Mismatch (NEW_PROJECT): repository '{owner}/{repoName}' @ {headSha[..Math.Min(8, headSha.Length)]} contains only documentation/README files, while {parsed.RequirementId} v{parsed.Version} assumes an existing codebase. Reconcile an approved greenfield requirement revision or push the baseline source first.";
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogDebug(ex, "Skipped pre-execution baseline check for {IssueKey}.", exec.IssueKey);
            return null;
        }
    }

    private static bool IsDocumentationOrMetaFile(string path)
    {
        var normalized = path.Replace('\\', '/').TrimStart('/');
        var fileName = Path.GetFileName(normalized);
        if (normalized.StartsWith("docs/", StringComparison.OrdinalIgnoreCase) ||
            normalized.StartsWith(".github/", StringComparison.OrdinalIgnoreCase))
            return true;

        return fileName.EndsWith(".md", StringComparison.OrdinalIgnoreCase) ||
               fileName.Equals(".gitignore", StringComparison.OrdinalIgnoreCase) ||
               fileName.Equals(".gitattributes", StringComparison.OrdinalIgnoreCase) ||
               fileName.Equals(".editorconfig", StringComparison.OrdinalIgnoreCase) ||
               fileName.StartsWith("LICENSE", StringComparison.OrdinalIgnoreCase);
    }

    private async Task RecordAgentUsageAsync(TaskExecution exec, AgentResult agentRes, CancellationToken ct)
    {
        try
        {
            await using var db = await _dbFactory.CreateDbContextAsync(ct);
            var inputTokens = agentRes.Telemetry?.InputTokens ?? 0;
            var outputTokens = agentRes.Telemetry?.OutputTokens ?? 0;
            db.AiUsageLedger.Add(new AiUsageLedgerEntry
            {
                AccountId = exec.AiAccountId,
                WorkerId = exec.WorkerId,
                ExecutionId = exec.ExecutionId,
                Provider = agentRes.Provider,
                Model = agentRes.Telemetry?.Model ?? agentRes.ActualAi?.Model,
                Effort = agentRes.Telemetry?.Effort ?? agentRes.ActualAi?.Effort,
                InputTokens = inputTokens,
                OutputTokens = outputTokens,
                RequestCount = Math.Max(1, agentRes.Attempts),
                DataSource = (inputTokens > 0 || outputTokens > 0) ? TelemetrySource.ProviderReported : TelemetrySource.LocallyMeasured,
                RecordedAtUtc = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
            });
            await db.SaveChangesAsync(ct);
        }
        catch { }
    }

    private async Task RunImplementTicketLifecycleAsync(TaskExecution exec, StoredWorkerRef worker, CancellationToken ct)
    {
        var conn = worker.Public.Connection;
        var task = _store.GetTask(exec.TaskId);
        if (task is null) { Fail(exec.ExecutionId, "Jira task record was not found.", "Task record missing."); return; }

        var issueKey = exec.IssueKey;
        var branch = exec.Branch ?? $"feature/{issueKey}";
        var project = issueKey[..issueKey.LastIndexOf('-')];
        var repository = _store.GetRepositoryForProject(project);
        if (repository is null)
        {
            Fail(exec.ExecutionId, $"No repository is mapped to Jira project {project}.",
                $"Repository mapping missing for project {project}.");
            return;
        }
        if (exec.RepositoryId is { } mapped && repository.Config.Id != mapped)
        {
            Fail(exec.ExecutionId, "The Jira repository mapping changed after this job was queued.",
                "Collect the ticket again with the current repository mapping.");
            return;
        }

        _store.UpdateExecution(exec.ExecutionId, repositoryId: repository.Config.Id, repositoryName: repository.Config.Name, branch: branch);

        if (_store.GetTaskDelivery(exec.TaskId, issueKey) is { } existingDelivery)
        {
            _store.UpdateExecution(exec.ExecutionId, status: "PR Created", stage: "pr_created",
                commitSha: existingDelivery.CommitSha, remoteCommitSha: existingDelivery.RemoteCommitSha,
                prUrl: existingDelivery.PrUrl, prNumber: existingDelivery.PrNumber,
                appendLog: $"Reusing existing delivery PR #{existingDelivery.PrNumber}: {existingDelivery.PrUrl}", finished: true);
            return;
        }

        var checkoutPath = exec.CheckoutPath;
        var prepCorrId = exec.PreparationCorrelationId;
        if (string.IsNullOrWhiteSpace(checkoutPath) || string.IsNullOrWhiteSpace(prepCorrId))
        {
            _store.UpdateExecution(exec.ExecutionId, status: "Preparing", stage: "preparing",
                appendLog: $"Preparing isolated checkout on {conn.Name} for {repository.Config.Name} ({branch}).");
            var (conflict, conflictMsg, _, _) = await _git.CheckExistingBranchOrPr(repository, branch, ct);
            if (conflict)
            {
                Fail(exec.ExecutionId, conflictMsg ?? "Branch or PR already exists.", $"Pre-flight conflict: {conflictMsg}");
                return;
            }
            var prepDetails = await _git.Execute(repository, worker, "prepare", branch, null, null, null, null, ct, isolateTask: true);
            prepCorrId = Guid.NewGuid().ToString("N");
            _store.RecordWorkerEvent(worker, prepCorrId, issueKey, new(
                conn.Id, conn.Name, null, prepDetails.Path, exec.ExecutionId, prepDetails.Result,
                Repository: repository.Config.Name, GitOperation: "prepare", Branch: branch,
                RepositoryId: repository.Config.Id, RepositoryUrl: repository.Config.Url, TaskId: exec.TaskId));
            if (!prepDetails.Result.Success || string.IsNullOrWhiteSpace(prepDetails.Path))
            {
                if (IsWorkerSshOrRuntimeFailure(prepDetails.Result) &&
                    _store.RequeueAfterWorkerFailure(exec.ExecutionId, conn.Name, "SSH/Worker", prepDetails.Result.Message, MaxTransientRetries))
                {
                    _store.RecordAuditLog(exec.ExecutionId, "worker_failover",
                        $"Worker {conn.Name} SSH/prepare failed ({prepDetails.Result.Message}); re-queued {issueKey} for another eligible worker.",
                        true, issueKey);
                    WakeUp();
                    return;
                }
                Fail(exec.ExecutionId, prepDetails.Result.Message, $"Prepare failed: {prepDetails.Result.Message}\n{prepDetails.Result.Stderr}");
                return;
            }
            checkoutPath = prepDetails.Path;
            _store.UpdateExecution(exec.ExecutionId, checkoutPath: checkoutPath, preparationCorrelationId: prepCorrId,
                appendLog: $"Prepared isolated checkout at {checkoutPath} (correlation {prepCorrId}).");
        }

        var agentRunId = exec.AgentRunId;
        string? agentFinalMessage = null;
        string[]? changedFiles = null;
        var agentAlreadyCompleted = agentRunId is { } existingRunId && _store.GetAgentRun(existingRunId)?.Status == "Completed";
        var aiSelection = string.IsNullOrWhiteSpace(exec.AiSelectionJson) ? null
            : JsonSerializer.Deserialize<WorkerAiSelection>(exec.AiSelectionJson, FactoryJson.Options);

        if (!agentAlreadyCompleted)
        {
            if (await CheckExecutionBaselineMismatchAsync(exec, repository, ct) is { } baselineErr)
            {
                _store.UpdateExecutionBlockedReason(exec.ExecutionId, baselineErr);
                Fail(exec.ExecutionId, baselineErr, baselineErr, exec.TaskId, "ai-failed", conn.Name);
                return;
            }

            _store.UpdateExecution(exec.ExecutionId, status: "Coding", stage: "coding",
                appendLog: $"Starting {exec.Provider} agent on {conn.Name}.");

            StagedWorkerDesignContext? stagedDesign = null;
            object? designContract;
            string? visualGuidance;
            object[] engineeringLessons;
            try
            {
                (designContract, visualGuidance, engineeringLessons, stagedDesign) =
                    await LoadEnrichedContextWithStagingAsync(exec, worker, null, isReviewMode: false, repository.Config.Id, ct);
            }
            catch (DesignArtifactValidationException daEx)
            {
                _store.UpdateExecutionBlockedReason(exec.ExecutionId, daEx.Message);
                Fail(exec.ExecutionId, daEx.Message, daEx.Message, exec.TaskId, "ai-failed", conn.Name);
                return;
            }

            var requirements = JsonSerializer.Serialize(new
            {
                issueKey,
                summary = task.Task.Summary,
                description = task.Payload.TryGetProperty("description", out var desc) ? desc : (JsonElement?)null,
                acceptanceCriteria = task.Payload.TryGetProperty("acceptanceCriteria", out var ac) ? ac : (JsonElement?)null,
                designContract,
                pinnedVisualTarget = visualGuidance,
                stagedDesignArtifacts = stagedDesign,
                priorEngineeringLessons = engineeringLessons
            }, FactoryJson.Options);

            AgentResult? agentRes;
            try
            {
                agentRes = await _agents.Run(
                    Guid.NewGuid(), exec.Provider, worker, repository, branch, requirements,
                    exec.TimeoutSeconds, ct, checkoutPath, issueKey, prepCorrId, exec.Verification, exec.TaskId,
                    onStage: s => _store.UpdateExecution(exec.ExecutionId, status: s, stage: s.ToLowerInvariant(), appendLog: $"Entered stage: {s}."),
                    aiSelection: aiSelection,
                    verifyBuildAndTest: BuildVerifyCallback(repository, worker, branch),
                    designArtifactsDir: stagedDesign?.RemoteDir);
            }
            finally
            {
                if (_designStager is not null && stagedDesign is not null)
                    await _designStager.CleanupAsync(worker, stagedDesign.RemoteDir);
            }

            if (agentRes is null) { Fail(exec.ExecutionId, "Agent run could not start.", "Agent failed to start."); return; }
            await RecordAgentUsageAsync(exec, agentRes, ct);

            agentRunId = agentRes.RunId;
            agentFinalMessage = agentRes.Message;
            _store.UpdateExecution(exec.ExecutionId, agentRunId: agentRunId,
                appendLog: $"Agent finished with status '{agentRes.Status}': {agentRes.Message}");

            if (ct.IsCancellationRequested) { Cancel(exec.ExecutionId, "Execution cancelled during agent coding."); return; }
            if (agentRes.Status != "Completed")
            {
                if (await TryHandleProviderFailureAsync(exec, conn, agentRes, ct))
                    return;
                Fail(exec.ExecutionId, agentRes.Message,
                    $"Agent did not complete ({agentRes.Status}): {agentRes.Message}",
                    exec.TaskId, agentRes.Status == "NeedsClarification" ? "ai-need-clarification" : "ai-failed", conn.Name);
                return;
            }
        }

        if (repository.Config.AccessMode != "authenticated_read_write")
        {
            Fail(exec.ExecutionId, "Repository must be configured for Authenticated Read/Write before delivery.",
                "Delivery blocked: repository access mode is not authenticated_read_write.");
            return;
        }
        var hasBuild = !string.IsNullOrWhiteSpace(repository.Config.BuildCommand);
        var hasTest = !string.IsNullOrWhiteSpace(repository.Config.TestCommand);
        if ((!hasBuild || !hasTest) && !exec.ApproveWithoutChecks)
        {
            Fail(exec.ExecutionId, "Build and/or test commands are not configured and approveWithoutChecks is false.",
                "Delivery blocked: missing build/test commands without approval.");
            return;
        }

        var commitSha = exec.CommitSha;
        var buildStatus = exec.BuildStatus ?? (hasBuild ? "Pending" : "Not Run");
        var testStatus = exec.TestStatus ?? (hasTest ? "Pending" : "Not Run");
        if (string.IsNullOrWhiteSpace(commitSha))
        {
            _store.UpdateExecution(exec.ExecutionId, status: "Verifying", stage: "verifying",
                appendLog: "Running repository build/test verification and creating commit.");
            _store.SetTaskLifecycle(exec.TaskId, "In Progress", "ai-testing", executionId: exec.ExecutionId, workerName: conn.Name);

            var requirementsForCommitHeal = JsonSerializer.Serialize(new
            {
                issueKey,
                summary = task.Task.Summary,
                description = task.Payload.TryGetProperty("description", out var desc) ? desc : (JsonElement?)null,
                acceptanceCriteria = task.Payload.TryGetProperty("acceptanceCriteria", out var ac) ? ac : (JsonElement?)null
            }, FactoryJson.Options);
            var commitMessage = $"{issueKey}: {task.Task.Summary}";
            var commitOutcome = await CommitWithSelfHealAsync(
                exec, conn, worker, repository, checkoutPath, branch, commitMessage, prepCorrId,
                requirementsForCommitHeal, aiSelection, allowMergeHead: false, recordCommitEvent: true, ct);
            if (commitOutcome.HandledByProviderFailover) return;
            if (ct.IsCancellationRequested) { Cancel(exec.ExecutionId, "Execution cancelled during verification/commit."); return; }

            var commitDetails = commitOutcome.Details;
            agentRunId = commitOutcome.AgentRunId ?? agentRunId;
            agentFinalMessage = commitOutcome.AgentMessage ?? agentFinalMessage;
            buildStatus = commitDetails.BuildStatus ?? buildStatus;
            testStatus = commitDetails.TestStatus ?? testStatus;
            if (!commitOutcome.Success || string.IsNullOrWhiteSpace(commitDetails.CommitSha))
            {
                _store.UpdateExecution(exec.ExecutionId, buildStatus: buildStatus, testStatus: testStatus);
                Fail(exec.ExecutionId, commitDetails.Result.Message,
                    $"Verification/commit failed (build: {buildStatus}, test: {testStatus}): {commitDetails.Result.Message}\n{commitDetails.Result.Stdout}");
                return;
            }
            commitSha = commitDetails.CommitSha;
            changedFiles = commitDetails.ChangedFiles;
            _store.UpdateExecution(exec.ExecutionId, commitSha: commitSha, buildStatus: buildStatus, testStatus: testStatus,
                appendLog: $"Verification passed (build: {buildStatus}, test: {testStatus}). Committed {commitSha}.");
        }

        _store.UpdateExecution(exec.ExecutionId, status: "Delivering", stage: "delivering",
            appendLog: "Delivering branch via Git bundle and creating pull request.");

        var remoteCommitSha = exec.RemoteCommitSha;
        if (string.IsNullOrWhiteSpace(remoteCommitSha))
        {
            var syncResult = await EnsureSyncedWithBaseAndVerifiedBeforePushAsync(
                exec, conn, worker, repository, task, checkoutPath, branch, repository.Config.DefaultBranch,
                prepCorrId, commitSha, buildStatus, testStatus, changedFiles, ct);
            if (!syncResult.Success)
                return;
            commitSha = syncResult.CommitSha ?? commitSha;
            buildStatus = syncResult.BuildStatus ?? buildStatus;
            testStatus = syncResult.TestStatus ?? testStatus;
            changedFiles = syncResult.ChangedFiles ?? changedFiles;

            var pushDetails = await _git.Execute(repository, worker, "push", branch, null, null, null, null, ct, explicitCheckoutPath: checkoutPath);
            _store.RecordWorkerEvent(worker, Guid.NewGuid().ToString("N"), issueKey, new(
                conn.Id, conn.Name, null, pushDetails.Path, prepCorrId, pushDetails.Result,
                Repository: repository.Config.Name, GitOperation: "push", Branch: branch,
                RepositoryId: repository.Config.Id, RepositoryUrl: repository.Config.Url, TaskId: exec.TaskId));
            if (!pushDetails.Result.Success || string.IsNullOrWhiteSpace(pushDetails.RemoteCommitSha))
            {
                Fail(exec.ExecutionId, pushDetails.Result.Message, $"Push failed: {pushDetails.Result.Message}\n{pushDetails.Result.Stderr}");
                return;
            }
            remoteCommitSha = pushDetails.RemoteCommitSha;
            _store.UpdateExecution(exec.ExecutionId, remoteCommitSha: remoteCommitSha, appendLog: $"Pushed {remoteCommitSha} to {branch}.");
        }

        var prUrl = exec.PrUrl;
        var prNumber = exec.PrNumber;
        if (string.IsNullOrWhiteSpace(prUrl) || prNumber is null)
        {
            var existingOpen = await TryFindExistingOpenPullRequestAsync(repository, branch, ct);
            if (existingOpen is { Found: true, PrUrl: not null, PrNumber: not null })
            {
                prUrl = existingOpen.PrUrl;
                prNumber = existingOpen.PrNumber;
                _store.UpdateExecution(exec.ExecutionId, prUrl: prUrl, prNumber: prNumber,
                    appendLog: $"Resumed existing open PR #{prNumber}: {prUrl}");
            }
            else
            {
                var title = $"{issueKey}: {task.Task.Summary}";
                var prBody = $"Automated PR for Jira {issueKey}: {task.Task.Summary}\n\nCommit: `{remoteCommitSha}`\nBranch: `{branch}`";
                var prDetails = await _git.Execute(repository, worker, "create_pr", branch, null,
                    repository.Config.DefaultBranch, title, prBody, ct, explicitCheckoutPath: checkoutPath, draftPr: exec.DraftPr);
                _store.RecordWorkerEvent(worker, Guid.NewGuid().ToString("N"), issueKey, new(
                    conn.Id, conn.Name, null, prDetails.Path, prepCorrId, prDetails.Result,
                    Repository: repository.Config.Name, GitOperation: "create_pr", Branch: branch,
                    RepositoryId: repository.Config.Id, RepositoryUrl: repository.Config.Url, TaskId: exec.TaskId));
                if (!prDetails.Result.Success || string.IsNullOrWhiteSpace(prDetails.PrUrl) || prDetails.PrNumber is null)
                {
                    Fail(exec.ExecutionId, prDetails.Result.Message, $"PR creation failed: {prDetails.Result.Message}");
                    return;
                }
                prUrl = prDetails.PrUrl;
                prNumber = prDetails.PrNumber;
            }
        }

        _store.SaveTaskDelivery(new TaskDelivery
        {
            TaskId = exec.TaskId, IssueKey = issueKey, WorkerId = conn.Id, RepositoryId = repository.Config.Id,
            PreparationCorrelationId = prepCorrId, AgentRunId = agentRunId!.Value,
            Branch = branch, CommitSha = commitSha, RemoteCommitSha = remoteCommitSha,
            PrUrl = prUrl, PrNumber = prNumber.Value, CreatedAt = DateTimeOffset.UtcNow.ToString("O")
        });

        SaveCodingChangeSummary(exec, repository.Config.Id, prNumber, prUrl, remoteCommitSha, commitSha, changedFiles, agentFinalMessage, task.Task.Summary);
        _store.UpdateExecution(exec.ExecutionId, status: "PR Created", stage: "pr_created", prUrl: prUrl, prNumber: prNumber,
            appendLog: $"PR #{prNumber} created: {prUrl}", finished: true);
        _store.SetTaskLifecycle(exec.TaskId, "AI Pull Request", "ai-pr-created",
            prUrl: prUrl, executionId: exec.ExecutionId, workerName: conn.Name,
            commentBody: $"Pull Request created by Factory Central ({conn.Name}): {prUrl} (Branch: {branch}, Commit: {remoteCommitSha})");
        _store.RecordAuditLog(exec.ExecutionId, "pr_created",
            $"PR #{prNumber} created by {conn.Name} ({branch} -> {repository.Config.DefaultBranch}): {prUrl}",
            true, issueKey);
    }

    private async Task RunPrReviewLifecycleAsync(TaskExecution exec, StoredWorkerRef worker, CancellationToken ct)
    {
        var conn = worker.Public.Connection;
        var issueKey = exec.IssueKey;
        var task = _store.GetTask(exec.TaskId);
        if (task is null) { Fail(exec.ExecutionId, "Jira task record was not found.", "Task record missing."); _store.UpdatePrReviewStatus(exec.ExecutionId, "Failed"); return; }

        var repository = exec.RepositoryId is { } rid ? _store.GetRepository(rid) : _store.GetRepositoryForProject(issueKey[..issueKey.LastIndexOf('-')]);
        if (repository is null) { Fail(exec.ExecutionId, "Mapped repository was not found.", "Repository missing."); _store.UpdatePrReviewStatus(exec.ExecutionId, "Failed"); return; }

        var branch = exec.Branch ?? $"feature/{issueKey}";
        var baseBranch = exec.BaseBranch ?? repository.Config.DefaultBranch;

        _store.UpdateExecution(exec.ExecutionId, status: "Preparing", stage: "preparing_review", repositoryId: repository.Config.Id,
            repositoryName: repository.Config.Name, branch: branch, appendLog: $"Preparing PR review checkout on {conn.Name} for {branch} vs {baseBranch}.");
        _store.UpdatePrReviewStatus(exec.ExecutionId, "Reviewing", workerName: conn.Name);

        var (prepOk, checkoutPath, diffText, prepResult) = await _git.PrepareReviewCheckout(repository, worker, branch, baseBranch, exec.ExpectedHeadSha, ct);
        var prepCorrId = Guid.NewGuid().ToString("N");
        _store.RecordWorkerEvent(worker, prepCorrId, issueKey, new(
            conn.Id, conn.Name, null, checkoutPath, exec.ExecutionId, prepResult,
            Repository: repository.Config.Name, GitOperation: "prepare_review", Branch: branch,
            RepositoryId: repository.Config.Id, RepositoryUrl: repository.Config.Url, TaskId: exec.TaskId));

        if (!prepOk || string.IsNullOrWhiteSpace(checkoutPath))
        {
            Fail(exec.ExecutionId, prepResult.Message, $"Review prepare failed: {prepResult.Message}\n{prepResult.Stderr}");
            _store.UpdatePrReviewStatus(exec.ExecutionId, "Failed");
            return;
        }

        var (checksPassed, buildStatus, testStatus, checkMsg) = await _git.RunVerificationChecks(repository, worker, checkoutPath, ct);
        _store.UpdateExecution(exec.ExecutionId, buildStatus: buildStatus, testStatus: testStatus,
            appendLog: $"Review verification: {checkMsg} (build: {buildStatus}, test: {testStatus}).");

        if (buildStatus == AgentVerification.EnvironmentBlocked || testStatus == AgentVerification.EnvironmentBlocked)
        {
            Fail(exec.ExecutionId, checkMsg, checkMsg);
            _store.UpdatePrReviewStatus(exec.ExecutionId, "VerificationBlocked", reviewComment: checkMsg);
            _store.RecordAuditLog(exec.ExecutionId, "verification_environment_blocked", checkMsg, false, issueKey);
            return;
        }

        _store.UpdateExecution(exec.ExecutionId, status: "Coding", stage: "reviewing", checkoutPath: checkoutPath,
            preparationCorrelationId: prepCorrId, appendLog: $"Running {exec.Provider} AI review on {conn.Name}.");

        var latestVisualQa = _store.GetLatestVisualQaRun(exec.TaskId, exec.ExpectedHeadSha);
        StagedWorkerDesignContext? stagedReviewDesign = null;
        object? revDesignContract;
        string? revVisualGuidance;
        object[] revLessons;
        try
        {
            (revDesignContract, revVisualGuidance, revLessons, stagedReviewDesign) =
                await LoadEnrichedContextWithStagingAsync(exec, worker, latestVisualQa?.ArtifactDir, isReviewMode: true, repository.Config.Id, ct);
        }
        catch (DesignArtifactValidationException daEx)
        {
            _store.UpdateExecutionBlockedReason(exec.ExecutionId, daEx.Message);
            Fail(exec.ExecutionId, daEx.Message, daEx.Message);
            _store.UpdatePrReviewStatus(exec.ExecutionId, "Failed", reviewComment: daEx.Message);
            return;
        }

        var priorFindings = _store.ListReviewFindings(exec.TaskId, onlyUnresolved: false);
        var reviewRound = Math.Max(1, _store.CountReviewRounds(exec.TaskId));
        var devWorkerId = _store.GetDeveloperWorkerIdForTask(exec.TaskId);

        var requirements = JsonSerializer.Serialize(new
        {
            issueKey, summary = task.Task.Summary,
            description = task.Payload.TryGetProperty("description", out var desc) ? desc : (JsonElement?)null,
            acceptanceCriteria = task.Payload.TryGetProperty("acceptanceCriteria", out var ac) ? ac : (JsonElement?)null,
            reviewRound,
            designContract = revDesignContract,
            pinnedVisualTarget = revVisualGuidance,
            stagedDesignArtifacts = stagedReviewDesign,
            priorEngineeringLessons = revLessons,
            priorFindings = priorFindings.Select(f => new
            {
                f.FindingCode,
                f.ReviewRound,
                f.AcceptanceCriterion,
                f.Severity,
                f.Mandatory,
                f.Title,
                f.Summary,
                f.Evidence,
                f.AffectedFilesJson,
                f.ResolutionStatus,
                f.VerificationResult
            }),
            latestVisualQa = latestVisualQa is null ? null : new
            {
                latestVisualQa.Id,
                latestVisualQa.Status,
                latestVisualQa.TotalCases,
                latestVisualQa.PassedCases,
                latestVisualQa.FailedCases,
                latestVisualQa.HeadSha,
                latestVisualQa.IsStale,
                latestVisualQa.Summary,
                latestVisualQa.FailureReasonsJson,
                latestVisualQa.ScreenResultsJson,
                latestVisualQa.MultimodalComparisonJson
            },
            pullRequest = new
            {
                prNumber = exec.PrNumber,
                prUrl = exec.PrUrl,
                branch,
                baseBranch,
                diff = diffText,
                verification = new { checksPassed, buildStatus, testStatus, message = checkMsg }
            }
        }, FactoryJson.Options);

        var aiSelection = string.IsNullOrWhiteSpace(exec.AiSelectionJson) ? null
            : JsonSerializer.Deserialize<WorkerAiSelection>(exec.AiSelectionJson, FactoryJson.Options);
        AgentResult? agentRes;
        try
        {
            agentRes = await _agents.Run(Guid.NewGuid(), exec.Provider, worker, repository, branch, requirements,
                exec.TimeoutSeconds, ct, checkoutPath, issueKey, prepCorrId, null, exec.TaskId, readOnlyReview: true,
                aiSelection: aiSelection, designArtifactsDir: stagedReviewDesign?.RemoteDir);
        }
        finally
        {
            if (_designStager is not null && stagedReviewDesign is not null)
                await _designStager.CleanupAsync(worker, stagedReviewDesign.RemoteDir);
        }

        if (agentRes is null) { Fail(exec.ExecutionId, "Review agent run could not start.", "Agent failed to start."); _store.UpdatePrReviewStatus(exec.ExecutionId, "Failed"); return; }
        await RecordAgentUsageAsync(exec, agentRes, ct);
        _store.UpdateExecution(exec.ExecutionId, agentRunId: agentRes.RunId);
        if (ct.IsCancellationRequested) { Cancel(exec.ExecutionId, "PR review cancelled."); _store.UpdatePrReviewStatus(exec.ExecutionId, "Failed"); return; }
        if (agentRes.Status != "Completed")
        {
            if (await TryHandleProviderFailureAsync(exec, conn, agentRes, ct))
                return;
            Fail(exec.ExecutionId, agentRes.Message, $"AI review did not complete ({agentRes.Status}): {agentRes.Message}");
            _store.UpdatePrReviewStatus(exec.ExecutionId, "Failed");
            return;
        }

        var reviewText = (agentRes.Message ?? "").Trim();
        var aiApproved = reviewText.Contains("VERDICT: READY_FOR_MERGE", StringComparison.OrdinalIgnoreCase);

        string? token = null;
        if (repository.Config.CredentialId is { } cid && _store.GetCredential(cid) is { } cred)
        {
            try { token = _credentialVault.UnprotectString(cid, cred.ProtectedToken); }
            catch { }
        }
        var hasConflict = false;
        if (exec.PrNumber is { } checkPr && !string.IsNullOrWhiteSpace(token))
        {
            var prInfo = await _github.GetPullRequestConflictInfo(repository.Config.Url, checkPr, token, ct);
            if (prInfo.Found && prInfo.Classification == "conflicted") hasConflict = true;
        }

        var structuredReview = ExtractStructuredReviewFindings(reviewText);
        var currentReviewRecord = _store.ListPrReviews()
            .Where(r => r.TaskId == exec.TaskId && r.ExecutionId == exec.ExecutionId)
            .OrderByDescending(r => r.UpdatedAt)
            .FirstOrDefault();

        if (currentReviewRecord is not null)
        {
            _store.PersistReviewRoundFindings(
                exec.TaskId,
                issueKey,
                repository.Config.Id,
                exec.PrNumber ?? currentReviewRecord.PrNumber,
                exec.ExpectedHeadSha ?? currentReviewRecord.HeadSha,
                exec.BaseSha ?? currentReviewRecord.BaseSha,
                currentReviewRecord.Id,
                exec.ExecutionId,
                conn.Id.ToString(),
                reviewRound,
                structuredReview.NewFindings,
                structuredReview.PriorVerifications);
        }

        var hasUnresolvedMandatoryFindings = _store.HasUnresolvedMandatoryFindings(exec.TaskId);
        var activeWorkerCount = _store.ListWorkerPoolEntries().Count(w => w.SchedulingEnabled && !w.IsPaused && !w.IsDraining);
        var selfReviewViolation = activeWorkerCount > 1 && devWorkerId.HasValue && devWorkerId.Value == conn.Id;
        var acceptanceMissing = structuredReview.AcceptanceCoverageVerified == false;

        var verdict = (aiApproved && checksPassed && !hasConflict && !hasUnresolvedMandatoryFindings && !selfReviewViolation && !acceptanceMissing)
            ? "ready-for-merge"
            : "need-fix";
        if (await CurrentPullRequestAsync(exec, ct) is { } staleReason) { SkipStale(exec, staleReason); return; }
        if (aiApproved && !checksPassed) reviewText += $"\n\n[Factory Gate] Build/Test verification failed ({checkMsg}); overriding verdict to need-fix.";
        if (aiApproved && hasConflict) reviewText += "\n\n[Factory Gate] PR has unresolved merge conflicts; overriding verdict to need-fix.";
        if (aiApproved && hasUnresolvedMandatoryFindings)
        {
            reviewText += "\n\n[Factory Gate] Unresolved or unverified prior mandatory review findings remain open; overriding verdict to need-fix.";
            _store.RecordEngineeringFeedback(repository.Config.Id, null, issueKey, exec.TaskId,
                conn.Id, conn.Name, exec.Provider, "UnverifiedReviewFinding", "Critical",
                "AI reviewer attempted READY_FOR_MERGE while prior mandatory findings remained unresolved.",
                "Always verify EVERY previous ReviewFinding ID in <REVIEW_FINDINGS_JSON>.priorVerifications with concrete evidence before approving.",
                exec.ExecutionId, null, exec.ExpectedHeadSha);
        }
        if (aiApproved && selfReviewViolation)
        {
            reviewText += "\n\n[Factory Gate] Self-review rejected: independent reviewer required.";
            _store.RecordEngineeringFeedback(repository.Config.Id, null, issueKey, exec.TaskId,
                conn.Id, conn.Name, exec.Provider, "SelfApprovalBlocked", "Critical",
                "Authoring worker attempted self-approval while independent workers were available.",
                "Never self-approve code; route PR review to an independent worker identity.",
                exec.ExecutionId, null, exec.ExpectedHeadSha);
        }
        if (aiApproved && acceptanceMissing)
            reviewText += "\n\n[Factory Gate] acceptanceCoverageVerified reported false; overriding verdict to need-fix.";

        foreach (var nf in structuredReview.NewFindings.Where(f => f.Mandatory))
        {
            _store.RecordEngineeringFeedback(repository.Config.Id, null, issueKey, exec.TaskId,
                devWorkerId, null, exec.Provider,
                nf.AcceptanceCriterion.Contains("Visual", StringComparison.OrdinalIgnoreCase) ? "VisualLayoutMismatch" : "ReviewDefect",
                nf.Severity, nf.Title, nf.Summary, exec.ExecutionId, null, exec.ExpectedHeadSha);
        }

        var ghCommented = false;
        if (exec.PrNumber is { } prNum && !string.IsNullOrWhiteSpace(token))
        {
            var ghBody = $"### AI Code Review ({conn.Name} · `{exec.Provider}`)\n\n**Verdict:** `{verdict}` (build: `{buildStatus}`, test: `{testStatus}`)\n\n{reviewText}";
            var (ok, msg) = await _github.PostPullRequestComment(repository.Config.Url, prNum, ghBody, token, ct);
            ghCommented = ok;
            _store.UpdateExecution(exec.ExecutionId, appendLog: msg);
        }

        _store.UpdatePrReviewStatus(exec.ExecutionId, "Reviewed", conn.Name, verdict, reviewText, ghCommented);
        _store.UpdateExecution(exec.ExecutionId, status: "Reviewed", stage: "reviewed", appendLog: $"AI review completed ({verdict}).", finished: true);
        _store.SetTaskLifecycle(exec.TaskId, "AI Reviewed", verdict, prUrl: exec.PrUrl, executionId: exec.ExecutionId, workerName: conn.Name,
            commentBody: $"AI PR Review ({conn.Name}) · Verdict: {verdict} · {exec.PrUrl}\n\n{reviewText[..Math.Min(reviewText.Length, 1400)]}");
        _store.RecordAuditLog(exec.ExecutionId, "pr_reviewed",
            $"PR #{exec.PrNumber} AI review completed by {conn.Name}: verdict={verdict} (build={buildStatus}, test={testStatus}).",
            true, issueKey);
    }

    private async Task RunReviewFixLifecycleAsync(TaskExecution exec, StoredWorkerRef worker, CancellationToken ct)
    {
        var conn = worker.Public.Connection;
        var issueKey = exec.IssueKey;
        var task = _store.GetTask(exec.TaskId);
        if (task is null) { Fail(exec.ExecutionId, "Jira task record was not found.", "Task record missing."); _store.UpdateReviewFixStatus(exec.ExecutionId, "Failed"); return; }

        var repository = exec.RepositoryId is { } rid ? _store.GetRepository(rid) : _store.GetRepositoryForProject(issueKey[..issueKey.LastIndexOf('-')]);
        if (repository is null) { Fail(exec.ExecutionId, "Mapped repository was not found.", "Repository missing."); _store.UpdateReviewFixStatus(exec.ExecutionId, "Failed"); return; }

        var review = _store.GetReviewByFixExecution(exec.ExecutionId);
        var branch = exec.Branch ?? $"feature/{issueKey}";
        var baseBranch = exec.BaseBranch ?? repository.Config.DefaultBranch;

        _store.UpdateExecution(exec.ExecutionId, status: "Preparing", stage: "preparing_fix", repositoryId: repository.Config.Id,
            repositoryName: repository.Config.Name, branch: branch, appendLog: $"Preparing review-fix checkout on {conn.Name} for {branch}.");
        _store.UpdateReviewFixStatus(exec.ExecutionId, "Fixing");

        var (prepOk, checkoutPath, _, prepResult) = await _git.PrepareReviewCheckout(repository, worker, branch, baseBranch, exec.ExpectedHeadSha, ct);
        var prepCorrId = Guid.NewGuid().ToString("N");
        _store.RecordWorkerEvent(worker, prepCorrId, issueKey, new(
            conn.Id, conn.Name, null, checkoutPath, exec.ExecutionId, prepResult,
            Repository: repository.Config.Name, GitOperation: "prepare_review_fix", Branch: branch,
            RepositoryId: repository.Config.Id, RepositoryUrl: repository.Config.Url, TaskId: exec.TaskId));

        if (!prepOk || string.IsNullOrWhiteSpace(checkoutPath))
        {
            if (IsWorkerSshOrRuntimeFailure(prepResult) &&
                _store.RequeueAfterWorkerFailure(exec.ExecutionId, conn.Name, "SSH/Worker", prepResult.Message, MaxTransientRetries))
            {
                _store.RecordAuditLog(exec.ExecutionId, "worker_failover",
                    $"Worker {conn.Name} SSH/prepare failed during review-fix ({prepResult.Message}); re-queued {issueKey}.",
                    true, issueKey);
                WakeUp();
                return;
            }
            Fail(exec.ExecutionId, prepResult.Message, $"Review-fix prepare failed: {prepResult.Message}");
            _store.UpdateReviewFixStatus(exec.ExecutionId, "Failed");
            return;
        }

        _store.UpdateExecution(exec.ExecutionId, status: "Coding", stage: "fixing_review", checkoutPath: checkoutPath,
            preparationCorrelationId: prepCorrId, appendLog: $"Running {exec.Provider} agent on {conn.Name} to address review feedback.");

        var failedVqa = _store.GetLatestVisualQaRun(exec.TaskId);
        StagedWorkerDesignContext? stagedFixDesign = null;
        object? fixDesignContract;
        string? fixVisualGuidance;
        object[] fixLessons;
        try
        {
            (fixDesignContract, fixVisualGuidance, fixLessons, stagedFixDesign) =
                await LoadEnrichedContextWithStagingAsync(exec, worker, failedVqa?.ArtifactDir, isReviewMode: true, repository.Config.Id, ct);
        }
        catch (DesignArtifactValidationException daEx)
        {
            _store.UpdateExecutionBlockedReason(exec.ExecutionId, daEx.Message);
            Fail(exec.ExecutionId, daEx.Message, daEx.Message, exec.TaskId, "ai-failed", conn.Name);
            _store.UpdateReviewFixStatus(exec.ExecutionId, "Failed");
            return;
        }
        var openFindingsForFix = _store.ListReviewFindings(exec.TaskId, onlyUnresolved: true);

        var requirements = JsonSerializer.Serialize(new
        {
            issueKey, summary = task.Task.Summary,
            description = task.Payload.TryGetProperty("description", out var desc) ? desc : (JsonElement?)null,
            acceptanceCriteria = task.Payload.TryGetProperty("acceptanceCriteria", out var ac) ? ac : (JsonElement?)null,
            designContract = fixDesignContract,
            pinnedVisualTarget = fixVisualGuidance,
            stagedDesignArtifacts = stagedFixDesign,
            priorEngineeringLessons = fixLessons,
            openFindings = openFindingsForFix.Select(f => new
            {
                f.FindingCode,
                f.AcceptanceCriterion,
                f.Severity,
                f.Title,
                f.Summary,
                f.Evidence,
                f.AffectedFilesJson,
                f.ResolutionStatus
            }),
            latestVisualQaFailure = (failedVqa is not null && failedVqa.Status is "Failed" or "Blocked") ? new
            {
                failedVqa.Id,
                failedVqa.Status,
                failedVqa.TotalCases,
                failedVqa.PassedCases,
                failedVqa.FailedCases,
                failedVqa.Summary,
                failedVqa.FailureReasonsJson,
                failedVqa.DeviationsJson,
                failedVqa.ScreenResultsJson,
                failedVqa.MultimodalComparisonJson,
                failedVqa.ConsoleErrorsJson,
                failedVqa.ApiFailuresJson
            } : null,
            reviewFeedback = review?.ReviewComment ?? "Address every unresolved finding in openFindings and latestVisualQaFailure.",
            reviewFixGuidance = "Make concrete repository file edits addressing EVERY item in openFindings, latestVisualQaFailure, and reviewFeedback. Implement the COMPLETE approved designContract/pinnedVisualTarget structure, layout architecture, Light/Dark tokens, routes, component specs, interactive controls, API routes, and tests—never make superficial CSS tweaks to bypass visual QA.",
            previousAttemptNote = exec.AttemptCount > 0 ? $"Retry attempt #{exec.AttemptCount}: make concrete code changes resolving all remaining findings and verify build/tests cleanly." : null
        }, FactoryJson.Options);

        var aiSelection = string.IsNullOrWhiteSpace(exec.AiSelectionJson) ? null
            : JsonSerializer.Deserialize<WorkerAiSelection>(exec.AiSelectionJson, FactoryJson.Options);
        AgentResult? agentRes;
        try
        {
            agentRes = await _agents.Run(Guid.NewGuid(), exec.Provider, worker, repository, branch, requirements,
                exec.TimeoutSeconds, ct, checkoutPath, issueKey, prepCorrId, exec.Verification, exec.TaskId,
                onStage: s => _store.UpdateExecution(exec.ExecutionId, status: s, stage: s.ToLowerInvariant(), appendLog: $"Entered stage: {s}."),
                aiSelection: aiSelection,
                verifyBuildAndTest: BuildVerifyCallback(repository, worker, branch),
                allowNoChangesIfVerified: true,
                designArtifactsDir: stagedFixDesign?.RemoteDir);
        }
        finally
        {
            if (_designStager is not null && stagedFixDesign is not null)
                await _designStager.CleanupAsync(worker, stagedFixDesign.RemoteDir);
        }

        if (agentRes is null) { Fail(exec.ExecutionId, "Fix agent run could not start.", "Agent failed to start."); _store.UpdateReviewFixStatus(exec.ExecutionId, "Failed"); return; }
        await RecordAgentUsageAsync(exec, agentRes, ct);
        _store.UpdateExecution(exec.ExecutionId, agentRunId: agentRes.RunId, appendLog: $"Agent finished '{agentRes.Status}': {agentRes.Message}");
        if (ct.IsCancellationRequested) { Cancel(exec.ExecutionId, "Review fix cancelled."); _store.UpdateReviewFixStatus(exec.ExecutionId, "Cancelled"); return; }
        if (agentRes.Status != "Completed")
        {
            if (await TryHandleProviderFailureAsync(exec, conn, agentRes, ct))
                return;
            Fail(exec.ExecutionId, agentRes.Message, $"Agent did not complete ({agentRes.Status}): {agentRes.Message}",
                exec.TaskId, agentRes.Status == "NeedsClarification" ? "ai-need-clarification" : "ai-failed", conn.Name);
            _store.UpdateReviewFixStatus(exec.ExecutionId, "Failed");
            return;
        }

        _store.UpdateExecution(exec.ExecutionId, status: "Verifying", stage: "verifying", appendLog: "Running build/test verification and committing review fixes.");
        _store.SetTaskLifecycle(exec.TaskId, "In Progress", "ai-testing", executionId: exec.ExecutionId, workerName: conn.Name);

        if (agentRes.ModifiedFiles.Length == 0 && agentRes.CreatedFiles.Length == 0)
        {
            var hasUnresolvedFindings = _store.HasUnresolvedMandatoryFindings(exec.TaskId);
            var preNoChangeCheck = await _git.VerifyPreCommitAsync(repository, worker, checkoutPath, branch, ct);
            if (!preNoChangeCheck.Success &&
                preNoChangeCheck.Message.Contains("No changed or untracked files to commit", StringComparison.OrdinalIgnoreCase))
            {
                if (hasUnresolvedFindings)
                {
                    var noFixMsg = "Review-fix agent made zero code changes despite open mandatory findings / Visual QA failures.";
                    _store.RecordEngineeringFeedback(repository.Config.Id, null, issueKey, exec.TaskId,
                        conn.Id, conn.Name, exec.Provider, "RepeatedLoopFailure", "High", noFixMsg,
                        "Zero-diff fix runs cannot resolve open findings; modify the failing code and tests directly.", exec.ExecutionId, null, exec.ExpectedHeadSha);
                    Fail(exec.ExecutionId, noFixMsg, noFixMsg);
                    _store.UpdateReviewFixStatus(exec.ExecutionId, "Failed");
                    return;
                }
                var verifyClean = await _git.RunVerificationChecksAsWorkerResult(repository, worker, checkoutPath, ct);
                if (verifyClean.Success)
                {
                    _store.MarkReviewForReReview(exec.ExecutionId);
                    _store.UpdateExecution(exec.ExecutionId, status: "Completed", stage: "completed",
                        buildStatus: "Passed", testStatus: "Passed",
                        appendLog: "Build and test verification passed cleanly without requiring code changes; queued fresh PR review.",
                        finished: true);
                    _store.SetTaskLifecycle(exec.TaskId, "AI Pull Request", "ai-review-fixed", prUrl: exec.PrUrl, executionId: exec.ExecutionId,
                        workerName: conn.Name, commentBody: $"Verification passed cleanly with no code changes needed on PR #{exec.PrNumber}: {exec.PrUrl}");
                    _store.RecordAuditLog(exec.ExecutionId, "pr_review_fixed",
                        $"PR #{exec.PrNumber} verified clean by {conn.Name} without requiring edits; queued fresh AI review.",
                        true, issueKey);
                    return;
                }
            }
        }

        var fixCommitOutcome = await CommitWithSelfHealAsync(
            exec, conn, worker, repository, checkoutPath, branch, $"{issueKey}: address AI review feedback", prepCorrId,
            requirements, aiSelection, allowMergeHead: false, recordCommitEvent: false, ct);
        if (fixCommitOutcome.HandledByProviderFailover) return;
        if (ct.IsCancellationRequested) { Cancel(exec.ExecutionId, "Review fix cancelled."); _store.UpdateReviewFixStatus(exec.ExecutionId, "Cancelled"); return; }
        var commitDetails = fixCommitOutcome.Details;
        var fixFinalAgentMessage = fixCommitOutcome.AgentMessage ?? agentRes.Message;
        if (!fixCommitOutcome.Success || string.IsNullOrWhiteSpace(commitDetails.CommitSha))
        {
            Fail(exec.ExecutionId, commitDetails.Result.Message, $"Commit failed: {commitDetails.Result.Message}");
            _store.UpdateReviewFixStatus(exec.ExecutionId, "Failed");
            return;
        }

        _store.UpdateExecution(exec.ExecutionId, status: "Delivering", stage: "delivering", commitSha: commitDetails.CommitSha,
            buildStatus: commitDetails.BuildStatus, testStatus: commitDetails.TestStatus);
        var syncFixResult = await EnsureSyncedWithBaseAndVerifiedBeforePushAsync(
            exec, conn, worker, repository, task, checkoutPath, branch, baseBranch,
            prepCorrId, commitDetails.CommitSha, commitDetails.BuildStatus, commitDetails.TestStatus, commitDetails.ChangedFiles, ct);
        if (!syncFixResult.Success)
        {
            _store.UpdateReviewFixStatus(exec.ExecutionId, "Failed");
            return;
        }
        var finalCommitSha = syncFixResult.CommitSha ?? commitDetails.CommitSha;
        var finalChangedFiles = syncFixResult.ChangedFiles ?? commitDetails.ChangedFiles;

        var pushDetails = await _git.Execute(repository, worker, "push", branch, null, null, null, null, ct, explicitCheckoutPath: checkoutPath);
        if (!pushDetails.Result.Success || string.IsNullOrWhiteSpace(pushDetails.RemoteCommitSha))
        {
            Fail(exec.ExecutionId, pushDetails.Result.Message, $"Push failed: {pushDetails.Result.Message}");
            _store.UpdateReviewFixStatus(exec.ExecutionId, "Failed");
            return;
        }

        _store.UpdateDeliveryCommits(exec.TaskId, finalCommitSha, pushDetails.RemoteCommitSha);
        SaveCodingChangeSummary(exec, repository.Config.Id, exec.PrNumber, exec.PrUrl, pushDetails.RemoteCommitSha,
            finalCommitSha, finalChangedFiles, fixFinalAgentMessage, $"Review fixes for {task.Task.Summary}");
        _store.UpdateReviewFixStatus(exec.ExecutionId, "PR Updated");
        _store.UpdateExecution(exec.ExecutionId, status: "PR Updated", stage: "pr_updated", remoteCommitSha: pushDetails.RemoteCommitSha,
            appendLog: $"Review fixes pushed ({pushDetails.RemoteCommitSha}).", finished: true);
        _store.SetTaskLifecycle(exec.TaskId, "AI Pull Request", "ai-review-fixed", prUrl: exec.PrUrl, executionId: exec.ExecutionId,
            workerName: conn.Name, commentBody: $"AI review fixes pushed by {conn.Name} to PR #{exec.PrNumber}: {exec.PrUrl}");
        _store.RecordAuditLog(exec.ExecutionId, "pr_review_fixed",
            $"Review fixes pushed to PR #{exec.PrNumber} by {conn.Name} ({pushDetails.RemoteCommitSha[..Math.Min(8, pushDetails.RemoteCommitSha.Length)]}).",
            true, issueKey);
    }

    private async Task RunConflictResolutionLifecycleAsync(TaskExecution exec, StoredWorkerRef worker, CancellationToken ct)
    {
        var conn = worker.Public.Connection;
        var issueKey = exec.IssueKey;
        var task = _store.GetTask(exec.TaskId);
        if (task is null) { FailConflict(exec, "Jira task record was not found.", "Task record missing."); return; }

        var repository = exec.RepositoryId is { } rid ? _store.GetRepository(rid) : _store.GetRepositoryForProject(issueKey[..issueKey.LastIndexOf('-')]);
        if (repository is null) { FailConflict(exec, "Mapped repository was not found.", "Repository missing."); return; }

        var branch = exec.Branch ?? $"feature/{issueKey}";
        var baseBranch = exec.BaseBranch ?? repository.Config.DefaultBranch;

        _store.UpdateExecution(exec.ExecutionId, status: "Preparing", stage: "resolving_conflict", repositoryId: repository.Config.Id,
            repositoryName: repository.Config.Name, branch: branch, appendLog: $"Preparing conflict resolution on {conn.Name}.");
        _store.UpdateConflictStatus(exec.TaskId, "ResolvingConflict");

        var (prepOk, checkoutPath, conflictingFiles, mergeState, prepResult) =
            await _git.PrepareConflictMerge(repository, worker, branch, baseBranch, exec.ExpectedHeadSha, ct);
        var prepCorrId = Guid.NewGuid().ToString("N");

        if (!prepOk || string.IsNullOrWhiteSpace(checkoutPath))
        {
            FailConflict(exec, prepResult.Message, $"Conflict prepare failed: {prepResult.Message}");
            return;
        }

        _store.UpdateExecution(exec.ExecutionId, checkoutPath: checkoutPath, preparationCorrelationId: prepCorrId, conflictingFiles: conflictingFiles);
        _store.UpdateConflictStatus(exec.TaskId, "ResolvingConflict", conflictingFiles: conflictingFiles);

        string? conflictAgentMsg = null;
        var conflictAiSelection = string.IsNullOrWhiteSpace(exec.AiSelectionJson) ? null
            : JsonSerializer.Deserialize<WorkerAiSelection>(exec.AiSelectionJson, FactoryJson.Options);
        var conflictRequirements = JsonSerializer.Serialize(new
        {
            issueKey, summary = task.Task.Summary,
            description = task.Payload.TryGetProperty("description", out var desc) ? desc : (JsonElement?)null,
            acceptanceCriteria = task.Payload.TryGetProperty("acceptanceCriteria", out var ac) ? ac : (JsonElement?)null,
            conflictResolution = new { branch, baseBranch, prNumber = exec.PrNumber, prUrl = exec.PrUrl, conflictingFiles }
        }, FactoryJson.Options);
        if (mergeState == "conflicted")
        {
            var agentRes = await _agents.Run(Guid.NewGuid(), exec.Provider, worker, repository, branch, conflictRequirements,
                exec.TimeoutSeconds, ct, checkoutPath, issueKey, prepCorrId, exec.Verification, exec.TaskId,
                onStage: s => _store.UpdateExecution(exec.ExecutionId, status: s, stage: s.ToLowerInvariant()),
                allowMergeConflict: true, aiSelection: conflictAiSelection,
                verifyBuildAndTest: BuildVerifyCallback(repository, worker, branch, allowMergeHead: true));

            if (agentRes is null) { FailConflict(exec, "Agent run could not start.", "Agent failed to start."); return; }
            await RecordAgentUsageAsync(exec, agentRes, ct);
            conflictAgentMsg = agentRes.Message;
            if (agentRes.Status != "Completed")
            {
                if (await TryHandleProviderFailureAsync(exec, conn, agentRes, ct))
                    return;
                FailConflict(exec, agentRes.Message, $"Agent did not complete ({agentRes.Status}): {agentRes.Message}");
                return;
            }
        }

        var (markersClean, markerMsg) = await _git.VerifyNoConflictMarkers(worker, checkoutPath, ct);
        if (!markersClean) { FailConflict(exec, markerMsg, $"Conflict verification failed: {markerMsg}"); return; }

        var commitMsg = $"Merge {baseBranch} into {branch} to resolve conflicts ({issueKey})";
        var conflictCommitOutcome = await CommitWithSelfHealAsync(
            exec, conn, worker, repository, checkoutPath, branch, commitMsg, prepCorrId,
            conflictRequirements, conflictAiSelection, allowMergeHead: true, recordCommitEvent: false, ct);
        if (conflictCommitOutcome.HandledByProviderFailover) return;
        var commitDetails = conflictCommitOutcome.Details;
        conflictAgentMsg = conflictCommitOutcome.AgentMessage ?? conflictAgentMsg;
        if (!conflictCommitOutcome.Success || string.IsNullOrWhiteSpace(commitDetails.CommitSha))
        {
            FailConflict(exec, commitDetails.Result.Message, $"Commit failed: {commitDetails.Result.Message}");
            return;
        }

        var pushDetails = await _git.Execute(repository, worker, "push", branch, null, null, null, null, ct, explicitCheckoutPath: checkoutPath);
        if (!pushDetails.Result.Success || string.IsNullOrWhiteSpace(pushDetails.RemoteCommitSha))
        {
            FailConflict(exec, pushDetails.Result.Message, $"Push failed: {pushDetails.Result.Message}");
            return;
        }

        _store.UpdateDeliveryCommits(exec.TaskId, commitDetails.CommitSha, pushDetails.RemoteCommitSha);
        SaveCodingChangeSummary(exec, repository.Config.Id, exec.PrNumber, exec.PrUrl, pushDetails.RemoteCommitSha,
            commitDetails.CommitSha, commitDetails.ChangedFiles, conflictAgentMsg, $"Conflict resolution for {task.Task.Summary}");
        _store.UpdateConflictStatus(exec.TaskId, "PRUpdated", conflictingFiles, null, pushDetails.RemoteCommitSha);
        _store.UpdateExecution(exec.ExecutionId, status: "PR Updated", stage: "pr_updated", remoteCommitSha: pushDetails.RemoteCommitSha,
            appendLog: $"Conflict resolution pushed ({pushDetails.RemoteCommitSha}).", finished: true);
        _store.SetTaskLifecycle(exec.TaskId, "AI Pull Request", "ai-review-fixed", prUrl: exec.PrUrl, executionId: exec.ExecutionId,
            workerName: conn.Name, commentBody: $"Merge conflict resolved by {conn.Name} and pushed to PR #{exec.PrNumber}: {exec.PrUrl}");
        _store.RecordAuditLog(exec.ExecutionId, "pr_conflict_resolved",
            $"Merge conflict resolved and pushed to PR #{exec.PrNumber} by {conn.Name} ({pushDetails.RemoteCommitSha[..Math.Min(8, pushDetails.RemoteCommitSha.Length)]}).",
            true, issueKey);
    }

    private async Task<(bool Success, string? CommitSha, string? BuildStatus, string? TestStatus, string[]? ChangedFiles)>
        EnsureSyncedWithBaseAndVerifiedBeforePushAsync(
            TaskExecution exec,
            WorkerConfigDto conn,
            StoredWorkerRef worker,
            StoredRepositoryRef repository,
            TaskDetailsDto task,
            string checkoutPath,
            string branch,
            string baseBranch,
            string prepCorrId,
            string? commitSha,
            string? buildStatus,
            string? testStatus,
            string[]? changedFiles,
            CancellationToken ct)
    {
        var (syncOk, syncState, conflictingFiles, _, syncResult) = await _git.SyncWithBaseBeforePushAsync(
            repository, worker, checkoutPath, branch, baseBranch, ct);
        if (!syncOk)
        {
            Fail(exec.ExecutionId, syncResult.Message, $"Pre-push sync with '{baseBranch}' failed: {syncResult.Message}");
            return (false, commitSha, buildStatus, testStatus, changedFiles);
        }

        if (syncState == "up_to_date")
            return (true, commitSha, buildStatus, testStatus, changedFiles);

        _store.UpdateExecution(exec.ExecutionId, appendLog: syncState == "conflicted"
            ? $"Base branch '{baseBranch}' advanced with conflicts ({string.Join(", ", conflictingFiles)}); running automatic conflict resolution before push."
            : $"Merged latest '{baseBranch}' cleanly into '{branch}'; re-verifying build and tests before push.");

        var needsAgent = syncState == "conflicted";
        string? syncInitialCorrection = null;
        if (!needsAgent)
        {
            var verifyAfterMerge = await _git.RunVerificationChecksAsWorkerResult(repository, worker, checkoutPath, ct);
            if (verifyAfterMerge.SshStatus == AgentVerification.EnvironmentBlocked)
            {
                Fail(exec.ExecutionId, verifyAfterMerge.Message, verifyAfterMerge.Message);
                return (false, commitSha, buildStatus, testStatus, changedFiles);
            }
            if (!verifyAfterMerge.Success)
            {
                needsAgent = true;
                syncInitialCorrection = BuildWorkerResultCorrection(
                    $"Post-merge verification with latest '{baseBranch}' failed", verifyAfterMerge);
                _store.UpdateExecution(exec.ExecutionId, appendLog: $"Post-merge verification failed ({verifyAfterMerge.Message}); invoking {exec.Provider} to fix compatibility with latest '{baseBranch}'.");
            }
        }

        var aiSelection = string.IsNullOrWhiteSpace(exec.AiSelectionJson) ? null
            : JsonSerializer.Deserialize<WorkerAiSelection>(exec.AiSelectionJson, FactoryJson.Options);
        var syncRequirements = JsonSerializer.Serialize(new
        {
            issueKey = exec.IssueKey,
            summary = task.Task.Summary,
            description = task.Payload.TryGetProperty("description", out var desc) ? desc : (JsonElement?)null,
            acceptanceCriteria = task.Payload.TryGetProperty("acceptanceCriteria", out var ac) ? ac : (JsonElement?)null,
            conflictResolution = new { branch, baseBranch, prNumber = exec.PrNumber, prUrl = exec.PrUrl, conflictingFiles }
        }, FactoryJson.Options);

        if (needsAgent)
        {
            var agentRes = await _agents.Run(Guid.NewGuid(), exec.Provider, worker, repository, branch, syncRequirements,
                exec.TimeoutSeconds, ct, checkoutPath, exec.IssueKey, prepCorrId, exec.Verification, exec.TaskId,
                onStage: s => _store.UpdateExecution(exec.ExecutionId, status: s, stage: s.ToLowerInvariant(), appendLog: $"Pre-push merge sync stage: {s}."),
                allowMergeConflict: true, aiSelection: aiSelection,
                verifyBuildAndTest: BuildVerifyCallback(repository, worker, branch, allowMergeHead: true),
                initialCorrection: syncInitialCorrection);

            if (agentRes is null)
            {
                Fail(exec.ExecutionId, "Pre-push merge/conflict agent could not start.", "Agent failed to start.");
                return (false, commitSha, buildStatus, testStatus, changedFiles);
            }
            await RecordAgentUsageAsync(exec, agentRes, ct);
            if (agentRes.Status != "Completed")
            {
                if (await TryHandleProviderFailureAsync(exec, conn, agentRes, ct))
                    return (false, commitSha, buildStatus, testStatus, changedFiles);
                Fail(exec.ExecutionId, agentRes.Message, $"Pre-push conflict resolution did not complete ({agentRes.Status}): {agentRes.Message}");
                return (false, commitSha, buildStatus, testStatus, changedFiles);
            }
        }

        var (markersClean, markerErr) = await _git.VerifyNoConflictMarkers(worker, checkoutPath, ct);
        if (!markersClean)
        {
            Fail(exec.ExecutionId, markerErr, $"Conflict markers remain before push: {markerErr}");
            return (false, commitSha, buildStatus, testStatus, changedFiles);
        }

        var mergeCommitMsg = $"Merge {baseBranch} into {branch} before push ({exec.IssueKey})";
        var mergeOutcome = await CommitWithSelfHealAsync(
            exec, conn, worker, repository, checkoutPath, branch, mergeCommitMsg, prepCorrId,
            syncRequirements, aiSelection, allowMergeHead: true, recordCommitEvent: false, ct);
        if (mergeOutcome.HandledByProviderFailover)
            return (false, commitSha, buildStatus, testStatus, changedFiles);
        var mergeCommit = mergeOutcome.Details;
        if (!mergeOutcome.Success || string.IsNullOrWhiteSpace(mergeCommit.CommitSha))
        {
            Fail(exec.ExecutionId, mergeCommit.Result.Message, $"Pre-push merge commit failed: {mergeCommit.Result.Message}");
            return (false, commitSha, buildStatus, testStatus, changedFiles);
        }

        var nextCommitSha = mergeCommit.CommitSha;
        var nextBuild = mergeCommit.BuildStatus ?? buildStatus;
        var nextTest = mergeCommit.TestStatus ?? testStatus;
        var nextFiles = (changedFiles ?? []).Concat(mergeCommit.ChangedFiles ?? []).Distinct(StringComparer.Ordinal).ToArray();
        _store.UpdateExecution(exec.ExecutionId, commitSha: nextCommitSha, buildStatus: nextBuild, testStatus: nextTest,
            appendLog: $"Synced with latest '{baseBranch}' and committed {nextCommitSha} before push.");
        return (true, nextCommitSha, nextBuild, nextTest, nextFiles);
    }

    private const int MaxCommitSelfHealCycles = 3;

    private Func<string, int, CancellationToken, Task<WorkerResult>> BuildVerifyCallback(
        StoredRepositoryRef repository, StoredWorkerRef worker, string branch, bool allowMergeHead = false) =>
        async (path, _, token) =>
        {
            if (allowMergeHead)
            {
                var (clean, markerMsg) = await _git.VerifyNoConflictMarkers(worker, path, token);
                if (!clean)
                    return new WorkerResult(false, "ok", markerMsg, markerMsg, 1, 0, markerMsg);
            }
            var buildTest = await _git.RunVerificationChecksAsWorkerResult(repository, worker, path, token);
            if (!buildTest.Success)
                return buildTest;
            return await _git.VerifyPreCommitAsync(repository, worker, path, branch, token, allowMergeHead);
        };

    private async Task<(bool Success, GitExecutionDetails Details, Guid? AgentRunId, string? AgentMessage, bool HandledByProviderFailover)>
        CommitWithSelfHealAsync(
            TaskExecution exec,
            WorkerConfigDto conn,
            StoredWorkerRef worker,
            StoredRepositoryRef repository,
            string checkoutPath,
            string branch,
            string commitMessage,
            string prepCorrId,
            string requirements,
            WorkerAiSelection? aiSelection,
            bool allowMergeHead,
            bool recordCommitEvent,
            CancellationToken ct)
    {
        Guid? latestRunId = exec.AgentRunId;
        string? latestMsg = null;
        GitExecutionDetails commitDetails = new(checkoutPath, new WorkerResult(false, "not_attempted", "", "", null, 0, "Commit not executed."));

        for (var healAttempt = 0; healAttempt <= MaxCommitSelfHealCycles; healAttempt++)
        {
            commitDetails = await _git.Execute(repository, worker, "commit", branch, commitMessage,
                null, null, null, ct, explicitCheckoutPath: checkoutPath, allowMergeHead: allowMergeHead);
            if (recordCommitEvent)
            {
                _store.RecordWorkerEvent(worker, Guid.NewGuid().ToString("N"), exec.IssueKey, new(
                    conn.Id, conn.Name, null, commitDetails.Path, prepCorrId, commitDetails.Result,
                    Repository: repository.Config.Name, GitOperation: "commit", Branch: branch,
                    RepositoryId: repository.Config.Id, RepositoryUrl: repository.Config.Url, TaskId: exec.TaskId));
            }

            if (commitDetails.Result.Success && !string.IsNullOrWhiteSpace(commitDetails.CommitSha))
                return (true, commitDetails, latestRunId, latestMsg, false);

            if (healAttempt >= MaxCommitSelfHealCycles || !IsRecoverablePostAgentFailure(commitDetails.Result, ct))
                return (false, commitDetails, latestRunId, latestMsg, false);

            _store.UpdateExecution(exec.ExecutionId, status: "Coding", stage: "coding",
                appendLog: $"Commit/verification step failed ({commitDetails.Result.Message}); re-engaging {exec.Provider} agent on checkout (self-heal {healAttempt + 1}/{MaxCommitSelfHealCycles}).");
            _store.SetTaskLifecycle(exec.TaskId, "In Progress", "ai-coding", executionId: exec.ExecutionId, workerName: conn.Name);

            var correction = BuildWorkerResultCorrection("Verification/pre-commit/commit failed", commitDetails.Result);
            var agentRes = await _agents.Run(
                Guid.NewGuid(), exec.Provider, worker, repository, branch, requirements,
                exec.TimeoutSeconds, ct, checkoutPath, exec.IssueKey, prepCorrId, exec.Verification, exec.TaskId,
                onStage: s => _store.UpdateExecution(exec.ExecutionId, status: s, stage: s.ToLowerInvariant(), appendLog: $"Self-heal stage: {s}."),
                allowMergeConflict: allowMergeHead, aiSelection: aiSelection,
                verifyBuildAndTest: BuildVerifyCallback(repository, worker, branch, allowMergeHead),
                initialCorrection: correction, allowDirtyCheckout: true);

            if (agentRes is null)
                return (false, commitDetails, latestRunId, latestMsg, false);

            await RecordAgentUsageAsync(exec, agentRes, ct);
            latestRunId = agentRes.RunId;
            latestMsg = agentRes.Message;
            _store.UpdateExecution(exec.ExecutionId, agentRunId: latestRunId,
                appendLog: $"Self-heal agent finished '{agentRes.Status}': {agentRes.Message}");

            if (ct.IsCancellationRequested)
                return (false, commitDetails, latestRunId, latestMsg, false);

            if (agentRes.Status != "Completed")
            {
                if (await TryHandleProviderFailureAsync(exec, conn, agentRes, ct))
                    return (false, commitDetails, latestRunId, latestMsg, true);
                var failedResult = commitDetails.Result with { Message = agentRes.Message };
                return (false, commitDetails with { Result = failedResult }, latestRunId, latestMsg, false);
            }

            _store.UpdateExecution(exec.ExecutionId, status: "Verifying", stage: "verifying",
                appendLog: "Re-running build/test/pre-commit verification and creating commit.");
            _store.SetTaskLifecycle(exec.TaskId, "In Progress", "ai-testing", executionId: exec.ExecutionId, workerName: conn.Name);
        }

        return (false, commitDetails, latestRunId, latestMsg, false);
    }

    private static bool IsRecoverablePostAgentFailure(WorkerResult result, CancellationToken ct)
    {
        if (ct.IsCancellationRequested || result.ExitCode is null)
            return false;
        if (result.SshStatus is not ("ok" or "connected"))
            return false;
        if (result.SshStatus == AgentVerification.EnvironmentBlocked)
            return false;
        var msg = result.Message ?? string.Empty;
        string[] fatalMarkers =
        [
            "Cannot commit directly to protected branch",
            "detached HEAD",
            "Branch changed unexpectedly",
            "Worker is on '",
            "No changed or untracked files to commit"
        ];
        return !fatalMarkers.Any(m => msg.Contains(m, StringComparison.OrdinalIgnoreCase));
    }

    private static bool IsRecoverableFailure(string? errorMessage)
    {
        if (string.IsNullOrWhiteSpace(errorMessage)) return true;
        string[] nonRecoverable =
        [
            "Baseline mismatch",
            "empty/readme-only",
            "codebase is missing",
            "Empty Repository Baseline",
            "NeedsClarification",
            "EnvironmentBlocked",
            "maximum of",
            "already has PR",
            "already been merged",
            "Cannot commit directly to protected branch",
            "Authenticated Read/Write",
            "approveWithoutChecks is false"
        ];
        return !nonRecoverable.Any(m => errorMessage.Contains(m, StringComparison.OrdinalIgnoreCase));
    }

    private static bool IsWorkerSshOrRuntimeFailure(WorkerResult result) =>
        !result.Success &&
        (result.SshStatus is "unreachable" or "authentication_failed" or "invalid_key" or "fingerprint_mismatch" or "needs_key" ||
         result.ExitCode == 78);

    private async Task<(bool Found, string? PrUrl, int? PrNumber)> TryFindExistingOpenPullRequestAsync(
        StoredRepositoryRef repository, string branch, CancellationToken ct)
    {
        if (repository.Config.CredentialId is not { } credId || _store.GetCredential(credId) is not { } cred)
            return (false, null, null);
        try
        {
            var token = _credentialVault.UnprotectString(credId, cred.ProtectedToken);
            var (found, prUrl, prNumber, _) = await _github.FindOpenPullRequest(
                repository.Config.Url, branch, repository.Config.DefaultBranch, token, ct);
            return (found, prUrl, prNumber);
        }
        catch { return (false, null, null); }
    }

    private static string BuildWorkerResultCorrection(string context, WorkerResult result) =>
        $"{context}: {result.Message}\n" +
        $"Stdout excerpt:\n{RepositoryGitService.ExtractFailureExcerpt(result.Stdout, null, string.Empty, 4500)}\n" +
        $"Stderr excerpt:\n{RepositoryGitService.ExtractFailureExcerpt(result.Stderr, null, string.Empty, 2500)}";

    private void SaveCodingChangeSummary(TaskExecution exec, Guid repositoryId, int? prNumber, string? prUrl,
        string remoteCommitSha, string commitSha, string[]? changedFiles, string? agentMessage, string fallbackSummary)
    {
        var summaryJson = ExtractChangeSummaryJson(agentMessage);
        var source = summaryJson is not null ? "ai_parsed" : "git_fallback";
        summaryJson ??= JsonSerializer.Serialize(new
        {
            jiraIssueKey = exec.IssueKey,
            summary = fallbackSummary,
            changedFiles = changedFiles ?? [],
            commitSha,
            prNumber,
            prUrl
        }, FactoryJson.Options);
        _store.SaveChangeSummary(exec.ExecutionId, exec.TaskId, exec.IssueKey, repositoryId,
            exec.ExecutionType, prNumber, prUrl, remoteCommitSha, commitSha, summaryJson, source);
    }

    private async Task<(object? DesignContract, string? VisualGuidance, object[] EngineeringLessons, StagedWorkerDesignContext? Staged)>
        LoadEnrichedContextWithStagingAsync(
            TaskExecution exec,
            StoredWorkerRef worker,
            string? actualScreenshotDir,
            bool isReviewMode,
            Guid repositoryId,
            CancellationToken ct)
    {
        object? designContract = null;
        string? visualGuidance = null;
        StagedWorkerDesignContext? staged = null;

        if (_visualTargetResolver is not null)
        {
            ResolvedVisualTarget? target = await _visualTargetResolver.ResolveForTaskAsync(exec.TaskId, exec.IssueKey, null, ct);
            if (target is not null)
            {
                if (!string.IsNullOrWhiteSpace(target.ResolutionError))
                {
                    throw new DesignArtifactValidationException(
                        target.ErrorCode ?? DesignArtifactErrorCodes.ManifestInvalid,
                        target.ResolutionError);
                }

                var needsMultimodal = target.RequireMultimodalInspection || (target.BoundAssets?.Any(a => a.IsRasterImage) == true);
                if (needsMultimodal && exec.WorkerId is { } wid)
                {
                    await using var db = await _dbFactory.CreateDbContextAsync(ct);
                    var pool = await db.WorkerPool.AsNoTracking().FirstOrDefaultAsync(p => p.WorkerId == wid, ct);
                    var managed = await db.Workers.AsNoTracking().FirstOrDefaultAsync(w => w.Id == wid && !w.IsDeleted, ct);
                    if (pool is not null)
                    {
                        var aiState = _store.GetWorkerAi(wid);
                        var (mmOk, mmReason) = SmartScheduler.AssessMultimodalCapability(pool, managed, aiState);
                        if (!mmOk)
                            throw new DesignArtifactValidationException(DesignArtifactErrorCodes.MultimodalRequired, mmReason);
                    }
                }

                if (_designStager is not null)
                {
                    staged = await _designStager.StageAsync(worker, exec.ExecutionId, target, actualScreenshotDir, isReviewMode, ct);
                    if (staged is not null)
                    {
                        _store.UpdateExecution(exec.ExecutionId,
                            appendLog: $"Staged verified design workspace '{staged.RemoteDir}' ({staged.ApprovedImagePaths.Length} approved images, {staged.ActualScreenshotPaths.Length} actual screenshots).");
                    }
                }

                visualGuidance = staged is not null
                    ? $"{target.PromptGuidance}\n\n{staged.MultimodalGuidanceBlock}"
                    : target.PromptGuidance;

                var isHtmlRef = target.Manifest?.ReferenceHtml is not null ||
                                target.ReferencePath.EndsWith(".html", StringComparison.OrdinalIgnoreCase);
                var refHtml = isHtmlRef && target.ReferenceBytes.Length > 0
                    ? System.Text.Encoding.UTF8.GetString(target.ReferenceBytes)
                    : null;
                var specJsonStr = target.SpecBytes.Length > 0
                    ? System.Text.Encoding.UTF8.GetString(target.SpecBytes)
                    : null;
                designContract = new
                {
                    target.DesignArtifactId,
                    target.DesignVersion,
                    target.ArtifactSource,
                    target.ArtifactBundleSha256,
                    target.TargetId,
                    target.RequirementId,
                    target.RequirementVersion,
                    target.PayloadHash,
                    target.SpecSha256,
                    target.ReferenceSha256,
                    target.TolerancePx,
                    target.Checks,
                    target.CoreRegions,
                    boundScreens = target.BoundScreens?.Select(s => new
                    {
                        s.ScreenId,
                        s.Name,
                        s.Route,
                        s.Required,
                        s.Description,
                        interactionSpecs = s.SafeInteractionSpecs,
                        acceptanceCriteria = s.SafeAcceptanceCriteria
                    }),
                    boundAssets = target.BoundAssets?.Select(a => new
                    {
                        a.AssetId,
                        a.Role,
                        a.Viewport,
                        a.Width,
                        a.Height,
                        a.Theme,
                        a.State,
                        a.MediaType,
                        a.Sha256,
                        stagedPath = staged is null ? a.LocalRelativePath : $"{staged.RemoteDir}/{a.LocalRelativePath}",
                        a.ImmutableBlobUrl
                    }),
                    designIntent = TryParseJsonElement(target.DesignIntentJson),
                    componentSpecs = TryParseJsonElement(target.ComponentSpecsJson),
                    designSpec = TryParseJsonElement(specJsonStr),
                    referenceHtml = refHtml is { Length: > 16000 } ? refHtml[..16000] : refHtml
                };
            }
        }

        var lessons = _store.ListEngineeringFeedback(repositoryId, exec.IssueKey, limit: 10)
            .Select(f => (object)new { f.Category, f.Severity, f.Summary, f.GuidanceForNextAttempt, f.RecurrenceCount })
            .ToArray();
        return (designContract, visualGuidance, lessons, staged);
    }

    private static JsonElement? TryParseJsonElement(string? rawJson)
    {
        if (string.IsNullOrWhiteSpace(rawJson)) return null;
        try
        {
            using var doc = JsonDocument.Parse(rawJson);
            return doc.RootElement.Clone();
        }
        catch { return null; }
    }

    private sealed record StructuredReviewParseResult(
        ReviewFindingInput[] NewFindings,
        PriorFindingVerificationInput[] PriorVerifications,
        bool? AcceptanceCoverageVerified);

    private static StructuredReviewParseResult ExtractStructuredReviewFindings(string? reviewText)
    {
        if (string.IsNullOrWhiteSpace(reviewText))
            return new([], [], null);

        var m = Regex.Match(reviewText, @"<REVIEW_FINDINGS_JSON>\s*([\s\S]*?)\s*</REVIEW_FINDINGS_JSON>", RegexOptions.IgnoreCase);
        if (m.Success)
        {
            try
            {
                using var doc = JsonDocument.Parse(m.Groups[1].Value);
                var root = doc.RootElement;

                var newFindings = new List<ReviewFindingInput>();
                if (root.TryGetProperty("newFindings", out var nfArr) && nfArr.ValueKind == JsonValueKind.Array)
                {
                    foreach (var item in nfArr.EnumerateArray())
                    {
                        var code = item.TryGetProperty("findingCode", out var cEl) ? cEl.GetString() : null;
                        var ac = item.TryGetProperty("acceptanceCriterion", out var acEl) ? acEl.GetString() ?? "General" : "General";
                        var sev = item.TryGetProperty("severity", out var sEl) ? sEl.GetString() ?? "High" : "High";
                        var mandatory = !item.TryGetProperty("mandatory", out var mEl) || mEl.GetBoolean();
                        var title = item.TryGetProperty("title", out var tEl) ? tEl.GetString() ?? "Review finding" : "Review finding";
                        var summary = item.TryGetProperty("summary", out var smEl) ? smEl.GetString() ?? title : title;
                        var evidence = item.TryGetProperty("evidence", out var eEl) ? eEl.GetString() ?? summary : summary;
                        var files = item.TryGetProperty("affectedFiles", out var fEl) && fEl.ValueKind == JsonValueKind.Array
                            ? fEl.EnumerateArray().Select(x => x.GetString() ?? "").Where(x => x.Length > 0).ToArray()
                            : [];
                        newFindings.Add(new ReviewFindingInput(code, ac, sev, mandatory, title, summary, evidence, files));
                    }
                }

                var priorVerifs = new List<PriorFindingVerificationInput>();
                if (root.TryGetProperty("priorVerifications", out var pvArr) && pvArr.ValueKind == JsonValueKind.Array)
                {
                    foreach (var item in pvArr.EnumerateArray())
                    {
                        var code = item.TryGetProperty("findingCode", out var cEl) ? cEl.GetString() ?? "" : "";
                        var resStatus = item.TryGetProperty("resolutionStatus", out var rEl) ? rEl.GetString() ?? "STILL_FAILING" : "STILL_FAILING";
                        var verifRes = item.TryGetProperty("verificationResult", out var vEl) ? vEl.GetString() ?? "" : "";
                        if (!string.IsNullOrWhiteSpace(code))
                            priorVerifs.Add(new PriorFindingVerificationInput(code, resStatus, verifRes));
                    }
                }

                bool? acOk = root.TryGetProperty("acceptanceCoverageVerified", out var accEl) &&
                             accEl.ValueKind is JsonValueKind.True or JsonValueKind.False
                    ? accEl.GetBoolean()
                    : null;

                return new(newFindings.ToArray(), priorVerifs.ToArray(), acOk);
            }
            catch { }
        }

        // Fallback when AI emitted VERDICT: NEED_FIX without <REVIEW_FINDINGS_JSON>: still persist a structured finding!
        if (reviewText.Contains("VERDICT: NEED_FIX", StringComparison.OrdinalIgnoreCase))
        {
            var snippet = reviewText.Length > 600 ? reviewText[..600] : reviewText;
            return new(
                [new ReviewFindingInput(null, "Code Review Feedback", "High", true, "Reviewer requested fixes", snippet, snippet, [])],
                [],
                false);
        }

        return new([], [], null);
    }

    private static string? ExtractChangeSummaryJson(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var match = Regex.Match(text, @"<CHANGE_SUMMARY_JSON>\s*([\s\S]*?)\s*</CHANGE_SUMMARY_JSON>", RegexOptions.IgnoreCase);
        if (!match.Success) return null;
        try { using var doc = JsonDocument.Parse(match.Groups[1].Value); return doc.RootElement.GetRawText(); }
        catch { return null; }
    }

    private void SkipStale(TaskExecution job, string reason)
    {
        if (job.ExecutionType == "pr_review") _store.UpdatePrReviewStatus(job.ExecutionId, "Cancelled");
        if (job.ExecutionType == "review_fix") _store.UpdateReviewFixStatus(job.ExecutionId, "Cancelled");
        if (job.ExecutionType == "conflict_resolution") _store.UpdateConflictStatus(job.TaskId, "MergeConflictDetected");
        _store.UpdateExecution(job.ExecutionId, status: "Cancelled", stage: "stale", errorMessage: reason, appendLog: reason, finished: true);
    }

    private void FailConflict(TaskExecution exec, string errorMessage, string logLine)
    {
        var humanRequired = exec.AttemptCount >= MaxConflictAttempts;
        Fail(exec.ExecutionId, errorMessage, logLine, exec.TaskId, humanRequired ? "ai-human-required" : "ai-failed", exec.WorkerName);
        _store.UpdateConflictStatus(exec.TaskId, humanRequired ? "NeedsHumanReview" : "MergeConflictDetected", errorMessage: errorMessage);
    }

    private void Fail(string executionId, string errorMessage, string logLine,
        string? taskId = null, string blockedLabel = "ai-failed", string? workerName = null)
    {
        _store.UpdateExecution(executionId, status: "Failed", stage: "failed", errorMessage: errorMessage, appendLog: logLine, finished: true);
        if (taskId is null || workerName is null)
        {
            var existing = _store.GetExecution(executionId);
            taskId ??= existing?.TaskId;
            workerName ??= existing?.WorkerName;
        }
        if (!string.IsNullOrWhiteSpace(taskId))
        {
            _store.SetTaskLifecycle(taskId, "Blocked", blockedLabel, reason: errorMessage, executionId: executionId,
                workerName: workerName, commentBody: $"Execution {executionId} failed: {errorMessage}");
        }
    }

    private void Cancel(string executionId, string logLine)
    {
        _store.UpdateExecution(executionId, status: "Cancelled", stage: "cancelled", errorMessage: "Cancelled by operator.", appendLog: logLine, finished: true);
        if (_store.GetExecution(executionId) is { } existing)
        {
            if (existing.ExecutionType == "pr_review")
                _store.SetTaskLifecycle(existing.TaskId, "AI Pull Request", "ai-review-fixed", executionId: executionId);
            else
                _store.SetTaskLifecycle(existing.TaskId, "Blocked", "ai-failed", reason: "Cancelled by operator.",
                    executionId: executionId, workerName: existing.WorkerName,
                    commentBody: $"Execution {executionId} cancelled by operator.");
        }
    }

    private async Task<bool> TryHandleProviderFailureAsync(TaskExecution job, WorkerConfigDto worker, AgentResult result, CancellationToken ct)
    {
        var category = ProviderFailureCategory(result);
        if (category is null) return false;

        await PauseAfterProviderErrorAsync(job, worker, result, category, ct);
        var maxFailovers = Math.Clamp(
            _store.ListWorkerPoolEntries().Count(w => w.SchedulingEnabled),
            MaxTransientRetries,
            10);
        if (category == "Quota" && _store.RequeueAfterProviderQuota(job.ExecutionId, worker.Name, result.Message, maxAttempts: maxFailovers))
        {
            _store.RecordAuditLog(job.ExecutionId, "worker_failover",
                $"Worker {worker.Name} hit quota ({result.Message}); failed over {job.IssueKey} to queue.",
                true, job.IssueKey);
            _logger.LogInformation("Re-queued {IssueKey} ({ExecutionId}) after provider quota on {WorkerName}.",
                job.IssueKey, job.ExecutionId, worker.Name);
            WakeUp();
            return true;
        }
        if (category == "Authentication")
        {
            _store.MarkWorkerAuthFailed(worker.Id, Domain.Workers.AuthState.LoginRequired,
                $"Authentication required ({job.Provider}): {result.Message}");
            if (_store.RequeueAfterWorkerFailure(job.ExecutionId, worker.Name, category, result.Message, maxFailovers))
            {
                _store.RecordAuditLog(job.ExecutionId, "worker_failover",
                    $"Worker {worker.Name} failed authentication; excluded worker and failed over {job.IssueKey} to another eligible worker.",
                    true, job.IssueKey);
                WakeUp();
                return true;
            }
        }
        if (category == "Worker runtime" &&
            _store.RequeueAfterWorkerFailure(job.ExecutionId, worker.Name, category, result.Message, maxFailovers))
        {
            _store.RecordAuditLog(job.ExecutionId, "worker_failover",
                $"Worker {worker.Name} hit runtime error ({result.Message}); failed over {job.IssueKey}.",
                true, job.IssueKey);
            WakeUp();
            return true;
        }
        return false;
    }

    private async Task PauseAfterProviderErrorAsync(TaskExecution job, WorkerConfigDto worker, AgentResult result, string category, CancellationToken ct)
    {
        var baseReason = $"{category} ({job.Provider}): {result.Message}";
        var reason = baseReason;
        var now = DateTimeOffset.UtcNow;
        DateTimeOffset? cooldownUntil = null;
        if (category == "Quota")
        {
            var agentError = AgentRunnerService.ReadAgentError(result.Stdout);
            var workerObs = _store.GetWorkerAi(worker.Id).Observation;
            cooldownUntil = now.Add(ParseQuotaCooldownDuration($"{result.Message}\n{result.Stderr}\n{agentError}", workerObs, now));
            reason = $"[CooldownUntil={cooldownUntil.Value:O}] {baseReason}";
        }

        _store.MarkJobProviderFailure(job.ExecutionId, category);
        _store.PauseWorker(worker.Id, reason);
        _store.UpdateExecution(job.ExecutionId, appendLog: $"Worker {worker.Name} paused: {reason}");

        if (category == "Quota" && job.AiAccountId is { } accountId)
        {
            try
            {
                await using var db = await _dbFactory.CreateDbContextAsync(ct);
                var acct = await db.AiAccounts.FirstOrDefaultAsync(a => a.Id == accountId, ct);
                if (acct is not null)
                {
                    var nowMs = now.ToUnixTimeMilliseconds();
                    acct.CooldownUntilUtc = (cooldownUntil ?? now.AddMinutes(15)).ToUnixTimeMilliseconds();
                    acct.CooldownReason = reason;
                    acct.UpdatedAtUtc = nowMs;
                    await db.SaveChangesAsync(ct);
                }
            }
            catch { }
        }
    }

    private static TimeSpan ParseQuotaCooldownDuration(
        string? details,
        WorkerAiObservation? observation = null,
        DateTimeOffset? nowOverride = null)
    {
        var now = nowOverride ?? DateTimeOffset.UtcNow;
        if (!string.IsNullOrWhiteSpace(details))
        {
            var m = System.Text.RegularExpressions.Regex.Match(
                details,
                @"resets\s+in\s+(?:(?<d>\d+)\s*d)?\s*(?:(?<h>\d+)\s*h)?\s*(?:(?<m>\d+)\s*m)?\s*(?:(?<s>\d+)\s*s)?",
                System.Text.RegularExpressions.RegexOptions.IgnoreCase);
            if (m.Success)
            {
                var d = m.Groups["d"].Success ? int.Parse(m.Groups["d"].Value) : 0;
                var h = m.Groups["h"].Success ? int.Parse(m.Groups["h"].Value) : 0;
                var min = m.Groups["m"].Success ? int.Parse(m.Groups["m"].Value) : 0;
                var sec = m.Groups["s"].Success ? int.Parse(m.Groups["s"].Value) : 0;
                var parsed = new TimeSpan(d, h, min, sec);
                if (parsed > TimeSpan.Zero)
                    return parsed < TimeSpan.FromMinutes(2) ? TimeSpan.FromMinutes(2)
                         : parsed > TimeSpan.FromDays(7) ? TimeSpan.FromDays(7)
                         : parsed;
            }
        }
        var obsQuota = SmartScheduler.AssessObservationQuota(observation, now.ToUnixTimeMilliseconds());
        if (obsQuota.IsExhausted && obsQuota.ExhaustedResetsAt is { } resetAt && resetAt > now)
        {
            var untilReset = resetAt - now;
            return untilReset < TimeSpan.FromMinutes(2) ? TimeSpan.FromMinutes(2)
                 : untilReset > TimeSpan.FromDays(7) ? TimeSpan.FromDays(7)
                 : untilReset;
        }
        return TimeSpan.FromMinutes(15);
    }

    private static string? ProviderFailureCategory(AgentResult result)
    {
        var agentError = AgentRunnerService.ReadAgentError(result.Stdout);
        var details = $"{result.Message}\n{result.Stderr}\n{agentError}";
        bool Mentions(params string[] terms) => terms.Any(term => details.Contains(term, StringComparison.OrdinalIgnoreCase));
        if (result.Code == AgentVerification.EnvironmentBlocked) return null;
        if (AgentRunnerService.IsProviderQuotaFailure(details))
            return "Quota";
        if (Mentions("unauthorized", "authentication", "login required", "login is required", "token expired",
            "sign in to", "login could not be verified", "provider credentials are missing",
            "http 401", "status 401", "status code 401", "\"code\":401", "\"code\": 401")) return "Authentication";
        if (result.Code == "ProviderUnavailable") return "Provider policy";
        return result.ExitCode == 78 ? "Worker runtime" : null;
    }
}
