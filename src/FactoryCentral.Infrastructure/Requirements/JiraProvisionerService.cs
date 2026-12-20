using System.Text;
using System.Text.Json;
using FactoryCentral.Application.Contracts;
using FactoryCentral.Domain.Execution;
using FactoryCentral.Domain.Requirements;
using FactoryCentral.Infrastructure.Execution;
using FactoryCentral.Infrastructure.Jira;
using FactoryCentral.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace FactoryCentral.Infrastructure.Requirements;

public sealed record PlannedJiraTicketSpec(
    string TaskId,
    string Kind,
    string IssueType,
    string InitialStatus,
    string Summary,
    string Description,
    string[] TechnicalRequirements,
    string[] AcceptanceCriteria,
    string[] Tests,
    string[] Dependencies,
    string DependencyLinkType,
    string CorrelationToken,
    string[] Labels,
    string[] Components,
    string? ParentTaskId,
    bool IsEpic,
    string[]? BlocksTasks = null);

public sealed record ProvisioningResult(
    bool Success,
    RequirementProcessingState FinalState,
    int TicketsCreated,
    int TicketsReconciled,
    int DependenciesLinked,
    string Message,
    bool RetryEligible = false,
    int AlreadyProvisionedTickets = 0,
    int LinksRepaired = 0);

public sealed class JiraProvisionerService
{
    private readonly IDbContextFactory<FactoryCentralDbContext> _dbFactory;
    private readonly JiraRestClient _jira;
    private readonly VisualTargetResolver? _visualTargets;

    public JiraProvisionerService(
        IDbContextFactory<FactoryCentralDbContext> dbFactory,
        JiraRestClient jira,
        VisualTargetResolver? visualTargets = null)
    {
        _dbFactory = dbFactory;
        _jira = jira;
        _visualTargets = visualTargets;
    }

