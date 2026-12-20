using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using FactoryCentral.Domain.Execution;
using FactoryCentral.Domain.Requirements;
using FactoryCentral.Infrastructure.ControlCenter;
using FactoryCentral.Infrastructure.GitHub;
using FactoryCentral.Infrastructure.Persistence;
using FactoryCentral.Infrastructure.Security;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;

namespace FactoryCentral.Infrastructure.Execution;

public sealed record VisualTargetMarker(
    string SpecPath,
    string SpecSha256,
    string ReferencePath,
    string ReferenceSha256);

public sealed record VisualTargetCaseSpec(
    string Key,
    string State,
    int Width,
    int Height,
    string Theme,
    bool Reference,
    string? Description);

public sealed record ResolvedVisualTarget(
    bool VisualQaRequired,
    string TargetId,
    string KnowledgeCommit,
    string RequirementId,
    int RequirementVersion,
    string PayloadHash,
    string SpecPath,
    string SpecSha256,
    byte[] SpecBytes,
    string ReferencePath,
    string ReferenceSha256,
    byte[] ReferenceBytes,
    byte[]? VerifierScriptBytes,
    string? VerifierScriptSha256,
    int ExpectedCaseCount,
    int TolerancePx,
    string[] Checks,
    string[] CoreRegions,
    VisualTargetCaseSpec[] Cases,
    string PromptGuidance,
    string? ResolutionError,
    string? DesignArtifactId = null,
    string ArtifactSource = DesignArtifactSources.GeneratedFromIntent,
    string? DesignIntentJson = null,
    string? ComponentSpecsJson = null,
    DesignArtifactManifest? Manifest = null,
    List<DesignScreenDefinition>? BoundScreens = null,
    List<DesignScreenAsset>? BoundAssets = null,
    string? ArtifactBundleSha256 = null,
    string? DesignVersion = null,
    bool RequireMultimodalInspection = false,
    string? ErrorCode = null);

public interface IKnowledgeArtifactFetcher
{
    Task<(bool Found, byte[]? Bytes, string? Error)> FetchRawBytesAsync(
        string owner, string repo, string path, string commitOrBranch, string? token, CancellationToken ct);

    Task<(bool IsSymlink, string? Error)> CheckIsSymlinkAsync(
        string owner, string repo, string path, string commitOrBranch, string? token, CancellationToken ct) =>
        Task.FromResult((false, (string?)null));
}

public sealed class GitHubKnowledgeArtifactFetcher(
    GitHubClientService github,
    IConfiguration config) : IKnowledgeArtifactFetcher
{
    public async Task<(bool IsSymlink, string? Error)> CheckIsSymlinkAsync(
        string owner, string repo, string path, string commitOrBranch, string? token, CancellationToken ct)
    {
        if (!DesignArtifactSecurityValidator.ValidateRelativeRepoPath(path, out var norm, out var errCode, out var errMsg))
            return (false, $"[{errCode}] {errMsg}");

        var localMirror = config["Factory:KnowledgeMirrorPath"];
        if (!string.IsNullOrWhiteSpace(localMirror))
        {
            if (DesignArtifactSecurityValidator.ValidateStagingContainment(localMirror, norm, out var full) && File.Exists(full))
            {
                var info = new FileInfo(full);
                if (info.LinkTarget is not null)
                    return (true, $"Symlink forbidden at local mirror path '{norm}'.");
            }
        }

        var (ok, entries, _, _) = await github.GetTreeRecursiveAsync(owner, repo, commitOrBranch, token, ct);
        if (ok && entries.Length > 0)
        {
            var match = entries.FirstOrDefault(e => string.Equals(e.Path, norm, StringComparison.Ordinal));
            if (match is not null &&
                (string.Equals(match.Mode, "120000", StringComparison.Ordinal) ||
                 string.Equals(match.Type, "symlink", StringComparison.OrdinalIgnoreCase) ||
                 string.Equals(match.Type, "commit", StringComparison.OrdinalIgnoreCase)))
            {
                return (true, $"Symlink or submodule forbidden at '{norm}' (mode={match.Mode}, type={match.Type}).");
            }
        }

        return (false, null);
    }

    public async Task<(bool Found, byte[]? Bytes, string? Error)> FetchRawBytesAsync(
        string owner, string repo, string path, string commitOrBranch, string? token, CancellationToken ct)
    {
        if (!DesignArtifactSecurityValidator.ValidateRelativeRepoPath(path, out var norm, out var errCode, out var errMsg))
            return (false, null, $"[{errCode}] {errMsg}");

        var (ok, bytes, _, err) = await github.GetRawFileBytesAsync(owner, repo, norm, commitOrBranch, token, ct);
        if (ok && bytes is { Length: > 0 })
            return (true, bytes, null);

        var localMirror = config["Factory:KnowledgeMirrorPath"];
        if (!string.IsNullOrWhiteSpace(localMirror))
        {
            if (DesignArtifactSecurityValidator.ValidateStagingContainment(localMirror, norm, out var full) && File.Exists(full))
            {
                var info = new FileInfo(full);
                if (info.LinkTarget is not null)
                    return (false, null, $"[{DesignArtifactErrorCodes.SymlinkForbidden}] Symlink forbidden at '{norm}'.");
                return (true, await File.ReadAllBytesAsync(full, ct), null);
            }
        }

        return (false, null, err ?? $"Unable to fetch '{norm}' at ref '{commitOrBranch}' from {owner}/{repo}.");
    }
}

