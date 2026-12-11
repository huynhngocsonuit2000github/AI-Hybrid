using System.Text.Json;
using FactoryCentral.Application.Contracts;
using FactoryCentral.Domain.Execution;
using FactoryCentral.Infrastructure.Persistence;

namespace FactoryCentral.Infrastructure.ControlCenter;

public sealed partial class ControlCenterStore
{
    private static readonly HashSet<string> NonCodeDoneStatuses = new(StringComparer.OrdinalIgnoreCase)
    {
        "Done", "Closed", "Resolved", "Completed"
    };

    private static readonly HashSet<string> NonCodeFailedStatuses = new(StringComparer.OrdinalIgnoreCase)
    {
        "Blocked", "Failed", "Cancelled", "Rejected"
    };

    private static void UpsertJiraDependencyStateInDb(
        FactoryCentralDbContext db,
        string issueKey,
        string? jiraStatus,
        string[]? labels,
        bool? isCodeTask,
        bool isAccessible,
        string? lastError,
        JiraDependencyLink[]? dependsOn,
        string now)
    {
        var normalizedKey = issueKey.Trim().ToUpperInvariant();
        if (!JiraIssueDto.IsValidIssueKey(normalizedKey)) return;

        var existingState = db.JiraDependencyStates.FirstOrDefault(s => s.IssueKey == normalizedKey);
        if (existingState is null)
        {
            db.JiraDependencyStates.Add(new JiraDependencyState
            {
                IssueKey = normalizedKey,
                JiraStatus = jiraStatus,
                LabelsJson = labels is null ? "[]" : JsonSerializer.Serialize(labels, FactoryJson.Options),
                IsCodeTask = isCodeTask,
                IsAccessible = isAccessible,
                LastError = lastError,
                SyncedAt = now
            });
        }
        else
        {
            if (jiraStatus is not null) existingState.JiraStatus = jiraStatus;
            if (labels is not null) existingState.LabelsJson = JsonSerializer.Serialize(labels, FactoryJson.Options);
            if (isCodeTask.HasValue) existingState.IsCodeTask = isCodeTask.Value;
            existingState.IsAccessible = isAccessible;
            existingState.LastError = lastError;
            existingState.SyncedAt = now;
        }

        if (dependsOn is not null)
        {
            var oldJiraEdges = db.TaskDependencies
                .Where(e => e.IssueKey == normalizedKey && e.Source == "jira")
                .ToList();
            db.TaskDependencies.RemoveRange(oldJiraEdges);

            var existingAllTargets = db.TaskDependencies
                .Where(e => e.IssueKey == normalizedKey && e.Source != "jira")
                .Select(e => e.DependsOnIssueKey)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);

            foreach (var dep in dependsOn)
            {
                var target = dep.IssueKey?.Trim().ToUpperInvariant();
                if (string.IsNullOrWhiteSpace(target) || !JiraIssueDto.IsValidIssueKey(target) || string.Equals(target, normalizedKey, StringComparison.OrdinalIgnoreCase))
                    continue;
                if (existingAllTargets.Contains(target)) continue;
                existingAllTargets.Add(target);
                db.TaskDependencies.Add(new TaskDependencyEdge
                {
                    Id = Guid.NewGuid().ToString("N"),
                    IssueKey = normalizedKey,
                    DependsOnIssueKey = target,
                    LinkType = string.IsNullOrWhiteSpace(dep.LinkType) ? "is_blocked_by" : dep.LinkType.Trim(),
                    Source = "jira",
                    CreatedAt = now,
                    UpdatedAt = now
                });
            }
        }
    }

    public (int SyncedCount, int RefreshedJobs) SyncDependencies(IEnumerable<TaskDependencySyncItem> items)
    {
        var now = Timestamp(DateTimeOffset.UtcNow);
        var count = 0;
        _writeLock.Enter();
        try
        {
            using var db = _dbFactory.CreateDbContext();
            foreach (var item in items)
            {
                if (!JiraIssueDto.IsValidIssueKey(item.IssueKey?.Trim().ToUpperInvariant()))
                    continue;
                UpsertJiraDependencyStateInDb(db, item.IssueKey!, item.JiraStatus, item.Labels, item.IsCodeTask,
                    item.IsAccessible, item.LastError, item.DependsOn, now);
                count++;
            }
            db.SaveChanges();
            var refreshed = RefreshQueuedDependenciesInDb(db);
            db.SaveChanges();
            return (count, refreshed);
        }
        finally { _writeLock.Exit(); }
    }

    public int RefreshQueuedDependencies()
    {
        _writeLock.Enter();
        try
        {
            using var db = _dbFactory.CreateDbContext();
            var refreshed = RefreshQueuedDependenciesInDb(db);
            db.SaveChanges();
            return refreshed;
        }
        finally { _writeLock.Exit(); }
    }

    private static int RefreshQueuedDependenciesInDb(FactoryCentralDbContext db)
    {
        var queuedFeatures = db.TaskExecutions
            .Where(e => e.Status == "Queued" && e.ExecutionType == "feature")
            .ToList();
        var now = Timestamp(DateTimeOffset.UtcNow);
        foreach (var exec in queuedFeatures)
        {
            var eval = EvaluateDependenciesInDb(db, exec.IssueKey);
            ApplyDependencyEvaluation(exec, eval, now);
        }
        return queuedFeatures.Count;
    }

    private static void ApplyDependencyEvaluation(TaskExecution exec, DependencyEvaluation eval, string now)
    {
        exec.DependencyStatus = eval.Status;
        exec.BlockingIssueKeysJson = JsonSerializer.Serialize(eval.BlockingIssueKeys, FactoryJson.Options);
        exec.DependencyDetail = eval.Detail;
        if (exec.Status == "Queued")
            exec.Stage = eval.Status == "Eligible" ? "queued" : "waiting_for_dependency";
        exec.UpdatedAt = now;
    }

    public DependencyEvaluation EvaluateDependencies(string issueKey)
    {
        using var db = _dbFactory.CreateDbContext();
        return EvaluateDependenciesInDb(db, issueKey);
    }

    internal static DependencyEvaluation EvaluateDependenciesInDb(FactoryCentralDbContext db, string issueKey)
    {
        var key = issueKey.Trim().ToUpperInvariant();
        var edges = db.TaskDependencies.OrderBy(e => e.IssueKey).ThenBy(e => e.DependsOnIssueKey).ToList();
        var graph = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        foreach (var e in edges)
        {
            if (!graph.TryGetValue(e.IssueKey, out var list))
            {
                list = [];
                graph[e.IssueKey] = list;
            }
            list.Add(e.DependsOnIssueKey);
        }

        if (!graph.TryGetValue(key, out var directDeps) || directDeps.Count == 0)
            return new("Eligible", [], null);

        if (FindCycle(key, graph) is { } cyclePath)
        {
            var cycleNodes = cyclePath.Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            return new("Blocked - Circular Dependency", cycleNodes,
                $"Circular dependency detected: {string.Join(" -> ", cyclePath)}");
        }

        var missing = new List<string>();
        var failed = new List<string>();
        var waiting = new List<string>();
        var details = new List<string>();

        foreach (var depKey in directDeps)
        {
            var (satisfied, kind, reason) = EvaluateSinglePrerequisite(db, depKey);
            if (satisfied) continue;

            switch (kind)
            {
                case "missing": missing.Add(depKey); break;
                case "failed": failed.Add(depKey); break;
                default: waiting.Add(depKey); break;
            }
            if (!string.IsNullOrWhiteSpace(reason)) details.Add(reason);
        }

        var allBlockers = missing.Concat(failed).Concat(waiting).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        if (allBlockers.Length == 0) return new("Eligible", [], null);
        if (failed.Count > 0) return new("Blocked - Failed Prerequisite", allBlockers, string.Join("; ", details));
        if (missing.Count > 0) return new("Blocked - Missing Prerequisite", allBlockers, string.Join("; ", details));
        return new("Waiting for Dependency", allBlockers, string.Join("; ", details));
    }

    private static List<string>? FindCycle(string start, Dictionary<string, List<string>> graph)
    {
        var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var onStack = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var stack = new List<string>();

        List<string>? Dfs(string node)
        {
            visited.Add(node);
            onStack.Add(node);
            stack.Add(node);
            if (graph.TryGetValue(node, out var neighbors))
            {
                foreach (var next in neighbors)
                {
                    if (!visited.Contains(next))
                    {
                        if (Dfs(next) is { } found) return found;
                    }
                    else if (onStack.Contains(next))
                    {
                        var idx = stack.FindIndex(x => string.Equals(x, next, StringComparison.OrdinalIgnoreCase));
                        var path = stack.Skip(idx).ToList();
                        path.Add(next);
                        return path;
                    }
                }
            }
            stack.RemoveAt(stack.Count - 1);
            onStack.Remove(node);
            return null;
        }

        return Dfs(start);
    }

    private static (bool Satisfied, string Kind, string? Reason) EvaluateSinglePrerequisite(FactoryCentralDbContext db, string depKey)
    {
        var task = db.JiraTasks.FirstOrDefault(t => t.IssueKey == depKey);
        var delivery = db.TaskDeliveries.FirstOrDefault(d => d.IssueKey == depKey);
        var latestExec = db.TaskExecutions
            .Where(e => e.IssueKey == depKey && e.ExecutionType == "feature")
            .OrderByDescending(e => e.CreatedAt)
            .FirstOrDefault();
        var jiraState = db.JiraDependencyStates.FirstOrDefault(j => j.IssueKey == depKey);

        if (task is null && delivery is null && latestExec is null && jiraState is null)
            return (false, "missing", $"{depKey}: missing or not yet synchronized from Jira.");

        if (jiraState is not null && !jiraState.IsAccessible)
            return (false, "missing", $"{depKey}: inaccessible in Jira{(jiraState.LastError is not null ? $" ({jiraState.LastError})" : "")}.");

        var effectiveStatus = jiraState?.JiraStatus ?? task?.JiraStatus;
        string[] syncedLabels = [];
        if (!string.IsNullOrWhiteSpace(jiraState?.LabelsJson))
        {
            try { syncedLabels = JsonSerializer.Deserialize<string[]>(jiraState.LabelsJson, FactoryJson.Options) ?? []; }
            catch { }
        }

        var hasAiLabel = syncedLabels.Any(l =>
            string.Equals(l, "ready-for-ai", StringComparison.OrdinalIgnoreCase) ||
            l.StartsWith("ai-", StringComparison.OrdinalIgnoreCase));

        if (!hasAiLabel && task?.PayloadJson is not null)
        {
            try
            {
                using var doc = JsonDocument.Parse(task.PayloadJson);
                if (doc.RootElement.TryGetProperty("labels", out var lblEl) && lblEl.ValueKind == JsonValueKind.Array)
                {
                    hasAiLabel = lblEl.EnumerateArray().Any(x =>
                    {
                        var v = x.GetString();
                        return v is not null && (v.Equals("ready-for-ai", StringComparison.OrdinalIgnoreCase) ||
                            v.StartsWith("ai-", StringComparison.OrdinalIgnoreCase));
                    });
                }
            }
            catch { }
        }

        var isCodeTask = jiraState?.IsCodeTask ?? (delivery is not null || latestExec is not null || hasAiLabel || task is not null);
        if (isCodeTask)
        {
            if (!string.IsNullOrWhiteSpace(delivery?.MergedAt))
                return (true, "satisfied", null);
            if (!string.IsNullOrWhiteSpace(delivery?.ClosedWithoutMergeAt))
                return (false, "failed", $"{depKey}: PR #{delivery!.PrNumber} was closed without merging.");
            if (latestExec?.Status is "Failed" or "Cancelled")
                return (false, "failed", $"{depKey}: coding execution {latestExec.Status.ToLowerInvariant()}.");
            if (delivery is not null)
                return (false, "waiting", $"{depKey}: PR #{delivery.PrNumber} is open and awaiting merge into target branch.");
            if (latestExec is not null)
                return (false, "waiting", $"{depKey}: implementation is {latestExec.Status}.");
            return (false, "waiting", $"{depKey}: waiting for implementation and PR merge (Jira status: {effectiveStatus ?? "Unknown"}).");
        }

        if (!string.IsNullOrWhiteSpace(effectiveStatus) && NonCodeDoneStatuses.Contains(effectiveStatus))
            return (true, "satisfied", null);
        if (!string.IsNullOrWhiteSpace(effectiveStatus) && NonCodeFailedStatuses.Contains(effectiveStatus))
            return (false, "failed", $"{depKey}: prerequisite is in '{effectiveStatus}' state.");
        return (false, "waiting", $"{depKey}: unresolved non-code/external prerequisite (status: {effectiveStatus ?? "Unknown"}).");
    }

    public List<DependencyEdgeView> ListDependencies(string? issueKey = null)
    {
        using var db = _dbFactory.CreateDbContext();
        var query = db.TaskDependencies.AsQueryable();
        if (!string.IsNullOrWhiteSpace(issueKey))
        {
            var k = issueKey.Trim().ToUpperInvariant();
            query = query.Where(e => e.IssueKey == k);
        }
        var edges = query.OrderBy(e => e.IssueKey).ThenBy(e => e.DependsOnIssueKey).ToList();
        return edges.Select(e =>
        {
            var (ok, kind, reason) = EvaluateSinglePrerequisite(db, e.DependsOnIssueKey);
            return new DependencyEdgeView(e.IssueKey, e.DependsOnIssueKey, e.LinkType, e.Source, kind, ok, reason, e.UpdatedAt);
        }).ToList();
    }
}
