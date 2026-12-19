using System.Text.Json;
using FactoryCentral.Application.Contracts;
using FactoryCentral.Domain.Execution;

namespace FactoryCentral.Infrastructure.ControlCenter;

public sealed partial class ControlCenterStore
{
    public void SaveTaskDelivery(TaskDelivery delivery)
    {
        _writeLock.Enter();
        try
        {
            using var db = _dbFactory.CreateDbContext();
            var existing = db.TaskDeliveries.FirstOrDefault(d => d.TaskId == delivery.TaskId);
            if (existing is null) db.TaskDeliveries.Add(delivery);
            else
            {
                existing.CommitSha = delivery.CommitSha;
                existing.RemoteCommitSha = delivery.RemoteCommitSha;
                existing.PrUrl = delivery.PrUrl;
                existing.PrNumber = delivery.PrNumber;
            }
            db.SaveChanges();
        }
        finally { _writeLock.Exit(); }
    }

    public TaskDelivery? GetTaskDelivery(string taskId, string? issueKey)
    {
        using var db = _dbFactory.CreateDbContext();
        if (!string.IsNullOrWhiteSpace(taskId))
        {
            var byId = db.TaskDeliveries.FirstOrDefault(d => d.TaskId == taskId);
            if (byId is not null) return byId;
        }
        if (!string.IsNullOrWhiteSpace(issueKey))
            return db.TaskDeliveries.FirstOrDefault(d => d.IssueKey == issueKey);
        return null;
    }

    public List<TaskDelivery> PendingMergeDeliveries()
    {
        using var db = _dbFactory.CreateDbContext();
        return db.TaskDeliveries.Where(d => d.MergedAt == null && d.ClosedWithoutMergeAt == null).ToList();
    }

    public bool MarkDeliveryMerged(string taskId, string? mergedAt = null, string? mergeCommitSha = null)
    {
        var ts = mergedAt ?? Timestamp(DateTimeOffset.UtcNow);
        bool queueChanged;
        _writeLock.Enter();
        try
        {
            using var db = _dbFactory.CreateDbContext();
            var d = db.TaskDeliveries.FirstOrDefault(x => x.TaskId == taskId);
            if (d is null) return false;
            d.MergedAt ??= ts;
            if (!string.IsNullOrWhiteSpace(mergeCommitSha) && string.IsNullOrWhiteSpace(d.MergeCommitSha))
                d.MergeCommitSha = mergeCommitSha.Trim().ToLowerInvariant();
            queueChanged = CleanupDeliveryQueueAndConflictsLocked(
                db, taskId, ts, "Resolved",
                $"[{ts}] PR #{d.PrNumber} merged; cancelling obsolete pending/recovery execution.");
            if (!string.IsNullOrWhiteSpace(d.IssueKey))
            {
                var hasActiveDeployment = db.DeploymentConfigurations
                    .Any(c => c.ProjectId == d.RepositoryId && (c.TargetAuthorized || c.AutoDeploy || c.Status == "Running"));
                if (hasActiveDeployment)
                {
                    d.PipelineStage = PipelineStages.ReadyForMerge;
                    UpsertJiraDependencyStateInDb(db, d.IssueKey, "In Progress", ["ai-awaiting-deploy"], true, true, null, null, ts);
                }
                else
                {
                    d.PipelineStage = PipelineStages.DeployedAndVerified;
                    d.DeployedVerifiedAt ??= ts;
                    d.DeployedCommitSha ??= d.MergeCommitSha ?? d.RemoteCommitSha;
                    UpsertJiraDependencyStateInDb(db, d.IssueKey, "Done", ["ai-done"], true, true, null, null, ts);
                    if (RefreshQueuedDependenciesInDb(db) > 0)
                        queueChanged = true;
                }
            }
            db.SaveChanges();
        }
        finally { _writeLock.Exit(); }

        if (queueChanged) QueueChanged?.Invoke();
        return true;
    }

