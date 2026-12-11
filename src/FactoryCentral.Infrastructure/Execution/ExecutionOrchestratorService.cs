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
    private readonly ILogger<ExecutionOrchestratorService> _logger;
    private readonly SemaphoreSlim _wakeSignal = new(0, int.MaxValue);
    private readonly ConcurrentDictionary<string, Task> _runningTasks = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<Guid, DateTimeOffset> _aiProbeRequestedAt = new();
    private readonly ConcurrentDictionary<Guid, Task> _runningAiProbes = new();
    private readonly string? _jiraSyncWebhookUrl;
    private readonly HttpClient _syncHttp = new() { Timeout = TimeSpan.FromSeconds(5) };
    private int _jiraSyncQueued;

    public int MaxConcurrency { get; }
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
        ILogger<ExecutionOrchestratorService> logger)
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
        _logger = logger;
        _jiraSyncWebhookUrl = configuration["Factory:JiraSyncWebhookUrl"] ?? configuration["Runner:JiraSyncWebhookUrl"];
        MaxConcurrency = Math.Clamp(configuration.GetValue("Factory:MaxConcurrentExecutions",
            configuration.GetValue("Runner:MaxConcurrentExecutions", 4)), 1, 32);
        MaxReviewFixCycles = Math.Clamp(configuration.GetValue("Factory:MaxReviewFixCycles",
            configuration.GetValue("Runner:MaxReviewFixCycles", 3)), 1, 10);
        MaxConflictAttempts = Math.Clamp(configuration.GetValue("Factory:MaxConflictAttempts",
            configuration.GetValue("Runner:MaxConflictAttempts", 2)), 1, 5);
        MaxTransientRetries = Math.Clamp(configuration.GetValue("Factory:MaxTransientRetries",
            configuration.GetValue("Runner:MaxTransientRetries", 3)), 1, 5);
        _store.LifecycleChanged += _ => RequestJiraSync();
        _store.QueueChanged += () => _ = _realtime.BroadcastAsync("executions.updated", new { timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() });
    }

    public void WakeUp()
    {
        try { _wakeSignal.Release(); }
        catch (SemaphoreFullException) { }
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
        if (job.WorkerId is not { } id || _store.GetWorker(id) is not { } worker || _pool.IsWorkerBusy(id)) return false;
        var idle = await _ssh.Run(worker, "set -eu; ps -eo comm= | awk '$1 ~ /^(agy|codex|bwrap|git|timeout|node|dotnet|python3)$/ { if ($1 != \"dotnet\" && $1 != \"node\") busy=1 } END { exit busy }'", "/", 8, ct);
        if (!idle.Success) return false;
        if (job.CheckoutPath is { } path)
        {
            var check = await _ssh.Run(worker, "git -c core.fsmonitor=false status --porcelain", path, 10, ct);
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
        var recovered = _store.RecoverInterruptedExecutions();
        if (recovered > 0)
            _logger.LogWarning("Recovered {Count} interrupted execution(s) into Recovery Required state.", recovered);

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await RecoverExpiredCooldownsAsync(stoppingToken);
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
        }
        catch { }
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

            if (_aiProbeRequestedAt.TryGetValue(conn.Id, out var lastAttempt) &&
                now - lastAttempt < TimeSpan.FromMinutes(2))
                continue;

            var state = _store.GetWorkerAi(conn.Id);
            var obs = state.Observation;
            var needsRefresh = obs is null || obs.Models.Length == 0 ||
                (obs.Provider == "agy" && obs.Quota is null && obs.Authentication == "Unknown") ||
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

    private async Task DispatchAvailableAsync(CancellationToken stoppingToken)
    {
        if (_runningTasks.Count >= MaxConcurrency) return;
        if (_store.GetDispatchPaused()) return;

        _store.RefreshQueuedDependencies();
        var queued = _store.ListQueuedJobsOrdered();
        if (queued.Count == 0) return;

        foreach (var job in queued)
        {
            if (stoppingToken.IsCancellationRequested) break;
            if (_runningTasks.Count >= MaxConcurrency) break;

            var decision = await _scheduler.EvaluateJobAsync(job, probeLiveSsh: true, stoppingToken);
            if (decision is null) continue;

            if (decision.SelectedWorker is null || decision.SelectedAi is null)
            {
                _store.UpdateExecutionBlockedReason(job.ExecutionId, decision.BlockedReason);
                continue;
            }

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
                _ = taskHandle.ContinueWith(_ =>
                {
                    _runningTasks.TryRemove(claimed.ExecutionId, out Task? _);
                    WakeUp();
                }, TaskScheduler.Default);
            }
            catch
            {
                _pool.Release(leaseId);
                throw;
            }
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
            RequestWorkerAiRefresh(worker.Public.Connection.Id);
        }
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
            _store.UpdateExecution(exec.ExecutionId, status: "Coding", stage: "coding",
                appendLog: $"Starting {exec.Provider} agent on {conn.Name}.");

            var requirements = JsonSerializer.Serialize(new
            {
                issueKey,
                summary = task.Task.Summary,
                description = task.Payload.TryGetProperty("description", out var desc) ? desc : (JsonElement?)null,
                acceptanceCriteria = task.Payload.TryGetProperty("acceptanceCriteria", out var ac) ? ac : (JsonElement?)null
            }, FactoryJson.Options);

            var agentRes = await _agents.Run(
                Guid.NewGuid(), exec.Provider, worker, repository, branch, requirements,
                exec.TimeoutSeconds, ct, checkoutPath, issueKey, prepCorrId, exec.Verification, exec.TaskId,
                onStage: s => _store.UpdateExecution(exec.ExecutionId, status: s, stage: s.ToLowerInvariant(), appendLog: $"Entered stage: {s}."),
                aiSelection: aiSelection);

            if (agentRes is null) { Fail(exec.ExecutionId, "Agent run could not start.", "Agent failed to start."); return; }
            await RecordAgentUsageAsync(exec, agentRes, ct);

            agentRunId = agentRes.RunId;
            agentFinalMessage = agentRes.Message;
            _store.UpdateExecution(exec.ExecutionId, agentRunId: agentRunId,
                appendLog: $"Agent finished with status '{agentRes.Status}': {agentRes.Message}");

            if (ct.IsCancellationRequested) { Cancel(exec.ExecutionId, "Execution cancelled during agent coding."); return; }
            if (agentRes.Status != "Completed")
            {
                if (ProviderFailureCategory(agentRes) is { } category)
                    await PauseAfterProviderErrorAsync(exec, conn, agentRes, category, ct);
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

            var commitMessage = $"{issueKey}: {task.Task.Summary}";
            var commitDetails = await _git.Execute(repository, worker, "commit", branch, commitMessage,
                null, null, null, ct, explicitCheckoutPath: checkoutPath);
            _store.RecordWorkerEvent(worker, Guid.NewGuid().ToString("N"), issueKey, new(
                conn.Id, conn.Name, null, commitDetails.Path, prepCorrId, commitDetails.Result,
                Repository: repository.Config.Name, GitOperation: "commit", Branch: branch,
                RepositoryId: repository.Config.Id, RepositoryUrl: repository.Config.Url, TaskId: exec.TaskId));

            buildStatus = commitDetails.BuildStatus ?? buildStatus;
            testStatus = commitDetails.TestStatus ?? testStatus;
            if (!commitDetails.Result.Success || string.IsNullOrWhiteSpace(commitDetails.CommitSha))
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

        _store.UpdateExecution(exec.ExecutionId, status: "Coding", stage: "reviewing", checkoutPath: checkoutPath,
            preparationCorrelationId: prepCorrId, appendLog: $"Running {exec.Provider} AI review on {conn.Name}.");

        var requirements = JsonSerializer.Serialize(new
        {
            issueKey, summary = task.Task.Summary,
            description = task.Payload.TryGetProperty("description", out var desc) ? desc : (JsonElement?)null,
            acceptanceCriteria = task.Payload.TryGetProperty("acceptanceCriteria", out var ac) ? ac : (JsonElement?)null,
            pullRequest = new { prNumber = exec.PrNumber, prUrl = exec.PrUrl, branch, baseBranch, diff = diffText }
        }, FactoryJson.Options);

        var aiSelection = string.IsNullOrWhiteSpace(exec.AiSelectionJson) ? null
            : JsonSerializer.Deserialize<WorkerAiSelection>(exec.AiSelectionJson, FactoryJson.Options);
        var agentRes = await _agents.Run(Guid.NewGuid(), exec.Provider, worker, repository, branch, requirements,
            exec.TimeoutSeconds, ct, checkoutPath, issueKey, prepCorrId, null, exec.TaskId, readOnlyReview: true, aiSelection: aiSelection);

        if (agentRes is null) { Fail(exec.ExecutionId, "Review agent run could not start.", "Agent failed to start."); _store.UpdatePrReviewStatus(exec.ExecutionId, "Failed"); return; }
        await RecordAgentUsageAsync(exec, agentRes, ct);
        _store.UpdateExecution(exec.ExecutionId, agentRunId: agentRes.RunId);
        if (ct.IsCancellationRequested) { Cancel(exec.ExecutionId, "PR review cancelled."); _store.UpdatePrReviewStatus(exec.ExecutionId, "Failed"); return; }
        if (agentRes.Status != "Completed")
        {
            if (ProviderFailureCategory(agentRes) is { } cat) await PauseAfterProviderErrorAsync(exec, conn, agentRes, cat, ct);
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
        var (checksPassed, buildStatus, testStatus, checkMsg) = await _git.RunVerificationChecks(repository, worker, checkoutPath, ct);
        _store.UpdateExecution(exec.ExecutionId, buildStatus: buildStatus, testStatus: testStatus,
            appendLog: $"Review verification: {checkMsg} (build: {buildStatus}, test: {testStatus}, conflict: {hasConflict}).");

        var verdict = (aiApproved && checksPassed && !hasConflict) ? "ready-for-merge" : "need-fix";
        if (await CurrentPullRequestAsync(exec, ct) is { } staleReason) { SkipStale(exec, staleReason); return; }
        if (aiApproved && !checksPassed) reviewText += $"\n\n[Factory Gate] Build/Test verification failed ({checkMsg}); overriding verdict to need-fix.";
        if (aiApproved && hasConflict) reviewText += "\n\n[Factory Gate] PR has unresolved merge conflicts; overriding verdict to need-fix.";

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
            Fail(exec.ExecutionId, prepResult.Message, $"Review-fix prepare failed: {prepResult.Message}");
            _store.UpdateReviewFixStatus(exec.ExecutionId, "Failed");
            return;
        }

        _store.UpdateExecution(exec.ExecutionId, status: "Coding", stage: "fixing_review", checkoutPath: checkoutPath,
            preparationCorrelationId: prepCorrId, appendLog: $"Running {exec.Provider} agent on {conn.Name} to address review feedback.");

        var requirements = JsonSerializer.Serialize(new
        {
            issueKey, summary = task.Task.Summary,
            description = task.Payload.TryGetProperty("description", out var desc) ? desc : (JsonElement?)null,
            acceptanceCriteria = task.Payload.TryGetProperty("acceptanceCriteria", out var ac) ? ac : (JsonElement?)null,
            reviewFeedback = review?.ReviewComment ?? "Address the review issues marked need-fix on this PR."
        }, FactoryJson.Options);

        var aiSelection = string.IsNullOrWhiteSpace(exec.AiSelectionJson) ? null
            : JsonSerializer.Deserialize<WorkerAiSelection>(exec.AiSelectionJson, FactoryJson.Options);
        var agentRes = await _agents.Run(Guid.NewGuid(), exec.Provider, worker, repository, branch, requirements,
            exec.TimeoutSeconds, ct, checkoutPath, issueKey, prepCorrId, exec.Verification, exec.TaskId,
            onStage: s => _store.UpdateExecution(exec.ExecutionId, status: s, stage: s.ToLowerInvariant(), appendLog: $"Entered stage: {s}."),
            aiSelection: aiSelection);

        if (agentRes is null) { Fail(exec.ExecutionId, "Fix agent run could not start.", "Agent failed to start."); _store.UpdateReviewFixStatus(exec.ExecutionId, "Failed"); return; }
        await RecordAgentUsageAsync(exec, agentRes, ct);
        _store.UpdateExecution(exec.ExecutionId, agentRunId: agentRes.RunId, appendLog: $"Agent finished '{agentRes.Status}': {agentRes.Message}");
        if (ct.IsCancellationRequested) { Cancel(exec.ExecutionId, "Review fix cancelled."); _store.UpdateReviewFixStatus(exec.ExecutionId, "Cancelled"); return; }
        if (agentRes.Status != "Completed")
        {
            if (ProviderFailureCategory(agentRes) is { } cat) await PauseAfterProviderErrorAsync(exec, conn, agentRes, cat, ct);
            Fail(exec.ExecutionId, agentRes.Message, $"Agent did not complete ({agentRes.Status}): {agentRes.Message}",
                exec.TaskId, agentRes.Status == "NeedsClarification" ? "ai-need-clarification" : "ai-failed", conn.Name);
            _store.UpdateReviewFixStatus(exec.ExecutionId, "Failed");
            return;
        }

        _store.UpdateExecution(exec.ExecutionId, status: "Verifying", stage: "verifying", appendLog: "Running build/test verification and committing review fixes.");
        _store.SetTaskLifecycle(exec.TaskId, "In Progress", "ai-testing", executionId: exec.ExecutionId, workerName: conn.Name);

        var commitDetails = await _git.Execute(repository, worker, "commit", branch, $"{issueKey}: address AI review feedback",
            null, null, null, ct, explicitCheckoutPath: checkoutPath);
        if (!commitDetails.Result.Success || string.IsNullOrWhiteSpace(commitDetails.CommitSha))
        {
            Fail(exec.ExecutionId, commitDetails.Result.Message, $"Commit failed: {commitDetails.Result.Message}");
            _store.UpdateReviewFixStatus(exec.ExecutionId, "Failed");
            return;
        }

        _store.UpdateExecution(exec.ExecutionId, status: "Delivering", stage: "delivering", commitSha: commitDetails.CommitSha,
            buildStatus: commitDetails.BuildStatus, testStatus: commitDetails.TestStatus);
        var pushDetails = await _git.Execute(repository, worker, "push", branch, null, null, null, null, ct, explicitCheckoutPath: checkoutPath);
        if (!pushDetails.Result.Success || string.IsNullOrWhiteSpace(pushDetails.RemoteCommitSha))
        {
            Fail(exec.ExecutionId, pushDetails.Result.Message, $"Push failed: {pushDetails.Result.Message}");
            _store.UpdateReviewFixStatus(exec.ExecutionId, "Failed");
            return;
        }

        _store.UpdateDeliveryCommits(exec.TaskId, commitDetails.CommitSha, pushDetails.RemoteCommitSha);
        SaveCodingChangeSummary(exec, repository.Config.Id, exec.PrNumber, exec.PrUrl, pushDetails.RemoteCommitSha,
            commitDetails.CommitSha, commitDetails.ChangedFiles, agentRes.Message, $"Review fixes for {task.Task.Summary}");
        _store.UpdateReviewFixStatus(exec.ExecutionId, "PR Updated");
        _store.UpdateExecution(exec.ExecutionId, status: "PR Updated", stage: "pr_updated", remoteCommitSha: pushDetails.RemoteCommitSha,
            appendLog: $"Review fixes pushed ({pushDetails.RemoteCommitSha}).", finished: true);
        _store.SetTaskLifecycle(exec.TaskId, "AI Pull Request", "ai-review-fixed", prUrl: exec.PrUrl, executionId: exec.ExecutionId,
            workerName: conn.Name, commentBody: $"AI review fixes pushed by {conn.Name} to PR #{exec.PrNumber}: {exec.PrUrl}");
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
        if (mergeState == "conflicted")
        {
            var requirements = JsonSerializer.Serialize(new
            {
                issueKey, summary = task.Task.Summary,
                description = task.Payload.TryGetProperty("description", out var desc) ? desc : (JsonElement?)null,
                acceptanceCriteria = task.Payload.TryGetProperty("acceptanceCriteria", out var ac) ? ac : (JsonElement?)null,
                conflictResolution = new { branch, baseBranch, prNumber = exec.PrNumber, prUrl = exec.PrUrl, conflictingFiles }
            }, FactoryJson.Options);

            var aiSelection = string.IsNullOrWhiteSpace(exec.AiSelectionJson) ? null
                : JsonSerializer.Deserialize<WorkerAiSelection>(exec.AiSelectionJson, FactoryJson.Options);
            var agentRes = await _agents.Run(Guid.NewGuid(), exec.Provider, worker, repository, branch, requirements,
                exec.TimeoutSeconds, ct, checkoutPath, issueKey, prepCorrId, exec.Verification, exec.TaskId,
                onStage: s => _store.UpdateExecution(exec.ExecutionId, status: s, stage: s.ToLowerInvariant()),
                allowMergeConflict: true, aiSelection: aiSelection);

            if (agentRes is null) { FailConflict(exec, "Agent run could not start.", "Agent failed to start."); return; }
            await RecordAgentUsageAsync(exec, agentRes, ct);
            conflictAgentMsg = agentRes.Message;
            if (agentRes.Status != "Completed")
            {
                if (ProviderFailureCategory(agentRes) is { } cat) await PauseAfterProviderErrorAsync(exec, conn, agentRes, cat, ct);
                FailConflict(exec, agentRes.Message, $"Agent did not complete ({agentRes.Status}): {agentRes.Message}");
                return;
            }
        }

        var (markersClean, markerMsg) = await _git.VerifyNoConflictMarkers(worker, checkoutPath, ct);
        if (!markersClean) { FailConflict(exec, markerMsg, $"Conflict verification failed: {markerMsg}"); return; }

        var commitMsg = $"Merge {baseBranch} into {branch} to resolve conflicts ({issueKey})";
        var commitDetails = await _git.Execute(repository, worker, "commit", branch, commitMsg,
            null, null, null, ct, explicitCheckoutPath: checkoutPath, allowMergeHead: true);
        if (!commitDetails.Result.Success || string.IsNullOrWhiteSpace(commitDetails.CommitSha))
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
    }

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

    private async Task PauseAfterProviderErrorAsync(TaskExecution job, WorkerConfigDto worker, AgentResult result, string category, CancellationToken ct)
    {
        var reason = $"{category} ({job.Provider}): {result.Message}";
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
                    var nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                    acct.CooldownUntilUtc = nowMs + 15 * 60_000L;
                    acct.CooldownReason = reason;
                    acct.UpdatedAtUtc = nowMs;
                    await db.SaveChangesAsync(ct);
                }
            }
            catch { }
        }
    }

    private static string? ProviderFailureCategory(AgentResult result)
    {
        var details = $"{result.Message}\n{result.Stderr}";
        bool Mentions(params string[] terms) => terms.Any(term => details.Contains(term, StringComparison.OrdinalIgnoreCase));
        if (Mentions("quota", "rate limit", "rate_limit", "billing", "429")) return "Quota";
        if (Mentions("unauthorized", "authentication", "login required", "login is required", "token expired",
            "sign in to", "login could not be verified", "provider credentials are missing", "401")) return "Authentication";
        if (result.Code == "ProviderUnavailable") return "Provider policy";
        return result.ExitCode == 78 ? "Worker runtime" : null;
    }
}
