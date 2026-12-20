using System.Text.Json;
using System.Text.RegularExpressions;
using FactoryCentral.Application.Contracts;
using FactoryCentral.Domain.Execution;
using FactoryCentral.Domain.Requirements;
using FactoryCentral.Infrastructure.ControlCenter;
using FactoryCentral.Infrastructure.Execution;
using FactoryCentral.Infrastructure.GitHub;
using FactoryCentral.Infrastructure.Jira;
using FactoryCentral.Infrastructure.Onboarding;
using FactoryCentral.Infrastructure.Persistence;
using FactoryCentral.Infrastructure.Security;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace FactoryCentral.Infrastructure.Requirements;

public sealed record RequirementSourceConfigInput(
    string RepoOwner,
    string RepoName,
    string Branch,
    string ApprovedPathPrefix,
    string[] AuthorizedPublishers,
    bool RequireCommitSignature,
    int PollingIntervalSeconds,
    bool IsEnabled,
    Guid? CredentialId,
    long? ExpectedRepositoryId = null,
    long[]? AuthorizedActorIds = null,
    string[]? AllowedProjectIds = null,
    bool RequireMergedPrProvenance = true);

public sealed record JiraMappingUpsertInput(
    string ProjectId,
    string JiraProjectKey,
    string EpicIssueType = "Epic",
    string TaskIssueType = "Task",
    string StoryIssueType = "Story",
    string SubTaskIssueType = "Sub-task",
    string[]? Components = null,
    string[]? Labels = null,
    string InitialStatus = "To Do",
    string DependencyLinkType = "Blocks",
    string ReadyForAiStatus = "To Do",
    string ReadyForAiLabel = "ready-for-ai",
    string CorrelationLabelPrefix = "fc-ref-",
    string? CorrelationFieldId = null,
    bool CreateParentEpic = false,
    bool IsActive = true);

public sealed record DryRunValidationCheckDto(
    string Name,
    string State,
    string Detail);

public sealed record DryRunProvenanceDto(
    bool Verified,
    int? PullRequestNumber,
    string? PullRequestUrl,
    string? MergeCommitSha,
    string? Branch,
    string? ActorLogin,
    long? ActorId,
    string? MergedByLogin,
    long? MergedById,
    string? CommitSha,
    string Detail);

public sealed record DryRunJiraMappingSummaryDto(
    bool JiraConfigured,
    bool JiraConnected,
    string JiraConnectionDetail,
    bool MappingFound,
    string? ProjectId,
    string? JiraProjectKey,
    string? TaskIssueType,
    string? InitialStatus,
    string? DependencyLinkType,
    bool CreateParentEpic,
    string? ValidationDetail,
    long? LastVerifiedAtUtc = null);

public sealed record DryRunDependencyEdgeDto(
    string TaskId,
    string Title,
    string[] DependsOn);

public sealed record DryRunExistingIssueDto(
    string TaskId,
    string JiraIssueKey,
    string JiraBrowseUrl,
    string IssueType,
    string InitialStatus);

public sealed record BaselineEvaluationResult(
    string Classification,
    bool Compatible,
    string Detail);

public sealed record DryRunRequirementPreviewDto(
    string GitHubPath,
    string? GitHubBlobUrl,
    string? RequirementId,
    int? Version,
    string? Title,
    string? ProjectId,
    string? Objective,
    string? SourceRepository,
    string? SourceCommit,
    string? KnowledgeCommit,
    int? KnowledgeRevision,
    string? PayloadHash,
    string OverallState,
    bool WillProvision,
    DryRunValidationCheckDto[] Checks,
    DryRunProvenanceDto Provenance,
    DryRunJiraMappingSummaryDto Jira,
    PlannedJiraTicketSpec[] PlannedTickets,
    DryRunDependencyEdgeDto[] DependencyGraph,
    string[] RawLogs,
    string UnifiedStatus = "Ready for Review",
    string? SourceBranch = null,
    string? ReviewedFingerprint = null,
    bool ReviewValid = false,
    string? ReviewInvalidationReason = null,
    int DependencyLinkCount = 0,
    int WaveCount = 0,
    DryRunExistingIssueDto[]? ExistingIssues = null,
    string BaselineClassification = "UNKNOWN",
    string? BaselineDetail = null);

public sealed record SyncRunReportDto(
    bool Success,
    bool ValidateOnly,
    bool RateLimited,
    int FilesScanned,
    int DiscoveredCount,
    int ValidatedCount,
    int ProvisionedCount,
    int RetriedCount,
    int RejectedOrBlockedCount,
    string[] Messages,
    long CompletedAtUtc,
    int RejectedCount = 0,
    int BlockedCount = 0,
    int PlannedJiraTicketsCount = 0,
    DryRunRequirementPreviewDto[]? Previews = null,
    int CreatedCount = 0,
    int AlreadyProvisionedCount = 0,
    int ReconciledCount = 0,
    int SkippedCount = 0,
    int FailedCount = 0);

public sealed record ProjectRequirementSummaryDto(
    string ProjectId,
    string? RequirementId,
    int LatestDiscoveredVersion,
    int? LatestApprovedVersion,
    int? AppliedVersion,
    string ReconciliationStatus,
    string BaselineClassification,
    string? LastError);

public sealed record RequirementSyncOverviewDto(
    RequirementSourceConfig Source,
    bool GitHubTokenConfigured,
    bool JiraConfigured,
    bool JiraConnected,
    string? JiraConnectionDetail,
    int PendingCount,
    int CompletedCount,
    int FailedOrBlockedCount,
    int CreatedJiraTicketsCount,
    long? JiraLastVerifiedAtUtc = null,
    bool AutoSyncApprovedRequirements = false,
    bool AutoMarkReadyForAi = false,
    string AutomationMode = "Manual Workflow",
    ProjectRequirementSummaryDto[]? ProjectSummaries = null);

public sealed record RequirementTicketStateDto(
    string TaskId,
    string JiraIssueKey,
    string JiraBrowseUrl,
    string IssueType,
    string JiraStatus,
    string[] Labels,
    bool EligibleForReadyForAi,
    bool ReadyForAiAlreadyApplied,
    bool HasAiActivity,
    string? AiExecutionStatus,
    string? EligibilityReason,
    string? Summary = null);

public sealed record IncomingRequirementDetailDto(
    IncomingRequirement Requirement,
    RequirementJiraTicket[] JiraTickets,
    RequirementSyncEvent[] Events,
    RequirementTicketStateDto[]? TicketStates = null,
    string ReadyForAiLabel = "ready-for-ai",
    string ExpectedTodoStatus = "To Do",
    bool JiraLiveChecked = false);

public sealed partial class RequirementSyncService : BackgroundService
{
    private readonly IDbContextFactory<FactoryCentralDbContext> _dbFactory;
    private readonly GitHubClientService _github;
    private readonly JiraRestClient _jira;
    private readonly JiraProvisionerService _provisioner;
    private readonly FactoryVaultRegistry _vaults;
    private readonly IRealtimeNotifier _realtime;
    private readonly ILogger<RequirementSyncService> _logger;
    private readonly ControlCenterStore? _store;
    private readonly ProjectOnboardingService? _onboarding;
    private readonly JiraSyncBackService? _jiraSyncBack;
    private readonly JiraTaskPollingService? _jiraPoller;
    private readonly ExecutionOrchestratorService? _orchestrator;
    private readonly VisualTargetResolver? _visualTargets;
    private readonly SemaphoreSlim _syncLock = new(1, 1);
    private readonly SemaphoreSlim _readyForAiLock = new(1, 1);
    private readonly SemaphoreSlim _wakeSignal = new(0, int.MaxValue);
    private readonly object _jiraCheckLock = new();
    private (bool Connected, string Detail, long VerifiedAtUtc)? _lastJiraCheck;

    public RequirementSyncService(
        IDbContextFactory<FactoryCentralDbContext> dbFactory,
        GitHubClientService github,
        JiraRestClient jira,
        JiraProvisionerService provisioner,
        FactoryVaultRegistry vaults,
        IRealtimeNotifier realtime,
        ILogger<RequirementSyncService> logger,
        ControlCenterStore? store = null,
        ProjectOnboardingService? onboarding = null,
        JiraSyncBackService? jiraSyncBack = null,
        JiraTaskPollingService? jiraPoller = null,
        ExecutionOrchestratorService? orchestrator = null,
        VisualTargetResolver? visualTargets = null)
    {
        _dbFactory = dbFactory;
        _github = github;
        _jira = jira;
        _provisioner = provisioner;
        _vaults = vaults;
        _realtime = realtime;
        _logger = logger;
        _store = store;
        _onboarding = onboarding;
        _jiraSyncBack = jiraSyncBack;
        _jiraPoller = jiraPoller;
        _orchestrator = orchestrator;
        _visualTargets = visualTargets;
    }

    public void WakeUp()
    {
        try { _wakeSignal.Release(); }
        catch (SemaphoreFullException) { }
    }

    public async Task<int> RecoverInterruptedRequirementsAsync(CancellationToken ct = default)
    {
        var pendingRevisionsToComplete = new List<(IncomingRequirement Req, ParsedApprovedRequirement Parsed)>();
        int recovered = 0;

        await _syncLock.WaitAsync(ct);
        try
        {
            await using var db = await _dbFactory.CreateDbContextAsync(ct);
            var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            var interrupted = await db.IncomingRequirements
                .Where(r => r.ProcessingState == RequirementProcessingState.Validating ||
                            r.ProcessingState == RequirementProcessingState.CreatingJiraIssues ||
                            r.ProcessingState == RequirementProcessingState.LinkingDependencies)
                .ToListAsync(ct);

            foreach (var req in interrupted)
            {
                if (req.ProcessingState == RequirementProcessingState.Validating)
                {
                    req.ProcessingState = RequirementProcessingState.Discovered;
                    req.UnifiedStatus = "Ready for Review";
                    req.LastError = "Recovered interrupted validation after Factory Central restart.";
                }
                else
                {
                    req.ProcessingState = RequirementProcessingState.RetryPending;
                    req.UnifiedStatus = "Syncing";
                    req.NextRetryAtUtc = null;
                    req.LastError = "Recovered interrupted Jira provisioning after Factory Central restart; queued for reconciliation.";
                }
                req.UpdatedAtUtc = now;
                db.RequirementSyncEvents.Add(new RequirementSyncEvent
                {
                    RequirementId = req.RequirementId,
                    RequirementVersion = req.Version,
                    EventType = "sync_restart_recovered",
                    State = "Pending",
                    Message = req.LastError
                });
                _store?.RecordAuditLog(req.RequirementId, "requirement_restart_recovered",
                    $"{req.RequirementId} v{req.Version}: {req.LastError}", true);
                recovered++;
            }

            // Detect partial V2+ reconciliation where Jira provisioning completed but execution queue
            // reconciliation did not yet finish for every ticket before application restart.
            var completedRevs = await db.IncomingRequirements.AsNoTracking()
                .Where(r => r.Version > 1 &&
                            r.SupersededByVersion == null &&
                            r.ProcessingState == RequirementProcessingState.Completed)
                .ToListAsync(ct);

            foreach (var rev in completedRevs)
            {
                var ticketKeys = await db.RequirementJiraTickets.AsNoTracking()
                    .Where(t => t.RequirementId == rev.RequirementId &&
                                t.RequirementVersion == rev.Version &&
                                t.TaskId != "__EPIC__")
                    .Select(t => t.JiraIssueKey)
                    .ToListAsync(ct);
                if (ticketKeys.Count == 0) continue;

                var reconciledKeys = (await db.RequirementSyncEvents.AsNoTracking()
                    .Where(e => e.RequirementId == rev.RequirementId &&
                                e.RequirementVersion == rev.Version &&
                                e.EventType == "revision_execution_reconciled" &&
                                e.State == "Succeeded")
                    .Select(e => e.ReceiptJson)
                    .ToListAsync(ct))
                    .Where(k => !string.IsNullOrWhiteSpace(k))
                    .ToHashSet(StringComparer.OrdinalIgnoreCase);

                if (ticketKeys.Any(k => !reconciledKeys.Contains(k)))
                {
                    var outcome = ApprovedRequirementValidator.ValidatePayload(rev.PayloadJson);
                    if (outcome.IsValid && outcome.Parsed is not null)
                    {
                        var resolved = !string.IsNullOrWhiteSpace(rev.ResolvedSourceRepository) && !string.IsNullOrWhiteSpace(rev.ResolvedSourceCommit)
                            ? outcome.Parsed with { SourceRepository = rev.ResolvedSourceRepository, SourceCommit = rev.ResolvedSourceCommit }
                            : outcome.Parsed;
                        pendingRevisionsToComplete.Add((rev, resolved));
                        recovered++;
                    }
                }
            }

            var interruptedJiraOutboxes = await db.JiraSyncOutbox
                .Where(o => o.State == "Publishing")
                .ToListAsync(ct);
            foreach (var ob in interruptedJiraOutboxes)
            {
                ob.State = "RetryPending";
                ob.LastError = "Recovered interrupted Atlas Jira sync-back after restart.";
                ob.UpdatedAtUtc = now;
                recovered++;
            }

            var interruptedMetaOutboxes = await db.ProjectMetadataOutbox
                .Where(o => o.State == "Publishing")
                .ToListAsync(ct);
            foreach (var ob in interruptedMetaOutboxes)
            {
                ob.State = "RetryPending";
                ob.LastError = "Recovered interrupted Atlas metadata sync after restart.";
                ob.UpdatedAtUtc = now;
                recovered++;
            }

            if (recovered > 0)
            {
                await db.SaveChangesAsync(ct);
                await _realtime.BroadcastAsync("requirements.changed", new { recovered }, ct);
            }
        }
        finally
        {
            _syncLock.Release();
        }

        foreach (var (rev, parsedRev) in pendingRevisionsToComplete)
        {
            await ReconcileRevisedRequirementExecutionStateAsync(rev, parsedRev, ct);
        }

        return recovered;
    }

