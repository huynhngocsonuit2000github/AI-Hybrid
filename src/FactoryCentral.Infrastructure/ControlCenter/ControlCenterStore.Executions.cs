using System.Globalization;
using System.Text.Json;
using FactoryCentral.Application.Contracts;
using FactoryCentral.Domain.Execution;
using FactoryCentral.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace FactoryCentral.Infrastructure.ControlCenter;

public sealed partial class ControlCenterStore
{
    public static string MapJobStatus(string value) => value switch
    {
        "Preparing" or "Coding" or "Verifying" or "Delivering" => "Running",
        "PR Created" or "PR Updated" or "Reviewed" or "Completed" => "Completed",
        "Queued" or "Cancelled" or "Recovery Required" => value,
        _ => "Failed"
    };

    public static string MapJobType(string value) => value switch
    {
        "conflict_resolution" => "ResolveConflict",
        "review_fix" => "FixReview",
        "pr_review" => "ReviewPR",
        "initialize_knowledge" => "InitializeKnowledge",
        "generate_plan" => "GeneratePlan",
        "revise_plan" => "RevisePlan",
        "update_knowledge" => "UpdateKnowledge",
        _ => "ImplementTicket"
    };

    public static string DependencyStateOf(TaskExecution job) =>
        job.ExecutionType == "feature" && !string.IsNullOrWhiteSpace(job.DependencyStatus)
            ? job.DependencyStatus
            : "Eligible";

    public (TaskExecution? Execution, bool Created, bool AlreadyDelivered, string Message) SubmitExecution(
        string taskId, string issueKey, string provider, string? verification,
        int timeoutSeconds, bool approveWithoutChecks, bool draftPr,
        Guid? repositoryId = null, string? repositoryName = null,
        string? jobIdentity = null, int? priority = null, DateTimeOffset? scheduledForUtc = null)
    {
        var now = Timestamp(DateTimeOffset.UtcNow);
        _writeLock.Enter();
        try
        {
            using var db = _dbFactory.CreateDbContext();
            if (jobIdentity is not null)
            {
                var dup = db.TaskExecutions.FirstOrDefault(e => e.JobIdentity == jobIdentity);
                if (dup is not null)
                    return (dup, false, dup.Status == "PR Created", "This ticket version already has a job.");
            }

            var pausedJob = db.TaskExecutions
                .Where(e => e.TaskId == taskId && e.ExecutionType == "feature" && e.ProviderFailure != null &&
                            e.Status != "PR Created" && e.Status != "PR Updated" && e.Status != "Reviewed")
                .OrderByDescending(e => e.CreatedAt)
                .FirstOrDefault();
            if (pausedJob is not null)
                return (pausedJob, false, false, "This job needs an explicit retry on its worker after resolving provider access.");

            var existingDelivery = db.TaskDeliveries.FirstOrDefault(d => d.TaskId == taskId || d.IssueKey == issueKey);
            if (existingDelivery is not null)
            {
                var latest = db.TaskExecutions.Where(e => e.TaskId == taskId).OrderByDescending(e => e.CreatedAt).FirstOrDefault();
                return (latest, false, true, $"Task {issueKey} was already delivered (PR #{existingDelivery.PrNumber}: {existingDelivery.PrUrl}).");
            }

            var active = db.TaskExecutions.FirstOrDefault(e => e.TaskId == taskId &&
                (e.Status == "Queued" || e.Status == "Preparing" || e.Status == "Coding" ||
                 e.Status == "Verifying" || e.Status == "Delivering" || e.Status == "PR Created" ||
                 e.Status == "Recovery Required"));
            if (active is not null)
                return (active, false, active.Status == "PR Created", $"Execution {active.ExecutionId} for {issueKey} is already {active.Status}.");

            var executionId = Guid.NewGuid().ToString("N");
            var branch = $"feature/{issueKey}";
            var initialLog = $"[{now}] Queued {issueKey} (provider: {provider}, verification: {verification ?? "none"}).";

            var entity = new TaskExecution
            {
                ExecutionId = executionId,
                TaskId = taskId,
                IssueKey = issueKey,
                RepositoryId = repositoryId,
                RepositoryName = repositoryName,
                Provider = provider,
                Verification = verification,
                TimeoutSeconds = timeoutSeconds,
                ApproveWithoutChecks = approveWithoutChecks,
                DraftPr = draftPr,
                Status = "Queued",
                Stage = "queued",
                Branch = branch,
                Logs = initialLog,
                CreatedAt = now,
                UpdatedAt = now,
                ExecutionType = "feature",
                Priority = priority,
                JobIdentity = jobIdentity,
                ScheduledForUtc = scheduledForUtc.HasValue ? Timestamp(scheduledForUtc.Value) : null
            };
            var eval = EvaluateDependenciesInDb(db, issueKey);
            ApplyDependencyEvaluation(entity, eval, now);

            db.TaskExecutions.Add(entity);
            var task = db.JiraTasks.FirstOrDefault(t => t.Id == taskId);
            if (task is not null) task.ProcessingStatus = "Queued";
            db.SaveChanges();

            SetTaskLifecycle(taskId, "To Do", "ai-queued", executionId: executionId);
            QueueChanged?.Invoke();
            return (entity, true, false, eval.Status == "Eligible"
                ? $"Task {issueKey} queued for execution."
                : $"Task {issueKey} queued ({eval.Status}).");
        }
        finally { _writeLock.Exit(); }
    }

    public sealed record RevisedTicketControlCenterResult(
        string IssueKey,
        string TaskId,
        bool HasActiveOrMergedDelivery,
        bool AlreadyReconciled,
        bool PayloadInvalidated,
        bool ExecutionRequeued,
        string? NewExecutionId,
        int CancelledExecutions);

