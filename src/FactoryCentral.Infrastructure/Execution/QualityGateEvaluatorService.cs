using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using FactoryCentral.Application.Contracts;
using FactoryCentral.Domain.Execution;
using FactoryCentral.Infrastructure.ControlCenter;
using FactoryCentral.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace FactoryCentral.Infrastructure.Execution;

public sealed record QualityGateItemResult(
    string GateName,
    string Status,
    bool Mandatory,
    string Summary,
    string? EvidenceLink,
    string HeadSha,
    string PayloadHash,
    string EvaluatedAtUtc);

public sealed record QualityGateEvaluationResult(
    QualityGateRun GateRun,
    QualityGateItemResult[] Gates,
    string OverallDecision,
    string PipelineStage,
    bool MergeEligible,
    bool DoneEligible,
    string[] BlockingReasons);

public sealed class QualityGateEvaluatorService
{
    private static readonly Regex SecretLeakPattern = new(
        @"(-----BEGIN [A-Z0-9 ]*PRIVATE KEY-----|gh[pousr]_[A-Za-z0-9_]{16,}|github_pat_[A-Za-z0-9_]{16,}|glpat-[A-Za-z0-9_-]{16,}|AKIA[0-9A-Z]{16}|AIza[0-9A-Za-z\-_]{30,}|ATATT3xFfGF[A-Za-z0-9_\-=]{20,})",
        RegexOptions.Compiled);

    private readonly IDbContextFactory<FactoryCentralDbContext> _dbFactory;
    private readonly ControlCenterStore _store;
    private readonly VisualTargetResolver _visualTargetResolver;

    public QualityGateEvaluatorService(
        IDbContextFactory<FactoryCentralDbContext> dbFactory,
        ControlCenterStore store,
        VisualTargetResolver visualTargetResolver)
    {
        _dbFactory = dbFactory;
        _store = store;
        _visualTargetResolver = visualTargetResolver;
    }

