using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using FactoryCentral.Application.Contracts;
using FactoryCentral.Domain.Requirements;
using FactoryCentral.Infrastructure.GitHub;
using FactoryCentral.Infrastructure.Jira;
using FactoryCentral.Infrastructure.Persistence;
using FactoryCentral.Infrastructure.Requirements;
using FactoryCentral.Infrastructure.Security;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace FactoryCentral.Infrastructure.Onboarding;

public sealed record JiraSyncTaskEntry(
    string TaskId,
    string IssueKey,
    string Status,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? PrUrl = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? MergeCommitSha = null);

public sealed record JiraSyncLinkEntry(
    string Blocks,
    string Blocked);

public sealed record JiraImplementationProgress(
    int Total,
    int Done,
    int InProgress,
    int Todo,
    int Percent);

public sealed record PublicJiraSyncSnapshot(
    string SchemaVersion,
    string ProjectId,
    string RequirementId,
    int Version,
    string PayloadHash,
    int Revision,
    string ObservedAt,
    string? JiraProjectUrl,
    JiraSyncTaskEntry[] Tasks,
    JiraSyncLinkEntry[] Links,
    string ProvisioningState,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] JiraImplementationProgress? ImplementationProgress = null);

public sealed record JiraSyncBackResultDto(
    bool Success,
    bool SkippedNoOp,
    string ProjectId,
    string RequirementId,
    int Version,
    string State,
    string ProvisioningState,
    int Revision,
    string? TargetPath,
    string? PullRequestUrl,
    int? PullRequestNumber,
    string? MergeCommitSha,
    string Detail,
    JiraSyncOutbox? Outbox = null);

