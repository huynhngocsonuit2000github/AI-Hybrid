using FactoryCentral.Application.Contracts;
using FactoryCentral.Domain.Execution;
using FactoryCentral.Infrastructure.ControlCenter;
using FactoryCentral.Infrastructure.GitHub;
using FactoryCentral.Infrastructure.Knowledge;
using FactoryCentral.Infrastructure.Persistence;
using FactoryCentral.Infrastructure.Security;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace FactoryCentral.Infrastructure.Execution;

public sealed record PrAutomationRunResult(
    int OpenDeliveriesChecked,
    int ReviewsQueued,
    int ReviewFixesQueued,
    int ConflictsQueued,
    int PullRequestsMerged,
    int ClosedOrAlreadyMerged,
    string[] Messages);

public sealed class PrLifecycleAutomationService : BackgroundService
{
    private readonly IDbContextFactory<FactoryCentralDbContext> _dbFactory;
    private readonly ControlCenterStore _store;
    private readonly GitHubClientService _github;
    private readonly FactoryVaultRegistry _vaults;
    private readonly ExecutionOrchestratorService? _orchestrator;
    private readonly KnowledgeFeedbackService? _knowledgeFeedback;
    private readonly VisualTargetResolver? _visualTargets;
    private readonly VisualQaService? _visualQa;
    private readonly QualityGateEvaluatorService? _qualityGates;
    private readonly IConfiguration _config;
    private readonly ILogger<PrLifecycleAutomationService> _logger;
    private readonly SemaphoreSlim _runLock = new(1, 1);
    private readonly SemaphoreSlim _signal = new(0, int.MaxValue);

    public PrLifecycleAutomationService(
        IDbContextFactory<FactoryCentralDbContext> dbFactory,
        ControlCenterStore store,
        GitHubClientService github,
        FactoryVaultRegistry vaults,
        ExecutionOrchestratorService? orchestrator,
        IConfiguration config,
        ILogger<PrLifecycleAutomationService> logger,
        KnowledgeFeedbackService? knowledgeFeedback = null,
        VisualTargetResolver? visualTargets = null,
        VisualQaService? visualQa = null,
        QualityGateEvaluatorService? qualityGates = null)
    {
        _dbFactory = dbFactory;
        _store = store;
        _github = github;
        _vaults = vaults;
        _orchestrator = orchestrator;
        _knowledgeFeedback = knowledgeFeedback;
        _visualTargets = visualTargets;
        _visualQa = visualQa;
        _qualityGates = qualityGates;
        _config = config;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!_config.GetValue("Factory:PrAutomation:Enabled", true))
        {
            _logger.LogInformation("PrLifecycleAutomationService disabled by configuration.");
            return;
        }

        _logger.LogInformation("PrLifecycleAutomationService started.");
        Action<string> onLifecycleChanged = _ =>
        {
            if (_signal.CurrentCount < 4)
                _signal.Release();
        };
        _store.LifecycleChanged += onLifecycleChanged;

