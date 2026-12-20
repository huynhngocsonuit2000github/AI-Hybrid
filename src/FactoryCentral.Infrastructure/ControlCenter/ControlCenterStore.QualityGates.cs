using System.Text.Json;
using FactoryCentral.Application.Contracts;
using FactoryCentral.Domain.Execution;
using FactoryCentral.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace FactoryCentral.Infrastructure.ControlCenter;

public sealed record ReviewFindingInput(
    string? FindingCode,
    string AcceptanceCriterion,
    string Severity,
    bool Mandatory,
    string Title,
    string Summary,
    string Evidence,
    string[] AffectedFiles);

public sealed record PriorFindingVerificationInput(
    string FindingCode,
    string ResolutionStatus,
    string VerificationResult,
    string[]? RemainingFiles = null);

public partial class ControlCenterStore
{
    public List<ReviewFinding> ListReviewFindings(string? taskId = null, string? issueKey = null, bool onlyUnresolved = false)
    {
        using var db = _dbFactory.CreateDbContext();
        var q = db.ReviewFindings.AsNoTracking().AsQueryable();
        if (!string.IsNullOrWhiteSpace(taskId)) q = q.Where(f => f.TaskId == taskId);
        if (!string.IsNullOrWhiteSpace(issueKey)) q = q.Where(f => f.IssueKey == issueKey);
        var items = q.OrderBy(f => f.ReviewRound).ThenBy(f => f.CreatedAtUtc).ToList();
        return onlyUnresolved
            ? items.Where(f => ReviewFindingStatuses.IsUnresolved(f.ResolutionStatus)).ToList()
            : items;
    }

    public bool HasUnresolvedMandatoryFindings(string taskId)
    {
        using var db = _dbFactory.CreateDbContext();
        return db.ReviewFindings.AsNoTracking()
            .Where(f => f.TaskId == taskId && f.Mandatory)
            .ToList()
            .Any(f => ReviewFindingStatuses.IsUnresolved(f.ResolutionStatus));
    }