public static partial class JiraSyncSnapshotValidator
{
    private static readonly JsonSerializerOptions SerializerOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.Never
    };

    private static readonly HashSet<string> AllowedStates = new(StringComparer.Ordinal)
    {
        "awaiting", "partial", "created", "failed", "complete"
    };

    private static readonly HashSet<string> AllowedStatuses = new(StringComparer.Ordinal)
    {
        "To Do", "In Progress", "Done", "Other"
    };

    public static string BuildRelativeTargetPath(string projectId, string requirementId, int version) =>
        $"docs/jira-sync/{projectId}/{requirementId}/v{version:D4}.json";

    public static string Serialize(PublicJiraSyncSnapshot snapshot) =>
        JsonSerializer.Serialize(snapshot, SerializerOptions) + "\n";

    public static string NormalizeJiraStatus(string? rawStatus)
    {
        var s = (rawStatus ?? string.Empty).Trim();
        if (s.Equals("To Do", StringComparison.OrdinalIgnoreCase) || s.Equals("ToDo", StringComparison.OrdinalIgnoreCase))
            return "To Do";
        if (s.Equals("In Progress", StringComparison.OrdinalIgnoreCase))
            return "In Progress";
        if (s.Equals("Done", StringComparison.OrdinalIgnoreCase))
            return "Done";
        return "Other";
    }

    public static string? BuildCanonicalAtlassianProjectUrl(string? baseUrl, string? projectKey)
    {
        if (string.IsNullOrWhiteSpace(baseUrl) || string.IsNullOrWhiteSpace(projectKey))
            return null;
        if (!Uri.TryCreate(baseUrl.Trim(), UriKind.Absolute, out var uri) ||
            !string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase) ||
            !uri.Host.EndsWith(".atlassian.net", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }
        var url = $"https://{uri.Host.ToLowerInvariant()}/browse/{projectKey.Trim().ToUpperInvariant()}";
        return JiraProjectUrlRegex().IsMatch(url) ? url : null;
    }

    public static (bool Valid, PublicJiraSyncSnapshot? Parsed, IReadOnlyList<string> Errors) ValidateJson(
        string json, string expectedProjectId, ParsedApprovedRequirement approved)
    {
        var errors = new List<string>();
        if (string.IsNullOrWhiteSpace(json))
        {
            errors.Add("Jira sync snapshot JSON is empty.");
            return (false, null, errors);
        }
        if (Encoding.UTF8.GetByteCount(json) > 65536)
        {
            errors.Add("Jira sync snapshot exceeds 64 KiB limit.");
            return (false, null, errors);
        }

        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                errors.Add("Snapshot must be a JSON object.");
                return (false, null, errors);
            }

            var schemaVersion = root.TryGetProperty("schemaVersion", out var svProp) ? svProp.GetString() : null;
            var isV12 = schemaVersion == "1.2";
            var expectedKeys = isV12
                ? new[]
                {
                    "schemaVersion", "projectId", "requirementId", "version", "payloadHash",
                    "revision", "observedAt", "jiraProjectUrl", "tasks", "links", "provisioningState", "implementationProgress"
                }
                : new[]
                {
                    "schemaVersion", "projectId", "requirementId", "version", "payloadHash",
                    "revision", "observedAt", "jiraProjectUrl", "tasks", "links", "provisioningState"
                };
            var actualKeys = root.EnumerateObject().Select(p => p.Name).ToHashSet(StringComparer.Ordinal);
            if (actualKeys.Count != expectedKeys.Length || expectedKeys.Any(k => !actualKeys.Contains(k)))
            {
                errors.Add($"Snapshot top-level fields must match v{schemaVersion ?? "1.1"} schema exactly.");
                return (false, null, errors);
            }

            var projectId = root.GetProperty("projectId").GetString();
            var requirementId = root.GetProperty("requirementId").GetString();
            var version = root.GetProperty("version").GetInt32();
            var payloadHash = root.GetProperty("payloadHash").GetString();
            var revision = root.GetProperty("revision").GetInt32();
            var observedAt = root.GetProperty("observedAt").GetString() ?? "";
            var jiraProjectUrl = root.GetProperty("jiraProjectUrl").ValueKind == JsonValueKind.Null
                ? null
                : root.GetProperty("jiraProjectUrl").GetString();
            var provisioningState = root.GetProperty("provisioningState").GetString() ?? "";

            if (schemaVersion is not ("1.2" or "1.1" or "1.0"))
                errors.Add($"Unsupported schemaVersion '{schemaVersion}'.");
            if (!string.Equals(projectId, expectedProjectId, StringComparison.Ordinal) ||
                !string.Equals(requirementId, approved.RequirementId, StringComparison.Ordinal) ||
                version != approved.Version ||
                !string.Equals(payloadHash, approved.PayloadHash, StringComparison.Ordinal) ||
                revision < 1)
            {
                errors.Add("Jira projection identity mismatch.");
            }

            if (!IsoUtcSecondsRegex().IsMatch(observedAt) ||
                !DateTimeOffset.TryParse(observedAt, out var parsedTs) ||
                parsedTs.ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ssZ") != observedAt)
            {
                errors.Add($"Invalid observedAt timestamp '{observedAt}'.");
            }

            string? expectedKeyPrefix = null;
            if (jiraProjectUrl is not null)
            {
                var m = JiraProjectUrlRegex().Match(jiraProjectUrl);
                if (!m.Success)
                    errors.Add($"Invalid public Jira project URL '{jiraProjectUrl}'.");
                else
                    expectedKeyPrefix = m.Groups[1].Value;
            }
            else if (schemaVersion == "1.0")
            {
                errors.Add("Schema 1.0 requires non-null jiraProjectUrl.");
            }

            var knownTasks = approved.Tasks.Select(t => t.Id).ToHashSet(StringComparer.Ordinal);
            var expectedEdges = approved.Tasks
                .SelectMany(t => t.DependsOn.Select(d => $"{d}|{t.Id}"))
                .ToHashSet(StringComparer.Ordinal);

            var tasksArr = root.GetProperty("tasks");
            var linksArr = root.GetProperty("links");
            if (tasksArr.ValueKind != JsonValueKind.Array || linksArr.ValueKind != JsonValueKind.Array)
            {
                errors.Add("'tasks' and 'links' must be arrays.");
                return (false, null, errors);
            }

            var tasks = new List<JiraSyncTaskEntry>();
            var seenTasks = new HashSet<string>(StringComparer.Ordinal);
            var seenKeys = new HashSet<string>(StringComparer.Ordinal);
            foreach (var item in tasksArr.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object) { errors.Add("Invalid task item."); break; }
                var tid = item.TryGetProperty("taskId", out var tidEl) ? tidEl.GetString() ?? "" : "";
                var ikey = item.TryGetProperty("issueKey", out var ikEl) ? ikEl.GetString() ?? "" : "";
                var st = item.TryGetProperty("status", out var stEl) ? stEl.GetString() ?? "" : "";

                if (!knownTasks.Contains(tid) || !seenTasks.Add(tid))
                    errors.Add($"Invalid or duplicate taskId '{tid}'.");
                if (expectedKeyPrefix is null || !Regex.IsMatch(ikey, $"^{Regex.Escape(expectedKeyPrefix)}-[1-9][0-9]*$") || !seenKeys.Add(ikey))
                    errors.Add($"Invalid or duplicate issueKey '{ikey}'.");
                if (!AllowedStatuses.Contains(st))
                    errors.Add($"Invalid normalized status '{st}'.");
                string? prUrl = null;
                string? mergeSha = null;
                if (isV12)
                {
                    if (item.TryGetProperty("prUrl", out var prEl) && prEl.ValueKind == JsonValueKind.String)
                    {
                        prUrl = prEl.GetString();
                        if (!string.IsNullOrWhiteSpace(prUrl) && !PublicPrUrlRegex().IsMatch(prUrl))
                            errors.Add($"Invalid public PR URL '{prUrl}' on task '{tid}'.");
                    }
                    if (item.TryGetProperty("mergeCommitSha", out var shaEl) && shaEl.ValueKind == JsonValueKind.String)
                    {
                        mergeSha = shaEl.GetString();
                        if (!string.IsNullOrWhiteSpace(mergeSha) && !Sha40HexRegex().IsMatch(mergeSha))
                            errors.Add($"Invalid mergeCommitSha '{mergeSha}' on task '{tid}'.");
                    }
                }
                tasks.Add(new JiraSyncTaskEntry(tid, ikey, st, prUrl, mergeSha));
            }

            var links = new List<JiraSyncLinkEntry>();
            var seenEdges = new HashSet<string>(StringComparer.Ordinal);
            foreach (var item in linksArr.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object) { errors.Add("Invalid link item."); break; }
                var blks = item.TryGetProperty("blocks", out var bEl) ? bEl.GetString() ?? "" : "";
                var blkd = item.TryGetProperty("blocked", out var dEl) ? dEl.GetString() ?? "" : "";
                var edge = $"{blks}|{blkd}";
                if (!expectedEdges.Contains(edge) || !seenEdges.Add(edge) || !seenTasks.Contains(blks) || !seenTasks.Contains(blkd))
                    errors.Add($"Incorrect or unmapped dependency link '{edge}'.");
                links.Add(new JiraSyncLinkEntry(blks, blkd));
            }

            var isComplete = tasks.Count == knownTasks.Count && links.Count == expectedEdges.Count;
            if (schemaVersion is "1.1" or "1.2")
            {
                if (!AllowedStates.Contains(provisioningState) ||
                    (provisioningState == "complete") != isComplete ||
                    (provisioningState == "awaiting" && (tasks.Count > 0 || links.Count > 0)) ||
                    (provisioningState == "partial" && (tasks.Count == 0 || tasks.Count == knownTasks.Count)) ||
                    (provisioningState == "created" && (tasks.Count != knownTasks.Count || isComplete)))
                {
                    errors.Add($"Invalid provisioningState '{provisioningState}' for {tasks.Count}/{knownTasks.Count} tasks and {links.Count}/{expectedEdges.Count} links.");
                }
            }
            else if (!isComplete)
            {
                errors.Add("Schema 1.0 requires complete provisioning.");
            }

            JiraImplementationProgress? progress = null;
            if (isV12 && root.TryGetProperty("implementationProgress", out var ipEl) && ipEl.ValueKind == JsonValueKind.Object)
            {
                progress = new JiraImplementationProgress(
                    ipEl.TryGetProperty("total", out var totEl) ? totEl.GetInt32() : approved.Tasks.Length,
                    ipEl.TryGetProperty("done", out var dnEl) ? dnEl.GetInt32() : tasks.Count(t => t.Status == "Done"),
                    ipEl.TryGetProperty("inProgress", out var inpEl) ? inpEl.GetInt32() : tasks.Count(t => t.Status == "In Progress"),
                    ipEl.TryGetProperty("todo", out var tdEl) ? tdEl.GetInt32() : tasks.Count(t => t.Status == "To Do"),
                    ipEl.TryGetProperty("percent", out var pcEl) ? pcEl.GetInt32() : 0);
            }

            if (errors.Count > 0) return (false, null, errors);

            return (true, new PublicJiraSyncSnapshot(
                schemaVersion!, projectId!, requirementId!, version, payloadHash!,
                revision, observedAt, jiraProjectUrl, tasks.ToArray(), links.ToArray(), provisioningState, progress), errors);
        }
        catch (Exception ex) when (ex is JsonException or FormatException or InvalidOperationException or KeyNotFoundException)
        {
            errors.Add($"Invalid Jira sync JSON: {ex.Message}");
            return (false, null, errors);
        }
    }

    public static bool IsLogicallyEqual(PublicJiraSyncSnapshot a, PublicJiraSyncSnapshot b)
    {
        if (!string.Equals(a.SchemaVersion, b.SchemaVersion, StringComparison.Ordinal) ||
            !string.Equals(a.ProjectId, b.ProjectId, StringComparison.Ordinal) ||
            !string.Equals(a.RequirementId, b.RequirementId, StringComparison.Ordinal) ||
            a.Version != b.Version ||
            !string.Equals(a.PayloadHash, b.PayloadHash, StringComparison.Ordinal) ||
            !string.Equals(a.JiraProjectUrl, b.JiraProjectUrl, StringComparison.Ordinal) ||
            !string.Equals(a.ProvisioningState, b.ProvisioningState, StringComparison.Ordinal) ||
            a.ImplementationProgress != b.ImplementationProgress ||
            a.Tasks.Length != b.Tasks.Length ||
            a.Links.Length != b.Links.Length)
        {
            return false;
        }

        var aTasks = a.Tasks.OrderBy(t => t.TaskId, StringComparer.Ordinal).ToArray();
        var bTasks = b.Tasks.OrderBy(t => t.TaskId, StringComparer.Ordinal).ToArray();
        for (int i = 0; i < aTasks.Length; i++)
        {
            if (aTasks[i] != bTasks[i]) return false;
        }

        var aLinks = a.Links.OrderBy(l => l.Blocks, StringComparer.Ordinal).ThenBy(l => l.Blocked, StringComparer.Ordinal).ToArray();
        var bLinks = b.Links.OrderBy(l => l.Blocks, StringComparer.Ordinal).ThenBy(l => l.Blocked, StringComparer.Ordinal).ToArray();
        for (int i = 0; i < aLinks.Length; i++)
        {
            if (aLinks[i] != bLinks[i]) return false;
        }
        return true;
    }

    [GeneratedRegex(@"\A\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}Z\z")]
    private static partial Regex IsoUtcSecondsRegex();

    [GeneratedRegex(@"\Ahttps://[a-z0-9][a-z0-9-]*\.atlassian\.net/browse/([A-Z][A-Z0-9]{1,19})\z")]
    private static partial Regex JiraProjectUrlRegex();

    [GeneratedRegex(@"\Ahttps://github\.com/[A-Za-z0-9_.-]+/[A-Za-z0-9_.-]+/pull/[1-9][0-9]*\z")]
    private static partial Regex PublicPrUrlRegex();

    [GeneratedRegex(@"\A[a-f0-9]{40}\z")]
    private static partial Regex Sha40HexRegex();
}

