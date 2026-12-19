using FactoryCentral.Domain.Execution;
using Microsoft.EntityFrameworkCore;

namespace FactoryCentral.Infrastructure.ControlCenter;

public sealed record PrAuditEventDto(
    long Id,
    string Timestamp,
    string Level,
    string Outcome,
    string Message,
    bool Success);

public sealed record PrDeliveryLifecycleDto(
    string TaskId,
    string IssueKey,
    Guid RepositoryId,
    string? RepositoryName,
    string Branch,
    int PrNumber,
    string PrUrl,
    string CommitSha,
    string RemoteCommitSha,
    string PrStatus,
    string? ReviewVerdict,
    int ReviewCount,
    int FixCount,
    int ConflictAttemptCount,
    string? LatestReviewComment,
    string? LatestWorkerName,
    string? FixStatus,
    string? ConflictStatus,
    string CreatedAt,
    string? MergedAt,
    string? ClosedWithoutMergeAt,
    string UpdatedAt,
    List<PrAuditEventDto> AuditEvents,
    string? PipelineStage = null,
    string? LatestGateDecision = null,
    int RetryCount = 0,
    int MaxRetryLimit = 4,
    string? BlockedReason = null,
    string? DeployedVerifiedAt = null);

public sealed record QueueLifecycleMetadataDto(
    Dictionary<string, string> ReviewVerdicts,
    Dictionary<string, string> DeliveryStatuses);

public sealed partial class ControlCenterStore
{
    private static readonly HashSet<string> ActivePrExecutionStatuses = new(StringComparer.OrdinalIgnoreCase)
    {
        "Queued", "Preparing", "Coding", "Verifying", "Delivering"
    };

    public QueueLifecycleMetadataDto GetQueueLifecycleMetadata()
    {
        using var db = _dbFactory.CreateDbContext();
        var deliveries = db.TaskDeliveries.AsNoTracking().ToList();
        var reviews = db.PrReviews.AsNoTracking().ToList();
        var conflicts = db.PrConflicts.AsNoTracking().ToList();
        var activeExecs = db.TaskExecutions.AsNoTracking()
            .Where(e => ActivePrExecutionStatuses.Contains(e.Status))
            .ToList();

        var reviewVerdicts = reviews
            .Where(r => !string.IsNullOrWhiteSpace(r.ExecutionId) && !string.IsNullOrWhiteSpace(r.Verdict))
            .GroupBy(r => r.ExecutionId!, StringComparer.Ordinal)
            .ToDictionary(
                g => g.Key,
                g => g.OrderByDescending(x => x.UpdatedAt).First().Verdict!,
                StringComparer.Ordinal);

        var reviewsByTask = reviews.GroupBy(r => r.TaskId, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.OrderByDescending(x => x.UpdatedAt).ToList(), StringComparer.Ordinal);
        var conflictsByTask = conflicts.GroupBy(c => c.TaskId, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.OrderByDescending(x => x.UpdatedAt).ToList(), StringComparer.Ordinal);
        var activeByTask = activeExecs.GroupBy(e => e.TaskId, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.ToList(), StringComparer.Ordinal);

        var deliveryStatuses = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var d in deliveries)
        {
            reviewsByTask.TryGetValue(d.TaskId, out var taskReviews);
            conflictsByTask.TryGetValue(d.TaskId, out var taskConflicts);
            activeByTask.TryGetValue(d.TaskId, out var taskActive);
            deliveryStatuses[d.TaskId] = ComputePrStatus(
                d,
                taskReviews ?? [],
                taskConflicts ?? [],
                taskActive ?? []);
        }

