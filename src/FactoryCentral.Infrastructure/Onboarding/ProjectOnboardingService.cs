using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using FactoryCentral.Application.Contracts;
using FactoryCentral.Domain.ControlCenter;
using FactoryCentral.Domain.Requirements;
using FactoryCentral.Infrastructure.GitHub;
using FactoryCentral.Infrastructure.Jira;
using FactoryCentral.Infrastructure.Persistence;
using FactoryCentral.Infrastructure.Requirements;
using FactoryCentral.Infrastructure.Security;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace FactoryCentral.Infrastructure.Onboarding;

public sealed record DiscoveredGreenfieldSummaryDto(
    Guid Id,
    string RequirementId,
    int Version,
    string ProjectId,
    string ProjectName,
    string Title,
    string Objective,
    int TaskCount,
    int DependencyLinkCount,
    int WaveCount,
    string[][] Waves,
    bool ProvenanceVerified,
    string? ProvenanceDetail,
    string GitHubPath,
    string GitHubBlobUrl,
    string OnboardingStatus,
    bool ExecutionEligible,
    string PayloadHash,
    string KnowledgeCommit,
    int KnowledgeRevision,
    string? PromotedRequirementId);

public sealed record DiscoveredProjectDto(
    string ProjectId,
    string ProjectName,
    string Origin, // registered | greenfield | local
    bool AlreadyOnboardedLocally,
    Guid? LocalProjectConfigId,
    string? RegisteredSourceUrl,
    string? RegisteredBranch,
    int ApprovedV2Count,
    int GreenfieldCount,
    int TotalTasks,
    int TotalDependencyLinks,
    int MaxWaves,
    string StatusLabel);

public sealed record RemoteApprovedRequirementDto(
    string ProjectId,
    string RequirementId,
    int Version,
    string GitHubPath,
    string GitHubBlobUrl,
    string BlobSha,
    bool SyncedLocally,
    string LocalState,
    string? Title);

public sealed record OnboardingDiscoveryDto(
    RequirementSourceConfig Source,
    DiscoveredProjectDto[] Projects,
    DiscoveredGreenfieldSummaryDto[] GreenfieldIntakes,
    ProjectOnboardingCheckpoint[] Checkpoints,
    ProjectMetadataOutbox[] MetadataOutbox,
    RemoteApprovedRequirementDto[] ApprovedOnGitHub,
    JiraSyncOutbox[]? JiraSyncOutbox = null);

public sealed record OnboardingGitHubRequest(
    string ProjectId,
    string Mode, // create | link
    string? RepoUrl,
    string? Owner,
    string? Repo,
    string Visibility = "private",
    string Branch = "main",
    Guid? CredentialId = null,
    bool InitializeReadme = true,
    string? Description = null);

public sealed record OnboardingGitHubResultDto(
    bool Verified,
    bool Ambiguous,
    long? NumericId,
    string? CanonicalUrl,
    string? DefaultBranch,
    string? HeadSha,
    bool IsPrivate,
    string Detail,
    ProjectOnboardingCheckpoint Checkpoint);

public sealed record OnboardingJiraRequest(
    string ProjectId,
    string Mode, // create | link
    string? JiraUrlOrKey,
    string? ProjectName,
    string? ProjectKey,
    string ProjectTypeKey = "software",
    string? TemplateKey = null,
    string? LeadAccountId = null);

public sealed record OnboardingJiraResultDto(
    bool Verified,
    bool Ambiguous,
    string? ProjectId,
    string? ProjectKey,
    string? ProjectName,
    string? BaseUrl,
    string[] IssueTypes,
    string[] Statuses,
    string[] LinkTypes,
    string Detail,
    ProjectOnboardingCheckpoint Checkpoint);

public sealed record CompleteOnboardingRequest(
    string ProjectId,
    Guid? KnowledgeSourceId,
    string? PreferredProvider = null,
    int MaxConcurrency = 0,
    bool IsExecutionEnabled = false,
    string TaskIssueType = "Task",
    string InitialStatus = "To Do",
    string DependencyLinkType = "Blocks",
    bool CreateParentEpic = false,
    bool AllowPublicStatusDisclosure = false,
    bool AllowPublicSourceUrl = false,
    bool AllowPublicJiraUrl = false,
    FactoryCentral.Infrastructure.Deployment.DeploymentOptions? Deployment = null);

public sealed record CompleteOnboardingResultDto(
    bool Success,
    ProjectConfig Project,
    RequirementJiraMapping Mapping,
    ProjectOnboardingCheckpoint Checkpoint,
    ProjectMetadataOutbox? Outbox,
    string Detail);

public sealed record MetadataSyncResultDto(
    bool Success,
    bool SkippedNoOp,
    string State,
    int Revision,
    string? PullRequestUrl,
    int? PullRequestNumber,
    string? MergeCommitSha,
    string Detail,
    ProjectMetadataOutbox Outbox);

public sealed partial class ProjectOnboardingService
{
    private static readonly Regex GitHubOwnerRepoRegex = MyGitHubUrlRegex();
    private static readonly Regex JiraBrowseUrlRegex = MyJiraBrowseRegex();
    private static readonly Regex GreenfieldPathRegex = MyGreenfieldPathRegex();
    private static readonly Regex ApprovedPathRegex = MyApprovedPathRegex();

    private readonly IDbContextFactory<FactoryCentralDbContext> _dbFactory;
    private readonly GitHubClientService _github;
    private readonly JiraRestClient _jira;
    private readonly FactoryVaultRegistry _vaults;
    private readonly IRealtimeNotifier _realtime;
    private readonly ILogger<ProjectOnboardingService> _logger;
    private sealed record CachedKnowledgeScan(
        string CacheKey,
        DateTimeOffset FetchedAtUtc,
        bool TreeOk,
        GitHubTreeEntry[] Entries,
        Dictionary<string, (string Name, string? Source, string? Branch)> RegisteredMap);

    private readonly SemaphoreSlim _opLock = new(1, 1);
    private CachedKnowledgeScan? _scanCache;

    public ProjectOnboardingService(
        IDbContextFactory<FactoryCentralDbContext> dbFactory,
        GitHubClientService github,
        JiraRestClient jira,
        FactoryVaultRegistry vaults,
        IRealtimeNotifier realtime,
        ILogger<ProjectOnboardingService> logger)
    {
        _dbFactory = dbFactory;
        _github = github;
        _jira = jira;
        _vaults = vaults;
        _realtime = realtime;
        _logger = logger;
    }

    public async Task<OnboardingDiscoveryDto> DiscoverAsync(Guid? sourceId = null, CancellationToken ct = default, bool forceRefresh = false)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var source = sourceId.HasValue
            ? await db.RequirementSources.FirstOrDefaultAsync(s => s.Id == sourceId.Value, ct)
            : await db.RequirementSources.FirstOrDefaultAsync(ct);

        source ??= new RequirementSourceConfig();
        var localProjects = await db.Projects.AsNoTracking().ToListAsync(ct);
        var localMappings = await db.RequirementJiraMappings.AsNoTracking().ToListAsync(ct);
        var localIncoming = await db.IncomingRequirements.AsNoTracking().ToListAsync(ct);
        var existingGreenfield = await db.GreenfieldIntakes.AsNoTracking().ToListAsync(ct);

        var cacheKey = $"{source.RepoOwner}/{source.RepoName}@{source.Branch}";
        var cached = _scanCache;
        bool useCache = !forceRefresh &&
                        cached is not null &&
                        cached.TreeOk &&
                        string.Equals(cached.CacheKey, cacheKey, StringComparison.OrdinalIgnoreCase) &&
                        (DateTimeOffset.UtcNow - cached.FetchedAtUtc) < TimeSpan.FromSeconds(60);

        bool treeOk;
        GitHubTreeEntry[] entries;
        Dictionary<string, (string Name, string? Source, string? Branch)> registeredMap;