    public List<ReviewFinding> PersistReviewRoundFindings(
        string taskId,
        string issueKey,
        Guid repositoryId,
        int prNumber,
        string headSha,
        string? baseSha,
        string prReviewId,
        string reviewerExecutionId,
        string reviewerWorkerId,
        int reviewRound,
        IReadOnlyCollection<ReviewFindingInput> newFindings,
        IReadOnlyCollection<PriorFindingVerificationInput> priorVerifications)
    {
        var now = Timestamp(DateTimeOffset.UtcNow);
        _writeLock.Enter();
        try
        {
            using var db = _dbFactory.CreateDbContext();

            // 1. Verify EVERY previous finding explicitly against priorVerifications
            var existingFindings = db.ReviewFindings.Where(f => f.TaskId == taskId).ToList();
            var verificationMap = priorVerifications
                .Where(v => !string.IsNullOrWhiteSpace(v.FindingCode))
                .GroupBy(v => v.FindingCode.Trim(), StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);

            foreach (var oldFinding in existingFindings.Where(f => ReviewFindingStatuses.IsUnresolved(f.ResolutionStatus)))
            {
                if (verificationMap.TryGetValue(oldFinding.FindingCode, out var verified))
                {
                    var normStatus = NormalizeResolutionStatus(verified.ResolutionStatus);
                    var hasConcreteEvidence = !string.IsNullOrWhiteSpace(verified.VerificationResult) &&
                                              verified.VerificationResult.Trim().Length >= 8;

                    // Fail-closed: cannot mark ResolvedVerified without concrete verification evidence
                    if (normStatus == ReviewFindingStatuses.ResolvedVerified && hasConcreteEvidence)
                    {
                        oldFinding.ResolutionStatus = ReviewFindingStatuses.ResolvedVerified;
                        oldFinding.VerificationResult = verified.VerificationResult.Trim();
                        oldFinding.ResolvedHeadSha = headSha;
                        oldFinding.VerifiedByExecutionId = reviewerExecutionId;
                        oldFinding.VerifiedByReviewerId = reviewerWorkerId;
                        oldFinding.ResolvedAtUtc = now;
                    }
                    else
                    {
                        oldFinding.ResolutionStatus = ReviewFindingStatuses.StillFailing;
                        oldFinding.VerificationResult = string.IsNullOrWhiteSpace(verified.VerificationResult)
                            ? "Reviewer marked prior finding resolved without required verification evidence; keeping failing."
                            : verified.VerificationResult.Trim();
                        oldFinding.VerifiedByExecutionId = reviewerExecutionId;
                        oldFinding.VerifiedByReviewerId = reviewerWorkerId;
                    }
                    oldFinding.UpdatedAtUtc = now;
                }
                else
                {
                    // Reviewer forgot or omitted a previously unresolved finding! Fail-closed: mark StillFailing.
                    oldFinding.ResolutionStatus = ReviewFindingStatuses.StillFailing;
                    oldFinding.VerificationResult ??= $"Prior finding {oldFinding.FindingCode} was omitted from review round {reviewRound}; automatically retained as unresolved.";
                    oldFinding.UpdatedAtUtc = now;
                }
            }

            // 2. Persist new findings discovered in this review round
            var idx = existingFindings.Count + 1;
            foreach (var input in newFindings)
            {
                var code = string.IsNullOrWhiteSpace(input.FindingCode)
                    ? $"FIND-R{reviewRound:D2}-{idx:D2}"
                    : input.FindingCode.Trim();
                while (existingFindings.Any(f => string.Equals(f.FindingCode, code, StringComparison.OrdinalIgnoreCase)))
                {
                    idx++;
                    code = $"FIND-R{reviewRound:D2}-{idx:D2}";
                }

                var severity = string.IsNullOrWhiteSpace(input.Severity) ? "High" : input.Severity.Trim();
                var mandatory = input.Mandatory ||
                                severity.Equals("Critical", StringComparison.OrdinalIgnoreCase) ||
                                severity.Equals("High", StringComparison.OrdinalIgnoreCase) ||
                                severity.Equals("Medium", StringComparison.OrdinalIgnoreCase);

                var row = new ReviewFinding
                {
                    Id = Guid.NewGuid().ToString("N"),
                    FindingCode = code,
                    TaskId = taskId,
                    IssueKey = issueKey,
                    RepositoryId = repositoryId,
                    PrNumber = prNumber,
                    HeadSha = headSha,
                    BaseSha = baseSha,
                    PrReviewId = prReviewId,
                    ReviewRound = reviewRound,
                    AcceptanceCriterion = string.IsNullOrWhiteSpace(input.AcceptanceCriterion) ? "General" : input.AcceptanceCriterion.Trim(),
                    Severity = severity,
                    Mandatory = mandatory,
                    Title = string.IsNullOrWhiteSpace(input.Title) ? "Review issue" : input.Title.Trim(),
                    Summary = input.Summary.Trim(),
                    Evidence = string.IsNullOrWhiteSpace(input.Evidence) ? "No additional evidence provided." : input.Evidence.Trim(),
                    AffectedFilesJson = JsonSerializer.Serialize(input.AffectedFiles ?? [], FactoryJson.Options),
                    ResolutionStatus = ReviewFindingStatuses.Open,
                    CreatedAtUtc = now,
                    UpdatedAtUtc = now
                };
                db.ReviewFindings.Add(row);
                existingFindings.Add(row);
                idx++;
            }

            // 3. Update PrReview metadata
            var review = db.PrReviews.FirstOrDefault(r => r.Id == prReviewId);
            if (review is not null)
            {
                review.ReviewRound = reviewRound;
                review.ReviewerWorkerId = reviewerWorkerId;
                review.FindingsJson = JsonSerializer.Serialize(newFindings, FactoryJson.Options);
                review.PriorFindingsVerificationJson = JsonSerializer.Serialize(priorVerifications, FactoryJson.Options);
                review.UpdatedAt = now;
            }

            db.SaveChanges();
            return existingFindings.OrderBy(f => f.ReviewRound).ThenBy(f => f.CreatedAtUtc).ToList();
        }
        finally { _writeLock.Exit(); }
    }

    public int CountReviewRounds(string taskId)
    {
        using var db = _dbFactory.CreateDbContext();
        return db.TaskExecutions.AsNoTracking()
            .Count(e => e.TaskId == taskId && e.ExecutionType == "pr_review" &&
                        e.Status != "Cancelled");
    }

    public int CountReviewFixRounds(string taskId)
    {
        using var db = _dbFactory.CreateDbContext();
        return db.TaskExecutions.AsNoTracking()
            .Count(e => e.TaskId == taskId && e.ExecutionType == "review_fix" &&
                        e.Status != "Cancelled");
    }

    public Guid? GetDeveloperWorkerIdForTask(string taskId)
    {
        using var db = _dbFactory.CreateDbContext();
        var del = db.TaskDeliveries.AsNoTracking().FirstOrDefault(d => d.TaskId == taskId);
        if (del is not null && del.WorkerId != Guid.Empty) return del.WorkerId;
        var feat = db.TaskExecutions.AsNoTracking()
            .Where(e => e.TaskId == taskId && e.ExecutionType == "feature" && e.WorkerId != null)
            .OrderByDescending(e => e.UpdatedAt)
            .FirstOrDefault();
        return feat?.WorkerId;
    }