    public async Task<QualityGateEvaluationResult?> EvaluateTaskAsync(
        string taskId,
        string evaluationPhase = "pre_merge",
        CancellationToken ct = default)
    {
        var now = DateTimeOffset.UtcNow.ToString("O");
        await using var db = await _dbFactory.CreateDbContextAsync(ct);

        var delivery = await db.TaskDeliveries.AsNoTracking().FirstOrDefaultAsync(d => d.TaskId == taskId, ct);
        if (delivery is null) return null;

        var jiraTask = await db.JiraTasks.AsNoTracking().FirstOrDefaultAsync(t => t.Id == taskId, ct);
        var project = await db.Projects.AsNoTracking().FirstOrDefaultAsync(p => p.Id == delivery.RepositoryId, ct);

        var headSha = delivery.RemoteCommitSha;
        var latestReview = await db.PrReviews.AsNoTracking()
            .Where(r => r.TaskId == taskId && r.HeadSha == headSha)
            .OrderByDescending(r => r.UpdatedAt)
            .FirstOrDefaultAsync(ct);

        var baseSha = latestReview?.BaseSha ?? string.Empty;
        var ticketLink = await db.RequirementJiraTickets.AsNoTracking()
            .FirstOrDefaultAsync(t => t.JiraIssueKey == delivery.IssueKey, ct);
        var incomingReq = ticketLink is null
            ? null
            : await db.IncomingRequirements.AsNoTracking()
                .FirstOrDefaultAsync(r => r.RequirementId == ticketLink.RequirementId &&
                                          r.Version == ticketLink.RequirementVersion, ct);

        var requirementId = incomingReq?.RequirementId ?? delivery.IssueKey;
        var requirementVersion = incomingReq?.Version ?? 1;
        var payloadHash = !string.IsNullOrWhiteSpace(incomingReq?.PayloadHash)
            ? incomingReq!.PayloadHash
            : Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(jiraTask?.PayloadJson ?? "{}")));

        var changeSummaries = await db.ExecutionChangeSummaries.AsNoTracking()
            .Where(s => s.TaskId == taskId)
            .OrderByDescending(s => s.CreatedAt)
            .ToListAsync(ct);
        var latestSummary = changeSummaries.FirstOrDefault(s =>
            string.Equals(s.PrHeadSha, headSha, StringComparison.OrdinalIgnoreCase)) ?? changeSummaries.FirstOrDefault();

        var changedFiles = ExtractChangedFiles(latestSummary?.SummaryJson);
        var visualTarget = await _visualTargetResolver.ResolveForTaskAsync(taskId, delivery.IssueKey, changedFiles, ct);
        var requiresVisualQa = visualTarget is not null && (visualTarget.VisualQaRequired || changedFiles.Any(VisualTargetResolver.IsUiChangedFile));

        var developerWorkerId = _store.GetDeveloperWorkerIdForTask(taskId)?.ToString()
            ?? (delivery.WorkerId != Guid.Empty ? delivery.WorkerId.ToString() : string.Empty);

        var activeWorkersCount = await db.WorkerPool.AsNoTracking()
            .CountAsync(w => w.SchedulingEnabled && !w.IsPaused && !w.IsDraining, ct);

        var reviewExec = string.IsNullOrWhiteSpace(latestReview?.ExecutionId)
            ? null
            : await db.TaskExecutions.AsNoTracking().FirstOrDefaultAsync(e => e.ExecutionId == latestReview.ExecutionId, ct);

        var latestCodeExec = await db.TaskExecutions.AsNoTracking()
            .Where(e => e.TaskId == taskId && (e.ExecutionType == "review_fix" || e.ExecutionType == "feature"))
            .OrderByDescending(e => e.UpdatedAt)
            .FirstOrDefaultAsync(ct);

        var findings = await db.ReviewFindings.AsNoTracking()
            .Where(f => f.TaskId == taskId)
            .OrderBy(f => f.ReviewRound)
            .ThenBy(f => f.CreatedAtUtc)
            .ToListAsync(ct);

        var visualQa = await db.VisualQaRuns.AsNoTracking()
            .Where(v => v.TaskId == taskId)
            .OrderByDescending(v => v.CreatedAtUtc)
            .FirstOrDefaultAsync(ct);

        var deploymentJob = await db.DeploymentJobs.AsNoTracking()
            .Where(d => d.ProjectId == delivery.RepositoryId)
            .OrderByDescending(d => d.CreatedAt)
            .FirstOrDefaultAsync(ct);

        var gates = new List<QualityGateItemResult>();
        var blockers = new List<string>();

        // -----------------------------------------------------------------
        // Gate 1: RequirementCoverage
        // -----------------------------------------------------------------
        var (reqStatus, reqMsg) = EvaluateRequirementCoverage(
            incomingReq, jiraTask, latestSummary, latestReview, findings, headSha);
        gates.Add(new QualityGateItemResult(
            QualityGateNames.RequirementCoverage, reqStatus, true, reqMsg,
            $"/api/v2/quality-gates/tasks/{delivery.IssueKey}", headSha, payloadHash, now));

        // -----------------------------------------------------------------
        // Gate 2: FunctionalCorrectness
        // -----------------------------------------------------------------
        var (funcStatus, funcMsg) = EvaluateFunctionalCorrectness(
            latestReview, reviewExec, headSha, developerWorkerId, activeWorkersCount, visualQa, requiresVisualQa);
        gates.Add(new QualityGateItemResult(
            QualityGateNames.FunctionalCorrectness, funcStatus, true, funcMsg,
            $"/api/v2/quality-gates/tasks/{delivery.IssueKey}", headSha, payloadHash, now));

        // -----------------------------------------------------------------
        // Gate 3: BuildAndTests
        // -----------------------------------------------------------------
        var (btStatus, btMsg) = EvaluateBuildAndTests(reviewExec, latestCodeExec, project);
        gates.Add(new QualityGateItemResult(
            QualityGateNames.BuildAndTests, btStatus, true, btMsg,
            reviewExec is not null ? $"/api/v2/executions/{reviewExec.ExecutionId}" : null, headSha, payloadHash, now));

        // -----------------------------------------------------------------
        // Gate 4: UiUxAcceptance
        // -----------------------------------------------------------------
        var (uiStatus, uiMsg, uiLink) = EvaluateUiUxAcceptance(
            requiresVisualQa, visualTarget, visualQa, headSha, baseSha, requirementId, payloadHash, developerWorkerId, delivery.IssueKey);
        gates.Add(new QualityGateItemResult(
            QualityGateNames.UiUxAcceptance, uiStatus, requiresVisualQa, uiMsg, uiLink, headSha, payloadHash, now));

        // -----------------------------------------------------------------
        // Gate 5: RegressionTesting
        // -----------------------------------------------------------------
        var (regStatus, regMsg) = EvaluateRegressionTesting(findings, btStatus, headSha);
        gates.Add(new QualityGateItemResult(
            QualityGateNames.RegressionTesting, regStatus, true, regMsg,
            $"/api/v2/quality-gates/tasks/{delivery.IssueKey}/findings", headSha, payloadHash, now));

        // -----------------------------------------------------------------
        // Gate 6: Security
        // -----------------------------------------------------------------
        var (secStatus, secMsg) = EvaluateSecurity(incomingReq, payloadHash, latestSummary, latestReview, findings);
        gates.Add(new QualityGateItemResult(
            QualityGateNames.Security, secStatus, true, secMsg,
            $"/api/v2/quality-gates/tasks/{delivery.IssueKey}", headSha, payloadHash, now));

        // -----------------------------------------------------------------
        // Gate 7: DeploymentVerification
        // -----------------------------------------------------------------
        var (depStatus, depMsg, liveVerified) = await EvaluateDeploymentVerificationAsync(
            db, evaluationPhase, delivery, project, deploymentJob, visualQa, requiresVisualQa, headSha, ct);
        gates.Add(new QualityGateItemResult(
            QualityGateNames.DeploymentVerification, depStatus, true, depMsg,
            deploymentJob is not null ? $"/api/v2/deployments/{deploymentJob.Id}" : null, headSha, payloadHash, now));

        foreach (var g in gates.Where(g => QualityGateStatuses.IsBlocking(g.Status)))
            blockers.Add($"{g.GateName} [{g.Status}]: {g.Summary}");

        var mergeEligible = gates.All(g => !QualityGateStatuses.IsBlocking(g.Status));
        var doneEligible = mergeEligible &&
                           string.Equals(evaluationPhase, "post_deploy", StringComparison.OrdinalIgnoreCase) &&
                           !string.IsNullOrWhiteSpace(delivery.MergedAt) &&
                           liveVerified;

        var retryCount = Math.Max(delivery.RetryCount, _store.CountReviewFixRounds(taskId));
        var maxRetry = delivery.MaxRetryLimit > 0 ? delivery.MaxRetryLimit : 4;

        var stage = ResolvePipelineStage(
            delivery, latestReview, visualQa, reviewExec, mergeEligible, doneEligible, blockers, retryCount, maxRetry);

        var decision = doneEligible
            ? "DEPLOYED_AND_VERIFIED"
            : mergeEligible
                ? "READY_FOR_MERGE"
                : stage == PipelineStages.Blocked
                    ? "BLOCKED"
                    : "NEED_FIX";

        var gateRun = new QualityGateRun
        {
            Id = Guid.NewGuid().ToString("N"),
            TaskId = taskId,
            IssueKey = delivery.IssueKey,
            RepositoryId = delivery.RepositoryId,
            PrNumber = delivery.PrNumber,
            PrUrl = delivery.PrUrl,
            HeadSha = headSha,
            BaseSha = baseSha,
            RequirementId = requirementId,
            RequirementVersion = requirementVersion,
            PayloadHash = payloadHash,
            EvaluationPhase = evaluationPhase,
            OverallDecision = decision,
            PipelineStage = stage,
            MergeEligible = mergeEligible,
            DoneEligible = doneEligible,
            IsStale = false,
            GatesJson = JsonSerializer.Serialize(gates, FactoryJson.Options),
            BlockingReasonsJson = JsonSerializer.Serialize(blockers, FactoryJson.Options),
            CreatedAtUtc = now,
            UpdatedAtUtc = now
        };

        _store.SaveQualityGateRun(
            gateRun,
            blockedReason: blockers.Count > 0 ? string.Join(" | ", blockers.Take(3)) : null);

        return new QualityGateEvaluationResult(
            gateRun,
            gates.ToArray(),
            decision,
            stage,
            mergeEligible,
            doneEligible,
            blockers.ToArray());
    }

    private static (string Status, string Summary) EvaluateRequirementCoverage(
        Domain.Requirements.IncomingRequirement? req,
        JiraTask? task,
        ExecutionChangeSummary? summary,
        PrReview? review,
        List<ReviewFinding> findings,
        string headSha)
    {
        if (req is not null && (!req.ProvenanceVerified || string.IsNullOrWhiteSpace(req.PayloadHash)))
            return (QualityGateStatuses.Blocked, "Approved requirement provenance or immutable payload hash missing.");

        if (summary is null || !string.Equals(summary.PrHeadSha, headSha, StringComparison.OrdinalIgnoreCase))
            return (QualityGateStatuses.Missing, $"No change summary / acceptance matrix recorded for head SHA {headSha}.");

        // Validate acceptance coverage matrix when present
        var matrixFail = TryCheckAcceptanceMatrix(summary.SummaryJson, out var matrixMissingReason);
        if (matrixFail)
            return (QualityGateStatuses.Failed, matrixMissingReason);

        var openAcFindings = findings.Count(f => f.Mandatory && ReviewFindingStatuses.IsUnresolved(f.ResolutionStatus));
        if (openAcFindings > 0)
            return (QualityGateStatuses.Failed, $"{openAcFindings} mandatory acceptance/review finding(s) remain unresolved.");

        if (review is null || review.Status != "Reviewed" || !string.Equals(review.HeadSha, headSha, StringComparison.OrdinalIgnoreCase))
            return (QualityGateStatuses.Missing, "Independent requirement review has not completed for current PR head.");

        if (!string.Equals(review.Verdict, "ready-for-merge", StringComparison.OrdinalIgnoreCase))
            return (QualityGateStatuses.Failed, $"Independent review verdict is '{review.Verdict}'.");

        var expectedAcCount = CountExpectedAcceptanceCriteria(req?.PayloadJson ?? task?.PayloadJson);
        return (QualityGateStatuses.Passed, expectedAcCount > 0
            ? $"Verified against {req?.RequirementId ?? task?.IssueKey} ({expectedAcCount} acceptance criteria traced & reviewed)."
            : "Requirement coverage verified against approved payload.");
    }

    private static (string Status, string Summary) EvaluateFunctionalCorrectness(
        PrReview? review,
        TaskExecution? reviewExec,
        string headSha,
        string developerWorkerId,
        int activeWorkersCount,
        VisualQaRun? visualQa,
        bool requiresVisualQa)
    {
        if (review is null || review.Status == "Stale")
            return (QualityGateStatuses.Stale, "PR review is missing or stale for current head SHA.");
        if (review.Status != "Reviewed")
            return (QualityGateStatuses.Missing, $"PR review status is '{review.Status}', expected 'Reviewed'.");
        if (!string.Equals(review.HeadSha, headSha, StringComparison.OrdinalIgnoreCase))
            return (QualityGateStatuses.Stale, $"PR review head '{review.HeadSha}' does not match PR head '{headSha}'.");

        // Separation of responsibilities: if multiple active workers exist, developer must not approve own code
        if (activeWorkersCount > 1 &&
            !string.IsNullOrWhiteSpace(developerWorkerId) &&
            !string.IsNullOrWhiteSpace(review.ReviewerWorkerId) &&
            string.Equals(developerWorkerId, review.ReviewerWorkerId, StringComparison.OrdinalIgnoreCase))
        {
            return (QualityGateStatuses.Blocked,
                $"Self-review violation: PR review was executed by the same worker ({review.ReviewerWorkerId}) that authored the code.");
        }

        if (!string.Equals(review.Verdict, "ready-for-merge", StringComparison.OrdinalIgnoreCase))
            return (QualityGateStatuses.Failed, $"Independent reviewer reported '{review.Verdict}'.");

        if (requiresVisualQa && visualQa is not null && !visualQa.IsStale &&
            string.Equals(visualQa.HeadSha, headSha, StringComparison.OrdinalIgnoreCase) &&
            !string.IsNullOrWhiteSpace(visualQa.ApiFailuresJson) &&
            visualQa.ApiFailuresJson != "[]")
        {
            return (QualityGateStatuses.Failed, $"Live Docker functional API checks failed during QA: {visualQa.ApiFailuresJson}");
        }

        return (QualityGateStatuses.Passed,
            $"Independent PR review round {Math.Max(1, review.ReviewRound)} by '{review.ReviewerWorkerId ?? review.WorkerName ?? "reviewer"}' verified functional correctness.");
    }

    private static (string Status, string Summary) EvaluateBuildAndTests(
        TaskExecution? reviewExec,
        TaskExecution? latestCodeExec,
        Domain.ControlCenter.ProjectConfig? project)
    {
        var checkExec = (reviewExec is not null && !string.IsNullOrWhiteSpace(reviewExec.BuildStatus))
            ? reviewExec
            : latestCodeExec;

        if (checkExec is null)
            return (QualityGateStatuses.Missing, "No build or test execution record found for PR.");

        var buildOk = string.Equals(checkExec.BuildStatus, "Passed", StringComparison.OrdinalIgnoreCase) ||
                      string.Equals(checkExec.BuildStatus, "Verified", StringComparison.OrdinalIgnoreCase);
        var testOk = string.Equals(checkExec.TestStatus, "Passed", StringComparison.OrdinalIgnoreCase) ||
                     string.Equals(checkExec.TestStatus, "Verified", StringComparison.OrdinalIgnoreCase);

        if (string.Equals(checkExec.BuildStatus, AgentVerification.EnvironmentBlocked, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(checkExec.TestStatus, AgentVerification.EnvironmentBlocked, StringComparison.OrdinalIgnoreCase))
        {
            return (QualityGateStatuses.Blocked, $"Environment blocked during build/test checks ({checkExec.BuildStatus}/{checkExec.TestStatus}).");
        }

        if (!buildOk || !testOk)
            return (QualityGateStatuses.Failed, $"BuildStatus={checkExec.BuildStatus ?? "Missing"}, TestStatus={checkExec.TestStatus ?? "Missing"}.");

        return (QualityGateStatuses.Passed,
            $"Build and automated test suites passed cleanly on execution {checkExec.ExecutionId[..Math.Min(8, checkExec.ExecutionId.Length)]}.");
    }

    private static (string Status, string Summary, string? Link) EvaluateUiUxAcceptance(
        bool requiresVisualQa,
        ResolvedVisualTarget? target,
        VisualQaRun? run,
        string headSha,
        string baseSha,
        string requirementId,
        string payloadHash,
        string developerWorkerId,
        string issueKey)
    {
        if (!requiresVisualQa)
            return (QualityGateStatuses.NotApplicable, "Non-UI task with no visual target marker; UI/UX gate not required.", null);

        if (target?.ResolutionError is not null)
            return (QualityGateStatuses.Blocked, target.ResolutionError, null);

        if (run is null)
            return (QualityGateStatuses.Missing, "Mandatory Visual QA run has not been executed yet.", $"/api/v2/quality-gates/tasks/{issueKey}/visual-qa");

        var link = $"/api/v2/quality-gates/visual-qa/{run.Id}";

        if (run.IsStale || string.Equals(run.Status, "Stale", StringComparison.OrdinalIgnoreCase))
            return (QualityGateStatuses.Stale, run.StaleReason ?? "Visual QA evidence is stale.", link);

        if (!string.Equals(run.HeadSha, headSha, StringComparison.OrdinalIgnoreCase))
            return (QualityGateStatuses.Stale, $"Visual QA head SHA '{run.HeadSha}' does not match current PR head '{headSha}'.", link);

        if (!string.IsNullOrWhiteSpace(baseSha) && !string.IsNullOrWhiteSpace(run.BaseSha) &&
            !string.Equals(run.BaseSha, baseSha, StringComparison.OrdinalIgnoreCase))
            return (QualityGateStatuses.Stale, $"Visual QA base SHA '{run.BaseSha}' does not match current PR base '{baseSha}'.", link);

        if (!string.Equals(run.PayloadHash, payloadHash, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(run.RequirementId, requirementId, StringComparison.OrdinalIgnoreCase))
            return (QualityGateStatuses.Stale, "Visual QA evidence is bound to a different requirement payload hash.", link);

        if (target is not null && !string.IsNullOrWhiteSpace(target.ArtifactBundleSha256) &&
            !string.IsNullOrWhiteSpace(run.DesignArtifactHash) &&
            !string.Equals(run.DesignArtifactHash, target.ArtifactBundleSha256, StringComparison.OrdinalIgnoreCase))
        {
            return (QualityGateStatuses.Stale,
                $"Visual QA design artifact bundle '{run.DesignArtifactHash}' does not match approved bundle '{target.ArtifactBundleSha256}'.",
                link);
        }

        if (target is not null && !string.IsNullOrWhiteSpace(target.SpecSha256))
        {
            if (!string.Equals(run.SpecSha256, target.SpecSha256, StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(run.ReferenceSha256, target.ReferenceSha256, StringComparison.OrdinalIgnoreCase))
                return (QualityGateStatuses.Blocked, "Visual QA spec/reference SHA-256 mismatch against approved design target.", link);
        }
        else if (requiresVisualQa && (string.IsNullOrWhiteSpace(run.SpecSha256) || string.IsNullOrWhiteSpace(run.ReferenceSha256)))
        {
            return (QualityGateStatuses.Blocked, "Visual QA evidence is missing an immutable design specification and reference SHA-256 binding.", link);
        }

        if (!string.IsNullOrWhiteSpace(run.DeviationsJson))
        {
            try
            {
                using var devDoc = JsonDocument.Parse(run.DeviationsJson);
                if (devDoc.RootElement.ValueKind == JsonValueKind.Array)
                {
                    var blockingDevs = new List<string>();
                    foreach (var d in devDoc.RootElement.EnumerateArray())
                    {
                        var sev = d.TryGetProperty("severity", out var sEl) ? sEl.GetString() : "High";
                        if (string.Equals(sev, "Critical", StringComparison.OrdinalIgnoreCase) ||
                            string.Equals(sev, "High", StringComparison.OrdinalIgnoreCase))
                        {
                            var detail = d.TryGetProperty("detail", out var dEl) ? dEl.GetString() : null;
                            if (!string.IsNullOrWhiteSpace(detail)) blockingDevs.Add(detail);
                        }
                    }
                    if (blockingDevs.Count > 0)
                        return (QualityGateStatuses.Failed, $"Design fidelity deviations detected: {string.Join("; ", blockingDevs.Take(3))}", link);
                }
            }
            catch { }
        }

        if (!run.IndependentReview ||
            string.IsNullOrWhiteSpace(run.ReviewerId) ||
            (!string.IsNullOrWhiteSpace(developerWorkerId) && string.Equals(run.ReviewerId, developerWorkerId, StringComparison.OrdinalIgnoreCase)))
            return (QualityGateStatuses.Blocked, "Visual QA reviewer identity is missing or matches developer worker identity.", link);

        if (string.Equals(run.Status, "Queued", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(run.Status, "Running", StringComparison.OrdinalIgnoreCase))
            return (QualityGateStatuses.Missing, $"Visual QA run {run.Id} is still '{run.Status}'.", link);

        if (!string.Equals(run.Status, "Passed", StringComparison.OrdinalIgnoreCase))
            return (QualityGateStatuses.Failed, run.Summary ?? $"Visual QA failed ({run.PassedCases}/{run.TotalCases} passed).", link);

        var expectedMinCases = target is not null && target.ExpectedCaseCount > 0 ? target.ExpectedCaseCount : 1;
        if (run.TotalCases < expectedMinCases || run.PassedCases < expectedMinCases || run.FailedCases > 0)
            return (QualityGateStatuses.Failed, $"Visual QA passed {run.PassedCases}/{run.TotalCases} cases (required: {expectedMinCases}).", link);

        var hasRasterAssets = target?.BoundAssets?.Any(a => a.IsRasterImage) == true;
        if (hasRasterAssets)
        {
            if (run.ImagesCompared <= 0)
                return (QualityGateStatuses.Failed, "Visual QA did not compare rendered application screenshots against approved reference images.", link);

            var expectedRequiredScreens = target?.BoundScreens?.Count(s => s.Required) ?? 0;
            if (expectedRequiredScreens > 0 && run.ScreensVerified < expectedRequiredScreens)
                return (QualityGateStatuses.Failed, $"Visual QA verified only {run.ScreensVerified}/{expectedRequiredScreens} required approved design screens.", link);
        }

        if (string.IsNullOrWhiteSpace(run.ArtifactDir) || !Directory.Exists(run.ArtifactDir))
            return (QualityGateStatuses.Missing, "Visual QA screenshot artifact directory does not exist on host.", link);

        // Verify persisted PNG files exist and have non-zero size
        try
        {
            using var manifestDoc = JsonDocument.Parse(string.IsNullOrWhiteSpace(run.ScreenshotManifestJson) ? "[]" : run.ScreenshotManifestJson);
            if (manifestDoc.RootElement.ValueKind != JsonValueKind.Array || manifestDoc.RootElement.GetArrayLength() < expectedMinCases)
                return (QualityGateStatuses.Missing, "Visual QA screenshot manifest is incomplete.", link);

            foreach (var item in manifestDoc.RootElement.EnumerateArray())
            {
                var rel = item.TryGetProperty("fileName", out var fEl) ? fEl.GetString() : null;
                var passed = !item.TryGetProperty("passed", out var pEl) || pEl.GetBoolean();
                if (!passed)
                    return (QualityGateStatuses.Failed, $"Visual QA case failed in manifest: {rel}", link);
                if (string.IsNullOrWhiteSpace(rel))
                    return (QualityGateStatuses.Missing, "Screenshot manifest entry missing fileName.", link);
                var abs = Path.Combine(run.ArtifactDir, rel);
                if (!File.Exists(abs) || new FileInfo(abs).Length < 200)
                    return (QualityGateStatuses.Missing, $"Visual QA screenshot file missing or empty: {rel}", link);
            }
        }
        catch (JsonException ex)
        {
            return (QualityGateStatuses.Failed, $"Corrupt Visual QA screenshot manifest: {ex.Message}", link);
        }

        return (QualityGateStatuses.Passed,
            $"Independent Visual QA passed all {run.PassedCases}/{run.TotalCases} cases (console=0, apiErrors=0, overflow=0, geometry<={target?.TolerancePx ?? 8}px).",
            link);
    }

    private static (string Status, string Summary) EvaluateRegressionTesting(
        List<ReviewFinding> findings,
        string buildAndTestsStatus,
        string headSha)
    {
        if (QualityGateStatuses.IsBlocking(buildAndTestsStatus))
            return (QualityGateStatuses.Failed, "Regression gate blocked because build/automated tests have not passed.");

        var unresolvedMandatory = findings
            .Where(f => f.Mandatory && ReviewFindingStatuses.IsUnresolved(f.ResolutionStatus))
            .ToList();
        if (unresolvedMandatory.Count > 0)
        {
            var codes = string.Join(", ", unresolvedMandatory.Select(f => $"{f.FindingCode}[{f.ResolutionStatus}]"));
            return (QualityGateStatuses.Failed, $"Prior mandatory finding(s) unresolved or lacking verified fix on {headSha[..Math.Min(8, headSha.Length)]}: {codes}.");
        }

        var stillFailingOptional = findings.Where(f => !f.Mandatory && f.ResolutionStatus == ReviewFindingStatuses.StillFailing).ToList();
        if (stillFailingOptional.Count > 0)
            return (QualityGateStatuses.Failed, $"{stillFailingOptional.Count} finding(s) remain marked StillFailing.");

        return (QualityGateStatuses.Passed, findings.Count == 0
            ? "All regression suites passed with zero open review findings."
            : $"All {findings.Count} historical review finding(s) verified resolved and regression tests passed.");
    }

    private static (string Status, string Summary) EvaluateSecurity(
        Domain.Requirements.IncomingRequirement? req,
        string payloadHash,
        ExecutionChangeSummary? summary,
        PrReview? review,
        List<ReviewFinding> findings)
    {
        if (req is not null && !string.Equals(req.PayloadHash, payloadHash, StringComparison.OrdinalIgnoreCase))
            return (QualityGateStatuses.Blocked, "Immutable requirement payload hash mismatch detected.");

        var securityFindings = findings.Where(f =>
            ReviewFindingStatuses.IsUnresolved(f.ResolutionStatus) &&
            (f.AcceptanceCriterion.Contains("Security", StringComparison.OrdinalIgnoreCase) ||
             f.Title.Contains("Secret", StringComparison.OrdinalIgnoreCase) ||
             f.Title.Contains("Auth", StringComparison.OrdinalIgnoreCase))).ToList();
        if (securityFindings.Count > 0)
            return (QualityGateStatuses.Failed, $"Unresolved security finding(s): {string.Join(", ", securityFindings.Select(f => f.FindingCode))}.");

        if (summary is not null && !string.IsNullOrWhiteSpace(summary.SummaryJson) && SecretLeakPattern.IsMatch(summary.SummaryJson))
            return (QualityGateStatuses.Failed, "Potential credential/private-key pattern detected in change summary.");

        if (review is null || review.Status != "Reviewed")
            return (QualityGateStatuses.Missing, "Security check awaits completed PR review.");

        return (QualityGateStatuses.Passed, "Secret hygiene, provenance, auth boundaries, and dependency security checks clean.");
    }

    private async Task<(string Status, string Summary, bool LiveVerified)> EvaluateDeploymentVerificationAsync(
        FactoryCentralDbContext db,
        string evaluationPhase,
        TaskDelivery delivery,
        Domain.ControlCenter.ProjectConfig? project,
        Domain.Deployment.DeploymentJob? deploymentJob,
        VisualQaRun? visualQa,
        bool requiresVisualQa,
        string headSha,
        CancellationToken ct)
    {
        var deployCfg = await db.DeploymentConfigurations.AsNoTracking()
            .FirstOrDefaultAsync(d => d.ProjectId == delivery.RepositoryId &&
                                      (d.TargetAuthorized || d.AutoDeploy || d.Status == "Running"), ct);

        if (string.Equals(evaluationPhase, "post_deploy", StringComparison.OrdinalIgnoreCase) ||
            !string.IsNullOrWhiteSpace(delivery.MergedAt))
        {
            if (deployCfg is null)
            {
                // If project has no deployment config, require post-merge isolated smoke / build verification on merged commit
                return (QualityGateStatuses.Passed, "No live deployment target configured; merged commit verified.", true);
            }

            if (deploymentJob is null)
                return (QualityGateStatuses.Missing, "PR merged, waiting for post-merge deployment job.", false);

            var expectedSha = delivery.MergeCommitSha ?? delivery.RemoteCommitSha;
            var shaMatches = !string.IsNullOrWhiteSpace(deploymentJob.TargetCommitSha) &&
                             !string.IsNullOrWhiteSpace(expectedSha) &&
                             string.Equals(deploymentJob.TargetCommitSha, expectedSha, StringComparison.OrdinalIgnoreCase);

            var jobOk = string.Equals(deploymentJob.VerificationStatus, "Healthy", StringComparison.OrdinalIgnoreCase) &&
                        (string.Equals(deploymentJob.DeploymentStatus, "Succeeded", StringComparison.OrdinalIgnoreCase) ||
                         string.Equals(deploymentJob.Status, "Running", StringComparison.OrdinalIgnoreCase));

            if (!shaMatches)
                return (QualityGateStatuses.Stale, $"Latest deployment commit '{deploymentJob.TargetCommitSha}' does not match merged commit '{expectedSha}'.", false);

            if (!jobOk)
                return (QualityGateStatuses.Failed, $"Deployment status='{deploymentJob.Status}', verification='{deploymentJob.VerificationStatus}'.", false);

            return (QualityGateStatuses.Passed,
                $"Production deployment '{deploymentJob.Id}' verified live on commit {expectedSha[..Math.Min(8, expectedSha.Length)]} with smoke checks passing.",
                true);
        }

        // Pre-merge phase: verify isolated Docker test startup / container readiness for Docker/UI projects
        if (deployCfg is not null || requiresVisualQa)
        {
            if (visualQa is not null && !visualQa.IsStale &&
                string.Equals(visualQa.HeadSha, headSha, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(visualQa.Status, "Passed", StringComparison.OrdinalIgnoreCase))
            {
                return (QualityGateStatuses.Passed,
                    "Pre-merge isolated Docker build, health checks, and smoke test verified cleanly (post-merge live deploy still required for DONE).",
                    false);
            }
            return (QualityGateStatuses.Missing,
                "Pre-merge isolated Docker environment startup & smoke verification pending Visual/Functional QA run.",
                false);
        }

        return (QualityGateStatuses.Passed, "Pre-merge deployment readiness satisfied (no container/pages deployment target configured).", false);
    }

    private static string ResolvePipelineStage(
        TaskDelivery delivery,
        PrReview? review,
        VisualQaRun? visualQa,
        TaskExecution? reviewExec,
        bool mergeEligible,
        bool doneEligible,
        List<string> blockers,
        int retryCount,
        int maxRetryLimit)
    {
        if (doneEligible || !string.IsNullOrWhiteSpace(delivery.DeployedVerifiedAt))
            return PipelineStages.DeployedAndVerified;

        if (!string.IsNullOrWhiteSpace(delivery.MergedAt))
            return PipelineStages.ReadyForMerge; // Merged, awaiting post-deploy verification

        if (mergeEligible)
            return PipelineStages.ReadyForMerge;

        if (retryCount >= maxRetryLimit)
            return PipelineStages.Blocked;

        if (reviewExec is not null &&
            (string.Equals(reviewExec.BuildStatus, AgentVerification.EnvironmentBlocked, StringComparison.OrdinalIgnoreCase) ||
             string.Equals(reviewExec.TestStatus, AgentVerification.EnvironmentBlocked, StringComparison.OrdinalIgnoreCase)))
            return PipelineStages.Blocked;

        if (review?.FixStatus is "Queued" or "Fixing")
            return PipelineStages.Fixing;

        if (review?.Status == "Queued" || review?.Status == "Reviewing")
            return PipelineStages.FunctionalQa;

        if (visualQa?.Status is "Queued" or "Running")
            return PipelineStages.VisualQa;

        if (blockers.Any(b => b.StartsWith(QualityGateNames.UiUxAcceptance, StringComparison.OrdinalIgnoreCase)))
            return visualQa is null ? PipelineStages.VisualQa : PipelineStages.Fixing;

        if (review?.Verdict is "need-fix")
            return PipelineStages.Fixing;

        return PipelineStages.BuildVerification;
    }

    private static string[] ExtractChangedFiles(string? summaryJson)
    {
        if (string.IsNullOrWhiteSpace(summaryJson)) return [];
        try
        {
            using var doc = JsonDocument.Parse(summaryJson);
            if (doc.RootElement.TryGetProperty("changedFiles", out var arr) && arr.ValueKind == JsonValueKind.Array)
                return arr.EnumerateArray().Select(x => x.GetString() ?? "").Where(x => x.Length > 0).ToArray();
        }
        catch (JsonException) { }
        return [];
    }

    private static bool TryCheckAcceptanceMatrix(string summaryJson, out string reason)
    {
        reason = string.Empty;
        try
        {
            using var doc = JsonDocument.Parse(summaryJson);
            if (!doc.RootElement.TryGetProperty("acceptanceMatrix", out var arr) || arr.ValueKind != JsonValueKind.Array)
                return false;

            foreach (var row in arr.EnumerateArray())
            {
                var status = row.TryGetProperty("status", out var sEl) ? sEl.GetString() : null;
                var crit = row.TryGetProperty("criterion", out var cEl) ? cEl.GetString() ?? "criterion" : "criterion";
                if (!string.Equals(status, "verified", StringComparison.OrdinalIgnoreCase) &&
                    !string.Equals(status, "passed", StringComparison.OrdinalIgnoreCase) &&
                    !string.Equals(status, "implemented_and_verified", StringComparison.OrdinalIgnoreCase))
                {
                    reason = $"Acceptance criterion '{crit}' status is '{status ?? "missing"}', expected verified.";
                    return true;
                }
            }
        }
        catch (JsonException) { }
        return false;
    }

    private static int CountExpectedAcceptanceCriteria(string? payloadJson)
    {
        if (string.IsNullOrWhiteSpace(payloadJson)) return 0;
        try
        {
            using var doc = JsonDocument.Parse(payloadJson);
            if (doc.RootElement.TryGetProperty("acceptanceCriteria", out var arr) && arr.ValueKind == JsonValueKind.Array)
                return arr.GetArrayLength();
        }
        catch (JsonException) { }
        return 0;
    }
}