    public void MarkDeliveryClosedWithoutMerge(string taskId)
    {
        var ts = Timestamp(DateTimeOffset.UtcNow);
        bool queueChanged;
        _writeLock.Enter();
        try
        {
            using var db = _dbFactory.CreateDbContext();
            var d = db.TaskDeliveries.FirstOrDefault(x => x.TaskId == taskId);
            if (d is null) return;
            d.ClosedWithoutMergeAt ??= ts;
            queueChanged = CleanupDeliveryQueueAndConflictsLocked(
                db, taskId, ts, "Closed",
                $"[{ts}] PR #{d.PrNumber} closed without merge; cancelling obsolete pending/recovery execution.");
            db.SaveChanges();
        }
        finally { _writeLock.Exit(); }

        if (queueChanged) QueueChanged?.Invoke();
    }

    public int CleanupCompletedDeliveryExecutions()
    {
        var ts = Timestamp(DateTimeOffset.UtcNow);
        var cleaned = 0;
        _writeLock.Enter();
        try
        {
            using var db = _dbFactory.CreateDbContext();
            var completedDeliveries = db.TaskDeliveries
                .Where(d => d.MergedAt != null || d.ClosedWithoutMergeAt != null)
                .Select(d => new { d.TaskId, d.PrNumber, IsMerged = d.MergedAt != null })
                .ToList();
            if (completedDeliveries.Count == 0) return 0;

            foreach (var d in completedDeliveries)
            {
                var status = d.IsMerged ? "Resolved" : "Closed";
                var msg = d.IsMerged
                    ? $"[{ts}] PR #{d.PrNumber} already merged; cancelling obsolete pending/recovery execution."
                    : $"[{ts}] PR #{d.PrNumber} already closed without merge; cancelling obsolete pending/recovery execution.";
                if (CleanupDeliveryQueueAndConflictsLocked(db, d.TaskId, ts, status, msg))
                    cleaned++;
            }

            if (cleaned > 0)
                db.SaveChanges();
        }
        finally { _writeLock.Exit(); }

        if (cleaned > 0) QueueChanged?.Invoke();
        return cleaned;
    }

    private static bool CleanupDeliveryQueueAndConflictsLocked(
        FactoryCentral.Infrastructure.Persistence.FactoryCentralDbContext db,
        string taskId,
        string ts,
        string resolvedConflictStatus,
        string logNote)
    {
        var changed = false;
        var staleExecs = db.TaskExecutions
            .Where(e => e.TaskId == taskId && (e.Status == "Queued" || e.Status == "Recovery Required"))
            .ToList();
        foreach (var ex in staleExecs)
        {
            ex.Status = "Cancelled";
            ex.Stage = "cancelled";
            ex.FinishedAt ??= ts;
            ex.UpdatedAt = ts;
            ex.ErrorMessage = null;
            ex.Logs += $"\n{logNote}";
            changed = true;
        }

        var openConflicts = db.PrConflicts
            .Where(c => c.TaskId == taskId && c.Status != "Resolved" && c.Status != "Closed")
            .ToList();
        foreach (var c in openConflicts)
        {
            c.Status = resolvedConflictStatus;
            c.JiraSyncedAt ??= ts;
            c.UpdatedAt = ts;
            changed = true;
        }

        return changed;
    }

    public void UpdateDeliveryCommits(string taskId, string commitSha, string remoteCommitSha)
    {
        var now = Timestamp(DateTimeOffset.UtcNow);
        _writeLock.Enter();
        try
        {
            using var db = _dbFactory.CreateDbContext();
            var d = db.TaskDeliveries.FirstOrDefault(x => x.TaskId == taskId);
            if (d is not null)
            {
                d.CommitSha = commitSha;
                d.RemoteCommitSha = remoteCommitSha;
            }
            var staleReviews = db.PrReviews.Where(r => r.TaskId == taskId && r.Status == "Reviewed" && r.HeadSha != remoteCommitSha).ToList();
            foreach (var r in staleReviews) { r.Status = "Stale"; r.UpdatedAt = now; }
            var staleGates = db.QualityGateRuns.Where(g => g.TaskId == taskId && !g.IsStale && g.HeadSha != remoteCommitSha).ToList();
            foreach (var g in staleGates) { g.IsStale = true; g.StaleReason = $"Superseded by new commit {remoteCommitSha}."; g.UpdatedAtUtc = now; }
            var staleVqa = db.VisualQaRuns.Where(v => v.TaskId == taskId && !v.IsStale && v.HeadSha != remoteCommitSha).ToList();
            foreach (var v in staleVqa) { v.IsStale = true; v.Status = "Stale"; v.StaleReason = $"Superseded by new commit {remoteCommitSha}."; v.UpdatedAtUtc = now; }
            db.SaveChanges();
        }
        finally { _writeLock.Exit(); }
    }