    public Guid? GetLatestFixWorkerIdForTask(string taskId)
    {
        using var db = _dbFactory.CreateDbContext();
        var exec = db.TaskExecutions.AsNoTracking()
            .Where(e => e.TaskId == taskId && (e.ExecutionType == "review_fix" || e.ExecutionType == "feature") && e.WorkerId != null)
            .OrderByDescending(e => e.UpdatedAt)
            .FirstOrDefault();
        return exec?.WorkerId;
    }

    public void SaveVisualQaRun(VisualQaRun run)
    {
        _writeLock.Enter();
        try
        {
            using var db = _dbFactory.CreateDbContext();
            var existing = db.VisualQaRuns.FirstOrDefault(v => v.Id == run.Id);
            if (existing is null)
            {
                db.VisualQaRuns.Add(run);
            }
            else
            {
                existing.Status = run.Status;
                existing.TotalCases = run.TotalCases;
                existing.PassedCases = run.PassedCases;
                existing.FailedCases = run.FailedCases;
                existing.ArtifactDir = run.ArtifactDir;
                existing.ScreenshotManifestJson = run.ScreenshotManifestJson;
                existing.Summary = run.Summary;
                existing.FailureReasonsJson = run.FailureReasonsJson;
                existing.ConsoleErrorsJson = run.ConsoleErrorsJson;
                existing.ApiFailuresJson = run.ApiFailuresJson;
                existing.DesignArtifactId = run.DesignArtifactId;
                existing.DesignArtifactSource = run.DesignArtifactSource;
                existing.DesignArtifactHash = run.DesignArtifactHash;
                existing.VisualChecksJson = run.VisualChecksJson;
                existing.DeviationsJson = run.DeviationsJson;
                existing.ScreenResultsJson = run.ScreenResultsJson;
                existing.MultimodalComparisonJson = run.MultimodalComparisonJson;
                existing.ScreensExpected = run.ScreensExpected;
                existing.ScreensVerified = run.ScreensVerified;
                existing.ImagesCompared = run.ImagesCompared;
                existing.IsStale = run.IsStale;
                existing.StaleReason = run.StaleReason;
                existing.CompletedAtUtc = run.CompletedAtUtc;
                existing.UpdatedAtUtc = run.UpdatedAtUtc;
            }

            var del = db.TaskDeliveries.FirstOrDefault(d => d.TaskId == run.TaskId);
            if (del is not null)
                del.LatestVisualQaRunId = run.Id;

            db.SaveChanges();
        }
        finally { _writeLock.Exit(); }
        QueueChanged?.Invoke();
    }

    public VisualQaRun? GetLatestVisualQaRun(string taskId, string? headSha = null)
    {
        using var db = _dbFactory.CreateDbContext();
        var q = db.VisualQaRuns.AsNoTracking().Where(v => v.TaskId == taskId);
        if (!string.IsNullOrWhiteSpace(headSha))
            q = q.Where(v => v.HeadSha == headSha);
        return q.OrderByDescending(v => v.CreatedAtUtc).FirstOrDefault();
    }

    public List<VisualQaRun> ListVisualQaRuns(string? taskId = null, string? issueKey = null, int limit = 25)
    {
        using var db = _dbFactory.CreateDbContext();
        var q = db.VisualQaRuns.AsNoTracking().AsQueryable();
        if (!string.IsNullOrWhiteSpace(taskId)) q = q.Where(v => v.TaskId == taskId);
        if (!string.IsNullOrWhiteSpace(issueKey)) q = q.Where(v => v.IssueKey == issueKey);
        return q.OrderByDescending(v => v.CreatedAtUtc).Take(limit).ToList();
    }

    public void SaveQualityGateRun(QualityGateRun run, string? blockedReason = null)
    {
        _writeLock.Enter();
        try
        {
            using var db = _dbFactory.CreateDbContext();
            var oldRuns = db.QualityGateRuns
                .Where(q => q.TaskId == run.TaskId && !q.IsStale &&
                            (q.HeadSha != run.HeadSha || q.BaseSha != run.BaseSha || q.PayloadHash != run.PayloadHash))
                .ToList();
            foreach (var old in oldRuns)
            {
                old.IsStale = true;
                old.StaleReason ??= $"Superseded by gate run for head={run.HeadSha}, base={run.BaseSha}.";
                old.UpdatedAtUtc = run.UpdatedAtUtc;
            }

            db.QualityGateRuns.Add(run);

            var del = db.TaskDeliveries.FirstOrDefault(d => d.TaskId == run.TaskId);
            if (del is not null)
            {
                del.PipelineStage = run.PipelineStage;
                del.LatestGateDecision = run.OverallDecision;
                del.LatestGateRunId = run.Id;
                if (blockedReason is not null || run.PipelineStage == PipelineStages.Blocked)
                    del.BlockedReason = blockedReason;
                else if (run.PipelineStage is PipelineStages.ReadyForMerge or PipelineStages.DeployedAndVerified)
                    del.BlockedReason = null;
            }

            db.SaveChanges();
        }
        finally { _writeLock.Exit(); }
        QueueChanged?.Invoke();
    }