/// <summary>
/// Publishes explicit-consent, read-only public Jira sync-back snapshots to
/// docs/jira-sync/&lt;projectId&gt;/&lt;requirementId&gt;/vNNNN.json per JIRA_SYNC_BACK.md (v1.1).
/// Never creates, modifies, or transitions Jira issues or unlocks worker execution.
/// </summary>
public sealed class JiraSyncBackService
{
    private readonly IDbContextFactory<FactoryCentralDbContext> _dbFactory;
    private readonly GitHubClientService _github;
    private readonly JiraRestClient _jira;
    private readonly FactoryVaultRegistry _vaults;
    private readonly ILogger<JiraSyncBackService> _logger;
    private readonly SemaphoreSlim _publishLock = new(1, 1);

    public JiraSyncBackService(
        IDbContextFactory<FactoryCentralDbContext> dbFactory,
        GitHubClientService github,
        JiraRestClient jira,
        FactoryVaultRegistry vaults,
        ILogger<JiraSyncBackService> logger)
    {
        _dbFactory = dbFactory;
        _github = github;
        _jira = jira;
        _vaults = vaults;
        _logger = logger;
    }

    public async Task<IReadOnlyList<JiraSyncBackResultDto>> SyncProjectJiraSnapshotsAsync(string projectId, CancellationToken ct = default)
    {
        var pid = projectId.Trim().ToLowerInvariant();
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var reqs = await db.IncomingRequirements.AsNoTracking()
            .Where(r => r.ProjectId.ToLower() == pid && r.ProvenanceVerified && r.ValidationStatus == RequirementValidationStatus.Valid)
            .OrderBy(r => r.RequirementId)
            .ThenBy(r => r.Version)
            .ToListAsync(ct);

        var results = new List<JiraSyncBackResultDto>();
        foreach (var req in reqs)
        {
            results.Add(await SyncRequirementAsync(req.ProjectId, req.RequirementId, req.Version, ct));
        }
        return results;
    }