    // =========================================================================
    // PR Reviews
    // =========================================================================

    public (PrReview? Review, TaskExecution? Execution, bool Created, string Message) SubmitPrReview(
        TaskDelivery delivery, string baseBranch, string headSha, string? baseSha,
        string prUrl, string provider, int timeoutSeconds)
    {
        var now = Timestamp(DateTimeOffset.UtcNow);
        _writeLock.Enter();
        try
        {
            using var db = _dbFactory.CreateDbContext();
            var blocked = db.TaskExecutions
                .Where(e => e.TaskId == delivery.TaskId && e.ExecutionType == "pr_review" && e.ProviderFailure != null &&
                            e.Status != "PR Created" && e.Status != "PR Updated" && e.Status != "Reviewed")
                .OrderByDescending(e => e.CreatedAt).FirstOrDefault();
            if (blocked is not null)
                return (null, blocked, false, "Retry this job on its worker after resolving provider access.");

            var existingReview = db.PrReviews.FirstOrDefault(r => r.TaskId == delivery.TaskId && r.HeadSha == headSha);
            var sameBase = string.IsNullOrWhiteSpace(baseSha) || string.Equals(existingReview?.BaseSha, baseSha, StringComparison.OrdinalIgnoreCase);

            var queuedMoved = db.TaskExecutions.Where(e => e.TaskId == delivery.TaskId && e.ExecutionType == "pr_review" && e.Status == "Queued" &&
                (e.ExpectedHeadSha != headSha || (baseSha != null && e.BaseSha != baseSha))).ToList();
            foreach (var q in queuedMoved)
            {
                q.Status = "Cancelled"; q.Stage = "stale"; q.ErrorMessage = "PR SHA changed"; q.UpdatedAt = now; q.FinishedAt = now;
                q.Logs += $"\n[{now}] Superseded by a new PR revision.";
                var relRev = db.PrReviews.FirstOrDefault(r => r.ExecutionId == q.ExecutionId);
                if (relRev is not null) { relRev.Status = "Stale"; relRev.UpdatedAt = now; }
            }
            var oldReviews = db.PrReviews.Where(r => r.TaskId == delivery.TaskId && r.Status == "Reviewed" &&
                (r.HeadSha != headSha || (baseSha != null && r.BaseSha != baseSha))).ToList();
            foreach (var r in oldReviews) { r.Status = "Stale"; r.UpdatedAt = now; }

            if (existingReview is not null && sameBase && existingReview.Status is "Queued" or "Reviewing" or "Reviewed")
            {
                var exExec = existingReview.ExecutionId is null ? null
                    : db.TaskExecutions.FirstOrDefault(e => e.ExecutionId == existingReview.ExecutionId);
                db.SaveChanges();
                return (existingReview, exExec, false,
                    $"PR #{delivery.PrNumber} ({delivery.IssueKey}) at {headSha[..Math.Min(8, headSha.Length)]} already has review status '{existingReview.Status}'.");
            }

            var active = db.TaskExecutions.FirstOrDefault(e => e.TaskId == delivery.TaskId &&
                (e.Status == "Queued" || e.Status == "Preparing" || e.Status == "Coding" ||
                 e.Status == "Verifying" || e.Status == "Delivering" || e.Status == "Recovery Required"));
            if (active is not null)
            {
                db.SaveChanges();
                return (existingReview, active, false, $"Execution {active.ExecutionId} for {delivery.IssueKey} is already {active.Status}.");
            }

            var executionId = Guid.NewGuid().ToString("N");
            var reviewId = existingReview?.Id ?? Guid.NewGuid().ToString("N");
            var exec = new TaskExecution
            {
                ExecutionId = executionId,
                TaskId = delivery.TaskId,
                IssueKey = delivery.IssueKey,
                RepositoryId = delivery.RepositoryId,
                Provider = provider,
                TimeoutSeconds = timeoutSeconds,
                Status = "Queued",
                Stage = "waiting_for_worker",
                Branch = delivery.Branch,
                PrUrl = prUrl,
                PrNumber = delivery.PrNumber,
                Logs = $"[{now}] Queued AI PR review for {delivery.IssueKey} PR #{delivery.PrNumber} (head {headSha[..Math.Min(8, headSha.Length)]}).",
                CreatedAt = now,
                UpdatedAt = now,
                ExecutionType = "pr_review",
                BaseBranch = baseBranch,
                ExpectedHeadSha = headSha,
                BaseSha = baseSha
            };
            db.TaskExecutions.Add(exec);

            PrReview rev;
            if (existingReview is null)
            {
                rev = new PrReview
                {
                    Id = reviewId,
                    TaskId = delivery.TaskId,
                    IssueKey = delivery.IssueKey,
                    RepositoryId = delivery.RepositoryId,
                    PrNumber = delivery.PrNumber,
                    PrUrl = prUrl,
                    Branch = delivery.Branch,
                    BaseBranch = baseBranch,
                    HeadSha = headSha,
                    BaseSha = baseSha,
                    Status = "Queued",
                    ExecutionId = executionId,
                    CreatedAt = now,
                    UpdatedAt = now
                };
                db.PrReviews.Add(rev);
            }
            else
            {
                rev = existingReview;
                rev.Status = "Queued";
                if (baseSha is not null) rev.BaseSha = baseSha;
                rev.Verdict = null;
                rev.ReviewComment = null;
                rev.WorkerName = null;
                rev.ExecutionId = executionId;
                rev.GitHubCommentedAt = null;
                rev.JiraSyncedAt = null;
                rev.UpdatedAt = now;
            }
            db.SaveChanges();
            QueueChanged?.Invoke();
            return (rev, exec, true, $"Queued AI review for {delivery.IssueKey} PR #{delivery.PrNumber}.");
        }
        finally { _writeLock.Exit(); }
    }