    public QualityGateRun? GetLatestQualityGateRun(string taskId)
    {
        using var db = _dbFactory.CreateDbContext();
        return db.QualityGateRuns.AsNoTracking()
            .Where(q => q.TaskId == taskId)
            .OrderByDescending(q => q.CreatedAtUtc)
            .FirstOrDefault();
    }

    public List<QualityGateRun> ListQualityGateRuns(string? taskId = null, string? issueKey = null, int limit = 25)
    {
        using var db = _dbFactory.CreateDbContext();
        var q = db.QualityGateRuns.AsNoTracking().AsQueryable();
        if (!string.IsNullOrWhiteSpace(taskId)) q = q.Where(g => g.TaskId == taskId);
        if (!string.IsNullOrWhiteSpace(issueKey)) q = q.Where(g => g.IssueKey == issueKey);
        return q.OrderByDescending(g => g.CreatedAtUtc).Take(limit).ToList();
    }

    public int InvalidateStaleEvidence(string taskId, string? currentHeadSha, string? currentBaseSha, string? currentPayloadHash, string reason)
    {
        var now = Timestamp(DateTimeOffset.UtcNow);
        int count = 0;
        _writeLock.Enter();
        try
        {
            using var db = _dbFactory.CreateDbContext();
            var gateRuns = db.QualityGateRuns.Where(q => q.TaskId == taskId && !q.IsStale).ToList();
            foreach (var g in gateRuns)
            {
                if ((!string.IsNullOrWhiteSpace(currentHeadSha) && !string.Equals(g.HeadSha, currentHeadSha, StringComparison.OrdinalIgnoreCase)) ||
                    (!string.IsNullOrWhiteSpace(currentBaseSha) && !string.Equals(g.BaseSha, currentBaseSha, StringComparison.OrdinalIgnoreCase)) ||
                    (!string.IsNullOrWhiteSpace(currentPayloadHash) && !string.Equals(g.PayloadHash, currentPayloadHash, StringComparison.OrdinalIgnoreCase)))
                {
                    g.IsStale = true;
                    g.StaleReason = reason;
                    g.UpdatedAtUtc = now;
                    count++;
                }
            }

            var visualRuns = db.VisualQaRuns.Where(v => v.TaskId == taskId && !v.IsStale).ToList();
            foreach (var v in visualRuns)
            {
                if ((!string.IsNullOrWhiteSpace(currentHeadSha) && !string.Equals(v.HeadSha, currentHeadSha, StringComparison.OrdinalIgnoreCase)) ||
                    (!string.IsNullOrWhiteSpace(currentBaseSha) && !string.Equals(v.BaseSha, currentBaseSha, StringComparison.OrdinalIgnoreCase)) ||
                    (!string.IsNullOrWhiteSpace(currentPayloadHash) && !string.Equals(v.PayloadHash, currentPayloadHash, StringComparison.OrdinalIgnoreCase)))
                {
                    v.IsStale = true;
                    v.StaleReason = reason;
                    v.Status = "Stale";
                    v.UpdatedAtUtc = now;
                    count++;
                }
            }

            if (count > 0)
            {
                var del = db.TaskDeliveries.FirstOrDefault(d => d.TaskId == taskId);
                if (del is not null && del.MergedAt is null && del.PipelineStage is not PipelineStages.Blocked)
                {
                    del.LatestGateDecision = "STALE";
                }
                db.SaveChanges();
            }
        }
        finally { _writeLock.Exit(); }
        return count;
    }

    public void UpdateDeliveryPipelineStage(
        string taskId,
        string pipelineStage,
        string? blockedReason = null,
        int? retryCount = null,
        string? deployedCommitSha = null,
        bool deployedVerified = false)
    {
        var now = Timestamp(DateTimeOffset.UtcNow);
        _writeLock.Enter();
        try
        {
            using var db = _dbFactory.CreateDbContext();
            var del = db.TaskDeliveries.FirstOrDefault(d => d.TaskId == taskId);
            if (del is null) return;
            del.PipelineStage = pipelineStage;
            if (blockedReason is not null || pipelineStage == PipelineStages.Blocked)
                del.BlockedReason = blockedReason;
            else if (pipelineStage != PipelineStages.Blocked)
                del.BlockedReason = null;
            if (retryCount.HasValue)
                del.RetryCount = retryCount.Value;
            if (deployedVerified)
            {
                del.DeployedVerifiedAt = now;
                del.DeployedCommitSha = deployedCommitSha ?? del.MergeCommitSha ?? del.RemoteCommitSha;
            }
            db.SaveChanges();
        }
        finally { _writeLock.Exit(); }
        QueueChanged?.Invoke();
    }