    public async Task<ProvisioningResult> ProvisionAsync(
        IncomingRequirement requirement,
        ParsedApprovedRequirement parsed,
        CancellationToken ct = default)
    {
        DesignArtifactManifest? validatedManifest = null;
        if (_visualTargets is not null)
        {
            var daRes = await _visualTargets.ValidateAndImportForRequirementAsync(requirement, ct: ct);
            if (!daRes.Success)
            {
                var errMsg = $"[{daRes.ErrorCode ?? DesignArtifactErrorCodes.ManifestInvalid}] {daRes.ErrorMessage ?? "Design artifact validation failed."}";
                await SetStateAsync(requirement.Id, RequirementProcessingState.Rejected, errMsg, ct);
                await RecordEventAsync(requirement, "design_artifact_rejected", false, errMsg, null, ct);
                return new ProvisioningResult(false, RequirementProcessingState.Rejected, 0, 0, 0, errMsg, RetryEligible: false);
            }
            validatedManifest = daRes.Manifest;
        }
        var opts = _jira.ResolveOptions();
        if (!JiraRestClient.IsConfigured(opts))
        {
            await SetStateAsync(requirement.Id, RequirementProcessingState.Blocked,
                "Jira credentials/base URL are not configured in Factory Central.", ct);
            await RecordEventAsync(requirement, "jira_blocked", false, "Jira integration is not configured.", null, ct);
            return new ProvisioningResult(false, RequirementProcessingState.Blocked, 0, 0, 0,
                "Jira integration is not configured.", RetryEligible: false);
        }

        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var mapping = await db.RequirementJiraMappings.AsNoTracking()
            .FirstOrDefaultAsync(m => m.ProjectId == parsed.ProjectId && m.IsActive, ct);
        if (mapping is null)
        {
            var msg = $"No active Jira mapping configured for project '{parsed.ProjectId}'.";
            await SetStateAsync(requirement.Id, RequirementProcessingState.Blocked, msg, ct);
            await RecordEventAsync(requirement, "mapping_missing", false, msg, null, ct);
            return new ProvisioningResult(false, RequirementProcessingState.Blocked, 0, 0, 0, msg);
        }

        var metadata = await _jira.DiscoverProjectMetadataAsync(mapping.JiraProjectKey, opts, ct);
        if (!metadata.Found)
        {
            var msg = $"Jira project validation failed for '{mapping.JiraProjectKey}': {metadata.Error}";
            var transient = metadata.Error?.Contains("429", StringComparison.OrdinalIgnoreCase) == true ||
                            metadata.Error?.Contains("timeout", StringComparison.OrdinalIgnoreCase) == true ||
                            metadata.Error?.Contains("failed:", StringComparison.OrdinalIgnoreCase) == true;
            var nextState = transient ? RequirementProcessingState.RetryPending : RequirementProcessingState.Blocked;
            await SetStateAsync(requirement.Id, nextState, msg, ct);
            await RecordEventAsync(requirement, "jira_discovery_failed", false, msg, null, ct);
            return new ProvisioningResult(false, nextState, 0, 0, 0, msg, RetryEligible: transient);
        }

        var configErrors = ValidateJiraMetadata(mapping, metadata);
        if (configErrors.Count > 0)
        {
            var msg = "Invalid Jira mapping: " + string.Join("; ", configErrors);
            await SetStateAsync(requirement.Id, RequirementProcessingState.ManualInterventionRequired, msg, ct);
            await RecordEventAsync(requirement, "mapping_invalid", false, msg, null, ct);
            return new ProvisioningResult(false, RequirementProcessingState.ManualInterventionRequired, 0, 0, 0, msg);
        }

        await SetStateAsync(requirement.Id, RequirementProcessingState.CreatingJiraIssues, null, ct);

        int createdCount = 0;
        int reconciledCount = 0;
        int alreadyProvisionedCount = 0;
        var plannedTickets = BuildPlannedTickets(requirement, parsed, mapping, validatedManifest);
        string? epicKey = null;

        var epicSpec = plannedTickets.FirstOrDefault(t => t.IsEpic);
        if (epicSpec is not null)
        {
            var epicOutcome = await EnsureJiraTicketAsync(
                requirement,
                mapping,
                taskId: epicSpec.TaskId,
                issueType: epicSpec.IssueType,
                summary: epicSpec.Summary,
                description: epicSpec.Description,
                parentIssueKey: null,
                baseLabels: epicSpec.Labels,
                components: epicSpec.Components,
                opts: opts,
                ct: ct);

            if (!epicOutcome.Success)
                return epicOutcome.FailureResult!;

            epicKey = epicOutcome.Ticket!.JiraIssueKey;
            if (epicOutcome.Created) createdCount++;
            else if (epicOutcome.Reconciled) reconciledCount++;
            else alreadyProvisionedCount++;
        }

        var taskTicketMap = new Dictionary<string, RequirementJiraTicket>(StringComparer.Ordinal);
        foreach (var taskSpec in plannedTickets.Where(t => !t.IsEpic))
        {
            ct.ThrowIfCancellationRequested();
            var taskOutcome = await EnsureJiraTicketAsync(
                requirement,
                mapping,
                taskId: taskSpec.TaskId,
                issueType: taskSpec.IssueType,
                summary: taskSpec.Summary,
                description: taskSpec.Description,
                parentIssueKey: taskSpec.ParentTaskId is not null ? epicKey : null,
                baseLabels: taskSpec.Labels,
                components: taskSpec.Components,
                opts: opts,
                ct: ct);

            if (!taskOutcome.Success)
                return new ProvisioningResult(
                    false,
                    taskOutcome.FailureResult!.FinalState,
                    createdCount,
                    reconciledCount,
                    0,
                    taskOutcome.FailureResult.Message,
                    taskOutcome.FailureResult.RetryEligible,
                    alreadyProvisionedCount);

            taskTicketMap[taskSpec.TaskId] = taskOutcome.Ticket!;
            if (taskOutcome.Created) createdCount++;
            else if (taskOutcome.Reconciled) reconciledCount++;
            else alreadyProvisionedCount++;
        }

        await SetStateAsync(requirement.Id, RequirementProcessingState.LinkingDependencies, null, ct);
        int linkedCount = 0;
        int linksRepairedCount = 0;
        var blockerLinksCache = new Dictionary<string, List<JiraIssueLinkRecord>>(StringComparer.OrdinalIgnoreCase);

        foreach (var task in parsed.Tasks)
        {
            if (task.DependsOn.Length == 0) continue;
            var blockedTicket = taskTicketMap[task.Id];
            foreach (var depTaskId in task.DependsOn)
            {
                var blockerTicket = taskTicketMap[depTaskId];
                var linkKey = $"{blockerTicket.JiraIssueKey}->{blockedTicket.JiraIssueKey}:{mapping.DependencyLinkType}";

                if (!blockerLinksCache.TryGetValue(blockerTicket.JiraIssueKey, out var blockerLinks))
                {
                    var (linksFound, fetchedLinks, linksErr) = await _jira.GetIssueLinksAsync(blockerTicket.JiraIssueKey, opts, ct);
                    if (!linksFound)
                    {
                        var msg = $"Failed reading Jira links for {blockerTicket.JiraIssueKey}: {linksErr}";
                        await SetStateAsync(requirement.Id, RequirementProcessingState.RetryPending, msg, ct);
                        await RecordEventAsync(requirement, "dependency_link_failed", false, msg, linkKey, ct);
                        return new ProvisioningResult(false, RequirementProcessingState.RetryPending,
                            createdCount, reconciledCount, linkedCount, msg, RetryEligible: true, alreadyProvisionedCount, linksRepairedCount);
                    }
                    blockerLinks = fetchedLinks;
                    blockerLinksCache[blockerTicket.JiraIssueKey] = blockerLinks;
                }

                // 1. Detect and delete any reversed managed links (e.g. ET-2 blocks ET-1 when ET-1 must block ET-2)
                var reversedLinks = blockerLinks
                    .Where(l => string.Equals(l.LinkTypeName, mapping.DependencyLinkType, StringComparison.OrdinalIgnoreCase) &&
                                string.Equals(l.InwardIssueKey, blockedTicket.JiraIssueKey, StringComparison.OrdinalIgnoreCase))
                    .ToList();

                bool hadRepair = false;
                foreach (var rev in reversedLinks)
                {
                    var (delOk, delErr) = await _jira.DeleteIssueLinkAsync(rev.LinkId, opts, ct);
                    if (!delOk)
                    {
                        var msg = $"Failed deleting reversed Jira link {rev.LinkId} ({blockedTicket.JiraIssueKey}->{blockerTicket.JiraIssueKey}): {delErr}";
                        await SetStateAsync(requirement.Id, RequirementProcessingState.RetryPending, msg, ct);
                        await RecordEventAsync(requirement, "dependency_link_failed", false, msg, linkKey, ct);
                        return new ProvisioningResult(false, RequirementProcessingState.RetryPending,
                            createdCount, reconciledCount, linkedCount, msg, RetryEligible: true, alreadyProvisionedCount, linksRepairedCount);
                    }
                    blockerLinks.Remove(rev);
                    hadRepair = true;
                    await RecordEventAsync(requirement, "dependency_reversed_removed", true,
                        $"Removed reversed link {blockedTicket.JiraIssueKey} {mapping.DependencyLinkType} {blockerTicket.JiraIssueKey} (id={rev.LinkId}).",
                        rev.LinkId, ct);
                }

                // 2. Ensure expected outward link exists on blocker (blocker blocks blocked)
                var hasExpected = blockerLinks.Any(l =>
                    string.Equals(l.LinkTypeName, mapping.DependencyLinkType, StringComparison.OrdinalIgnoreCase) &&
                    string.Equals(l.OutwardIssueKey, blockedTicket.JiraIssueKey, StringComparison.OrdinalIgnoreCase));

                if (!hasExpected)
                {
                    var (ok, err) = await _jira.CreateIssueLinkAsync(
                        blockerTicket.JiraIssueKey,
                        blockedTicket.JiraIssueKey,
                        mapping.DependencyLinkType,
                        opts,
                        ct);

                    if (!ok)
                    {
                        var msg = $"Failed creating Jira link {linkKey}: {err}";
                        await SetStateAsync(requirement.Id, RequirementProcessingState.RetryPending, msg, ct);
                        await RecordEventAsync(requirement, "dependency_link_failed", false, msg, linkKey, ct);
                        return new ProvisioningResult(false, RequirementProcessingState.RetryPending,
                            createdCount, reconciledCount, linkedCount, msg, RetryEligible: true, alreadyProvisionedCount, linksRepairedCount);
                    }

                    blockerLinks.Add(new("created-local", mapping.DependencyLinkType, blockedTicket.JiraIssueKey, null));

                    var priorEventExists = await db.RequirementSyncEvents.AsNoTracking()
                        .AnyAsync(e =>
                            e.RequirementId == requirement.RequirementId &&
                            e.RequirementVersion == requirement.Version &&
                            e.EventType == "dependency_linked" &&
                            e.State == "Succeeded" &&
                            e.ReceiptJson == linkKey, ct);

                    if (hadRepair || priorEventExists)
                    {
                        linksRepairedCount++;
                        await RecordEventAsync(requirement, "dependency_reconciled", true,
                            $"Reconciled Jira link: {blockerTicket.JiraIssueKey} {mapping.DependencyLinkType} {blockedTicket.JiraIssueKey}", linkKey, ct);
                    }
                    else
                    {
                        linkedCount++;
                        await RecordEventAsync(requirement, "dependency_linked", true,
                            $"{blockerTicket.JiraIssueKey} {mapping.DependencyLinkType} {blockedTicket.JiraIssueKey}", linkKey, ct);
                    }
                }
                else if (hadRepair)
                {
                    linksRepairedCount++;
                }
            }
        }

        // 3. When revising an existing requirement (Version > 1), remove obsolete outward dependency links between managed tickets
        if (parsed.Version > 1)
        {
            var expectedEdges = new HashSet<(string Blocker, string Blocked)>(
                TupleOrdinalIgnoreCaseComparer.Instance);
            foreach (var task in parsed.Tasks)
            {
                var blockedKey = taskTicketMap[task.Id].JiraIssueKey;
                foreach (var depTaskId in task.DependsOn)
                {
                    expectedEdges.Add((taskTicketMap[depTaskId].JiraIssueKey, blockedKey));
                }
            }

            var managedKeys = await db.RequirementJiraTickets.AsNoTracking()
                .Where(t => t.RequirementId == parsed.RequirementId && t.TaskId != "__EPIC__")
                .Select(t => t.JiraIssueKey)
                .ToListAsync(ct);
            var managedKeySet = managedKeys
                .Concat(taskTicketMap.Values.Select(t => t.JiraIssueKey))
                .ToHashSet(StringComparer.OrdinalIgnoreCase);

            foreach (var ticket in taskTicketMap.Values)
            {
                if (!blockerLinksCache.TryGetValue(ticket.JiraIssueKey, out var links))
                {
                    var (linksFound, fetchedLinks, linksErr) = await _jira.GetIssueLinksAsync(ticket.JiraIssueKey, opts, ct);
                    if (!linksFound)
                    {
                        var msg = $"Failed reading Jira links for {ticket.JiraIssueKey} during revision cleanup: {linksErr}";
                        await SetStateAsync(requirement.Id, RequirementProcessingState.RetryPending, msg, ct);
                        await RecordEventAsync(requirement, "dependency_link_failed", false, msg, ticket.JiraIssueKey, ct);
                        return new ProvisioningResult(false, RequirementProcessingState.RetryPending,
                            createdCount, reconciledCount, linkedCount, msg, RetryEligible: true, alreadyProvisionedCount, linksRepairedCount);
                    }
                    links = fetchedLinks;
                    blockerLinksCache[ticket.JiraIssueKey] = links;
                }

                var obsoleteOutward = links
                    .Where(l => string.Equals(l.LinkTypeName, mapping.DependencyLinkType, StringComparison.OrdinalIgnoreCase) &&
                                !string.IsNullOrWhiteSpace(l.OutwardIssueKey) &&
                                managedKeySet.Contains(l.OutwardIssueKey) &&
                                !expectedEdges.Contains((ticket.JiraIssueKey, l.OutwardIssueKey)))
                    .ToList();

                foreach (var obs in obsoleteOutward)
                {
                    var (delOk, delErr) = await _jira.DeleteIssueLinkAsync(obs.LinkId, opts, ct);
                    if (!delOk)
                    {
                        var msg = $"Failed deleting obsolete Jira link {obs.LinkId} ({ticket.JiraIssueKey}->{obs.OutwardIssueKey}): {delErr}";
                        await SetStateAsync(requirement.Id, RequirementProcessingState.RetryPending, msg, ct);
                        await RecordEventAsync(requirement, "dependency_link_failed", false, msg, obs.LinkId, ct);
                        return new ProvisioningResult(false, RequirementProcessingState.RetryPending,
                            createdCount, reconciledCount, linkedCount, msg, RetryEligible: true, alreadyProvisionedCount, linksRepairedCount);
                    }
                    links.Remove(obs);
                    linksRepairedCount++;
                    await RecordEventAsync(requirement, "dependency_removed_on_revision", true,
                        $"Removed obsolete dependency link {ticket.JiraIssueKey} {mapping.DependencyLinkType} {obs.OutwardIssueKey} (id={obs.LinkId}) in v{parsed.Version}.",
                        obs.LinkId, ct);
                }
            }
        }

        // Apply supersession linkage if this version supersedes earlier approved versions
        if (parsed.Version > 1)
        {
            var priorReqs = await db.IncomingRequirements
                .Where(r => r.RequirementId == parsed.RequirementId && r.Version < parsed.Version && r.SupersededByVersion == null)
                .ToListAsync(ct);
            var supNow = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            foreach (var oldReq in priorReqs)
            {
                oldReq.SupersededByVersion = parsed.Version;
                oldReq.UpdatedAtUtc = supNow;
                db.RequirementSyncEvents.Add(new RequirementSyncEvent
                {
                    RequirementId = oldReq.RequirementId,
                    RequirementVersion = oldReq.Version,
                    EventType = "requirement_superseded",
                    State = "Succeeded",
                    Message = $"Superseded by v{parsed.Version}.",
                    ReceiptJson = parsed.PayloadHash
                });
            }
            if (priorReqs.Count > 0)
                await db.SaveChangesAsync(ct);
        }

        await SetStateAsync(requirement.Id, RequirementProcessingState.Completed, null, ct);
        var receipt = JsonSerializer.Serialize(new
        {
            requirementId = parsed.RequirementId,
            version = parsed.Version,
            projectId = parsed.ProjectId,
            jiraProjectKey = mapping.JiraProjectKey,
            payloadHash = parsed.PayloadHash,
            publicationPrNumber = requirement.PublicationPrNumber,
            mergeCommitSha = requirement.MergeCommitSha,
            blobSha = requirement.BlobSha,
            createdCount,
            reconciledCount,
            linkedCount,
            tickets = taskTicketMap.ToDictionary(kv => kv.Key, kv => kv.Value.JiraIssueKey)
        }, FactoryJson.Options);
        var summaryMsg = $"Provisioned {taskTicketMap.Count} task ticket(s) (created={createdCount}, alreadyProvisioned={alreadyProvisionedCount}, reconciledTickets={reconciledCount}, linksCreated={linkedCount}, linksRepaired={linksRepairedCount}). Tickets left in non-executable initial status '{mapping.InitialStatus}' for manual Jira review.";
        await RecordEventAsync(requirement, "provisioning_completed", true, summaryMsg, receipt, ct);
        return new ProvisioningResult(true, RequirementProcessingState.Completed, createdCount, reconciledCount, linkedCount, summaryMsg,
            AlreadyProvisionedTickets: alreadyProvisionedCount, LinksRepaired: linksRepairedCount);
    }