    public void UpdatePrReviewStatus(string executionId, string status, string? workerName = null,
        string? verdict = null, string? reviewComment = null, bool markGitHubCommented = false)
    {
        var now = Timestamp(DateTimeOffset.UtcNow);
        _writeLock.Enter();
        try
        {
            using var db = _dbFactory.CreateDbContext();
            var rev = db.PrReviews.FirstOrDefault(r => r.ExecutionId == executionId);
            if (rev is null) return;
            rev.Status = status;
            if (workerName is not null) rev.WorkerName = workerName;
            if (verdict is not null) rev.Verdict = verdict;
            if (reviewComment is not null) rev.ReviewComment = reviewComment;
            if (markGitHubCommented) rev.GitHubCommentedAt ??= now;
            rev.UpdatedAt = now;
            db.SaveChanges();
        }
        finally { _writeLock.Exit(); }
    }

    public List<PrReview> ListPrReviews()
    {
        using var db = _dbFactory.CreateDbContext();
        return db.PrReviews.OrderByDescending(r => r.UpdatedAt).ToList();
    }

    public List<PrReview> PendingReviewJiraSync()
    {
        using var db = _dbFactory.CreateDbContext();
        return db.PrReviews.Where(r => r.Status == "Reviewed" && r.JiraSyncedAt == null)
            .OrderBy(r => r.UpdatedAt).Take(50).ToList();
    }

    public bool MarkReviewJiraSynced(string id)
    {
        var now = Timestamp(DateTimeOffset.UtcNow);
        _writeLock.Enter();
        try
        {
            using var db = _dbFactory.CreateDbContext();
            var rev = db.PrReviews.FirstOrDefault(r => r.Id == id);
            if (rev is null) return false;
            rev.JiraSyncedAt ??= now;
            rev.UpdatedAt = now;
            db.SaveChanges();
            return true;
        }
        finally { _writeLock.Exit(); }
    }