    public async Task<IReadOnlyList<JiraSyncBackResultDto>> SyncConsentedRequirementsAsync(string? projectIdFilter = null, CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var normScope = string.IsNullOrWhiteSpace(projectIdFilter) ? null : projectIdFilter.Trim().ToLowerInvariant();
        var consentedProjects = await db.ProjectOnboardingCheckpoints.AsNoTracking()
            .Where(c => c.AllowPublicStatusDisclosure && c.AllowPublicJiraUrl && (normScope == null || c.ProjectId.ToLower() == normScope))
            .Select(c => c.ProjectId.ToLower())
            .ToListAsync(ct);

        var results = new List<JiraSyncBackResultDto>();
        foreach (var pid in consentedProjects)
        {
            var reqs = await db.IncomingRequirements.AsNoTracking()
                .Where(r => r.ProjectId.ToLower() == pid &&
                            r.ProvenanceVerified &&
                            r.ValidationStatus == RequirementValidationStatus.Valid &&
                            r.SupersededByVersion == null &&
                            (r.ProcessingState == RequirementProcessingState.Completed ||
                             r.ProcessingState == RequirementProcessingState.RetryPending ||
                             r.ProcessingState == RequirementProcessingState.Blocked ||
                             r.ProcessingState == RequirementProcessingState.ManualInterventionRequired ||
                             r.UnifiedStatus == "Synced"))
                .OrderBy(r => r.RequirementId)
                .ThenBy(r => r.Version)
                .ToListAsync(ct);

            foreach (var r in reqs)
            {
                results.Add(await SyncRequirementAsync(r.ProjectId, r.RequirementId, r.Version, ct));
            }
        }
        return results;
    }

