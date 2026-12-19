using System.Text.Json;
using FactoryCentral.Domain.Requirements;
using FactoryCentral.Infrastructure.Jira;
using FactoryCentral.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace FactoryCentral.Infrastructure.Requirements;

public sealed record ReadyForAiSkippedItem(string IssueKey, string Reason);
public sealed record ReadyForAiFailedItem(string IssueKey, string Error);

public sealed record MarkReadyForAiResultDto(
    bool Success,
    string ProjectId,
    string ReadyForAiLabel,
    string[] AppliedKeys,
    ReadyForAiSkippedItem[] Skipped,
    ReadyForAiFailedItem[] Failed,
    string Message,
    IncomingRequirementDetailDto Detail,
    string? JiraProjectKey = null);

public sealed partial class RequirementSyncService
{
    private static readonly HashSet<string> TerminalOrRejectedJiraStatuses = new(StringComparer.OrdinalIgnoreCase)
    {
        "Done", "Closed", "Resolved", "Completed", "Cancelled", "Canceled", "Rejected", "Declined", "Archived"
    };

    private sealed record EvaluatedTicketContext(
        RequirementTicketStateDto State,
        JiraIssueSummaryDto? LiveIssue);

    private async Task<(
        RequirementTicketStateDto[] States,
        string ReadyForAiLabel,
        string ExpectedTodoStatus,
        bool JiraLiveChecked)> EvaluateRequirementTicketsAsync(
        FactoryCentralDbContext db,
        IncomingRequirement req,
        RequirementJiraTicket[] tickets,
        CancellationToken ct)
    {
        var (_, readyLabel, expectedTodoStatus, jiraLiveChecked, contexts) =
            await EvaluateTicketContextsAsync(db, req, tickets, ct);
        return (contexts.Select(c => c.State).ToArray(), readyLabel, expectedTodoStatus, jiraLiveChecked);
    }