    public (PrReview? Review, TaskExecution? Execution, bool Created, string Message) SubmitReviewFix(
        string issueKey, string provider, string? verification, int timeoutSeconds,
        bool approveWithoutChecks, int maxReviewFixCycles = 5)
    {
        var now = Timestamp(DateTimeOffset.UtcNow);
        _writeLock.Enter();
        try
        {
            using var db = _dbFactory.CreateDbContext();
            var review = db.PrReviews.Where(r => r.IssueKey == issueKey).OrderByDescending(r => r.UpdatedAt).FirstOrDefault();
            if (review is null) return (null, null, false, $"No AI review record found for {issueKey}.");

            var blocked = db.TaskExecutions
                .Where(e => e.TaskId == review.TaskId && e.ExecutionType == "review_fix" && e.ProviderFailure != null &&
                            e.Status != "PR Created" && e.Status != "PR Updated" && e.Status != "Reviewed")
                .OrderByDescending(e => e.CreatedAt).FirstOrDefault();
            if (blocked is not null)
                return (review, blocked, false, "Retry this job on its worker after resolving provider access.");

            if (review.Verdict != "need-fix")
                return (review, null, false, $"Latest review for {issueKey} has verdict '{review.Verdict ?? "pending"}', not 'need-fix'.");

            if (review.FixExecutionId is not null)
            {
                var exFix = db.TaskExecutions.FirstOrDefault(e => e.ExecutionId == review.FixExecutionId);
                if (exFix is not null && exFix.Status is "Queued" or "Preparing" or "Coding" or "Verifying" or "Delivering" or "PR Updated" or "Recovery Required")
                    return (review, exFix, false, $"Fix execution {exFix.ExecutionId} for {issueKey} is already {exFix.Status}.");
            }

            var active = db.TaskExecutions.FirstOrDefault(e => e.TaskId == review.TaskId &&
                (e.Status == "Queued" || e.Status == "Preparing" || e.Status == "Coding" ||
                 e.Status == "Verifying" || e.Status == "Delivering" || e.Status == "Recovery Required"));
            if (active is not null)
                return (review, active, false, $"Execution {active.ExecutionId} for {issueKey} is already {active.Status}.");

            var fixCount = db.PrReviews.Count(r => r.TaskId == review.TaskId && r.FixExecutionId != null);
            var totalFixExecs = db.TaskExecutions.Count(e => e.TaskId == review.TaskId && e.ExecutionType == "review_fix");
            if (fixCount >= maxReviewFixCycles || totalFixExecs >= maxReviewFixCycles * 3)
            {
                var reason = $"{issueKey} reached the maximum of {maxReviewFixCycles} automatic review-fix cycles.";
                var delBlocked = db.TaskDeliveries.FirstOrDefault(d => d.TaskId == review.TaskId);
                if (delBlocked is not null)
                {
                    delBlocked.PipelineStage = PipelineStages.Blocked;
                    delBlocked.BlockedReason = reason;
                    delBlocked.RetryCount = fixCount;
                }
                SetTaskLifecycle(review.TaskId, "Blocked", "ai-blocked", reason: reason,
                    prUrl: review.PrUrl, commentBody: $"Autonomous correction loop exhausted ({fixCount}/{maxReviewFixCycles} cycles) and marked BLOCKED: {reason}");
                return (review, null, false, reason);
            }

            var executionId = Guid.NewGuid().ToString("N");
            var exec = new TaskExecution
            {
                ExecutionId = executionId,
                TaskId = review.TaskId,
                IssueKey = review.IssueKey,
                RepositoryId = review.RepositoryId,
                Provider = provider,
                Verification = verification,
                TimeoutSeconds = timeoutSeconds,
                ApproveWithoutChecks = approveWithoutChecks,
                Status = "Queued",
                Stage = "waiting_for_worker",
                Branch = review.Branch,
                PrUrl = review.PrUrl,
                PrNumber = review.PrNumber,
                Logs = $"[{now}] Queued review-fix execution for {issueKey} PR #{review.PrNumber}.",
                CreatedAt = now,
                UpdatedAt = now,
                ExecutionType = "review_fix",
                BaseBranch = review.BaseBranch,
                ExpectedHeadSha = review.HeadSha,
                BaseSha = review.BaseSha
            };
            db.TaskExecutions.Add(exec);
            review.FixStatus = "Queued";
            review.FixExecutionId = executionId;
            review.FixSyncedAt = null;
            review.UpdatedAt = now;
            var del = db.TaskDeliveries.FirstOrDefault(d => d.TaskId == review.TaskId);
            if (del is not null)
            {
                del.RetryCount = Math.Max(del.RetryCount + 1, fixCount + 1);
                del.PipelineStage = PipelineStages.Fixing;
            }
            db.SaveChanges();
            QueueChanged?.Invoke();
            return (review, exec, true, $"Queued review fix for {issueKey} PR #{review.PrNumber}.");
        }
        finally { _writeLock.Exit(); }
    }