    public RevisedTicketControlCenterResult ReconcileRevisedTicket(
        JiraIssueDto issue,
        string site,
        Guid? projectId,
        string? projectName,
        string provider,
        int timeoutSeconds,
        bool approveWithoutChecks,
        string initialStatus,
        string revJobIdentity,
        int newVersion,
        bool shouldAutoResume)
    {
        var now = Timestamp(DateTimeOffset.UtcNow);
        var updated = Timestamp(issue.UpdatedAt);
        var payload = JsonSerializer.Serialize(issue with { UpdatedAt = issue.UpdatedAt.ToUniversalTime() }, FactoryJson.Options);
        var normalizedKey = issue.IssueKey.Trim().ToUpperInvariant();

        string taskId;
        bool hasDelivery = false;
        bool alreadyReconciled = false;
        bool payloadInvalidated = false;
        bool executionRequeued = false;
        string? newExecId = null;
        int cancelledCount = 0;

        _writeLock.Enter();
        try
        {
            using var db = _dbFactory.CreateDbContext();
            var task = db.JiraTasks.FirstOrDefault(t => t.JiraSite == site && t.IssueId == issue.IssueId)
                       ?? db.JiraTasks.FirstOrDefault(t => t.IssueKey == normalizedKey);

            if (task is null)
            {
                taskId = Guid.NewGuid().ToString("N");
                task = new JiraTask
                {
                    Id = taskId,
                    JiraSite = site,
                    IssueId = issue.IssueId,
                    IssueKey = normalizedKey,
                    Summary = issue.Summary,
                    JiraStatus = issue.Status,
                    Priority = issue.Priority,
                    ReceivedAt = now,
                    LastReceivedAt = now,
                    LastUpdatedAt = now,
                    ProcessingStatus = "received",
                    JiraUpdatedAt = updated,
                    PayloadJson = payload
                };
                db.JiraTasks.Add(task);
            }
            else
            {
                taskId = task.Id;
                if (!string.Equals(task.PayloadJson, payload, StringComparison.Ordinal) ||
                    !string.Equals(task.Summary, issue.Summary, StringComparison.Ordinal))
                {
                    payloadInvalidated = true;
                }
                task.IssueKey = normalizedKey;
                task.Summary = issue.Summary;
                task.JiraStatus = issue.Status;
                task.Priority = issue.Priority;
                task.LastReceivedAt = now;
                task.LastUpdatedAt = now;
                task.JiraUpdatedAt = updated;
                task.PayloadJson = payload;
            }

            UpsertJiraDependencyStateInDb(
                db,
                normalizedKey,
                issue.Status,
                issue.Labels,
                isCodeTask: true,
                isAccessible: true,
                lastError: null,
                issue.Dependencies,
                now);

            var activeOrMergedDelivery = db.TaskDeliveries.AsNoTracking()
                .Any(d => (d.TaskId == taskId || d.IssueKey == normalizedKey) && d.ClosedWithoutMergeAt == null);
            if (activeOrMergedDelivery)
            {
                hasDelivery = true;
                db.SaveChanges();
                QueueChanged?.Invoke();
                return new(normalizedKey, taskId, true, false, payloadInvalidated, false, null, 0);
            }

            if (db.TaskExecutions.Any(e => e.JobIdentity == revJobIdentity))
            {
                alreadyReconciled = true;
                var existingQueued = db.TaskExecutions.FirstOrDefault(e => e.TaskId == taskId && e.Status == "Queued");
                if (existingQueued is not null)
                {
                    if (existingQueued.JobPayloadJson is not null)
                    {
                        existingQueued.JobPayloadJson = null;
                        payloadInvalidated = true;
                    }
                    var evalExisting = EvaluateDependenciesInDb(db, normalizedKey);
                    ApplyDependencyEvaluation(existingQueued, evalExisting, now);
                }
                db.SaveChanges();
                QueueChanged?.Invoke();
                return new(normalizedKey, taskId, false, true, payloadInvalidated, false, existingQueued?.ExecutionId, 0);
            }

            var staleInFlight = db.TaskExecutions.Where(e =>
                e.TaskId == taskId &&
                e.ExecutionType == "feature" &&
                (e.Status == "Preparing" || e.Status == "Coding" || e.Status == "Verifying" ||
                 e.Status == "Delivering" || e.Status == "Recovery Required")).ToList();
            foreach (var stale in staleInFlight)
            {
                stale.Status = "Cancelled";
                stale.Stage = "cancelled";
                stale.FinishedAt = now;
                stale.UpdatedAt = now;
                stale.JobIdentity = null;
                stale.ErrorMessage ??= $"Superseded by requirement v{newVersion}.";
                stale.Logs += $"\n[{now}] Cancelled outdated execution superseded by requirement v{newVersion}.";
                cancelledCount++;
                payloadInvalidated = true;
            }

            if (shouldAutoResume)
            {
                var existingQueued = db.TaskExecutions.FirstOrDefault(e =>
                    e.TaskId == taskId && e.ExecutionType == "feature" && e.Status == "Queued");

                if (existingQueued is not null)
                {
                    existingQueued.RepositoryId = projectId ?? existingQueued.RepositoryId;
                    existingQueued.RepositoryName = projectName ?? existingQueued.RepositoryName;
                    existingQueued.Provider = provider;
                    existingQueued.TimeoutSeconds = timeoutSeconds;
                    existingQueued.ApproveWithoutChecks = approveWithoutChecks;
                    existingQueued.JobPayloadJson = null;
                    existingQueued.AiSelectionJson = null;
                    existingQueued.ErrorMessage = null;
                    existingQueued.ProviderFailure = null;
                    existingQueued.DispatchBlockedReason = null;
                    existingQueued.ScheduledForUtc = null;
                    existingQueued.AttemptCount = 0;
                    existingQueued.JobIdentity = revJobIdentity;
                    existingQueued.Logs += $"\n[{now}] Requirement revised to v{newVersion}; invalidated cached prompt/payload and refreshed dependencies.";
                    var eval = EvaluateDependenciesInDb(db, normalizedKey);
                    ApplyDependencyEvaluation(existingQueued, eval, now);
                    newExecId = existingQueued.ExecutionId;
                    payloadInvalidated = true;
                }
                else
                {
                    newExecId = Guid.NewGuid().ToString("N");
                    var newExec = new TaskExecution
                    {
                        ExecutionId = newExecId,
                        TaskId = taskId,
                        IssueKey = normalizedKey,
                        RepositoryId = projectId,
                        RepositoryName = projectName,
                        Provider = provider,
                        TimeoutSeconds = timeoutSeconds,
                        ApproveWithoutChecks = approveWithoutChecks,
                        DraftPr = false,
                        Status = "Queued",
                        Stage = "queued",
                        Branch = $"feature/{normalizedKey}",
                        AttemptCount = 0,
                        JobIdentity = revJobIdentity,
                        Logs = $"[{now}] Re-queued after requirement revision v{newVersion} reconciliation (prior execution history preserved).",
                        CreatedAt = now,
                        UpdatedAt = now,
                        ExecutionType = "feature"
                    };
                    var eval = EvaluateDependenciesInDb(db, normalizedKey);
                    ApplyDependencyEvaluation(newExec, eval, now);
                    db.TaskExecutions.Add(newExec);
                    executionRequeued = true;
                    payloadInvalidated = true;
                }

                task.ProcessingStatus = "Queued";
                task.LifecycleStatus = initialStatus;
                task.LifecycleLabel = "ai-queued";
                task.LifecycleReason = null;
                task.LifecycleExecutionId = newExecId;
                task.LifecycleComment = $"Reconciled requirement v{newVersion}; refreshed ticket payload and queued for execution.";
                task.LifecycleVersion += 1;
                task.JiraSyncError = null;
            }
            else
            {
                var queuedOld = db.TaskExecutions.Where(e =>
                    e.TaskId == taskId && e.ExecutionType == "feature" && e.Status == "Queued").ToList();
                foreach (var q in queuedOld)
                {
                    q.Status = "Cancelled";
                    q.Stage = "cancelled";
                    q.FinishedAt = now;
                    q.UpdatedAt = now;
                    q.JobIdentity = null;
                    q.ErrorMessage = $"Superseded by requirement v{newVersion}; awaiting Ready for AI review.";
                    q.Logs += $"\n[{now}] Cancelled queued v{newVersion - 1} execution pending Ready for AI review of v{newVersion}.";
                    cancelledCount++;
                    payloadInvalidated = true;
                }

                task.ProcessingStatus = "received";
                task.LifecycleStatus = null;
                task.LifecycleLabel = null;
                task.LifecycleReason = null;
                task.LifecycleComment = null;
            }

            db.SaveChanges();
        }
        finally { _writeLock.Exit(); }

        if (shouldAutoResume)
            LifecycleChanged?.Invoke(taskId);
        QueueChanged?.Invoke();

        return new(normalizedKey, taskId, hasDelivery, alreadyReconciled, payloadInvalidated, executionRequeued, newExecId, cancelledCount);
    }

