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
    Guid? CredentialId);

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
    bool CreateParentEpic = true,
    bool IsActive = true);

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
    long CompletedAtUtc);

public sealed record RequirementSyncOverviewDto(
    RequirementSourceConfig Source,
    bool GitHubTokenConfigured,
    bool JiraConfigured,
    bool JiraConnected,
    string? JiraConnectionDetail,
    int PendingCount,
    int CompletedCount,
    int FailedOrBlockedCount,
    int CreatedJiraTicketsCount);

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
        string? jiraDetail = jiraConfigured ? "Configured (not tested in this check)" : "Not configured";
        if (testConnections && jiraConfigured)
        {
            var (ok, name, err) = await _jira.TestConnectionAsync(jiraOpts, ct);
            jiraConnected = ok;
            jiraDetail = ok ? $"Connected as {name}" : err;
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
            (int)ticketCount);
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
            await using var db = await _dbFactory.CreateDbContextAsync(ct);
            var cfg = await EnsureSourceConfigAsync(db, ct);
            var now = DateTimeOffset.UtcNow;
            var nowMs = now.ToUnixTimeMilliseconds();
            cfg.LastPolledAtUtc = nowMs;
            cfg.NextScheduledSyncAtUtc = now.AddSeconds(Math.Clamp(cfg.PollingIntervalSeconds, 30, 3600)).ToUnixTimeMilliseconds();

            var token = await ResolveTokenAsync(db, cfg.CredentialId, ct);
            var (treeOk, entries, treeErr, rateLimited) = await _github.GetTreeRecursiveAsync(
                cfg.RepoOwner, cfg.RepoName, cfg.Branch, token, ct);

            if (!treeOk)
            {
                cfg.LastError = treeErr ?? "Failed scanning GitHub repository tree.";
                await db.SaveChangesAsync(ct);
                messages.Add(cfg.LastError);
                return new SyncRunReportDto(false, validateOnly, rateLimited, 0, 0, 0, 0, 0, 0, messages.ToArray(), DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
            }

            var prefix = cfg.ApprovedPathPrefix.Trim('/') + "/";
            var candidateFiles = entries
                .Where(e => e.Type == "blob" &&
                            e.Path.StartsWith(prefix, StringComparison.Ordinal) &&
                            ApprovedVersionFileRegex().IsMatch(e.Path))
                .OrderBy(e => e.Path, StringComparer.Ordinal)
                .ToList();

            int discovered = 0, validated = 0, provisioned = 0, rejected = 0;

            foreach (var entry in candidateFiles)
            {
                ct.ThrowIfCancellationRequested();
                var (found, content, fileErr) = await _github.GetFileContentAsync(
                    cfg.RepoOwner, cfg.RepoName, entry.Path, cfg.Branch, token, ct);
                if (!found || content is null)
                {
                    messages.Add($"Failed reading {entry.Path}: {fileErr ?? "not found"}");
                    continue;
                }

                var provenance = await _github.GetLatestFileCommitProvenanceAsync(
                    cfg.RepoOwner, cfg.RepoName, cfg.Branch, entry.Path, token, ct);

                var stepResult = await ProcessApprovedFileAsync(
                    cfg, entry.Path, content, provenance, validateOnly, ct);

                if (stepResult.IsNew) discovered++;
                if (stepResult.Validated) validated++;
                if (stepResult.Provisioned) provisioned++;
                if (stepResult.RejectedOrBlocked) rejected++;
                if (!string.IsNullOrEmpty(stepResult.Message)) messages.Add(stepResult.Message);
            }

            cfg.LastError = null;
            cfg.LastSuccessfulSyncAtUtc = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            await db.SaveChangesAsync(ct);
            await _realtime.BroadcastAsync("requirements.changed", new { syncCompleted = true, validateOnly }, ct);

            return new SyncRunReportDto(true, validateOnly, false, candidateFiles.Count, discovered, validated,
                provisioned, 0, rejected, messages.ToArray(), DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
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
    public async Task<(bool IsNew, bool Validated, bool Provisioned, bool RejectedOrBlocked, RequirementProcessingState State, string Message)>
        ProcessApprovedFileAsync(
            RequirementSourceConfig cfg,
            string gitHubPath,
            string rawJson,
            GitHubCommitProvenance provenance,
            bool validateOnly,
            CancellationToken ct = default)
    {
        var payloadValidation = ApprovedRequirementValidator.ValidatePayload(rawJson);
        var (trusted, provenanceDetail) = ApprovedRequirementValidator.VerifyPublicationProvenance(
            cfg,
            cfg.RepoOwner,
            cfg.RepoName,
            cfg.Branch,
            provenance,
            payloadValidation.Parsed?.Approval);

        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var blobUrl = $"https://github.com/{cfg.RepoOwner}/{cfg.RepoName}/blob/{cfg.Branch}/{gitHubPath}";

        if (!payloadValidation.IsValid || payloadValidation.Parsed is null)
        {
            var errText = string.Join("; ", payloadValidation.Errors);
            if (!validateOnly)
            {
                await RecordRejectedUnknownAsync(db, gitHubPath, blobUrl, rawJson, provenance, trusted, provenanceDetail, errText, ct);
            }
            return (false, false, false, true, RequirementProcessingState.Rejected, $"{gitHubPath}: {errText}");
        }

        var parsed = payloadValidation.Parsed;

        if (!trusted)
        {
            if (!validateOnly)
            {
                await UpsertRejectedEntityAsync(db, parsed, rawJson, gitHubPath, blobUrl, provenance, false, provenanceDetail, [provenanceDetail], ct);
            }
            return (false, false, false, true, RequirementProcessingState.Rejected, $"{parsed.RequirementId} v{parsed.Version}: {provenanceDetail}");
        }

        var policyOutcome = await ApprovedRequirementValidator.ValidatePolicyAgainstDatabaseAsync(db, parsed, gitHubPath, ct);
        if (policyOutcome.IsDuplicate)
        {
            return (false, true, false, false, RequirementProcessingState.Completed, $"{parsed.RequirementId} v{parsed.Version}: already synced.");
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
            return (false, false, false, true, targetState, $"{parsed.RequirementId} v{parsed.Version}: {errMsg}");
        }

        if (validateOnly)
        {
            return (false, true, false, false, RequirementProcessingState.Validated,
                $"[DRY-RUN VALID] {parsed.RequirementId} v{parsed.Version}: schema, canonical SHA-256, DAG ({parsed.Tasks.Length} tasks), provenance, and Jira mapping verified.");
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
                KnowledgeRevision = parsed.KnowledgeRevision,
                Title = parsed.Title,
                PayloadJson = rawJson,
                PayloadHash = parsed.PayloadHash,
                ApprovalJson = JsonSerializer.Serialize(parsed.Approval, FactoryJson.Options),
                GitHubPath = gitHubPath,
                GitHubCommitSha = provenance.Sha,
                GitHubBlobUrl = blobUrl,
                PublisherIdentity = provenance.AuthorLogin,
                ProvenanceVerified = true,
                ProvenanceDetail = provenanceDetail,
                ValidationStatus = RequirementValidationStatus.Valid,
                ValidationErrorsJson = "[]",
                ProcessingState = RequirementProcessingState.Validated,
                SupersedesVersion = parsed.SupersedesVersion,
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
                Message = $"Validated {parsed.RequirementId} v{parsed.Version} ({parsed.Tasks.Length} tasks). {provenanceDetail}"
            });
            await db.SaveChangesAsync(ct);
        }
        else if (existing.ProcessingState is RequirementProcessingState.Completed)
        {
            return (false, true, false, false, RequirementProcessingState.Completed,
                $"{parsed.RequirementId} v{parsed.Version}: already completed.");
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
        return (isNew, true, provResult.Success, !provResult.Success, provResult.FinalState,
            $"{parsed.RequirementId} v{parsed.Version}: {provResult.Message}");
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
                KnowledgeRevision = parsed.KnowledgeRevision,
                Title = parsed.Title,
                PayloadJson = rawJson,
                PayloadHash = parsed.PayloadHash,
                ApprovalJson = JsonSerializer.Serialize(parsed.Approval, FactoryJson.Options),
                GitHubPath = gitHubPath,
                GitHubCommitSha = provenance.Sha,
                GitHubBlobUrl = blobUrl,
                PublisherIdentity = provenance.AuthorLogin,
                ProvenanceVerified = trusted,
                ProvenanceDetail = provenanceDetail,
                ValidationStatus = state == RequirementProcessingState.Rejected
                    ? RequirementValidationStatus.Rejected
                    : RequirementValidationStatus.Invalid,
                ValidationErrorsJson = JsonSerializer.Serialize(errors, FactoryJson.Options),
                ProcessingState = state,
                SupersedesVersion = parsed.SupersedesVersion,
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
        return cfg;
    }

    [GeneratedRegex(@"/v[0-9]{4}\.json\z", RegexOptions.IgnoreCase)]
    private static partial Regex ApprovedVersionFileRegex();
}