    private async Task<(
        RequirementJiraMapping? Mapping,
        string ReadyForAiLabel,
        string ExpectedTodoStatus,
        bool JiraLiveChecked,
        List<EvaluatedTicketContext> Contexts)> EvaluateTicketContextsAsync(
        FactoryCentralDbContext db,
        IncomingRequirement req,
        RequirementJiraTicket[] tickets,
        CancellationToken ct)
    {
        var reqPid = req.ProjectId.Trim().ToLowerInvariant();
        var mapping = await db.RequirementJiraMappings.AsNoTracking()
            .FirstOrDefaultAsync(m => m.ProjectId.ToLower() == reqPid && m.IsActive, ct);

        var readyLabel = string.IsNullOrWhiteSpace(mapping?.ReadyForAiLabel)
            ? "ready-for-ai"
            : mapping.ReadyForAiLabel.Trim();
        var expectedTodoStatus = string.IsNullOrWhiteSpace(mapping?.InitialStatus)
            ? "To Do"
            : mapping.InitialStatus.Trim();

        var issueKeys = tickets
            .Select(t => t.JiraIssueKey)
            .Where(k => !string.IsNullOrWhiteSpace(k))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        var liveByKey = new Dictionary<string, JiraIssueSummaryDto>(StringComparer.OrdinalIgnoreCase);
        var jiraLiveChecked = false;

        if (issueKeys.Count > 0)
        {
            var jql = $"key in ({string.Join(",", issueKeys)})";
            var liveList = await _jira.SearchIssuesAsync(jql, Math.Max(issueKeys.Count, 50), null, ct);
            if (liveList.Count > 0)
            {
                jiraLiveChecked = true;
                foreach (var item in liveList)
                    liveByKey[item.Key] = item;
            }
            else
            {
                var probe = await _jira.GetIssueAsync(issueKeys[0], null, ct);
                if (probe.Exists && probe.Issue is not null)
                {
                    jiraLiveChecked = true;
                    liveByKey[probe.Issue.Key] = probe.Issue;
                }
            }
        }

        var execsByKey = (await db.TaskExecutions.AsNoTracking()
            .Where(e => issueKeys.Contains(e.IssueKey))
            .ToListAsync(ct))
            .GroupBy(e => e.IssueKey, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.OrderByDescending(x => x.UpdatedAt).ToList(), StringComparer.OrdinalIgnoreCase);

        var deliveriesByKey = (await db.TaskDeliveries.AsNoTracking()
            .Where(d => issueKeys.Contains(d.IssueKey))
            .ToListAsync(ct))
            .GroupBy(d => d.IssueKey, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.OrderByDescending(x => x.CreatedAt).First(), StringComparer.OrdinalIgnoreCase);

        var jiraTasksByKey = (await db.JiraTasks.AsNoTracking()
            .Where(j => issueKeys.Contains(j.IssueKey))
            .ToListAsync(ct))
            .ToDictionary(j => j.IssueKey, j => j, StringComparer.OrdinalIgnoreCase);

        var contexts = new List<EvaluatedTicketContext>(tickets.Length);
        foreach (var t in tickets)
        {
            liveByKey.TryGetValue(t.JiraIssueKey, out var live);
            execsByKey.TryGetValue(t.JiraIssueKey, out var keyExecs);
            deliveriesByKey.TryGetValue(t.JiraIssueKey, out var keyDelivery);
            jiraTasksByKey.TryGetValue(t.JiraIssueKey, out var keyJiraTask);

            var latestExec = keyExecs?.FirstOrDefault();
            var revJobId = $"rev:{req.RequirementId}:v{req.Version}:{t.TaskId}";
            var reqDiscoveredUtc = DateTimeOffset.FromUnixTimeMilliseconds(req.DiscoveredAtUtc);
            var hasExecution = req.Version <= 1
                ? keyExecs is { Count: > 0 }
                : keyExecs?.Any(e =>
                    string.Equals(e.JobIdentity, revJobId, StringComparison.Ordinal) ||
                    e.Status is "Queued" or "Preparing" or "Coding" or "Verifying" or "Delivering" or "PR Created" or "PR Updated" or "Reviewed" ||
                    (e.Status != "Cancelled" &&
                     DateTimeOffset.TryParse(e.CreatedAt, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.RoundtripKind, out var createdTs) &&
                     createdTs >= reqDiscoveredUtc)) == true;
            var hasDelivery = keyDelivery is not null && string.IsNullOrWhiteSpace(keyDelivery.ClosedWithoutMergeAt);
            var hasLifecycle = keyJiraTask is not null &&
                (!string.IsNullOrWhiteSpace(keyJiraTask.LifecycleStatus) ||
                 !string.IsNullOrWhiteSpace(keyJiraTask.LifecycleLabel) ||
                 string.Equals(keyJiraTask.ProcessingStatus, "queued", StringComparison.OrdinalIgnoreCase) ||
                 string.Equals(keyJiraTask.ProcessingStatus, "executed", StringComparison.OrdinalIgnoreCase));

            var hasAiActivity = hasExecution || hasDelivery || hasLifecycle;
            var aiStatus = keyDelivery is not null
                ? (!string.IsNullOrWhiteSpace(keyDelivery.MergedAt) ? "Merged" : "PR Created")
                : (latestExec?.Status ?? keyJiraTask?.LifecycleStatus);

            var labels = live?.Labels ?? [];
            var jiraStatus = live?.Status ?? t.InitialStatus;
            var readyAlreadyApplied = labels.Contains(readyLabel, StringComparer.OrdinalIgnoreCase);
            var hasAnyAiLabel = labels.Any(l => JiraTaskPollingService.AiLifecycleLabels.Contains(l));

            var isEpic = string.Equals(t.TaskId, "__EPIC__", StringComparison.OrdinalIgnoreCase) ||
                         string.Equals(t.IssueType, "Epic", StringComparison.OrdinalIgnoreCase);
            var isTerminalOrRejected = TerminalOrRejectedJiraStatuses.Contains(jiraStatus);
            var isTodo = string.Equals(jiraStatus, expectedTodoStatus, StringComparison.OrdinalIgnoreCase) ||
                         string.Equals(jiraStatus, "To Do", StringComparison.OrdinalIgnoreCase);

            bool eligible;
            string? reason = null;
            if (isEpic)
            {
                eligible = false;
                reason = "Epic container (not an executable task)";
            }
            else if (req.SupersededByVersion.HasValue)
            {
                eligible = false;
                reason = $"Requirement superseded by v{req.SupersededByVersion.Value}";
            }
            else if (!jiraLiveChecked)
            {
                eligible = false;
                reason = "Cannot verify live Jira status/labels";
            }
            else if (live is null)
            {
                eligible = false;
                reason = "Jira issue not found";
            }
            else if (readyAlreadyApplied)
            {
                eligible = false;
                reason = $"Already labeled '{readyLabel}'";
            }
            else if (hasAnyAiLabel)
            {
                eligible = false;
                reason = "Already has AI lifecycle label";
            }
            else if (hasAiActivity)
            {
                eligible = false;
                reason = $"AI already worked on ticket ({aiStatus ?? "tracked"})";
            }
            else if (isTerminalOrRejected)
            {
                eligible = false;
                reason = $"Jira status '{jiraStatus}' is terminal/rejected";
            }
            else if (!isTodo)
            {
                eligible = false;
                reason = $"Jira status is '{jiraStatus}' (requires '{expectedTodoStatus}')";
            }
            else
            {
                eligible = true;
            }

            contexts.Add(new EvaluatedTicketContext(
                new RequirementTicketStateDto(
                    TaskId: t.TaskId,
                    JiraIssueKey: t.JiraIssueKey,
                    JiraBrowseUrl: string.IsNullOrWhiteSpace(live?.BrowseUrl) ? t.JiraBrowseUrl : live.BrowseUrl,
                    IssueType: t.IssueType,
                    JiraStatus: jiraStatus,
                    Labels: labels,
                    EligibleForReadyForAi: eligible,
                    ReadyForAiAlreadyApplied: readyAlreadyApplied,
                    HasAiActivity: hasAiActivity,
                    AiExecutionStatus: aiStatus,
                    EligibilityReason: reason,
                    Summary: live?.Summary),
                live));
        }

        return (mapping, readyLabel, expectedTodoStatus, jiraLiveChecked, contexts);
    }