    public (TaskExecution? Execution, bool Created, string Message) SubmitUtilityJob(
        string jobType, Guid repositoryId, string repositoryName, string targetBranch,
        string? commitSha, string payloadJson, string? idempotencyKey, int timeoutSeconds)
    {
        var now = Timestamp(DateTimeOffset.UtcNow);
        var execType = jobType switch
        {
            "InitializeKnowledge" => "initialize_knowledge",
            "GeneratePlan" => "generate_plan",
            "RevisePlan" => "revise_plan",
            "UpdateKnowledge" => "update_knowledge",
            _ => throw new ArgumentException($"Unsupported utility job type '{jobType}'.")
        };

        _writeLock.Enter();
        try
        {
            using var db = _dbFactory.CreateDbContext();
            var jobIdentity = string.IsNullOrWhiteSpace(idempotencyKey)
                ? null
                : $"utility:{execType}:{repositoryId}:{idempotencyKey}";
            if (jobIdentity is not null)
            {
                var dup = db.TaskExecutions.FirstOrDefault(e => e.JobIdentity == jobIdentity);
                if (dup is not null)
                    return (dup, false, "Duplicate utility job request acknowledged.");
            }

            var executionId = Guid.NewGuid().ToString("N");
            var entity = new TaskExecution
            {
                ExecutionId = executionId,
                TaskId = $"utility:{executionId}",
                IssueKey = repositoryName,
                RepositoryId = repositoryId,
                RepositoryName = repositoryName,
                Provider = "agy",
                TimeoutSeconds = timeoutSeconds,
                Status = "Queued",
                Stage = "queued",
                Branch = targetBranch,
                BaseBranch = targetBranch,
                ExpectedHeadSha = commitSha,
                ExecutionType = execType,
                JobPayloadJson = payloadJson,
                JobIdentity = jobIdentity,
                Logs = $"[{now}] Queued {jobType} for {repositoryName} ({targetBranch}).",
                CreatedAt = now,
                UpdatedAt = now
            };
            db.TaskExecutions.Add(entity);
            db.SaveChanges();
            QueueChanged?.Invoke();
            return (entity, true, $"Queued {jobType} job.");
        }
        finally { _writeLock.Exit(); }
    }

    public TaskExecution? ClaimQueuedExecution(
        Guid workerId, string workerName, string executionId, WorkerAiSelection selection, Guid? aiAccountId = null)
    {
        var now = Timestamp(DateTimeOffset.UtcNow);
        _writeLock.Enter();
        try
        {
            using var db = _dbFactory.CreateDbContext();
            var pausedSetting = db.Settings.AsNoTracking().FirstOrDefault(s => s.Key == "DispatchPaused");
            if (pausedSetting != null && string.Equals(pausedSetting.Value, "true", StringComparison.OrdinalIgnoreCase))
                return null;

            var pool = db.WorkerPool.AsNoTracking().FirstOrDefault(p => p.WorkerId == workerId);
            if (pool is null || pool.ProtectedPrivateKey is null || pool.SshStatus != "connected" ||
                !pool.SchedulingEnabled || pool.IsPaused || pool.IsDraining)
                return null;

            var busy = db.TaskExecutions.Any(e => e.WorkerId == workerId &&
                (e.Status == "Preparing" || e.Status == "Coding" || e.Status == "Verifying" ||
                 e.Status == "Delivering" || e.Status == "Recovery Required"));
            if (busy) return null;

            var next = db.TaskExecutions.FirstOrDefault(e => e.ExecutionId == executionId && e.Status == "Queued" &&
                (e.WorkerId == null || e.WorkerId == workerId));
            if (next is null) return null;

            if (!string.IsNullOrWhiteSpace(next.ScheduledForUtc) &&
                DateTimeOffset.TryParse(next.ScheduledForUtc, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var schedAt) &&
                schedAt > DateTimeOffset.UtcNow)
                return null;

            if (next.ExecutionType == "feature")
            {
                var eval = EvaluateDependenciesInDb(db, next.IssueKey);
                if (eval.Status != "Eligible")
                {
                    ApplyDependencyEvaluation(next, eval, now);
                    db.SaveChanges();
                    return null;
                }
                if (next.DependencyStatus != "Eligible")
                    ApplyDependencyEvaluation(next, eval, now);
            }

            if (JobResourceBusyInDb(db, next, includeQueued: false)) return null;

            next.WorkerId = workerId;
            next.WorkerName = workerName;
            next.AiAccountId = aiAccountId;
            next.Provider = selection.Provider;
            next.AiSelectionJson = JsonSerializer.Serialize(selection, FactoryJson.Options);
            next.Status = "Preparing";
            next.Stage = "preparing";
            next.DispatchBlockedReason = null;
            next.StartedAt ??= now;
            next.UpdatedAt = now;
            next.Logs += $"\n[{now}] Claimed by worker {workerName} ({workerId}).";

            var task = db.JiraTasks.FirstOrDefault(t => t.Id == next.TaskId);
            if (task is not null) task.ProcessingStatus = "Preparing";
            db.SaveChanges();

            if (next.ExecutionType is not ("initialize_knowledge" or "generate_plan" or "revise_plan" or "update_knowledge"))
            {
                var (jStatus, jLabel) = next.ExecutionType switch
                {
                    "pr_review" => ("AI Pull Request", "ai-reviewing"),
                    "review_fix" => ("In Progress", "ai-fixing"),
                    "conflict_resolution" => ("In Progress", "ai-resolving-conflict"),
                    _ => ("In Progress", "ai-coding")
                };
                SetTaskLifecycle(next.TaskId, jStatus, jLabel, executionId: next.ExecutionId, workerName: workerName);
            }
            QueueChanged?.Invoke();
            return next;
        }
        finally { _writeLock.Exit(); }
    }

    public void UpdateExecutionBlockedReason(string executionId, string? reason)
    {
        _writeLock.Enter();
        try
        {
            using var db = _dbFactory.CreateDbContext();
            var exec = db.TaskExecutions.FirstOrDefault(e => e.ExecutionId == executionId && e.Status == "Queued");
            if (exec is null || exec.DispatchBlockedReason == reason) return;
            exec.DispatchBlockedReason = reason;
            db.SaveChanges();
        }
        finally { _writeLock.Exit(); }
    }