    private async Task<(bool Success, bool Created, bool Reconciled, RequirementJiraTicket? Ticket, ProvisioningResult? FailureResult)>
        EnsureJiraTicketAsync(
            IncomingRequirement requirement,
            RequirementJiraMapping mapping,
            string taskId,
            string issueType,
            string summary,
            string description,
            string? parentIssueKey,
            string[] baseLabels,
            string[] components,
            JiraConnectionOptions opts,
            CancellationToken ct)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var correlationKey = CanonicalJsonHasher.ComputeCorrelationKey(
            requirement.ProjectId, requirement.RequirementId, requirement.Version, taskId);
        var correlationToken = CanonicalJsonHasher.BuildCorrelationToken(
            requirement.ProjectId, requirement.RequirementId, requirement.Version, taskId);
        var correlationLabel = $"{mapping.CorrelationLabelPrefix}{correlationKey}";

        // 1. Check local database mapping for this exact version
        var existingLocal = await db.RequirementJiraTickets.AsNoTracking()
            .FirstOrDefaultAsync(t =>
                t.RequirementId == requirement.RequirementId &&
                t.RequirementVersion == requirement.Version &&
                t.TaskId == taskId, ct);
        if (existingLocal is not null)
        {
            if (requirement.Version <= 1)
                return (true, false, false, existingLocal, null);

            var alreadyUpdated = await db.RequirementSyncEvents.AsNoTracking()
                .AnyAsync(e =>
                    e.RequirementId == requirement.RequirementId &&
                    e.RequirementVersion == requirement.Version &&
                    e.EventType == "jira_ticket_updated" &&
                    e.State == "Succeeded" &&
                    e.ReceiptJson == existingLocal.JiraIssueKey, ct);
            if (alreadyUpdated)
                return (true, false, false, existingLocal, null);

            var retryReconcile = await ReconcileExistingJiraIssueAsync(
                db, requirement, mapping, taskId, correlationKey, correlationLabel,
                existingLocal.JiraIssueId, existingLocal.JiraIssueKey, existingLocal.JiraBrowseUrl,
                existingLocal.IssueType, summary, description, baseLabels, components,
                priorVersion: null, persistTicket: false, existingTicket: existingLocal, opts, ct);
            return retryReconcile;
        }