    public async Task<MarkReadyForAiResultDto?> MarkRequirementTicketsReadyForAiAsync(
        Guid requirementDbId,
        string[] issueKeys,
        CancellationToken ct = default,
        bool isAutomatic = false)
    {
        await _readyForAiLock.WaitAsync(ct);
        try
        {
            await using var db = await _dbFactory.CreateDbContextAsync(ct);
            var req = await db.IncomingRequirements.AsNoTracking().FirstOrDefaultAsync(r => r.Id == requirementDbId, ct);
            if (req is null) return null;

            var tickets = await db.RequirementJiraTickets.AsNoTracking()
                .Where(t => t.RequirementId == req.RequirementId && t.RequirementVersion == req.Version)
                .OrderBy(t => t.TaskId == "__EPIC__" ? "" : t.TaskId)
                .ToArrayAsync(ct);

            var (mapping, readyLabel, _, _, contexts) =
                await EvaluateTicketContextsAsync(db, req, tickets, ct);

            var contextByKey = contexts.ToDictionary(
                c => c.State.JiraIssueKey,
                c => c,
                StringComparer.OrdinalIgnoreCase);

            var normalizedKeys = (issueKeys ?? [])
                .Select(k => (k ?? string.Empty).Trim().ToUpperInvariant())
                .Where(k => k.Length > 0)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

            var applied = new List<string>();
            var skipped = new List<ReadyForAiSkippedItem>();
            var failed = new List<ReadyForAiFailedItem>();

            foreach (var key in normalizedKeys)
            {
                if (!contextByKey.TryGetValue(key, out var ctx))
                {
                    skipped.Add(new(key, "Ticket does not belong to this requirement."));
                    continue;
                }

                if (!ctx.State.EligibleForReadyForAi)
                {
                    skipped.Add(new(ctx.State.JiraIssueKey, ctx.State.EligibilityReason ?? "Ticket is not eligible."));
                    continue;
                }

                var mergedLabels = ctx.State.Labels
                    .Append(readyLabel)
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToArray();

                var (ok, err) = await _jira.SetIssueLabelsAsync(ctx.State.JiraIssueKey, mergedLabels, null, ct);
                if (ok)
                    applied.Add(ctx.State.JiraIssueKey);
                else
                    failed.Add(new(ctx.State.JiraIssueKey, err ?? "Jira label update failed."));
            }

            if (applied.Count > 0 || failed.Count > 0)
            {
                var modeLabel = isAutomatic ? "Auto Ready for AI" : "Manual Ready for AI";
                var msg = applied.Count > 0
                    ? $"{modeLabel}: applied '{readyLabel}' to {applied.Count} Jira ticket(s): {string.Join(", ", applied)}."
                    : $"{modeLabel}: failed applying '{readyLabel}' to selected Jira ticket(s).";

                db.RequirementSyncEvents.Add(new RequirementSyncEvent
                {
                    RequirementId = req.RequirementId,
                    RequirementVersion = req.Version,
                    EventType = "READY_FOR_AI_APPLIED",
                    State = failed.Count == 0 ? "Applied" : (applied.Count > 0 ? "Partial" : "Failed"),
                    Message = msg,
                    ReceiptJson = JsonSerializer.Serialize(new { isAutomatic, readyLabel, applied, skipped, failed })
                });
                await db.SaveChangesAsync(ct);

                _store?.RecordAuditLog(
                    req.RequirementId,
                    isAutomatic ? "auto_ready_for_ai" : "ready_for_ai_applied",
                    $"{req.RequirementId} v{req.Version}: {msg}",
                    failed.Count == 0);
            }

            var refreshedDetail = await GetRequirementDetailAsync(requirementDbId, ct)
                ?? new IncomingRequirementDetailDto(req, tickets, []);

            var parts = new List<string>();
            if (applied.Count > 0)
                parts.Add($"Applied '{readyLabel}' to {applied.Count} ticket(s): {string.Join(", ", applied)}");
            if (skipped.Count > 0)
                parts.Add($"{skipped.Count} skipped");
            if (failed.Count > 0)
                parts.Add($"{failed.Count} failed");
            var message = parts.Count > 0 ? string.Join(" · ", parts) + "." : "No tickets selected.";

            return new MarkReadyForAiResultDto(
                Success: failed.Count == 0 && (applied.Count > 0 || normalizedKeys.Count == 0),
                ProjectId: req.ProjectId,
                ReadyForAiLabel: readyLabel,
                AppliedKeys: applied.ToArray(),
                Skipped: skipped.ToArray(),
                Failed: failed.ToArray(),
                Message: message,
                Detail: refreshedDetail,
                JiraProjectKey: mapping?.JiraProjectKey);
        }
        finally
        {
            _readyForAiLock.Release();
        }
    }