    public void UpdateExecution(
        string executionId,
        string? status = null,
        string? stage = null,
        Guid? repositoryId = null,
        string? repositoryName = null,
        string? checkoutPath = null,
        string? branch = null,
        string? preparationCorrelationId = null,
        Guid? agentRunId = null,
        string? commitSha = null,
        string? remoteCommitSha = null,
        string? prUrl = null,
        int? prNumber = null,
        string? buildStatus = null,
        string? testStatus = null,
        string? errorMessage = null,
        string? appendLog = null,
        bool finished = false,
        string[]? conflictingFiles = null,
        string? jobResultJson = null)
    {
        var now = Timestamp(DateTimeOffset.UtcNow);
        _writeLock.Enter();
        try
        {
            using var db = _dbFactory.CreateDbContext();
            var exec = db.TaskExecutions.FirstOrDefault(e => e.ExecutionId == executionId);
            if (exec is null) return;

            if (status is not null) exec.Status = status;
            if (stage is not null) exec.Stage = stage;
            if (repositoryId.HasValue) exec.RepositoryId = repositoryId.Value;
            if (repositoryName is not null) exec.RepositoryName = repositoryName;
            if (checkoutPath is not null) exec.CheckoutPath = checkoutPath;
            if (branch is not null) exec.Branch = branch;
            if (preparationCorrelationId is not null) exec.PreparationCorrelationId = preparationCorrelationId;
            if (agentRunId.HasValue) exec.AgentRunId = agentRunId.Value;
            if (commitSha is not null) exec.CommitSha = commitSha;
            if (remoteCommitSha is not null) exec.RemoteCommitSha = remoteCommitSha;
            if (prUrl is not null) exec.PrUrl = prUrl;
            if (prNumber.HasValue) exec.PrNumber = prNumber.Value;
            if (buildStatus is not null) exec.BuildStatus = buildStatus;
            if (testStatus is not null) exec.TestStatus = testStatus;
            if (errorMessage is not null) exec.ErrorMessage = errorMessage;
            if (conflictingFiles is not null) exec.ConflictingFilesJson = JsonSerializer.Serialize(conflictingFiles, FactoryJson.Options);
            if (jobResultJson is not null) exec.JobResultJson = jobResultJson;
            if (!string.IsNullOrWhiteSpace(appendLog)) exec.Logs += $"\n[{now}] {appendLog.TrimEnd()}";
            if (finished) exec.FinishedAt = now;
            exec.UpdatedAt = now;

            if (status is not null)
            {
                var task = db.JiraTasks.FirstOrDefault(t => t.Id == exec.TaskId);
                if (task is not null) task.ProcessingStatus = status;
            }
            db.SaveChanges();
            QueueChanged?.Invoke();
        }
        finally { _writeLock.Exit(); }
    }

    public TaskExecution? GetExecution(string executionId)
    {
        using var db = _dbFactory.CreateDbContext();
        return db.TaskExecutions.AsNoTracking().FirstOrDefault(e => e.ExecutionId == executionId);
    }

    public (List<TaskExecution> Items, ExecutionStatsDto Stats) ListExecutions(
        int limit, int offset, string? status = null, string? taskId = null)
    {
        using var db = _dbFactory.CreateDbContext();
        var q = db.TaskExecutions.AsNoTracking().AsQueryable();
        if (!string.IsNullOrWhiteSpace(status)) q = q.Where(e => e.Status == status);
        if (!string.IsNullOrWhiteSpace(taskId)) q = q.Where(e => e.TaskId == taskId);
        var items = q.OrderByDescending(e => e.CreatedAt).Skip(offset).Take(limit).ToList();

        var all = db.TaskExecutions.AsNoTracking().Select(e => e.Status).ToList();
        var stats = new ExecutionStatsDto(
            all.LongCount(s => s == "Queued"),
            all.LongCount(s => s is "Preparing" or "Coding" or "Verifying" or "Delivering"),
            all.LongCount(s => s == "PR Created"),
            all.LongCount(s => s == "Failed"),
            all.LongCount(s => s == "Cancelled"),
            all.LongCount(s => s == "Recovery Required"));
        return (items, stats);
    }

    public List<TaskExecution> ListQueuedJobsOrdered()
    {
        using var db = _dbFactory.CreateDbContext();
        var queued = db.TaskExecutions.AsNoTracking().Where(e => e.Status == "Queued").ToList();
        var now = DateTimeOffset.UtcNow;
        return queued
            .OrderBy(j => EffectivePriority(j, now))
            .ThenBy(j => j.CreatedAt, StringComparer.Ordinal)
            .ToList();
    }

    public static int EffectivePriority(TaskExecution j, DateTimeOffset now)
    {
        var basePrio = j.Priority ?? j.ExecutionType switch
        {
            "conflict_resolution" => 1,
            "review_fix" or "update_knowledge" => 2,
            "pr_review" or "initialize_knowledge" or "generate_plan" or "revise_plan" => 3,
            _ => 4
        };
        if (!DateTimeOffset.TryParse(j.CreatedAt, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var created))
            return basePrio;
        var agingBoost = Math.Max(0, (int)((now - created).TotalSeconds / 1800));
        return Math.Max(1, basePrio - agingBoost);
    }

    public bool SetJobPriority(string id, int priority)
    {
        _writeLock.Enter();
        try
        {
            using var db = _dbFactory.CreateDbContext();
            var exec = db.TaskExecutions.FirstOrDefault(e => e.ExecutionId == id && e.Status == "Queued");
            if (exec is null) return false;
            exec.Priority = priority;
            exec.UpdatedAt = Timestamp(DateTimeOffset.UtcNow);
            db.SaveChanges();
            return true;
        }
        finally { _writeLock.Exit(); }
    }

    public (bool Found, bool Cancelled, bool NeedsSignal, TaskExecution? Execution, string Message) CancelExecution(
        string executionId, bool recovered = false)
    {
        var now = Timestamp(DateTimeOffset.UtcNow);
        _writeLock.Enter();
        TaskExecution? existing;
        try
        {
            using var db = _dbFactory.CreateDbContext();
            existing = db.TaskExecutions.FirstOrDefault(e => e.ExecutionId == executionId);
            if (existing is null) return (false, false, false, null, "Execution not found.");

            if (MapJobStatus(existing.Status) is "Completed" or "Failed" or "Cancelled")
                return (true, false, false, existing, $"Execution is already in terminal state '{existing.Status}'.");
            if (existing.Status == "Recovery Required" && !recovered)
                return (true, false, false, existing, "Reconcile the worker before releasing its reservation.");

            if (existing.Status is "Queued" or "Recovery Required")
            {
                existing.Status = "Cancelled";
                existing.Stage = "cancelled";
                existing.FinishedAt = now;
                existing.UpdatedAt = now;
                existing.ErrorMessage ??= "Cancelled by operator.";
                existing.Logs += $"\n[{now}] Execution cancelled by operator.";

                var task = db.JiraTasks.FirstOrDefault(t => t.Id == existing.TaskId);
                if (task is not null) task.ProcessingStatus = "Cancelled";
                if (existing.ExecutionType == "pr_review")
                {
                    var rev = db.PrReviews.FirstOrDefault(r => r.ExecutionId == executionId);
                    if (rev is not null) { rev.Status = "Cancelled"; rev.UpdatedAt = now; }
                }
                db.SaveChanges();
            }
            else
            {
                return (true, true, true, existing, "Cancellation requested for active execution.");
            }
        }
        finally { _writeLock.Exit(); }

        if (existing.ExecutionType is not ("initialize_knowledge" or "generate_plan" or "revise_plan" or "update_knowledge"))
        {
            if (existing.ExecutionType == "pr_review")
                SetTaskLifecycle(existing.TaskId, "AI Pull Request", "ai-review-fixed", executionId: executionId);
            else
                SetTaskLifecycle(existing.TaskId, "Blocked", "ai-failed", reason: "Cancelled by operator.",
                    executionId: executionId, commentBody: $"Execution {executionId} cancelled by operator.");
        }
        QueueChanged?.Invoke();
        return (true, true, false, existing, "Execution cancelled.");
    }