        // 1b. For requirement revisions (vN where N > 1), reconcile surviving prior-version Jira ticket in-place (never duplicate)
        if (requirement.Version > 1)
        {
            var priorTicket = await db.RequirementJiraTickets.AsNoTracking()
                .Where(t =>
                    t.RequirementId == requirement.RequirementId &&
                    t.RequirementVersion < requirement.Version &&
                    t.TaskId == taskId)
                .OrderByDescending(t => t.RequirementVersion)
                .FirstOrDefaultAsync(ct);
            if (priorTicket is not null)
            {
                return await ReconcileExistingJiraIssueAsync(
                    db, requirement, mapping, taskId, correlationKey, correlationLabel,
                    priorTicket.JiraIssueId, priorTicket.JiraIssueKey, priorTicket.JiraBrowseUrl,
                    priorTicket.IssueType, summary, description, baseLabels, components,
                    priorVersion: priorTicket.RequirementVersion, persistTicket: true, existingTicket: null, opts, ct);
            }
        }

        // 2. Reconcile against Jira before issuing POST /issue to handle crash/restart or partial failure
        var jql = $"project = \"{mapping.JiraProjectKey}\" AND labels = \"{correlationLabel}\"";
        var matches = await _jira.SearchIssuesAsync(jql, 5, opts, ct);
        if (matches.Count == 0 && requirement.Version > 1)
        {
            for (var prevVer = requirement.Version - 1; prevVer >= 1; prevVer--)
            {
                var prevKey = CanonicalJsonHasher.ComputeCorrelationKey(
                    requirement.ProjectId, requirement.RequirementId, prevVer, taskId);
                var prevLabel = $"{mapping.CorrelationLabelPrefix}{prevKey}";
                var prevJql = $"project = \"{mapping.JiraProjectKey}\" AND labels = \"{prevLabel}\"";
                var prevMatches = await _jira.SearchIssuesAsync(prevJql, 5, opts, ct);
                if (prevMatches.Count > 1)
                {
                    matches = prevMatches;
                    break;
                }
                if (prevMatches.Count == 1)
                {
                    var foundPrev = prevMatches[0];
                    return await ReconcileExistingJiraIssueAsync(
                        db, requirement, mapping, taskId, correlationKey, correlationLabel,
                        foundPrev.Id, foundPrev.Key, foundPrev.BrowseUrl, foundPrev.IssueType,
                        summary, description, baseLabels, components,
                        priorVersion: prevVer, persistTicket: true, existingTicket: null, opts, ct);
                }
            }
        }

        if (matches.Count > 1)
        {
            var msg = $"Ambiguous Jira state for {taskId} ({correlationLabel}): found {matches.Count} matching issues ({string.Join(", ", matches.Select(m => m.Key))}). Operator intervention required.";
            await SetStateAsync(requirement.Id, RequirementProcessingState.ManualInterventionRequired, msg, ct);
            await RecordEventAsync(requirement, "jira_reconciliation_ambiguous", false, msg, null, ct);
            return (false, false, false, null,
                new ProvisioningResult(false, RequirementProcessingState.ManualInterventionRequired, 0, 0, 0, msg));
        }

        if (matches.Count == 1)
        {
            var reconciled = matches[0];
            if (requirement.Version > 1)
            {
                return await ReconcileExistingJiraIssueAsync(
                    db, requirement, mapping, taskId, correlationKey, correlationLabel,
                    reconciled.Id, reconciled.Key, reconciled.BrowseUrl, reconciled.IssueType,
                    summary, description, baseLabels, components,
                    priorVersion: null, persistTicket: true, existingTicket: null, opts, ct);
            }

            if (reconciled.Labels.Contains(mapping.ReadyForAiLabel, StringComparer.OrdinalIgnoreCase))
            {
                var warn = $"Manual review gate warning: reconciled issue {reconciled.Key} unexpectedly carries ready-for-ai label '{mapping.ReadyForAiLabel}'.";
                await RecordEventAsync(requirement, "review_gate_warning", false, warn, reconciled.Key, ct);
            }
            var ticket = await PersistTicketAsync(db, requirement, taskId, correlationKey, reconciled.Id, reconciled.Key,
                reconciled.BrowseUrl, reconciled.IssueType, reconciled.Status, ct);
            await RecordEventAsync(requirement, "jira_ticket_reconciled", true,
                $"Reconciled existing Jira issue {reconciled.Key} for {taskId} (correlation={correlationLabel}).",
                reconciled.Key, ct);
            return (true, false, true, ticket, null);
        }

