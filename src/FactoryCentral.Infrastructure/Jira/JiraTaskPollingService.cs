using System.Text.Json;
using FactoryCentral.Application.Contracts;
using FactoryCentral.Domain.Requirements;
using FactoryCentral.Infrastructure.ControlCenter;
using FactoryCentral.Infrastructure.Execution;
using FactoryCentral.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace FactoryCentral.Infrastructure.Jira;

public sealed record JiraTaskPollResult(
    bool Skipped,
    int ProjectsScanned,
    int IssuesFound,
    int TasksQueued,
    int DependenciesRefreshed,
    string[] Messages,
    int LifecyclesSynced = 0);

public sealed class JiraTaskPollingService : BackgroundService
{
    internal static readonly HashSet<string> AiLifecycleLabels = new(StringComparer.OrdinalIgnoreCase)
    {
        "ready-for-ai",
        "ai-queued",
        "ai-in-progress",
        "ai-coding",
        "ai-testing",
        "ai-pr-created",
        "ai-reviewing",
        "ai-functional-qa",
        "ai-visual-qa",
        "ai-awaiting-deploy",
        "ready-for-merge",
        "need-fix",
        "ai-fixing",
        "ai-resolving-conflict",
        "ai-review-fixed",
        "ai-failed",
        "ai-blocked",
        "ai-need-clarification",
        "ai-human-required",
        "ai-done"
    };

    private readonly IDbContextFactory<FactoryCentralDbContext> _dbFactory;
    private readonly JiraRestClient _jira;
    private readonly ControlCenterStore _store;
    private readonly ExecutionOrchestratorService? _orchestrator;
    private readonly IConfiguration _config;
    private readonly ILogger<JiraTaskPollingService> _logger;
    private readonly SemaphoreSlim _pollLock = new(1, 1);
    private readonly SemaphoreSlim _lifecycleLock = new(1, 1);
    private readonly SemaphoreSlim _lifecycleSignal = new(0, int.MaxValue);

    public JiraTaskPollingService(
        IDbContextFactory<FactoryCentralDbContext> dbFactory,
        JiraRestClient jira,
        ControlCenterStore store,
        ExecutionOrchestratorService? orchestrator,
        IConfiguration config,
        ILogger<JiraTaskPollingService> logger)
    {
        _dbFactory = dbFactory;
        _jira = jira;
        _store = store;
        _orchestrator = orchestrator;
        _config = config;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!_config.GetValue("Factory:JiraTaskPolling:Enabled", true))
        {
            _logger.LogInformation("JiraTaskPollingService disabled by configuration.");
            return;
        }

        _logger.LogInformation("JiraTaskPollingService started.");
        Action<string> onLifecycleChanged = _ =>
        {
            if (_lifecycleSignal.CurrentCount < 4)
                _lifecycleSignal.Release();
        };
        _store.LifecycleChanged += onLifecycleChanged;

        try
        {
            await Task.Delay(TimeSpan.FromSeconds(3), stoppingToken);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            _store.LifecycleChanged -= onLifecycleChanged;
            return;
        }