    public (bool Found, bool Retried, TaskExecution? Execution, string Message) RetryExecution(
        string executionId, bool recovered = false, int maxAttempts = 3, bool resetAttemptCount = false)
    {
        var now = Timestamp(DateTimeOffset.UtcNow);
        _writeLock.Enter();
        TaskExecution? retriedExec = null;
        string msg;
        try
        {
            using var db = _dbFactory.CreateDbContext();
            var existing = db.TaskExecutions.FirstOrDefault(e => e.ExecutionId == executionId);
            if (existing is null) return (false, false, null, "Execution not found.");

            if (existing.Status is not ("Failed" or "Cancelled" or "Recovery Required"))
                return (true, false, existing, $"Only Failed, Cancelled, or Recovery Required executions can be retried (current: {existing.Status}).");
            if (existing.Status == "Recovery Required" && !recovered)
                return (true, false, existing, "Reconcile the worker before releasing its reservation.");

            if (existing.ExecutionType != "feature")
            {
                if (db.TaskDeliveries.Any(d => d.TaskId == existing.TaskId &&
                    (d.MergedAt != null || d.ClosedWithoutMergeAt != null)))
                    return (true, false, existing, "This pull request has already been merged or closed.");

                if ((!recovered && existing.AttemptCount >= maxAttempts) || JobResourceBusyInDb(db, existing, includeQueued: true))
                    return (true, false, existing, "The retry limit was reached or this PR already has queued or active work.");

                var newExecId = Guid.NewGuid().ToString("N");
                var priorError = string.IsNullOrWhiteSpace(existing.ErrorMessage) ? null : existing.ErrorMessage.Trim();
                if (existing.Status == "Recovery Required")
                {
                    existing.Status = "Cancelled";
                    existing.Stage = "cancelled";
                    existing.FinishedAt = now;
                    existing.UpdatedAt = now;
                    existing.Logs += $"\n[{now}] Superseded by retry {newExecId}.";
                }
                existing.JobIdentity = null;
                existing.ProviderFailure = null;

                var nextAttemptCount = resetAttemptCount ? 0 : (recovered ? existing.AttemptCount : existing.AttemptCount + 1);
                var logNote = priorError is null
                    ? $"[{now}] Retried {existing.ExecutionType} from {existing.ExecutionId} (attempt {nextAttemptCount}/{maxAttempts})."
                    : $"[{now}] Retried {existing.ExecutionType} from {existing.ExecutionId} (attempt {nextAttemptCount}/{maxAttempts}; previous error: {priorError}).";

                retriedExec = new TaskExecution
                {
                    ExecutionId = newExecId,
                    TaskId = existing.TaskId,
                    IssueKey = existing.IssueKey,
                    WorkerId = null,
                    WorkerName = null,
                    RepositoryId = existing.RepositoryId,
                    RepositoryName = existing.RepositoryName,
                    Provider = existing.Provider,
                    Verification = existing.Verification,
                    TimeoutSeconds = existing.TimeoutSeconds,
                    ApproveWithoutChecks = existing.ApproveWithoutChecks,
                    DraftPr = existing.DraftPr,
                    Status = "Queued",
                    Stage = "queued",
                    Branch = existing.Branch ?? $"feature/{existing.IssueKey}",
                    PrUrl = existing.PrUrl,
                    PrNumber = existing.PrNumber,
                    ExecutionType = existing.ExecutionType,
                    BaseBranch = existing.BaseBranch,
                    ExpectedHeadSha = existing.ExpectedHeadSha,
                    BaseSha = existing.BaseSha,
                    JobPayloadJson = existing.JobPayloadJson,
                    Logs = logNote,
                    CreatedAt = now,
                    UpdatedAt = now,
                    Priority = existing.Priority,
                    AttemptCount = nextAttemptCount
                };
                db.TaskExecutions.Add(retriedExec);

                var rev = db.PrReviews.FirstOrDefault(r => r.ExecutionId == executionId);
                if (rev is not null) { rev.ExecutionId = newExecId; rev.Status = "Queued"; rev.UpdatedAt = now; }
                var fixRev = db.PrReviews.FirstOrDefault(r => r.FixExecutionId == executionId);
                if (fixRev is not null) { fixRev.FixExecutionId = newExecId; fixRev.FixStatus = "Queued"; fixRev.UpdatedAt = now; }
                var conf = db.PrConflicts.FirstOrDefault(c => c.ExecutionId == executionId);
                if (conf is not null) { conf.ExecutionId = newExecId; conf.Status = "WaitingForWorker"; conf.AttemptCount += 1; conf.UpdatedAt = now; }

                var task = db.JiraTasks.FirstOrDefault(t => t.Id == existing.TaskId);
                if (task is not null) task.ProcessingStatus = "Queued";
                db.SaveChanges();
                msg = $"Queued retry {existing.ExecutionType} execution {newExecId} for {existing.IssueKey}.";
            }
            else
            {
                var deliv = db.TaskDeliveries.FirstOrDefault(d => d.TaskId == existing.TaskId || d.IssueKey == existing.IssueKey);
                if (deliv is not null)
                    return (true, false, existing, $"Task {existing.IssueKey} already has PR #{deliv.PrNumber} ({deliv.PrUrl}).");

                var activeOther = db.TaskExecutions.FirstOrDefault(e => e.TaskId == existing.TaskId && e.ExecutionId != executionId &&
                    (e.Status == "Queued" || e.Status == "Preparing" || e.Status == "Coding" ||
                     e.Status == "Verifying" || e.Status == "Delivering" || e.Status == "PR Created" ||
                     e.Status == "Recovery Required"));
                if (activeOther is not null)
                    return (true, false, activeOther, $"Another execution ({activeOther.ExecutionId}) for {existing.IssueKey} is {activeOther.Status}.");
                if (!recovered && existing.AttemptCount >= maxAttempts)
                    return (true, false, existing, "The retry limit was reached.");

                var prevWorkerHealthy = false;
                if (existing.WorkerId is { } prevWid)
                {
                    var prevPool = db.WorkerPool.AsNoTracking().FirstOrDefault(p => p.WorkerId == prevWid);
                    var prevManaged = db.Workers.AsNoTracking().FirstOrDefault(w => w.Id == prevWid && !w.IsDeleted);
                    prevWorkerHealthy = prevPool is not null && prevPool.SchedulingEnabled && !prevPool.IsPaused &&
                                        !prevPool.IsDraining && prevPool.SshStatus == "connected" &&
                                        (prevManaged is null || (prevManaged.RuntimeState == Domain.Workers.RuntimeState.Running &&
                                                                 prevManaged.AuthState == Domain.Workers.AuthState.Authenticated));
                }

                var canResumeDelivery = prevWorkerHealthy &&
                    existing.AgentRunId is { } runId &&
                    existing.CheckoutPath is not null &&
                    existing.PreparationCorrelationId is not null &&
                    existing.WorkerId is not null &&
                    db.AgentRuns.AsNoTracking().FirstOrDefault(r => r.RunId == runId)?.Status == "Completed";

                var newExecId = Guid.NewGuid().ToString("N");
                var providerFailed = existing.ProviderFailure is not null;
                var savedIdentity = existing.JobIdentity;

                if (existing.Status == "Recovery Required")
                {
                    existing.Status = "Cancelled";
                    existing.Stage = "cancelled";
                    existing.FinishedAt = now;
                    existing.UpdatedAt = now;
                    existing.Logs += $"\n[{now}] Superseded by retry {newExecId}.";
                }
                existing.JobIdentity = null;
                existing.ProviderFailure = null;
                db.SaveChanges();

                var logNote = canResumeDelivery
                    ? $"[{now}] Retried from {existing.ExecutionId} (resuming delivery on worker {existing.WorkerName ?? existing.WorkerId.ToString()} without re-running AI coding)."
                    : $"[{now}] Retried from {existing.ExecutionId} as a fresh queued execution.";

                retriedExec = new TaskExecution
                {
                    ExecutionId = newExecId,
                    TaskId = existing.TaskId,
                    IssueKey = existing.IssueKey,
                    WorkerId = canResumeDelivery ? existing.WorkerId : null,
                    WorkerName = canResumeDelivery ? existing.WorkerName : null,
                    RepositoryId = existing.RepositoryId,
                    RepositoryName = existing.RepositoryName,
                    Provider = existing.Provider,
                    Verification = existing.Verification,
                    TimeoutSeconds = existing.TimeoutSeconds,
                    ApproveWithoutChecks = existing.ApproveWithoutChecks,
                    DraftPr = existing.DraftPr,
                    Status = "Queued",
                    Stage = "queued",
                    CheckoutPath = canResumeDelivery ? existing.CheckoutPath : null,
                    Branch = existing.Branch ?? $"feature/{existing.IssueKey}",
                    PreparationCorrelationId = canResumeDelivery ? existing.PreparationCorrelationId : null,
                    AgentRunId = canResumeDelivery ? existing.AgentRunId : null,
                    CommitSha = canResumeDelivery ? existing.CommitSha : null,
                    RemoteCommitSha = canResumeDelivery ? existing.RemoteCommitSha : null,
                    PrUrl = canResumeDelivery ? existing.PrUrl : null,
                    PrNumber = canResumeDelivery ? existing.PrNumber : null,
                    BuildStatus = canResumeDelivery ? existing.BuildStatus : null,
                    TestStatus = canResumeDelivery ? existing.TestStatus : null,
                    Logs = logNote,
                    CreatedAt = now,
                    UpdatedAt = now,
                    Priority = existing.Priority,
                    AttemptCount = resetAttemptCount ? 0 : (recovered ? existing.AttemptCount : existing.AttemptCount + 1),
                    ProviderFailure = providerFailed ? "Explicit provider retry" : null,
                    JobIdentity = savedIdentity
                };
                var eval = EvaluateDependenciesInDb(db, existing.IssueKey);
                ApplyDependencyEvaluation(retriedExec, eval, now);
                db.TaskExecutions.Add(retriedExec);

                var task = db.JiraTasks.FirstOrDefault(t => t.Id == existing.TaskId);
                if (task is not null) task.ProcessingStatus = "Queued";
                db.SaveChanges();

                msg = eval.Status == "Eligible"
                    ? $"Queued retry execution {newExecId} for {existing.IssueKey}."
                    : $"Queued retry execution {newExecId} for {existing.IssueKey} ({eval.Status}).";
            }
        }
        finally { _writeLock.Exit(); }

        if (retriedExec.ExecutionType is not ("initialize_knowledge" or "generate_plan" or "revise_plan" or "update_knowledge"))
        {
            var (jStatus, jLabel) = retriedExec.ExecutionType switch
            {
                "pr_review" => ("AI Pull Request", "ai-review-fixed"),
                "review_fix" => ("In Progress", "ai-fixing"),
                "conflict_resolution" => ("In Progress", "ai-resolving-conflict"),
                _ => ("To Do", "ai-queued")
            };
            SetTaskLifecycle(retriedExec.TaskId, jStatus, jLabel, executionId: retriedExec.ExecutionId);
        }
        QueueChanged?.Invoke();
        return (true, true, retriedExec, msg);
    }