        // 3. Create new issue in non-executable initial status (never include ReadyForAiLabel)
        var labels = baseLabels.Append(correlationLabel)
            .Where(l => !string.Equals(l, mapping.ReadyForAiLabel, StringComparison.OrdinalIgnoreCase))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();

        var created = await _jira.CreateIssueAsync(
            mapping.JiraProjectKey,
            summary,
            description,
            issueType,
            priority: null,
            labels,
            components,
            parentIssueKey,
            mapping.CorrelationFieldId,
            correlationToken,
            opts,
            ct);

        if (!created.Success)
        {
            if (created.AmbiguousNetworkFailure)
            {
                // Reconcile immediately after ambiguous failure (lost HTTP response case)
                var postSearch = await _jira.SearchIssuesAsync(jql, 5, opts, ct);
                if (postSearch.Count == 1)
                {
                    var found = postSearch[0];
                    var ticket = await PersistTicketAsync(db, requirement, taskId, correlationKey, found.Id, found.Key,
                        found.BrowseUrl, found.IssueType, found.Status, ct);
                    await RecordEventAsync(requirement, "jira_ticket_reconciled_after_timeout", true,
                        $"Recovered lost Jira create response for {taskId}: verified existing issue {found.Key}.",
                        found.Key, ct);
                    return (true, false, true, ticket, null);
                }

                var msg = $"Ambiguous Jira create response for {taskId} and reconciliation found {postSearch.Count} match(es). Halting create retries to prevent duplicate tickets.";
                await SetStateAsync(requirement.Id, RequirementProcessingState.ManualInterventionRequired, msg, ct);
                await RecordEventAsync(requirement, "jira_create_ambiguous", false, msg, null, ct);
                return (false, false, false, null,
                    new ProvisioningResult(false, RequirementProcessingState.ManualInterventionRequired, 0, 0, 0, msg));
            }

            var errMsg = $"Jira create failed for {taskId}: {created.Error}";
            var transient = created.Error?.Contains("429", StringComparison.OrdinalIgnoreCase) == true ||
                            created.Error?.Contains("503", StringComparison.OrdinalIgnoreCase) == true ||
                            created.Error?.Contains("502", StringComparison.OrdinalIgnoreCase) == true;
            var nextState = transient ? RequirementProcessingState.RetryPending : RequirementProcessingState.Blocked;
            await SetStateAsync(requirement.Id, nextState, errMsg, ct);
            await RecordEventAsync(requirement, "jira_create_failed", false, errMsg, null, ct);
            return (false, false, false, null,
                new ProvisioningResult(false, nextState, 0, 0, 0, errMsg, RetryEligible: transient));
        }

        // Verify newly created issue remains non-executable and capture initial status
        var verify = await _jira.GetIssueAsync(created.Key!, opts, ct);
        var initialStatus = verify.Exists && verify.Issue is not null ? verify.Issue.Status : mapping.InitialStatus;
        var persisted = await PersistTicketAsync(db, requirement, taskId, correlationKey,
            created.Id ?? created.Key!, created.Key!, created.BrowseUrl ?? _jira.BrowseUrlFor(opts, created.Key!),
            issueType, initialStatus, ct);