    public async Task<JiraSyncBackResultDto> SyncRequirementAsync(string projectId, string requirementId, int version, CancellationToken ct = default)
    {
        await _publishLock.WaitAsync(ct);
        try
        {
            await using var db = await _dbFactory.CreateDbContextAsync(ct);
            var pid = projectId.Trim().ToLowerInvariant();
            var targetPath = JiraSyncSnapshotValidator.BuildRelativeTargetPath(pid, requirementId, version);

            var checkpoint = await db.ProjectOnboardingCheckpoints.AsNoTracking().FirstOrDefaultAsync(c => c.ProjectId == pid, ct);
            if (checkpoint is null || !checkpoint.AllowPublicStatusDisclosure || !checkpoint.AllowPublicJiraUrl)
            {
                return new(true, true, pid, requirementId, version, "Skipped", "awaiting", 0, targetPath, null, null, null,
                    $"Public Jira snapshot disclosure not authorized for '{pid}'.");
            }

            var req = await db.IncomingRequirements.AsNoTracking()
                .FirstOrDefaultAsync(r => r.ProjectId.ToLower() == pid && r.RequirementId == requirementId && r.Version == version, ct);
            if (req is null)
            {
                return new(false, false, pid, requirementId, version, "Blocked", "failed", 0, targetPath, null, null, null,
                    $"Requirement {requirementId} v{version} not found.");
            }

            var val = ApprovedRequirementValidator.ValidatePayload(req.PayloadJson);
            if (!val.IsValid || val.Parsed is null)
            {
                return new(false, false, pid, requirementId, version, "Blocked", "failed", 0, targetPath, null, null, null,
                    $"Approved payload invalid: {string.Join("; ", val.Errors)}");
            }
            var approved = val.Parsed;

            var mapping = await db.RequirementJiraMappings.AsNoTracking()
                .FirstOrDefaultAsync(m => m.ProjectId.ToLower() == pid && m.IsActive, ct);
            if (mapping is null)
            {
                return new(false, false, pid, requirementId, version, "Blocked", "failed", 0, targetPath, null, null, null,
                    $"No active Jira mapping found for '{pid}'.");
            }

            var opts = _jira.ResolveOptions();
            var jiraUrl = JiraSyncSnapshotValidator.BuildCanonicalAtlassianProjectUrl(
                !string.IsNullOrWhiteSpace(checkpoint.JiraBaseUrl) ? checkpoint.JiraBaseUrl : opts.BaseUrl,
                mapping.JiraProjectKey);
            if (jiraUrl is null)
            {
                return new(false, false, pid, requirementId, version, "ManualInterventionRequired", "failed", 0, targetPath, null, null, null,
                    $"Cannot construct public Atlassian Cloud browse URL for '{mapping.JiraProjectKey}'.");
            }

            var outbox = await db.JiraSyncOutbox.FirstOrDefaultAsync(
                o => o.ProjectId == pid && o.RequirementId == requirementId && o.RequirementVersion == version, ct);
            if (outbox is null)
            {
                outbox = new JiraSyncOutbox
                {
                    ProjectId = pid,
                    RequirementId = requirementId,
                    RequirementVersion = version,
                    PayloadHash = approved.PayloadHash,
                    TargetPath = targetPath
                };
                db.JiraSyncOutbox.Add(outbox);
                await db.SaveChangesAsync(ct);
            }

            var sourceCfg = await db.RequirementSources.FirstOrDefaultAsync(ct) ?? new RequirementSourceConfig();
            var token = await ResolveGitHubTokenAsync(db, sourceCfg.CredentialId, ct);
            if (string.IsNullOrWhiteSpace(token))
            {
                outbox.State = "ManualInterventionRequired";
                outbox.LastError = "Knowledge repository requires an authenticated GitHub credential before publishing Jira snapshots.";
                outbox.UpdatedAtUtc = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                await db.SaveChangesAsync(ct);
                return new(false, false, pid, requirementId, version, outbox.State, outbox.ProvisioningState, outbox.Revision, targetPath, null, null, null, outbox.LastError, outbox);
            }

            // 1. Read-only live observation against Jira
            var storedTickets = await db.RequirementJiraTickets.AsNoTracking()
                .Where(t => t.RequirementId == requirementId && t.RequirementVersion == version)
                .ToListAsync(ct);
            var obs = await ObserveLiveJiraAsync(req, approved, mapping, storedTickets, opts, ct);
            if (obs.HadJiraReadError)
            {
                outbox.State = "RetryPending";
                outbox.LastError = JiraRestClient.IsConfigured(opts)
                    ? "Could not read current Jira issue status. The snapshot will retry."
                    : "Jira credentials are unavailable to Factory Central. Check the connection in Settings.";
                outbox.UpdatedAtUtc = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                await db.SaveChangesAsync(ct);
                return new(false, false, pid, requirementId, version, outbox.State, outbox.ProvisioningState, outbox.Revision, targetPath, outbox.PullRequestUrl, outbox.PullRequestNumber, outbox.MergeCommitSha, outbox.LastError, outbox);
            }

            var knowledgeRepoUrl = $"https://github.com/{sourceCfg.RepoOwner}/{sourceCfg.RepoName}";
            var (branchOk, mainHeadSha, branchErr) = await _github.VerifyRemoteBranch(knowledgeRepoUrl, sourceCfg.Branch, token, ct);
            if (!branchOk || string.IsNullOrWhiteSpace(mainHeadSha))
            {
                outbox.State = "RetryPending";
                outbox.ProvisioningState = obs.ProvisioningState;
                outbox.MappedTaskCount = obs.Tasks.Length;
                outbox.VerifiedLinkCount = obs.Links.Length;
                outbox.LastError = branchErr ?? "Could not resolve Knowledge repository main HEAD SHA.";
                outbox.UpdatedAtUtc = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                await db.SaveChangesAsync(ct);
                return new(false, false, pid, requirementId, version, outbox.State, outbox.ProvisioningState, outbox.Revision, targetPath, null, null, null, outbox.LastError, outbox);
            }

            string? remoteBlobSha = null;
            PublicJiraSyncSnapshot? remoteParsed = null;
            var (_, treeEntries, _, _) = await _github.GetTreeRecursiveAsync(sourceCfg.RepoOwner, sourceCfg.RepoName, sourceCfg.Branch, token, ct);
            var existingEntry = treeEntries.FirstOrDefault(e => e.Path == targetPath);
            if (existingEntry is not null)
            {
                remoteBlobSha = existingEntry.Sha;
                var (rfOk, rfContent, _) = await _github.GetFileContentAsync(sourceCfg.RepoOwner, sourceCfg.RepoName, targetPath, sourceCfg.Branch, token, ct);
                if (rfOk && !string.IsNullOrWhiteSpace(rfContent))
                {
                    var (valOk, parsedRemote, _) = JiraSyncSnapshotValidator.ValidateJson(rfContent, pid, approved);
                    if (valOk) remoteParsed = parsedRemote;
                }
            }

            if (outbox.ExpectedBlobSha is not null && remoteBlobSha is not null &&
                !string.Equals(outbox.ExpectedBlobSha, remoteBlobSha, StringComparison.OrdinalIgnoreCase))
            {
                outbox.State = "Conflict";
                outbox.LastError = $"Concurrent remote change detected on {targetPath} (expected blob {outbox.ExpectedBlobSha}, found {remoteBlobSha}). Reconcile before overwriting.";
                outbox.UpdatedAtUtc = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                await db.SaveChangesAsync(ct);
                return new(false, false, pid, requirementId, version, outbox.State, outbox.ProvisioningState, outbox.Revision, targetPath, outbox.PullRequestUrl, outbox.PullRequestNumber, outbox.MergeCommitSha, outbox.LastError, outbox);
            }

            var nextRev = remoteParsed is null ? 1 : remoteParsed.Revision + 1;
            var observedDt = DateTimeOffset.UtcNow;
            if (remoteParsed is not null && DateTimeOffset.TryParse(remoteParsed.ObservedAt, out var remoteTs) && observedDt < remoteTs)
                observedDt = remoteTs.AddSeconds(1);

            var supportsV12 = treeEntries.Any(e => e.Path == "schemas/jira-sync.v1.2.schema.json");
            var allowPublicPrLinks = checkpoint.AllowPublicSourceUrl &&
                                     !string.Equals(checkpoint.GitHubVisibility, "private", StringComparison.OrdinalIgnoreCase);
            var tasksForSnapshot = obs.Tasks;
            JiraImplementationProgress? progress = null;
            if (supportsV12)
            {
                if (allowPublicPrLinks && checkpoint.LocalProjectConfigId.HasValue)
                {
                    var repoId = checkpoint.LocalProjectConfigId.Value;
                    var deliveries = await db.TaskDeliveries.AsNoTracking()
                        .Where(d => d.RepositoryId == repoId && d.MergedAt != null)
                        .OrderByDescending(d => d.MergedAt)
                        .ToListAsync(ct);
                    var syncJobs = await db.KnowledgeSyncJobs.AsNoTracking()
                        .Where(j => j.RepositoryId == repoId && !string.IsNullOrWhiteSpace(j.MergeCommitSha))
                        .OrderByDescending(j => j.CreatedAt)
                        .ToListAsync(ct);

                    tasksForSnapshot = obs.Tasks.Select(t =>
                    {
                        var deliv = deliveries.FirstOrDefault(d => string.Equals(d.IssueKey, t.IssueKey, StringComparison.OrdinalIgnoreCase));
                        var job = syncJobs.FirstOrDefault(j => string.Equals(j.JiraTicketId, t.IssueKey, StringComparison.OrdinalIgnoreCase));
                        var prUrl = deliv?.PrUrl ?? job?.PullRequestUrl;
                        var mergeSha = !string.IsNullOrWhiteSpace(deliv?.MergeCommitSha) ? deliv.MergeCommitSha
                            : !string.IsNullOrWhiteSpace(job?.MergeCommitSha) ? job.MergeCommitSha
                            : deliv?.RemoteCommitSha;
                        return t with
                        {
                            PrUrl = !string.IsNullOrWhiteSpace(prUrl) ? prUrl : null,
                            MergeCommitSha = !string.IsNullOrWhiteSpace(mergeSha) ? mergeSha : null
                        };
                    }).ToArray();
                }

                var totalCount = approved.Tasks.Length;
                var doneCount = tasksForSnapshot.Count(t => t.Status == "Done");
                var inProgCount = tasksForSnapshot.Count(t => t.Status == "In Progress");
                var todoCount = tasksForSnapshot.Count(t => t.Status == "To Do");
                var pct = totalCount > 0 ? (int)Math.Round(doneCount * 100.0 / totalCount) : 0;
                progress = new JiraImplementationProgress(totalCount, doneCount, inProgCount, todoCount, pct);
            }

            var effectiveJiraUrl = tasksForSnapshot.Length == 0 && obs.Links.Length == 0 ? null : jiraUrl;
            var candidate = new PublicJiraSyncSnapshot(
                SchemaVersion: supportsV12 ? "1.2" : "1.1",
                ProjectId: pid,
                RequirementId: requirementId,
                Version: version,
                PayloadHash: approved.PayloadHash,
                Revision: nextRev,
                ObservedAt: observedDt.ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ssZ"),
                JiraProjectUrl: effectiveJiraUrl,
                Tasks: tasksForSnapshot,
                Links: obs.Links,
                ProvisioningState: obs.ProvisioningState,
                ImplementationProgress: progress);

            if (remoteParsed is not null && JiraSyncSnapshotValidator.IsLogicallyEqual(remoteParsed, candidate))
            {
                var doneMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                outbox.State = "Published";
                outbox.Revision = remoteParsed.Revision;
                outbox.ProvisioningState = obs.ProvisioningState;
                outbox.MappedTaskCount = obs.Tasks.Length;
                outbox.VerifiedLinkCount = obs.Links.Length;
                outbox.ExpectedBlobSha = remoteBlobSha;
                outbox.ExpectedHeadSha = mainHeadSha;
                outbox.LastObservedAtUtc = remoteParsed.ObservedAt;
                outbox.LastSyncedAtUtc = doneMs;
                outbox.LastError = null;
                outbox.UpdatedAtUtc = doneMs;
                await db.SaveChangesAsync(ct);
                return new(true, true, pid, requirementId, version, outbox.State, outbox.ProvisioningState, outbox.Revision, targetPath, outbox.PullRequestUrl, outbox.PullRequestNumber, outbox.MergeCommitSha,
                    $"No-op Jira sync-back skipped ({targetPath} already matches remote rev {remoteParsed.Revision}).", outbox);
            }

            var payloadJson = JiraSyncSnapshotValidator.Serialize(candidate);
            var (preValid, _, preErrors) = JiraSyncSnapshotValidator.ValidateJson(payloadJson, pid, approved);
            if (!preValid)
            {
                outbox.State = "ManualInterventionRequired";
                outbox.LastError = "Local v1.1 schema validation failed: " + string.Join("; ", preErrors);
                outbox.UpdatedAtUtc = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                await db.SaveChangesAsync(ct);
                return new(false, false, pid, requirementId, version, outbox.State, obs.ProvisioningState, outbox.Revision, targetPath, null, null, null, outbox.LastError, outbox);
            }

            outbox.AttemptCount++;
            outbox.State = "Publishing";
            outbox.ProvisioningState = obs.ProvisioningState;
            outbox.MappedTaskCount = obs.Tasks.Length;
            outbox.VerifiedLinkCount = obs.Links.Length;
            outbox.PendingPayloadJson = payloadJson;
            outbox.PendingHash = CanonicalJsonHasher.ComputeSha256Hex(payloadJson);
            await db.SaveChangesAsync(ct);

            var shortReq = requirementId.Length >= 12 ? requirementId[..12].ToLowerInvariant() : requirementId.ToLowerInvariant();
            var prBranch = $"jira-sync/{pid}-{shortReq}-v{version}-r{nextRev}-{DateTimeOffset.UtcNow.ToUnixTimeSeconds()}";
            var (brCreated, _, brCreateErr) = await _github.CreateBranchRefAsync(sourceCfg.RepoOwner, sourceCfg.RepoName, prBranch, mainHeadSha, token, ct);
            if (!brCreated)
            {
                outbox.State = "RetryPending";
                outbox.LastError = brCreateErr ?? "Failed creating Jira sync-back branch.";
                outbox.UpdatedAtUtc = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                await db.SaveChangesAsync(ct);
                return new(false, false, pid, requirementId, version, outbox.State, outbox.ProvisioningState, outbox.Revision, targetPath, null, null, null, outbox.LastError, outbox);
            }

            var payloadBytes = Encoding.UTF8.GetBytes(payloadJson);
            var commitMsg = $"jira-sync({pid}): publish {requirementId} v{version} ({obs.ProvisioningState}, rev {nextRev})";
            var (putOk, headCommitSha, putBlobSha, putErr) = await _github.PutFileContentAsync(
                sourceCfg.RepoOwner, sourceCfg.RepoName, targetPath, payloadBytes, commitMsg, prBranch, remoteBlobSha, token, ct);
            if (!putOk || string.IsNullOrWhiteSpace(headCommitSha))
            {
                outbox.State = "RetryPending";
                outbox.LastError = putErr ?? "Failed writing Jira sync-back snapshot to PR branch.";
                outbox.UpdatedAtUtc = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                await db.SaveChangesAsync(ct);
                return new(false, false, pid, requirementId, version, outbox.State, outbox.ProvisioningState, outbox.Revision, targetPath, null, null, null, outbox.LastError, outbox);
            }

            var prBody = $"Single-file public Jira sync-back snapshot for `{pid}` / `{requirementId}` v{version} (rev {nextRev}).\n\n- `provisioningState`: `{obs.ProvisioningState}` (`{obs.Tasks.Length}` tasks, `{obs.Links.Length}` verified dependency edges)\n- Strictly read-only public Jira status projection; never unlocks automatic execution.";
            var prRes = await _github.CreateDraftPullRequest(knowledgeRepoUrl,
                $"chore(jira-sync): {pid} {requirementId} v{version} (rev {nextRev})",
                prBranch, sourceCfg.Branch, prBody, token, ct, draft: false);
            if (!prRes.Success || !prRes.PrNumber.HasValue)
            {
                outbox.State = "RetryPending";
                outbox.LastError = prRes.Message;
                outbox.UpdatedAtUtc = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                await db.SaveChangesAsync(ct);
                return new(false, false, pid, requirementId, version, outbox.State, outbox.ProvisioningState, outbox.Revision, targetPath, null, null, null, outbox.LastError, outbox);
            }

            outbox.PullRequestNumber = prRes.PrNumber;
            outbox.PullRequestUrl = prRes.PrUrl;
            var prHeadSha = prRes.HeadSha ?? headCommitSha;

            var (ciPassed, ciPending, ciSummary) = await _github.GetPullRequestChecksAsync(sourceCfg.RepoOwner, sourceCfg.RepoName, prHeadSha, token, ct);
            if (!ciPassed)
            {
                outbox.State = ciPending ? "RetryPending" : "ManualInterventionRequired";
                outbox.LastError = ciSummary;
                outbox.UpdatedAtUtc = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                await db.SaveChangesAsync(ct);
                return new(false, false, pid, requirementId, version, outbox.State, outbox.ProvisioningState, outbox.Revision, targetPath, outbox.PullRequestUrl, outbox.PullRequestNumber, null, outbox.LastError, outbox);
            }

            var mergeRes = await _github.MergePullRequest(knowledgeRepoUrl, prRes.PrNumber.Value, prHeadSha, commitMsg, token, ct);
            if (!mergeRes.Merged)
            {
                outbox.State = "Conflict";
                outbox.LastError = mergeRes.Message;
                outbox.UpdatedAtUtc = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                await db.SaveChangesAsync(ct);
                return new(false, false, pid, requirementId, version, outbox.State, outbox.ProvisioningState, outbox.Revision, targetPath, outbox.PullRequestUrl, outbox.PullRequestNumber, null, outbox.LastError, outbox);
            }

            var (rbFound, rbJson, rbErr) = await _github.GetFileContentAsync(sourceCfg.RepoOwner, sourceCfg.RepoName, targetPath, sourceCfg.Branch, token, ct);
            if (!rbFound || string.IsNullOrWhiteSpace(rbJson))
            {
                outbox.State = "ManualInterventionRequired";
                outbox.LastError = $"Squash merge succeeded ({mergeRes.MergeSha}) but read-back failed: {rbErr}";
                outbox.UpdatedAtUtc = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                await db.SaveChangesAsync(ct);
                return new(false, false, pid, requirementId, version, outbox.State, outbox.ProvisioningState, outbox.Revision, targetPath, outbox.PullRequestUrl, outbox.PullRequestNumber, mergeRes.MergeSha, outbox.LastError, outbox);
            }

            var (rbValid, rbParsed, rbErrors) = JiraSyncSnapshotValidator.ValidateJson(rbJson, pid, approved);
            if (!rbValid || rbParsed is null)
            {
                outbox.State = "ManualInterventionRequired";
                outbox.LastError = "Read-back Jira snapshot failed validation: " + string.Join("; ", rbErrors);
                outbox.UpdatedAtUtc = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                await db.SaveChangesAsync(ct);
                return new(false, false, pid, requirementId, version, outbox.State, outbox.ProvisioningState, outbox.Revision, targetPath, outbox.PullRequestUrl, outbox.PullRequestNumber, mergeRes.MergeSha, outbox.LastError, outbox);
            }

            var completeMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            outbox.State = "Published";
            outbox.Revision = rbParsed.Revision;
            outbox.ProvisioningState = rbParsed.ProvisioningState;
            outbox.MappedTaskCount = rbParsed.Tasks.Length;
            outbox.VerifiedLinkCount = rbParsed.Links.Length;
            outbox.MergeCommitSha = mergeRes.MergeSha;
            outbox.ExpectedHeadSha = mergeRes.MergeSha ?? mainHeadSha;
            outbox.ExpectedBlobSha = putBlobSha ?? remoteBlobSha;
            outbox.LastPublishedPayloadJson = rbJson;
            outbox.LastPublishedHash = CanonicalJsonHasher.ComputeSha256Hex(rbJson);
            outbox.LastObservedAtUtc = rbParsed.ObservedAt;
            outbox.PendingPayloadJson = null;
            outbox.PendingHash = null;
            outbox.LastError = null;
            outbox.LastSyncedAtUtc = completeMs;
            outbox.UpdatedAtUtc = completeMs;
            await db.SaveChangesAsync(ct);

            _logger.LogInformation("Published Jira sync-back {Path} rev {Rev} ({State}: {Tasks} tasks, {Links} links) via PR #{Pr}.",
                targetPath, outbox.Revision, rbParsed.ProvisioningState, rbParsed.Tasks.Length, rbParsed.Links.Length, outbox.PullRequestNumber);

            return new(true, false, pid, requirementId, version, outbox.State, outbox.ProvisioningState, outbox.Revision, targetPath, outbox.PullRequestUrl, outbox.PullRequestNumber, outbox.MergeCommitSha,
                $"Published {targetPath} ({rbParsed.ProvisioningState}: {rbParsed.Tasks.Length}/{approved.Tasks.Length} issues, {rbParsed.Links.Length} links, rev {outbox.Revision}) via PR #{outbox.PullRequestNumber}.", outbox);
        }
        finally
        {
            _publishLock.Release();
        }
    }