    public int RecoverInterruptedExecutions()
    {
        var now = Timestamp(DateTimeOffset.UtcNow);
        var logLine = $"\n[{now}] Factory Central restarted while execution was in progress. Marked as Recovery Required; worker remains reserved until cleared or retried.";
        _writeLock.Enter();
        try
        {
            using var db = _dbFactory.CreateDbContext();
            db.MergeReservations.RemoveRange(db.MergeReservations.ToList());
            var active = db.TaskExecutions.Where(e =>
                e.Status == "Preparing" || e.Status == "Coding" || e.Status == "Verifying" || e.Status == "Delivering").ToList();
            foreach (var e in active)
            {
                e.Status = "Recovery Required";
                e.Stage = "recovery_required";
                e.ErrorMessage = "Factory Central restarted while execution was active.";
                e.Logs += logLine;
                e.UpdatedAt = now;
                var task = db.JiraTasks.FirstOrDefault(t => t.Id == e.TaskId);
                if (task is not null) task.ProcessingStatus = "Recovery Required";
            }
            db.SaveChanges();
            return active.Count;
        }
        finally { _writeLock.Exit(); }
    }

    public bool WorkerReserved(Guid workerId)
    {
        using var db = _dbFactory.CreateDbContext();
        return db.TaskExecutions.Any(e => e.WorkerId == workerId &&
            (e.Status == "Preparing" || e.Status == "Coding" || e.Status == "Verifying" ||
             e.Status == "Delivering" || e.Status == "Recovery Required"));
    }

    public void MarkJobProviderFailure(string executionId, string reason)
    {
        _writeLock.Enter();
        try
        {
            using var db = _dbFactory.CreateDbContext();
            var exec = db.TaskExecutions.FirstOrDefault(e => e.ExecutionId == executionId);
            if (exec is not null)
            {
                exec.ProviderFailure = reason;
                db.SaveChanges();
            }
        }
        finally { _writeLock.Exit(); }
    }

    public bool RequeueAfterProviderQuota(
        string executionId,
        string workerName,
        string detail,
        DateTimeOffset? delayUntilUtc = null,
        int maxAttempts = 3)
    {
        var now = Timestamp(DateTimeOffset.UtcNow);
        _writeLock.Enter();
        try
        {
            using var db = _dbFactory.CreateDbContext();
            var exec = db.TaskExecutions.FirstOrDefault(e => e.ExecutionId == executionId);
            if (exec is null || exec.AttemptCount >= maxAttempts)
                return false;

            exec.AttemptCount += 1;
            exec.Status = "Queued";
            exec.Stage = "queued";
            exec.WorkerId = null;
            exec.WorkerName = null;
            exec.AiAccountId = null;
            exec.AgentRunId = null;
            exec.CheckoutPath = null;
            exec.PreparationCorrelationId = null;
            exec.ErrorMessage = null;
            exec.ProviderFailure = null;
            exec.FinishedAt = null;
            exec.DispatchBlockedReason = null;
            exec.ScheduledForUtc = delayUntilUtc?.ToString("O");
            exec.UpdatedAt = now;
            exec.Logs += $"\n[{now}] Provider quota hit on {workerName} ({detail}); re-queued for an available worker (attempt {exec.AttemptCount}/{maxAttempts}).";

            var eval = EvaluateDependenciesInDb(db, exec.IssueKey);
            ApplyDependencyEvaluation(exec, eval, now);

            var task = db.JiraTasks.FirstOrDefault(t => t.Id == exec.TaskId);
            if (task is not null) task.ProcessingStatus = "Queued";
            db.SaveChanges();
        }
        finally { _writeLock.Exit(); }

        QueueChanged?.Invoke();
        return true;
    }