        return new QueueLifecycleMetadataDto(reviewVerdicts, deliveryStatuses);
    }

    public List<PrDeliveryLifecycleDto> ListPrDeliveryLifecycles(Guid? projectId = null, string? issueKey = null)
    {
        using var db = _dbFactory.CreateDbContext();
        var query = db.TaskDeliveries.AsNoTracking().AsQueryable();
        if (projectId.HasValue && projectId.Value != Guid.Empty)
        {
            query = query.Where(d => d.RepositoryId == projectId.Value);
        }
        if (!string.IsNullOrWhiteSpace(issueKey))
        {
            var normalizedKey = issueKey.Trim().ToUpperInvariant();
            query = query.Where(d => d.IssueKey == normalizedKey);
        }

        var deliveries = query
            .OrderByDescending(d => d.CreatedAt)
            .ToList();

        if (deliveries.Count == 0)
            return [];

        var taskIds = deliveries.Select(d => d.TaskId).Distinct(StringComparer.Ordinal).ToList();
        var issueKeys = deliveries.Select(d => d.IssueKey).Distinct(StringComparer.OrdinalIgnoreCase).ToList();

        var repoNames = db.Projects.AsNoTracking()
            .ToDictionary(p => p.Id, p => p.Name);

        var reviewsByTask = db.PrReviews.AsNoTracking()
            .Where(r => taskIds.Contains(r.TaskId))
            .ToList()
            .GroupBy(r => r.TaskId, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.OrderByDescending(x => x.UpdatedAt).ToList(), StringComparer.Ordinal);

        var conflictsByTask = db.PrConflicts.AsNoTracking()
            .Where(c => taskIds.Contains(c.TaskId))
            .ToList()
            .GroupBy(c => c.TaskId, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.OrderByDescending(x => x.UpdatedAt).ToList(), StringComparer.Ordinal);

        var execsByTask = db.TaskExecutions.AsNoTracking()
            .Where(e => taskIds.Contains(e.TaskId))
            .ToList()
            .GroupBy(e => e.TaskId, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.OrderByDescending(x => x.UpdatedAt).ToList(), StringComparer.Ordinal);

        var auditByIssue = db.IntakeLogs.AsNoTracking()
            .Where(l => l.IssueKey != null && issueKeys.Contains(l.IssueKey))
            .OrderByDescending(l => l.Id)
            .ToList()
            .GroupBy(l => l.IssueKey!, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(
                g => g.Key,
                g => g.Select(l => new PrAuditEventDto(l.Id, l.Timestamp, l.Level, l.Outcome, l.Message, l.Success))
                      .Take(40)
                      .ToList(),
                StringComparer.OrdinalIgnoreCase);

        var visualQaByTask = db.VisualQaRuns.AsNoTracking()
            .Where(v => taskIds.Contains(v.TaskId))
            .ToList()
            .GroupBy(v => v.TaskId, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.OrderByDescending(x => x.CreatedAtUtc).FirstOrDefault(), StringComparer.Ordinal);

        var gateRunsByTask = db.QualityGateRuns.AsNoTracking()
            .Where(g => taskIds.Contains(g.TaskId))
            .ToList()
            .GroupBy(g => g.TaskId, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.OrderByDescending(x => x.CreatedAtUtc).FirstOrDefault(), StringComparer.Ordinal);

        var result = new List<PrDeliveryLifecycleDto>(deliveries.Count);
        foreach (var d in deliveries)
        {
            reviewsByTask.TryGetValue(d.TaskId, out var taskReviews);
            conflictsByTask.TryGetValue(d.TaskId, out var taskConflicts);
            execsByTask.TryGetValue(d.TaskId, out var taskExecs);
            visualQaByTask.TryGetValue(d.TaskId, out var latestVqa);
            gateRunsByTask.TryGetValue(d.TaskId, out var latestGate);
            taskReviews ??= [];
            taskConflicts ??= [];
            taskExecs ??= [];

            var activeExecs = taskExecs.Where(e => ActivePrExecutionStatuses.Contains(e.Status)).ToList();
            var prStatus = ComputePrStatus(d, taskReviews, taskConflicts, activeExecs);
            var pipelineStage = ComputeCanonicalPipelineStage(d, taskReviews, activeExecs, latestVqa, latestGate);

            var latestReview = taskReviews.FirstOrDefault();
            var latestConflict = taskConflicts.FirstOrDefault();
            var latestExec = taskExecs.FirstOrDefault();
            var fixCount = taskExecs.Count(e => string.Equals(e.ExecutionType, "review_fix", StringComparison.OrdinalIgnoreCase));
            var conflictAttempts = taskConflicts.Sum(c => c.AttemptCount);

            var updatedAt = new[]
                {
                    d.CreatedAt,
                    d.MergedAt,
                    d.ClosedWithoutMergeAt,
                    d.DeployedVerifiedAt,
                    latestReview?.UpdatedAt,
                    latestConflict?.UpdatedAt,
                    latestExec?.UpdatedAt,
                    latestGate?.UpdatedAtUtc
                }
                .Where(s => !string.IsNullOrWhiteSpace(s))
                .OrderByDescending(s => s, StringComparer.Ordinal)
                .FirstOrDefault() ?? d.CreatedAt;

            var latestWorker = latestExec?.WorkerName ?? latestReview?.WorkerName;
            auditByIssue.TryGetValue(d.IssueKey, out var audits);

            result.Add(new PrDeliveryLifecycleDto(
                TaskId: d.TaskId,
                IssueKey: d.IssueKey,
                RepositoryId: d.RepositoryId,
                RepositoryName: repoNames.TryGetValue(d.RepositoryId, out var rName) ? rName : null,
                Branch: d.Branch,
                PrNumber: d.PrNumber,
                PrUrl: d.PrUrl,
                CommitSha: d.CommitSha,
                RemoteCommitSha: d.RemoteCommitSha,
                PrStatus: prStatus,
                ReviewVerdict: latestReview?.Verdict,
                ReviewCount: taskReviews.Count,
                FixCount: fixCount,
                ConflictAttemptCount: conflictAttempts,
                LatestReviewComment: latestReview?.ReviewComment,
                LatestWorkerName: latestWorker,
                FixStatus: latestReview?.FixStatus,
                ConflictStatus: latestConflict?.Status,
                CreatedAt: d.CreatedAt,
                MergedAt: d.MergedAt,
                ClosedWithoutMergeAt: d.ClosedWithoutMergeAt,
                UpdatedAt: updatedAt,
                AuditEvents: audits ?? [],
                PipelineStage: pipelineStage,
                LatestGateDecision: latestGate?.OverallDecision ?? d.LatestGateDecision,
                RetryCount: Math.Max(d.RetryCount, fixCount),
                MaxRetryLimit: d.MaxRetryLimit > 0 ? d.MaxRetryLimit : 4,
                BlockedReason: d.BlockedReason,
                DeployedVerifiedAt: d.DeployedVerifiedAt));
        }

        return result
            .OrderByDescending(x => x.UpdatedAt, StringComparer.Ordinal)
            .ToList();
    }

    public static string ComputePrStatus(
        TaskDelivery delivery,
        IReadOnlyList<PrReview> reviewsOrderedDesc,
        IReadOnlyList<PrConflict> conflictsOrderedDesc,
        IReadOnlyList<TaskExecution> activeExecutions)
    {
        if (!string.IsNullOrWhiteSpace(delivery.MergedAt))
            return "Merged";
        if (!string.IsNullOrWhiteSpace(delivery.ClosedWithoutMergeAt))
            return "Closed";

        if (activeExecutions.Any(e => string.Equals(e.ExecutionType, "conflict_resolution", StringComparison.OrdinalIgnoreCase)))
            return "Resolving Conflict";
        if (activeExecutions.Any(e => string.Equals(e.ExecutionType, "review_fix", StringComparison.OrdinalIgnoreCase)))
            return "Fixing";
        if (activeExecutions.Any(e => string.Equals(e.ExecutionType, "pr_review", StringComparison.OrdinalIgnoreCase)))
            return "Reviewing";

        var latestConflict = conflictsOrderedDesc.FirstOrDefault();
        if (latestConflict is not null && latestConflict.Status is not ("Resolved" or "PRUpdated"))
        {
            return string.Equals(latestConflict.Status, "Resolving", StringComparison.OrdinalIgnoreCase)
                ? "Resolving Conflict"
                : "Conflicted";
        }

        var latestReview = reviewsOrderedDesc.FirstOrDefault();
        if (latestReview is not null)
        {
            if (string.Equals(latestReview.FixStatus, "FixQueued", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(latestReview.FixStatus, "Fixing", StringComparison.OrdinalIgnoreCase))
            {
                return "Fixing";
            }

            if (string.Equals(latestReview.Status, "Pending", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(latestReview.Status, "Queued", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(latestReview.Status, "Reviewing", StringComparison.OrdinalIgnoreCase))
            {
                return "Reviewing";
            }

            if (latestReview.Status == "VerificationBlocked")
                return "Verification Blocked";

            if (string.Equals(latestReview.Status, "Reviewed", StringComparison.OrdinalIgnoreCase))
            {
                if (string.Equals(latestReview.Verdict, "ready-for-merge", StringComparison.OrdinalIgnoreCase))
                    return "Ready to Merge";
                if (string.Equals(latestReview.Verdict, "need-fix", StringComparison.OrdinalIgnoreCase))
                    return "Need Fix";
                if (string.Equals(latestReview.Verdict, "conflicted", StringComparison.OrdinalIgnoreCase))
                    return "Conflicted";
                return "Reviewed";
            }

            if (string.Equals(latestReview.Status, "Stale", StringComparison.OrdinalIgnoreCase) &&
                string.Equals(latestReview.FixStatus, "PR Updated", StringComparison.OrdinalIgnoreCase))
            {
                return "Reviewing";
            }
        }

        return "PR Created";
    }

    public static string ComputeCanonicalPipelineStage(
        TaskDelivery delivery,
        IReadOnlyList<PrReview> reviewsOrderedDesc,
        IReadOnlyList<TaskExecution> activeExecutions,
        VisualQaRun? latestVisualQa,
        QualityGateRun? latestGate)
    {
        if (!string.IsNullOrWhiteSpace(delivery.DeployedVerifiedAt))
            return PipelineStages.DeployedAndVerified;
        if (string.Equals(delivery.PipelineStage, PipelineStages.Blocked, StringComparison.OrdinalIgnoreCase))
            return PipelineStages.Blocked;
        if (activeExecutions.Any(e => string.Equals(e.ExecutionType, "review_fix", StringComparison.OrdinalIgnoreCase)))
            return PipelineStages.Fixing;
        if (activeExecutions.Any(e => string.Equals(e.ExecutionType, "pr_review", StringComparison.OrdinalIgnoreCase)))
            return PipelineStages.FunctionalQa;
        if (latestVisualQa is not null && string.Equals(latestVisualQa.Status, "Running", StringComparison.OrdinalIgnoreCase))
            return PipelineStages.VisualQa;
        if (activeExecutions.Any(e => e.Status == "Verifying"))
            return PipelineStages.BuildVerification;
        if (activeExecutions.Any(e => e.Status is "Preparing" or "Coding"))
            return PipelineStages.Coding;
        if (!string.IsNullOrWhiteSpace(delivery.MergedAt))
            return latestGate?.DoneEligible == true ? PipelineStages.DeployedAndVerified : PipelineStages.ReadyForMerge;
        if (latestGate is not null && !latestGate.IsStale && latestGate.MergeEligible)
            return PipelineStages.ReadyForMerge;
        if (!string.IsNullOrWhiteSpace(delivery.PipelineStage))
            return delivery.PipelineStage;
        var latestRev = reviewsOrderedDesc.FirstOrDefault();
        if (latestRev?.Verdict == "need-fix") return PipelineStages.Fixing;
        return PipelineStages.BuildVerification;
    }
}