    public void RecordEngineeringFeedback(
        Guid? repositoryId,
        string? knowledgeProjectId,
        string issueKey,
        string taskId,
        Guid? workerId,
        string? workerName,
        string? provider,
        string category,
        string severity,
        string summary,
        string guidanceForNextAttempt,
        string? sourceExecutionId = null,
        string? sourceFindingCode = null,
        string? headSha = null)
    {
        var now = Timestamp(DateTimeOffset.UtcNow);
        _writeLock.Enter();
        try
        {
            using var db = _dbFactory.CreateDbContext();
            var existing = db.EngineeringFeedback.FirstOrDefault(e =>
                e.IsActive &&
                e.RepositoryId == repositoryId &&
                e.Category == category &&
                e.Summary == summary);
            if (existing is not null)
            {
                existing.RecurrenceCount += 1;
                existing.GuidanceForNextAttempt = guidanceForNextAttempt;
                existing.SourceExecutionId = sourceExecutionId ?? existing.SourceExecutionId;
                existing.HeadSha = headSha ?? existing.HeadSha;
                existing.UpdatedAtUtc = now;
            }
            else
            {
                db.EngineeringFeedback.Add(new EngineeringFeedbackEntry
                {
                    Id = Guid.NewGuid().ToString("N"),
                    RepositoryId = repositoryId,
                    KnowledgeProjectId = knowledgeProjectId,
                    IssueKey = issueKey,
                    TaskId = taskId,
                    WorkerId = workerId,
                    WorkerName = workerName,
                    Provider = provider,
                    Category = category,
                    Severity = severity,
                    Summary = summary,
                    GuidanceForNextAttempt = guidanceForNextAttempt,
                    SourceExecutionId = sourceExecutionId,
                    SourceFindingCode = sourceFindingCode,
                    HeadSha = headSha,
                    RecurrenceCount = 1,
                    IsActive = true,
                    CreatedAtUtc = now,
                    UpdatedAtUtc = now
                });
            }
            db.SaveChanges();
        }
        finally { _writeLock.Exit(); }
    }

    public List<EngineeringFeedbackEntry> ListEngineeringFeedback(Guid? repositoryId = null, string? issueKey = null, int limit = 20)
    {
        using var db = _dbFactory.CreateDbContext();
        var q = db.EngineeringFeedback.AsNoTracking().Where(e => e.IsActive);
        if (repositoryId.HasValue)
            q = q.Where(e => e.RepositoryId == repositoryId.Value || e.RepositoryId == null);
        if (!string.IsNullOrWhiteSpace(issueKey))
            q = q.Where(e => e.IssueKey == issueKey || e.RepositoryId != null);
        return q.OrderByDescending(e => e.RecurrenceCount).ThenByDescending(e => e.UpdatedAtUtc).Take(limit).ToList();
    }