    public bool RequeueAfterWorkerFailure(
        string executionId,
        string workerName,
        string category,
        string detail,
        int maxAttempts = 3)
    {
        var now = Timestamp(DateTimeOffset.UtcNow);
        _writeLock.Enter();
        try
        {
            using var db = _dbFactory.CreateDbContext();
            var exec = db.TaskExecutions.FirstOrDefault(e => e.ExecutionId == executionId);
            if (exec is null || exec.AttemptCount >= maxAttempts)
                return false;

            if (exec.ExecutionType != "feature" &&
                db.TaskDeliveries.Any(d => d.TaskId == exec.TaskId && (d.MergedAt != null || d.ClosedWithoutMergeAt != null)))
                return false;

            exec.AttemptCount += 1;
            exec.Status = "Queued";
            exec.Stage = "queued";
            exec.WorkerId = null;
            exec.WorkerName = null;
            exec.AiAccountId = null;
            exec.AgentRunId = null;
            exec.CheckoutPath = null;
            exec.PreparationCorrelationId = null;
            exec.ErrorMessage = null;
            exec.ProviderFailure = null;
            exec.FinishedAt = null;
            exec.DispatchBlockedReason = null;
            exec.ScheduledForUtc = null;
            exec.UpdatedAt = now;
            exec.Logs += $"\n[{now}] Worker {workerName} excluded ({category}: {detail}); failed over to queue for another eligible worker (attempt {exec.AttemptCount}/{maxAttempts}).";

            if (exec.ExecutionType == "feature")
            {
                var eval = EvaluateDependenciesInDb(db, exec.IssueKey);
                ApplyDependencyEvaluation(exec, eval, now);
            }
            else if (exec.ExecutionType == "pr_review")
            {
                var rev = db.PrReviews.FirstOrDefault(r => r.ExecutionId == executionId);
                if (rev is not null) { rev.Status = "Queued"; rev.WorkerName = null; rev.UpdatedAt = now; }
            }
            else if (exec.ExecutionType == "review_fix")
            {
                var fixRev = db.PrReviews.FirstOrDefault(r => r.FixExecutionId == executionId);
                if (fixRev is not null) { fixRev.FixStatus = "Queued"; fixRev.UpdatedAt = now; }
            }
            else if (exec.ExecutionType == "conflict_resolution")
            {
                var conf = db.PrConflicts.FirstOrDefault(c => c.ExecutionId == executionId);
                if (conf is not null) { conf.Status = "WaitingForWorker"; conf.UpdatedAt = now; }
            }

            var task = db.JiraTasks.FirstOrDefault(t => t.Id == exec.TaskId);
            if (task is not null) task.ProcessingStatus = "Queued";
            db.SaveChanges();
        }
        finally { _writeLock.Exit(); }

        QueueChanged?.Invoke();
        return true;
    }

    public void MarkWorkerAuthFailed(Guid workerId, Domain.Workers.AuthState authState, string detail)
    {
        _writeLock.Enter();
        try
        {
            using var db = _dbFactory.CreateDbContext();
            var w = db.Workers.FirstOrDefault(x => x.Id == workerId && !x.IsDeleted);
            if (w is not null)
            {
                w.AuthState = authState;
                w.ErrorDetail = detail;
            }
            var pool = db.WorkerPool.FirstOrDefault(p => p.WorkerId == workerId);
            if (pool is not null)
            {
                pool.IsPaused = true;
                pool.PausedReason = detail;
                pool.PausedAt = Timestamp(DateTimeOffset.UtcNow);
                pool.UpdatedAtUtc = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            }
            db.SaveChanges();
        }
        finally { _writeLock.Exit(); }
        PoolChanged?.Invoke();
    }

    public bool MarkJiraClaimed(string executionId)
    {
        var now = Timestamp(DateTimeOffset.UtcNow);
        _writeLock.Enter();
        try
        {
            using var db = _dbFactory.CreateDbContext();
            var exec = db.TaskExecutions.FirstOrDefault(e => e.ExecutionId == executionId);
            if (exec is null) return false;
            exec.JiraClaimedAt ??= now;
            exec.UpdatedAt = now;
            db.SaveChanges();
            return true;
        }
        finally { _writeLock.Exit(); }
    }

    public bool MarkJiraSynced(string executionId)
    {
        var now = Timestamp(DateTimeOffset.UtcNow);
        _writeLock.Enter();
        try
        {
            using var db = _dbFactory.CreateDbContext();
            var exec = db.TaskExecutions.FirstOrDefault(e => e.ExecutionId == executionId);
            if (exec is null) return false;
            exec.JiraSyncedAt ??= now;
            exec.UpdatedAt = now;
            db.SaveChanges();
            return true;
        }
        finally { _writeLock.Exit(); }
    }

    public List<TaskExecution> PendingJiraSyncExecutions()
    {
        using var db = _dbFactory.CreateDbContext();
        return db.TaskExecutions.AsNoTracking()
            .Where(e => e.Status == "PR Created" && e.JiraSyncedAt == null)
            .OrderBy(e => e.FinishedAt).Take(50).ToList();
    }

    public List<TaskExecution> PendingJiraClaimExecutions()
    {
        using var db = _dbFactory.CreateDbContext();
        return db.TaskExecutions.AsNoTracking()
            .Where(e => (e.Status == "Preparing" || e.Status == "Coding" || e.Status == "Verifying" ||
                         e.Status == "Delivering" || e.Status == "PR Created") &&
                        e.WorkerId != null && e.JiraClaimedAt == null)
            .OrderBy(e => e.StartedAt).Take(50).ToList();
    }

    public void SaveAgentRun(Guid runId, string taskId, string issueKey, string prepId, Guid workerId,
        Guid repositoryId, string checkoutPath, string branch, string status)
    {
        _writeLock.Enter();
        try
        {
            using var db = _dbFactory.CreateDbContext();
            var existing = db.AgentRuns.FirstOrDefault(r => r.RunId == runId);
            if (existing is null)
            {
                db.AgentRuns.Add(new AgentRunRecord
                {
                    RunId = runId,
                    TaskId = taskId,
                    IssueKey = issueKey,
                    PreparationCorrelationId = prepId,
                    WorkerId = workerId,
                    RepositoryId = repositoryId,
                    CheckoutPath = checkoutPath,
                    Branch = branch,
                    Status = status,
                    CreatedAt = Timestamp(DateTimeOffset.UtcNow)
                });
            }
            else
            {
                existing.Status = status;
            }
            db.SaveChanges();
        }
        finally { _writeLock.Exit(); }
    }

    public AgentRunRecord? GetAgentRun(Guid runId)
    {
        using var db = _dbFactory.CreateDbContext();
        return db.AgentRuns.AsNoTracking().FirstOrDefault(r => r.RunId == runId);
    }

    public WorkerEventDto? GetPreparation(string correlationId)
    {
        using var db = _dbFactory.CreateDbContext();
        var log = db.IntakeLogs.AsNoTracking().FirstOrDefault(l => l.CorrelationId == correlationId);
        if (log?.WorkerEventJson is null) return null;
        return JsonSerializer.Deserialize<WorkerEventDto>(log.WorkerEventJson, FactoryJson.Options);
    }