        var lifecycleLoop = RunLifecycleSyncLoopAsync(stoppingToken);
        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                try
                {
                    var res = await PollNowAsync(null, stoppingToken);
                    if (res.TasksQueued > 0 || res.DependenciesRefreshed > 0 || res.LifecyclesSynced > 0)
                    {
                        _logger.LogInformation(
                            "JiraTaskPollingService cycle: projects={Projects}, found={Found}, queued={Queued}, depsRefreshed={Deps}, lifecyclesSynced={Lifecycles}",
                            res.ProjectsScanned, res.IssuesFound, res.TasksQueued, res.DependenciesRefreshed, res.LifecyclesSynced);
                    }
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "JiraTaskPollingService poll cycle failed.");
                }

                var intervalSec = Math.Clamp(_config.GetValue("Factory:JiraTaskPolling:IntervalSeconds", 30), 5, 300);
                try
                {
                    await Task.Delay(TimeSpan.FromSeconds(intervalSec), stoppingToken);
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
            try { await lifecycleLoop; } catch { }
        }
    }

    private async Task RunLifecycleSyncLoopAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await _lifecycleSignal.WaitAsync(TimeSpan.FromSeconds(10), stoppingToken);
                while (_lifecycleSignal.CurrentCount > 0)
                    await _lifecycleSignal.WaitAsync(0, stoppingToken);

                var synced = await SyncPendingLifecyclesAsync(stoppingToken);
                if (synced > 0)
                {
                    _logger.LogInformation("Jira lifecycle sync updated {Count} Jira issue(s).", synced);
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Jira lifecycle sync loop error.");
            }
        }
    }

    public async Task<JiraTaskPollResult> PollNowAsync(string? projectKeyFilter = null, CancellationToken ct = default)
    {
        await _pollLock.WaitAsync(ct);
        try
        {
            var opts = _jira.ResolveOptions();
            if (!JiraRestClient.IsConfigured(opts))
                return new(true, 0, 0, 0, 0, ["Jira integration is not configured."]);

            if (!Uri.TryCreate(opts.BaseUrl, UriKind.Absolute, out var baseUri))
                return new(true, 0, 0, 0, 0, ["Jira BaseUrl is invalid."]);

            var jiraSite = baseUri.GetLeftPart(UriPartial.Authority);
            await using var db = await _dbFactory.CreateDbContextAsync(ct);

            var normFilter = string.IsNullOrWhiteSpace(projectKeyFilter) ? null : projectKeyFilter.Trim().ToUpperInvariant();
            var projects = await db.Projects.AsNoTracking()
                .Where(p => p.IsExecutionEnabled && p.JiraProjectKey != null && p.JiraProjectKey != "")
                .ToListAsync(ct);

            if (normFilter is not null)
                projects = projects.Where(p => string.Equals(p.JiraProjectKey, normFilter, StringComparison.OrdinalIgnoreCase)).ToList();

            var mappings = await db.RequirementJiraMappings.AsNoTracking()
                .Where(m => m.IsActive)
                .ToListAsync(ct);

            var issueCache = new Dictionary<string, JiraIssueSummaryDto?>(StringComparer.OrdinalIgnoreCase);
            var depSyncItems = new Dictionary<string, TaskDependencySyncItem>(StringComparer.OrdinalIgnoreCase);
            var messages = new List<string>();
            var issuesFound = 0;
            var tasksQueued = 0;

            foreach (var project in projects)
            {
                var jiraKey = project.JiraProjectKey!.Trim().ToUpperInvariant();
                var mapping = ResolveMapping(mappings, project, jiraKey);
                var initialStatus = string.IsNullOrWhiteSpace(mapping?.InitialStatus) ? "To Do" : mapping!.InitialStatus.Trim();
                var readyLabel = string.IsNullOrWhiteSpace(mapping?.ReadyForAiLabel) ? "ready-for-ai" : mapping!.ReadyForAiLabel.Trim();
                var depLinkType = string.IsNullOrWhiteSpace(mapping?.DependencyLinkType) ? "Blocks" : mapping!.DependencyLinkType.Trim();
                var epicType = string.IsNullOrWhiteSpace(mapping?.EpicIssueType) ? "Epic" : mapping!.EpicIssueType.Trim();

                var jql = $"project = \"{EscapeJql(jiraKey)}\" AND status = \"{EscapeJql(initialStatus)}\" AND labels = \"{EscapeJql(readyLabel)}\" ORDER BY key ASC";
                var found = await _jira.SearchIssuesAsync(jql, 50, opts, ct);
                issuesFound += found.Count;

                foreach (var summary in found)
                {
                    issueCache[summary.Key] = summary;
                    if (string.Equals(summary.IssueType, epicType, StringComparison.OrdinalIgnoreCase))
                        continue;

                    if (await IsAlreadyHandledAsync(db, summary.Key, ct))
                        continue;

                    var (exists, detail, err) = await _jira.GetIssueDetailsAsync(summary.Key, opts, ct);
                    if (!exists || detail is null)
                    {
                        messages.Add($"{summary.Key}: {err ?? "Unable to read Jira issue details."}");
                        continue;
                    }

                    // Fail-closed manual review gate verification
                    var hasReadyLabel = detail.Labels.Any(l => string.Equals(l, readyLabel, StringComparison.OrdinalIgnoreCase));
                    var matchesInitialStatus = string.Equals(detail.Status, initialStatus, StringComparison.OrdinalIgnoreCase);
                    if (!hasReadyLabel || !matchesInitialStatus)
                        continue;

                    var issueDto = BuildIssueDto(detail, depLinkType);
                    var corrId = $"jirapoll-{Guid.NewGuid():N}"[..20];
                    var intake = _store.ReceiveJiraTask(issueDto, jiraSite, corrId);
                    if (string.IsNullOrWhiteSpace(intake.TaskId))
                    {
                        messages.Add($"{detail.Key}: intake failed ({intake.Message ?? intake.Outcome}).");
                        continue;
                    }

                    var blockerDeps = issueDto.Dependencies ?? [];
                    depSyncItems[detail.Key] = new TaskDependencySyncItem(
                        detail.Key, detail.Status, detail.Labels, IsCodeTask: true, IsAccessible: true, DependsOn: blockerDeps);

                    foreach (var dep in blockerDeps)
                    {
                        await CollectPrerequisiteStateAsync(dep.IssueKey, opts, issueCache, depSyncItems, ct);
                    }

                    if (depSyncItems.Count > 0)
                    {
                        _store.SyncDependencies(depSyncItems.Values);
                        depSyncItems.Clear();
                    }

                    var provider = !string.IsNullOrWhiteSpace(project.PreferredProvider) ? project.PreferredProvider.Trim().ToLowerInvariant() : "agy";
                    var approveWithoutChecks = string.IsNullOrWhiteSpace(project.BuildCommand) || string.IsNullOrWhiteSpace(project.TestCommand);
                    var (exec, created, _, msg) = _store.SubmitExecution(
                        intake.TaskId,
                        detail.Key,
                        provider,
                        verification: null,
                        timeoutSeconds: _store.GetDefaultTaskTimeoutSeconds(),
                        approveWithoutChecks: approveWithoutChecks,
                        draftPr: false,
                        repositoryId: project.Id,
                        repositoryName: project.Name);

                    if (created && exec is not null)
                    {
                        tasksQueued++;
                        messages.Add($"{detail.Key}: queued ({exec.DependencyStatus ?? "Eligible"}).");
                    }
                    else if (!string.IsNullOrWhiteSpace(msg))
                    {
                        messages.Add($"{detail.Key}: {msg}");
                    }
                }
            }

            var depsRefreshed = await RefreshBlockedQueueDependenciesAsync(db, opts, issueCache, ct);
            if (tasksQueued > 0 || depsRefreshed > 0)
                _orchestrator?.WakeUp();

            var lifecyclesSynced = await SyncPendingLifecyclesAsync(ct);

            return new(false, projects.Count, issuesFound, tasksQueued, depsRefreshed, messages.ToArray(), lifecyclesSynced);
        }
        finally
        {
            _pollLock.Release();
        }
    }

    public async Task<int> SyncPendingLifecyclesAsync(CancellationToken ct = default)
    {
        await _lifecycleLock.WaitAsync(ct);
        try
        {
            var opts = _jira.ResolveOptions();
            if (!JiraRestClient.IsConfigured(opts))
                return 0;

            var pending = _store.PendingJiraLifecycleSync(50);
            if (pending.Count == 0)
                return 0;

            await using var db = await _dbFactory.CreateDbContextAsync(ct);
            var readyLabels = (await db.RequirementJiraMappings.AsNoTracking()
                .Where(m => m.IsActive && m.ReadyForAiLabel != "")
                .Select(m => m.ReadyForAiLabel)
                .ToListAsync(ct))
                .Concat(["ready-for-ai"])
                .ToHashSet(StringComparer.OrdinalIgnoreCase);

            var syncedCount = 0;
            foreach (var item in pending)
            {
                try
                {
                    var (exists, snap, snapErr) = await _jira.GetIssueLifecycleSnapshotAsync(item.IssueKey, opts, ct);
                    if (!exists || snap is null)
                    {
                        _store.MarkJiraLifecycleSynced(item.TaskId, item.LifecycleVersion, snapErr ?? $"Could not fetch {item.IssueKey} from Jira.");
                        continue;
                    }

                    string? syncError = null;
                    var nextLabels = ComputeNextLifecycleLabels(snap.Labels, item.TargetLabel, readyLabels);
                    if (!snap.Labels.SequenceEqual(nextLabels, StringComparer.OrdinalIgnoreCase))
                    {
                        var (lblOk, lblErr) = await _jira.SetIssueLabelsAsync(item.IssueKey, nextLabels, opts, ct);
                        if (!lblOk)
                            syncError = lblErr;
                    }

                    if (syncError is null && !string.IsNullOrWhiteSpace(item.TargetJiraStatus) &&
                        !LifecycleStatusMatches(snap.Status, item.TargetJiraStatus))
                    {
                        var (transOk, transitions, transErr) = await _jira.GetIssueTransitionsAsync(item.IssueKey, opts, ct);
                        if (!transOk)
                        {
                            syncError = transErr;
                        }
                        else
                        {
                            var transitionId = PickLifecycleTransitionId(snap.Status, item.TargetJiraStatus, transitions);
                            if (transitionId is not null)
                            {
                                var (doOk, doErr) = await _jira.TransitionIssueAsync(item.IssueKey, transitionId, opts, ct);
                                if (!doOk)
                                    syncError = doErr;
                            }
                            else if (string.Equals(item.TargetJiraStatus, "Done", StringComparison.OrdinalIgnoreCase))
                            {
                                syncError = $"Jira does not allow a direct transition from '{snap.Status}' to Done.";
                            }
                        }
                    }

                    if (syncError is null && !string.IsNullOrWhiteSpace(item.CommentBody))
                    {
                        var commentText = BuildDeduplicatedLifecycleComment(item, snap.CommentTexts);
                        if (commentText is not null)
                        {
                            var (cmtOk, cmtErr) = await _jira.AddIssueCommentAsync(item.IssueKey, commentText, opts, ct);
                            if (!cmtOk)
                                syncError = cmtErr;
                        }
                    }

                    _store.MarkJiraLifecycleSynced(item.TaskId, item.LifecycleVersion, syncError);
                    if (syncError is null)
                    {
                        syncedCount++;
                    }
                    else
                    {
                        _logger.LogWarning("Jira lifecycle sync error for {IssueKey}: {Error}", item.IssueKey, syncError);
                    }
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    _logger.LogWarning(ex, "Jira lifecycle sync failed for {IssueKey}.", item.IssueKey);
                    _store.MarkJiraLifecycleSynced(item.TaskId, item.LifecycleVersion, ex.Message);
                }
            }

            return syncedCount;
        }
        finally
        {
            _lifecycleLock.Release();
        }
    }

    public static string[] ComputeNextLifecycleLabels(
        string[] currentLabels,
        string targetLabel,
        ISet<string>? customReadyLabels = null)
    {
        var list = currentLabels
            .Where(l => !string.IsNullOrWhiteSpace(l) &&
                        !AiLifecycleLabels.Contains(l) &&
                        (customReadyLabels is null || !customReadyLabels.Contains(l)))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        var normalizedTarget = targetLabel.Trim();
        // Never add ready-for-ai during automated lifecycle sync
        if (!string.IsNullOrWhiteSpace(normalizedTarget) &&
            !string.Equals(normalizedTarget, "ready-for-ai", StringComparison.OrdinalIgnoreCase) &&
            (customReadyLabels is null || !customReadyLabels.Contains(normalizedTarget)) &&
            !list.Contains(normalizedTarget, StringComparer.OrdinalIgnoreCase))
        {
            list.Add(normalizedTarget);
        }
        return list.ToArray();
    }

    public static string? PickLifecycleTransitionId(
        string currentStatus,
        string targetJiraStatus,
        IReadOnlyList<JiraTransitionDto> transitions)
    {
        if (LifecycleStatusMatches(currentStatus, targetJiraStatus))
            return null;

        foreach (var want in LifecycleStatusCandidates(targetJiraStatus))
        {
            var match = transitions.FirstOrDefault(t => string.Equals(t.ToStatusName?.Trim(), want, StringComparison.OrdinalIgnoreCase))
                ?? transitions.FirstOrDefault(t => string.Equals(t.Name.Trim(), want, StringComparison.OrdinalIgnoreCase));
            if (match is not null)
                return match.Id;
        }

        return null;
    }

    private static bool LifecycleStatusMatches(string current, string target) =>
        LifecycleStatusCandidates(target).Contains(current.Trim(), StringComparer.OrdinalIgnoreCase);

    private static string[] LifecycleStatusCandidates(string target) =>
        target.Trim() switch
        {
            var s when string.Equals(s, "AI Pull Request", StringComparison.OrdinalIgnoreCase)
                || string.Equals(s, "AI Reviewed", StringComparison.OrdinalIgnoreCase)
                => new[] { s, "In Review", "Code Review", "Review", "In Progress" },
            var s when string.Equals(s, "In Progress", StringComparison.OrdinalIgnoreCase)
                => new[] { "In Progress", "Doing" },
            var s when string.Equals(s, "Blocked", StringComparison.OrdinalIgnoreCase)
                => new[] { "Blocked", "On Hold", "In Progress" },
            var s when string.Equals(s, "Done", StringComparison.OrdinalIgnoreCase)
                => new[] { "Done", "Completed", "Closed" },
            var s => new[] { s }
        };

    public static string? BuildDeduplicatedLifecycleComment(JiraLifecycleSyncItem item, string[] existingComments)
    {
        var raw = item.CommentBody?.Trim();
        if (string.IsNullOrWhiteSpace(raw)) return null;

        var execPrefix = !string.IsNullOrWhiteSpace(item.ExecutionId)
            ? item.ExecutionId[..Math.Min(8, item.ExecutionId.Length)]
            : null;
        var tag = execPrefix is not null ? $"[{execPrefix}:{item.TargetLabel}]" : $"[{item.TargetLabel}]";

        if (existingComments.Any(c => c.Contains(tag, StringComparison.OrdinalIgnoreCase)))
            return null;

        if (string.Equals(item.TargetLabel, "ai-pr-created", StringComparison.OrdinalIgnoreCase) &&
            !string.IsNullOrWhiteSpace(item.PrUrl) &&
            existingComments.Any(c => c.Contains(item.PrUrl, StringComparison.OrdinalIgnoreCase)))
            return null;

        return $"{raw} {tag}";
    }

    public static JiraIssueDto BuildIssueDto(JiraIssueDetailDto issue, string dependencyLinkType = "Blocks")
    {
        var deps = issue.Links
            .Where(l => !string.IsNullOrWhiteSpace(l.InwardIssueKey) && IsBlockerLink(l, dependencyLinkType))
            .Select(l => new JiraDependencyLink(l.InwardIssueKey!.Trim().ToUpperInvariant(), "is_blocked_by"))
            .DistinctBy(d => d.IssueKey, StringComparer.OrdinalIgnoreCase)
            .ToArray();

        var desc = (issue.DescriptionText is null && issue.DescriptionOriginal is null)
            ? null
            : new IssueContent(issue.DescriptionText, issue.DescriptionOriginal);

        var assignee = (issue.AssigneeAccountId is null && issue.AssigneeDisplayName is null)
            ? null
            : new JiraAssignee(issue.AssigneeAccountId, issue.AssigneeDisplayName);

        return new JiraIssueDto(
            IssueId: issue.Id,
            IssueKey: issue.Key,
            Summary: issue.Summary,
            Description: desc,
            AcceptanceCriteria: null,
            IssueType: string.IsNullOrWhiteSpace(issue.IssueType) ? "Task" : issue.IssueType,
            Status: issue.Status,
            Priority: issue.Priority,
            Assignee: assignee,
            Labels: issue.Labels,
            JiraUrl: issue.BrowseUrl,
            UpdatedAt: issue.UpdatedAt == default ? DateTimeOffset.UtcNow : issue.UpdatedAt,
            Dependencies: deps);
    }

    private async Task<int> RefreshBlockedQueueDependenciesAsync(
        FactoryCentralDbContext db,
        JiraConnectionOptions opts,
        Dictionary<string, JiraIssueSummaryDto?> issueCache,
        CancellationToken ct)
    {
        var blockedKeys = await db.TaskExecutions.AsNoTracking()
            .Where(e => e.Status == "Queued" && e.ExecutionType == "feature" &&
                        e.DependencyStatus != null && e.DependencyStatus != "Eligible")
            .Select(e => e.IssueKey)
            .Distinct()
            .ToListAsync(ct);
        if (blockedKeys.Count == 0) return 0;

        var prereqKeys = await db.TaskDependencies.AsNoTracking()
            .Where(d => blockedKeys.Contains(d.IssueKey))
            .Select(d => d.DependsOnIssueKey)
            .Distinct()
            .ToListAsync(ct);
        if (prereqKeys.Count == 0) return 0;

        var items = new Dictionary<string, TaskDependencySyncItem>(StringComparer.OrdinalIgnoreCase);
        foreach (var prereqKey in prereqKeys)
        {
            await CollectPrerequisiteStateAsync(prereqKey, opts, issueCache, items, ct);
        }

        if (items.Count == 0) return 0;
        var (_, refreshed) = _store.SyncDependencies(items.Values);
        return refreshed;
    }

    private async Task CollectPrerequisiteStateAsync(
        string issueKey,
        JiraConnectionOptions opts,
        Dictionary<string, JiraIssueSummaryDto?> issueCache,
        Dictionary<string, TaskDependencySyncItem> target,
        CancellationToken ct)
    {
        if (target.ContainsKey(issueKey)) return;

        if (!issueCache.TryGetValue(issueKey, out var cached))
        {
            var (exists, fetched, err) = await _jira.GetIssueAsync(issueKey, opts, ct);
            cached = exists ? fetched : null;
            issueCache[issueKey] = cached;
            if (cached is null)
            {
                target[issueKey] = new TaskDependencySyncItem(issueKey, IsAccessible: false, LastError: err ?? $"Could not load {issueKey} from Jira.");
                return;
            }
        }

        if (cached is not null)
        {
            target[issueKey] = new TaskDependencySyncItem(
                cached.Key,
                cached.Status,
                cached.Labels,
                IsCodeTask: !string.Equals(cached.IssueType, "Epic", StringComparison.OrdinalIgnoreCase),
                IsAccessible: true);
        }
    }

    private static async Task<bool> IsAlreadyHandledAsync(FactoryCentralDbContext db, string issueKey, CancellationToken ct)
    {
        if (await db.TaskDeliveries.AsNoTracking().AnyAsync(d => d.IssueKey == issueKey, ct))
            return true;

        return await db.TaskExecutions.AsNoTracking().AnyAsync(e =>
            e.IssueKey == issueKey && e.ExecutionType == "feature" &&
            (e.Status == "Queued" || e.Status == "Preparing" || e.Status == "Coding" ||
             e.Status == "Verifying" || e.Status == "Delivering" || e.Status == "PR Created" ||
             e.Status == "PR Updated" || e.Status == "Reviewed" || e.Status == "Recovery Required" ||
             e.ProviderFailure != null), ct);
    }

    private static RequirementJiraMapping? ResolveMapping(
        List<RequirementJiraMapping> mappings,
        Domain.ControlCenter.ProjectConfig project,
        string jiraKey)
    {
        return mappings.FirstOrDefault(m =>
                   (!string.IsNullOrWhiteSpace(project.KnowledgeProjectId) &&
                    string.Equals(m.ProjectId, project.KnowledgeProjectId, StringComparison.OrdinalIgnoreCase)) ||
                   string.Equals(m.ProjectId, project.Name, StringComparison.OrdinalIgnoreCase))
               ?? mappings.FirstOrDefault(m => string.Equals(m.JiraProjectKey, jiraKey, StringComparison.OrdinalIgnoreCase));
    }

    private static bool IsBlockerLink(JiraIssueLinkRecord link, string configuredType)
    {
        if (string.Equals(link.LinkTypeName, configuredType, StringComparison.OrdinalIgnoreCase))
            return true;
        if (string.Equals(link.LinkTypeName, "Blocks", StringComparison.OrdinalIgnoreCase))
            return true;
        return string.Equals(link.InwardRelation, "is blocked by", StringComparison.OrdinalIgnoreCase);
    }

    private static string EscapeJql(string value) =>
        value.Replace("\\", "\\\\").Replace("\"", "\\\"");
}
