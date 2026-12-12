using System.Text.Json;
using System.Text.RegularExpressions;
using FactoryCentral.Application.Contracts;
using FactoryCentral.Domain.Requirements;
using FactoryCentral.Infrastructure.GitHub;
using FactoryCentral.Infrastructure.Jira;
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
    string[] RawLogs);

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
    long? JiraLastVerifiedAtUtc = null);

public sealed record IncomingRequirementDetailDto(
    IncomingRequirement Requirement,
    RequirementJiraTicket[] JiraTickets,
    RequirementSyncEvent[] Events);

public sealed partial class RequirementSyncService : BackgroundService
{
    private readonly IDbContextFactory<FactoryCentralDbContext> _dbFactory;
    private readonly GitHubClientService _github;
    private readonly JiraRestClient _jira;
    private readonly JiraProvisionerService _provisioner;
    private readonly FactoryVaultRegistry _vaults;
    private readonly IRealtimeNotifier _realtime;
    private readonly ILogger<RequirementSyncService> _logger;
    private readonly SemaphoreSlim _syncLock = new(1, 1);
    private readonly object _jiraCheckLock = new();
    private (bool Connected, string Detail, long VerifiedAtUtc)? _lastJiraCheck;

    public RequirementSyncService(
        IDbContextFactory<FactoryCentralDbContext> dbFactory,
        GitHubClientService github,
        JiraRestClient jira,
        JiraProvisionerService provisioner,
        FactoryVaultRegistry vaults,
        IRealtimeNotifier realtime,
        ILogger<RequirementSyncService> logger)
    {
        _dbFactory = dbFactory;
        _github = github;
        _jira = jira;
        _provisioner = provisioner;
        _vaults = vaults;
        _realtime = realtime;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await Task.Delay(TimeSpan.FromSeconds(5), stoppingToken);
        while (!stoppingToken.IsCancellationRequested)
        {
            var intervalSeconds = 120;
            try
            {
                await using var db = await _dbFactory.CreateDbContextAsync(stoppingToken);
                var cfg = await EnsureSourceConfigAsync(db, stoppingToken);
                intervalSeconds = Math.Clamp(cfg.PollingIntervalSeconds, 30, 3600);
                if (cfg.IsEnabled)
                {
                    await SyncNowAsync(validateOnly: false, stoppingToken);
                    await ProcessRetryPendingAsync(stoppingToken);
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
                await Task.Delay(TimeSpan.FromSeconds(intervalSeconds), stoppingToken);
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
        var ticketCount = await db.RequirementJiraTickets.LongCountAsync(ct);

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
            jiraLastVerifiedAtUtc);
    }

    public async Task<IReadOnlyList<IncomingRequirement>> ListIncomingRequirementsAsync(CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        return await db.IncomingRequirements.AsNoTracking()
            .OrderByDescending(r => r.DiscoveredAtUtc)
            .ThenByDescending(r => r.Version)
            .Take(200)
            .ToListAsync(ct);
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
            .Where(e => e.RequirementId == req.RequirementId && e.RequirementVersion == req.Version)
            .OrderByDescending(e => e.CreatedAtUtc)
            .Take(100)
            .ToArrayAsync(ct);

        return new IncomingRequirementDetailDto(req, tickets, events);
    }

    public async Task<IReadOnlyList<RequirementSyncEvent>> ListSyncEventsAsync(int limit = 100, CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        return await db.RequirementSyncEvents.AsNoTracking()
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

    public async Task<SyncRunReportDto> SyncNowAsync(bool validateOnly, CancellationToken ct = default)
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
            if (validateOnly)
            {
                var jiraOpts = _jira.ResolveOptions();
                if (!JiraRestClient.IsConfigured(jiraOpts))
                {
                    lock (_jiraCheckLock) _lastJiraCheck = null;
                    dryRunJiraConn = (false, false, "Jira REST credentials/base URL not configured.", null);
                }
                else
                {
                    var testRes = await _jira.TestConnectionAsync(jiraOpts, ct);
                    var verifiedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                    var jiraDetail = testRes.Connected
                        ? $"Connected as {testRes.DisplayName ?? "verified user"}"
                        : (testRes.Error ?? "Jira connection failed.");
                    lock (_jiraCheckLock) _lastJiraCheck = (testRes.Connected, jiraDetail, verifiedAt);
                    dryRunJiraConn = (true, testRes.Connected, jiraDetail, verifiedAt);
                }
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

            var prefix = cfg.ApprovedPathPrefix.Trim('/') + "/";
            var candidateFiles = entries
                .Where(e => e.Type == "blob" &&
                            e.Path.StartsWith(prefix, StringComparison.Ordinal) &&
                            ApprovedVersionFileRegex().IsMatch(e.Path))
                .OrderBy(e => e.Path, StringComparer.Ordinal)
                .ToList();

            int discovered = 0, validated = 0, provisioned = 0, rejected = 0, blocked = 0, plannedTicketsCount = 0;
            int createdTotal = 0, alreadyProvisionedTotal = 0, reconciledTotal = 0, skippedTotal = 0, failedTotal = 0;

            foreach (var entry in candidateFiles)
            {
                ct.ThrowIfCancellationRequested();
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
                        pinnedSnapshotJson = snapContent;
                    }
                }

                if (validateOnly)
                {
                    var preview = await BuildDryRunPreviewAsync(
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
                    cfg, entry.Path, rawText, provenance, validateOnly, ct, rawBytes, pinnedSnapshotJson);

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

            return new SyncRunReportDto(true, validateOnly, false, candidateFiles.Count, discovered, validated,
                provisioned, 0, rejected + blocked, messages.ToArray(), DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                rejected, blocked, plannedTicketsCount, previews?.ToArray(),
                createdTotal, alreadyProvisionedTotal, reconciledTotal, skippedTotal, failedTotal);
        }
        finally
        {
            _syncLock.Release();
        }
    }

    public async Task<SyncRunReportDto> RetryEligibleAsync(CancellationToken ct = default)
    {
        await _syncLock.WaitAsync(ct);
        try
        {
            var messages = new List<string>();
            await using var db = await _dbFactory.CreateDbContextAsync(ct);
            var eligible = await db.IncomingRequirements
                .Where(r => r.ProcessingState == RequirementProcessingState.RetryPending ||
                            r.ProcessingState == RequirementProcessingState.Blocked ||
                            r.ProcessingState == RequirementProcessingState.Validated)
                .OrderBy(r => r.DiscoveredAtUtc)
                .ToListAsync(ct);

            int provisioned = 0, retried = 0, failed = 0;
            foreach (var req in eligible)
            {
                var outcome = ApprovedRequirementValidator.ValidatePayload(req.PayloadJson);
                if (!outcome.IsValid || outcome.Parsed is null)
                {
                    req.ProcessingState = RequirementProcessingState.Rejected;
                    req.ValidationStatus = RequirementValidationStatus.Invalid;
                    req.ValidationErrorsJson = JsonSerializer.Serialize(outcome.Errors, FactoryJson.Options);
                    await db.SaveChangesAsync(ct);
                    failed++;
                    continue;
                }

                if (!req.ProvenanceVerified)
                {
                    req.ProcessingState = RequirementProcessingState.Rejected;
                    req.LastError = "Provenance not verified.";
                    await db.SaveChangesAsync(ct);
                    failed++;
                    continue;
                }

                retried++;
                req.AttemptCount++;
                await db.SaveChangesAsync(ct);
                var result = await _provisioner.ProvisionAsync(req, outcome.Parsed, ct);
                if (result.Success) provisioned++;
                else failed++;
                messages.Add($"{req.RequirementId} v{req.Version}: {result.Message}");
            }

            await _realtime.BroadcastAsync("requirements.changed", new { retried }, ct);
            return new SyncRunReportDto(true, false, false, eligible.Count, 0, eligible.Count, provisioned,
                retried, failed, messages.ToArray(), DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        }
        finally
        {
            _syncLock.Release();
        }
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
            string? pinnedKnowledgeJson = null)
    {
        var r = await ProcessApprovedFileDetailedAsync(cfg, gitHubPath, rawJson, provenance, validateOnly, ct, rawBytes, pinnedKnowledgeJson);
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
        string? pinnedKnowledgeJson = null)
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

        var policyOutcome = await ApprovedRequirementValidator.ValidatePolicyAgainstDatabaseAsync(db, parsed, gitHubPath, ct);
        if (policyOutcome.IsDuplicate)
        {
            if (validateOnly)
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

            // Reconcile existing tickets (never recreate/delete) and repair missing or reversed Jira dependency links
            var recResult = await _provisioner.ProvisionAsync(completedExisting, parsed, ct);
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

        if (!policyOutcome.IsValid)
        {
            var errMsg = string.Join("; ", policyOutcome.Errors);
            var targetState = policyOutcome.IsStaleOrSuperseded
                ? RequirementProcessingState.ManualInterventionRequired
                : RequirementProcessingState.Blocked;
            if (!validateOnly)
            {
                await UpsertRejectedEntityAsync(db, parsed, rawJson, gitHubPath, blobUrl, provenance, true, provenanceDetail,
                    policyOutcome.Errors.ToArray(), ct, targetState);
            }
            return new(false, false, false, true, targetState, $"{parsed.RequirementId} v{parsed.Version}: {errMsg}", Failed: 1);
        }

        if (validateOnly)
        {
            var mapping = await db.RequirementJiraMappings.AsNoTracking()
                .FirstOrDefaultAsync(m => m.ProjectId == parsed.ProjectId && m.IsActive, ct);
            var jiraOpts = _jira.ResolveOptions();
            var jiraStatusText = JiraRestClient.IsConfigured(jiraOpts) && mapping is not null
                ? $"Jira target {mapping.JiraProjectKey} ({mapping.TaskIssueType}, initial='{mapping.InitialStatus}', epic={mapping.CreateParentEpic})"
                : "Jira mapping present (Jira REST credentials unconfigured)";
            return new(false, true, false, false, RequirementProcessingState.Validated,
                $"[DRY-RUN VALID] {parsed.RequirementId} v{parsed.Version}: Contract V2 bytes/schema/SHA-256 ({parsed.PayloadHash[..12]}...), DAG ({parsed.Tasks.Length} feature tasks), {provenanceDetail}, and {jiraStatusText} verified without writing to Jira.");
        }

        var nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var existing = await db.IncomingRequirements.FirstOrDefaultAsync(
            r => r.RequirementId == parsed.RequirementId && r.Version == parsed.Version, ct);
        bool isNew = existing is null;

        if (existing is null)
        {
            existing = new IncomingRequirement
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
                ProvenanceVerified = true,
                ProvenanceDetail = provenanceDetail,
                ValidationStatus = RequirementValidationStatus.Valid,
                ValidationErrorsJson = "[]",
                ProcessingState = RequirementProcessingState.Validated,
                SupersedesVersion = parsed.Supersedes,
                TaskCount = parsed.Tasks.Length,
                AttemptCount = 1,
                DiscoveredAtUtc = nowMs,
                UpdatedAtUtc = nowMs
            };
            db.IncomingRequirements.Add(existing);
            db.RequirementSyncEvents.Add(new RequirementSyncEvent
            {
                RequirementId = parsed.RequirementId,
                RequirementVersion = parsed.Version,
                EventType = "requirement_validated",
                State = "Succeeded",
                Message = $"Validated {parsed.RequirementId} v{parsed.Version} ({parsed.Tasks.Length} tasks). {provenanceDetail}",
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
            existing.AttemptCount++;
            existing.UpdatedAtUtc = nowMs;
            await db.SaveChangesAsync(ct);
        }

        var provResult = await _provisioner.ProvisionAsync(existing, parsed, ct);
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
        CancellationToken ct = default)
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
            RawLogs: logs.ToArray());
    }

    private async Task ProcessRetryPendingAsync(CancellationToken ct)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var pending = await db.IncomingRequirements
            .Where(r => r.ProcessingState == RequirementProcessingState.RetryPending &&
                        (r.NextRetryAtUtc == null || r.NextRetryAtUtc <= nowMs))
            .ToListAsync(ct);
        foreach (var req in pending)
        {
            if (req.AttemptCount >= 5)
            {
                req.ProcessingState = RequirementProcessingState.ManualInterventionRequired;
                req.LastError = $"Exhausted max automatic retries ({req.AttemptCount}). {req.LastError}";
                await db.SaveChangesAsync(ct);
                continue;
            }
            var outcome = ApprovedRequirementValidator.ValidatePayload(req.PayloadJson);
            if (!outcome.IsValid || outcome.Parsed is null) continue;
            req.AttemptCount++;
            var backoffSec = (int)Math.Min(3600, Math.Pow(2, req.AttemptCount) * 30);
            req.NextRetryAtUtc = DateTimeOffset.UtcNow.AddSeconds(backoffSec).ToUnixTimeMilliseconds();
            await db.SaveChangesAsync(ct);
            await _provisioner.ProvisionAsync(req, outcome.Parsed, ct);
        }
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
            db.IncomingRequirements.Add(new IncomingRequirement
            {
                RequirementId = fallbackReqId,
                Version = 0,
                ProjectId = "unknown",
                Title = Path.GetFileName(path),
                PayloadJson = rawJson,
                GitHubPath = path,
                GitHubCommitSha = provenance.Sha,
                GitHubBlobUrl = blobUrl,
                PublisherIdentity = provenance.AuthorLogin,
                ProvenanceVerified = trusted,
                ProvenanceDetail = provenanceDetail,
                ValidationStatus = RequirementValidationStatus.Invalid,
                ValidationErrorsJson = JsonSerializer.Serialize(new[] { errText }, FactoryJson.Options),
                ProcessingState = RequirementProcessingState.Rejected,
                LastError = errText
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

    [GeneratedRegex(@"/v[0-9]{4}\.json\z", RegexOptions.IgnoreCase)]
    private static partial Regex ApprovedVersionFileRegex();
}