    public async Task<MarkReadyForAiResultDto?> AutoApplyReadyForAiForRequirementAsync(
        Guid requirementDbId,
        CancellationToken ct = default)
    {
        if (_store?.GetAutoMarkReadyForAi() != true)
            return null;

        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var req = await db.IncomingRequirements.AsNoTracking().FirstOrDefaultAsync(r => r.Id == requirementDbId, ct);
        if (req is null || req.ProcessingState != RequirementProcessingState.Completed || req.SupersededByVersion.HasValue)
            return null;

        var reqPid = req.ProjectId.Trim().ToLowerInvariant();
        var project = await db.Projects.AsNoTracking()
            .FirstOrDefaultAsync(p => (p.KnowledgeProjectId != null && p.KnowledgeProjectId.ToLower() == reqPid) || p.Name.ToLower() == reqPid, ct);

        if (project is null || !project.IsExecutionEnabled)
        {
            var reason = project is null
                ? $"Skipped Auto Mark Ready for AI for {req.RequirementId} v{req.Version}: project '{req.ProjectId}' is not onboarded."
                : $"Skipped Auto Mark Ready for AI for {req.RequirementId} v{req.Version}: project execution policy is disabled.";
            db.RequirementSyncEvents.Add(new RequirementSyncEvent
            {
                RequirementId = req.RequirementId,
                RequirementVersion = req.Version,
                EventType = "auto_ready_for_ai_skipped",
                State = "Skipped",
                Message = reason
            });
            await db.SaveChangesAsync(ct);
            _store.RecordAuditLog(req.RequirementId, "auto_ready_for_ai_skipped", reason, true);
            return null;
        }

        var tickets = await db.RequirementJiraTickets.AsNoTracking()
            .Where(t => t.RequirementId == req.RequirementId && t.RequirementVersion == req.Version)
            .OrderBy(t => t.TaskId == "__EPIC__" ? "" : t.TaskId)
            .ToArrayAsync(ct);
        if (tickets.Length == 0)
            return null;

        var (mapping, readyLabel, _, jiraLiveChecked, contexts) =
            await EvaluateTicketContextsAsync(db, req, tickets, ct);

        if (!jiraLiveChecked)
        {
            var err = $"Auto Mark Ready for AI deferred for {req.RequirementId} v{req.Version}: could not verify live Jira ticket status/labels.";
            db.RequirementSyncEvents.Add(new RequirementSyncEvent
            {
                RequirementId = req.RequirementId,
                RequirementVersion = req.Version,
                EventType = "READY_FOR_AI_APPLIED",
                State = "Failed",
                Message = err
            });
            await db.SaveChangesAsync(ct);
            _store.RecordAuditLog(req.RequirementId, "auto_ready_for_ai_deferred", err, false);
            return null;
        }

        var eligibleKeys = contexts
            .Where(c => c.State.EligibleForReadyForAi)
            .Select(c => c.State.JiraIssueKey)
            .ToArray();

        if (eligibleKeys.Length == 0)
            return null;

        var result = await MarkRequirementTicketsReadyForAiAsync(requirementDbId, eligibleKeys, ct, isAutomatic: true);
        if (result is not null && result.AppliedKeys.Length > 0 && _jiraPoller is not null)
        {
            try
            {
                await _jiraPoller.PollNowAsync(mapping?.JiraProjectKey ?? project.JiraProjectKey, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                _logger.LogWarning(ex, "Jira intake poll after auto Ready for AI failed for {ReqId}; background poller will pick up {Label}.",
                    req.RequirementId, readyLabel);
            }
        }

        return result;
    }
}