    private sealed record ObservedJiraState(
        JiraSyncTaskEntry[] Tasks,
        JiraSyncLinkEntry[] Links,
        string ProvisioningState,
        bool HadObservedFailure,
        bool HadJiraReadError);

    private async Task<ObservedJiraState> ObserveLiveJiraAsync(
        IncomingRequirement req,
        ParsedApprovedRequirement approved,
        RequirementJiraMapping mapping,
        IReadOnlyCollection<RequirementJiraTicket> storedTickets,
        JiraConnectionOptions opts,
        CancellationToken ct)
    {
        var byTaskId = storedTickets.ToDictionary(t => t.TaskId, StringComparer.Ordinal);
        var observedTasks = new List<JiraSyncTaskEntry>();
        var issueKeyByTaskId = new Dictionary<string, string>(StringComparer.Ordinal);
        bool hadJiraReadError = false;
        bool hadFailure = req.ProcessingState is RequirementProcessingState.Blocked
            or RequirementProcessingState.Rejected
            or RequirementProcessingState.ManualInterventionRequired
            or RequirementProcessingState.RetryPending;

        var jiraConfigured = JiraRestClient.IsConfigured(opts);
        foreach (var task in approved.Tasks)
        {
            if (!jiraConfigured)
            {
                hadFailure = true;
                hadJiraReadError = true;
                break;
            }

            try
            {
                JiraIssueSummaryDto? issue = null;
                if (byTaskId.TryGetValue(task.Id, out var stored) && !string.IsNullOrWhiteSpace(stored.JiraIssueKey))
                {
                    var (exists, fetched, err) = await _jira.GetIssueAsync(stored.JiraIssueKey, opts, ct);
                    if (exists && fetched is not null) issue = fetched;
                    else if (!string.IsNullOrWhiteSpace(err) && !err.Contains("was not found", StringComparison.OrdinalIgnoreCase))
                    {
                        hadFailure = true;
                        hadJiraReadError = true;
                    }
                }

                if (issue is null && !hadJiraReadError)
                {
                    var corrKey = CanonicalJsonHasher.ComputeCorrelationKey(approved.ProjectId, approved.RequirementId, approved.Version, task.Id);
                    var corrLabel = $"{mapping.CorrelationLabelPrefix}{corrKey}";
                    var matches = await _jira.SearchIssuesAsync(
                        $"project = \"{mapping.JiraProjectKey}\" AND labels = \"{corrLabel}\"",
                        5, opts, ct);
                    issue = matches.FirstOrDefault(m =>
                        m.Key.StartsWith(mapping.JiraProjectKey.ToUpperInvariant() + "-", StringComparison.Ordinal));
                }

                if (issue is not null && issue.Key.StartsWith(mapping.JiraProjectKey.ToUpperInvariant() + "-", StringComparison.Ordinal))
                {
                    observedTasks.Add(new JiraSyncTaskEntry(task.Id, issue.Key, JiraSyncSnapshotValidator.NormalizeJiraStatus(issue.Status)));
                    issueKeyByTaskId[task.Id] = issue.Key;
                }
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException)
            {
                hadFailure = true;
                hadJiraReadError = true;
                _logger.LogWarning(ex, "Live Jira read observation error for {ReqId} {TaskId}.", approved.RequirementId, task.Id);
            }
        }

        // Observe directed dependency edges (blocker.outwardIssue == blocked)
        var verifiedLinks = new List<JiraSyncLinkEntry>();
        var linksCache = new Dictionary<string, List<JiraIssueLinkRecord>>(StringComparer.Ordinal);
        var linkType = string.IsNullOrWhiteSpace(mapping.DependencyLinkType) ? "Blocks" : mapping.DependencyLinkType;
        int expectedLinkCount = approved.Tasks.Sum(t => t.DependsOn.Length);

        foreach (var task in approved.Tasks)
        {
            if (!issueKeyByTaskId.TryGetValue(task.Id, out var blockedKey)) continue;
            foreach (var depId in task.DependsOn)
            {
                if (!issueKeyByTaskId.TryGetValue(depId, out var blockerKey)) continue;
                try
                {
                    if (!linksCache.TryGetValue(blockerKey, out var blockerLinks))
                    {
                        var (ok, links, _) = await _jira.GetIssueLinksAsync(blockerKey, opts, ct);
                        if (!ok)
                        {
                            hadFailure = true;
                            continue;
                        }
                        blockerLinks = links;
                        linksCache[blockerKey] = blockerLinks;
                    }

                    bool verified = blockerLinks.Any(l =>
                        string.Equals(l.LinkTypeName, linkType, StringComparison.OrdinalIgnoreCase) &&
                        string.Equals(l.OutwardIssueKey, blockedKey, StringComparison.OrdinalIgnoreCase));
                    if (verified)
                        verifiedLinks.Add(new JiraSyncLinkEntry(depId, task.Id));
                }
                catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException)
                {
                    hadFailure = true;
                }
            }
        }

        string provState;
        if (observedTasks.Count == approved.Tasks.Length && verifiedLinks.Count == expectedLinkCount)
            provState = "complete";
        else if (hadFailure)
            provState = "failed";
        else if (observedTasks.Count == 0 && verifiedLinks.Count == 0)
            provState = "awaiting";
        else if (observedTasks.Count < approved.Tasks.Length)
            provState = "partial";
        else
            provState = "created";

        return new ObservedJiraState(observedTasks.ToArray(), verifiedLinks.ToArray(), provState, hadFailure, hadJiraReadError);
    }

    private async Task<string?> ResolveGitHubTokenAsync(FactoryCentralDbContext db, Guid? credentialId, CancellationToken ct)
    {
        if (!credentialId.HasValue) return null;
        var cred = await db.GitHubCredentials.AsNoTracking().FirstOrDefaultAsync(c => c.Id == credentialId.Value, ct);
        if (cred is null || string.IsNullOrWhiteSpace(cred.ProtectedToken)) return null;
        try { return _vaults.GitHubCredentials.UnprotectString(cred.Id, cred.ProtectedToken); }
        catch { return null; }
    }
}