    public (bool Found, bool Reopened, TaskExecution? Execution, string Message) ReopenExistingTaskForCorrectiveWork(
        string issueKey,
        string reason,
        string preferredProvider = "agy")
    {
        var now = Timestamp(DateTimeOffset.UtcNow);
        var normalizedKey = issueKey.Trim().ToUpperInvariant();
        TaskExecution? queuedExec = null;
        string? taskId = null;

        _writeLock.Enter();
        try
        {
            using var db = _dbFactory.CreateDbContext();
            var task = db.JiraTasks.FirstOrDefault(t => t.IssueKey == normalizedKey);
            if (task is null)
                return (false, false, null, $"Jira task {normalizedKey} was not found in Factory Central.");

            taskId = task.Id;
            var activeExec = db.TaskExecutions.FirstOrDefault(e =>
                e.TaskId == task.Id &&
                (e.Status == "Queued" || e.Status == "Preparing" || e.Status == "Coding" ||
                 e.Status == "Verifying" || e.Status == "Delivering" || e.Status == "Recovery Required"));
            if (activeExec is not null)
                return (true, false, activeExec, $"Task {normalizedKey} already has active/queued execution {activeExec.ExecutionId}.");

            var delivery = db.TaskDeliveries.FirstOrDefault(d => d.TaskId == task.Id);
            Guid? repoId = delivery?.RepositoryId;
            string? repoName = null;
            if (!repoId.HasValue)
            {
                var jiraPrefix = normalizedKey.Contains('-') ? normalizedKey[..normalizedKey.LastIndexOf('-')] : normalizedKey;
                var proj = db.Projects.FirstOrDefault(p => p.JiraProjectKey == jiraPrefix);
                repoId = proj?.Id;
                repoName = proj?.Name;
                if (proj is not null && !string.IsNullOrWhiteSpace(proj.PreferredProvider))
                    preferredProvider = proj.PreferredProvider;
            }
            else
            {
                var proj = db.Projects.FirstOrDefault(p => p.Id == repoId.Value);
                repoName = proj?.Name;
                if (proj is not null && !string.IsNullOrWhiteSpace(proj.PreferredProvider))
                    preferredProvider = proj.PreferredProvider;
            }

            if (delivery is not null)
            {
                // Archive prior merged/closed state cleanly by marking delivery ClosedWithoutMergeAt / reopening clean delivery tracking
                // Remove old delivery row so a fresh PR #N will be tracked cleanly after rework, while keeping TaskExecutions, PrReviews, ReviewFindings & VisualQaRuns!
                db.TaskDeliveries.Remove(delivery);
            }

            foreach (var oldGate in db.QualityGateRuns.Where(g => g.TaskId == task.Id && !g.IsStale))
            {
                oldGate.IsStale = true;
                oldGate.StaleReason = $"Reopened: {reason}";
                oldGate.UpdatedAtUtc = now;
            }
            foreach (var oldVqa in db.VisualQaRuns.Where(v => v.TaskId == task.Id && !v.IsStale))
            {
                oldVqa.IsStale = true;
                oldVqa.StaleReason = $"Reopened: {reason}";
                oldVqa.Status = "Stale";
                oldVqa.UpdatedAtUtc = now;
            }

            var newExecId = Guid.NewGuid().ToString("N");
            queuedExec = new TaskExecution
            {
                ExecutionId = newExecId,
                TaskId = task.Id,
                IssueKey = normalizedKey,
                RepositoryId = repoId,
                RepositoryName = repoName,
                Provider = preferredProvider,
                TimeoutSeconds = GetDefaultTaskTimeoutSeconds(),
                ApproveWithoutChecks = false,
                DraftPr = false,
                Status = "Queued",
                Stage = "queued",
                Branch = $"feature/{normalizedKey}",
                AttemptCount = 0,
                JobIdentity = $"{normalizedKey}:reopen:{Guid.NewGuid():N}"[..Math.Min(64, normalizedKey.Length + 40)],
                Logs = $"[{now}] Task reopened for corrective engineering & visual verification: {reason}",
                CreatedAt = now,
                UpdatedAt = now,
                ExecutionType = "feature"
            };
            var eval = EvaluateDependenciesInDb(db, normalizedKey);
            ApplyDependencyEvaluation(queuedExec, eval, now);
            db.TaskExecutions.Add(queuedExec);

            task.ProcessingStatus = "Queued";
            task.JiraStatus = "To Do";
            task.LifecycleStatus = "In Progress";
            task.LifecycleLabel = "ai-coding";
            task.LifecycleReason = reason;
            task.LifecycleExecutionId = newExecId;
            task.LifecycleComment = $"Reopened {normalizedKey} for corrective implementation and mandatory visual/quality gate verification: {reason}";
            task.LifecycleVersion += 1;
            task.JiraSyncError = null;
            db.SaveChanges();
        }
        finally { _writeLock.Exit(); }

        if (taskId is not null && queuedExec is not null)
        {
            RecordAuditLog(queuedExec.ExecutionId, "task_reopened",
                $"Reopened {normalizedKey} without duplicating requirement or Jira ticket: {reason}", true, normalizedKey);
        }
        QueueChanged?.Invoke();
        return (true, true, queuedExec, $"Reopened {normalizedKey} cleanly on execution {queuedExec!.ExecutionId}.");
    }