    public PrReview? GetReviewByFixExecution(string fixExecutionId)
    {
        using var db = _dbFactory.CreateDbContext();
        return db.PrReviews.FirstOrDefault(r => r.FixExecutionId == fixExecutionId);
    }

    public void UpdateReviewFixStatus(string fixExecutionId, string fixStatus)
    {
        var now = Timestamp(DateTimeOffset.UtcNow);
        _writeLock.Enter();
        try
        {
            using var db = _dbFactory.CreateDbContext();
            var rev = db.PrReviews.FirstOrDefault(r => r.FixExecutionId == fixExecutionId);
            if (rev is not null) { rev.FixStatus = fixStatus; rev.UpdatedAt = now; db.SaveChanges(); }
        }
        finally { _writeLock.Exit(); }
    }

    public void MarkReviewForReReview(string fixExecutionId)
    {
        var now = Timestamp(DateTimeOffset.UtcNow);
        _writeLock.Enter();
        try
        {
            using var db = _dbFactory.CreateDbContext();
            var rev = db.PrReviews.FirstOrDefault(r => r.FixExecutionId == fixExecutionId);
            if (rev is not null)
            {
                rev.FixStatus = "PR Updated";
                rev.Status = "Stale";
                rev.UpdatedAt = now;
                db.SaveChanges();
            }
        }
        finally { _writeLock.Exit(); }
    }

    public List<PrReview> PendingReviewFixSync()
    {
        using var db = _dbFactory.CreateDbContext();
        return db.PrReviews.Where(r => r.FixStatus == "PR Updated" && r.FixSyncedAt == null)
            .OrderBy(r => r.UpdatedAt).Take(50).ToList();
    }

    public bool MarkReviewFixSynced(string id)
    {
        var now = Timestamp(DateTimeOffset.UtcNow);
        _writeLock.Enter();
        try
        {
            using var db = _dbFactory.CreateDbContext();
            var rev = db.PrReviews.FirstOrDefault(r => r.Id == id);
            if (rev is null) return false;
            rev.FixSyncedAt ??= now;
            rev.UpdatedAt = now;
            db.SaveChanges();
            return true;
        }
        finally { _writeLock.Exit(); }
    }

    // =========================================================================
    // PR Conflicts
    // =========================================================================