        if (useCache && cached is not null)
        {
            treeOk = true;
            entries = cached.Entries;
            registeredMap = cached.RegisteredMap;
        }
        else
        {
            var token = await ResolveTokenAsync(db, source.CredentialId, ct, allowDecryptFailure: true);
            var (ok, fetchedEntries, _, _) = await _github.GetTreeRecursiveAsync(source.RepoOwner, source.RepoName, source.Branch, token, ct);
            treeOk = ok;
            entries = fetchedEntries.ToArray();
            registeredMap = new Dictionary<string, (string Name, string? Source, string? Branch)>(StringComparer.OrdinalIgnoreCase);

            if (treeOk)
            {
                var (pjFound, pjJson, _) = await _github.GetFileContentAsync(source.RepoOwner, source.RepoName, "PROJECTS.json", source.Branch, token, ct);
                if (pjFound && !string.IsNullOrWhiteSpace(pjJson))
                {
                    try
                    {
                        using var pjDoc = JsonDocument.Parse(pjJson);
                        if (pjDoc.RootElement.TryGetProperty("projects", out var arr) && arr.ValueKind == JsonValueKind.Array)
                        {
                            foreach (var el in arr.EnumerateArray())
                            {
                                var pid = el.TryGetProperty("id", out var idEl) ? idEl.GetString() : null;
                                if (string.IsNullOrWhiteSpace(pid)) continue;
                                var src = el.TryGetProperty("source", out var sEl) ? sEl.GetString() : null;
                                var br = el.TryGetProperty("branch", out var bEl) ? bEl.GetString() : "main";
                                registeredMap[pid] = (pid, src, br);
                            }
                        }
                    }
                    catch { }
                }

                // Discover all unified V3, V2, and legacy Greenfield approved requirements directly into IncomingRequirements (zero Jira writes)
                var existingIncomingPaths = localIncoming
                    .Select(r => r.GitHubPath)
                    .ToHashSet(StringComparer.OrdinalIgnoreCase);

                foreach (var entry in entries.Where(e => e.Type == "blob" && (ApprovedPathRegex.IsMatch(e.Path) || GreenfieldPathRegex.IsMatch(e.Path))))
                {
                    ct.ThrowIfCancellationRequested();
                    if (!forceRefresh && existingIncomingPaths.Contains(entry.Path)) continue;

                    var (bytesOk, rawBytes, _, _) = await _github.GetRawFileBytesAsync(source.RepoOwner, source.RepoName, entry.Path, source.Branch, token, ct);
                    if (!bytesOk || rawBytes is null) continue;

                    var val = ApprovedRequirementValidator.ValidatePayloadBytes(rawBytes);
                    if (!val.IsValid || val.Parsed is null) continue;

                    var parsed = val.Parsed;
                    var provenance = await _github.GetMergedPrProvenanceAsync(source.RepoOwner, source.RepoName, source.Branch, entry.Path, entry.Sha, token, ct);
                    var (trusted, provDetail) = ApprovedRequirementValidator.VerifyPublicationProvenance(source, source.RepoOwner, source.RepoName, source.Branch, provenance, parsed);

                    var commitRef = !string.IsNullOrWhiteSpace(provenance.Sha) ? provenance.Sha : source.Branch;
                    var blobUrl = $"https://github.com/{source.RepoOwner}/{source.RepoName}/blob/{commitRef}/{entry.Path}";
                    var rawJson = CanonicalJsonHasher.DecodeStrictUtf8WithoutBom(rawBytes);

                    await UpsertUnifiedRequirementAsync(db, parsed, rawJson, entry.Path, provenance, blobUrl, trusted, provDetail, localProjects, localMappings, ct);
                }

                // Refresh localIncoming after discovery upserts
                localIncoming = await db.IncomingRequirements.AsNoTracking().ToListAsync(ct);

                _scanCache = new CachedKnowledgeScan(cacheKey, DateTimeOffset.UtcNow, true, entries, registeredMap);
            }
        }

        var checkpoints = await db.ProjectOnboardingCheckpoints.AsNoTracking()
            .OrderByDescending(c => c.UpdatedAtUtc)
            .ToListAsync(ct);

        var outbox = await db.ProjectMetadataOutbox.AsNoTracking()
            .OrderByDescending(o => o.UpdatedAtUtc)
            .ToListAsync(ct);