        try
        {
            await Task.Delay(TimeSpan.FromSeconds(5), stoppingToken);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            _store.LifecycleChanged -= onLifecycleChanged;
            return;
        }

        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                try
                {
                    var res = await RunOnceAsync(null, stoppingToken);
                    if (res.ReviewsQueued > 0 || res.ReviewFixesQueued > 0 || res.ConflictsQueued > 0 ||
                        res.PullRequestsMerged > 0 || res.ClosedOrAlreadyMerged > 0)
                    {
                        _logger.LogInformation(
                            "PrLifecycleAutomation cycle: open={Open}, reviews={Reviews}, fixes={Fixes}, conflicts={Conflicts}, merged={Merged}, closed={Closed}",
                            res.OpenDeliveriesChecked, res.ReviewsQueued, res.ReviewFixesQueued,
                            res.ConflictsQueued, res.PullRequestsMerged, res.ClosedOrAlreadyMerged);
                    }
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "PrLifecycleAutomationService cycle failed.");
                }

                var intervalSec = Math.Clamp(_config.GetValue("Factory:PrAutomation:IntervalSeconds", 20), 5, 300);
                try
                {
                    await _signal.WaitAsync(TimeSpan.FromSeconds(intervalSec), stoppingToken);
                    while (_signal.CurrentCount > 0)
                        await _signal.WaitAsync(0, stoppingToken);
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    break;
                }
            }
        }
        finally
        {
            _store.LifecycleChanged -= onLifecycleChanged;
        }
    }

    public async Task<PrAutomationRunResult> RunOnceAsync(string? issueKeyFilter = null, CancellationToken ct = default)
    {
        await _runLock.WaitAsync(ct);
        try
        {
            _store.CleanupCompletedDeliveryExecutions();
            var deliveries = _store.PendingMergeDeliveries();
            if (!string.IsNullOrWhiteSpace(issueKeyFilter))
            {
                var key = issueKeyFilter.Trim().ToUpperInvariant();
                deliveries = deliveries.Where(d => string.Equals(d.IssueKey, key, StringComparison.OrdinalIgnoreCase)).ToList();
            }

            if (deliveries.Count == 0)
                return new(0, 0, 0, 0, 0, 0, []);

            var autoMergeEnabled = _config.GetValue("Factory:PrAutomation:AutoMergeEnabled", true);
            var maxFixCycles = Math.Clamp(_config.GetValue("Factory:PrAutomation:MaxReviewFixCycles", 3), 1, 10);
            var maxConflictAttempts = Math.Clamp(_config.GetValue("Factory:PrAutomation:MaxConflictAttempts", 3), 1, 5);

            await using var db = await _dbFactory.CreateDbContextAsync(ct);

            var checkedCount = 0;
            var reviewsQueued = 0;
            var fixesQueued = 0;
            var conflictsQueued = 0;
            var mergedCount = 0;
            var closedOrMergedCount = 0;
            var messages = new List<string>();
            var wakeOrchestrator = false;

            foreach (var delivery in deliveries)
            {
                var repo = ResolveRepository(delivery);
                if (repo is null || !repo.Config.IsExecutionEnabled)
                    continue;

                var token = ResolveRepoToken(repo);
                if (string.IsNullOrWhiteSpace(token))
                    continue;

                checkedCount++;
                var info = await _github.GetPullRequestConflictInfo(repo.Config.Url, delivery.PrNumber, token, ct);
                if (!info.Found)
                {
                    if (!string.IsNullOrWhiteSpace(info.Error))
                        messages.Add($"{delivery.IssueKey} PR #{delivery.PrNumber}: {info.Error}");
                    continue;
                }

                if (info.Merged)
                {
                    var prStatus = await _github.GetPullRequestStatus(repo.Config.Url, delivery.PrNumber, token, ct);
                    var mergeSha = !string.IsNullOrWhiteSpace(prStatus.MergeCommitSha)
                        ? prStatus.MergeCommitSha
                        : (!string.IsNullOrWhiteSpace(delivery.RemoteCommitSha) ? delivery.RemoteCommitSha : delivery.CommitSha);
                    _store.MarkDeliveryMerged(delivery.TaskId, mergeCommitSha: mergeSha);
                    _store.SetTaskLifecycle(delivery.TaskId, "Done", "ai-done", prUrl: delivery.PrUrl,
                        commentBody: $"PR #{delivery.PrNumber} merged on GitHub ({info.PrUrl ?? delivery.PrUrl}).");
                    _store.RecordAuditLog(delivery.TaskId, "pr_merged",
                        $"PR #{delivery.PrNumber} detected as merged on GitHub ({info.PrUrl ?? delivery.PrUrl}).",
                        true, delivery.IssueKey);
                    _store.SyncDependencies([new TaskDependencySyncItem(delivery.IssueKey, "Done", ["ai-done"], IsCodeTask: true, IsAccessible: true)]);
                    if (_knowledgeFeedback is not null)
                    {
                        try
                        {
                            await _knowledgeFeedback.EnqueueMergeEventAsync(
                                delivery.RepositoryId, delivery.IssueKey, delivery.PrNumber,
                                info.PrUrl ?? delivery.PrUrl, mergeSha, "manual_merge", ct: ct);
                        }
                        catch (Exception kex) when (kex is not OperationCanceledException)
                        {
                            _logger.LogWarning(kex, "Failed enqueueing manual-merge knowledge sync for {IssueKey} PR #{Pr}.", delivery.IssueKey, delivery.PrNumber);
                        }
                    }
                    closedOrMergedCount++;
                    wakeOrchestrator = true;
                    messages.Add($"{delivery.IssueKey} PR #{delivery.PrNumber}: already merged on GitHub -> marked Done.");
                    continue;
                }

                if (!info.IsOpen)
                {
                    _store.MarkDeliveryClosedWithoutMerge(delivery.TaskId);
                    _store.RecordAuditLog(delivery.TaskId, "pr_closed",
                        $"PR #{delivery.PrNumber} closed on GitHub without merge.",
                        false, delivery.IssueKey);
                    closedOrMergedCount++;
                    messages.Add($"{delivery.IssueKey} PR #{delivery.PrNumber}: closed without merge.");
                    continue;
                }

                var hasActiveExec = await db.TaskExecutions.AsNoTracking().AnyAsync(e =>
                    e.TaskId == delivery.TaskId &&
                    (e.Status == "Queued" || e.Status == "Preparing" || e.Status == "Coding" ||
                     e.Status == "Verifying" || e.Status == "Delivering" || e.Status == "Recovery Required"), ct);
                if (hasActiveExec)
                    continue;

                var provider = !string.IsNullOrWhiteSpace(repo.Config.PreferredProvider)
                    ? repo.Config.PreferredProvider.Trim().ToLowerInvariant()
                    : "agy";
                var approveWithoutChecks = string.IsNullOrWhiteSpace(repo.Config.BuildCommand) ||
                                           string.IsNullOrWhiteSpace(repo.Config.TestCommand);
                var headSha = !string.IsNullOrWhiteSpace(info.HeadSha) ? info.HeadSha! : delivery.RemoteCommitSha;
                var baseBranch = !string.IsNullOrWhiteSpace(info.BaseRef) ? info.BaseRef! : repo.Config.DefaultBranch;

                // 1. Conflict Detection & Resolution
                if (string.Equals(info.Classification, "conflicted", StringComparison.OrdinalIgnoreCase))
                {
                    var conflict = _store.UpsertDetectedConflict(delivery, baseBranch, headSha, info.BaseSha ?? "", delivery.PrUrl);
                    if (conflict.Status == "MergeConflictDetected")
                    {
                        var (cExec, created, msg) = _store.SubmitConflictResolution(
                            delivery.TaskId, provider, verification: null, timeoutSeconds: 900,
                            approveWithoutChecks: approveWithoutChecks, maxConflictAttempts: maxConflictAttempts);
                        if (created)
                        {
                            conflictsQueued++;
                            wakeOrchestrator = true;
                            _store.RecordAuditLog(cExec?.ExecutionId ?? delivery.TaskId, "pr_conflict_queued",
                                $"PR #{delivery.PrNumber} has merge conflicts; queued conflict resolution.",
                                true, delivery.IssueKey);
                        }
                        if (!string.IsNullOrWhiteSpace(msg))
                            messages.Add($"{delivery.IssueKey}: {msg}");
                    }
                    continue;
                }

                // 2. Stale Evidence Invalidation & Dedicated Visual/Functional QA BEFORE Independent Review
                // Running isolated Docker + Playwright Visual QA before pr_review gives the independent reviewer
                // verified screenshot/console/API evidence for the exact PR head SHA.
                _store.InvalidateStaleEvidence(delivery.TaskId, headSha, info.BaseSha, currentPayloadHash: null,
                    $"PR head/base moved to {headSha[..Math.Min(8, headSha.Length)]}");

                var changeSummary = await db.ExecutionChangeSummaries.AsNoTracking()
                    .Where(s => s.TaskId == delivery.TaskId && s.PrHeadSha == headSha)
                    .OrderByDescending(s => s.CreatedAt)
                    .FirstOrDefaultAsync(ct);
                var changedFiles = ExtractChangedFilesList(changeSummary?.SummaryJson);
                var visualTarget = _visualTargets is null
                    ? null
                    : await _visualTargets.ResolveForTaskAsync(delivery.TaskId, delivery.IssueKey, changedFiles, ct);
                var requiresVisualQa = visualTarget is not null && (visualTarget.VisualQaRequired || changedFiles.Any(VisualTargetResolver.IsUiChangedFile));

                var latestReview = await db.PrReviews.AsNoTracking()
                    .Where(r => r.TaskId == delivery.TaskId && r.HeadSha == headSha)
                    .OrderByDescending(r => r.UpdatedAt)
                    .FirstOrDefaultAsync(ct);

                if (requiresVisualQa && _visualQa is not null && (latestReview is null || latestReview.Status is "Stale" or "Cancelled" or "Reviewed"))
                {
                    var existingVqa = _store.GetLatestVisualQaRun(delivery.TaskId, headSha);
                    var vqaFreshAndValid = existingVqa is not null && !existingVqa.IsStale &&
                                           string.Equals(existingVqa.HeadSha, headSha, StringComparison.OrdinalIgnoreCase) &&
                                           (string.IsNullOrWhiteSpace(info.BaseSha) || string.Equals(existingVqa.BaseSha, info.BaseSha, StringComparison.OrdinalIgnoreCase));

                    if (!vqaFreshAndValid)
                    {
                        _store.SetTaskLifecycle(delivery.TaskId, "In Progress", "ai-visual-qa", prUrl: delivery.PrUrl);
                        var vqaRun = await _visualQa.RunForDeliveryAsync(delivery.TaskId, headSha, info.BaseSha ?? "", ct);
                        if (vqaRun.Status is "Failed" or "Blocked")
                        {
                            var devWorker = _store.GetDeveloperWorkerIdForTask(delivery.TaskId)?.ToString() ?? "";
                            latestReview = _store.RecordVisualQaFailureNeedFix(delivery, baseBranch, headSha, info.BaseSha, vqaRun);
                            _store.RecordEngineeringFeedback(delivery.RepositoryId, null, delivery.IssueKey, delivery.TaskId,
                                Guid.TryParse(devWorker, out var dw) ? dw : null, null, provider,
                                "VisualLayoutMismatch", "Critical",
                                $"Visual QA failed on PR #{delivery.PrNumber} ({vqaRun.PassedCases}/{vqaRun.TotalCases})",
                                vqaRun.Summary ?? vqaRun.FailureReasonsJson ?? "Visual QA failure.", vqaRun.Id, null, headSha);
                        }
                    }
                }

                // 3. Independent AI Code Review for current headSha (now enriched with Visual QA results if applicable)
                if (latestReview is null || latestReview.Status is "Stale" or "Cancelled")
                {
                    var (_, rExec, created, msg) = _store.SubmitPrReview(
                        delivery, baseBranch, headSha, info.BaseSha, delivery.PrUrl, provider, timeoutSeconds: 900);
                    if (created)
                    {
                        reviewsQueued++;
                        wakeOrchestrator = true;
                        _store.UpdateDeliveryPipelineStage(delivery.TaskId, PipelineStages.FunctionalQa);
                        _store.RecordAuditLog(rExec?.ExecutionId ?? delivery.TaskId, "pr_review_queued",
                            $"Queued independent AI review for PR #{delivery.PrNumber} (head {headSha[..Math.Min(8, headSha.Length)]}).",
                            true, delivery.IssueKey);
                    }
                    if (!string.IsNullOrWhiteSpace(msg))
                        messages.Add($"{delivery.IssueKey}: {msg}");
                    continue;
                }

                if (latestReview.Status is "Queued" or "Reviewing")
                    continue;

                // 4. Programmatic Multi-Gate Quality Gate Evaluation
                QualityGateEvaluationResult? gateEval = null;
                if (_qualityGates is not null)
                {
                    gateEval = await _qualityGates.EvaluateTaskAsync(delivery.TaskId, "pre_merge", ct);
                }

                // 5. Autonomous Correction Loop (Review Fix) OR Blocked when retries exhausted
                var shouldFix = (latestReview.Status == "Reviewed" &&
                                 string.Equals(latestReview.Verdict, "need-fix", StringComparison.OrdinalIgnoreCase)) ||
                                (gateEval is not null && !gateEval.MergeEligible && gateEval.PipelineStage == PipelineStages.Fixing);

                if (gateEval?.PipelineStage == PipelineStages.Blocked)
                {
                    var blockMsg = string.Join("; ", gateEval.BlockingReasons.Take(3));
                    _store.UpdateDeliveryPipelineStage(delivery.TaskId, PipelineStages.Blocked, blockedReason: blockMsg);
                    _store.SetTaskLifecycle(delivery.TaskId, "Blocked", "ai-blocked", reason: blockMsg, prUrl: delivery.PrUrl,
                        commentBody: $"PR #{delivery.PrNumber} marked BLOCKED after quality gates failed: {blockMsg}");
                    messages.Add($"{delivery.IssueKey}: BLOCKED ({blockMsg})");
                    continue;
                }

                if (shouldFix)
                {
                    if (latestReview.FixExecutionId is null)
                    {
                        var (_, fExec, created, msg) = _store.SubmitReviewFix(
                            delivery.IssueKey, provider, verification: null, timeoutSeconds: 900,
                            approveWithoutChecks: approveWithoutChecks, maxReviewFixCycles: maxFixCycles);
                        if (created)
                        {
                            fixesQueued++;
                            wakeOrchestrator = true;
                            _store.RecordAuditLog(fExec?.ExecutionId ?? delivery.TaskId, "pr_fix_queued",
                                $"PR #{delivery.PrNumber} gate/review failed; queued autonomous review fix.",
                                true, delivery.IssueKey);
                        }
                        if (!string.IsNullOrWhiteSpace(msg))
                            messages.Add($"{delivery.IssueKey}: {msg}");
                    }
                    continue;
                }

                // 6. Auto-Merge ONLY when programmatic Quality Gates pass + CI checks pass + mergeable
                var reviewExec = string.IsNullOrWhiteSpace(latestReview.ExecutionId) ? null : _store.GetExecution(latestReview.ExecutionId);
                var reviewChecksOk = reviewExec is null ||
                    (!BlocksMerge(reviewExec.BuildStatus) && !BlocksMerge(reviewExec.TestStatus));
                var programmaticGatePassed = gateEval is null
                    ? (latestReview.Status == "Reviewed" && string.Equals(latestReview.Verdict, "ready-for-merge", StringComparison.OrdinalIgnoreCase))
                    : gateEval.MergeEligible;

                if (!programmaticGatePassed && gateEval is not null && gateEval.BlockingReasons.Length > 0)
                {
                    messages.Add($"{delivery.IssueKey} PR #{delivery.PrNumber}: merge blocked by Quality Gates: {string.Join("; ", gateEval.BlockingReasons.Take(3))}");
                    continue;
                }

                if (autoMergeEnabled &&
                    programmaticGatePassed &&
                    reviewChecksOk &&
                    !string.Equals(info.Classification, "pending", StringComparison.OrdinalIgnoreCase) &&
                    !string.Equals(info.MergeableState, "dirty", StringComparison.OrdinalIgnoreCase) &&
                    !string.Equals(info.MergeableState, "blocked", StringComparison.OrdinalIgnoreCase))
                {
                    if (!GitHubClientService.TryParseOwnerRepo(repo.Config.Url, out var owner, out var repoName))
                        continue;

                    var checks = await _github.GetPullRequestChecksAsync(owner, repoName, headSha, token, ct);
                    if (checks.AnyPending || !checks.AllPassed)
                    {
                        messages.Add($"{delivery.IssueKey} PR #{delivery.PrNumber}: waiting on checks ({checks.Summary}).");
                        continue;
                    }

                    var task = _store.GetTask(delivery.TaskId);
                    var title = task is null ? $"{delivery.IssueKey}: PR #{delivery.PrNumber}" : $"{delivery.IssueKey}: {task.Task.Summary}";
                    var (merged, mergeSha, mergeMsg) = await _github.MergePullRequest(
                        repo.Config.Url, delivery.PrNumber, headSha, title, token, ct);

                    if (merged)
                    {
                        _store.MarkDeliveryMerged(delivery.TaskId, mergeCommitSha: mergeSha);
                        var hasActiveDeployment = await db.DeploymentConfigurations.AsNoTracking()
                            .AnyAsync(c => c.ProjectId == delivery.RepositoryId &&
                                           (c.TargetAuthorized || c.AutoDeploy || c.Status == "Running"), ct);

                        if (hasActiveDeployment)
                        {
                            _store.UpdateDeliveryPipelineStage(delivery.TaskId, PipelineStages.ReadyForMerge);
                            _store.SetTaskLifecycle(delivery.TaskId, "In Progress", "ai-awaiting-deploy", prUrl: delivery.PrUrl,
                                commentBody: $"PR #{delivery.PrNumber} merged ({mergeSha}) after all pre-merge Quality Gates passed. Waiting for production deployment & post-deploy verification before DONE.");
                            _store.RecordAuditLog(delivery.TaskId, "pr_merged",
                                $"PR #{delivery.PrNumber} merged after programmatic Quality Gate pass (sha={mergeSha ?? "unknown"}); awaiting live deployment verification.",
                                true, delivery.IssueKey);
                        }
                        else
                        {
                            if (_qualityGates is not null)
                                await _qualityGates.EvaluateTaskAsync(delivery.TaskId, "post_deploy", ct);
                            _store.UpdateDeliveryPipelineStage(delivery.TaskId, PipelineStages.DeployedAndVerified,
                                deployedCommitSha: mergeSha ?? headSha, deployedVerified: true);
                            _store.SetTaskLifecycle(delivery.TaskId, "Done", "ai-done", prUrl: delivery.PrUrl,
                                commentBody: $"PR #{delivery.PrNumber} merged and verified ({mergeSha ?? delivery.PrUrl}).");
                            _store.RecordAuditLog(delivery.TaskId, "pr_merged",
                                $"PR #{delivery.PrNumber} automatically merged and verified (sha={mergeSha ?? "unknown"}).",
                                true, delivery.IssueKey);
                            _store.SyncDependencies([new TaskDependencySyncItem(delivery.IssueKey, "Done", ["ai-done"], IsCodeTask: true, IsAccessible: true)]);
                        }

                        if (_knowledgeFeedback is not null)
                        {
                            try
                            {
                                await _knowledgeFeedback.EnqueueMergeEventAsync(
                                    delivery.RepositoryId, delivery.IssueKey, delivery.PrNumber,
                                    delivery.PrUrl, mergeSha, "auto_merge", ct: ct);
                            }
                            catch (Exception kex) when (kex is not OperationCanceledException)
                            {
                                _logger.LogWarning(kex, "Failed enqueueing auto-merge knowledge sync for {IssueKey} PR #{Pr}.", delivery.IssueKey, delivery.PrNumber);
                            }
                        }
                        mergedCount++;
                        wakeOrchestrator = true;
                        messages.Add($"{delivery.IssueKey} PR #{delivery.PrNumber}: merged ({mergeSha}).");
                    }
                    else
                    {
                        _store.RecordAuditLog(delivery.TaskId, "pr_merge_skipped",
                            $"PR #{delivery.PrNumber} auto-merge skipped: {mergeMsg}",
                            false, delivery.IssueKey);
                        messages.Add($"{delivery.IssueKey} PR #{delivery.PrNumber}: merge skipped ({mergeMsg}).");
                    }
                }
            }

            if (closedOrMergedCount > 0 || mergedCount > 0)
            {
                _store.RefreshQueuedDependencies();
            }

            if (wakeOrchestrator)
                _orchestrator?.WakeUp();

            return new(checkedCount, reviewsQueued, fixesQueued, conflictsQueued, mergedCount, closedOrMergedCount, messages.ToArray());
        }
        finally
        {
            _runLock.Release();
        }
    }

    private StoredRepositoryRef? ResolveRepository(TaskDelivery delivery)
    {
        if (delivery.RepositoryId != Guid.Empty && _store.GetRepository(delivery.RepositoryId) is { } byId)
            return byId;

        var dash = delivery.IssueKey.LastIndexOf('-');
        if (dash > 0)
            return _store.GetRepositoryForProject(delivery.IssueKey[..dash]);

        return null;
    }

    private string? ResolveRepoToken(StoredRepositoryRef repo)
    {
        if (repo.Config.CredentialId is { } cid && _store.GetCredential(cid) is { } cred &&
            !string.IsNullOrWhiteSpace(cred.ProtectedToken))
        {
            try { return _vaults.GitHubCredentials.UnprotectString(cid, cred.ProtectedToken); }
            catch { }
        }
        if (!string.IsNullOrWhiteSpace(repo.ProtectedToken))
        {
            try { return _vaults.RepositoryTokens.UnprotectString(repo.Config.Id, repo.ProtectedToken); }
            catch { }
        }
        return null;
    }

    private static bool BlocksMerge(string? status) =>
        string.Equals(status, "failed", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(status, AgentVerification.EnvironmentBlocked, StringComparison.OrdinalIgnoreCase);

    private static string[] ExtractChangedFilesList(string? summaryJson)
    {
        if (string.IsNullOrWhiteSpace(summaryJson)) return [];
        try
        {
            using var doc = System.Text.Json.JsonDocument.Parse(summaryJson);
            if (doc.RootElement.TryGetProperty("changedFiles", out var arr) && arr.ValueKind == System.Text.Json.JsonValueKind.Array)
                return arr.EnumerateArray().Select(x => x.GetString() ?? "").Where(x => x.Length > 0).ToArray();
        }
        catch (System.Text.Json.JsonException) { }
        return [];
    }
}