    public object? GetJobAgentTelemetry(Guid? agentRunId)
    {
        if (agentRunId is null) return null;
        using var db = _dbFactory.CreateDbContext();
        var logs = db.IntakeLogs.AsNoTracking()
            .Where(l => l.Outcome == "agent_execution" && l.WorkerEventJson != null)
            .OrderByDescending(l => l.Id)
            .Take(100)
            .ToList();
        foreach (var l in logs)
        {
            var evt = JsonSerializer.Deserialize<WorkerEventDto>(l.WorkerEventJson!, FactoryJson.Options);
            if (evt?.Agent?.RunId == agentRunId.Value)
                return new { actualProvider = evt.Agent.Provider, evt.Agent.ActualAi, evt.Agent.Status };
        }
        return null;
    }

    public void SaveChangeSummary(string executionId, string taskId, string issueKey, Guid repositoryId,
        string executionType, int? prNumber, string? prUrl, string? prHeadSha, string? commitSha,
        string summaryJson, string summarySource)
    {
        var now = Timestamp(DateTimeOffset.UtcNow);
        _writeLock.Enter();
        try
        {
            using var db = _dbFactory.CreateDbContext();
            var existing = db.ExecutionChangeSummaries.FirstOrDefault(s => s.ExecutionId == executionId);
            if (existing is null)
            {
                db.ExecutionChangeSummaries.Add(new ExecutionChangeSummary
                {
                    Id = Guid.NewGuid().ToString("N"),
                    ExecutionId = executionId,
                    TaskId = taskId,
                    IssueKey = issueKey,
                    RepositoryId = repositoryId,
                    ExecutionType = executionType,
                    PrNumber = prNumber,
                    PrUrl = prUrl,
                    PrHeadSha = prHeadSha,
                    CommitSha = commitSha,
                    JiraIssueKey = issueKey,
                    SummaryJson = summaryJson,
                    SummarySource = summarySource,
                    CreatedAt = now,
                    UpdatedAt = now
                });
            }
            else
            {
                existing.PrNumber = prNumber;
                existing.PrUrl = prUrl;
                existing.PrHeadSha = prHeadSha;
                existing.CommitSha = commitSha;
                existing.SummaryJson = summaryJson;
                existing.SummarySource = summarySource;
                existing.UpdatedAt = now;
            }
            db.SaveChanges();
        }
        finally { _writeLock.Exit(); }
    }

    public ExecutionChangeSummary? GetChangeSummaryByExecution(string executionId)
    {
        using var db = _dbFactory.CreateDbContext();
        return db.ExecutionChangeSummaries.AsNoTracking().FirstOrDefault(s => s.ExecutionId == executionId);
    }

    public List<ExecutionChangeSummary> ListChangeSummaries(Guid repositoryId, string? issueKey = null, int? prNumber = null, int limit = 50)
    {
        using var db = _dbFactory.CreateDbContext();
        var q = db.ExecutionChangeSummaries.AsNoTracking().Where(s => s.RepositoryId == repositoryId);
        if (!string.IsNullOrWhiteSpace(issueKey)) q = q.Where(s => s.JiraIssueKey == issueKey);
        if (prNumber.HasValue) q = q.Where(s => s.PrNumber == prNumber.Value);
        return q.OrderByDescending(s => s.CreatedAt).Take(limit).ToList();
    }

    public bool TryReserveMerge(TaskDelivery delivery, string url, string sha)
    {
        var key = $"{url.TrimEnd('/')}#{delivery.PrNumber}".ToLowerInvariant();
        _writeLock.Enter();
        try
        {
            using var db = _dbFactory.CreateDbContext();
            var dummy = new TaskExecution { TaskId = delivery.TaskId, RepositoryId = delivery.RepositoryId, PrNumber = delivery.PrNumber };
            if (JobResourceBusyInDb(db, dummy, includeQueued: true)) return false;
            if (db.MergeReservations.Any(m => m.Resource == key)) return false;
            db.MergeReservations.Add(new MergeReservation { Resource = key, ExpectedSha = sha, CreatedAt = Timestamp(DateTimeOffset.UtcNow) });
            db.SaveChanges();
            return true;
        }
        finally { _writeLock.Exit(); }
    }

    public void ReleaseMerge(string url, int prNumber)
    {
        var key = $"{url.TrimEnd('/')}#{prNumber}".ToLowerInvariant();
        _writeLock.Enter();
        try
        {
            using var db = _dbFactory.CreateDbContext();
            var res = db.MergeReservations.FirstOrDefault(m => m.Resource == key);
            if (res is not null) { db.MergeReservations.Remove(res); db.SaveChanges(); }
        }
        finally { _writeLock.Exit(); }
    }

    internal static bool JobResourceBusyInDb(FactoryCentralDbContext db, TaskExecution job, bool includeQueued)
    {
        if (job.ExecutionType is "generate_plan" or "revise_plan") return false;
        if (job.ExecutionType is "initialize_knowledge" or "update_knowledge")
        {
            var targetBranch = job.BaseBranch ?? job.Branch ?? "";
            return db.TaskExecutions.Any(e => e.ExecutionId != job.ExecutionId &&
                (e.ExecutionType == "initialize_knowledge" || e.ExecutionType == "update_knowledge") &&
                e.RepositoryId == job.RepositoryId &&
                (e.BaseBranch ?? e.Branch ?? "") == targetBranch &&
                ((e.Status == "Preparing" || e.Status == "Coding" || e.Status == "Verifying" || e.Status == "Delivering" || e.Status == "Recovery Required") ||
                 (includeQueued && e.Status == "Queued")));
        }

        var repoId = job.RepositoryId ?? db.TaskDeliveries.FirstOrDefault(d => d.TaskId == job.TaskId)?.RepositoryId;
        var prNum = job.PrNumber ?? db.TaskDeliveries.FirstOrDefault(d => d.TaskId == job.TaskId)?.PrNumber;
        string? resource = null;
        if (repoId.HasValue && prNum.HasValue)
        {
            var repoUrl = db.Projects.FirstOrDefault(p => p.Id == repoId.Value)?.GitHubUrl;
            if (!string.IsNullOrWhiteSpace(repoUrl))
                resource = $"{repoUrl.TrimEnd('/')}#{prNum.Value}".ToLowerInvariant();
        }
        if (resource is not null && db.MergeReservations.Any(m => m.Resource == resource)) return true;

        var activeExecs = db.TaskExecutions.Where(e => e.ExecutionId != job.ExecutionId &&
            ((e.Status == "Preparing" || e.Status == "Coding" || e.Status == "Verifying" || e.Status == "Delivering" || e.Status == "Recovery Required") ||
             (includeQueued && e.Status == "Queued" && e.ExecutionType != "pr_review"))).ToList();
        return activeExecs.Any(e => e.TaskId == job.TaskId ||
            (prNum.HasValue && e.PrNumber == prNum.Value && e.RepositoryId == repoId) ||
            (!string.IsNullOrWhiteSpace(job.Branch) && repoId.HasValue && e.RepositoryId == repoId &&
             string.Equals(e.Branch, job.Branch, StringComparison.OrdinalIgnoreCase)));
    }
}