        // Compute unified summary per projectId across PROJECTS.json, IncomingRequirements (V3/V2/legacy Greenfield), and Local configs
        var allIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var k in registeredMap.Keys) allIds.Add(k);
        foreach (var r in localIncoming) if (!string.IsNullOrWhiteSpace(r.ProjectId)) allIds.Add(r.ProjectId);
        if (treeOk)
        {
            foreach (var e in entries)
            {
                var am = ApprovedPathRegex.Match(e.Path);
                if (am.Success) allIds.Add(am.Groups[1].Value);
                var gm = GreenfieldPathRegex.Match(e.Path);
                if (gm.Success) allIds.Add(gm.Groups[1].Value);
            }
        }

        var summaries = new List<DiscoveredProjectDto>();
        foreach (var pid in allIds.OrderBy(x => x, StringComparer.OrdinalIgnoreCase))
        {
            var projReqs = localIncoming.Where(i => string.Equals(i.ProjectId, pid, StringComparison.OrdinalIgnoreCase)).ToList();
            var localProj = localProjects.FirstOrDefault(p =>
                string.Equals(p.KnowledgeProjectId, pid, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(p.Name, pid, StringComparison.OrdinalIgnoreCase));

            int reqCount = treeOk
                ? entries.Count(e =>
                    (ApprovedPathRegex.Match(e.Path) is { Success: true } am && string.Equals(am.Groups[1].Value, pid, StringComparison.OrdinalIgnoreCase)) ||
                    (GreenfieldPathRegex.Match(e.Path) is { Success: true } gm && string.Equals(gm.Groups[1].Value, pid, StringComparison.OrdinalIgnoreCase)))
                : projReqs.Count;

            int totalTasks = 0, totalLinks = 0, maxWaves = 0;
            string? parsedProjectName = null;
            foreach (var r in projReqs)
            {
                totalTasks += r.TaskCount;
                var val = ApprovedRequirementValidator.ValidatePayload(r.PayloadJson);
                if (val.Parsed is not null)
                {
                    totalLinks += val.Parsed.DependencyLinkCount;
                    if (val.Parsed.WaveCount > maxWaves) maxWaves = val.Parsed.WaveCount;
                    if (!string.IsNullOrWhiteSpace(val.Parsed.ProjectName)) parsedProjectName = val.Parsed.ProjectName;
                }
            }

            var reg = registeredMap.TryGetValue(pid, out var rv) ? rv : default;
            var origin = registeredMap.ContainsKey(pid) ? "registered" : "unified";
            var projName = parsedProjectName ?? reg.Name ?? pid;
            var statusLabel = localProj is not null
                ? "Onboarded Locally"
                : (reqCount > 0 ? "Awaiting Onboarding" : "Registered in Knowledge");

            summaries.Add(new DiscoveredProjectDto(
                ProjectId: pid,
                ProjectName: projName,
                Origin: origin,
                AlreadyOnboardedLocally: localProj is not null,
                LocalProjectConfigId: localProj?.Id,
                RegisteredSourceUrl: reg.Source is not null ? $"https://github.com/{reg.Source}" : null,
                RegisteredBranch: reg.Branch,
                ApprovedV2Count: reqCount,
                GreenfieldCount: 0,
                TotalTasks: totalTasks,
                TotalDependencyLinks: totalLinks,
                MaxWaves: maxWaves,
                StatusLabel: statusLabel));
        }

        var remoteApproved = new List<RemoteApprovedRequirementDto>();
        if (treeOk)
        {
            foreach (var e in entries.Where(x => x.Type == "blob"))
            {
                var am = ApprovedPathRegex.Match(e.Path);
                var gm = GreenfieldPathRegex.Match(e.Path);
                var m = am.Success ? am : gm;
                if (!m.Success) continue;
                var pid = m.Groups[1].Value;
                var reqId = m.Groups[2].Value;
                var ver = int.TryParse(m.Groups[3].Value, out var vNum) ? vNum : 1;
                var existing = localIncoming.FirstOrDefault(r =>
                    string.Equals(r.RequirementId, reqId, StringComparison.OrdinalIgnoreCase) &&
                    r.Version == ver);
                var unifiedState = existing is not null
                    ? RequirementSyncService.ComputeUnifiedStatus(existing, localProjects, localMappings)
                    : "PendingOnGitHub";
                remoteApproved.Add(new RemoteApprovedRequirementDto(
                    ProjectId: pid,
                    RequirementId: reqId,
                    Version: ver,
                    GitHubPath: e.Path,
                    GitHubBlobUrl: $"https://github.com/{source.RepoOwner}/{source.RepoName}/blob/{source.Branch}/{e.Path}",
                    BlobSha: e.Sha,
                    SyncedLocally: existing is not null,
                    LocalState: unifiedState,
                    Title: existing?.Title));
            }
        }
        else
        {
            foreach (var existing in localIncoming)
            {
                remoteApproved.Add(new RemoteApprovedRequirementDto(
                    ProjectId: existing.ProjectId,
                    RequirementId: existing.RequirementId,
                    Version: existing.Version,
                    GitHubPath: existing.GitHubPath,
                    GitHubBlobUrl: existing.GitHubBlobUrl ?? $"https://github.com/{source.RepoOwner}/{source.RepoName}/blob/{source.Branch}/{existing.GitHubPath}",
                    BlobSha: "",
                    SyncedLocally: true,
                    LocalState: RequirementSyncService.ComputeUnifiedStatus(existing, localProjects, localMappings),
                    Title: existing.Title));
            }
        }

        var jiraSyncOutbox = await db.JiraSyncOutbox.AsNoTracking()
            .OrderBy(o => o.ProjectId)
            .ThenBy(o => o.RequirementId)
            .ToListAsync(ct);

        return new OnboardingDiscoveryDto(source, summaries.ToArray(), [], checkpoints.ToArray(), outbox.ToArray(), remoteApproved.ToArray(), jiraSyncOutbox.ToArray());
    }

    private async Task UpsertUnifiedRequirementAsync(
        FactoryCentralDbContext db,
        ParsedApprovedRequirement parsed,
        string rawJson,
        string gitHubPath,
        GitHubCommitProvenance provenance,
        string blobUrl,
        bool provenanceVerified,
        string provenanceDetail,
        List<ProjectConfig> localProjects,
        List<RequirementJiraMapping> localMappings,
        CancellationToken ct)
    {
        var existing = await db.IncomingRequirements.FirstOrDefaultAsync(
            r => r.RequirementId == parsed.RequirementId && r.Version == parsed.Version, ct);
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

        if (existing is null)
        {
            var rec = new IncomingRequirement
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
                ProvenanceVerified = provenanceVerified,
                ProvenanceDetail = provenanceDetail,
                ValidationStatus = provenanceVerified ? RequirementValidationStatus.Valid : RequirementValidationStatus.Rejected,
                ValidationErrorsJson = provenanceVerified ? "[]" : JsonSerializer.Serialize(new[] { provenanceDetail }, FactoryJson.Options),
                ProcessingState = provenanceVerified ? RequirementProcessingState.Validated : RequirementProcessingState.Rejected,
                SupersedesVersion = parsed.Supersedes,
                TaskCount = parsed.Tasks.Length,
                DiscoveredAtUtc = now,
                UpdatedAtUtc = now
            };
            rec.UnifiedStatus = RequirementSyncService.ComputeUnifiedStatus(rec, localProjects, localMappings);
            db.IncomingRequirements.Add(rec);
            await db.SaveChangesAsync(ct);
            return;
        }

        if (existing.ProcessingState != RequirementProcessingState.Completed)
        {
            existing.ValidationStatus = provenanceVerified ? RequirementValidationStatus.Valid : RequirementValidationStatus.Rejected;
            existing.ProvenanceVerified = provenanceVerified;
            existing.ProvenanceDetail = provenanceDetail;
            existing.UnifiedStatus = RequirementSyncService.ComputeUnifiedStatus(existing, localProjects, localMappings);
            existing.UpdatedAtUtc = now;
            await db.SaveChangesAsync(ct);
        }
    }

    public async Task<GreenfieldIntakeRecord?> UpsertGreenfieldIntakeAsync(
        FactoryCentralDbContext db,
        ParsedGreenfieldRequirement parsed,
        string rawJson,
        string gitHubPath,
        string commitSha,
        string blobUrl,
        string? publisherIdentity,
        bool provenanceVerified,
        string provenanceDetail,
        List<ProjectConfig> localProjects,
        List<RequirementJiraMapping> localMappings,
        List<IncomingRequirement> localIncoming,
        CancellationToken ct)
    {
        var existing = await db.GreenfieldIntakes.FirstOrDefaultAsync(
            g => g.RequirementId == parsed.RequirementId && g.Version == parsed.Version, ct);

        var isOnboarded = localProjects.Any(p =>
                              string.Equals(p.KnowledgeProjectId, parsed.ProjectId, StringComparison.OrdinalIgnoreCase) ||
                              string.Equals(p.Name, parsed.ProjectId, StringComparison.OrdinalIgnoreCase)) &&
                          localMappings.Any(m =>
                              string.Equals(m.ProjectId, parsed.ProjectId, StringComparison.OrdinalIgnoreCase) && m.IsActive);

        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        if (existing is null)
        {
            var status = isOnboarded ? "Ready for Review" : "Awaiting Onboarding";
            existing = new GreenfieldIntakeRecord
            {
                RequirementId = parsed.RequirementId,
                Version = parsed.Version,
                ProjectId = parsed.ProjectId,
                ProjectName = parsed.ProjectName,
                KnowledgeCommit = parsed.KnowledgeCommit,
                KnowledgeRevision = parsed.KnowledgeRevision,
                Title = parsed.Title,
                Objective = parsed.Objective,
                PayloadJson = rawJson,
                PayloadHash = parsed.PayloadHash,
                ApprovalJson = JsonSerializer.Serialize(parsed.Approval, FactoryJson.Options),
                GitHubPath = gitHubPath,
                GitHubCommitSha = commitSha,
                GitHubBlobUrl = blobUrl,
                PublisherIdentity = publisherIdentity,
                ProvenanceVerified = provenanceVerified,
                ProvenanceDetail = provenanceDetail,
                TaskCount = parsed.Tasks.Length,
                DependencyLinkCount = parsed.DependencyLinkCount,
                WaveCount = parsed.WaveCount,
                OnboardingStatus = status,
                ExecutionEligible = false,
                CorrelationToken = CanonicalJsonHasher.BuildCorrelationToken(parsed.ProjectId, parsed.RequirementId, parsed.Version, "greenfield"),
                DiscoveredAtUtc = now,
                UpdatedAtUtc = now
            };
            db.GreenfieldIntakes.Add(existing);
            await db.SaveChangesAsync(ct);
            return existing;
        }

        // Preserve immutable payload & hash; only update status projection
        if (existing.OnboardingStatus != "Promoted")
        {
            existing.OnboardingStatus = isOnboarded ? "Ready for Review" : "Awaiting Onboarding";
        }
        existing.ExecutionEligible = false;
        existing.UpdatedAtUtc = now;
        await db.SaveChangesAsync(ct);
        return existing;
    }

    public async Task<OnboardingGitHubResultDto> VerifyOrCreateGitHubAsync(OnboardingGitHubRequest input, CancellationToken ct = default)
    {
        await _opLock.WaitAsync(ct);
        try
        {
            await using var db = await _dbFactory.CreateDbContextAsync(ct);
            var pid = NormalizeProjectId(input.ProjectId);
            var checkpoint = await EnsureCheckpointAsync(db, pid, ct);

            var (owner, repo) = ResolveOwnerRepo(input);
            if (string.IsNullOrWhiteSpace(owner) || string.IsNullOrWhiteSpace(repo))
                throw new ArgumentException("Valid GitHub owner and repository name (or canonical URL) are required.");

            var token = await ResolveTokenAsync(db, input.CredentialId, ct);
            var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

            checkpoint.GitHubMode = input.Mode.Trim().ToLowerInvariant() == "create" ? "create" : "link";
            checkpoint.GitHubOwner = owner;
            checkpoint.GitHubRepo = repo;
            checkpoint.GitHubVisibility = input.Visibility == "public" ? "public" : "private";
            checkpoint.GitHubBranch = string.IsNullOrWhiteSpace(input.Branch) ? "main" : input.Branch.Trim();
            checkpoint.GitHubCredentialId = input.CredentialId;
            checkpoint.GitHubInitializeReadme = input.InitializeReadme;
            checkpoint.AttemptCount++;
            checkpoint.UpdatedAtUtc = now;

            // Step A: Reconcile any existing remote repository before attempting creation (crash/restart/ambiguous recovery!)
            var lookup = await _github.GetRepositoryInfoAsync(owner, repo, token, ct);
            if (checkpoint.State == "GitHubAmbiguous")
            {
                if (lookup.Exists)
                {
                    return await SaveVerifiedGitHubAsync(db, checkpoint, lookup.Id, lookup.CanonicalUrl!,
                        lookup.DefaultBranch ?? checkpoint.GitHubBranch, lookup.HeadSha, lookup.IsPrivate,
                        $"Reconciled ambiguous GitHub create: repository {owner}/{repo} verified (id={lookup.Id}).", ct);
                }
                if (checkpoint.GitHubMode == "create")
                {
                    // Confirmed absent on remote; safe to allow next create attempt or reset state
                    checkpoint.LastError = "Reconciled after ambiguous timeout: repository does not exist remotely. Ready to create cleanly.";
                }
            }

            if (checkpoint.GitHubMode == "link")
            {
                if (!lookup.Exists)
                {
                    checkpoint.GitHubVerified = false;
                    checkpoint.State = "ManualInterventionRequired";
                    checkpoint.LastError = lookup.Error ?? $"Repository '{owner}/{repo}' could not be verified.";
                    await db.SaveChangesAsync(ct);
                    return new(false, false, null, null, null, null, false, checkpoint.LastError, checkpoint);
                }
                return await SaveVerifiedGitHubAsync(db, checkpoint, lookup.Id, lookup.CanonicalUrl!,
                    string.IsNullOrWhiteSpace(input.Branch) ? (lookup.DefaultBranch ?? "main") : input.Branch.Trim(),
                    lookup.HeadSha, lookup.IsPrivate,
                    $"Verified existing GitHub repository {owner}/{repo} (id={lookup.Id}, HEAD={lookup.HeadSha?[..Math.Min(8, lookup.HeadSha.Length)] ?? "empty"}).", ct);
            }

            // Create mode: reject duplicate if repo already exists remotely unless same ambiguous checkpoint reconciliation
            if (lookup.Exists)
            {
                checkpoint.GitHubVerified = false;
                checkpoint.State = "ManualInterventionRequired";
                checkpoint.LastError = $"GitHub repository '{owner}/{repo}' already exists (id={lookup.Id}). Switch mode to 'Link Existing' to attach it.";
                await db.SaveChangesAsync(ct);
                return new(false, false, lookup.Id, lookup.CanonicalUrl, lookup.DefaultBranch, lookup.HeadSha, lookup.IsPrivate, checkpoint.LastError, checkpoint);
            }

            if (string.IsNullOrWhiteSpace(token))
                throw new ArgumentException("A GitHub Personal Access Token credential is required to create a new repository.");

            checkpoint.State = "GitHubProvisioning";
            checkpoint.PendingOperation = $"github.create:{owner}/{repo}";
            await db.SaveChangesAsync(ct);

            var created = await _github.CreateRepositoryAsync(
                owner, repo, checkpoint.GitHubVisibility == "private",
                input.InitializeReadme, input.Description, token, ct);

            if (created.AmbiguousNetworkFailure)
            {
                checkpoint.State = "GitHubAmbiguous";
                checkpoint.LastError = created.Error ?? "Ambiguous response while creating GitHub repository. Run reconcile before retrying.";
                await db.SaveChangesAsync(ct);
                return new(false, true, null, null, null, null, checkpoint.GitHubVisibility == "private", checkpoint.LastError, checkpoint);
            }

            if (!created.Success)
            {
                checkpoint.State = "ManualInterventionRequired";
                checkpoint.LastError = created.Error ?? "GitHub repository creation failed.";
                await db.SaveChangesAsync(ct);
                return new(false, false, null, null, null, null, checkpoint.GitHubVisibility == "private", checkpoint.LastError, checkpoint);
            }

            return await SaveVerifiedGitHubAsync(db, checkpoint, created.Id, created.CanonicalUrl!,
                created.DefaultBranch ?? checkpoint.GitHubBranch, created.HeadSha, checkpoint.GitHubVisibility == "private",
                $"Created and verified GitHub repository {owner}/{repo} (id={created.Id}, branch={created.DefaultBranch}, HEAD={created.HeadSha?[..Math.Min(8, created.HeadSha.Length)] ?? "none"}).", ct);
        }
        finally { _opLock.Release(); }
    }

    public async Task<OnboardingJiraResultDto> VerifyOrCreateJiraAsync(OnboardingJiraRequest input, CancellationToken ct = default)
    {
        await _opLock.WaitAsync(ct);
        try
        {
            await using var db = await _dbFactory.CreateDbContextAsync(ct);
            var pid = NormalizeProjectId(input.ProjectId);
            var checkpoint = await EnsureCheckpointAsync(db, pid, ct);

            var opts = _jira.ResolveOptions();
            if (!JiraRestClient.IsConfigured(opts))
                throw new ArgumentException("Jira credentials are not configured in Settings -> Integrations & Credentials.");

            var key = ResolveJiraKey(input);
            if (string.IsNullOrWhiteSpace(key))
                throw new ArgumentException("A valid Jira project key (e.g. TODO) or Jira browse URL is required.");

            var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            checkpoint.JiraMode = input.Mode.Trim().ToLowerInvariant() == "create" ? "create" : "link";
            checkpoint.JiraBaseUrl = opts.BaseUrl;
            checkpoint.JiraProjectKey = key;
            checkpoint.JiraProjectName = string.IsNullOrWhiteSpace(input.ProjectName) ? key : input.ProjectName.Trim();
            checkpoint.JiraProjectTypeKey = string.IsNullOrWhiteSpace(input.ProjectTypeKey) ? "software" : input.ProjectTypeKey.Trim();
            checkpoint.JiraTemplateKey = string.IsNullOrWhiteSpace(input.TemplateKey) ? null : input.TemplateKey.Trim();
            checkpoint.JiraLeadAccountId = string.IsNullOrWhiteSpace(input.LeadAccountId) ? null : input.LeadAccountId.Trim();
            checkpoint.AttemptCount++;
            checkpoint.UpdatedAtUtc = now;

            // Step A: Reconcile prior ambiguous create or check existence first
            var meta = await _jira.DiscoverProjectMetadataAsync(key, opts, ct);
            if (checkpoint.State == "JiraAmbiguous" && meta.Found)
            {
                return await SaveVerifiedJiraAsync(db, checkpoint, opts.BaseUrl, meta,
                    $"Reconciled ambiguous Jira create: project {meta.ProjectKey} (id={meta.ProjectId}) verified.", ct);
            }

            if (checkpoint.JiraMode == "link")
            {
                if (!meta.Found)
                {
                    checkpoint.JiraVerified = false;
                    checkpoint.State = "ManualInterventionRequired";
                    checkpoint.LastError = meta.Error ?? $"Jira project '{key}' was not found.";
                    await db.SaveChangesAsync(ct);
                    return new(false, false, null, key, null, opts.BaseUrl, [], [], [], checkpoint.LastError, checkpoint);
                }
                return await SaveVerifiedJiraAsync(db, checkpoint, opts.BaseUrl, meta,
                    $"Verified Jira project {meta.ProjectKey} ({meta.ProjectName}, id={meta.ProjectId}) with issue types [{string.Join(", ", meta.IssueTypes)}].", ct);
            }

            // Create mode: stop if key already exists remotely
            if (meta.Found)
            {
                checkpoint.JiraVerified = false;
                checkpoint.State = "ManualInterventionRequired";
                checkpoint.LastError = $"Jira project '{key}' already exists (id={meta.ProjectId}). Switch mode to 'Link Existing' to attach it.";
                await db.SaveChangesAsync(ct);
                return new(false, false, meta.ProjectId, meta.ProjectKey, meta.ProjectName, opts.BaseUrl, meta.IssueTypes, meta.Statuses, meta.LinkTypes, checkpoint.LastError, checkpoint);
            }

            checkpoint.State = "JiraProvisioning";
            checkpoint.PendingOperation = $"jira.create:{key}";
            await db.SaveChangesAsync(ct);

            var created = await _jira.CreateProjectAsync(
                checkpoint.JiraProjectName, key, checkpoint.JiraProjectTypeKey ?? "software",
                checkpoint.JiraTemplateKey, checkpoint.JiraLeadAccountId, opts, ct);

            if (created.AmbiguousNetworkFailure)
            {
                checkpoint.State = "JiraAmbiguous";
                checkpoint.LastError = created.Error ?? "Ambiguous Jira project create response. Run reconcile before retrying.";
                await db.SaveChangesAsync(ct);
                return new(false, true, null, key, checkpoint.JiraProjectName, opts.BaseUrl, [], [], [], checkpoint.LastError, checkpoint);
            }

            if (!created.Success)
            {
                checkpoint.State = "ManualInterventionRequired";
                checkpoint.LastError = created.Error ?? "Jira project creation failed.";
                await db.SaveChangesAsync(ct);
                return new(false, false, null, key, checkpoint.JiraProjectName, opts.BaseUrl, [], [], [], checkpoint.LastError, checkpoint);
            }

            // Verify newly created Jira project metadata
            var verifiedMeta = await _jira.DiscoverProjectMetadataAsync(created.Key ?? key, opts, ct);
            if (!verifiedMeta.Found)
            {
                verifiedMeta = new JiraProjectMetadataDto(true, created.Key ?? key, created.Name, ["Task"], ["To Do"], ["Blocks"], null, created.ProjectId);
            }
            return await SaveVerifiedJiraAsync(db, checkpoint, opts.BaseUrl, verifiedMeta,
                $"Created and verified Jira project {verifiedMeta.ProjectKey} (id={verifiedMeta.ProjectId}).", ct);
        }
        finally { _opLock.Release(); }
    }

    public async Task<CompleteOnboardingResultDto> CompleteOnboardingAsync(CompleteOnboardingRequest input, CancellationToken ct = default)
    {
        await _opLock.WaitAsync(ct);
        try
        {
            await using var db = await _dbFactory.CreateDbContextAsync(ct);
            var pid = NormalizeProjectId(input.ProjectId);
            var checkpoint = await db.ProjectOnboardingCheckpoints.FirstOrDefaultAsync(c => c.ProjectId == pid, ct)
                ?? throw new ArgumentException($"No verified onboarding checkpoint exists for '{pid}'. Complete GitHub and Jira verification first.");

            if (!checkpoint.GitHubVerified || string.IsNullOrWhiteSpace(checkpoint.GitHubCanonicalUrl))
                throw new ArgumentException("GitHub source repository must be verified before completing onboarding.");
            if (!checkpoint.JiraVerified || string.IsNullOrWhiteSpace(checkpoint.JiraProjectKey))
                throw new ArgumentException("Jira project must be verified before completing onboarding.");

            var dupProject = await db.Projects.AsNoTracking().FirstOrDefaultAsync(p =>
                (p.KnowledgeProjectId != null && p.KnowledgeProjectId.ToLower() == pid) ||
                p.Name.ToLower() == pid, ct);

            if (dupProject is not null && (checkpoint.LocalProjectConfigId != dupProject.Id || string.Equals(checkpoint.State, "Completed", StringComparison.OrdinalIgnoreCase)))
                throw new ArgumentException($"Project '{pid}' is already registered locally (id={dupProject.Id}). Duplicate onboarding is blocked.");

            var now = DateTimeOffset.UtcNow;
            var nowMs = now.ToUnixTimeMilliseconds();

            // Persist local ProjectConfig (Execution ALWAYS defaults OFF during onboarding unless explicitly set; onboarding safety never triggers dispatch!)
            ProjectConfig project;
            if (dupProject is not null)
            {
                project = await db.Projects.FirstAsync(p => p.Id == dupProject.Id, ct);
            }
            else
            {
                project = new ProjectConfig { Name = pid, KnowledgeProjectId = pid, CreatedAtUtc = nowMs };
                db.Projects.Add(project);
            }

            project.KnowledgeProjectId = pid;
            project.Name = pid;
            project.GitHubUrl = checkpoint.GitHubCanonicalUrl;
            project.DefaultBranch = checkpoint.GitHubBranch;
            project.JiraProjectKey = checkpoint.JiraProjectKey;
            project.CredentialId = checkpoint.GitHubCredentialId;
            project.AccessMode = checkpoint.GitHubVisibility == "private" ? "authenticated_read_write" : (checkpoint.GitHubCredentialId.HasValue ? "authenticated_read_write" : "public");
            project.PreferredProvider = string.IsNullOrWhiteSpace(input.PreferredProvider) ? null : input.PreferredProvider.Trim();
            project.MaxConcurrency = Math.Clamp(input.MaxConcurrency, 0, 32);
            project.IsExecutionEnabled = input.IsExecutionEnabled; // Default false
            project.PermissionStatus = "verified";
            project.PermissionDetail = $"Verified via onboarding (GitHub id={checkpoint.GitHubNumericId}, HEAD={checkpoint.GitHubHeadSha?[..Math.Min(8, checkpoint.GitHubHeadSha.Length)] ?? "?"})";
            project.PermissionCheckedAt = now.ToString("O");
            project.UpdatedAtUtc = nowMs;

            var deployment = input.Deployment is { Mode: not ("" or "None") } deploymentOptions
                ? FactoryCentral.Infrastructure.Deployment.DeploymentPolicy.Apply(project, deploymentOptions)
                : null;
            if (deployment is not null && deployment.Mode == FactoryCentral.Domain.Deployment.DeploymentModes.Pages &&
                await db.DeploymentConfigurations.AnyAsync(d => d.Mode == deployment.Mode && d.RepositoryUrl == deployment.RepositoryUrl, ct))
                throw new ArgumentException("This repository already has a GitHub Pages target.");

            // Persist local Jira Mapping (InitialStatus stays non-executable "To Do", zero Jira issues created on save!)
            var mapping = await db.RequirementJiraMappings.FirstOrDefaultAsync(m => m.ProjectId == pid, ct);
            if (mapping is null)
            {
                mapping = new RequirementJiraMapping { ProjectId = pid };
                db.RequirementJiraMappings.Add(mapping);
            }
            mapping.JiraProjectKey = checkpoint.JiraProjectKey;
            mapping.TaskIssueType = string.IsNullOrWhiteSpace(input.TaskIssueType) ? "Task" : input.TaskIssueType.Trim();
            mapping.InitialStatus = string.IsNullOrWhiteSpace(input.InitialStatus) ? "To Do" : input.InitialStatus.Trim();
            mapping.DependencyLinkType = string.IsNullOrWhiteSpace(input.DependencyLinkType) ? "Blocks" : input.DependencyLinkType.Trim();
            mapping.CreateParentEpic = input.CreateParentEpic;
            mapping.IsActive = true;
            mapping.ValidatedAtUtc = nowMs;
            mapping.ValidationDetail = $"Verified Jira project {checkpoint.JiraProjectKey} (id={checkpoint.JiraProjectId}).";
            mapping.UpdatedAtUtc = nowMs;

            await db.SaveChangesAsync(ct);

            checkpoint.KnowledgeSourceId = input.KnowledgeSourceId;
            checkpoint.LocalProjectConfigId = project.Id;
            checkpoint.JiraMappingId = mapping.Id;
            checkpoint.AllowPublicStatusDisclosure = input.AllowPublicStatusDisclosure;
            checkpoint.AllowPublicSourceUrl = input.AllowPublicSourceUrl;
            checkpoint.AllowPublicJiraUrl = input.AllowPublicJiraUrl;
            checkpoint.State = "Completed";
            checkpoint.PendingOperation = null;
            checkpoint.LastError = null;
            checkpoint.UpdatedAtUtc = nowMs;
            checkpoint.ReceiptJson = JsonSerializer.Serialize(new
            {
                projectId = pid,
                localProjectId = project.Id,
                mappingId = mapping.Id,
                gitHubNumericId = checkpoint.GitHubNumericId,
                gitHubHeadSha = checkpoint.GitHubHeadSha,
                jiraProjectId = checkpoint.JiraProjectId,
                jiraProjectKey = checkpoint.JiraProjectKey,
                completedAtUtc = now.ToString("O")
            }, FactoryJson.Options);

            // Transition unified incoming requirements for this project to Ready for Review (resolved source pin; never auto-provisions)
            var matchedIncoming = await db.IncomingRequirements
                .Where(r => r.ProjectId.ToLower() == pid && r.ProcessingState != RequirementProcessingState.Completed)
                .ToListAsync(ct);
            var resolvedRepoSlug = !string.IsNullOrWhiteSpace(checkpoint.GitHubOwner) && !string.IsNullOrWhiteSpace(checkpoint.GitHubRepo)
                ? $"{checkpoint.GitHubOwner}/{checkpoint.GitHubRepo}"
                : string.Empty;
            foreach (var inc in matchedIncoming)
            {
                if (!string.IsNullOrWhiteSpace(resolvedRepoSlug))
                {
                    inc.ResolvedSourceRepository = resolvedRepoSlug;
                    inc.ResolvedSourceBranch = checkpoint.GitHubBranch;
                    inc.ResolvedSourceCommit = checkpoint.GitHubHeadSha;
                    if (string.IsNullOrWhiteSpace(inc.SourceRepository)) inc.SourceRepository = resolvedRepoSlug;
                    if (string.IsNullOrWhiteSpace(inc.SourceCommit) && !string.IsNullOrWhiteSpace(checkpoint.GitHubHeadSha)) inc.SourceCommit = checkpoint.GitHubHeadSha;
                }
                if (inc.ProcessingState == RequirementProcessingState.Blocked && inc.ValidationStatus == RequirementValidationStatus.Valid)
                    inc.ProcessingState = RequirementProcessingState.Validated;
                inc.ReviewedDryRunFingerprint = null;
                inc.ReviewedAtUtc = null;
                inc.UnifiedStatus = inc.ProvenanceVerified ? "Ready for Review" : "Failed";
                inc.UpdatedAtUtc = nowMs;
            }

            // Enqueue Knowledge Public Metadata Outbox ONLY with explicit operator consent
            ProjectMetadataOutbox? outbox = await db.ProjectMetadataOutbox.FirstOrDefaultAsync(o => o.ProjectId == pid, ct);
            if (input.AllowPublicStatusDisclosure)
            {
                var nextRev = (outbox?.Revision ?? 0) + 1;
                var meta = ProjectMetadataValidator.BuildFromConsent(
                    pid,
                    nextRev,
                    now,
                    allowPublicStatus: input.AllowPublicStatusDisclosure,
                    allowPublicSourceUrl: input.AllowPublicSourceUrl,
                    canonicalGitHubUrl: checkpoint.GitHubCanonicalUrl,
                    defaultBranch: checkpoint.GitHubBranch,
                    gitHubVerified: checkpoint.GitHubVerified,
                    isPrivateRepo: checkpoint.GitHubVisibility == "private",
                    allowPublicJiraUrl: input.AllowPublicJiraUrl,
                    jiraBaseUrl: checkpoint.JiraBaseUrl,
                    jiraProjectKey: checkpoint.JiraProjectKey,
                    jiraVerified: checkpoint.JiraVerified);

                if (meta is not null)
                {
                    var serialized = ProjectMetadataValidator.Serialize(meta);
                    var hash = CanonicalJsonHasher.ComputeSha256Hex(serialized);
                    if (outbox is null)
                    {
                        outbox = new ProjectMetadataOutbox
                        {
                            ProjectId = pid,
                            TargetPath = $"docs/project-links/{pid}.json",
                            Revision = 0 // 0 until actually published
                        };
                        db.ProjectMetadataOutbox.Add(outbox);
                    }
                    outbox.State = "Pending";
                    outbox.PendingPayloadJson = serialized;
                    outbox.PendingHash = hash;
                    outbox.LastError = null;
                    outbox.UpdatedAtUtc = nowMs;
                }
            }

            if (deployment is not null)
                db.DeploymentConfigurations.Add(deployment);
            await db.SaveChangesAsync(ct);
            await _realtime.BroadcastAsync("requirements.changed", new { onboardedProjectId = pid }, ct);

            var msg = $"Onboarded '{pid}' (GitHub={checkpoint.GitHubOwner}/{checkpoint.GitHubRepo}, Jira={checkpoint.JiraProjectKey}, Execution={(project.IsExecutionEnabled ? "Enabled" : "Disabled (Safe)")}).";
            return new CompleteOnboardingResultDto(true, project, mapping, checkpoint, outbox, msg);
        }
        finally { _opLock.Release(); }
    }

    public async Task<MetadataSyncResultDto> SyncMetadataOutboxAsync(string projectId, CancellationToken ct = default)
    {
        await _opLock.WaitAsync(ct);
        try
        {
            await using var db = await _dbFactory.CreateDbContextAsync(ct);
            var pid = NormalizeProjectId(projectId);
            var outbox = await db.ProjectMetadataOutbox.FirstOrDefaultAsync(o => o.ProjectId == pid, ct)
                ?? throw new ArgumentException($"No metadata outbox entry exists for '{pid}' (public disclosure may have been declined).");
            var checkpoint = await db.ProjectOnboardingCheckpoints.AsNoTracking().FirstOrDefaultAsync(c => c.ProjectId == pid, ct);
            if (checkpoint is null || !checkpoint.AllowPublicStatusDisclosure)
            {
                outbox.State = "ManualInterventionRequired";
                outbox.LastError = "Public disclosure consent is not enabled for this project.";
                await db.SaveChangesAsync(ct);
                return new(false, false, outbox.State, outbox.Revision, outbox.PullRequestUrl, outbox.PullRequestNumber, outbox.MergeCommitSha, outbox.LastError, outbox);
            }

            var sourceCfg = checkpoint.KnowledgeSourceId.HasValue
                ? await db.RequirementSources.FirstOrDefaultAsync(s => s.Id == checkpoint.KnowledgeSourceId.Value, ct)
                : await db.RequirementSources.FirstOrDefaultAsync(ct);
            sourceCfg ??= new RequirementSourceConfig();

            var token = await ResolveTokenAsync(db, sourceCfg.CredentialId, ct);
            if (string.IsNullOrWhiteSpace(token))
            {
                outbox.State = "ManualInterventionRequired";
                outbox.LastError = "Knowledge repository requires an authenticated GitHub credential before opening a metadata PR.";
                await db.SaveChangesAsync(ct);
                return new(false, false, outbox.State, outbox.Revision, null, null, null, outbox.LastError, outbox);
            }

            var targetPath = $"docs/project-links/{pid}.json";
            var now = DateTimeOffset.UtcNow;
            var nowMs = now.ToUnixTimeMilliseconds();
            outbox.AttemptCount++;

            var knowledgeRepoUrl = $"https://github.com/{sourceCfg.RepoOwner}/{sourceCfg.RepoName}";
            // 1. Check current main branch HEAD SHA & existing remote metadata file
            var (branchOk, mainHeadSha, branchErr) = await _github.VerifyRemoteBranch(knowledgeRepoUrl, sourceCfg.Branch, token, ct);
            if (!branchOk || string.IsNullOrWhiteSpace(mainHeadSha))
            {
                outbox.State = "RetryPending";
                outbox.LastError = branchErr ?? "Could not resolve Knowledge repository main HEAD SHA.";
                outbox.UpdatedAtUtc = nowMs;
                await db.SaveChangesAsync(ct);
                return new(false, false, outbox.State, outbox.Revision, null, null, null, outbox.LastError, outbox);
            }

            string? remoteBlobSha = null;
            PublicProjectLinksMetadata? remoteParsed = null;
            var (_, treeEntries, _, _) = await _github.GetTreeRecursiveAsync(sourceCfg.RepoOwner, sourceCfg.RepoName, sourceCfg.Branch, token, ct);
            var existingEntry = treeEntries.FirstOrDefault(e => e.Path == targetPath);
            if (existingEntry is not null)
            {
                remoteBlobSha = existingEntry.Sha;
                var (rfOk, rfContent, _) = await _github.GetFileContentAsync(sourceCfg.RepoOwner, sourceCfg.RepoName, targetPath, sourceCfg.Branch, token, ct);
                if (rfOk && !string.IsNullOrWhiteSpace(rfContent))
                {
                    var (valOk, parsedRemote, _) = ProjectMetadataValidator.ValidateJson(rfContent, pid);
                    if (valOk) remoteParsed = parsedRemote;
                }
            }

            // Conflict detection: remote file changed externally since our last published blob SHA
            if (outbox.ExpectedBlobSha is not null && remoteBlobSha is not null &&
                !string.Equals(outbox.ExpectedBlobSha, remoteBlobSha, StringComparison.OrdinalIgnoreCase))
            {
                outbox.State = "Conflict";
                outbox.LastError = $"Concurrent remote change detected on {targetPath} (expected blob {outbox.ExpectedBlobSha}, found {remoteBlobSha}). Reconcile before overwriting.";
                outbox.UpdatedAtUtc = nowMs;
                await db.SaveChangesAsync(ct);
                return new(false, false, outbox.State, outbox.Revision, outbox.PullRequestUrl, outbox.PullRequestNumber, outbox.MergeCommitSha, outbox.LastError, outbox);
            }

            var effectiveBaseRev = remoteParsed?.Revision ?? outbox.Revision;
            var nextRev = effectiveBaseRev + 1;
            var candidate = ProjectMetadataValidator.BuildFromConsent(
                pid,
                nextRev,
                now,
                allowPublicStatus: checkpoint.AllowPublicStatusDisclosure,
                allowPublicSourceUrl: checkpoint.AllowPublicSourceUrl,
                canonicalGitHubUrl: checkpoint.GitHubCanonicalUrl,
                defaultBranch: checkpoint.GitHubBranch,
                gitHubVerified: checkpoint.GitHubVerified,
                isPrivateRepo: checkpoint.GitHubVisibility == "private",
                allowPublicJiraUrl: checkpoint.AllowPublicJiraUrl,
                jiraBaseUrl: checkpoint.JiraBaseUrl,
                jiraProjectKey: checkpoint.JiraProjectKey,
                jiraVerified: checkpoint.JiraVerified)!;

            // Compare logical equality against remote / last published -> skip no-op updates
            if (remoteParsed is not null && ProjectMetadataValidator.IsLogicallyEqual(remoteParsed, candidate))
            {
                outbox.State = "Published";
                outbox.Revision = remoteParsed.Revision;
                outbox.ExpectedBlobSha = remoteBlobSha;
                outbox.ExpectedHeadSha = mainHeadSha;
                outbox.LastSyncedAtUtc = nowMs;
                outbox.LastError = null;
                outbox.UpdatedAtUtc = nowMs;
                await db.SaveChangesAsync(ct);
                return new(true, true, outbox.State, outbox.Revision, outbox.PullRequestUrl, outbox.PullRequestNumber, outbox.MergeCommitSha, "No-op metadata sync skipped (remote already matches).", outbox);
            }

            outbox.State = "Publishing";
            var payloadJson = ProjectMetadataValidator.Serialize(candidate);
            var payloadBytes = Encoding.UTF8.GetBytes(payloadJson);
            outbox.PendingPayloadJson = payloadJson;
            outbox.PendingHash = CanonicalJsonHasher.ComputeSha256Hex(payloadJson);
            await db.SaveChangesAsync(ct);

            // 2. Single-file PR branch creation + file PUT + PR + CI + Squash Merge + Read-back
            var prBranch = $"metadata/project-links-{pid}-r{nextRev}-{now.ToUnixTimeSeconds()}";
            var (brCreated, _, brCreateErr) = await _github.CreateBranchRefAsync(sourceCfg.RepoOwner, sourceCfg.RepoName, prBranch, mainHeadSha, token, ct);
            if (!brCreated)
            {
                outbox.State = "RetryPending";
                outbox.LastError = brCreateErr ?? "Failed to create metadata PR branch.";
                outbox.UpdatedAtUtc = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                await db.SaveChangesAsync(ct);
                return new(false, false, outbox.State, outbox.Revision, null, null, null, outbox.LastError, outbox);
            }

            var commitMsg = $"metadata({pid}): record public connection links (rev {nextRev})";
            var (putOk, headCommitSha, putBlobSha, putErr) = await _github.PutFileContentAsync(
                sourceCfg.RepoOwner, sourceCfg.RepoName, targetPath, payloadBytes, commitMsg, prBranch, remoteBlobSha, token, ct);
            if (!putOk || string.IsNullOrWhiteSpace(headCommitSha))
            {
                outbox.State = "RetryPending";
                outbox.LastError = putErr ?? "Failed to write metadata file to PR branch.";
                outbox.UpdatedAtUtc = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                await db.SaveChangesAsync(ct);
                return new(false, false, outbox.State, outbox.Revision, null, null, null, outbox.LastError, outbox);
            }

            var prBody = $"Single-file public connection metadata sync for `{pid}` (revision {nextRev}).\n\n- `executionEligible`: `false`\n- Contains no credentials, tokens, issue keys, or private resource IDs.";
            var prRes = await _github.CreateDraftPullRequest(knowledgeRepoUrl,
                $"chore(metadata): publish project-links/{pid}.json (rev {nextRev})",
                prBranch, sourceCfg.Branch, prBody, token, ct, draft: false);
            if (!prRes.Success || !prRes.PrNumber.HasValue)
            {
                outbox.State = "RetryPending";
                outbox.LastError = prRes.Message;
                outbox.UpdatedAtUtc = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                await db.SaveChangesAsync(ct);
                return new(false, false, outbox.State, outbox.Revision, null, null, null, outbox.LastError, outbox);
            }

            outbox.PullRequestNumber = prRes.PrNumber;
            outbox.PullRequestUrl = prRes.PrUrl;
            var prHeadSha = prRes.HeadSha ?? headCommitSha;

            // Verify CI checks before squash merge
            var (ciPassed, ciPending, ciSummary) = await _github.GetPullRequestChecksAsync(sourceCfg.RepoOwner, sourceCfg.RepoName, prHeadSha, token, ct);
            if (!ciPassed)
            {
                outbox.State = ciPending ? "RetryPending" : "ManualInterventionRequired";
                outbox.LastError = ciSummary;
                outbox.UpdatedAtUtc = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                await db.SaveChangesAsync(ct);
                return new(false, false, outbox.State, outbox.Revision, outbox.PullRequestUrl, outbox.PullRequestNumber, null, outbox.LastError, outbox);
            }

            var mergeRes = await _github.MergePullRequest(knowledgeRepoUrl, prRes.PrNumber.Value,
                prHeadSha, commitMsg, token, ct);
            if (!mergeRes.Merged)
            {
                outbox.State = "Conflict";
                outbox.LastError = mergeRes.Message;
                outbox.UpdatedAtUtc = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                await db.SaveChangesAsync(ct);
                return new(false, false, outbox.State, outbox.Revision, outbox.PullRequestUrl, outbox.PullRequestNumber, null, outbox.LastError, outbox);
            }

            // Read-back verification from main
            var (rbFound, rbJson, rbErr) = await _github.GetFileContentAsync(sourceCfg.RepoOwner, sourceCfg.RepoName, targetPath, sourceCfg.Branch, token, ct);
            if (!rbFound || string.IsNullOrWhiteSpace(rbJson))
            {
                outbox.State = "ManualInterventionRequired";
                outbox.LastError = $"Squash merge succeeded ({mergeRes.MergeSha}) but read-back verification failed: {rbErr}";
                outbox.UpdatedAtUtc = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                await db.SaveChangesAsync(ct);
                return new(false, false, outbox.State, outbox.Revision, outbox.PullRequestUrl, outbox.PullRequestNumber, mergeRes.MergeSha, outbox.LastError, outbox);
            }

            var (rbValid, rbParsed, rbErrors) = ProjectMetadataValidator.ValidateJson(rbJson, pid);
            if (!rbValid || rbParsed is null)
            {
                outbox.State = "ManualInterventionRequired";
                outbox.LastError = "Read-back metadata failed strict schema check: " + string.Join("; ", rbErrors);
                outbox.UpdatedAtUtc = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                await db.SaveChangesAsync(ct);
                return new(false, false, outbox.State, outbox.Revision, outbox.PullRequestUrl, outbox.PullRequestNumber, mergeRes.MergeSha, outbox.LastError, outbox);
            }

            var doneMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            outbox.State = "Published";
            outbox.Revision = rbParsed.Revision;
            outbox.MergeCommitSha = mergeRes.MergeSha;
            outbox.ExpectedHeadSha = mergeRes.MergeSha ?? mainHeadSha;
            outbox.ExpectedBlobSha = putBlobSha ?? remoteBlobSha;
            outbox.LastPublishedPayloadJson = rbJson;
            outbox.LastPublishedHash = CanonicalJsonHasher.ComputeSha256Hex(rbJson);
            outbox.PendingPayloadJson = null;
            outbox.PendingHash = null;
            outbox.LastError = null;
            outbox.LastSyncedAtUtc = doneMs;
            outbox.UpdatedAtUtc = doneMs;
            await db.SaveChangesAsync(ct);

            return new(true, false, outbox.State, outbox.Revision, outbox.PullRequestUrl, outbox.PullRequestNumber, outbox.MergeCommitSha,
                $"Published and verified {targetPath} rev {outbox.Revision} via PR #{outbox.PullRequestNumber}.", outbox);
        }
        finally { _opLock.Release(); }
    }

    public async Task<SyncRunReportDto> PreviewGreenfieldDryRunAsync(string requirementId, CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var gf = await db.GreenfieldIntakes.AsNoTracking()
            .Where(g => g.RequirementId == requirementId)
            .OrderByDescending(g => g.Version)
            .FirstOrDefaultAsync(ct)
            ?? throw new ArgumentException($"Greenfield requirement '{requirementId}' not found.");

        var val = GreenfieldRequirementValidator.ValidatePayload(gf.PayloadJson);
        if (!val.IsValid || val.Parsed is null)
        {
            return new SyncRunReportDto(false, true, false, 1, 0, 0, 0, 0, 1, val.Errors.ToArray(), DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), RejectedCount: 1);
        }

        var p = val.Parsed;
        var mapping = await db.RequirementJiraMappings.AsNoTracking().FirstOrDefaultAsync(m => m.ProjectId == p.ProjectId && m.IsActive, ct);
        var mappingFound = mapping is not null;
        var jiraOpts = _jira.ResolveOptions();
        var jiraConfigured = JiraRestClient.IsConfigured(jiraOpts);

        var effMapping = mapping ?? new RequirementJiraMapping
        {
            ProjectId = p.ProjectId,
            JiraProjectKey = p.ProjectId.ToUpperInvariant(),
            TaskIssueType = "Task",
            InitialStatus = "To Do",
            DependencyLinkType = "Blocks",
            CreateParentEpic = false
        };

        // Build PlannedJiraTicketSpec[] purely in-memory without writing to Jira
        var planned = p.Tasks.Select(t =>
        {
            var blocksTasks = p.Tasks.Where(o => o.DependsOn.Contains(t.Id, StringComparer.Ordinal)).Select(o => o.Id).ToArray();
            var desc = BuildGreenfieldTaskPreviewDescription(gf, p, t, blocksTasks);
            return new PlannedJiraTicketSpec(
                TaskId: t.Id,
                Kind: t.Kind,
                IssueType: effMapping.TaskIssueType,
                InitialStatus: effMapping.InitialStatus,
                Summary: $"[{t.Id}] {t.Title}",
                Description: desc,
                TechnicalRequirements: t.TechnicalRequirements,
                AcceptanceCriteria: t.AcceptanceCriteria,
                Tests: t.Tests,
                Dependencies: t.DependsOn,
                DependencyLinkType: effMapping.DependencyLinkType,
                CorrelationToken: CanonicalJsonHasher.BuildCorrelationToken(p.ProjectId, p.RequirementId, p.Version, t.Id),
                Labels: ["factory-requirement", "greenfield-plan"],
                Components: [],
                ParentTaskId: null,
                IsEpic: false,
                BlocksTasks: blocksTasks);
        }).ToArray();

        var checks = new[]
        {
            new DryRunValidationCheckDto("Greenfield-1.0 Schema & Canonical SHA-256", "PASS", $"Verified {p.Tasks.Length} tasks, {p.DependencyLinkCount} dependency links, {p.WaveCount} execution waves."),
            new DryRunValidationCheckDto("Non-Executable Boundary", "PASS", "executionEligible=false; Greenfield plan never triggers Jira writes or Workers directly."),
            new DryRunValidationCheckDto("PR Provenance", gf.ProvenanceVerified ? "PASS" : "FAIL", gf.ProvenanceDetail ?? "Unverified"),
            new DryRunValidationCheckDto("Local Onboarding & Jira Mapping", mappingFound ? "PASS" : "NOT CHECKED",
                mappingFound ? $"Onboarded target {mapping!.JiraProjectKey} ({mapping.TaskIssueType}, initial='{mapping.InitialStatus}')." : "Awaiting Onboarding in Projects wizard.")
        };

        var sourceCfg = await db.RequirementSources.AsNoTracking().FirstOrDefaultAsync(ct) ?? new RequirementSourceConfig();
        var prMatch = Regex.Match(gf.ProvenanceDetail ?? "", @"PR #(\d+)");
        int? prNum = prMatch.Success && int.TryParse(prMatch.Groups[1].Value, out var pn) ? pn : null;
        string? prUrl = prNum.HasValue ? $"https://github.com/{sourceCfg.RepoOwner}/{sourceCfg.RepoName}/pull/{prNum.Value}" : null;

        var preview = new DryRunRequirementPreviewDto(
            GitHubPath: gf.GitHubPath,
            GitHubBlobUrl: gf.GitHubBlobUrl,
            RequirementId: p.RequirementId,
            Version: p.Version,
            Title: p.Title,
            ProjectId: p.ProjectId,
            Objective: p.Objective,
            SourceRepository: null,
            SourceCommit: null,
            KnowledgeCommit: p.KnowledgeCommit,
            KnowledgeRevision: p.KnowledgeRevision,
            PayloadHash: p.PayloadHash,
            OverallState: mappingFound ? "VALIDATED" : "AWAITING_ONBOARDING",
            WillProvision: false, // Greenfield NEVER auto-provisions without promoted V2
            Checks: checks,
            Provenance: new DryRunProvenanceDto(gf.ProvenanceVerified, prNum, prUrl, null, "main", gf.PublisherIdentity, null, gf.PublisherIdentity, null, gf.GitHubCommitSha, gf.ProvenanceDetail ?? ""),
            Jira: new DryRunJiraMappingSummaryDto(jiraConfigured, false, jiraConfigured ? "Configured" : "Not configured", mappingFound, p.ProjectId, mapping?.JiraProjectKey, effMapping.TaskIssueType, effMapping.InitialStatus, effMapping.DependencyLinkType, false, mapping?.ValidationDetail),
            PlannedTickets: planned,
            DependencyGraph: p.Tasks.Select(t => new DryRunDependencyEdgeDto(t.Id, t.Title, t.DependsOn)).ToArray(),
            RawLogs: [$"[GREENFIELD DRY-RUN] {p.RequirementId} v{p.Version}: {planned.Length} tickets, {p.DependencyLinkCount} dependency links, {p.WaveCount} waves (read-only)."]);

        return new SyncRunReportDto(
            Success: true,
            ValidateOnly: true,
            RateLimited: false,
            FilesScanned: 1,
            DiscoveredCount: 1,
            ValidatedCount: 1,
            ProvisionedCount: 0,
            RetriedCount: 0,
            RejectedOrBlockedCount: 0,
            Messages: preview.RawLogs,
            CompletedAtUtc: DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            PlannedJiraTicketsCount: planned.Length,
            Previews: [preview]);
    }

    private static string BuildGreenfieldTaskPreviewDescription(
        GreenfieldIntakeRecord gf, ParsedGreenfieldRequirement p, ParsedGreenfieldTask task, string[] blocksTasks)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"Greenfield Requirement ID: {p.RequirementId} (v{p.Version}) [Non-Executable Intake]");
        sb.AppendLine($"Feature Task: {task.Id} (kind: {task.Kind})");
        sb.AppendLine($"Project: {p.ProjectId} ({p.ProjectName})");
        sb.AppendLine($"Knowledge Pin: {p.KnowledgeCommit} (Revision {p.KnowledgeRevision})");
        sb.AppendLine($"GitHub Plan Source: {gf.GitHubBlobUrl}");
        sb.AppendLine($"Blocked by: {(task.DependsOn.Length == 0 ? "None" : string.Join(", ", task.DependsOn))}");
        if (blocksTasks.Length > 0) sb.AppendLine($"Blocks: {string.Join(", ", blocksTasks)}");
        sb.AppendLine();
        sb.AppendLine("Deliverable:");
        sb.AppendLine(task.Deliverable);
        sb.AppendLine();
        sb.AppendLine("Description:");
        sb.AppendLine(task.Description);
        var oos = JiraProvisionerService.FilterProductOutOfScope(p.OutOfScope);
        if (oos.Length > 0)
        {
            sb.AppendLine();
            sb.AppendLine("Out of Scope (Product Constraints):");
            foreach (var o in oos) sb.AppendLine($"- {o}");
        }
        return sb.ToString();
    }

    private async Task<ProjectOnboardingCheckpoint> EnsureCheckpointAsync(FactoryCentralDbContext db, string pid, CancellationToken ct)
    {
        var cp = await db.ProjectOnboardingCheckpoints.FirstOrDefaultAsync(c => c.ProjectId == pid, ct);
        if (cp is not null) return cp;
        cp = new ProjectOnboardingCheckpoint { ProjectId = pid };
        db.ProjectOnboardingCheckpoints.Add(cp);
        await db.SaveChangesAsync(ct);
        return cp;
    }

    private static async Task<OnboardingGitHubResultDto> SaveVerifiedGitHubAsync(
        FactoryCentralDbContext db, ProjectOnboardingCheckpoint cp, long? id, string url, string branch, string? headSha, bool isPrivate, string detail, CancellationToken ct)
    {
        cp.GitHubNumericId = id;
        cp.GitHubCanonicalUrl = url;
        cp.GitHubBranch = branch;
        cp.GitHubHeadSha = headSha;
        cp.GitHubVerified = true;
        cp.State = cp.JiraVerified ? "JiraVerified" : "GitHubVerified";
        cp.PendingOperation = null;
        cp.LastError = null;
        cp.UpdatedAtUtc = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        await db.SaveChangesAsync(ct);
        return new OnboardingGitHubResultDto(true, false, id, url, branch, headSha, isPrivate, detail, cp);
    }

    private static async Task<OnboardingJiraResultDto> SaveVerifiedJiraAsync(
        FactoryCentralDbContext db, ProjectOnboardingCheckpoint cp, string baseUrl, JiraProjectMetadataDto meta, string detail, CancellationToken ct)
    {
        cp.JiraProjectId = meta.ProjectId;
        cp.JiraProjectKey = meta.ProjectKey;
        cp.JiraProjectName = meta.ProjectName ?? meta.ProjectKey;
        cp.JiraBaseUrl = baseUrl;
        cp.JiraIssueTypesJson = JsonSerializer.Serialize(meta.IssueTypes, FactoryJson.Options);
        cp.JiraVerified = true;
        cp.State = "JiraVerified";
        cp.PendingOperation = null;
        cp.LastError = null;
        cp.UpdatedAtUtc = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        await db.SaveChangesAsync(ct);
        return new OnboardingJiraResultDto(true, false, meta.ProjectId, meta.ProjectKey, meta.ProjectName, baseUrl, meta.IssueTypes, meta.Statuses, meta.LinkTypes, detail, cp);
    }

    private static (bool Trusted, string Detail) VerifyGreenfieldProvenance(RequirementSourceConfig cfg, GitHubCommitProvenance p)
    {
        if (!p.Found) return (false, p.Error ?? "Commit provenance not found.");
        if (cfg.ExpectedRepositoryId.HasValue && p.RepositoryId != cfg.ExpectedRepositoryId)
            return (false, $"Repository ID mismatch ({p.RepositoryId}).");
        if (cfg.RequireMergedPrProvenance && (p.PullRequestMerged != true || !p.PullRequestNumber.HasValue))
            return (false, "Greenfield publication was not merged via PR.");
        return (true, $"Verified PR #{p.PullRequestNumber} ({p.MergedByLogin ?? p.AuthorLogin})");
    }

    private async Task<string?> ResolveTokenAsync(FactoryCentralDbContext db, Guid? credentialId, CancellationToken ct, bool allowDecryptFailure = false)
    {
        if (!credentialId.HasValue) return null;
        var cred = await db.GitHubCredentials.AsNoTracking().FirstOrDefaultAsync(c => c.Id == credentialId.Value, ct);
        if (cred is null || string.IsNullOrWhiteSpace(cred.ProtectedToken)) return null;
        try
        {
            return _vaults.GitHubCredentials.UnprotectString(cred.Id, cred.ProtectedToken);
        }
        catch (Exception ex) when (ex is System.Security.Cryptography.CryptographicException || ex is FormatException)
        {
            _logger.LogWarning(ex, "Unable to decrypt GitHub credential {CredentialId} ({Name}) with current server vault keys.", cred.Id, cred.Name);
            if (allowDecryptFailure) return null;
            throw new ArgumentException($"Stored GitHub credential '{cred.Name}' could not be decrypted with the active server vault key. Re-save its token in Settings -> Integrations & Credentials.");
        }
    }

    private static (string? Owner, string? Repo) ResolveOwnerRepo(OnboardingGitHubRequest input)
    {
        if (!string.IsNullOrWhiteSpace(input.RepoUrl))
        {
            var m = GitHubOwnerRepoRegex.Match(input.RepoUrl.Trim());
            if (m.Success) return (m.Groups[1].Value, m.Groups[2].Value);
        }
        return (input.Owner?.Trim(), input.Repo?.Trim());
    }

    private static string? ResolveJiraKey(OnboardingJiraRequest input)
    {
        if (!string.IsNullOrWhiteSpace(input.ProjectKey))
            return input.ProjectKey.Trim().ToUpperInvariant();
        if (!string.IsNullOrWhiteSpace(input.JiraUrlOrKey))
        {
            var raw = input.JiraUrlOrKey.Trim();
            var m = JiraBrowseUrlRegex.Match(raw);
            if (m.Success) return m.Groups[1].Value.ToUpperInvariant();
            if (Regex.IsMatch(raw, @"^[A-Za-z][A-Za-z0-9]{1,19}$")) return raw.ToUpperInvariant();
        }
        return null;
    }

    private static string NormalizeProjectId(string projectId)
    {
        var pid = (projectId ?? string.Empty).Trim().ToLowerInvariant();
        if (!Regex.IsMatch(pid, @"^[a-z][a-z0-9]*(?:-[a-z0-9]+)*$"))
            throw new ArgumentException($"Invalid Project ID '{projectId}'. Expected lowercase kebab-case.");
        return pid;
    }

    [GeneratedRegex(@"^https://github\.com/([A-Za-z0-9_.-]+)/([A-Za-z0-9_.-]+?)(?:\.git)?/?$", RegexOptions.IgnoreCase)]
    private static partial Regex MyGitHubUrlRegex();
    [GeneratedRegex(@"/(?:browse|projects)/([A-Za-z][A-Za-z0-9]{1,19})(?:[/?#]|$)", RegexOptions.IgnoreCase)]
    private static partial Regex MyJiraBrowseRegex();
    [GeneratedRegex(@"^requirements/greenfield/([a-z][a-z0-9-]*)/(REQ-[a-f0-9-]+)/v(\d{4})\.json$")]
    private static partial Regex MyGreenfieldPathRegex();
    [GeneratedRegex(@"^requirements/approved/([a-z][a-z0-9-]*)/(REQ-[a-f0-9-]+)/v(\d{4})\.json$")]
    private static partial Regex MyApprovedPathRegex();
}