public sealed partial class VisualTargetResolver
{
    private static readonly Regex MarkerRegex = new(
        @"VISUAL_QA_REQUIRED\s+spec=(knowledge/design-targets/[a-z0-9-]+/spec\.json)\s+sha256=([a-f0-9]{64})\s+reference=(knowledge/design-targets/[a-z0-9-]+/[a-z0-9-]+\.(?:html|png))\s+sha256=([a-f0-9]{64})",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly string[] UiExtensions =
        [".html", ".css", ".scss", ".sass", ".less", ".ts", ".tsx", ".jsx", ".vue", ".svelte", ".razor"];

    private readonly IDbContextFactory<FactoryCentralDbContext> _dbFactory;
    private readonly FactoryVaultRegistry _vaults;
    private readonly IConfiguration _config;
    private readonly IKnowledgeArtifactFetcher _fetcher;
    private readonly ControlCenterStore? _store;

    public VisualTargetResolver(
        IDbContextFactory<FactoryCentralDbContext> dbFactory,
        GitHubClientService github,
        FactoryVaultRegistry vaults,
        IConfiguration config,
        IKnowledgeArtifactFetcher? customFetcher = null,
        ControlCenterStore? store = null)
    {
        _dbFactory = dbFactory;
        _vaults = vaults;
        _config = config;
        _fetcher = customFetcher ?? new GitHubKnowledgeArtifactFetcher(github, config);
        _store = store;
    }

    public static string ComputeSha256Hex(byte[] bytes) =>
        Convert.ToHexStringLower(SHA256.HashData(bytes));

    public static bool IsUiChangedFile(string filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath)) return false;
        var norm = filePath.Replace('\\', '/');
        if (norm.EndsWith(".spec.ts", StringComparison.OrdinalIgnoreCase) ||
            norm.EndsWith(".test.ts", StringComparison.OrdinalIgnoreCase))
            return false;
        var ext = Path.GetExtension(norm);
        return UiExtensions.Contains(ext, StringComparer.OrdinalIgnoreCase);
    }

    public static bool TryExtractMarker(string? text, out VisualTargetMarker? marker)
    {
        marker = null;
        if (string.IsNullOrWhiteSpace(text)) return false;
        var m = MarkerRegex.Match(text);
        if (!m.Success) return false;
        marker = new VisualTargetMarker(
            m.Groups[1].Value,
            m.Groups[2].Value.ToLowerInvariant(),
            m.Groups[3].Value,
            m.Groups[4].Value.ToLowerInvariant());
        return true;
    }

    public async Task<ResolvedVisualTarget?> ResolveForTaskAsync(
        string taskId,
        string issueKey,
        IReadOnlyCollection<string>? changedFiles,
        CancellationToken ct)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);

        var jiraTask = await db.JiraTasks.AsNoTracking()
            .FirstOrDefaultAsync(t => t.Id == taskId || t.IssueKey == issueKey, ct);
        var ticketLink = await db.RequirementJiraTickets.AsNoTracking()
            .FirstOrDefaultAsync(t => t.JiraIssueKey == issueKey || t.CorrelationKey == issueKey, ct);

        IncomingRequirement? req = null;
        if (ticketLink is not null)
        {
            req = await db.IncomingRequirements.AsNoTracking()
                .FirstOrDefaultAsync(r => r.RequirementId == ticketLink.RequirementId &&
                                          r.Version == ticketLink.RequirementVersion, ct);
        }
        if (req is null && jiraTask is not null && !string.IsNullOrWhiteSpace(jiraTask.PayloadJson))
        {
            if (TryFindRequirementIdInPayload(jiraTask.PayloadJson, out var parsedReqId))
            {
                req = await db.IncomingRequirements.AsNoTracking()
                    .Where(r => r.RequirementId == parsedReqId)
                    .OrderByDescending(r => r.Version)
                    .FirstOrDefaultAsync(ct);
            }
        }

        // Collect universal design directives from task payload & approved requirement payload
        var hasDirectives = HasAnyDesignDirective(jiraTask?.PayloadJson) ||
                            (req is not null && HasAnyDesignDirective(req.PayloadJson));
        if (hasDirectives)
        {
            return await ResolveUniversalWithDirectivesAsync(db, jiraTask, ticketLink, req, changedFiles, ct);
        }

        // Fallback for requirements/tasks with no explicit external design directives
        VisualTargetMarker? marker = null;
        if (jiraTask is not null && TryExtractMarker(jiraTask.PayloadJson, out var mTask))
            marker = mTask;
        if (marker is null && req is not null && TryExtractMarker(req.PayloadJson, out var mReq))
            marker = mReq;

        var reqId = req?.RequirementId ?? issueKey;
        var reqVersion = req?.Version ?? 1;
        var effectivePayloadJson = req?.PayloadJson ?? jiraTask?.PayloadJson ?? "{}";
        var effectivePayloadHash = !string.IsNullOrWhiteSpace(req?.PayloadHash)
            ? req!.PayloadHash
            : ComputeSha256Hex(Encoding.UTF8.GetBytes(effectivePayloadJson));

        if (marker is null)
        {
            var persisted = await db.ApprovedDesignArtifacts.AsNoTracking()
                .FirstOrDefaultAsync(a => a.RequirementId == reqId &&
                                          a.RequirementVersion == reqVersion &&
                                          a.PayloadHash == effectivePayloadHash, ct);

            var hasUiFiles = changedFiles?.Any(IsUiChangedFile) ?? false;
            var extractedIntent = DesignIntentExtractor.Extract(
                projectId: req?.ProjectId ?? ExtractProjectIdFromJiraKey(issueKey),
                requirementId: reqId,
                requirementVersion: reqVersion,
                payloadHash: effectivePayloadHash,
                payloadJson: effectivePayloadJson,
                changedFiles: changedFiles,
                taskSummary: jiraTask?.Summary,
                taskDescription: ExtractTaskDescriptionFromPayload(jiraTask?.PayloadJson));

            if (persisted is not null)
            {
                if (!persisted.IsUiProject && !hasUiFiles)
                    return null;
                return await BuildTargetFromArtifactWithBlobsAsync(db, persisted, extractedIntent, ticketLink?.TaskId, jiraTask, ct);
            }

            if (!extractedIntent.IsUiProject && !hasUiFiles)
                return null; // Strictly non-UI task

            var uiIntent = extractedIntent.IsUiProject
                ? extractedIntent
                : extractedIntent with { IsUiProject = true };

            var bundle = DesignReferenceGenerator.Generate(uiIntent, req?.KnowledgeCommit);
            var saved = await PersistImmutableArtifactAsync(bundle.Entity, ct);
            return await BuildTargetFromArtifactWithBlobsAsync(db, saved, uiIntent, ticketLink?.TaskId, jiraTask, ct);
        }

        // Fail-closed resolution for pinned VISUAL_QA_REQUIRED target
        var src = await db.RequirementSources.AsNoTracking().FirstOrDefaultAsync(ct);
        var owner = src?.RepoOwner ?? "huynhngocsonuit2000github";
        var repo = src?.RepoName ?? "application-factory-knowledge";
        var commitRef = !string.IsNullOrWhiteSpace(req?.KnowledgeCommit)
            ? req!.KnowledgeCommit
            : (!string.IsNullOrWhiteSpace(req?.GitHubCommitSha) ? req!.GitHubCommitSha : (src?.Branch ?? "main"));

        string? token = null;
        if (src?.CredentialId is { } cid)
        {
            var cred = await db.GitHubCredentials.AsNoTracking().FirstOrDefaultAsync(c => c.Id == cid, ct);
            if (cred is not null && !string.IsNullOrWhiteSpace(cred.ProtectedToken))
            {
                try { token = _vaults.GitHubCredentials.UnprotectString(cred.Id, cred.ProtectedToken); } catch { token = null; }
            }
        }
        else
        {
            var anyCred = await db.GitHubCredentials.AsNoTracking().FirstOrDefaultAsync(ct);
            if (anyCred is not null && !string.IsNullOrWhiteSpace(anyCred.ProtectedToken))
            {
                try { token = _vaults.GitHubCredentials.UnprotectString(anyCred.Id, anyCred.ProtectedToken); } catch { token = null; }
            }
        }

        var (specFound, specBytes, specErr) = await _fetcher.FetchRawBytesAsync(owner, repo, marker.SpecPath, commitRef, token, ct);
        if (!specFound || specBytes is null)
            return FailTarget(req, jiraTask, marker, commitRef, $"Failed fetching pinned visual spec '{marker.SpecPath}' at commit '{commitRef}': {specErr}");

        var actualSpecSha = ComputeSha256Hex(specBytes);
        if (!string.Equals(actualSpecSha, marker.SpecSha256, StringComparison.OrdinalIgnoreCase))
            return FailTarget(req, jiraTask, marker, commitRef,
                $"Spec SHA-256 mismatch for '{marker.SpecPath}': expected {marker.SpecSha256}, actual {actualSpecSha}.");

        var (refFound, refBytes, refErr) = await _fetcher.FetchRawBytesAsync(owner, repo, marker.ReferencePath, commitRef, token, ct);
        if (!refFound || refBytes is null)
            return FailTarget(req, jiraTask, marker, commitRef, $"Failed fetching pinned visual reference '{marker.ReferencePath}' at commit '{commitRef}': {refErr}");

        var actualRefSha = ComputeSha256Hex(refBytes);
        if (!string.Equals(actualRefSha, marker.ReferenceSha256, StringComparison.OrdinalIgnoreCase))
            return FailTarget(req, jiraTask, marker, commitRef,
                $"Reference SHA-256 mismatch for '{marker.ReferencePath}': expected {marker.ReferenceSha256}, actual {actualRefSha}.");

        var (scriptFound, scriptBytes, _) = await _fetcher.FetchRawBytesAsync(owner, repo, "scripts/visual-qa.cjs", commitRef, token, ct);
        if (!scriptFound || scriptBytes is null)
            (_, scriptBytes, _) = await _fetcher.FetchRawBytesAsync(owner, repo, "scripts/visual-qa.cjs", src?.Branch ?? "main", token, ct);

        var scriptSha = scriptBytes is { Length: > 0 } ? ComputeSha256Hex(scriptBytes) : null;

        // Parse spec.json and expand matrix deterministically
        var refHtml = Encoding.UTF8.GetString(refBytes);
        var parsed = ParseSpec(specBytes, refHtml, marker, req, jiraTask, commitRef, scriptBytes, scriptSha);

        var pinnedIntent = DesignIntentExtractor.Extract(
            projectId: req?.ProjectId ?? parsed.TargetId,
            requirementId: parsed.RequirementId,
            requirementVersion: parsed.RequirementVersion,
            payloadHash: parsed.PayloadHash,
            payloadJson: effectivePayloadJson,
            changedFiles: changedFiles,
            taskSummary: jiraTask?.Summary,
            taskDescription: null);

        var pinnedEntity = new ApprovedDesignArtifact
        {
            Id = $"DES-{parsed.RequirementId}-v{parsed.RequirementVersion}-{(parsed.PayloadHash.Length >= 8 ? parsed.PayloadHash[..8] : parsed.PayloadHash)}",
            RequirementId = parsed.RequirementId,
            RequirementVersion = parsed.RequirementVersion,
            PayloadHash = parsed.PayloadHash,
            ProjectId = req?.ProjectId ?? parsed.TargetId,
            TargetId = parsed.TargetId,
            ArtifactSource = DesignArtifactSources.PinnedKnowledge,
            IsUiProject = true,
            UiFrameworkHint = pinnedIntent.UiFrameworkHint,
            AppArchetype = pinnedIntent.AppArchetype,
            BrandName = pinnedIntent.BrandName,
            DesignIntentJson = JsonSerializer.Serialize(pinnedIntent, Application.Contracts.FactoryJson.Options),
            DesignSpecJson = Encoding.UTF8.GetString(specBytes),
            DesignSpecSha256 = parsed.SpecSha256,
            ReferenceHtml = refHtml,
            ReferenceHtmlSha256 = parsed.ReferenceSha256,
            ComponentSpecsJson = JsonSerializer.Serialize(pinnedIntent.Components, Application.Contracts.FactoryJson.Options),
            AcceptanceCriteriaJson = JsonSerializer.Serialize(pinnedIntent.AcceptanceChecklist, Application.Contracts.FactoryJson.Options),
            RoutesJson = JsonSerializer.Serialize(pinnedIntent.Screens, Application.Contracts.FactoryJson.Options),
            PromptGuidance = parsed.PromptGuidance,
            KnowledgeCommit = commitRef,
            SpecPath = marker.SpecPath,
            ReferencePath = marker.ReferencePath,
            CreatedAtUtc = DateTimeOffset.UtcNow.ToString("O")
        };

        var savedPinned = await PersistImmutableArtifactAsync(pinnedEntity, ct);
        return parsed with
        {
            DesignArtifactId = savedPinned.Id,
            ArtifactSource = savedPinned.ArtifactSource,
            DesignIntentJson = savedPinned.DesignIntentJson,
            ComponentSpecsJson = savedPinned.ComponentSpecsJson
        };
    }

    /// <summary>
    /// Generates or verifies and persists the immutable ApprovedDesignArtifact for an incoming approved requirement.
    /// </summary>
    public async Task<ApprovedDesignArtifact> EnsureDesignArtifactForRequirementAsync(
        IncomingRequirement req,
        CancellationToken ct = default)
    {
        var result = await ValidateAndImportForRequirementAsync(req, configuredKnowledgeRepoUrl: null, token: null, ct: ct);
        if (!result.Success)
            throw new DesignArtifactValidationException(
                result.ErrorCode ?? DesignArtifactErrorCodes.ManifestInvalid,
                result.ErrorMessage ?? "Design artifact validation failed.");

        if (result.Artifact is not null)
            return result.Artifact;

        var intent = DesignIntentExtractor.Extract(
            req.ProjectId, req.RequirementId, req.Version, req.PayloadHash, req.PayloadJson);
        var bundle = DesignReferenceGenerator.Generate(intent, req.KnowledgeCommit);
        return await PersistImmutableArtifactAsync(bundle.Entity, ct);
    }

    private async Task<ApprovedDesignArtifact> PersistImmutableArtifactAsync(ApprovedDesignArtifact artifact, CancellationToken ct)
    {
        if (_store is not null)
            return _store.SaveApprovedDesignArtifactImmutable(artifact);

        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var existing = await db.ApprovedDesignArtifacts.FirstOrDefaultAsync(a =>
            a.RequirementId == artifact.RequirementId &&
            a.RequirementVersion == artifact.RequirementVersion &&
            a.PayloadHash == artifact.PayloadHash, ct);
        if (existing is not null)
            return existing;

        db.ApprovedDesignArtifacts.Add(artifact);
        await db.SaveChangesAsync(ct);
        return artifact;
    }

    private static ResolvedVisualTarget BuildTargetFromArtifact(
        ApprovedDesignArtifact artifact,
        ExtractedDesignIntent fallbackIntent)
    {
        var specBytes = Encoding.UTF8.GetBytes(artifact.DesignSpecJson);
        var refBytes = Encoding.UTF8.GetBytes(artifact.ReferenceHtml);
        var tolerancePx = 8;
        var checks = Array.Empty<string>();
        var coreRegions = new List<string>();
        var cases = new List<VisualTargetCaseSpec>();

        try
        {
            using var doc = JsonDocument.Parse(specBytes);
            var root = doc.RootElement;
            tolerancePx = root.TryGetProperty("tolerancePx", out var tolEl) && tolEl.TryGetInt32(out var t) ? t : 8;
            checks = ReadStringArray(root, "checks");
            if (root.TryGetProperty("regions", out var regEl) && regEl.ValueKind == JsonValueKind.Array)
            {
                foreach (var r in regEl.EnumerateArray())
                {
                    if (r.TryGetProperty("id", out var rid) && !string.IsNullOrWhiteSpace(rid.GetString()))
                        coreRegions.Add(rid.GetString()!);
                }
            }

            var themes = ReadStringArray(root, "themes");
            if (themes.Length == 0) themes = ["light", "dark"];

            var viewports = new List<(string Name, int Width, int Height)>();
            if (root.TryGetProperty("viewports", out var vpEl) && vpEl.ValueKind == JsonValueKind.Array)
            {
                foreach (var v in vpEl.EnumerateArray())
                {
                    var vn = v.TryGetProperty("name", out var vne) ? vne.GetString() ?? "desktop" : "desktop";
                    var vw = v.TryGetProperty("width", out var vwe) && vwe.TryGetInt32(out var wi) ? wi : 1440;
                    var vh = v.TryGetProperty("height", out var vhe) && vhe.TryGetInt32(out var hi) ? hi : 900;
                    viewports.Add((vn, vw, vh));
                }
            }
            if (viewports.Count == 0) viewports.Add(("desktop", 1440, 900));

            if (root.TryGetProperty("screens", out var scrEl) && scrEl.ValueKind == JsonValueKind.Array)
            {
                var firstScr = true;
                foreach (var s in scrEl.EnumerateArray())
                {
                    var sId = s.TryGetProperty("id", out var idE) ? idE.GetString() ?? "home" : "home";
                    var required = !s.TryGetProperty("required", out var reqE) || reqE.GetBoolean();
                    if (required || firstScr)
                    {
                        foreach (var (_, vw, vh) in viewports)
                        {
                            foreach (var theme in themes)
                                cases.Add(new VisualTargetCaseSpec($"{sId}/{vw}x{vh}/{theme}", sId, vw, vh, theme, true, null));
                        }
                    }
                    else
                    {
                        var dVp = viewports[0];
                        var mVp = viewports[^1];
                        cases.Add(new VisualTargetCaseSpec($"{sId}/{mVp.Width}x{mVp.Height}/{themes[0]}", sId, mVp.Width, mVp.Height, themes[0], false, sId));
                        cases.Add(new VisualTargetCaseSpec($"{sId}/{dVp.Width}x{dVp.Height}/{themes[^1]}", sId, dVp.Width, dVp.Height, themes[^1], false, sId));
                    }
                    firstScr = false;
                }
            }
        }
        catch { }

        if (coreRegions.Count == 0)
            coreRegions.AddRange(["header", "navigation", "content", "primaryCard"]);

        if (cases.Count == 0)
        {
            cases.Add(new VisualTargetCaseSpec("home/1440x900/light", "home", 1440, 900, "light", true, null));
            cases.Add(new VisualTargetCaseSpec("home/375x812/dark", "home", 375, 812, "dark", true, null));
        }

        var guidance = string.IsNullOrWhiteSpace(artifact.PromptGuidance)
            ? DesignReferenceGenerator.BuildPromptGuidance(fallbackIntent, artifact.DesignSpecSha256, artifact.ReferenceHtmlSha256)
            : artifact.PromptGuidance;

        return new ResolvedVisualTarget(
            VisualQaRequired: true,
            TargetId: artifact.TargetId,
            KnowledgeCommit: artifact.KnowledgeCommit,
            RequirementId: artifact.RequirementId,
            RequirementVersion: artifact.RequirementVersion,
            PayloadHash: artifact.PayloadHash,
            SpecPath: artifact.SpecPath,
            SpecSha256: artifact.DesignSpecSha256,
            SpecBytes: specBytes,
            ReferencePath: artifact.ReferencePath,
            ReferenceSha256: artifact.ReferenceHtmlSha256,
            ReferenceBytes: refBytes,
            VerifierScriptBytes: null,
            VerifierScriptSha256: null,
            ExpectedCaseCount: cases.Count,
            TolerancePx: tolerancePx,
            Checks: checks,
            CoreRegions: coreRegions.ToArray(),
            Cases: cases.ToArray(),
            PromptGuidance: guidance,
            ResolutionError: null,
            DesignArtifactId: artifact.Id,
            ArtifactSource: artifact.ArtifactSource,
            DesignIntentJson: artifact.DesignIntentJson,
            ComponentSpecsJson: artifact.ComponentSpecsJson);
    }

    private static string ExtractProjectIdFromJiraKey(string issueKey)
    {
        if (string.IsNullOrWhiteSpace(issueKey)) return "web-app";
        var idx = issueKey.IndexOf('-');
        var prefix = idx > 0 ? issueKey[..idx] : issueKey;
        return Regex.Replace(prefix.ToLowerInvariant(), @"[^a-z0-9-]", "");
    }

    private static string? ExtractTaskDescriptionFromPayload(string? payloadJson)
    {
        if (string.IsNullOrWhiteSpace(payloadJson)) return null;
        try
        {
            using var doc = JsonDocument.Parse(payloadJson);
            if (doc.RootElement.TryGetProperty("description", out var d) && d.ValueKind == JsonValueKind.String)
                return d.GetString();
        }
        catch { }
        return null;
    }

    private static ResolvedVisualTarget FailTarget(
        IncomingRequirement? req, JiraTask? jiraTask, VisualTargetMarker marker, string commitRef, string error) =>
        new(
            VisualQaRequired: true,
            TargetId: marker.SpecPath.Split('/', StringSplitOptions.RemoveEmptyEntries).ElementAtOrDefault(2) ?? "unknown",
            KnowledgeCommit: commitRef,
            RequirementId: req?.RequirementId ?? jiraTask?.IssueKey ?? "",
            RequirementVersion: req?.Version ?? 1,
            PayloadHash: req?.PayloadHash ?? "",
            SpecPath: marker.SpecPath,
            SpecSha256: marker.SpecSha256,
            SpecBytes: [],
            ReferencePath: marker.ReferencePath,
            ReferenceSha256: marker.ReferenceSha256,
            ReferenceBytes: [],
            VerifierScriptBytes: null,
            VerifierScriptSha256: null,
            ExpectedCaseCount: 0,
            TolerancePx: 8,
            Checks: [],
            CoreRegions: [],
            Cases: [],
            PromptGuidance: string.Empty,
            ResolutionError: error);

    private static ResolvedVisualTarget ParseSpec(
        byte[] specBytes,
        string referenceHtml,
        VisualTargetMarker marker,
        IncomingRequirement? req,
        JiraTask? jiraTask,
        string commitRef,
        byte[]? scriptBytes,
        string? scriptSha)
    {
        using var doc = JsonDocument.Parse(specBytes);
        var root = doc.RootElement;
        var targetId = root.TryGetProperty("id", out var idEl) ? idEl.GetString() ?? "target" : "target";
        var tolerancePx = root.TryGetProperty("tolerancePx", out var tolEl) && tolEl.TryGetInt32(out var t) ? t : 8;

        var coreStates = ReadStringArray(root, "coreStates");
        var extraStates = ReadStringArray(root, "extraStates");
        var checks = ReadStringArray(root, "checks");

        var themes = root.TryGetProperty("themes", out var thEl) && thEl.ValueKind == JsonValueKind.Array
            ? thEl.EnumerateArray().Select(x => x.GetString() ?? "").Where(x => x.Length > 0).ToArray()
            : ["light", "dark"];

        var viewports = new List<(string Name, int Width, int Height)>();
        if (root.TryGetProperty("viewports", out var vpEl) && vpEl.ValueKind == JsonValueKind.Array)
        {
            foreach (var v in vpEl.EnumerateArray())
            {
                var name = v.TryGetProperty("name", out var vn) ? vn.GetString() ?? "desktop" : "desktop";
                var w = v.TryGetProperty("width", out var vw) && vw.TryGetInt32(out var wi) ? wi : 1440;
                var h = v.TryGetProperty("height", out var vh) && vh.TryGetInt32(out var hi) ? hi : 900;
                viewports.Add((name, w, h));
            }
        }
        if (viewports.Count == 0)
            viewports.Add(("desktop", 1440, 900));

        var cases = new List<VisualTargetCaseSpec>();
        foreach (var state in coreStates)
        {
            foreach (var (_, w, h) in viewports)
            {
                foreach (var theme in themes)
                {
                    cases.Add(new VisualTargetCaseSpec($"{state}/{w}x{h}/{theme}", state, w, h, theme, true, null));
                }
            }
        }

        // Match scripts/visual-qa.cjs matrix(): extraStates tested on [viewports.at(-1), themes[0]] & [viewports[0], themes.at(-1)]
        var firstVp = viewports[0];
        var lastVp = viewports[^1];
        foreach (var extra in extraStates)
        {
            cases.Add(new VisualTargetCaseSpec(
                $"{extra}/{lastVp.Width}x{lastVp.Height}/{themes[0]}", extra, lastVp.Width, lastVp.Height, themes[0], false, extra));
            cases.Add(new VisualTargetCaseSpec(
                $"{extra}/{firstVp.Width}x{firstVp.Height}/{themes[^1]}", extra, firstVp.Width, firstVp.Height, themes[^1], false, extra));
        }

        var guidance = BuildPromptGuidance(targetId, marker, commitRef, tolerancePx, coreStates, extraStates, checks, referenceHtml);

        return new ResolvedVisualTarget(
            VisualQaRequired: true,
            TargetId: targetId,
            KnowledgeCommit: commitRef,
            RequirementId: req?.RequirementId ?? jiraTask?.IssueKey ?? "",
            RequirementVersion: req?.Version ?? 1,
            PayloadHash: req?.PayloadHash ?? ComputeSha256Hex(Encoding.UTF8.GetBytes(jiraTask?.PayloadJson ?? "{}")),
            SpecPath: marker.SpecPath,
            SpecSha256: marker.SpecSha256,
            SpecBytes: specBytes,
            ReferencePath: marker.ReferencePath,
            ReferenceSha256: marker.ReferenceSha256,
            ReferenceBytes: Encoding.UTF8.GetBytes(referenceHtml),
            VerifierScriptBytes: scriptBytes,
            VerifierScriptSha256: scriptSha,
            ExpectedCaseCount: cases.Count,
            TolerancePx: tolerancePx,
            Checks: checks,
            CoreRegions: ["header", "content", "primaryCard", "navigation"],
            Cases: cases.ToArray(),
            PromptGuidance: guidance,
            ResolutionError: null);
    }

    private static string BuildPromptGuidance(
        string targetId,
        VisualTargetMarker marker,
        string commitRef,
        int tolerancePx,
        string[] coreStates,
        string[] extraStates,
        string[] checks,
        string referenceHtml)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"PINNED VISUAL DESIGN TARGET: {targetId} (Knowledge commit: {commitRef})");
        sb.AppendLine($"Spec: {marker.SpecPath} (sha256: {marker.SpecSha256})");
        sb.AppendLine($"Reference: {marker.ReferencePath} (sha256: {marker.ReferenceSha256})");
        sb.AppendLine($"Core States ({coreStates.Length}): {string.Join(", ", coreStates)}");
        sb.AppendLine($"Extra States ({extraStates.Length}): {string.Join(", ", extraStates)}");
        sb.AppendLine($"Total Mandatory Matrix Cases: {coreStates.Length * 3 * 2 + extraStates.Length * 2}; Region Geometry Tolerance: <= {tolerancePx} CSS px");
        sb.AppendLine($"Required Checks: {string.Join(", ", checks)}");
        sb.AppendLine("APPROVED REFERENCE HTML & CSS (IMPLEMENT EXACT LAYOUT, TOKENS, TYPOGRAPHY, SPACING & HIERARCHY, NOT SUPERFICIAL CSS TWEAKS):");
        sb.AppendLine(referenceHtml.Length > 12000 ? referenceHtml[..12000] : referenceHtml);
        return sb.ToString();
    }

    private static string[] ReadStringArray(JsonElement root, string prop)
    {
        if (!root.TryGetProperty(prop, out var arr) || arr.ValueKind != JsonValueKind.Array)
            return [];
        return arr.EnumerateArray().Select(x => x.GetString() ?? "").Where(x => x.Length > 0).ToArray();
    }

    private static bool TryFindRequirementIdInPayload(string payloadJson, out string requirementId)
    {
        requirementId = string.Empty;
        var m = Regex.Match(payloadJson, @"REQ-[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}", RegexOptions.IgnoreCase);
        if (!m.Success) return false;
        requirementId = m.Value;
        return true;
    }
}