    public PrConflict UpsertDetectedConflict(TaskDelivery delivery, string baseBranch, string headSha, string baseSha, string prUrl)
    {
        var now = Timestamp(DateTimeOffset.UtcNow);
        _writeLock.Enter();
        try
        {
            using var db = _dbFactory.CreateDbContext();
            var existing = db.PrConflicts.FirstOrDefault(c => c.TaskId == delivery.TaskId && c.PrNumber == delivery.PrNumber);
            if (existing is null)
            {
                existing = new PrConflict
                {
                    Id = Guid.NewGuid().ToString("N"),
                    TaskId = delivery.TaskId,
                    IssueKey = delivery.IssueKey,
                    RepositoryId = delivery.RepositoryId,
                    PrNumber = delivery.PrNumber,
                    PrUrl = prUrl,
                    Branch = delivery.Branch,
                    BaseBranch = baseBranch,
                    HeadSha = headSha,
                    BaseSha = baseSha,
                    Status = "MergeConflictDetected",
                    AttemptCount = 0,
                    ConflictingFilesJson = "[]",
                    CreatedAt = now,
                    UpdatedAt = now
                };
                db.PrConflicts.Add(existing);
            }
            else if (existing.Status is not ("WaitingForWorker" or "ResolvingConflict" or "Verifying" or "NeedsHumanReview"))
            {
                var shasChanged = existing.HeadSha != headSha || existing.BaseSha != baseSha;
                if (shasChanged || existing.Status == "PRUpdated")
                {
                    existing.PrUrl = prUrl;
                    existing.BaseBranch = baseBranch;
                    existing.HeadSha = headSha;
                    existing.BaseSha = baseSha;
                    existing.Status = "MergeConflictDetected";
                    // Reset attempts only when a new commit/base SHA is detected; preserve AttemptCount
                    // when re-opening a PRUpdated record under cached GitHub SHAs so maxConflictAttempts still caps loops.
                    if (shasChanged) existing.AttemptCount = 0;
                    existing.ExecutionId = null;
                    existing.ErrorMessage = null;
                    existing.JiraSyncedAt = null;
                    existing.UpdatedAt = now;
                }
            }
            db.SaveChanges();
            return existing;
        }
        finally { _writeLock.Exit(); }
    }

    public List<PrConflict> ListConflicts()
    {
        using var db = _dbFactory.CreateDbContext();
        return db.PrConflicts.OrderByDescending(c => c.UpdatedAt).ToList();
    }

    public (TaskExecution? Execution, bool Created, string Message) SubmitConflictResolution(
        string taskId, string provider, string? verification, int timeoutSeconds,
        bool approveWithoutChecks, int maxConflictAttempts = 2)
    {
        var now = Timestamp(DateTimeOffset.UtcNow);
        _writeLock.Enter();
        try
        {
            using var db = _dbFactory.CreateDbContext();
            var conflict = db.PrConflicts.Where(c => c.TaskId == taskId).OrderByDescending(c => c.UpdatedAt).FirstOrDefault();
            if (conflict is null) return (null, false, $"No PR conflict record found for task {taskId}.");

            var blocked = db.TaskExecutions
                .Where(e => e.TaskId == taskId && e.ExecutionType == "conflict_resolution" && e.ProviderFailure != null &&
                            e.Status != "PR Created" && e.Status != "PR Updated" && e.Status != "Reviewed")
                .OrderByDescending(e => e.CreatedAt).FirstOrDefault();
            if (blocked is not null)
                return (blocked, false, "Retry this job on its worker after resolving provider access.");

            if (conflict.Status == "NeedsHumanReview")
                return (null, false, $"PR #{conflict.PrNumber} ({conflict.IssueKey}) requires human review after {conflict.AttemptCount} attempt(s).");
            if (conflict.Status == "PRUpdated")
                return (null, false, $"PR #{conflict.PrNumber} ({conflict.IssueKey}) was already updated.");

            if (conflict.AttemptCount >= maxConflictAttempts)
            {
                conflict.Status = "NeedsHumanReview";
                conflict.ErrorMessage ??= $"Exceeded maximum {maxConflictAttempts} automatic resolution attempts.";
                conflict.UpdatedAt = now;
                db.SaveChanges();
                SetTaskLifecycle(conflict.TaskId, "Blocked", "ai-human-required",
                    reason: $"PR #{conflict.PrNumber} reached the maximum of {maxConflictAttempts} conflict resolution attempts.",
                    prUrl: conflict.PrUrl,
                    commentBody: $"PR #{conflict.PrNumber} conflict resolution requires human review.");
                return (null, false, $"PR #{conflict.PrNumber} reached the maximum of {maxConflictAttempts} automatic attempts and is marked NeedsHumanReview.");
            }

            var active = db.TaskExecutions.FirstOrDefault(e => e.TaskId == taskId &&
                (e.Status == "Queued" || e.Status == "Preparing" || e.Status == "Coding" ||
                 e.Status == "Verifying" || e.Status == "Delivering" || e.Status == "Recovery Required"));
            if (active is not null)
                return (active, false, $"Execution {active.ExecutionId} for {conflict.IssueKey} is already {active.Status}.");

            if (conflict.Status != "MergeConflictDetected")
                return (null, false, $"Conflict for {conflict.IssueKey} is currently '{conflict.Status}'.");

            var nextAttempt = conflict.AttemptCount + 1;
            var executionId = Guid.NewGuid().ToString("N");
            var exec = new TaskExecution
            {
                ExecutionId = executionId,
                TaskId = taskId,
                IssueKey = conflict.IssueKey,
                RepositoryId = conflict.RepositoryId,
                Provider = provider,
                Verification = verification,
                TimeoutSeconds = timeoutSeconds,
                ApproveWithoutChecks = approveWithoutChecks,
                Status = "Queued",
                Stage = "waiting_for_worker",
                Branch = conflict.Branch,
                PrUrl = conflict.PrUrl,
                PrNumber = conflict.PrNumber,
                Logs = $"[{now}] Queued conflict resolution attempt {nextAttempt}/{maxConflictAttempts} for {conflict.IssueKey} PR #{conflict.PrNumber}.",
                CreatedAt = now,
                UpdatedAt = now,
                ExecutionType = "conflict_resolution",
                BaseBranch = conflict.BaseBranch,
                ExpectedHeadSha = conflict.HeadSha,
                BaseSha = conflict.BaseSha,
                AttemptCount = nextAttempt
            };
            db.TaskExecutions.Add(exec);

            conflict.Status = "WaitingForWorker";
            conflict.AttemptCount = nextAttempt;
            conflict.ExecutionId = executionId;
            conflict.ErrorMessage = null;
            conflict.JiraSyncedAt = null;
            conflict.UpdatedAt = now;
            var task = db.JiraTasks.FirstOrDefault(t => t.Id == taskId);
            if (task is not null) task.ProcessingStatus = "WaitingForWorker";
            db.SaveChanges();
            QueueChanged?.Invoke();
            return (exec, true, $"Queued conflict resolution attempt {nextAttempt}/{maxConflictAttempts} for {conflict.IssueKey} PR #{conflict.PrNumber}.");
        }
        finally { _writeLock.Exit(); }
    }