    public async Task<SyncRunReportDto> RunAutomationCycleAsync(CancellationToken ct = default, string? projectId = null)
    {
        if (_store?.GetAutoSyncApprovedRequirements() != true)
        {
            return new SyncRunReportDto(true, false, false, 0, 0, 0, 0, 0, 0,
                ["Auto Sync Approved Requirements is disabled."], DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        }

        var syncReport = await SyncNowAsync(
            validateOnly: false,
            ct,
            projectId: projectId,
            requirementId: null,
            requireReviewedFingerprint: true,
            discoverOnly: false,
            autoAuthorize: true);

        var retryReport = await ProcessRetryPendingAsync(ct, autoAuthorize: true, projectId: projectId);
        var combinedMessages = syncReport.Messages.Concat(retryReport.Messages).ToArray();
        var merged = syncReport with
        {
            Success = syncReport.Success && retryReport.Success,
            ProvisionedCount = syncReport.ProvisionedCount + retryReport.ProvisionedCount,
            RetriedCount = syncReport.RetriedCount + retryReport.RetriedCount,
            CreatedCount = syncReport.CreatedCount + retryReport.CreatedCount,
            AlreadyProvisionedCount = syncReport.AlreadyProvisionedCount + retryReport.AlreadyProvisionedCount,
            ReconciledCount = syncReport.ReconciledCount + retryReport.ReconciledCount,
            FailedCount = syncReport.FailedCount + retryReport.FailedCount,
            Messages = combinedMessages
        };

        return await FlushConsentedAtlasSyncAsync(merged, projectId, ct);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(5), stoppingToken);
            await RecoverInterruptedRequirementsAsync(stoppingToken);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            return;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "RequirementSync startup recovery error");
        }

        while (!stoppingToken.IsCancellationRequested)
        {
            var intervalSeconds = 120;
            try
            {
                await using var db = await _dbFactory.CreateDbContextAsync(stoppingToken);
                var cfg = await EnsureSourceConfigAsync(db, stoppingToken);
                intervalSeconds = Math.Clamp(cfg.PollingIntervalSeconds, 30, 3600);
                var autoSync = _store?.GetAutoSyncApprovedRequirements() ?? false;

                if (autoSync)
                {
                    await RunAutomationCycleAsync(stoppingToken);
                }
                else if (cfg.IsEnabled)
                {
                    await SyncNowAsync(validateOnly: false, stoppingToken, discoverOnly: true);
                    await ProcessRetryPendingAsync(stoppingToken, autoAuthorize: false);
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "RequirementSync background poll error");
            }

            try
            {
                await _wakeSignal.WaitAsync(TimeSpan.FromSeconds(intervalSeconds), stoppingToken);
                while (_wakeSignal.CurrentCount > 0)
                    await _wakeSignal.WaitAsync(0, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
        }
    }

    public async Task<RequirementSyncOverviewDto> GetOverviewAsync(bool testConnections = false, CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var cfg = await EnsureSourceConfigAsync(db, ct);
        var jiraOpts = _jira.ResolveOptions();
        var jiraConfigured = JiraRestClient.IsConfigured(jiraOpts);
        var jiraConnected = false;
        string? jiraDetail;
        long? jiraLastVerifiedAtUtc = null;

        if (!jiraConfigured)
        {
            jiraDetail = "Not configured";
            lock (_jiraCheckLock) _lastJiraCheck = null;
        }
        else if (testConnections)
        {
            var (ok, name, err) = await _jira.TestConnectionAsync(jiraOpts, ct);
            var verifiedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            jiraConnected = ok;
            jiraDetail = ok ? $"Connected as {name ?? "verified user"}" : (err ?? "Jira connection failed.");
            jiraLastVerifiedAtUtc = verifiedAt;
            lock (_jiraCheckLock) _lastJiraCheck = (jiraConnected, jiraDetail, verifiedAt);
        }
        else
        {
            (bool Connected, string Detail, long VerifiedAtUtc)? cached;
            lock (_jiraCheckLock) cached = _lastJiraCheck;
            if (cached is { } hit)
            {
                jiraConnected = hit.Connected;
                jiraDetail = hit.Detail;
                jiraLastVerifiedAtUtc = hit.VerifiedAtUtc;
            }
            else
            {
                jiraDetail = "Configured (not verified yet)";
            }
        }

        var reqs = await db.IncomingRequirements.AsNoTracking().ToListAsync(ct);
        var pendingCount = reqs.Count(r => r.ProcessingState is RequirementProcessingState.Discovered or RequirementProcessingState.Validating
            or RequirementProcessingState.Validated or RequirementProcessingState.CreatingJiraIssues
            or RequirementProcessingState.LinkingDependencies or RequirementProcessingState.RetryPending);
        var completedCount = reqs.Count(r => r.ProcessingState == RequirementProcessingState.Completed);
        var failedCount = reqs.Count(r => r.ProcessingState is RequirementProcessingState.Rejected or RequirementProcessingState.Blocked
            or RequirementProcessingState.ManualInterventionRequired);
        var ticketCount = await db.RequirementJiraTickets.AsNoTracking()
            .Select(t => t.JiraIssueKey)
            .Distinct()
            .LongCountAsync(ct);

        var summaries = reqs
            .GroupBy(r => r.ProjectId.Trim().ToLowerInvariant(), StringComparer.OrdinalIgnoreCase)
            .OrderBy(g => g.Key, StringComparer.OrdinalIgnoreCase)
            .Select(g =>
            {
                var latest = g.OrderByDescending(x => x.Version).ThenByDescending(x => x.DiscoveredAtUtc).First();
                var latestApproved = g.Where(x => x.ValidationStatus == RequirementValidationStatus.Valid && x.ProvenanceVerified)
                    .OrderByDescending(x => x.Version)
                    .FirstOrDefault();
                var applied = g.Where(x => x.ProcessingState == RequirementProcessingState.Completed && x.SupersededByVersion == null)
                    .OrderByDescending(x => x.Version)
                    .FirstOrDefault()
                    ?? g.Where(x => x.ProcessingState == RequirementProcessingState.Completed)
                        .OrderByDescending(x => x.Version)
                        .FirstOrDefault();

                var reconcilingNow = _store?.IsProjectReconciling(g.Key) == true ||
                    g.Any(x => x.Version > 1 && x.SupersededByVersion == null &&
                               x.ProcessingState is RequirementProcessingState.CreatingJiraIssues or RequirementProcessingState.LinkingDependencies or RequirementProcessingState.RetryPending);

                var reconStatus = reconcilingNow ? "Reconciling"
                    : applied is not null && applied.Version >= latest.Version ? "Reconciled"
                    : latest.ProcessingState is RequirementProcessingState.Blocked or RequirementProcessingState.Rejected or RequirementProcessingState.ManualInterventionRequired ? "Blocked"
                    : "Pending Reconciliation";

                var baseline = "UNKNOWN";
                if (!string.IsNullOrWhiteSpace(latest.LastError) && latest.LastError.Contains("README-only", StringComparison.OrdinalIgnoreCase))
                    baseline = "NEW_PROJECT";
                else if (!string.IsNullOrWhiteSpace(latest.ResolvedSourceCommit))
                {
                    var p = ApprovedRequirementValidator.ValidatePayload(latest.PayloadJson).Parsed;
                    baseline = p is not null && RequiresExistingSourceBaseline(p) ? "EXISTING_PROJECT" : "NEW_PROJECT";
                }

                return new ProjectRequirementSummaryDto(
                    g.Key,
                    latest.RequirementId,
                    latest.Version,
                    latestApproved?.Version,
                    applied?.Version,
                    reconStatus,
                    baseline,
                    latest.LastError);
            })
            .ToArray();

        var policy = _store?.GetAutomationPolicyState();
        return new RequirementSyncOverviewDto(
            cfg,
            cfg.CredentialId.HasValue,
            jiraConfigured,
            jiraConnected,
            jiraDetail,
            pendingCount,
            completedCount,
            failedCount,
            (int)ticketCount,
            jiraLastVerifiedAtUtc,
            policy?.AutoSyncApprovedRequirements ?? false,
            policy?.AutoMarkReadyForAi ?? false,
            policy?.AutomationMode ?? "Manual Workflow",
            summaries);
    }

    public async Task<IReadOnlyList<IncomingRequirement>> ListIncomingRequirementsAsync(CancellationToken ct = default, string? projectId = null)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var query = db.IncomingRequirements.AsNoTracking();
        if (!string.IsNullOrWhiteSpace(projectId))
        {
            var pid = projectId.Trim().ToLowerInvariant();
            query = query.Where(r => r.ProjectId.ToLower() == pid);
        }
        var list = await query
            .OrderByDescending(r => r.DiscoveredAtUtc)
            .ThenByDescending(r => r.Version)
            .Take(200)
            .ToListAsync(ct);

        var projects = await db.Projects.AsNoTracking().ToListAsync(ct);
        var mappings = await db.RequirementJiraMappings.AsNoTracking().ToListAsync(ct);
        foreach (var r in list)
        {
            r.UnifiedStatus = ComputeUnifiedStatus(r, projects, mappings);
        }
        return list;
    }

    public async Task<IncomingRequirementDetailDto?> GetRequirementDetailAsync(Guid id, CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var req = await db.IncomingRequirements.AsNoTracking().FirstOrDefaultAsync(r => r.Id == id, ct);
        if (req is null) return null;

        var tickets = await db.RequirementJiraTickets.AsNoTracking()
            .Where(t => t.RequirementId == req.RequirementId && t.RequirementVersion == req.Version)
            .OrderBy(t => t.TaskId == "__EPIC__" ? "" : t.TaskId)
            .ToArrayAsync(ct);

        var events = await db.RequirementSyncEvents.AsNoTracking()
            .Where(e => e.RequirementId == req.RequirementId)
            .OrderByDescending(e => e.CreatedAtUtc)
            .Take(150)
            .ToArrayAsync(ct);

        var (ticketStates, readyLabel, expectedTodoStatus, jiraLiveChecked) =
            await EvaluateRequirementTicketsAsync(db, req, tickets, ct);

        return new IncomingRequirementDetailDto(
            req,
            tickets,
            events,
            ticketStates,
            readyLabel,
            expectedTodoStatus,
            jiraLiveChecked);
    }

    public async Task<IReadOnlyList<RequirementSyncEvent>> ListSyncEventsAsync(int limit = 100, CancellationToken ct = default, string? projectId = null)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        IQueryable<RequirementSyncEvent> query = db.RequirementSyncEvents.AsNoTracking();
        if (!string.IsNullOrWhiteSpace(projectId))
        {
            var pid = projectId.Trim().ToLowerInvariant();
            var reqIds = db.IncomingRequirements.AsNoTracking()
                .Where(r => r.ProjectId.ToLower() == pid)
                .Select(r => r.RequirementId);
            query = query.Where(e => reqIds.Contains(e.RequirementId));
        }
        return await query
            .OrderByDescending(e => e.CreatedAtUtc)
            .Take(Math.Clamp(limit, 1, 500))
            .ToListAsync(ct);
    }

    public async Task<IReadOnlyList<RequirementJiraMapping>> ListMappingsAsync(CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        return await db.RequirementJiraMappings.AsNoTracking()
            .OrderBy(m => m.ProjectId)
            .ToListAsync(ct);
    }

    public async Task<RequirementJiraMapping> UpsertJiraMappingAsync(Guid? id, JiraMappingUpsertInput input, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(input.ProjectId) || string.IsNullOrWhiteSpace(input.JiraProjectKey))
            throw new ArgumentException("ProjectId and JiraProjectKey are required.");

        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        RequirementJiraMapping? entity = id.HasValue
            ? await db.RequirementJiraMappings.FirstOrDefaultAsync(m => m.Id == id.Value, ct)
            : await db.RequirementJiraMappings.FirstOrDefaultAsync(m => m.ProjectId == input.ProjectId.Trim(), ct);

        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var compJson = JsonSerializer.Serialize(input.Components ?? [], FactoryJson.Options);
        var labelsJson = JsonSerializer.Serialize(input.Labels ?? ["factory-requirement"], FactoryJson.Options);

        if (entity is null)
        {
            entity = new RequirementJiraMapping
            {
                Id = id ?? Guid.NewGuid(),
                ProjectId = input.ProjectId.Trim(),
                JiraProjectKey = input.JiraProjectKey.Trim().ToUpperInvariant(),
                EpicIssueType = string.IsNullOrWhiteSpace(input.EpicIssueType) ? "Epic" : input.EpicIssueType.Trim(),
                TaskIssueType = string.IsNullOrWhiteSpace(input.TaskIssueType) ? "Task" : input.TaskIssueType.Trim(),
                StoryIssueType = string.IsNullOrWhiteSpace(input.StoryIssueType) ? "Story" : input.StoryIssueType.Trim(),
                SubTaskIssueType = string.IsNullOrWhiteSpace(input.SubTaskIssueType) ? "Sub-task" : input.SubTaskIssueType.Trim(),
                ComponentsJson = compJson,
                LabelsJson = labelsJson,
                InitialStatus = string.IsNullOrWhiteSpace(input.InitialStatus) ? "To Do" : input.InitialStatus.Trim(),
                DependencyLinkType = string.IsNullOrWhiteSpace(input.DependencyLinkType) ? "Blocks" : input.DependencyLinkType.Trim(),
                ReadyForAiStatus = string.IsNullOrWhiteSpace(input.ReadyForAiStatus) ? "To Do" : input.ReadyForAiStatus.Trim(),
                ReadyForAiLabel = string.IsNullOrWhiteSpace(input.ReadyForAiLabel) ? "ready-for-ai" : input.ReadyForAiLabel.Trim(),
                CorrelationLabelPrefix = string.IsNullOrWhiteSpace(input.CorrelationLabelPrefix) ? "fc-ref-" : input.CorrelationLabelPrefix.Trim(),
                CorrelationFieldId = string.IsNullOrWhiteSpace(input.CorrelationFieldId) ? null : input.CorrelationFieldId.Trim(),
                CreateParentEpic = input.CreateParentEpic,
                IsActive = input.IsActive,
                UpdatedAtUtc = now
            };
            db.RequirementJiraMappings.Add(entity);
        }
        else
        {
            entity.ProjectId = input.ProjectId.Trim();
            entity.JiraProjectKey = input.JiraProjectKey.Trim().ToUpperInvariant();
            entity.EpicIssueType = string.IsNullOrWhiteSpace(input.EpicIssueType) ? "Epic" : input.EpicIssueType.Trim();
            entity.TaskIssueType = string.IsNullOrWhiteSpace(input.TaskIssueType) ? "Task" : input.TaskIssueType.Trim();
            entity.StoryIssueType = string.IsNullOrWhiteSpace(input.StoryIssueType) ? "Story" : input.StoryIssueType.Trim();
            entity.SubTaskIssueType = string.IsNullOrWhiteSpace(input.SubTaskIssueType) ? "Sub-task" : input.SubTaskIssueType.Trim();
            entity.ComponentsJson = compJson;
            entity.LabelsJson = labelsJson;
            entity.InitialStatus = string.IsNullOrWhiteSpace(input.InitialStatus) ? "To Do" : input.InitialStatus.Trim();
            entity.DependencyLinkType = string.IsNullOrWhiteSpace(input.DependencyLinkType) ? "Blocks" : input.DependencyLinkType.Trim();
            entity.ReadyForAiStatus = string.IsNullOrWhiteSpace(input.ReadyForAiStatus) ? "To Do" : input.ReadyForAiStatus.Trim();
            entity.ReadyForAiLabel = string.IsNullOrWhiteSpace(input.ReadyForAiLabel) ? "ready-for-ai" : input.ReadyForAiLabel.Trim();
            entity.CorrelationLabelPrefix = string.IsNullOrWhiteSpace(input.CorrelationLabelPrefix) ? "fc-ref-" : input.CorrelationLabelPrefix.Trim();
            entity.CorrelationFieldId = string.IsNullOrWhiteSpace(input.CorrelationFieldId) ? null : input.CorrelationFieldId.Trim();
            entity.CreateParentEpic = input.CreateParentEpic;
            entity.IsActive = input.IsActive;
            entity.UpdatedAtUtc = now;
        }

        await db.SaveChangesAsync(ct);

        // Invalidate pending Dry Run reviews when Jira mapping configuration changes
        var pendingReqs = await db.IncomingRequirements
            .Where(r => r.ProjectId.ToLower() == entity.ProjectId.ToLower() && r.ProcessingState != RequirementProcessingState.Completed)
            .ToListAsync(ct);
        foreach (var r in pendingReqs)
        {
            r.ReviewedDryRunFingerprint = null;
            r.ReviewedMappingDigest = null;
            r.ReviewedPlanDigest = null;
            r.ReviewedAtUtc = null;
            if (r.ProcessingState == RequirementProcessingState.Validated)
                r.UnifiedStatus = entity.IsActive ? "Ready for Review" : "Awaiting Onboarding";
        }
        if (pendingReqs.Count > 0) await db.SaveChangesAsync(ct);

        await _realtime.BroadcastAsync("requirements.changed", new { mappingId = entity.Id }, ct);
        return entity;
    }

    public async Task<(bool Valid, JiraProjectMetadataDto? Metadata, string Detail)> ValidateJiraMappingAsync(Guid mappingId, CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var mapping = await db.RequirementJiraMappings.FirstOrDefaultAsync(m => m.Id == mappingId, ct);
        if (mapping is null) return (false, null, "Mapping not found.");

        var opts = _jira.ResolveOptions();
        if (!JiraRestClient.IsConfigured(opts))
            return (false, null, "Jira credentials/base URL are not configured.");

        var meta = await _jira.DiscoverProjectMetadataAsync(mapping.JiraProjectKey, opts, ct);
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        if (!meta.Found)
        {
            mapping.ValidatedAtUtc = now;
            mapping.ValidationDetail = meta.Error ?? "Project not found in Jira.";
            await db.SaveChangesAsync(ct);
            return (false, meta, mapping.ValidationDetail);
        }

        var issues = new List<string>();
        if (meta.IssueTypes.Length > 0)
        {
            if (mapping.CreateParentEpic && !meta.IssueTypes.Contains(mapping.EpicIssueType, StringComparer.OrdinalIgnoreCase))
                issues.Add($"Missing Epic type '{mapping.EpicIssueType}'");
            if (!meta.IssueTypes.Contains(mapping.TaskIssueType, StringComparer.OrdinalIgnoreCase))
                issues.Add($"Missing Task type '{mapping.TaskIssueType}'");
        }
        if (meta.Statuses.Length > 0 && !meta.Statuses.Contains(mapping.InitialStatus, StringComparer.OrdinalIgnoreCase))
            issues.Add($"Missing initial status '{mapping.InitialStatus}'");
        if (meta.LinkTypes.Length > 0 && !meta.LinkTypes.Contains(mapping.DependencyLinkType, StringComparer.OrdinalIgnoreCase))
            issues.Add($"Missing link type '{mapping.DependencyLinkType}'");

        var valid = issues.Count == 0;
        var detail = valid
            ? $"Verified Jira project {meta.ProjectKey} ({meta.ProjectName}) with issue types [{string.Join(", ", meta.IssueTypes)}]."
            : "Validation failed: " + string.Join("; ", issues);

        mapping.ValidatedAtUtc = now;
        mapping.ValidationDetail = detail;
        await db.SaveChangesAsync(ct);
        await _realtime.BroadcastAsync("requirements.changed", new { mappingId }, ct);
        return (valid, meta, detail);
    }

    public async Task<RequirementSourceConfig> UpsertSourceConfigAsync(RequirementSourceConfigInput input, CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var cfg = await EnsureSourceConfigAsync(db, ct);
        cfg.RepoOwner = input.RepoOwner.Trim();
        cfg.RepoName = input.RepoName.Trim();
        cfg.Branch = string.IsNullOrWhiteSpace(input.Branch) ? "main" : input.Branch.Trim();
        cfg.ApprovedPathPrefix = input.ApprovedPathPrefix.Trim().Trim('/');
        cfg.AuthorizedPublishersJson = JsonSerializer.Serialize(
            input.AuthorizedPublishers.Where(p => !string.IsNullOrWhiteSpace(p)).Select(p => p.Trim()).Distinct().ToArray(),
            FactoryJson.Options);
        if (input.ExpectedRepositoryId.HasValue)
            cfg.ExpectedRepositoryId = input.ExpectedRepositoryId.Value;
        if (input.AuthorizedActorIds is not null)
            cfg.AuthorizedActorIdsJson = JsonSerializer.Serialize(input.AuthorizedActorIds.Distinct().ToArray(), FactoryJson.Options);
        if (input.AllowedProjectIds is not null)
            cfg.AllowedProjectIdsJson = JsonSerializer.Serialize(
                input.AllowedProjectIds.Where(p => !string.IsNullOrWhiteSpace(p)).Select(p => p.Trim()).Distinct().ToArray(),
                FactoryJson.Options);
        cfg.RequireMergedPrProvenance = input.RequireMergedPrProvenance;
        cfg.RequireCommitSignature = input.RequireCommitSignature;
        cfg.PollingIntervalSeconds = Math.Clamp(input.PollingIntervalSeconds, 30, 3600);
        cfg.IsEnabled = input.IsEnabled;
        cfg.CredentialId = input.CredentialId;
        cfg.UpdatedAtUtc = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        await db.SaveChangesAsync(ct);
        await _realtime.BroadcastAsync("requirements.changed", new { sourceUpdated = true }, ct);
        return cfg;
    }

    public async Task<RequirementSourceConfig> SetSyncEnabledAsync(bool enabled, CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var cfg = await EnsureSourceConfigAsync(db, ct);
        cfg.IsEnabled = enabled;
        cfg.UpdatedAtUtc = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        await db.SaveChangesAsync(ct);
        await _realtime.BroadcastAsync("requirements.changed", new { syncEnabled = enabled }, ct);
        return cfg;
    }

    private async Task<(bool Configured, bool Connected, string Detail, long? LastVerifiedAtUtc)> CheckJiraConnectionCachedAsync(CancellationToken ct)
    {
        var jiraOpts = _jira.ResolveOptions();
        if (!JiraRestClient.IsConfigured(jiraOpts))
        {
            lock (_jiraCheckLock) _lastJiraCheck = null;
            return (false, false, "Jira REST credentials/base URL not configured.", null);
        }

        var testRes = await _jira.TestConnectionAsync(jiraOpts, ct);
        var verifiedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var jiraDetail = testRes.Connected
            ? $"Connected as {testRes.DisplayName ?? "verified user"}"
            : (testRes.Error ?? "Jira connection failed.");
        lock (_jiraCheckLock) _lastJiraCheck = (testRes.Connected, jiraDetail, verifiedAt);
        return (true, testRes.Connected, jiraDetail, verifiedAt);
    }

    public async Task<SyncRunReportDto> SyncNowAsync(
        bool validateOnly,
        CancellationToken ct = default,
        string? projectId = null,
        string? requirementId = null,
        bool requireReviewedFingerprint = true,
        bool discoverOnly = false,
        bool autoAuthorize = false)
    {
        await _syncLock.WaitAsync(ct);
        try
        {
            var messages = new List<string>();
            var previews = validateOnly ? new List<DryRunRequirementPreviewDto>() : null;
            await using var db = await _dbFactory.CreateDbContextAsync(ct);
            var cfg = await EnsureSourceConfigAsync(db, ct);
            var now = DateTimeOffset.UtcNow;
            var nowMs = now.ToUnixTimeMilliseconds();
            if (!validateOnly)
            {
                cfg.LastPolledAtUtc = nowMs;
                cfg.NextScheduledSyncAtUtc = now.AddSeconds(Math.Clamp(cfg.PollingIntervalSeconds, 30, 3600)).ToUnixTimeMilliseconds();
            }

            (bool Configured, bool Connected, string Detail, long? LastVerifiedAtUtc)? dryRunJiraConn = null;
            if (validateOnly || (autoAuthorize && !discoverOnly))
            {
                dryRunJiraConn = await CheckJiraConnectionCachedAsync(ct);
            }

            var token = await ResolveTokenAsync(db, cfg.CredentialId, ct);
            var (treeOk, entries, treeErr, rateLimited) = await _github.GetTreeRecursiveAsync(
                cfg.RepoOwner, cfg.RepoName, cfg.Branch, token, ct);

            if (!treeOk)
            {
                var err = treeErr ?? "Failed scanning GitHub repository tree.";
                if (!validateOnly)
                {
                    cfg.LastError = err;
                    await db.SaveChangesAsync(ct);
                }
                messages.Add(err);
                return new SyncRunReportDto(false, validateOnly, rateLimited, 0, 0, 0, 0, 0, 0,
                    messages.ToArray(), DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                    0, 0, 0, previews?.ToArray());
            }

            var approvedPrefix = cfg.ApprovedPathPrefix.Trim('/') + "/";
            const string greenfieldPrefix = "requirements/greenfield/";
            var normalizedPid = string.IsNullOrWhiteSpace(projectId) ? null : projectId.Trim().ToLowerInvariant();
            var normalizedReqId = string.IsNullOrWhiteSpace(requirementId) ? null : requirementId.Trim();
            var scopedApproved = normalizedPid is null ? approvedPrefix : $"{approvedPrefix}{normalizedPid}/";
            var scopedGreenfield = normalizedPid is null ? greenfieldPrefix : $"{greenfieldPrefix}{normalizedPid}/";

            var candidateFiles = entries
                .Where(e => e.Type == "blob" &&
                            (e.Path.StartsWith(scopedApproved, StringComparison.OrdinalIgnoreCase) ||
                             e.Path.StartsWith(scopedGreenfield, StringComparison.OrdinalIgnoreCase)) &&
                            (normalizedReqId is null || e.Path.Contains($"/{normalizedReqId}/", StringComparison.OrdinalIgnoreCase)) &&
                            ApprovedVersionFileRegex().IsMatch(e.Path))
                .OrderBy(e => e.Path, StringComparer.Ordinal)
                .ToList();

            if (normalizedPid is not null && candidateFiles.Count == 0)
            {
                messages.Add($"No approved requirement files found for '{normalizedPid}' under '{scopedApproved}' or '{scopedGreenfield}'.");
            }

            var existingByPath = (autoAuthorize && !validateOnly)
                ? (await db.IncomingRequirements.AsNoTracking()
                    .Where(r => r.GitHubPath != "")
                    .ToListAsync(ct))
                    .GroupBy(r => r.GitHubPath, StringComparer.OrdinalIgnoreCase)
                    .ToDictionary(g => g.Key, g => g.OrderByDescending(x => x.Version).First(), StringComparer.OrdinalIgnoreCase)
                : null;
            var ticketCountsByReq = (autoAuthorize && !validateOnly)
                ? (await db.RequirementJiraTickets.AsNoTracking()
                    .Where(t => t.TaskId != "__EPIC__")
                    .GroupBy(t => new { t.RequirementId, t.RequirementVersion })
                    .Select(g => new { g.Key.RequirementId, g.Key.RequirementVersion, Count = g.Count() })
                    .ToListAsync(ct))
                    .ToDictionary(x => (x.RequirementId, x.RequirementVersion), x => x.Count)
                : null;

            int discovered = 0, validated = 0, provisioned = 0, rejected = 0, blocked = 0, plannedTicketsCount = 0;
            int createdTotal = 0, alreadyProvisionedTotal = 0, reconciledTotal = 0, skippedTotal = 0, failedTotal = 0;

            foreach (var entry in candidateFiles)
            {
                ct.ThrowIfCancellationRequested();
                if (existingByPath is not null &&
                    existingByPath.TryGetValue(entry.Path, out var existingRow) &&
                    string.Equals(existingRow.BlobSha, entry.Sha, StringComparison.OrdinalIgnoreCase))
                {
                    if (existingRow.ProcessingState == RequirementProcessingState.Completed &&
                        ticketCountsByReq is not null &&
                        ticketCountsByReq.TryGetValue((existingRow.RequirementId, existingRow.Version), out var tc) &&
                        tc >= existingRow.TaskCount)
                    {
                        skippedTotal++;
                        alreadyProvisionedTotal += tc;
                        continue;
                    }
                    if (existingRow.ProcessingState is RequirementProcessingState.Rejected or RequirementProcessingState.ManualInterventionRequired)
                    {
                        skippedTotal++;
                        continue;
                    }
                }

                var provenance = await _github.GetMergedPrProvenanceAsync(
                    cfg.RepoOwner, cfg.RepoName, cfg.Branch, entry.Path, entry.Sha, token, ct);

                var fetchRef = !string.IsNullOrWhiteSpace(provenance.Sha) ? provenance.Sha : cfg.Branch;
                var (bytesOk, rawBytes, blobSha, fileErr) = await _github.GetRawFileBytesAsync(
                    cfg.RepoOwner, cfg.RepoName, entry.Path, fetchRef, token, ct);
                if (!bytesOk || rawBytes is null)
                {
                    var fetchErrMsg = $"Failed reading {entry.Path}: {fileErr ?? "not found"}";
                    messages.Add(fetchErrMsg);
                    failedTotal++;
                    if (validateOnly)
                    {
                        rejected++;
                        previews!.Add(BuildFailurePreview(cfg, db, entry.Path, provenance, dryRunJiraConn!.Value,
                            $"https://github.com/{cfg.RepoOwner}/{cfg.RepoName}/blob/{fetchRef}/{entry.Path}",
                            "GitHub Raw Bytes Fetch", fetchErrMsg));
                    }
                    continue;
                }

                if (!string.IsNullOrWhiteSpace(blobSha) && !string.Equals(blobSha, entry.Sha, StringComparison.OrdinalIgnoreCase))
                {
                    var mismatchMsg = $"{entry.Path}: blob SHA mismatch between branch tree ({entry.Sha}) and commit file ({blobSha}).";
                    messages.Add(mismatchMsg);
                    rejected++;
                    failedTotal++;
                    if (validateOnly)
                    {
                        previews!.Add(BuildFailurePreview(cfg, db, entry.Path, provenance, dryRunJiraConn!.Value,
                            $"https://github.com/{cfg.RepoOwner}/{cfg.RepoName}/blob/{fetchRef}/{entry.Path}",
                            "Blob SHA Consistency", mismatchMsg));
                    }
                    continue;
                }

                string rawText;
                try
                {
                    rawText = CanonicalJsonHasher.DecodeStrictUtf8WithoutBom(rawBytes);
                }
                catch (Exception ex)
                {
                    var utfErr = $"{entry.Path}: strict UTF-8 / BOM validation failed: {ex.Message}";
                    messages.Add(utfErr);
                    rejected++;
                    failedTotal++;
                    if (validateOnly)
                    {
                        previews!.Add(BuildFailurePreview(cfg, db, entry.Path, provenance, dryRunJiraConn!.Value,
                            $"https://github.com/{cfg.RepoOwner}/{cfg.RepoName}/blob/{fetchRef}/{entry.Path}",
                            "Strict UTF-8 (No BOM)", ex.Message));
                    }
                    continue;
                }

                // Fetch pinned historical knowledge snapshot at parsed.KnowledgeCommit if valid envelope
                string? pinnedSnapshotJson = null;
                string? snapshotFetchError = null;
                var quickParse = ApprovedRequirementValidator.ValidatePayloadBytes(rawBytes);
                if (quickParse.IsValid && quickParse.Parsed is not null)
                {
                    var (snapOk, snapContent, snapErr) = await _github.GetFileContentAsync(
                        cfg.RepoOwner, cfg.RepoName, "docs/knowledge.json", quickParse.Parsed.KnowledgeCommit, token, ct);
                    if (!snapOk || string.IsNullOrWhiteSpace(snapContent))
                    {
                        snapshotFetchError = snapErr ?? "not found";
                        if (!quickParse.Parsed.RequiresSourceResolution)
                        {
                            var snapMsg = $"{quickParse.Parsed.RequirementId} v{quickParse.Parsed.Version}: pinned knowledge snapshot at {quickParse.Parsed.KnowledgeCommit} unavailable ({snapshotFetchError}).";
                            messages.Add(snapMsg);
                            if (!validateOnly)
                            {
                                rejected++;
                                failedTotal++;
                                continue;
                            }
                        }
                        else
                        {
                            snapshotFetchError = null;
                        }
                    }
                    else
                    {
                        pinnedSnapshotJson = snapContent;
                    }
                }

                if (validateOnly)
                {
                    var preview = await BuildAndPersistDryRunPreviewAsync(
                        cfg, db, entry.Path, rawBytes, rawText, provenance,
                        pinnedSnapshotJson, snapshotFetchError, dryRunJiraConn!.Value, ct);
                    previews!.Add(preview);
                    if (preview.OverallState == "VALIDATED" || preview.OverallState == "ALREADY_SYNCED")
                    {
                        validated++;
                        if (preview.OverallState == "ALREADY_SYNCED") skippedTotal++;
                    }
                    else if (preview.OverallState == "BLOCKED") { blocked++; failedTotal++; }
                    else { rejected++; failedTotal++; }
                    plannedTicketsCount += preview.PlannedTickets.Length;
                    messages.Add(preview.RawLogs.LastOrDefault() ?? $"{entry.Path}: {preview.OverallState}");
                    continue;
                }

                var stepResult = await ProcessApprovedFileDetailedAsync(
                    cfg, entry.Path, rawText, provenance, validateOnly: false, ct, rawBytes, pinnedSnapshotJson,
                    requireReviewedFingerprint: requireReviewedFingerprint, discoverOnly: discoverOnly,
                    autoAuthorize: autoAuthorize, jiraConn: dryRunJiraConn);

                if (stepResult.IsNew) discovered++;
                if (stepResult.Validated) validated++;
                if (stepResult.Provisioned) provisioned++;
                if (stepResult.RejectedOrBlocked)
                {
                    if (stepResult.State == RequirementProcessingState.Rejected) rejected++;
                    else blocked++;
                }
                createdTotal += stepResult.Created;
                alreadyProvisionedTotal += stepResult.AlreadyProvisioned;
                reconciledTotal += stepResult.Reconciled;
                skippedTotal += stepResult.Skipped;
                failedTotal += stepResult.Failed;
                if (!string.IsNullOrEmpty(stepResult.Message)) messages.Add(stepResult.Message);
            }

            if (!validateOnly)
            {
                cfg.LastError = null;
                cfg.LastSuccessfulSyncAtUtc = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                await db.SaveChangesAsync(ct);
                await _realtime.BroadcastAsync("requirements.changed", new { syncCompleted = true, validateOnly = false }, ct);
            }

            var runSuccess = validateOnly || discoverOnly || failedTotal == 0;
            return new SyncRunReportDto(runSuccess, validateOnly, false, candidateFiles.Count, discovered, validated,
                provisioned, 0, rejected + blocked, messages.ToArray(), DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                rejected, blocked, plannedTicketsCount, previews?.ToArray(),
                createdTotal, alreadyProvisionedTotal, reconciledTotal, skippedTotal, failedTotal);
        }
        finally
        {
            _syncLock.Release();
        }
    }

    public async Task<SyncRunReportDto> RetryEligibleAsync(CancellationToken ct = default, string? projectId = null)
    {
        var autoSync = _store?.GetAutoSyncApprovedRequirements() ?? false;
        var newlyCompletedIds = new List<Guid>();
        var newlyCompletedRevisions = new List<(IncomingRequirement Req, ParsedApprovedRequirement Parsed)>();
        SyncRunReportDto report;
        await _syncLock.WaitAsync(ct);
        try
        {
            var messages = new List<string>();
            await using var db = await _dbFactory.CreateDbContextAsync(ct);
            var query = db.IncomingRequirements
                .Where(r => r.ProcessingState == RequirementProcessingState.RetryPending ||
                            r.ProcessingState == RequirementProcessingState.Blocked ||
                            r.ProcessingState == RequirementProcessingState.Validated ||
                            r.ProcessingState == RequirementProcessingState.CreatingJiraIssues ||
                            r.ProcessingState == RequirementProcessingState.LinkingDependencies);
            if (!string.IsNullOrWhiteSpace(projectId))
            {
                var pid = projectId.Trim().ToLowerInvariant();
                query = query.Where(r => r.ProjectId.ToLower() == pid);
            }
            var eligible = await query
                .OrderBy(r => r.DiscoveredAtUtc)
                .ToListAsync(ct);

            int provisioned = 0, retried = 0, failed = 0;
            foreach (var req in eligible)
            {
                if (!autoSync &&
                    req.ProcessingState == RequirementProcessingState.Validated &&
                    string.IsNullOrWhiteSpace(req.ReviewedDryRunFingerprint))
                {
                    continue;
                }

                var outcome = ApprovedRequirementValidator.ValidatePayload(req.PayloadJson);
                if (!outcome.IsValid || outcome.Parsed is null)
                {
                    req.ProcessingState = RequirementProcessingState.Rejected;
                    req.ValidationStatus = RequirementValidationStatus.Invalid;
                    req.ValidationErrorsJson = JsonSerializer.Serialize(outcome.Errors, FactoryJson.Options);
                    req.UnifiedStatus = "Failed";
                    await db.SaveChangesAsync(ct);
                    failed++;
                    continue;
                }

                if (!req.ProvenanceVerified)
                {
                    req.ProcessingState = RequirementProcessingState.Rejected;
                    req.UnifiedStatus = "Failed";
                    req.LastError = "Provenance not verified.";
                    await db.SaveChangesAsync(ct);
                    failed++;
                    continue;
                }

                retried++;
                var resolved = await ResolveSourcePinAsync(db, outcome.Parsed, fetchRemoteHead: true, ct);
                if (!resolved.Resolved)
                {
                    req.UnifiedStatus = "Awaiting Onboarding";
                    req.LastError = resolved.Error;
                    await db.SaveChangesAsync(ct);
                    failed++;
                    continue;
                }
                var mapping = await db.RequirementJiraMappings.AsNoTracking()
                    .FirstOrDefaultAsync(m => m.ProjectId == outcome.Parsed.ProjectId && m.IsActive, ct);
                if (mapping is null)
                {
                    req.UnifiedStatus = "Awaiting Onboarding";
                    req.LastError = $"No active Jira mapping for '{outcome.Parsed.ProjectId}'.";
                    await db.SaveChangesAsync(ct);
                    failed++;
                    continue;
                }

                var resolvedParsed = outcome.Parsed with
                {
                    SourceRepository = resolved.SourceRepository,
                    SourceCommit = resolved.SourceCommit
                };
                var designOutcome = await ValidateAndImportDesignForRequirementAsync(db, req, ct);
                if (!designOutcome.Ok)
                {
                    req.ProcessingState = RequirementProcessingState.Rejected;
                    req.UnifiedStatus = "Failed";
                    req.LastError = designOutcome.Error;
                    req.UpdatedAtUtc = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                    await db.SaveChangesAsync(ct);
                    failed++;
                    messages.Add($"{req.RequirementId} v{req.Version}: {designOutcome.Error}");
                    continue;
                }
                var planned = JiraProvisionerService.BuildPlannedTickets(req, resolvedParsed, mapping, designOutcome.Manifest);
                var liveFp = ComputeReviewFingerprint(resolvedParsed, resolved.SourceRepository, resolved.SourceBranch, resolved.SourceCommit, mapping, planned);
                var needsDryRunCheck = !string.Equals(req.ReviewedDryRunFingerprint, liveFp, StringComparison.Ordinal) &&
                    req.ProcessingState != RequirementProcessingState.RetryPending &&
                    req.ProcessingState != RequirementProcessingState.CreatingJiraIssues &&
                    req.ProcessingState != RequirementProcessingState.LinkingDependencies;

                if (needsDryRunCheck)
                {
                    if (autoSync)
                    {
                        var jiraConn = await CheckJiraConnectionCachedAsync(ct);
                        if (!jiraConn.Configured || !jiraConn.Connected)
                        {
                            req.ProcessingState = jiraConn.Configured ? RequirementProcessingState.RetryPending : RequirementProcessingState.Blocked;
                            req.UnifiedStatus = "Blocked";
                            req.LastError = jiraConn.Detail;
                            await db.SaveChangesAsync(ct);
                            failed++;
                            messages.Add($"{req.RequirementId} v{req.Version}: {req.LastError}");
                            continue;
                        }
                        req.ReviewedDryRunFingerprint = liveFp;
                        req.ReviewedMappingDigest = ComputeMappingDigest(mapping);
                        req.ReviewedPlanDigest = ComputePlanDigest(planned);
                        req.ReviewedAtUtc = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                    }
                    else
                    {
                        req.ReviewedDryRunFingerprint = null;
                        req.ReviewedAtUtc = null;
                        req.UnifiedStatus = "Ready for Review";
                        req.LastError = "Dry Run review missing or stale. Run Dry Run before syncing.";
                        await db.SaveChangesAsync(ct);
                        failed++;
                        messages.Add($"{req.RequirementId} v{req.Version}: {req.LastError}");
                        continue;
                    }
                }

                req.AttemptCount++;
                req.UnifiedStatus = "Syncing";
                await db.SaveChangesAsync(ct);
                var result = await _provisioner.ProvisionAsync(req, resolvedParsed, ct);
                await db.Entry(req).ReloadAsync(ct);
                req.UnifiedStatus = result.Success
                    ? "Synced"
                    : (result.FinalState is RequirementProcessingState.ManualInterventionRequired or RequirementProcessingState.Blocked or RequirementProcessingState.RetryPending ? "Blocked" : "Failed");
                req.NextRetryAtUtc = result.RetryEligible
                    ? DateTimeOffset.UtcNow.AddSeconds((int)Math.Min(3600, Math.Pow(2, req.AttemptCount) * 30)).ToUnixTimeMilliseconds()
                    : null;
                await db.SaveChangesAsync(ct);
                if (result.Success)
                {
                    provisioned++;
                    if (result.FinalState == RequirementProcessingState.Completed)
                    {
                        newlyCompletedIds.Add(req.Id);
                        if (resolvedParsed.Version > 1)
                            newlyCompletedRevisions.Add((req, resolvedParsed));
                    }
                }
                else
                {
                    failed++;
                }
                messages.Add($"{req.RequirementId} v{req.Version}: {result.Message}");
            }

            await _realtime.BroadcastAsync("requirements.changed", new { retried }, ct);
            report = new SyncRunReportDto(failed == 0, false, false, eligible.Count, 0, eligible.Count, provisioned,
                retried, failed, messages.ToArray(), DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        }
        finally
        {
            _syncLock.Release();
        }

        foreach (var (revReq, revParsed) in newlyCompletedRevisions)
        {
            await ReconcileRevisedRequirementExecutionStateAsync(revReq, revParsed, ct);
        }

        foreach (var id in newlyCompletedIds)
        {
            await AutoApplyReadyForAiForRequirementAsync(id, ct);
        }
        return report;
    }

    /// <summary>
    /// Core deterministic processing entry point — invoked both by GitHub polling and automated integration tests.
    /// </summary>
    private sealed record ProcessFileOutcome(
        bool IsNew,
        bool Validated,
        bool Provisioned,
        bool RejectedOrBlocked,
        RequirementProcessingState State,
        string Message,
        int Created = 0,
        int AlreadyProvisioned = 0,
        int Reconciled = 0,
        int Skipped = 0,
        int Failed = 0);

    public async Task<(bool IsNew, bool Validated, bool Provisioned, bool RejectedOrBlocked, RequirementProcessingState State, string Message)>
        ProcessApprovedFileAsync(
            RequirementSourceConfig cfg,
            string gitHubPath,
            string rawJson,
            GitHubCommitProvenance provenance,
            bool validateOnly,
            CancellationToken ct = default,
            byte[]? rawBytes = null,
            string? pinnedKnowledgeJson = null,
            bool requireReviewedFingerprint = false,
            bool discoverOnly = false)
    {
        var r = await ProcessApprovedFileDetailedAsync(cfg, gitHubPath, rawJson, provenance, validateOnly, ct, rawBytes, pinnedKnowledgeJson, requireReviewedFingerprint, discoverOnly);
        return (r.IsNew, r.Validated, r.Provisioned, r.RejectedOrBlocked, r.State, r.Message);
    }

    private async Task<ProcessFileOutcome> ProcessApprovedFileDetailedAsync(
        RequirementSourceConfig cfg,
        string gitHubPath,
        string rawJson,
        GitHubCommitProvenance provenance,
        bool validateOnly,
        CancellationToken ct = default,
        byte[]? rawBytes = null,
        string? pinnedKnowledgeJson = null,
        bool requireReviewedFingerprint = false,
        bool discoverOnly = false,
        bool autoAuthorize = false,
        (bool Configured, bool Connected, string Detail, long? LastVerifiedAtUtc)? jiraConn = null)
    {
        var payloadValidation = rawBytes is not null
            ? ApprovedRequirementValidator.ValidatePayloadBytes(rawBytes)
            : ApprovedRequirementValidator.ValidatePayload(rawJson);

        var (trusted, provenanceDetail) = ApprovedRequirementValidator.VerifyPublicationProvenance(
            cfg,
            cfg.RepoOwner,
            cfg.RepoName,
            cfg.Branch,
            provenance,
            payloadValidation.Parsed);

        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var commitRef = !string.IsNullOrWhiteSpace(provenance.Sha) ? provenance.Sha : cfg.Branch;
        var blobUrl = $"https://github.com/{cfg.RepoOwner}/{cfg.RepoName}/blob/{commitRef}/{gitHubPath}";

        if (!payloadValidation.IsValid || payloadValidation.Parsed is null)
        {
            var errText = string.Join("; ", payloadValidation.Errors);
            if (!validateOnly)
            {
                await RecordRejectedUnknownAsync(db, gitHubPath, blobUrl, rawJson, provenance, trusted, provenanceDetail, errText, ct);
            }
            return new(false, false, false, true, RequirementProcessingState.Rejected, $"{gitHubPath}: {errText}", Failed: 1);
        }

        var parsed = payloadValidation.Parsed;

        if (!string.IsNullOrWhiteSpace(pinnedKnowledgeJson))
        {
            var snapErrors = ApprovedRequirementValidator.VerifyPinnedKnowledgeSnapshot(parsed, pinnedKnowledgeJson);
            if (snapErrors.Count > 0)
            {
                var snapErrText = string.Join("; ", snapErrors);
                if (!validateOnly)
                {
                    await UpsertRejectedEntityAsync(db, parsed, rawJson, gitHubPath, blobUrl, provenance, trusted, provenanceDetail, snapErrors.ToArray(), ct);
                }
                return new(false, false, false, true, RequirementProcessingState.Rejected, $"{parsed.RequirementId} v{parsed.Version}: {snapErrText}", Failed: 1);
            }
        }

        if (!trusted)
        {
            if (!validateOnly)
            {
                await UpsertRejectedEntityAsync(db, parsed, rawJson, gitHubPath, blobUrl, provenance, false, provenanceDetail, [provenanceDetail], ct);
            }
            return new(false, false, false, true, RequirementProcessingState.Rejected, $"{parsed.RequirementId} v{parsed.Version}: {provenanceDetail}", Failed: 1);
        }

        var sourcePin = await ResolveSourcePinAsync(db, parsed, fetchRemoteHead: !validateOnly && !discoverOnly, ct);
        var resolvedParsed = sourcePin.Resolved
            ? parsed with { SourceRepository = sourcePin.SourceRepository, SourceCommit = sourcePin.SourceCommit }
            : parsed;

        var policyOutcome = await ApprovedRequirementValidator.ValidatePolicyAgainstDatabaseAsync(db, resolvedParsed, gitHubPath, ct);
        if (policyOutcome.IsDuplicate)
        {
            if (validateOnly || discoverOnly)
            {
                return new(false, true, false, false, RequirementProcessingState.Completed,
                    $"{parsed.RequirementId} v{parsed.Version}: already synced.", Skipped: 1);
            }

            var completedExisting = await db.IncomingRequirements.FirstOrDefaultAsync(
                r => r.RequirementId == parsed.RequirementId && r.Version == parsed.Version, ct);
            if (completedExisting is null)
            {
                return new(false, true, false, false, RequirementProcessingState.Completed,
                    $"{parsed.RequirementId} v{parsed.Version}: already synced.", Skipped: 1);
            }

            completedExisting.UnifiedStatus = "Synced";
            // Reconcile existing tickets (never recreate/delete) and repair missing or reversed Jira dependency links
            var recResult = await _provisioner.ProvisionAsync(completedExisting, resolvedParsed, ct);
            if (recResult.Success && recResult.FinalState == RequirementProcessingState.Completed && resolvedParsed.Version > 1)
            {
                await ReconcileRevisedRequirementExecutionStateAsync(completedExisting, resolvedParsed, ct);
            }
            var recCount = recResult.TicketsReconciled + recResult.LinksRepaired + recResult.DependenciesLinked;
            var skippedCount = recResult.Success && recResult.TicketsCreated == 0 && recCount == 0 ? 1 : 0;
            return new(
                false,
                true,
                recResult.Success && (recResult.TicketsCreated > 0 || recCount > 0),
                !recResult.Success,
                recResult.FinalState,
                $"{parsed.RequirementId} v{parsed.Version}: {recResult.Message}",
                Created: recResult.TicketsCreated,
                AlreadyProvisioned: recResult.AlreadyProvisionedTickets,
                Reconciled: recCount,
                Skipped: skippedCount,
                Failed: recResult.Success ? 0 : 1);
        }

        if (!policyOutcome.IsValid && !(discoverOnly && policyOutcome.Errors.All(e => e.Contains("No active Jira mapping", StringComparison.OrdinalIgnoreCase))))
        {
            var errMsg = string.Join("; ", policyOutcome.Errors);
            var targetState = policyOutcome.IsStaleOrSuperseded
                ? RequirementProcessingState.ManualInterventionRequired
                : RequirementProcessingState.Blocked;
            if (!validateOnly)
            {
                await UpsertRejectedEntityAsync(db, resolvedParsed, rawJson, gitHubPath, blobUrl, provenance, true, provenanceDetail,
                    policyOutcome.Errors.ToArray(), ct, targetState);
            }
            return new(false, false, false, true, targetState, $"{parsed.RequirementId} v{parsed.Version}: {errMsg}", Failed: 1);
        }

        if (validateOnly)
        {
            var mappingCheck = await db.RequirementJiraMappings.AsNoTracking()
                .FirstOrDefaultAsync(m => m.ProjectId == parsed.ProjectId && m.IsActive, ct);
            var jiraOpts = _jira.ResolveOptions();
            var jiraStatusText = JiraRestClient.IsConfigured(jiraOpts) && mappingCheck is not null
                ? $"Jira target {mappingCheck.JiraProjectKey} ({mappingCheck.TaskIssueType}, initial='{mappingCheck.InitialStatus}', epic={mappingCheck.CreateParentEpic})"
                : "Jira mapping present (Jira REST credentials unconfigured)";
            return new(false, true, false, false, RequirementProcessingState.Validated,
                $"[DRY-RUN VALID] {parsed.RequirementId} v{parsed.Version}: schema/SHA-256 ({parsed.PayloadHash[..12]}...), DAG ({parsed.Tasks.Length} feature tasks), {provenanceDetail}, and {jiraStatusText} verified without writing to Jira.");
        }

        var nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var existing = await db.IncomingRequirements.FirstOrDefaultAsync(
            r => r.RequirementId == parsed.RequirementId && r.Version == parsed.Version, ct);
        bool isNew = existing is null;
        bool wasAlreadyCompleted = existing?.ProcessingState == RequirementProcessingState.Completed;

        if (existing is null)
        {
            existing = new IncomingRequirement
            {
                RequirementId = parsed.RequirementId,
                Version = parsed.Version,
                ProjectId = parsed.ProjectId,
                SchemaVersion = parsed.SchemaVersion,
                SourceRepository = resolvedParsed.SourceRepository,
                SourceBranch = sourcePin.SourceBranch,
                SourceCommit = resolvedParsed.SourceCommit,
                ResolvedSourceRepository = sourcePin.Resolved ? sourcePin.SourceRepository : null,
                ResolvedSourceBranch = sourcePin.Resolved ? sourcePin.SourceBranch : null,
                ResolvedSourceCommit = sourcePin.Resolved ? sourcePin.SourceCommit : null,
                KnowledgeCommit = parsed.KnowledgeCommit,
                KnowledgeRevision = parsed.KnowledgeRevision,
                PublicationPrNumber = provenance.PullRequestNumber,
                MergeCommitSha = provenance.MergeCommitSha ?? provenance.Sha,
                BlobSha = provenance.FileBlobSha,
                Title = parsed.Title,
                PayloadJson = rawJson,
                PayloadHash = parsed.PayloadHash,
                ApprovalJson = JsonSerializer.Serialize(parsed.Approval, FactoryJson.Options),
                GitHubPath = gitHubPath,
                GitHubCommitSha = provenance.Sha,
                GitHubBlobUrl = blobUrl,
                PublisherIdentity = provenance.MergedByLogin ?? provenance.AuthorLogin,
                ProvenanceVerified = true,
                ProvenanceDetail = provenanceDetail,
                ValidationStatus = RequirementValidationStatus.Valid,
                ValidationErrorsJson = "[]",
                ProcessingState = RequirementProcessingState.Validated,
                UnifiedStatus = "Ready for Review",
                SupersedesVersion = parsed.Supersedes,
                TaskCount = parsed.Tasks.Length,
                AttemptCount = discoverOnly ? 0 : 1,
                DiscoveredAtUtc = nowMs,
                UpdatedAtUtc = nowMs
            };
            db.IncomingRequirements.Add(existing);
            db.RequirementSyncEvents.Add(new RequirementSyncEvent
            {
                RequirementId = parsed.RequirementId,
                RequirementVersion = parsed.Version,
                EventType = "requirement_discovered",
                State = "Succeeded",
                Message = $"Discovered & validated {parsed.RequirementId} v{parsed.Version} ({parsed.Tasks.Length} tasks). {provenanceDetail}",
                ReceiptJson = JsonSerializer.Serialize(new
                {
                    prNumber = provenance.PullRequestNumber,
                    mergeCommitSha = provenance.MergeCommitSha ?? provenance.Sha,
                    blobSha = provenance.FileBlobSha,
                    prCreatorId = provenance.PullRequestUserId,
                    mergedById = provenance.MergedById,
                    payloadHash = parsed.PayloadHash
                }, FactoryJson.Options)
            });
            await db.SaveChangesAsync(ct);
        }
        else
        {
            existing.ValidationStatus = RequirementValidationStatus.Valid;
            existing.ValidationErrorsJson = "[]";
            existing.ProvenanceVerified = true;
            existing.ProvenanceDetail = provenanceDetail;
            if (sourcePin.Resolved)
            {
                existing.SourceRepository = sourcePin.SourceRepository;
                existing.SourceBranch = sourcePin.SourceBranch;
                existing.SourceCommit = sourcePin.SourceCommit;
                existing.ResolvedSourceRepository = sourcePin.SourceRepository;
                existing.ResolvedSourceBranch = sourcePin.SourceBranch;
                existing.ResolvedSourceCommit = sourcePin.SourceCommit;
            }
            if (!discoverOnly) existing.AttemptCount++;
            existing.UpdatedAtUtc = nowMs;
            await db.SaveChangesAsync(ct);
        }

        var localProjects = await db.Projects.AsNoTracking().ToListAsync(ct);
        var localMappings = await db.RequirementJiraMappings.AsNoTracking().ToListAsync(ct);
        var activeMapping = localMappings.FirstOrDefault(m => string.Equals(m.ProjectId, parsed.ProjectId, StringComparison.OrdinalIgnoreCase) && m.IsActive);

        DesignArtifactManifest? validatedManifest = null;
        if (_visualTargets is not null)
        {
            var tokenForDesign = await ResolveTokenAsync(db, cfg.CredentialId, ct);
            var daRes = await _visualTargets.ValidateAndImportForRequirementAsync(
                existing,
                $"https://github.com/{cfg.RepoOwner}/{cfg.RepoName}",
                tokenForDesign,
                ct);
            if (!daRes.Success)
            {
                var errMsg = $"[{daRes.ErrorCode ?? DesignArtifactErrorCodes.ManifestInvalid}] {daRes.ErrorMessage ?? "Design artifact validation failed."}";
                existing.ValidationStatus = RequirementValidationStatus.Rejected;
                existing.ValidationErrorsJson = JsonSerializer.Serialize(new[] { errMsg });
                existing.ProcessingState = RequirementProcessingState.Rejected;
                existing.UnifiedStatus = "Failed";
                existing.LastError = errMsg;
                db.RequirementSyncEvents.Add(new RequirementSyncEvent
                {
                    RequirementId = parsed.RequirementId,
                    RequirementVersion = parsed.Version,
                    EventType = "design_artifact_rejected",
                    State = "Failed",
                    Message = errMsg
                });
                await db.SaveChangesAsync(ct);
                _store?.RecordAuditLog(parsed.RequirementId, "design_artifact_rejected",
                    $"{parsed.RequirementId} v{parsed.Version}: {errMsg}", false);
                return new(isNew, false, false, true, RequirementProcessingState.Rejected,
                    $"{parsed.RequirementId} v{parsed.Version}: {errMsg}", Failed: 1);
            }
            validatedManifest = daRes.Manifest;
        }

        if (discoverOnly)
        {
            existing.UnifiedStatus = ComputeUnifiedStatus(existing, localProjects, localMappings);
            await db.SaveChangesAsync(ct);
            return new(isNew, true, false, false, existing.ProcessingState,
                $"[DISCOVERED] {parsed.RequirementId} v{parsed.Version}: {existing.UnifiedStatus} (polling never provisions unreviewed plans).", Skipped: 1);
        }

        if (!sourcePin.Resolved)
        {
            existing.ProcessingState = RequirementProcessingState.Blocked;
            existing.UnifiedStatus = "Awaiting Onboarding";
            existing.LastError = sourcePin.Error;
            await db.SaveChangesAsync(ct);
            return new(isNew, false, false, true, RequirementProcessingState.Blocked,
                $"{parsed.RequirementId} v{parsed.Version}: {sourcePin.Error}", Failed: 1);
        }

        if (activeMapping is null)
        {
            existing.ProcessingState = RequirementProcessingState.Blocked;
            existing.UnifiedStatus = "Awaiting Onboarding";
            existing.LastError = $"No active Jira mapping for projectId '{parsed.ProjectId}'.";
            await db.SaveChangesAsync(ct);
            return new(isNew, false, false, true, RequirementProcessingState.Blocked,
                $"{parsed.RequirementId} v{parsed.Version}: {existing.LastError}", Failed: 1);
        }

        if (autoAuthorize)
        {
            var effectiveJiraConn = jiraConn ?? await CheckJiraConnectionCachedAsync(ct);
            var preview = await BuildAndPersistDryRunPreviewAsync(
                cfg, db, gitHubPath, rawBytes, rawJson, provenance,
                pinnedKnowledgeJson, snapshotFetchError: null, effectiveJiraConn, ct);

            if (preview.OverallState != "VALIDATED" || !preview.WillProvision)
            {
                var failureMsg = preview.RawLogs.LastOrDefault() ?? $"{parsed.RequirementId} v{parsed.Version}: validation {preview.OverallState}.";
                if (preview.OverallState == "BLOCKED" && effectiveJiraConn.Configured && !effectiveJiraConn.Connected)
                {
                    existing.AttemptCount++;
                    if (existing.AttemptCount >= 5)
                    {
                        existing.ProcessingState = RequirementProcessingState.ManualInterventionRequired;
                        existing.UnifiedStatus = "Blocked";
                        existing.LastError = $"Exhausted automatic retries during Jira connectivity validation: {effectiveJiraConn.Detail}";
                    }
                    else
                    {
                        var backoffSec = (int)Math.Min(3600, Math.Pow(2, existing.AttemptCount) * 30);
                        existing.ProcessingState = RequirementProcessingState.RetryPending;
                        existing.UnifiedStatus = "Blocked";
                        existing.NextRetryAtUtc = DateTimeOffset.UtcNow.AddSeconds(backoffSec).ToUnixTimeMilliseconds();
                        existing.LastError = effectiveJiraConn.Detail;
                    }
                    db.RequirementSyncEvents.Add(new RequirementSyncEvent
                    {
                        RequirementId = parsed.RequirementId,
                        RequirementVersion = parsed.Version,
                        EventType = "auto_sync_retry_scheduled",
                        State = existing.ProcessingState.ToString(),
                        Message = existing.LastError ?? failureMsg
                    });
                    _store?.RecordAuditLog(parsed.RequirementId, "auto_sync_retry_scheduled",
                        $"{parsed.RequirementId} v{parsed.Version}: {existing.LastError}", false);
                    await db.SaveChangesAsync(ct);
                    return new(isNew, false, false, true, existing.ProcessingState,
                        $"{parsed.RequirementId} v{parsed.Version}: {existing.LastError}", Failed: 1);
                }

                var failState = preview.OverallState == "REJECTED"
                    ? RequirementProcessingState.Rejected
                    : RequirementProcessingState.Blocked;
                existing.ProcessingState = failState;
                existing.UnifiedStatus = failState == RequirementProcessingState.Rejected ? "Failed" : "Blocked";
                existing.LastError = failureMsg;
                db.RequirementSyncEvents.Add(new RequirementSyncEvent
                {
                    RequirementId = parsed.RequirementId,
                    RequirementVersion = parsed.Version,
                    EventType = "auto_sync_validation_blocked",
                    State = failState.ToString(),
                    Message = failureMsg
                });
                _store?.RecordAuditLog(parsed.RequirementId, "auto_sync_validation_failed",
                    $"{parsed.RequirementId} v{parsed.Version}: {failureMsg}", false);
                await db.SaveChangesAsync(ct);
                return new(isNew, false, false, true, failState,
                    $"{parsed.RequirementId} v{parsed.Version}: {failureMsg}", Failed: 1);
            }

            db.RequirementSyncEvents.Add(new RequirementSyncEvent
            {
                RequirementId = parsed.RequirementId,
                RequirementVersion = parsed.Version,
                EventType = "auto_sync_authorized",
                State = "Succeeded",
                Message = $"Standing authorization active (Auto Sync Approved Requirements); internal dry-run validated {preview.PlannedTickets.Length} planned ticket(s)."
            });
            await db.SaveChangesAsync(ct);
        }

        var planned = JiraProvisionerService.BuildPlannedTickets(existing, resolvedParsed, activeMapping, validatedManifest);
        var liveFingerprint = ComputeReviewFingerprint(resolvedParsed, sourcePin.SourceRepository, sourcePin.SourceBranch, sourcePin.SourceCommit, activeMapping, planned);

        if (requireReviewedFingerprint)
        {
            if (string.IsNullOrWhiteSpace(existing.ReviewedDryRunFingerprint))
            {
                existing.UnifiedStatus = "Ready for Review";
                existing.LastError = "Dry Run review required before Sync to Jira.";
                await db.SaveChangesAsync(ct);
                return new(isNew, true, false, false, RequirementProcessingState.Validated,
                    $"{parsed.RequirementId} v{parsed.Version}: Dry Run review required before syncing to Jira.", Skipped: 1);
            }

            if (!string.Equals(existing.ReviewedDryRunFingerprint, liveFingerprint, StringComparison.Ordinal))
            {
                existing.ReviewedDryRunFingerprint = null;
                existing.ReviewedMappingDigest = null;
                existing.ReviewedPlanDigest = null;
                existing.ReviewedAtUtc = null;
                existing.UnifiedStatus = "Ready for Review";
                existing.LastError = "Dry Run review invalidated because source commit, Jira mapping, or ticket plan changed. Re-run Dry Run before Sync.";
                db.RequirementSyncEvents.Add(new RequirementSyncEvent
                {
                    RequirementId = parsed.RequirementId,
                    RequirementVersion = parsed.Version,
                    EventType = "dry_run_invalidated",
                    State = "Blocked",
                    Message = existing.LastError
                });
                await db.SaveChangesAsync(ct);
                return new(isNew, true, false, true, RequirementProcessingState.Validated,
                    $"{parsed.RequirementId} v{parsed.Version}: {existing.LastError}", Failed: 1);
            }
        }

        using var reconLease = resolvedParsed.Version > 1 ? _store?.BeginProjectReconciliation(resolvedParsed.ProjectId) : null;
        existing.UnifiedStatus = "Syncing";
        await db.SaveChangesAsync(ct);

        var provResult = await _provisioner.ProvisionAsync(existing, resolvedParsed, ct);
        await db.Entry(existing).ReloadAsync(ct);
        existing.UnifiedStatus = provResult.Success
            ? "Synced"
            : (provResult.FinalState is RequirementProcessingState.ManualInterventionRequired or RequirementProcessingState.Blocked or RequirementProcessingState.RetryPending
                ? "Blocked"
                : "Failed");
        if (provResult.RetryEligible)
        {
            var backoffSec = (int)Math.Min(3600, Math.Pow(2, Math.Max(1, existing.AttemptCount)) * 30);
            existing.NextRetryAtUtc = DateTimeOffset.UtcNow.AddSeconds(backoffSec).ToUnixTimeMilliseconds();
        }
        else if (provResult.Success)
        {
            existing.NextRetryAtUtc = null;
        }
        existing.UpdatedAtUtc = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        await db.SaveChangesAsync(ct);

        if (!provResult.Success)
        {
            _store?.RecordAuditLog(parsed.RequirementId, "requirement_sync_failed",
                $"{parsed.RequirementId} v{parsed.Version}: {provResult.Message}", false);
        }
        else if (!wasAlreadyCompleted && provResult.FinalState == RequirementProcessingState.Completed)
        {
            _store?.RecordAuditLog(parsed.RequirementId, "requirement_synced",
                $"{parsed.RequirementId} v{parsed.Version}: {provResult.Message}", true);
            if (resolvedParsed.Version > 1)
                await ReconcileRevisedRequirementExecutionStateAsync(existing, resolvedParsed, ct);
            await AutoApplyReadyForAiForRequirementAsync(existing.Id, ct);
        }

        var reconciled = provResult.TicketsReconciled + provResult.LinksRepaired;
        return new(
            isNew,
            true,
            provResult.Success,
            !provResult.Success,
            provResult.FinalState,
            $"{parsed.RequirementId} v{parsed.Version}: {provResult.Message}",
            Created: provResult.TicketsCreated,
            AlreadyProvisioned: provResult.AlreadyProvisionedTickets,
            Reconciled: reconciled,
            Skipped: 0,
            Failed: provResult.Success ? 0 : 1);
    }

    private async Task<DryRunRequirementPreviewDto> BuildAndPersistDryRunPreviewAsync(
        RequirementSourceConfig cfg,
        FactoryCentralDbContext db,
        string gitHubPath,
        byte[]? rawBytes,
        string? rawJson,
        GitHubCommitProvenance provenance,
        string? pinnedKnowledgeJson,
        string? snapshotFetchError,
        (bool Configured, bool Connected, string Detail, long? LastVerifiedAtUtc) jiraConn,
        CancellationToken ct)
    {
        var parseCheck = rawBytes is not null
            ? ApprovedRequirementValidator.ValidatePayloadBytes(rawBytes)
            : ApprovedRequirementValidator.ValidatePayload(rawJson ?? string.Empty);

        var parsed = parseCheck.Parsed;
        var sourcePin = parsed is not null
            ? await ResolveSourcePinAsync(db, parsed, fetchRemoteHead: true, ct)
            : (Resolved: false, SourceRepository: "", SourceBranch: "main", SourceCommit: "", Error: (string?)null);

        var effectiveParsed = parsed is not null && sourcePin.Resolved
            ? parsed with { SourceRepository = sourcePin.SourceRepository, SourceCommit = sourcePin.SourceCommit }
            : parsed;

        string baselineClassification = "UNKNOWN";
        string? baselineDetail = null;
        string? baselineCompatibilityError = null;
        if (effectiveParsed is not null && sourcePin.Resolved)
        {
            var baseEval = await ClassifyRepositoryBaselineAsync(
                db, effectiveParsed, sourcePin.SourceRepository, sourcePin.SourceCommit, ct);
            baselineClassification = baseEval.Classification;
            baselineDetail = baseEval.Detail;
            if (!baseEval.Compatible)
                baselineCompatibilityError = baseEval.Detail;
        }

        var preview = await BuildDryRunPreviewAsync(
            cfg, db, gitHubPath, rawBytes, rawJson, provenance,
            pinnedKnowledgeJson, snapshotFetchError, jiraConn, ct,
            sourcePin.Resolved ? sourcePin.SourceRepository : null,
            sourcePin.Resolved ? sourcePin.SourceCommit : null,
            sourcePin.Resolved ? sourcePin.SourceBranch : null,
            sourcePin.Error,
            baselineCompatibilityError,
            baselineClassification,
            baselineDetail);

        if (parsed is null)
            return preview;

        var mapping = await db.RequirementJiraMappings.AsNoTracking()
            .FirstOrDefaultAsync(m => m.ProjectId == parsed.ProjectId && m.IsActive, ct);

        if (_visualTargets is not null)
        {
            var tokenForDryRun = await ResolveTokenAsync(db, cfg.CredentialId, ct);
            var transientReq = new IncomingRequirement
            {
                RequirementId = parsed.RequirementId,
                Version = parsed.Version,
                ProjectId = parsed.ProjectId,
                KnowledgeCommit = parsed.KnowledgeCommit,
                GitHubCommitSha = provenance.Sha,
                GitHubPath = gitHubPath,
                GitHubBlobUrl = $"https://github.com/{cfg.RepoOwner}/{cfg.RepoName}/blob/{(!string.IsNullOrWhiteSpace(provenance.Sha) ? provenance.Sha : cfg.Branch)}/{gitHubPath}",
                PublicationPrNumber = provenance.PullRequestNumber,
                MergeCommitSha = provenance.MergeCommitSha ?? provenance.Sha,
                PayloadHash = parsed.PayloadHash,
                PayloadJson = rawJson ?? (rawBytes is not null ? CanonicalJsonHasher.DecodeStrictUtf8WithoutBom(rawBytes) : "{}")
            };

            var daRes = await _visualTargets.ValidateDryRunOnlyAsync(
                transientReq, $"https://github.com/{cfg.RepoOwner}/{cfg.RepoName}", tokenForDryRun, ct);

            if (!daRes.Success)
            {
                var errMsg = $"[{daRes.ErrorCode ?? DesignArtifactErrorCodes.ManifestInvalid}] {daRes.ErrorMessage}";
                var updatedChecks = preview.Checks.Append(
                    new DryRunValidationCheckDto("Design Artifact Manifest & Visual Assets", "FAIL", errMsg)).ToArray();
                var updatedLogs = preview.RawLogs.Append($"[FAIL] Design Artifact Verification: {errMsg}").ToArray();
                preview = preview with
                {
                    OverallState = "REJECTED",
                    WillProvision = false,
                    Checks = updatedChecks,
                    PlannedTickets = [],
                    RawLogs = updatedLogs
                };
            }
            else if (daRes.HasPinnedAssets && daRes.Manifest is not null)
            {
                var summaryMsg = $"Verified design '{daRes.Manifest.DesignArtifactId}' v{daRes.Manifest.DesignVersion} ({daRes.Manifest.Screens.Count} screens, {daRes.Manifest.AllAssets().Count()} assets, bundle={daRes.Manifest.ArtifactBundleSha256[..Math.Min(12, daRes.Manifest.ArtifactBundleSha256.Length)]}...).";
                var updatedChecks = preview.Checks.Append(
                    new DryRunValidationCheckDto("Design Artifact Manifest & Visual Assets", "PASS", summaryMsg)).ToArray();
                var updatedLogs = preview.RawLogs.Append($"[PASS] {summaryMsg}").ToArray();
                var replanned = mapping is not null && preview.WillProvision
                    ? JiraProvisionerService.BuildPlannedTickets(transientReq, effectiveParsed ?? parsed, mapping, daRes.Manifest)
                    : preview.PlannedTickets;
                preview = preview with
                {
                    Checks = updatedChecks,
                    PlannedTickets = replanned,
                    RawLogs = updatedLogs
                };
            }
        }
        var localProjects = await db.Projects.AsNoTracking().ToListAsync(ct);
        var localMappings = mapping is not null ? new List<RequirementJiraMapping> { mapping } : new List<RequirementJiraMapping>();

        var existingTickets = await db.RequirementJiraTickets.AsNoTracking()
            .Where(t => t.RequirementId == parsed.RequirementId && t.RequirementVersion == parsed.Version)
            .OrderBy(t => t.TaskId)
            .Select(t => new DryRunExistingIssueDto(t.TaskId, t.JiraIssueKey, t.JiraBrowseUrl, t.IssueType, t.InitialStatus))
            .ToArrayAsync(ct);

        if (existingTickets.Length == 0 && parsed.Version > 1)
        {
            existingTickets = (await db.RequirementJiraTickets.AsNoTracking()
                .Where(t => t.RequirementId == parsed.RequirementId && t.RequirementVersion < parsed.Version)
                .ToListAsync(ct))
                .GroupBy(t => t.TaskId, StringComparer.Ordinal)
                .Select(g => g.OrderByDescending(x => x.RequirementVersion).First())
                .OrderBy(t => t.TaskId, StringComparer.Ordinal)
                .Select(t => new DryRunExistingIssueDto(t.TaskId, t.JiraIssueKey, t.JiraBrowseUrl, t.IssueType, t.InitialStatus))
                .ToArray();
        }

        var nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var commitRef = !string.IsNullOrWhiteSpace(provenance.Sha) ? provenance.Sha : cfg.Branch;
        var blobUrl = $"https://github.com/{cfg.RepoOwner}/{cfg.RepoName}/blob/{commitRef}/{gitHubPath}";

        var existingRow = await db.IncomingRequirements.FirstOrDefaultAsync(
            r => r.RequirementId == parsed.RequirementId && r.Version == parsed.Version, ct);

        bool canReview = (preview.OverallState == "VALIDATED" || preview.OverallState == "ALREADY_SYNCED") && sourcePin.Resolved && mapping is not null;
        string? fingerprint = null;
        string? mapDigest = null;
        string? planDigest = null;
        if (canReview && effectiveParsed is not null && mapping is not null)
        {
            mapDigest = ComputeMappingDigest(mapping);
            planDigest = ComputePlanDigest(preview.PlannedTickets);
            fingerprint = ComputeReviewFingerprint(effectiveParsed, sourcePin.SourceRepository, sourcePin.SourceBranch, sourcePin.SourceCommit, mapping, preview.PlannedTickets);
        }

        if (existingRow is null && parseCheck.IsValid)
        {
            existingRow = new IncomingRequirement
            {
                RequirementId = parsed.RequirementId,
                Version = parsed.Version,
                ProjectId = parsed.ProjectId,
                SchemaVersion = parsed.SchemaVersion,
                SourceRepository = sourcePin.Resolved ? sourcePin.SourceRepository : parsed.SourceRepository,
                SourceBranch = sourcePin.SourceBranch,
                SourceCommit = sourcePin.Resolved ? sourcePin.SourceCommit : parsed.SourceCommit,
                ResolvedSourceRepository = sourcePin.Resolved ? sourcePin.SourceRepository : null,
                ResolvedSourceBranch = sourcePin.Resolved ? sourcePin.SourceBranch : null,
                ResolvedSourceCommit = sourcePin.Resolved ? sourcePin.SourceCommit : null,
                KnowledgeCommit = parsed.KnowledgeCommit,
                KnowledgeRevision = parsed.KnowledgeRevision,
                PublicationPrNumber = provenance.PullRequestNumber,
                MergeCommitSha = provenance.MergeCommitSha ?? provenance.Sha,
                BlobSha = provenance.FileBlobSha,
                Title = parsed.Title,
                PayloadJson = rawJson ?? CanonicalJsonHasher.DecodeStrictUtf8WithoutBom(rawBytes!),
                PayloadHash = parsed.PayloadHash,
                ApprovalJson = JsonSerializer.Serialize(parsed.Approval, FactoryJson.Options),
                GitHubPath = gitHubPath,
                GitHubCommitSha = provenance.Sha,
                GitHubBlobUrl = blobUrl,
                PublisherIdentity = provenance.MergedByLogin ?? provenance.AuthorLogin,
                ProvenanceVerified = preview.Provenance.Verified,
                ProvenanceDetail = preview.Provenance.Detail,
                ValidationStatus = RequirementValidationStatus.Valid,
                ValidationErrorsJson = "[]",
                ProcessingState = preview.OverallState == "VALIDATED" ? RequirementProcessingState.Validated : RequirementProcessingState.Blocked,
                SupersedesVersion = parsed.Supersedes,
                TaskCount = parsed.Tasks.Length,
                DiscoveredAtUtc = nowMs,
                UpdatedAtUtc = nowMs
            };
            db.IncomingRequirements.Add(existingRow);
        }

        if (existingRow is not null)
        {
            if (sourcePin.Resolved)
            {
                existingRow.SourceRepository = sourcePin.SourceRepository;
                existingRow.SourceBranch = sourcePin.SourceBranch;
                existingRow.SourceCommit = sourcePin.SourceCommit;
                existingRow.ResolvedSourceRepository = sourcePin.SourceRepository;
                existingRow.ResolvedSourceBranch = sourcePin.SourceBranch;
                existingRow.ResolvedSourceCommit = sourcePin.SourceCommit;
            }
            if (existingRow.ProcessingState != RequirementProcessingState.Completed)
            {
                if (preview.OverallState == "VALIDATED" && fingerprint is not null)
                {
                    existingRow.ValidationStatus = RequirementValidationStatus.Valid;
                    existingRow.ValidationErrorsJson = "[]";
                    existingRow.ProcessingState = RequirementProcessingState.Validated;
                    existingRow.ReviewedDryRunFingerprint = fingerprint;
                    existingRow.ReviewedMappingDigest = mapDigest;
                    existingRow.ReviewedPlanDigest = planDigest;
                    existingRow.ReviewedAtUtc = nowMs;
                    existingRow.LastError = null;
                    db.RequirementSyncEvents.Add(new RequirementSyncEvent
                    {
                        RequirementId = parsed.RequirementId,
                        RequirementVersion = parsed.Version,
                        EventType = "dry_run_reviewed",
                        State = "Succeeded",
                        Message = $"Dry Run reviewed {parsed.RequirementId} v{parsed.Version} ({preview.PlannedTickets.Length} planned tickets -> {mapping?.JiraProjectKey}, commit={sourcePin.SourceCommit[..Math.Min(8, sourcePin.SourceCommit.Length)]}).",
                        ReceiptJson = JsonSerializer.Serialize(new { fingerprint, sourceRepository = sourcePin.SourceRepository, sourceCommit = sourcePin.SourceCommit, jiraProjectKey = mapping?.JiraProjectKey }, FactoryJson.Options)
                    });
                }
                else
                {
                    existingRow.ReviewedDryRunFingerprint = null;
                    existingRow.ReviewedMappingDigest = null;
                    existingRow.ReviewedPlanDigest = null;
                    existingRow.ReviewedAtUtc = null;
                }
            }
            existingRow.UnifiedStatus = ComputeUnifiedStatus(existingRow, localProjects, localMappings);
            existingRow.UpdatedAtUtc = nowMs;
            await db.SaveChangesAsync(ct);
        }

        var unifiedStatus = existingRow?.UnifiedStatus
            ?? (preview.OverallState == "ALREADY_SYNCED" ? "Synced"
                : !sourcePin.Resolved || mapping is null ? "Awaiting Onboarding"
                : preview.OverallState == "VALIDATED" ? "Ready to Sync"
                : preview.OverallState == "BLOCKED" ? "Blocked" : "Failed");

        return preview with
        {
            SourceRepository = sourcePin.Resolved ? sourcePin.SourceRepository : preview.SourceRepository,
            SourceCommit = sourcePin.Resolved ? sourcePin.SourceCommit : preview.SourceCommit,
            SourceBranch = sourcePin.SourceBranch,
            UnifiedStatus = unifiedStatus,
            ReviewedFingerprint = fingerprint,
            ReviewValid = fingerprint is not null && preview.OverallState == "VALIDATED",
            ReviewInvalidationReason = sourcePin.Error,
            DependencyLinkCount = parsed.DependencyLinkCount,
            WaveCount = parsed.WaveCount,
            ExistingIssues = existingTickets
        };
    }

    private async Task<(bool Resolved, string SourceRepository, string SourceBranch, string SourceCommit, string? Error)>
        ResolveSourcePinAsync(FactoryCentralDbContext db, ParsedApprovedRequirement parsed, bool fetchRemoteHead, CancellationToken ct)
    {
        var pid = parsed.ProjectId.Trim().ToLowerInvariant();
        var localProj = await db.Projects.AsNoTracking()
            .FirstOrDefaultAsync(p => (p.KnowledgeProjectId != null && p.KnowledgeProjectId.ToLower() == pid) || p.Name.ToLower() == pid, ct);
        var branch = !string.IsNullOrWhiteSpace(localProj?.DefaultBranch) ? localProj.DefaultBranch.Trim() : "main";

        if (!string.IsNullOrWhiteSpace(parsed.SourceRepository) && !string.IsNullOrWhiteSpace(parsed.SourceCommit))
            return (true, parsed.SourceRepository, branch, parsed.SourceCommit, null);

        var checkpoint = await db.ProjectOnboardingCheckpoints.AsNoTracking()
            .FirstOrDefaultAsync(c => c.ProjectId.ToLower() == pid, ct);

        var repoUrl = localProj?.GitHubUrl ?? checkpoint?.GitHubCanonicalUrl;
        if (localProj is null || string.IsNullOrWhiteSpace(repoUrl) || (checkpoint is not null && !checkpoint.GitHubVerified))
            return (false, string.Empty, branch, string.Empty, $"Project '{parsed.ProjectId}' requires verified GitHub source onboarding before provisioning.");

        var slug = ExtractGitHubRepoSlug(repoUrl);
        if (string.IsNullOrWhiteSpace(slug))
            return (false, string.Empty, branch, string.Empty, $"Invalid GitHub repository URL '{repoUrl}' on project '{parsed.ProjectId}'.");

        if (checkpoint is not null && !string.IsNullOrWhiteSpace(checkpoint.GitHubBranch) && string.IsNullOrWhiteSpace(localProj.DefaultBranch))
            branch = checkpoint.GitHubBranch.Trim();

        string? commitSha = null;
        if (fetchRemoteHead)
        {
            var tok = await ResolveTokenAsync(db, localProj.CredentialId ?? checkpoint?.GitHubCredentialId, ct);
            var (brOk, headSha, _) = await _github.VerifyRemoteBranch(repoUrl, branch, tok, ct);
            if (brOk && !string.IsNullOrWhiteSpace(headSha) && Regex.IsMatch(headSha.Trim(), @"^[a-f0-9]{40}$", RegexOptions.IgnoreCase))
                commitSha = headSha.Trim().ToLowerInvariant();
        }

        if (string.IsNullOrWhiteSpace(commitSha) && !string.IsNullOrWhiteSpace(checkpoint?.GitHubHeadSha) &&
            Regex.IsMatch(checkpoint.GitHubHeadSha.Trim(), @"^[a-f0-9]{40}$", RegexOptions.IgnoreCase))
        {
            commitSha = checkpoint.GitHubHeadSha.Trim().ToLowerInvariant();
        }

        if (string.IsNullOrWhiteSpace(commitSha))
            return (false, slug, branch, string.Empty, $"Could not resolve verified HEAD commit for '{slug}@{branch}'. Verify GitHub repository in Control Center -> Projects.");

        return (true, slug, branch, commitSha, null);
    }

    private static string? ExtractGitHubRepoSlug(string url)
    {
        var m = Regex.Match(url.Trim(), @"github\.com[:/]([A-Za-z0-9_.-]+)/([A-Za-z0-9_.-]+?)(?:\.git)?/?$", RegexOptions.IgnoreCase);
        return m.Success ? $"{m.Groups[1].Value}/{m.Groups[2].Value}" : null;
    }

    private async Task<(bool Ok, FactoryCentral.Domain.Execution.DesignArtifactManifest? Manifest, string? Error)> ValidateAndImportDesignForRequirementAsync(
        FactoryCentralDbContext db,
        IncomingRequirement req,
        CancellationToken ct)
    {
        if (_visualTargets is null)
            return (true, null, null);

        var cfg = await db.RequirementSources.AsNoTracking().FirstOrDefaultAsync(ct);
        var repoUrl = cfg is not null && !string.IsNullOrWhiteSpace(cfg.RepoOwner) && !string.IsNullOrWhiteSpace(cfg.RepoName)
            ? $"https://github.com/{cfg.RepoOwner}/{cfg.RepoName}"
            : null;
        var token = cfg is not null ? await ResolveTokenAsync(db, cfg.CredentialId, ct) : null;
        var daRes = await _visualTargets.ValidateAndImportForRequirementAsync(req, repoUrl, token, ct);
        if (!daRes.Success)
        {
            var errMsg = $"[{daRes.ErrorCode ?? DesignArtifactErrorCodes.ManifestInvalid}] {daRes.ErrorMessage}";
            return (false, null, errMsg);
        }
        return (true, daRes.Manifest, null);
    }

    public static string ComputeMappingDigest(RequirementJiraMapping m) =>
        CanonicalJsonHasher.ComputeSha256Hex(JsonSerializer.Serialize(new
        {
            jiraProjectKey = m.JiraProjectKey,
            epicIssueType = m.EpicIssueType,
            taskIssueType = m.TaskIssueType,
            storyIssueType = m.StoryIssueType,
            subTaskIssueType = m.SubTaskIssueType,
            initialStatus = m.InitialStatus,
            dependencyLinkType = m.DependencyLinkType,
            createParentEpic = m.CreateParentEpic,
            labelsJson = m.LabelsJson,
            componentsJson = m.ComponentsJson,
            correlationFieldId = m.CorrelationFieldId
        }, FactoryJson.Options));

    public static string ComputePlanDigest(PlannedJiraTicketSpec[] plan) =>
        CanonicalJsonHasher.ComputeSha256Hex(JsonSerializer.Serialize(plan.Select(t => new
        {
            t.TaskId,
            t.IssueType,
            t.InitialStatus,
            t.Summary,
            t.Description,
            t.Dependencies,
            t.ParentTaskId,
            t.Labels,
            t.Components
        }), FactoryJson.Options));

    public static string ComputeReviewFingerprint(
        ParsedApprovedRequirement parsed,
        string sourceRepo,
        string sourceBranch,
        string sourceCommit,
        RequirementJiraMapping mapping,
        PlannedJiraTicketSpec[] plan) =>
        CanonicalJsonHasher.ComputeSha256Hex(JsonSerializer.Serialize(new
        {
            requirementId = parsed.RequirementId,
            version = parsed.Version,
            payloadHash = parsed.PayloadHash,
            sourceRepository = sourceRepo,
            sourceBranch,
            sourceCommit,
            mappingDigest = ComputeMappingDigest(mapping),
            planDigest = ComputePlanDigest(plan)
        }, FactoryJson.Options));

    public static string ComputeUnifiedStatus(
        IncomingRequirement req,
        IReadOnlyCollection<Domain.ControlCenter.ProjectConfig> projects,
        IReadOnlyCollection<RequirementJiraMapping> mappings)
    {
        if (req.ProcessingState == RequirementProcessingState.Completed) return "Synced";
        if (req.ProcessingState is RequirementProcessingState.CreatingJiraIssues or RequirementProcessingState.LinkingDependencies or RequirementProcessingState.RetryPending) return "Syncing";
        if (req.ProcessingState == RequirementProcessingState.Rejected || req.ValidationStatus == RequirementValidationStatus.Rejected) return "Failed";
        if (req.ProcessingState == RequirementProcessingState.ManualInterventionRequired) return "Blocked";

        var pid = req.ProjectId.Trim().ToLowerInvariant();
        var proj = projects.FirstOrDefault(p =>
            (!string.IsNullOrWhiteSpace(p.KnowledgeProjectId) && p.KnowledgeProjectId.ToLowerInvariant() == pid) ||
            p.Name.ToLowerInvariant() == pid);
        var map = mappings.FirstOrDefault(m => m.ProjectId.ToLowerInvariant() == pid && m.IsActive);
        if (proj is null || string.IsNullOrWhiteSpace(proj.GitHubUrl) || map is null)
            return "Awaiting Onboarding";

        if (req.ProcessingState == RequirementProcessingState.Blocked)
            return "Blocked";

        if (!string.IsNullOrWhiteSpace(req.ReviewedDryRunFingerprint) &&
            string.Equals(req.ReviewedMappingDigest, ComputeMappingDigest(map), StringComparison.Ordinal))
            return "Ready to Sync";

        return "Ready for Review";
    }

    private static DryRunRequirementPreviewDto BuildFailurePreview(
        RequirementSourceConfig cfg,
        FactoryCentralDbContext db,
        string gitHubPath,
        GitHubCommitProvenance provenance,
        (bool Configured, bool Connected, string Detail, long? LastVerifiedAtUtc) jiraConn,
        string blobUrl,
        string failedCheckName,
        string errorMessage)
    {
        var (_, provDetail) = ApprovedRequirementValidator.VerifyPublicationProvenance(
            cfg, cfg.RepoOwner, cfg.RepoName, cfg.Branch, provenance, null);

        var prUrl = provenance.PullRequestNumber.HasValue
            ? $"https://github.com/{cfg.RepoOwner}/{cfg.RepoName}/pull/{provenance.PullRequestNumber.Value}"
            : null;

        var checks = new[]
        {
            new DryRunValidationCheckDto(failedCheckName, "FAIL", errorMessage),
            new DryRunValidationCheckDto("Contract V2 Schema & Canonical Bytes", "NOT CHECKED", "Skipped due to earlier fetch/encoding failure."),
            new DryRunValidationCheckDto("Canonical SHA-256 Integrity", "NOT CHECKED", "Skipped due to earlier failure."),
            new DryRunValidationCheckDto("Task Dependency DAG", "NOT CHECKED", "Skipped due to earlier failure."),
            new DryRunValidationCheckDto("Merged PR Provenance & Actor Policy", provenance.PullRequestNumber.HasValue ? "PASS" : "FAIL", provDetail),
            new DryRunValidationCheckDto("Database Policy & Supersession", "NOT CHECKED", "Skipped due to earlier failure."),
            new DryRunValidationCheckDto("Jira Connection & Project Mapping", "NOT CHECKED", "Skipped due to earlier failure.")
        };

        return new DryRunRequirementPreviewDto(
            GitHubPath: gitHubPath,
            GitHubBlobUrl: blobUrl,
            RequirementId: null,
            Version: null,
            Title: null,
            ProjectId: null,
            Objective: null,
            SourceRepository: null,
            SourceCommit: null,
            KnowledgeCommit: null,
            KnowledgeRevision: null,
            PayloadHash: null,
            OverallState: "REJECTED",
            WillProvision: false,
            Checks: checks,
            Provenance: new DryRunProvenanceDto(
                Verified: false,
                PullRequestNumber: provenance.PullRequestNumber,
                PullRequestUrl: prUrl,
                MergeCommitSha: provenance.MergeCommitSha,
                Branch: cfg.Branch,
                ActorLogin: provenance.PullRequestUserLogin ?? provenance.AuthorLogin,
                ActorId: provenance.PullRequestUserId,
                MergedByLogin: provenance.MergedByLogin,
                MergedById: provenance.MergedById,
                CommitSha: provenance.Sha,
                Detail: provDetail),
            Jira: new DryRunJiraMappingSummaryDto(
                JiraConfigured: jiraConn.Configured,
                JiraConnected: jiraConn.Connected,
                JiraConnectionDetail: jiraConn.Detail,
                MappingFound: false,
                ProjectId: null,
                JiraProjectKey: null,
                TaskIssueType: null,
                InitialStatus: null,
                DependencyLinkType: null,
                CreateParentEpic: false,
                ValidationDetail: null,
                LastVerifiedAtUtc: jiraConn.LastVerifiedAtUtc),
            PlannedTickets: [],
            DependencyGraph: [],
            RawLogs: [$"[FAIL] {failedCheckName}: {errorMessage}"]);
    }

    public static async Task<DryRunRequirementPreviewDto> BuildDryRunPreviewAsync(
        RequirementSourceConfig cfg,
        FactoryCentralDbContext db,
        string gitHubPath,
        byte[]? rawBytes,
        string? rawJson,
        GitHubCommitProvenance provenance,
        string? pinnedKnowledgeJson,
        string? snapshotFetchError,
        (bool Configured, bool Connected, string Detail, long? LastVerifiedAtUtc) jiraConn,
        CancellationToken ct = default,
        string? resolvedSourceRepo = null,
        string? resolvedSourceCommit = null,
        string? resolvedSourceBranch = null,
        string? sourceResolutionError = null,
        string? baselineCompatibilityError = null,
        string? baselineClassification = null,
        string? baselineDetail = null)
    {
        var logs = new List<string>();
        var commitRef = !string.IsNullOrWhiteSpace(provenance.Sha) ? provenance.Sha : cfg.Branch;
        var blobUrl = $"https://github.com/{cfg.RepoOwner}/{cfg.RepoName}/blob/{commitRef}/{gitHubPath}";
        var prUrl = provenance.PullRequestNumber.HasValue
            ? $"https://github.com/{cfg.RepoOwner}/{cfg.RepoName}/pull/{provenance.PullRequestNumber.Value}"
            : null;

        var payloadValidation = rawBytes is not null
            ? ApprovedRequirementValidator.ValidatePayloadBytes(rawBytes)
            : ApprovedRequirementValidator.ValidatePayload(rawJson ?? string.Empty);

        var parsed = payloadValidation.Parsed;
        if (parsed is not null && !string.IsNullOrWhiteSpace(resolvedSourceRepo) && !string.IsNullOrWhiteSpace(resolvedSourceCommit))
        {
            parsed = parsed with { SourceRepository = resolvedSourceRepo, SourceCommit = resolvedSourceCommit };
        }
        var (trusted, provenanceDetail) = ApprovedRequirementValidator.VerifyPublicationProvenance(
            cfg, cfg.RepoOwner, cfg.RepoName, cfg.Branch, provenance, parsed);

        var checks = new List<DryRunValidationCheckDto>();

        var hashErrors = payloadValidation.Errors
            .Where(e => e.Contains("payloadHash", StringComparison.OrdinalIgnoreCase) || e.Contains("SHA-256", StringComparison.OrdinalIgnoreCase))
            .ToArray();
        var dagErrors = payloadValidation.Errors
            .Where(e => e.Contains("dependsOn", StringComparison.OrdinalIgnoreCase) || e.Contains("cycle", StringComparison.OrdinalIgnoreCase) || e.Contains("dependency", StringComparison.OrdinalIgnoreCase))
            .ToArray();
        var schemaErrors = payloadValidation.Errors
            .Except(hashErrors)
            .Except(dagErrors)
            .ToArray();

        if (schemaErrors.Length > 0)
        {
            var detail = string.Join("; ", schemaErrors);
            checks.Add(new DryRunValidationCheckDto("Contract V2 Schema & Canonical Bytes", "FAIL", detail));
            logs.Add($"[FAIL] Schema & Canonical Bytes: {detail}");
        }
        else
        {
            var detail = $"Schema v{parsed?.SchemaVersion ?? "2.0"} canonical UTF-8 JSON verified.";
            checks.Add(new DryRunValidationCheckDto("Contract V2 Schema & Canonical Bytes", "PASS", detail));
            logs.Add($"[PASS] {detail}");
        }

        if (hashErrors.Length > 0)
        {
            var detail = string.Join("; ", hashErrors);
            checks.Add(new DryRunValidationCheckDto("Canonical SHA-256 Integrity", "FAIL", detail));
            logs.Add($"[FAIL] SHA-256 Integrity: {detail}");
        }
        else if (parsed is not null)
        {
            var detail = $"Canonical payloadHash {parsed.PayloadHash[..Math.Min(16, parsed.PayloadHash.Length)]}... verified.";
            checks.Add(new DryRunValidationCheckDto("Canonical SHA-256 Integrity", "PASS", detail));
            logs.Add($"[PASS] {detail}");
        }
        else
        {
            checks.Add(new DryRunValidationCheckDto("Canonical SHA-256 Integrity", "NOT CHECKED", "Skipped because payload envelope could not be parsed."));
        }

        if (dagErrors.Length > 0)
        {
            var detail = string.Join("; ", dagErrors);
            checks.Add(new DryRunValidationCheckDto("Task Dependency DAG", "FAIL", detail));
            logs.Add($"[FAIL] Dependency DAG: {detail}");
        }
        else if (parsed is not null)
        {
            var detail = $"{parsed.Tasks.Length} task(s), acyclic dependency graph verified.";
            checks.Add(new DryRunValidationCheckDto("Task Dependency DAG", "PASS", detail));
            logs.Add($"[PASS] {detail}");
        }
        else
        {
            checks.Add(new DryRunValidationCheckDto("Task Dependency DAG", "NOT CHECKED", "Skipped because tasks could not be parsed."));
        }

        bool snapshotOk = true;
        if (!payloadValidation.IsValid || parsed is null)
        {
            checks.Add(new DryRunValidationCheckDto("Pinned Knowledge Snapshot", "NOT CHECKED", "Skipped due to payload validation errors."));
        }
        else if (!string.IsNullOrWhiteSpace(snapshotFetchError))
        {
            snapshotOk = false;
            var detail = $"Snapshot {parsed.KnowledgeCommit} unavailable: {snapshotFetchError}";
            checks.Add(new DryRunValidationCheckDto("Pinned Knowledge Snapshot", "FAIL", detail));
            logs.Add($"[FAIL] {detail}");
        }
        else if (!string.IsNullOrWhiteSpace(pinnedKnowledgeJson))
        {
            var snapErrors = ApprovedRequirementValidator.VerifyPinnedKnowledgeSnapshot(parsed, pinnedKnowledgeJson);
            if (snapErrors.Count > 0)
            {
                snapshotOk = false;
                var detail = string.Join("; ", snapErrors);
                checks.Add(new DryRunValidationCheckDto("Pinned Knowledge Snapshot", "FAIL", detail));
                logs.Add($"[FAIL] Pinned Knowledge Snapshot: {detail}");
            }
            else
            {
                var detail = $"Commit {parsed.KnowledgeCommit[..Math.Min(8, parsed.KnowledgeCommit.Length)]} (rev {parsed.KnowledgeRevision}) verified.";
                checks.Add(new DryRunValidationCheckDto("Pinned Knowledge Snapshot", "PASS", detail));
                logs.Add($"[PASS] {detail}");
            }
        }
        else
        {
            checks.Add(new DryRunValidationCheckDto("Pinned Knowledge Snapshot", "NOT CHECKED", "No pinned knowledge snapshot supplied to check."));
        }

        checks.Add(new DryRunValidationCheckDto(
            "Merged PR Provenance & Actor Policy",
            trusted ? "PASS" : "FAIL",
            provenanceDetail));
        logs.Add($"[{(trusted ? "PASS" : "FAIL")}] {provenanceDetail}");

        RequirementJiraMapping? mapping = null;
        bool isDuplicate = false;
        bool isBlocked = false;

        if (parsed is not null)
        {
            mapping = await db.RequirementJiraMappings.AsNoTracking()
                .FirstOrDefaultAsync(m => m.ProjectId == parsed.ProjectId && m.IsActive, ct);

            if (!payloadValidation.IsValid || !snapshotOk || !trusted)
            {
                checks.Add(new DryRunValidationCheckDto("Database Policy & Supersession", "NOT CHECKED", "Skipped due to earlier validation/provenance failure."));
            }
            else
            {
                var policyOutcome = await ApprovedRequirementValidator.ValidatePolicyAgainstDatabaseAsync(db, parsed, gitHubPath, ct);
                if (policyOutcome.IsDuplicate)
                {
                    isDuplicate = true;
                    const string dupMsg = "Requirement version is already synced cleanly in Factory Central.";
                    checks.Add(new DryRunValidationCheckDto("Database Policy & Supersession", "PASS", dupMsg));
                    logs.Add($"[PASS] {dupMsg}");
                }
                else if (!policyOutcome.IsValid)
                {
                    isBlocked = true;
                    var detail = string.Join("; ", policyOutcome.Errors);
                    checks.Add(new DryRunValidationCheckDto("Database Policy & Supersession", "FAIL", detail));
                    logs.Add($"[FAIL] Policy/Mapping: {detail}");
                }
                else
                {
                    const string polMsg = "No duplicates or stale version conflicts; project mapping exists.";
                    checks.Add(new DryRunValidationCheckDto("Database Policy & Supersession", "PASS", polMsg));
                    logs.Add($"[PASS] {polMsg}");
                }
            }
        }
        else
        {
            checks.Add(new DryRunValidationCheckDto("Database Policy & Supersession", "NOT CHECKED", "Skipped because payload could not be parsed."));
        }

        if (parsed is null)
        {
            checks.Add(new DryRunValidationCheckDto("Jira Connection & Project Mapping", "NOT CHECKED", "Skipped because projectId could not be parsed."));
        }
        else if (mapping is null)
        {
            var msg = $"No active Jira mapping for projectId '{parsed.ProjectId}'.";
            checks.Add(new DryRunValidationCheckDto("Jira Connection & Project Mapping", "FAIL", msg));
            logs.Add($"[FAIL] {msg}");
        }
        else if (!jiraConn.Configured)
        {
            var msg = $"Mapping '{parsed.ProjectId} -> {mapping.JiraProjectKey}' found, but Jira REST credentials are not configured.";
            checks.Add(new DryRunValidationCheckDto("Jira Connection & Project Mapping", "FAIL", msg));
            logs.Add($"[FAIL] {msg}");
        }
        else if (!jiraConn.Connected)
        {
            var msg = $"Mapping '{parsed.ProjectId} -> {mapping.JiraProjectKey}' found, but Jira connection check failed: {jiraConn.Detail}";
            checks.Add(new DryRunValidationCheckDto("Jira Connection & Project Mapping", "FAIL", msg));
            logs.Add($"[FAIL] {msg}");
        }
        else
        {
            var msg = $"Connected ({jiraConn.Detail}) · Target {mapping.JiraProjectKey} ({mapping.TaskIssueType}, initial='{mapping.InitialStatus}', epic={mapping.CreateParentEpic}).";
            checks.Add(new DryRunValidationCheckDto("Jira Connection & Project Mapping", "PASS", msg));
            logs.Add($"[PASS] {msg}");
        }

        if (parsed is not null)
        {
            if (!string.IsNullOrWhiteSpace(sourceResolutionError))
            {
                isBlocked = true;
                checks.Add(new DryRunValidationCheckDto("Target Source Repository & Commit", "FAIL", sourceResolutionError));
                logs.Add($"[FAIL] {sourceResolutionError}");
            }
            else if (!string.IsNullOrWhiteSpace(parsed.SourceRepository) && !string.IsNullOrWhiteSpace(parsed.SourceCommit))
            {
                var br = resolvedSourceBranch ?? "main";
                var srcMsg = $"{parsed.SourceRepository} ({br}) @ {parsed.SourceCommit[..Math.Min(12, parsed.SourceCommit.Length)]}";
                checks.Add(new DryRunValidationCheckDto("Target Source Repository & Commit", "PASS", srcMsg));
                logs.Add($"[PASS] Source pin: {srcMsg}");
            }

            if (!string.IsNullOrWhiteSpace(baselineCompatibilityError))
            {
                isBlocked = true;
                checks.Add(new DryRunValidationCheckDto("Repository Baseline Compatibility", "FAIL", baselineCompatibilityError));
                logs.Add($"[FAIL] {baselineCompatibilityError}");
            }
            else if (string.IsNullOrWhiteSpace(sourceResolutionError) && !string.IsNullOrWhiteSpace(parsed.SourceRepository))
            {
                var bClass = string.IsNullOrWhiteSpace(baselineClassification)
                    ? (RequiresExistingSourceBaseline(parsed) ? "EXISTING_PROJECT" : "NEW_PROJECT")
                    : baselineClassification;
                var bDetail = baselineDetail ?? $"{bClass}: requirement baseline expectations are compatible with target repository.";
                checks.Add(new DryRunValidationCheckDto("Repository Baseline Compatibility", "PASS", bDetail));
            }
        }

        string overallState;
        if (!payloadValidation.IsValid || !snapshotOk || !trusted)
            overallState = "REJECTED";
        else if (isDuplicate)
            overallState = "ALREADY_SYNCED";
        else if (isBlocked || mapping is null || !jiraConn.Configured || !jiraConn.Connected)
            overallState = "BLOCKED";
        else
            overallState = "VALIDATED";

        PlannedJiraTicketSpec[] plannedTickets = [];
        if (parsed is not null && mapping is not null && !isDuplicate && overallState == "VALIDATED")
        {
            var transientReq = new IncomingRequirement
            {
                RequirementId = parsed.RequirementId,
                Version = parsed.Version,
                ProjectId = parsed.ProjectId,
                PayloadJson = rawJson ?? (rawBytes is not null ? CanonicalJsonHasher.DecodeStrictUtf8WithoutBom(rawBytes) : string.Empty),
                GitHubPath = gitHubPath,
                GitHubBlobUrl = blobUrl,
                PublicationPrNumber = provenance.PullRequestNumber,
                MergeCommitSha = provenance.MergeCommitSha ?? provenance.Sha,
                GitHubCommitSha = provenance.Sha
            };
            plannedTickets = JiraProvisionerService.BuildPlannedTickets(transientReq, parsed, mapping);
            logs.Add($"[DRY-RUN VALID] Planned {plannedTickets.Length} Jira ticket(s) via shared JiraProvisionerService payload builder without writing to Jira.");
        }

        var depGraph = parsed?.Tasks
            .Select(t => new DryRunDependencyEdgeDto(t.Id, t.Title, t.DependsOn))
            .ToArray() ?? [];

        return new DryRunRequirementPreviewDto(
            GitHubPath: gitHubPath,
            GitHubBlobUrl: blobUrl,
            RequirementId: parsed?.RequirementId,
            Version: parsed?.Version,
            Title: parsed?.Title,
            ProjectId: parsed?.ProjectId,
            Objective: parsed?.Objective,
            SourceRepository: parsed?.SourceRepository,
            SourceCommit: parsed?.SourceCommit,
            KnowledgeCommit: parsed?.KnowledgeCommit,
            KnowledgeRevision: parsed?.KnowledgeRevision,
            PayloadHash: parsed?.PayloadHash,
            OverallState: overallState,
            WillProvision: overallState == "VALIDATED" && plannedTickets.Length > 0,
            Checks: checks.ToArray(),
            Provenance: new DryRunProvenanceDto(
                Verified: trusted,
                PullRequestNumber: provenance.PullRequestNumber,
                PullRequestUrl: prUrl,
                MergeCommitSha: provenance.MergeCommitSha,
                Branch: cfg.Branch,
                ActorLogin: provenance.PullRequestUserLogin ?? provenance.AuthorLogin,
                ActorId: provenance.PullRequestUserId,
                MergedByLogin: provenance.MergedByLogin,
                MergedById: provenance.MergedById,
                CommitSha: provenance.Sha,
                Detail: provenanceDetail),
            Jira: new DryRunJiraMappingSummaryDto(
                JiraConfigured: jiraConn.Configured,
                JiraConnected: jiraConn.Connected,
                JiraConnectionDetail: jiraConn.Detail,
                MappingFound: mapping is not null,
                ProjectId: mapping?.ProjectId ?? parsed?.ProjectId,
                JiraProjectKey: mapping?.JiraProjectKey,
                TaskIssueType: mapping?.TaskIssueType,
                InitialStatus: mapping?.InitialStatus,
                DependencyLinkType: mapping?.DependencyLinkType,
                CreateParentEpic: mapping?.CreateParentEpic ?? false,
                ValidationDetail: mapping?.ValidationDetail,
                LastVerifiedAtUtc: jiraConn.LastVerifiedAtUtc),
            PlannedTickets: plannedTickets,
            DependencyGraph: depGraph,
            RawLogs: logs.ToArray(),
            BaselineClassification: string.IsNullOrWhiteSpace(baselineClassification)
                ? (parsed is null ? "UNKNOWN" : (RequiresExistingSourceBaseline(parsed) ? "EXISTING_PROJECT" : "NEW_PROJECT"))
                : baselineClassification,
            BaselineDetail: baselineDetail ?? baselineCompatibilityError);
    }

    private async Task<SyncRunReportDto> ProcessRetryPendingAsync(
        CancellationToken ct,
        bool autoAuthorize = false,
        string? projectId = null)
    {
        var newlyCompletedIds = new List<Guid>();
        var newlyCompletedRevisions = new List<(IncomingRequirement Req, ParsedApprovedRequirement Parsed)>();
        var deferredAutoReadyIds = new List<Guid>();
        var messages = new List<string>();
        int provisioned = 0, retried = 0, failed = 0, checkedCount = 0;

        await _syncLock.WaitAsync(ct);
        try
        {
            await using var db = await _dbFactory.CreateDbContextAsync(ct);
            var nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            var normPid = string.IsNullOrWhiteSpace(projectId) ? null : projectId.Trim().ToLowerInvariant();

            var query = db.IncomingRequirements.Where(r =>
                (r.ProcessingState == RequirementProcessingState.RetryPending ||
                 r.ProcessingState == RequirementProcessingState.CreatingJiraIssues ||
                 r.ProcessingState == RequirementProcessingState.LinkingDependencies ||
                 (autoAuthorize && r.ProcessingState == RequirementProcessingState.Validated)) &&
                (r.NextRetryAtUtc == null || r.NextRetryAtUtc <= nowMs));

            if (normPid is not null)
                query = query.Where(r => r.ProjectId.ToLower() == normPid);

            var pending = await query.OrderBy(r => r.DiscoveredAtUtc).ToListAsync(ct);
            checkedCount = pending.Count;

            foreach (var req in pending)
            {
                if (req.AttemptCount >= 5)
                {
                    req.ProcessingState = RequirementProcessingState.ManualInterventionRequired;
                    req.UnifiedStatus = "Blocked";
                    req.LastError = $"Exhausted max automatic retries ({req.AttemptCount}). {req.LastError}";
                    await db.SaveChangesAsync(ct);
                    _store?.RecordAuditLog(req.RequirementId, "requirement_retry_exhausted",
                        $"{req.RequirementId} v{req.Version}: {req.LastError}", false);
                    failed++;
                    continue;
                }

                var outcome = ApprovedRequirementValidator.ValidatePayload(req.PayloadJson);
                if (!outcome.IsValid || outcome.Parsed is null || !req.ProvenanceVerified)
                {
                    req.ProcessingState = RequirementProcessingState.Rejected;
                    req.UnifiedStatus = "Failed";
                    req.LastError = !req.ProvenanceVerified ? "Provenance not verified." : string.Join("; ", outcome.Errors);
                    await db.SaveChangesAsync(ct);
                    failed++;
                    continue;
                }

                var sourcePin = await ResolveSourcePinAsync(db, outcome.Parsed, fetchRemoteHead: true, ct);
                if (!sourcePin.Resolved)
                {
                    req.UnifiedStatus = "Awaiting Onboarding";
                    req.LastError = sourcePin.Error;
                    await db.SaveChangesAsync(ct);
                    continue;
                }

                var mapping = await db.RequirementJiraMappings.AsNoTracking()
                    .FirstOrDefaultAsync(m => m.ProjectId == outcome.Parsed.ProjectId && m.IsActive, ct);
                if (mapping is null)
                {
                    req.UnifiedStatus = "Awaiting Onboarding";
                    req.LastError = $"No active Jira mapping for '{outcome.Parsed.ProjectId}'.";
                    await db.SaveChangesAsync(ct);
                    continue;
                }

                var resolvedParsed = outcome.Parsed with { SourceRepository = sourcePin.SourceRepository, SourceCommit = sourcePin.SourceCommit };
                var retryDesign = await ValidateAndImportDesignForRequirementAsync(db, req, ct);
                if (!retryDesign.Ok)
                {
                    req.ProcessingState = RequirementProcessingState.Rejected;
                    req.UnifiedStatus = "Failed";
                    req.LastError = retryDesign.Error;
                    req.UpdatedAtUtc = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                    await db.SaveChangesAsync(ct);
                    failed++;
                    messages.Add($"{req.RequirementId} v{req.Version}: {retryDesign.Error}");
                    continue;
                }
                if (autoAuthorize && string.IsNullOrWhiteSpace(req.ReviewedDryRunFingerprint))
                {
                    var jiraConn = await CheckJiraConnectionCachedAsync(ct);
                    if (!jiraConn.Configured || !jiraConn.Connected)
                    {
                        req.AttemptCount++;
                        var delaySec = (int)Math.Min(3600, Math.Pow(2, req.AttemptCount) * 30);
                        req.NextRetryAtUtc = DateTimeOffset.UtcNow.AddSeconds(delaySec).ToUnixTimeMilliseconds();
                        req.ProcessingState = jiraConn.Configured ? RequirementProcessingState.RetryPending : RequirementProcessingState.Blocked;
                        req.UnifiedStatus = "Blocked";
                        req.LastError = jiraConn.Detail;
                        await db.SaveChangesAsync(ct);
                        failed++;
                        continue;
                    }
                    var planned = JiraProvisionerService.BuildPlannedTickets(req, resolvedParsed, mapping, retryDesign.Manifest);
                    req.ReviewedDryRunFingerprint = ComputeReviewFingerprint(resolvedParsed, sourcePin.SourceRepository, sourcePin.SourceBranch, sourcePin.SourceCommit, mapping, planned);
                    req.ReviewedMappingDigest = ComputeMappingDigest(mapping);
                    req.ReviewedPlanDigest = ComputePlanDigest(planned);
                    req.ReviewedAtUtc = nowMs;
                }

                retried++;
                req.AttemptCount++;
                var backoffSec = (int)Math.Min(3600, Math.Pow(2, req.AttemptCount) * 30);
                req.NextRetryAtUtc = DateTimeOffset.UtcNow.AddSeconds(backoffSec).ToUnixTimeMilliseconds();
                req.UnifiedStatus = "Syncing";
                await db.SaveChangesAsync(ct);

                var result = await _provisioner.ProvisionAsync(req, resolvedParsed, ct);
                await db.Entry(req).ReloadAsync(ct);
                req.UnifiedStatus = result.Success
                    ? "Synced"
                    : (result.FinalState is RequirementProcessingState.ManualInterventionRequired or RequirementProcessingState.Blocked or RequirementProcessingState.RetryPending
                        ? "Blocked"
                        : "Failed");
                if (result.Success)
                {
                    req.NextRetryAtUtc = null;
                    provisioned++;
                    if (result.FinalState == RequirementProcessingState.Completed)
                    {
                        newlyCompletedIds.Add(req.Id);
                        if (resolvedParsed.Version > 1)
                            newlyCompletedRevisions.Add((req, resolvedParsed));
                    }
                    _store?.RecordAuditLog(req.RequirementId, "requirement_retry_succeeded",
                        $"{req.RequirementId} v{req.Version}: {result.Message}", true);
                }
                else
                {
                    failed++;
                    _store?.RecordAuditLog(req.RequirementId, "requirement_retry_failed",
                        $"{req.RequirementId} v{req.Version}: {result.Message}", false);
                }
                req.UpdatedAtUtc = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                await db.SaveChangesAsync(ct);
                messages.Add($"{req.RequirementId} v{req.Version}: {result.Message}");
            }

            // Recover any newly completed requirements whose automatic Ready for AI failed transiently
            if (_store?.GetAutoMarkReadyForAi() == true)
            {
                var recentFailedAutoReady = await db.RequirementSyncEvents.AsNoTracking()
                    .Where(e => e.EventType == "READY_FOR_AI_APPLIED")
                    .OrderByDescending(e => e.CreatedAtUtc)
                    .Take(200)
                    .ToListAsync(ct);

                var latestByReq = recentFailedAutoReady
                    .GroupBy(e => (e.RequirementId, e.RequirementVersion))
                    .Where(g => g.First().State is "Failed" or "Partial")
                    .Select(g => g.Key)
                    .ToList();

                foreach (var (rid, ver) in latestByReq)
                {
                    var reqRow = await db.IncomingRequirements.AsNoTracking()
                        .FirstOrDefaultAsync(r => r.RequirementId == rid && r.Version == ver &&
                                                  r.ProcessingState == RequirementProcessingState.Completed &&
                                                  r.SupersededByVersion == null &&
                                                  (normPid == null || r.ProjectId.ToLower() == normPid), ct);
                    if (reqRow is not null && !newlyCompletedIds.Contains(reqRow.Id))
                        deferredAutoReadyIds.Add(reqRow.Id);
                }
            }

            if (retried > 0)
                await _realtime.BroadcastAsync("requirements.changed", new { retried }, ct);
        }
        finally
        {
            _syncLock.Release();
        }

        foreach (var (revReq, revParsed) in newlyCompletedRevisions)
        {
            await ReconcileRevisedRequirementExecutionStateAsync(revReq, revParsed, ct);
        }

        foreach (var id in newlyCompletedIds.Concat(deferredAutoReadyIds))
        {
            await AutoApplyReadyForAiForRequirementAsync(id, ct);
        }

        return new SyncRunReportDto(failed == 0, false, false, checkedCount, 0, checkedCount, provisioned,
            retried, failed, messages.ToArray(), DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
    }

    public async Task<SyncRunReportDto> FlushConsentedAtlasSyncAsync(
        SyncRunReportDto report,
        string? scopedProjectId,
        CancellationToken ct = default)
    {
        if (report.ValidateOnly || (_onboarding is null && _jiraSyncBack is null))
            return report;

        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var normalizedScope = string.IsNullOrWhiteSpace(scopedProjectId) ? null : scopedProjectId.Trim().ToLowerInvariant();
        var pendingOutboxes = await db.ProjectMetadataOutbox.AsNoTracking()
            .Where(o => o.State != "Published" && (normalizedScope == null || o.ProjectId == normalizedScope))
            .ToListAsync(ct);

        var consentedPids = await db.ProjectOnboardingCheckpoints.AsNoTracking()
            .Where(c => c.AllowPublicStatusDisclosure)
            .Select(c => c.ProjectId.ToLower())
            .ToListAsync(ct);
        var syncedPids = await db.IncomingRequirements.AsNoTracking()
            .Where(r => r.ProcessingState == RequirementProcessingState.Completed || r.UnifiedStatus == "Synced")
            .Select(r => r.ProjectId.ToLower())
            .Distinct()
            .ToListAsync(ct);

        var msgs = new List<string>(report.Messages);
        if (_onboarding is not null)
        {
            foreach (var ob in pendingOutboxes)
            {
                var pid = ob.ProjectId.ToLowerInvariant();
                if (!consentedPids.Contains(pid)) continue;
                if (normalizedScope is null && !syncedPids.Contains(pid)) continue;

                try
                {
                    var metaRes = await _onboarding.SyncMetadataOutboxAsync(pid, ct);
                    msgs.Add(metaRes.Success
                        ? $"Metadata sync ({pid}): {metaRes.State} rev {metaRes.Revision} ({metaRes.PullRequestUrl ?? metaRes.Detail})."
                        : $"Metadata sync ({pid}) warning ({metaRes.State}): {metaRes.Detail}");
                }
                catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
                {
                    msgs.Add($"Metadata sync ({pid}) warning: {ex.Message}");
                }
            }
        }

        if (_jiraSyncBack is not null)
        {
            try
            {
                var syncBackResults = await _jiraSyncBack.SyncConsentedRequirementsAsync(normalizedScope, ct);
                foreach (var sr in syncBackResults.Where(x => !x.SkippedNoOp || !x.Success))
                {
                    msgs.Add(sr.Success
                        ? $"Jira sync-back ({sr.ProjectId}/{sr.RequirementId}): {sr.State} · {sr.ProvisioningState} rev {sr.Revision} ({sr.PullRequestUrl ?? sr.Detail})."
                        : $"Jira sync-back ({sr.ProjectId}/{sr.RequirementId}) warning ({sr.State}): {sr.Detail}");
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                msgs.Add($"Jira sync-back warning: {ex.Message}");
            }
        }

        return report with { Messages = msgs.ToArray() };
    }

    private static async Task RecordRejectedUnknownAsync(
        FactoryCentralDbContext db,
        string path,
        string blobUrl,
        string rawJson,
        GitHubCommitProvenance provenance,
        bool trusted,
        string provenanceDetail,
        string errText,
        CancellationToken ct)
    {
        var fallbackReqId = $"INVALID-{CanonicalJsonHasher.ComputeCorrelationKey("invalid", path, 0, provenance.Sha)}";
        var existing = await db.IncomingRequirements.FirstOrDefaultAsync(r => r.RequirementId == fallbackReqId && r.Version == 0, ct);
        if (existing is null)
        {
            var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            db.IncomingRequirements.Add(new IncomingRequirement
            {
                RequirementId = fallbackReqId,
                Version = 0,
                ProjectId = "unknown",
                Title = Path.GetFileName(path),
                PayloadJson = rawJson,
                GitHubPath = path,
                GitHubCommitSha = provenance.Sha,
                MergeCommitSha = provenance.MergeCommitSha ?? provenance.Sha,
                BlobSha = provenance.FileBlobSha,
                GitHubBlobUrl = blobUrl,
                PublisherIdentity = provenance.AuthorLogin,
                ProvenanceVerified = trusted,
                ProvenanceDetail = provenanceDetail,
                ValidationStatus = RequirementValidationStatus.Invalid,
                ValidationErrorsJson = JsonSerializer.Serialize(new[] { errText }, FactoryJson.Options),
                ProcessingState = RequirementProcessingState.Rejected,
                UnifiedStatus = "Failed",
                LastError = errText,
                DiscoveredAtUtc = now,
                UpdatedAtUtc = now
            });
            db.RequirementSyncEvents.Add(new RequirementSyncEvent
            {
                RequirementId = fallbackReqId,
                RequirementVersion = 0,
                EventType = "requirement_rejected",
                State = "Failed",
                Message = $"{path}: {errText}"
            });
            await db.SaveChangesAsync(ct);
        }
    }

    private static async Task UpsertRejectedEntityAsync(
        FactoryCentralDbContext db,
        ParsedApprovedRequirement parsed,
        string rawJson,
        string gitHubPath,
        string blobUrl,
        GitHubCommitProvenance provenance,
        bool trusted,
        string provenanceDetail,
        string[] errors,
        CancellationToken ct,
        RequirementProcessingState state = RequirementProcessingState.Rejected)
    {
        var existing = await db.IncomingRequirements.FirstOrDefaultAsync(
            r => r.RequirementId == parsed.RequirementId && r.Version == parsed.Version, ct);
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var errJoined = string.Join("; ", errors);

        if (existing is null)
        {
            db.IncomingRequirements.Add(new IncomingRequirement
            {
                RequirementId = parsed.RequirementId,
                Version = parsed.Version,
                ProjectId = parsed.ProjectId,
                SchemaVersion = parsed.SchemaVersion,
                SourceRepository = parsed.SourceRepository,
                SourceCommit = parsed.SourceCommit,
                KnowledgeCommit = parsed.KnowledgeCommit,
                KnowledgeRevision = parsed.KnowledgeRevision,
                PublicationPrNumber = provenance.PullRequestNumber,
                MergeCommitSha = provenance.MergeCommitSha ?? provenance.Sha,
                BlobSha = provenance.FileBlobSha,
                Title = parsed.Title,
                PayloadJson = rawJson,
                PayloadHash = parsed.PayloadHash,
                ApprovalJson = JsonSerializer.Serialize(parsed.Approval, FactoryJson.Options),
                GitHubPath = gitHubPath,
                GitHubCommitSha = provenance.Sha,
                GitHubBlobUrl = blobUrl,
                PublisherIdentity = provenance.MergedByLogin ?? provenance.AuthorLogin,
                ProvenanceVerified = trusted,
                ProvenanceDetail = provenanceDetail,
                ValidationStatus = state == RequirementProcessingState.Rejected
                    ? RequirementValidationStatus.Rejected
                    : RequirementValidationStatus.Invalid,
                ValidationErrorsJson = JsonSerializer.Serialize(errors, FactoryJson.Options),
                ProcessingState = state,
                UnifiedStatus = state == RequirementProcessingState.Rejected ? "Failed" : "Blocked",
                SupersedesVersion = parsed.Supersedes,
                TaskCount = parsed.Tasks.Length,
                LastError = errJoined,
                DiscoveredAtUtc = now,
                UpdatedAtUtc = now
            });
        }
        else if (existing.ProcessingState != RequirementProcessingState.Completed)
        {
            existing.ValidationStatus = state == RequirementProcessingState.Rejected
                ? RequirementValidationStatus.Rejected
                : RequirementValidationStatus.Invalid;
            existing.ValidationErrorsJson = JsonSerializer.Serialize(errors, FactoryJson.Options);
            existing.ProcessingState = state;
            existing.UnifiedStatus = state == RequirementProcessingState.Rejected ? "Failed" : "Blocked";
            existing.ProvenanceVerified = trusted;
            existing.ProvenanceDetail = provenanceDetail;
            existing.LastError = errJoined;
            existing.UpdatedAtUtc = now;
        }

        db.RequirementSyncEvents.Add(new RequirementSyncEvent
        {
            RequirementId = parsed.RequirementId,
            RequirementVersion = parsed.Version,
            EventType = state == RequirementProcessingState.Rejected ? "requirement_rejected" : "requirement_blocked",
            State = state.ToString(),
            Message = errJoined
        });
        await db.SaveChangesAsync(ct);
    }

    private async Task<string?> ResolveTokenAsync(FactoryCentralDbContext db, Guid? credentialId, CancellationToken ct)
    {
        if (!credentialId.HasValue) return null;
        var cred = await db.GitHubCredentials.AsNoTracking().FirstOrDefaultAsync(c => c.Id == credentialId.Value, ct);
        if (cred is null || string.IsNullOrWhiteSpace(cred.ProtectedToken)) return null;
        try
        {
            return _vaults.GitHubCredentials.UnprotectString(cred.Id, cred.ProtectedToken);
        }
        catch
        {
            return null;
        }
    }

    private static async Task<RequirementSourceConfig> EnsureSourceConfigAsync(FactoryCentralDbContext db, CancellationToken ct)
    {
        var cfg = await db.RequirementSources.FirstOrDefaultAsync(ct);
        if (cfg is null)
        {
            cfg = new RequirementSourceConfig();
            db.RequirementSources.Add(cfg);
            await db.SaveChangesAsync(ct);
        }
        else if (!cfg.ExpectedRepositoryId.HasValue &&
                 string.Equals(cfg.RepoOwner, "huynhngocsonuit2000github", StringComparison.OrdinalIgnoreCase) &&
                 string.Equals(cfg.RepoName, "application-factory-knowledge", StringComparison.OrdinalIgnoreCase))
        {
            cfg.ExpectedRepositoryId = 1488766833;
            await db.SaveChangesAsync(ct);
        }
        return cfg;
    }

    private async Task ReconcileRevisedRequirementExecutionStateAsync(
        IncomingRequirement req,
        ParsedApprovedRequirement parsed,
        CancellationToken ct)
    {
        if (parsed.Version <= 1 || _store is null)
            return;

        using var reconLease = _store.BeginProjectReconciliation(req.ProjectId);
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var reqPid = req.ProjectId.Trim().ToLowerInvariant();
        var mapping = await db.RequirementJiraMappings.AsNoTracking()
            .FirstOrDefaultAsync(m => m.ProjectId.ToLower() == reqPid && m.IsActive, ct);
        if (mapping is null)
            return;

        var project = await db.Projects.AsNoTracking()
            .FirstOrDefaultAsync(p => (p.KnowledgeProjectId != null && p.KnowledgeProjectId.ToLower() == reqPid) || p.Name.ToLower() == reqPid, ct);

        var tickets = await db.RequirementJiraTickets.AsNoTracking()
            .Where(t => t.RequirementId == req.RequirementId && t.RequirementVersion == req.Version && t.TaskId != "__EPIC__")
            .OrderBy(t => t.TaskId)
            .ToListAsync(ct);
        if (tickets.Count == 0)
            return;

        var opts = _jira.ResolveOptions();
        if (!JiraRestClient.IsConfigured(opts))
            return;

        var jiraSite = Uri.TryCreate(opts.BaseUrl, UriKind.Absolute, out var baseUri)
            ? baseUri.GetLeftPart(UriPartial.Authority)
            : "https://jira.local";

        var expectedTodoStatus = string.IsNullOrWhiteSpace(mapping.InitialStatus) ? "To Do" : mapping.InitialStatus.Trim();
        var readyLabel = string.IsNullOrWhiteSpace(mapping.ReadyForAiLabel) ? "ready-for-ai" : mapping.ReadyForAiLabel.Trim();
        var depLinkType = string.IsNullOrWhiteSpace(mapping.DependencyLinkType) ? "Blocks" : mapping.DependencyLinkType.Trim();
        var autoReady = _store.GetAutoMarkReadyForAi();
        var shouldAutoResume = autoReady && project is not null && project.IsExecutionEnabled;
        var preferredProvider = !string.IsNullOrWhiteSpace(project?.PreferredProvider) ? project.PreferredProvider.Trim().ToLowerInvariant() : "agy";
        var approveWithoutChecks = project is null || string.IsNullOrWhiteSpace(project.BuildCommand) || string.IsNullOrWhiteSpace(project.TestCommand);
        var timeoutSeconds = _store.GetDefaultTaskTimeoutSeconds();
        var commentMarker = $"[rev:{req.RequirementId}:v{req.Version}]";

        var existingReconcileKeys = (await db.RequirementSyncEvents.AsNoTracking()
            .Where(e => e.RequirementId == req.RequirementId &&
                        e.RequirementVersion == req.Version &&
                        e.EventType == "revision_execution_reconciled" &&
                        e.State == "Succeeded")
            .Select(e => e.ReceiptJson)
            .ToListAsync(ct))
            .Where(k => !string.IsNullOrWhiteSpace(k))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var reconciledCount = 0;
        var requeuedKeys = new List<string>();
        var invalidatedKeys = new List<string>();

        foreach (var ticket in tickets)
        {
            ct.ThrowIfCancellationRequested();
            var revJobIdentity = $"rev:{req.RequirementId}:v{req.Version}:{ticket.TaskId}";
            var hasDelivery = await db.TaskDeliveries.AsNoTracking()
                .AnyAsync(d => d.IssueKey == ticket.JiraIssueKey && d.ClosedWithoutMergeAt == null, ct);
            var hasRevExec = await db.TaskExecutions.AsNoTracking()
                .AnyAsync(e => e.JobIdentity == revJobIdentity, ct);

            if (existingReconcileKeys.Contains(ticket.JiraIssueKey) &&
                (hasDelivery || !shouldAutoResume || hasRevExec))
            {
                continue;
            }

            var (exists, detail, detailErr) = await _jira.GetIssueDetailsAsync(ticket.JiraIssueKey, opts, ct);
            if (!exists || detail is null)
            {
                db.RequirementSyncEvents.Add(new RequirementSyncEvent
                {
                    RequirementId = req.RequirementId,
                    RequirementVersion = req.Version,
                    EventType = "revision_execution_reconcile_warning",
                    State = "Failed",
                    Message = $"Could not load live Jira issue {ticket.JiraIssueKey} during v{req.Version} reconciliation: {detailErr ?? "not found"}",
                    ReceiptJson = ticket.JiraIssueKey
                });
                await db.SaveChangesAsync(ct);
                continue;
            }

            if (!hasDelivery)
            {
                if (!string.Equals(detail.Status, expectedTodoStatus, StringComparison.OrdinalIgnoreCase))
                {
                    var (transOk, transitions, _) = await _jira.GetIssueTransitionsAsync(ticket.JiraIssueKey, opts, ct);
                    if (transOk)
                    {
                        var transitionId = JiraTaskPollingService.PickLifecycleTransitionId(detail.Status, expectedTodoStatus, transitions);
                        if (transitionId is not null)
                        {
                            var (doOk, _) = await _jira.TransitionIssueAsync(ticket.JiraIssueKey, transitionId, opts, ct);
                            if (doOk)
                            {
                                var (refOk, refDetail, _) = await _jira.GetIssueDetailsAsync(ticket.JiraIssueKey, opts, ct);
                                if (refOk && refDetail is not null)
                                    detail = refDetail;
                            }
                        }
                    }
                }

                var cleanedLabels = detail.Labels
                    .Where(l => !string.IsNullOrWhiteSpace(l) &&
                                !JiraTaskPollingService.AiLifecycleLabels.Contains(l) &&
                                !string.Equals(l, readyLabel, StringComparison.OrdinalIgnoreCase))
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToList();

                if (shouldAutoResume)
                    cleanedLabels.Add(readyLabel);

                var targetLabels = cleanedLabels.ToArray();
                if (!detail.Labels.SequenceEqual(targetLabels, StringComparer.OrdinalIgnoreCase))
                {
                    var (lblOk, _) = await _jira.SetIssueLabelsAsync(ticket.JiraIssueKey, targetLabels, opts, ct);
                    if (lblOk)
                        detail = detail with { Labels = targetLabels };
                }

                var (snapOk, snap, _) = await _jira.GetIssueLifecycleSnapshotAsync(ticket.JiraIssueKey, opts, ct);
                if (!snapOk || snap is null || !snap.CommentTexts.Any(c => c.Contains(commentMarker, StringComparison.OrdinalIgnoreCase)))
                {
                    var cmtText = shouldAutoResume
                        ? $"Reconciled requirement {req.RequirementId} v{req.Version} (supersedes v{req.Version - 1}). Ticket specification, cached payload and execution queue refreshed for automated resume. {commentMarker}"
                        : $"Reconciled requirement {req.RequirementId} v{req.Version} (supersedes v{req.Version - 1}). Ticket specification updated and reset to manual review gate ('{expectedTodoStatus}'). {commentMarker}";
                    await _jira.AddIssueCommentAsync(ticket.JiraIssueKey, cmtText, opts, ct);
                }
            }

            var issueDto = JiraTaskPollingService.BuildIssueDto(detail, depLinkType);
            var ccRes = _store.ReconcileRevisedTicket(
                issueDto,
                jiraSite,
                project?.Id,
                project?.Name,
                preferredProvider,
                timeoutSeconds,
                approveWithoutChecks,
                expectedTodoStatus,
                revJobIdentity,
                req.Version,
                shouldAutoResume);

            reconciledCount++;
            if (ccRes.PayloadInvalidated) invalidatedKeys.Add(ccRes.IssueKey);
            if (ccRes.ExecutionRequeued || (shouldAutoResume && ccRes.NewExecutionId is not null))
                requeuedKeys.Add(ccRes.IssueKey);

            db.RequirementSyncEvents.Add(new RequirementSyncEvent
            {
                RequirementId = req.RequirementId,
                RequirementVersion = req.Version,
                EventType = "revision_execution_reconciled",
                State = "Succeeded",
                Message = hasDelivery
                    ? $"Refreshed Jira/cache payload for delivered ticket {ticket.JiraIssueKey} (preserved delivery/history)."
                    : shouldAutoResume
                        ? $"Reconciled {ticket.JiraIssueKey} for v{req.Version} (invalidated={ccRes.PayloadInvalidated}, requeued={ccRes.ExecutionRequeued}, cancelledStale={ccRes.CancelledExecutions})."
                        : $"Reconciled {ticket.JiraIssueKey} for v{req.Version} and reset to manual review gate (cancelledStale={ccRes.CancelledExecutions}).",
                ReceiptJson = ticket.JiraIssueKey
            });
            await db.SaveChangesAsync(ct);
        }

        _store.RefreshQueuedDependencies();

        if (reconciledCount > 0)
        {
            _store.RecordAuditLog(
                req.RequirementId,
                "requirement_revision_reconciled",
                $"{req.RequirementId} v{req.Version}: reconciled {reconciledCount} ticket(s) (invalidated={invalidatedKeys.Count}, autoResume={shouldAutoResume}, queued={string.Join(", ", requeuedKeys)}).",
                true);

            if (shouldAutoResume && requeuedKeys.Count > 0)
            {
                var alreadyRecordedReady = await db.RequirementSyncEvents.AsNoTracking()
                    .AnyAsync(e => e.RequirementId == req.RequirementId &&
                                   e.RequirementVersion == req.Version &&
                                   e.EventType == "READY_FOR_AI_APPLIED" &&
                                   e.State == "Applied", ct);
                if (!alreadyRecordedReady)
                {
                    db.RequirementSyncEvents.Add(new RequirementSyncEvent
                    {
                        RequirementId = req.RequirementId,
                        RequirementVersion = req.Version,
                        EventType = "READY_FOR_AI_APPLIED",
                        State = "Applied",
                        Message = $"Auto Ready for AI (revision v{req.Version} reconciliation): resumed {requeuedKeys.Count} Jira ticket(s): {string.Join(", ", requeuedKeys)}.",
                        ReceiptJson = JsonSerializer.Serialize(new { isAutomatic = true, readyLabel, applied = requeuedKeys })
                    });
                    await db.SaveChangesAsync(ct);
                }
            }

            await _realtime.BroadcastAsync("requirements.changed", new { revisionReconciled = true, req.RequirementId, req.Version }, ct);
            await _realtime.BroadcastAsync("executions.updated", new { revisionReconciled = true, req.RequirementId, req.Version }, ct);
        }

        if (shouldAutoResume)
        {
            if (_jiraPoller is not null)
            {
                try { await _jiraPoller.SyncPendingLifecyclesAsync(ct); }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    _logger.LogWarning(ex, "Lifecycle sync after revision v{Version} reconciliation deferred.", req.Version);
                }
            }
            _orchestrator?.WakeUp();
        }
    }

    public async Task<BaselineEvaluationResult> ClassifyRepositoryBaselineAsync(
        FactoryCentralDbContext db,
        ParsedApprovedRequirement parsed,
        string sourceRepo,
        string sourceCommit,
        CancellationToken ct)
    {
        var isGreenfieldIntent = string.Equals(parsed.SchemaVersion, "greenfield-1.0", StringComparison.OrdinalIgnoreCase) ||
                                 !RequiresExistingSourceBaseline(parsed);

        var parts = sourceRepo.Split('/', 2, StringSplitOptions.TrimEntries);
        if (parts.Length != 2)
        {
            return new BaselineEvaluationResult(
                "UNKNOWN",
                true,
                $"UNKNOWN: repository '{sourceRepo}' is not a GitHub owner/repo slug.");
        }

        var pid = parsed.ProjectId.Trim().ToLowerInvariant();
        var localProj = await db.Projects.AsNoTracking()
            .FirstOrDefaultAsync(p => (p.KnowledgeProjectId != null && p.KnowledgeProjectId.ToLower() == pid) || p.Name.ToLower() == pid, ct);
        var checkpoint = await db.ProjectOnboardingCheckpoints.AsNoTracking()
            .FirstOrDefaultAsync(c => c.ProjectId.ToLower() == pid, ct);
        var token = await ResolveTokenAsync(db, localProj?.CredentialId ?? checkpoint?.GitHubCredentialId, ct);

        var (treeOk, entries, treeError, _) = await _github.GetTreeRecursiveAsync(parts[0], parts[1], sourceCommit, token, ct);
        if (!treeOk || !entries.Any())
        {
            // Insufficient or inaccessible source evidence -> classify UNKNOWN.
            // Preserve compatibility unless an explicit HTTP error occurred while existing source is required.
            return new BaselineEvaluationResult(
                "UNKNOWN",
                treeOk || isGreenfieldIntent,
                $"UNKNOWN: insufficient or inaccessible source tree evidence for '{sourceRepo}' @ {sourceCommit[..Math.Min(8, sourceCommit.Length)]}" +
                (string.IsNullOrWhiteSpace(treeError) ? "." : $" ({treeError})."));
        }

        var hasCodeBaseline = entries.Any(e => e.Type == "blob" && !IsDocumentationOrMetaBlob(e.Path));
        if (hasCodeBaseline)
        {
            return new BaselineEvaluationResult(
                "EXISTING_PROJECT",
                true,
                $"EXISTING_PROJECT: verified implemented application codebase in '{sourceRepo}' @ {sourceCommit[..Math.Min(8, sourceCommit.Length)]}.");
        }

        if (isGreenfieldIntent)
        {
            return new BaselineEvaluationResult(
                "NEW_PROJECT",
                true,
                $"NEW_PROJECT: empty/README-only repository '{sourceRepo}' matches greenfield/new-project intent; foundation tasks may initialize application from scratch.");
        }

        return new BaselineEvaluationResult(
            "NEW_PROJECT",
            false,
            $"Baseline mismatch (NEW_PROJECT): target repository '{sourceRepo}' @ {sourceCommit[..Math.Min(8, sourceCommit.Length)]} is empty/README-only, but {parsed.RequirementId} v{parsed.Version} assumes an existing codebase. Publish an approved greenfield requirement revision or push the baseline source first.");
    }

    private async Task<(bool Compatible, string? Error)> CheckBaselineCompatibilityAsync(
        FactoryCentralDbContext db,
        ParsedApprovedRequirement parsed,
        string sourceRepo,
        string sourceCommit,
        CancellationToken ct)
    {
        var eval = await ClassifyRepositoryBaselineAsync(db, parsed, sourceRepo, sourceCommit, ct);
        return (eval.Compatible, eval.Compatible ? null : eval.Detail);
    }

    public static bool RequiresExistingSourceBaseline(ParsedApprovedRequirement parsed)
    {
        var allTexts = Enumerable.Empty<string>()
            .Append(parsed.Objective)
            .Concat(parsed.Scope)
            .Concat(parsed.TechnicalRequirements)
            .Concat(parsed.Tasks.SelectMany(t =>
                new[] { t.Title, t.Description, t.Deliverable }
                    .Concat(t.Scope)
                    .Concat(t.TechnicalRequirements)))
            .Where(s => !string.IsNullOrWhiteSpace(s))
            .ToArray();

        var combined = string.Join("\n", allTexts);
        if (combined.Contains("empty/readme-only", StringComparison.OrdinalIgnoreCase) ||
            combined.Contains("empty repository", StringComparison.OrdinalIgnoreCase) ||
            combined.Contains("new project", StringComparison.OrdinalIgnoreCase) ||
            combined.Contains("greenfield", StringComparison.OrdinalIgnoreCase) ||
            combined.Contains("from scratch", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        string[] existingBaselineMarkers =
        [
            "reusing the existing",
            "reuse the existing",
            "reuse existing",
            "split the existing",
            "existing api",
            "existing application",
            "existing codebase",
            "existing source",
            "preserve existing api",
            "retain .net"
        ];
        return existingBaselineMarkers.Any(m => combined.Contains(m, StringComparison.OrdinalIgnoreCase));
    }

    private static bool IsDocumentationOrMetaBlob(string path)
    {
        var normalized = path.Replace('\\', '/').TrimStart('/');
        var fileName = Path.GetFileName(normalized);
        if (normalized.StartsWith("docs/", StringComparison.OrdinalIgnoreCase) ||
            normalized.StartsWith(".github/", StringComparison.OrdinalIgnoreCase))
            return true;

        return fileName.EndsWith(".md", StringComparison.OrdinalIgnoreCase) ||
               fileName.Equals(".gitignore", StringComparison.OrdinalIgnoreCase) ||
               fileName.Equals(".gitattributes", StringComparison.OrdinalIgnoreCase) ||
               fileName.Equals(".editorconfig", StringComparison.OrdinalIgnoreCase) ||
               fileName.StartsWith("LICENSE", StringComparison.OrdinalIgnoreCase);
    }

    [GeneratedRegex(@"/v[0-9]{4}\.json\z", RegexOptions.IgnoreCase)]
    private static partial Regex ApprovedVersionFileRegex();
}