    /// <summary>
    /// Ensures a need-fix review record and mandatory Visual QA finding exist when Visual QA fails before an AI review runs,
    /// allowing autonomous review_fix remediation and programmatic Blocking without wasting an extra AI review cycle.
    /// </summary>
    public PrReview RecordVisualQaFailureNeedFix(
        TaskDelivery delivery,
        string baseBranch,
        string headSha,
        string? baseSha,
        VisualQaRun vqaRun)
    {
        var now = Timestamp(DateTimeOffset.UtcNow);
        PrReview review;
        _writeLock.Enter();
        try
        {
            using var db = _dbFactory.CreateDbContext();
            var round = Math.Max(1, db.PrReviews.Count(r => r.TaskId == delivery.TaskId) + 1);
            review = db.PrReviews.FirstOrDefault(r => r.TaskId == delivery.TaskId && r.HeadSha == headSha)
                ?? new PrReview
                {
                    Id = Guid.NewGuid().ToString("N"),
                    TaskId = delivery.TaskId,
                    IssueKey = delivery.IssueKey,
                    RepositoryId = delivery.RepositoryId,
                    PrNumber = delivery.PrNumber,
                    PrUrl = delivery.PrUrl,
                    Branch = delivery.Branch,
                    BaseBranch = baseBranch,
                    HeadSha = headSha,
                    BaseSha = baseSha,
                    ReviewRound = round,
                    VisualQaRequired = true,
                    CreatedAt = now
                };

            var detail = vqaRun.Summary ?? vqaRun.FailureReasonsJson ?? "Visual QA failed.";
            review.Status = "Reviewed";
            review.Verdict = "need-fix";
            review.WorkerName = vqaRun.ReviewerId;
            review.ReviewerWorkerId = vqaRun.ReviewerId;
            review.ReviewComment = $"### Visual QA Verification Failed ({vqaRun.PassedCases}/{vqaRun.TotalCases} passed)\n\n{detail}\n\nVERDICT: NEED_FIX";
            review.VisualQaRequired = true;
            review.UpdatedAt = now;
            if (db.Entry(review).State == EntityState.Detached)
                db.PrReviews.Add(review);

            var del = db.TaskDeliveries.FirstOrDefault(d => d.TaskId == delivery.TaskId);
            if (del is not null)
            {
                del.PipelineStage = PipelineStages.Fixing;
                del.LatestVisualQaRunId = vqaRun.Id;
            }
            db.SaveChanges();
        }
        finally { _writeLock.Exit(); }

        PersistReviewRoundFindings(
            delivery.TaskId, delivery.IssueKey, delivery.RepositoryId, delivery.PrNumber,
            headSha, baseSha, review.Id, review.ExecutionId ?? delivery.TaskId,
            vqaRun.ReviewerId, Math.Max(1, review.ReviewRound),
            [new ReviewFindingInput(
                $"VQA-R{Math.Max(1, review.ReviewRound):D2}-01",
                "UI/UX Acceptance & Visual Matrix",
                "Critical",
                true,
                $"Visual QA failed ({vqaRun.PassedCases}/{vqaRun.TotalCases} passed)",
                vqaRun.Summary ?? "Visual QA did not pass all required visual and interaction checks.",
                $"ArtifactDir={vqaRun.ArtifactDir}; Reasons={vqaRun.FailureReasonsJson}; ApiFailures={vqaRun.ApiFailuresJson}",
                [])],
            []);
        return review;
    }

    public ApprovedDesignArtifact? GetApprovedDesignArtifact(string requirementId, int requirementVersion, string payloadHash)
    {
        using var db = _dbFactory.CreateDbContext();
        return db.ApprovedDesignArtifacts.AsNoTracking()
            .FirstOrDefault(a => a.RequirementId == requirementId &&
                                 a.RequirementVersion == requirementVersion &&
                                 a.PayloadHash == payloadHash);
    }

    public ApprovedDesignArtifact? GetLatestApprovedDesignArtifactByRequirement(string requirementId, int? version = null)
    {
        using var db = _dbFactory.CreateDbContext();
        var q = db.ApprovedDesignArtifacts.AsNoTracking().Where(a => a.RequirementId == requirementId);
        if (version.HasValue) q = q.Where(a => a.RequirementVersion == version.Value);
        return q.OrderByDescending(a => a.RequirementVersion).ThenByDescending(a => a.CreatedAtUtc).FirstOrDefault();
    }

    public ApprovedDesignArtifact? GetApprovedDesignArtifactByIssueKey(string issueKey)
    {
        using var db = _dbFactory.CreateDbContext();
        var link = db.RequirementJiraTickets.AsNoTracking()
            .FirstOrDefault(t => t.JiraIssueKey == issueKey);
        if (link is null) return null;
        return db.ApprovedDesignArtifacts.AsNoTracking()
            .Where(a => a.RequirementId == link.RequirementId && a.RequirementVersion == link.RequirementVersion)
            .OrderByDescending(a => a.CreatedAtUtc)
            .FirstOrDefault();
    }

    public List<ApprovedDesignArtifact> ListApprovedDesignArtifacts(string? projectId = null, int limit = 50)
    {
        using var db = _dbFactory.CreateDbContext();
        var q = db.ApprovedDesignArtifacts.AsNoTracking().AsQueryable();
        if (!string.IsNullOrWhiteSpace(projectId))
            q = q.Where(a => a.ProjectId == projectId);
        return q.OrderByDescending(a => a.CreatedAtUtc).Take(limit).ToList();
    }