    public void UpdateConflictStatus(string taskId, string status, string[]? conflictingFiles = null,
        string? errorMessage = null, string? newHeadSha = null)
    {
        var now = Timestamp(DateTimeOffset.UtcNow);
        _writeLock.Enter();
        try
        {
            using var db = _dbFactory.CreateDbContext();
            var c = db.PrConflicts.FirstOrDefault(x => x.TaskId == taskId);
            if (c is null) return;
            c.Status = status;
            if (conflictingFiles is not null) c.ConflictingFilesJson = JsonSerializer.Serialize(conflictingFiles, FactoryJson.Options);
            c.ErrorMessage = errorMessage;
            if (newHeadSha is not null) c.HeadSha = newHeadSha;
            c.UpdatedAt = now;
            db.SaveChanges();
        }
        finally { _writeLock.Exit(); }
    }

    public List<PrConflict> PendingConflictJiraSync()
    {
        using var db = _dbFactory.CreateDbContext();
        return db.PrConflicts.Where(c => (c.Status == "PRUpdated" || c.Status == "NeedsHumanReview") && c.JiraSyncedAt == null)
            .OrderBy(c => c.UpdatedAt).Take(50).ToList();
    }

    public bool MarkConflictJiraSynced(string taskId)
    {
        var now = Timestamp(DateTimeOffset.UtcNow);
        _writeLock.Enter();
        try
        {
            using var db = _dbFactory.CreateDbContext();
            var items = db.PrConflicts.Where(c => c.TaskId == taskId).ToList();
            if (items.Count == 0) return false;
            foreach (var c in items) { c.JiraSyncedAt ??= now; c.UpdatedAt = now; }
            db.SaveChanges();
            return true;
        }
        finally { _writeLock.Exit(); }
    }
}