        await RecordEventAsync(requirement, "jira_ticket_created", true,
            $"Created {issueType} {created.Key} for {taskId} in review status '{initialStatus}' (manual gate preserved).",
            created.Key, ct);
        return (true, true, false, persisted, null);
    }

    private async Task<(bool Success, bool Created, bool Reconciled, RequirementJiraTicket? Ticket, ProvisioningResult? FailureResult)>
        ReconcileExistingJiraIssueAsync(
            FactoryCentralDbContext db,
            IncomingRequirement requirement,
            RequirementJiraMapping mapping,
            string taskId,
            string correlationKey,
            string correlationLabel,
            string jiraIssueId,
            string jiraIssueKey,
            string? browseUrl,
            string issueType,
            string summary,
            string description,
            string[] baseLabels,
            string[] components,
            int? priorVersion,
            bool persistTicket,
            RequirementJiraTicket? existingTicket,
            JiraConnectionOptions opts,
            CancellationToken ct)
    {
        var (exists, liveIssue, getErr) = await _jira.GetIssueAsync(jiraIssueKey, opts, ct);
        if (!exists || liveIssue is null)
        {
            var notFound = getErr?.Contains("not found", StringComparison.OrdinalIgnoreCase) == true;
            var nextState = notFound
                ? RequirementProcessingState.ManualInterventionRequired
                : RequirementProcessingState.RetryPending;
            var msg = $"Cannot reconcile surviving Jira issue {jiraIssueKey} for {taskId} (v{requirement.Version}): {getErr ?? "issue unavailable"}.";
            await SetStateAsync(requirement.Id, nextState, msg, ct);
            await RecordEventAsync(requirement, "jira_update_failed", false, msg, jiraIssueKey, ct);
            return (false, false, false, null,
                new ProvisioningResult(false, nextState, 0, 0, 0, msg, RetryEligible: !notFound));
        }

        var mergedLabels = liveIssue.Labels
            .Concat(baseLabels)
            .Append(correlationLabel)
            .Where(l => !string.IsNullOrWhiteSpace(l))
            .Select(l => l.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();

        var (updOk, updTransient, updErr) = await _jira.UpdateIssueAsync(
            jiraIssueKey, summary, description, mergedLabels, components, opts, ct);
        if (!updOk)
        {
            var nextState = updTransient ? RequirementProcessingState.RetryPending : RequirementProcessingState.Blocked;
            var msg = updErr ?? $"Jira update failed for {jiraIssueKey}.";
            await SetStateAsync(requirement.Id, nextState, msg, ct);
            await RecordEventAsync(requirement, "jira_update_failed", false, msg, jiraIssueKey, ct);
            return (false, false, false, null,
                new ProvisioningResult(false, nextState, 0, 0, 0, msg, RetryEligible: updTransient));
        }

        var persisted = existingTicket ?? await PersistTicketAsync(
            db,
            requirement,
            taskId,
            correlationKey,
            string.IsNullOrWhiteSpace(liveIssue.Id) ? jiraIssueId : liveIssue.Id,
            liveIssue.Key,
            string.IsNullOrWhiteSpace(liveIssue.BrowseUrl) ? (browseUrl ?? _jira.BrowseUrlFor(opts, liveIssue.Key)) : liveIssue.BrowseUrl,
            string.IsNullOrWhiteSpace(liveIssue.IssueType) ? issueType : liveIssue.IssueType,
            liveIssue.Status,
            ct);

        var verNote = priorVersion.HasValue ? $" (v{priorVersion.Value} -> v{requirement.Version})" : $" (v{requirement.Version})";
        await RecordEventAsync(requirement, "jira_ticket_updated", true,
            $"Updated existing {persisted.IssueType} {persisted.JiraIssueKey} for {taskId}{verNote} without duplicating ticket.",
            persisted.JiraIssueKey, ct);
        return (true, false, true, persisted, null);
    }

    private sealed class TupleOrdinalIgnoreCaseComparer : IEqualityComparer<(string Blocker, string Blocked)>
    {
        public static readonly TupleOrdinalIgnoreCaseComparer Instance = new();

        public bool Equals((string Blocker, string Blocked) x, (string Blocker, string Blocked) y) =>
            string.Equals(x.Blocker, y.Blocker, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(x.Blocked, y.Blocked, StringComparison.OrdinalIgnoreCase);

        public int GetHashCode((string Blocker, string Blocked) obj) =>
            HashCode.Combine(
                StringComparer.OrdinalIgnoreCase.GetHashCode(obj.Blocker),
                StringComparer.OrdinalIgnoreCase.GetHashCode(obj.Blocked));
    }

    private static async Task<RequirementJiraTicket> PersistTicketAsync(
        FactoryCentralDbContext db,
        IncomingRequirement requirement,
        string taskId,
        string correlationKey,
        string jiraId,
        string jiraKey,
        string browseUrl,
        string issueType,
        string initialStatus,
        CancellationToken ct)
    {
        var ticket = new RequirementJiraTicket
        {
            RequirementId = requirement.RequirementId,
            RequirementVersion = requirement.Version,
            ProjectId = requirement.ProjectId,
            TaskId = taskId,
            CorrelationKey = correlationKey,
            JiraIssueId = jiraId,
            JiraIssueKey = jiraKey,
            JiraBrowseUrl = browseUrl,
            IssueType = issueType,
            InitialStatus = initialStatus
        };
        db.RequirementJiraTickets.Add(ticket);
        await db.SaveChangesAsync(ct);
        return ticket;
    }

    private async Task SetStateAsync(Guid requirementDbId, RequirementProcessingState state, string? lastError, CancellationToken ct)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var entity = await db.IncomingRequirements.FirstOrDefaultAsync(r => r.Id == requirementDbId, ct);
        if (entity is null) return;
        entity.ProcessingState = state;
        if (lastError is not null) entity.LastError = lastError;
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        if (state == RequirementProcessingState.Completed) entity.CompletedAtUtc = now;
        entity.UpdatedAtUtc = now;
        await db.SaveChangesAsync(ct);
    }

    private async Task RecordEventAsync(
        IncomingRequirement requirement,
        string eventType,
        bool success,
        string detail,
        string? jiraKey,
        CancellationToken ct)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        db.RequirementSyncEvents.Add(new RequirementSyncEvent
        {
            RequirementId = requirement.RequirementId,
            RequirementVersion = requirement.Version,
            EventType = eventType,
            State = success ? "Succeeded" : "Failed",
            Message = detail,
            ReceiptJson = jiraKey
        });
        await db.SaveChangesAsync(ct);
    }

    private static List<string> ValidateJiraMetadata(RequirementJiraMapping mapping, JiraProjectMetadataDto meta)
    {
        var errors = new List<string>();
        if (meta.IssueTypes.Length > 0)
        {
            if (mapping.CreateParentEpic && !meta.IssueTypes.Contains(mapping.EpicIssueType, StringComparer.OrdinalIgnoreCase))
                errors.Add($"Epic issue type '{mapping.EpicIssueType}' not found in project {meta.ProjectKey} (available: {string.Join(", ", meta.IssueTypes)}).");
            if (!meta.IssueTypes.Contains(mapping.TaskIssueType, StringComparer.OrdinalIgnoreCase))
                errors.Add($"Task issue type '{mapping.TaskIssueType}' not found in project {meta.ProjectKey} (available: {string.Join(", ", meta.IssueTypes)}).");
        }
        if (meta.Statuses.Length > 0 && !meta.Statuses.Contains(mapping.InitialStatus, StringComparer.OrdinalIgnoreCase))
        {
            errors.Add($"Initial review status '{mapping.InitialStatus}' not found in Jira statuses.");
        }
        if (meta.LinkTypes.Length > 0 && !meta.LinkTypes.Contains(mapping.DependencyLinkType, StringComparer.OrdinalIgnoreCase))
        {
            errors.Add($"Dependency link type '{mapping.DependencyLinkType}' not found in Jira (available: {string.Join(", ", meta.LinkTypes)}).");
        }
        return errors;
    }

    private static string[] ParseLabels(string json, string readyForAiLabel) =>
        ParseStringArray(json)
            .Where(l => !string.Equals(l, readyForAiLabel, StringComparison.OrdinalIgnoreCase))
            .ToArray();

    private static string[] ParseStringArray(string json)
    {
        try
        {
            return (JsonSerializer.Deserialize<string[]>(json, FactoryJson.Options) ?? [])
                .Where(s => !string.IsNullOrWhiteSpace(s))
                .Select(s => s.Trim())
                .ToArray();
        }
        catch
        {
            return [];
        }
    }

    public static PlannedJiraTicketSpec[] BuildPlannedTickets(
        IncomingRequirement req,
        ParsedApprovedRequirement parsed,
        RequirementJiraMapping mapping,
        DesignArtifactManifest? designManifest = null)
    {
        var baseLabels = ParseLabels(mapping.LabelsJson, mapping.ReadyForAiLabel);
        var components = ParseStringArray(mapping.ComponentsJson);
        var list = new List<PlannedJiraTicketSpec>();

        string? epicTaskId = null;
        if (mapping.CreateParentEpic)
        {
            epicTaskId = "__EPIC__";
            list.Add(new PlannedJiraTicketSpec(
                TaskId: epicTaskId,
                Kind: "epic",
                IssueType: mapping.EpicIssueType,
                InitialStatus: mapping.InitialStatus,
                Summary: $"[{parsed.RequirementId}] {parsed.Title}",
                Description: BuildEpicDescription(req, parsed, designManifest),
                TechnicalRequirements: parsed.TechnicalRequirements,
                AcceptanceCriteria: parsed.AcceptanceCriteria,
                Tests: parsed.TestingRequirements,
                Dependencies: [],
                DependencyLinkType: mapping.DependencyLinkType,
                CorrelationToken: CanonicalJsonHasher.BuildCorrelationToken(parsed.ProjectId, parsed.RequirementId, parsed.Version, epicTaskId),
                Labels: baseLabels,
                Components: components,
                ParentTaskId: null,
                IsEpic: true));
        }

        foreach (var task in parsed.Tasks)
        {
            var blocksTasks = parsed.Tasks
                .Where(other => other.DependsOn.Contains(task.Id, StringComparer.Ordinal))
                .Select(other => other.Id)
                .ToArray();

            list.Add(new PlannedJiraTicketSpec(
                TaskId: task.Id,
                Kind: task.Kind,
                IssueType: mapping.TaskIssueType,
                InitialStatus: mapping.InitialStatus,
                Summary: $"[{task.Id}] {task.Title}",
                Description: BuildTaskDescription(req, parsed, task, designManifest),
                TechnicalRequirements: task.TechnicalRequirements,
                AcceptanceCriteria: task.AcceptanceCriteria,
                Tests: task.Tests,
                Dependencies: task.DependsOn,
                DependencyLinkType: mapping.DependencyLinkType,
                CorrelationToken: CanonicalJsonHasher.BuildCorrelationToken(parsed.ProjectId, parsed.RequirementId, parsed.Version, task.Id),
                Labels: baseLabels,
                Components: components,
                ParentTaskId: epicTaskId,
                IsEpic: false,
                BlocksTasks: blocksTasks));
        }

        return list.ToArray();
    }

    public static string[] FilterProductOutOfScope(string[]? outOfScope) =>
        (outOfScope ?? [])
            .Where(s => !string.IsNullOrWhiteSpace(s) && !IsDryRunOnlyConstraint(s))
            .ToArray();

    private static bool IsDryRunOnlyConstraint(string item) =>
        item.Contains("dry-run", StringComparison.OrdinalIgnoreCase) ||
        item.Contains("dry run", StringComparison.OrdinalIgnoreCase);

    public static string BuildEpicDescription(
        IncomingRequirement req,
        ParsedApprovedRequirement parsed,
        DesignArtifactManifest? designManifest = null)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"Requirement ID: {parsed.RequirementId} (v{parsed.Version})");
        sb.AppendLine($"Project: {parsed.ProjectId}");
        sb.AppendLine($"Source Repository: {parsed.SourceRepository} @ {parsed.SourceCommit}");
        sb.AppendLine($"Knowledge Snapshot: {parsed.KnowledgeCommit} (Revision {parsed.KnowledgeRevision})");
        sb.AppendLine($"GitHub Requirement Source: {req.GitHubBlobUrl}");
        if (req.PublicationPrNumber.HasValue)
            sb.AppendLine($"Publication PR: #{req.PublicationPrNumber} (merge: {req.MergeCommitSha ?? req.GitHubCommitSha})");
        sb.AppendLine($"Payload SHA-256: {parsed.PayloadHash}");
        if (designManifest is not null && designManifest.VisualRequired)
        {
            sb.AppendLine($"Design Artifact ID: {designManifest.DesignArtifactId}");
            sb.AppendLine($"Design Version: {designManifest.DesignVersion}");
            sb.AppendLine($"Design Bundle SHA-256: {designManifest.ArtifactBundleSha256}");
            if (!string.IsNullOrWhiteSpace(designManifest.ManifestPath))
                sb.AppendLine($"Design Manifest: {designManifest.ManifestPath} (sha256: {designManifest.ManifestSha256})");
            if (designManifest.ReferenceHtml is not null)
                sb.AppendLine($"HTML Prototype Link: {designManifest.ReferenceHtml.ImmutableBlobUrl ?? designManifest.ReferenceHtml.Path} (sha256: {designManifest.ReferenceHtml.Sha256})");
            if (designManifest.Screens.Count > 0)
            {
                sb.AppendLine($"Design Screens ({designManifest.Screens.Count}):");
                foreach (var scr in designManifest.Screens)
                {
                    sb.AppendLine($"- [{scr.ScreenId}] {scr.Name} (route={scr.Route ?? "/"}, assets={scr.SafeAssets.Count})");
                    foreach (var asset in scr.SafeAssets)
                        sb.AppendLine($"  * {asset.Role} ({asset.Viewport}/{asset.Theme}/{asset.State}): {asset.ImmutableBlobUrl ?? asset.Path} [sha256={asset.Sha256}]");
                }
            }
        }
        sb.AppendLine();
        sb.AppendLine($"Objective: {parsed.Objective}");
        sb.AppendLine();
        sb.AppendLine("Scope:");
        foreach (var s in parsed.Scope) sb.AppendLine($"- {s}");
        sb.AppendLine();
        sb.AppendLine("Out of Scope (Product Constraints):");
        foreach (var o in FilterProductOutOfScope(parsed.OutOfScope)) sb.AppendLine($"- {o}");
        sb.AppendLine();
        sb.AppendLine("Functional Requirements:");
        foreach (var f in parsed.FunctionalRequirements) sb.AppendLine($"- {f}");
        sb.AppendLine();
        sb.AppendLine("Technical Requirements:");
        foreach (var t in parsed.TechnicalRequirements) sb.AppendLine($"- {t}");
        sb.AppendLine();
        sb.AppendLine("Acceptance Criteria:");
        foreach (var a in parsed.AcceptanceCriteria) sb.AppendLine($"- {a}");
        sb.AppendLine();
        sb.AppendLine("Testing Requirements:");
        foreach (var ts in parsed.TestingRequirements) sb.AppendLine($"- {ts}");
        return sb.ToString();
    }

    public static string BuildTaskDescription(
        IncomingRequirement req,
        ParsedApprovedRequirement parsed,
        ParsedApprovedTask task,
        DesignArtifactManifest? designManifest = null)
    {
        var blocksTasks = parsed.Tasks
            .Where(t => t.DependsOn.Contains(task.Id, StringComparer.Ordinal))
            .Select(t => t.Id)
            .ToArray();

        var sb = new StringBuilder();
        sb.AppendLine($"Requirement ID: {parsed.RequirementId} (v{parsed.Version})");
        sb.AppendLine($"Feature Task: {task.Id} (kind: {task.Kind})");
        sb.AppendLine($"Project: {parsed.ProjectId}");
        sb.AppendLine($"Correlation Key: {CanonicalJsonHasher.BuildCorrelationToken(parsed.ProjectId, parsed.RequirementId, parsed.Version, task.Id)}");
        sb.AppendLine($"Source Pin: {parsed.SourceRepository} @ {parsed.SourceCommit}");
        sb.AppendLine($"Knowledge Pin: {parsed.KnowledgeCommit} (Revision {parsed.KnowledgeRevision})");
        sb.AppendLine($"GitHub Requirement Source: {req.GitHubBlobUrl}");
        if (req.PublicationPrNumber.HasValue)
            sb.AppendLine($"Publication PR: #{req.PublicationPrNumber} (merge: {req.MergeCommitSha ?? req.GitHubCommitSha})");
        sb.AppendLine($"Impacted Modules: {string.Join(", ", task.ModuleIds)}");
        sb.AppendLine($"Blocked by: {(task.DependsOn.Length == 0 ? "None" : string.Join(", ", task.DependsOn))}");
        if (blocksTasks.Length > 0)
            sb.AppendLine($"Blocks: {string.Join(", ", blocksTasks)}");
        sb.AppendLine();
        sb.AppendLine("Deliverable:");
        sb.AppendLine(task.Deliverable);
        sb.AppendLine();
        sb.AppendLine("Feature Scope & Description:");
        sb.AppendLine(task.Description);
        foreach (var sc in task.Scope) sb.AppendLine($"- {sc}");
        sb.AppendLine();
        sb.AppendLine("Technical Requirements:");
        foreach (var tr in task.TechnicalRequirements) sb.AppendLine($"- {tr}");
        sb.AppendLine();
        sb.AppendLine("Shared Requirement Constraints:");
        foreach (var gtr in parsed.TechnicalRequirements) sb.AppendLine($"- {gtr}");
        var productOutOfScope = FilterProductOutOfScope(parsed.OutOfScope);
        if (productOutOfScope.Length > 0)
        {
            sb.AppendLine();
            sb.AppendLine("Out of Scope (Product Constraints):");
            foreach (var o in productOutOfScope) sb.AppendLine($"- {o}");
        }
        sb.AppendLine();
        sb.AppendLine("Acceptance Criteria:");
        foreach (var a in task.AcceptanceCriteria) sb.AppendLine($"- {a}");
        sb.AppendLine();
        sb.AppendLine("Testing Instructions:");
        foreach (var ts in task.Tests) sb.AppendLine($"- {ts}");
        foreach (var gts in parsed.TestingRequirements) sb.AppendLine($"- [Suite] {gts}");
        var parsedPayloadSnapshot = JsonSerializer.Serialize(new
        {
            projectName = parsed.ProjectName,
            title = parsed.Title,
            objective = parsed.Objective,
            scope = parsed.Scope,
            outOfScope = parsed.OutOfScope,
            functionalRequirements = parsed.FunctionalRequirements,
            technicalRequirements = parsed.TechnicalRequirements,
            impactedModules = parsed.ImpactedModules,
            newModules = parsed.NewModules,
            acceptanceCriteria = parsed.AcceptanceCriteria,
            testingRequirements = parsed.TestingRequirements,
            tasks = new[] { new { title = task.Title, description = task.Description, scope = task.Scope, technicalRequirements = task.TechnicalRequirements, acceptanceCriteria = task.AcceptanceCriteria } }
        }, FactoryJson.Options);
        if (designManifest is not null && designManifest.VisualRequired)
        {
            var binding = designManifest.TaskBindings.FirstOrDefault(b =>
                string.Equals(b.TaskId, task.Id, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(b.TaskTitle, task.Title, StringComparison.OrdinalIgnoreCase));
            var boundScreens = designManifest.ResolveScreensForTask(task.Id, task.Title);

            if (binding is { ExplicitNonUi: true } || boundScreens.Count == 0)
            {
                sb.AppendLine();
                sb.AppendLine("Design Scope: Non-UI task (no approved design screens bound to this ticket).");
            }
            else
            {
                sb.AppendLine();
                sb.AppendLine("Immutable UI/UX Design Reference:");
                sb.AppendLine($"- Design Artifact ID: {designManifest.DesignArtifactId}");
                sb.AppendLine($"- Design Version: {designManifest.DesignVersion}");
                sb.AppendLine($"- Pinned Knowledge Commit: {designManifest.KnowledgeCommit}");
                sb.AppendLine($"- Design Bundle SHA-256: {designManifest.ArtifactBundleSha256}");
                if (designManifest.ReferenceHtml is not null)
                    sb.AppendLine($"- Executable HTML Prototype: {designManifest.ReferenceHtml.ImmutableBlobUrl ?? designManifest.ReferenceHtml.Path} (sha256: {designManifest.ReferenceHtml.Sha256})");
                sb.AppendLine($"- Affected Screens: {string.Join(", ", boundScreens.Select(s => $"{s.ScreenId} ({s.Name} @ {s.Route ?? "/"})"))}");
                foreach (var screen in boundScreens)
                {
                    sb.AppendLine($"- Screen '{screen.ScreenId}' ({screen.Name}):");
                    foreach (var asset in screen.SafeAssets)
                        sb.AppendLine($"  * Design Link [{asset.Role}/{asset.Viewport}/{asset.Theme}/{asset.State}]: {asset.ImmutableBlobUrl ?? asset.Path} (sha256: {asset.Sha256})");
                    foreach (var inter in screen.SafeInteractionSpecs)
                        sb.AppendLine($"  * Interaction Spec: {inter}");
                    foreach (var ac in screen.SafeAcceptanceCriteria)
                        sb.AppendLine($"  * Design Acceptance Criteria: {ac}");
                }
            }
        }
        else
        {
            var designIntent = DesignIntentExtractor.Extract(
                parsed.ProjectId, parsed.RequirementId, parsed.Version, parsed.PayloadHash, parsedPayloadSnapshot,
                taskSummary: task.Title, taskDescription: task.Description);
            if (designIntent.IsUiProject)
            {
                var shortHash = parsed.PayloadHash.Length >= 8 ? parsed.PayloadHash[..8] : parsed.PayloadHash;
                sb.AppendLine();
                sb.AppendLine("Immutable UI/UX Design Reference:");
                sb.AppendLine($"- Design Artifact ID: DES-{parsed.RequirementId}-v{parsed.Version}-{shortHash}");
                sb.AppendLine($"- Brand Identity: {designIntent.BrandName} ({designIntent.AppArchetype}, layout={designIntent.LayoutArchitecture}, themes={string.Join("/", designIntent.SupportedThemes)})");
                sb.AppendLine($"- Expected Screens: {string.Join(", ", designIntent.Screens.Select(s => $"{s.Label} ({s.Path})"))}");
                sb.AppendLine($"- Core Components: {string.Join(", ", designIntent.Components.Select(c => c.Name))}");
            }
        }
        sb.AppendLine();
        sb.AppendLine("Manual Review Gate: Review requirements, dependencies and acceptance criteria in Jira before marking Ready for AI.");
        return sb.ToString();
    }
}