    /// <summary>
    /// Persists an ApprovedDesignArtifact immutably for (RequirementId, RequirementVersion, PayloadHash).
    /// Existing records with the same composite key are returned unchanged unless upgrading from
    /// an auto-generated artifact to an explicitly pinned knowledge repository artifact.
    /// </summary>
    public ApprovedDesignArtifact SaveApprovedDesignArtifactImmutable(ApprovedDesignArtifact artifact)
    {
        _writeLock.Enter();
        try
        {
            using var db = _dbFactory.CreateDbContext();
            var existing = db.ApprovedDesignArtifacts.FirstOrDefault(a =>
                a.RequirementId == artifact.RequirementId &&
                a.RequirementVersion == artifact.RequirementVersion &&
                a.PayloadHash == artifact.PayloadHash);

            if (existing is not null)
            {
                if (existing.ArtifactSource == DesignArtifactSources.PinnedKnowledge &&
                    artifact.ArtifactSource == DesignArtifactSources.PinnedKnowledge &&
                    !string.IsNullOrWhiteSpace(existing.ArtifactBundleSha256) &&
                    !string.IsNullOrWhiteSpace(artifact.ArtifactBundleSha256) &&
                    !string.Equals(existing.ArtifactBundleSha256, artifact.ArtifactBundleSha256, StringComparison.OrdinalIgnoreCase))
                {
                    throw new InvalidOperationException(
                        $"Immutable ApprovedDesignArtifact conflict for '{existing.Id}': bundle SHA-256 '{existing.ArtifactBundleSha256}' cannot be overwritten with '{artifact.ArtifactBundleSha256}'.");
                }

                if (existing.ArtifactSource == DesignArtifactSources.GeneratedFromIntent &&
                    artifact.ArtifactSource == DesignArtifactSources.PinnedKnowledge)
                {
                    existing.TargetId = artifact.TargetId;
                    existing.ArtifactSource = artifact.ArtifactSource;
                    existing.DesignSpecJson = artifact.DesignSpecJson;
                    existing.DesignSpecSha256 = artifact.DesignSpecSha256;
                    existing.ReferenceHtml = artifact.ReferenceHtml;
                    existing.ReferenceHtmlSha256 = artifact.ReferenceHtmlSha256;
                    existing.PromptGuidance = artifact.PromptGuidance;
                    existing.KnowledgeCommit = artifact.KnowledgeCommit;
                    existing.SpecPath = artifact.SpecPath;
                    existing.ReferencePath = artifact.ReferencePath;
                    existing.DesignVersion = artifact.DesignVersion;
                    existing.ManifestPath = artifact.ManifestPath;
                    existing.ManifestSha256 = artifact.ManifestSha256;
                    existing.ArtifactBundleSha256 = artifact.ArtifactBundleSha256;
                    existing.ManifestJson = artifact.ManifestJson;
                    existing.TaskBindingsJson = artifact.TaskBindingsJson;
                    existing.AssetCount = artifact.AssetCount;
                    existing.TotalAssetBytes = artifact.TotalAssetBytes;
                    existing.HasImageAssets = artifact.HasImageAssets;
                    existing.HasHtmlPrototype = artifact.HasHtmlPrototype;
                    existing.LocalCacheRelativeDir = artifact.LocalCacheRelativeDir;
                    db.SaveChanges();
                }
                else if (string.IsNullOrWhiteSpace(existing.ManifestJson) && !string.IsNullOrWhiteSpace(artifact.ManifestJson))
                {
                    existing.DesignVersion = artifact.DesignVersion;
                    existing.ManifestPath = artifact.ManifestPath;
                    existing.ManifestSha256 = artifact.ManifestSha256;
                    existing.ArtifactBundleSha256 = artifact.ArtifactBundleSha256;
                    existing.ManifestJson = artifact.ManifestJson;
                    existing.TaskBindingsJson = artifact.TaskBindingsJson;
                    existing.AssetCount = artifact.AssetCount;
                    existing.TotalAssetBytes = artifact.TotalAssetBytes;
                    existing.HasImageAssets = artifact.HasImageAssets;
                    existing.HasHtmlPrototype = artifact.HasHtmlPrototype;
                    existing.LocalCacheRelativeDir = artifact.LocalCacheRelativeDir;
                    db.SaveChanges();
                }
                return existing;
            }

            if (string.IsNullOrWhiteSpace(artifact.Id))
            {
                var shortHash = artifact.PayloadHash.Length >= 8 ? artifact.PayloadHash[..8] : artifact.PayloadHash;
                artifact.Id = $"DES-{artifact.RequirementId}-v{artifact.RequirementVersion}-{shortHash}";
            }
            if (string.IsNullOrWhiteSpace(artifact.CreatedAtUtc))
                artifact.CreatedAtUtc = DateTimeOffset.UtcNow.ToString("O");

            db.ApprovedDesignArtifacts.Add(artifact);
            db.SaveChanges();
            return artifact;
        }
        finally { _writeLock.Exit(); }
    }

    private static string NormalizeResolutionStatus(string? status) =>
        status?.Trim().ToUpperInvariant() switch
        {
            "RESOLVED" or "RESOLVED_VERIFIED" or "RESOLVEDVERIFIED" or "FIXED" or "VERIFIED" => ReviewFindingStatuses.ResolvedVerified,
            "WAIVED" => ReviewFindingStatuses.Waived,
            "FIX_CLAIMED" or "FIXCLAIMED" => ReviewFindingStatuses.FixClaimed,
            _ => ReviewFindingStatuses.StillFailing
        };
}
