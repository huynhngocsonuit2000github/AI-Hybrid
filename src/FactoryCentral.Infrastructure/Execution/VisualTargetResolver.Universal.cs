using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using FactoryCentral.Application.Contracts;
using FactoryCentral.Domain.Execution;
using FactoryCentral.Domain.Requirements;
using FactoryCentral.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace FactoryCentral.Infrastructure.Execution;

public sealed partial class VisualTargetResolver
{
    private sealed record ParsedManifestDirective(
        string RawDirective,
        string? ManifestPath,
        string? ManifestSha256,
        string? DeclaredVersion,
        string? SpecPath,
        string? SpecSha256,
        string? ReferencePath,
        string? ReferenceSha256,
        bool HasInlineManifest,
        bool IsLegacySpecPair);

    private sealed record RawTaskDirectiveInfo(
        string TaskId,
        string TaskTitle,
        bool ExplicitNonUi,
        bool VisualQaRequired,
        List<string> ScreenIds,
        string[] TechnicalRequirements,
        string Description);

    private static readonly Regex DirectiveTagRegex = new(
        @"(DESIGN_ARTIFACT_MANIFEST|VISUAL_QA_REQUIRED|DESIGN_SCREENS)\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public static bool HasAnyDesignDirective(string? payloadJson)
    {
        if (string.IsNullOrWhiteSpace(payloadJson))
            return false;
        if (DirectiveTagRegex.IsMatch(payloadJson))
            return true;
        try
        {
            using var doc = JsonDocument.Parse(payloadJson);
            if (doc.RootElement.ValueKind == JsonValueKind.Object &&
                doc.RootElement.TryGetProperty("designArtifacts", out var da) &&
                da.ValueKind == JsonValueKind.Object)
            {
                return true;
            }
        }
        catch { }
        return false;
    }

    /// <summary>
    /// Validates, downloads from the pinned Knowledge commit, cryptographically verifies, and stores
    /// all referenced design manifests, screen mockups, variants, and HTML prototypes fail-closed.
    /// </summary>
    public async Task<DesignArtifactValidationResult> ValidateAndImportForRequirementAsync(
        IncomingRequirement req,
        string? configuredKnowledgeRepoUrl = null,
        string? token = null,
        CancellationToken ct = default)
    {
        var pinnedCommit = !string.IsNullOrWhiteSpace(req.KnowledgeCommit)
            ? req.KnowledgeCommit
            : req.GitHubCommitSha;

        return await ValidatePayloadCoreAsync(
            payloadJson: req.PayloadJson,
            projectId: req.ProjectId,
            requirementId: req.RequirementId,
            requirementVersion: req.Version,
            payloadHash: req.PayloadHash,
            pinnedCommit: pinnedCommit,
            sourceBlobUrl: req.GitHubBlobUrl,
            configuredKnowledgeRepoUrl: configuredKnowledgeRepoUrl,
            token: token,
            jiraTask: null,
            persistToDb: true,
            ct: ct);
    }

    public async Task<DesignArtifactValidationResult> ValidateDryRunOnlyAsync(
        IncomingRequirement req,
        string? configuredKnowledgeRepoUrl = null,
        string? token = null,
        CancellationToken ct = default)
    {
        var pinnedCommit = !string.IsNullOrWhiteSpace(req.KnowledgeCommit)
            ? req.KnowledgeCommit
            : req.GitHubCommitSha;

        return await ValidatePayloadCoreAsync(
            payloadJson: req.PayloadJson,
            projectId: req.ProjectId,
            requirementId: req.RequirementId,
            requirementVersion: req.Version,
            payloadHash: req.PayloadHash,
            pinnedCommit: pinnedCommit,
            sourceBlobUrl: req.GitHubBlobUrl,
            configuredKnowledgeRepoUrl: configuredKnowledgeRepoUrl,
            token: token,
            jiraTask: null,
            persistToDb: false,
            ct: ct);
    }

    private async Task<ResolvedVisualTarget?> ResolveUniversalWithDirectivesAsync(
        FactoryCentralDbContext db,
        JiraTask? jiraTask,
        RequirementJiraTicket? ticketLink,
        IncomingRequirement? req,
        IReadOnlyCollection<string>? changedFiles,
        CancellationToken ct)
    {
        var effectivePayloadJson = req?.PayloadJson ?? jiraTask?.PayloadJson ?? "{}";
        var effectiveReqId = req?.RequirementId ?? jiraTask?.IssueKey ?? "unknown";
        var effectiveVer = req?.Version ?? 1;
        var effectivePayloadHash = !string.IsNullOrWhiteSpace(req?.PayloadHash)
            ? req!.PayloadHash
            : ComputeSha256Hex(Encoding.UTF8.GetBytes(effectivePayloadJson));
        var pinnedCommit = !string.IsNullOrWhiteSpace(req?.KnowledgeCommit)
            ? req!.KnowledgeCommit
            : req?.GitHubCommitSha;

        var existingPinned = await db.ApprovedDesignArtifacts.AsNoTracking()
            .FirstOrDefaultAsync(a => a.RequirementId == effectiveReqId &&
                                      a.RequirementVersion == effectiveVer &&
                                      a.PayloadHash == effectivePayloadHash &&
                                      a.ArtifactSource == DesignArtifactSources.PinnedKnowledge &&
                                      a.ManifestJson != null, ct);
        if (existingPinned is not null)
        {
            var preIntent = DesignIntentExtractor.Extract(
                projectId: existingPinned.ProjectId,
                requirementId: existingPinned.RequirementId,
                requirementVersion: existingPinned.RequirementVersion,
                payloadHash: existingPinned.PayloadHash,
                payloadJson: effectivePayloadJson,
                changedFiles: changedFiles,
                taskSummary: jiraTask?.Summary,
                taskDescription: ExtractTaskDescriptionFromPayload(jiraTask?.PayloadJson));
            return await BuildTargetFromArtifactWithBlobsAsync(
                db, existingPinned, preIntent, ticketLink?.TaskId, jiraTask, ct);
        }

        var validation = await ValidatePayloadCoreAsync(
            payloadJson: effectivePayloadJson,
            projectId: req?.ProjectId ?? ExtractProjectIdFromJiraKey(jiraTask?.IssueKey ?? effectiveReqId),
            requirementId: effectiveReqId,
            requirementVersion: effectiveVer,
            payloadHash: effectivePayloadHash,
            pinnedCommit: pinnedCommit,
            sourceBlobUrl: req?.GitHubBlobUrl,
            configuredKnowledgeRepoUrl: null,
            token: null,
            jiraTask: jiraTask,
            persistToDb: req is not null || jiraTask is not null,
            ct: ct);

        if (!validation.Success)
        {
            return new ResolvedVisualTarget(
                VisualQaRequired: true,
                TargetId: validation.Manifest?.DesignArtifactId ?? "unknown",
                KnowledgeCommit: pinnedCommit ?? "",
                RequirementId: effectiveReqId,
                RequirementVersion: effectiveVer,
                PayloadHash: effectivePayloadHash,
                SpecPath: validation.Manifest?.Spec?.Path ?? validation.Manifest?.ManifestPath ?? "",
                SpecSha256: validation.Manifest?.Spec?.Sha256 ?? validation.Manifest?.ManifestSha256 ?? "",
                SpecBytes: [],
                ReferencePath: validation.Manifest?.ReferenceHtml?.Path ?? "",
                ReferenceSha256: validation.Manifest?.ReferenceHtml?.Sha256 ?? "",
                ReferenceBytes: [],
                VerifierScriptBytes: null,
                VerifierScriptSha256: null,
                ExpectedCaseCount: 0,
                TolerancePx: 8,
                Checks: [],
                CoreRegions: [],
                Cases: [],
                PromptGuidance: string.Empty,
                ResolutionError: validation.ErrorMessage ?? "Design artifact resolution failed.",
                DesignArtifactId: validation.Artifact?.Id,
                ErrorCode: validation.ErrorCode);
        }

        if (!validation.IsVisualRequirement || validation.Artifact is null || validation.Manifest is null || !validation.Manifest.VisualRequired)
            return null;

        var taskIdHint = ticketLink?.TaskId;
        var taskTitleHint = jiraTask?.Summary;
        var boundScreens = validation.Manifest.ResolveScreensForTask(taskIdHint, taskTitleHint);

        // If task-specific Jira ticket has explicit DESIGN_SCREENS in its own payload/description, honor it strictly
        if (jiraTask is not null && !string.IsNullOrWhiteSpace(jiraTask.PayloadJson))
        {
            if (TryParseTaskScreenDirectiveFromJson(jiraTask.PayloadJson, out var taskExplicitNonUi, out var taskExplicitScreens, out var errCode, out var errMsg))
            {
                if (!string.IsNullOrEmpty(errCode))
                {
                    return FailUniversal(validation.Artifact, pinnedCommit ?? "", errCode, errMsg!);
                }
                if (taskExplicitNonUi)
                    return null;
                if (taskExplicitScreens.Count > 0)
                {
                    var unknown = taskExplicitScreens
                        .Where(s => validation.Manifest.Screens.All(ms => !string.Equals(ms.ScreenId, s, StringComparison.OrdinalIgnoreCase)))
                        .ToList();
                    if (unknown.Count > 0)
                    {
                        return FailUniversal(validation.Artifact, pinnedCommit ?? "", DesignArtifactErrorCodes.ScreenBindingInvalid,
                            $"Task '{jiraTask.IssueKey}' binds unknown screenIds [{string.Join(", ", unknown)}] not defined in manifest '{validation.Manifest.DesignArtifactId}'.");
                    }
                    var set = new HashSet<string>(taskExplicitScreens, StringComparer.OrdinalIgnoreCase);
                    boundScreens = validation.Manifest.Screens.Where(s => set.Contains(s.ScreenId)).ToList();
                }
            }
        }

        var binding = validation.Manifest.TaskBindings.FirstOrDefault(b =>
            (!string.IsNullOrWhiteSpace(taskIdHint) && string.Equals(b.TaskId, taskIdHint, StringComparison.OrdinalIgnoreCase)) ||
            (!string.IsNullOrWhiteSpace(taskTitleHint) && string.Equals(b.TaskTitle, taskTitleHint, StringComparison.OrdinalIgnoreCase)));
        var hasUiFiles = changedFiles?.Any(IsUiChangedFile) ?? false;
        if (binding is { ExplicitNonUi: true } || (binding is not null && !binding.IsVisualTask && !hasUiFiles))
            return null;

        if (boundScreens.Count == 0 && !hasUiFiles)
            return null;

        var boundAssets = boundScreens.SelectMany(s => s.SafeAssets).ToList();
        var fallbackIntent = DesignIntentExtractor.Extract(
            projectId: validation.Artifact.ProjectId,
            requirementId: validation.Artifact.RequirementId,
            requirementVersion: validation.Artifact.RequirementVersion,
            payloadHash: validation.Artifact.PayloadHash,
            payloadJson: effectivePayloadJson,
            changedFiles: changedFiles,
            taskSummary: jiraTask?.Summary,
            taskDescription: ExtractTaskDescriptionFromPayload(jiraTask?.PayloadJson));

        return await BuildTargetFromUniversalArtifactAsync(
            validation.Artifact,
            validation.Manifest,
            boundScreens,
            boundAssets,
            fallbackIntent,
            ct);
    }

    private async Task<ResolvedVisualTarget?> BuildTargetFromArtifactWithBlobsAsync(
        FactoryCentralDbContext db,
        ApprovedDesignArtifact persisted,
        ExtractedDesignIntent fallbackIntent,
        string? taskIdHint,
        JiraTask? jiraTask,
        CancellationToken ct)
    {
        if (!string.IsNullOrWhiteSpace(persisted.ManifestJson))
        {
            try
            {
                var manifest = JsonSerializer.Deserialize<DesignArtifactManifest>(persisted.ManifestJson, FactoryJson.Options);
                if (manifest is not null)
                {
                    var boundScreens = manifest.ResolveScreensForTask(taskIdHint, jiraTask?.Summary);
                    var bBinding = manifest.TaskBindings.FirstOrDefault(b =>
                        (!string.IsNullOrWhiteSpace(taskIdHint) && string.Equals(b.TaskId, taskIdHint, StringComparison.OrdinalIgnoreCase)) ||
                        (!string.IsNullOrWhiteSpace(jiraTask?.Summary) && string.Equals(b.TaskTitle, jiraTask!.Summary, StringComparison.OrdinalIgnoreCase)));
                    if (bBinding is { ExplicitNonUi: true })
                        return null;
                    var hasUiChanged = jiraTask is null && boundScreens.Count == 0;
                    if (boundScreens.Count == 0 && bBinding is { IsVisualTask: false })
                        return null;
                    var boundAssets = boundScreens.SelectMany(s => s.SafeAssets).ToList();
                    // Re-verify persisted asset hashes from disk (or Knowledge repo on recovery)
                    foreach (var asset in boundAssets)
                    {
                        var bytes = DesignArtifactBlobStore.TryReadVerifiedBlob(_config, asset.Sha256, out var err);
                        if (err is not null)
                            return FailUniversal(persisted, persisted.KnowledgeCommit, DesignArtifactErrorCodes.HashMismatch, err);
                        if (bytes is null)
                        {
                            var rehydrated = await RehydrateAssetFromPinnedKnowledgeAsync(db, persisted, asset.Path, asset.Sha256, ct);
                            if (!rehydrated.Ok)
                                return FailUniversal(persisted, persisted.KnowledgeCommit, rehydrated.ErrorCode!, rehydrated.ErrorMessage!);
                        }
                    }

                    return await BuildTargetFromUniversalArtifactAsync(persisted, manifest, boundScreens, boundAssets, fallbackIntent, ct);
                }
            }
            catch (JsonException) { }
        }

        return BuildTargetFromArtifact(persisted, fallbackIntent);
    }

    private async Task<(bool Ok, byte[]? Bytes, string? ErrorCode, string? ErrorMessage)> RehydrateAssetFromPinnedKnowledgeAsync(
        FactoryCentralDbContext db,
        ApprovedDesignArtifact artifact,
        string repoPath,
        string expectedSha256,
        CancellationToken ct)
    {
        var (owner, repo, _, token, _) = await ResolveRepoAndTokenAsync(db, sourceBlobUrl: null, null, artifact.RequirementId, ct);
        if (string.IsNullOrWhiteSpace(artifact.KnowledgeCommit))
            return (false, null, DesignArtifactErrorCodes.AssetMissing, $"Missing local blob '{expectedSha256}' and no pinned knowledgeCommit to recover '{repoPath}'.");

        var (isSym, symErr) = await _fetcher.CheckIsSymlinkAsync(owner, repo, repoPath, artifact.KnowledgeCommit, token, ct);
        if (isSym || !string.IsNullOrWhiteSpace(symErr))
            return (false, null, DesignArtifactErrorCodes.SymlinkForbidden, symErr ?? $"Symlink forbidden at '{repoPath}'.");

        var (found, bytes, err) = await _fetcher.FetchRawBytesAsync(owner, repo, repoPath, artifact.KnowledgeCommit, token, ct);
        if (!found || bytes is null)
            return (false, null, DesignArtifactErrorCodes.AssetMissing, err ?? $"Failed recovering '{repoPath}' at commit '{artifact.KnowledgeCommit}'.");

        if (!DesignArtifactSecurityValidator.VerifyAssetBytes(bytes, expectedSha256, repoPath, out var actual, out _, out _, out _, out var code, out var msg))
            return (false, null, code, msg);

        DesignArtifactBlobStore.SaveImmutableBlob(_config, bytes, actual);
        return (true, bytes, null, null);
    }

    private async Task<DesignArtifactValidationResult> ValidatePayloadCoreAsync(
        string payloadJson,
        string projectId,
        string requirementId,
        int requirementVersion,
        string payloadHash,
        string? pinnedCommit,
        string? sourceBlobUrl,
        string? configuredKnowledgeRepoUrl,
        string? token,
        JiraTask? jiraTask,
        bool persistToDb,
        CancellationToken ct)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);

        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(payloadJson) ? "{}" : payloadJson);
        }
        catch (JsonException ex)
        {
            return DesignArtifactValidationResult.Fail(DesignArtifactErrorCodes.ManifestInvalid, $"Invalid JSON payload: {ex.Message}");
        }

        using (doc)
        {
            var root = doc.RootElement;
            var (owner, repo, configuredRepoUrl, resolvedToken, repoAuthError) =
                await ResolveRepoAndTokenAsync(db, sourceBlobUrl, configuredKnowledgeRepoUrl, payloadJson, ct);
            token ??= resolvedToken;

            var payloadCommit = ReadJsonString(root, "knowledgeCommit");
            if (string.IsNullOrWhiteSpace(pinnedCommit))
                pinnedCommit = !string.IsNullOrWhiteSpace(payloadCommit) ? payloadCommit : ReadJsonString(root, "sourceCommit");

            var directives = new List<ParsedManifestDirective>();
            var taskBindings = new List<DesignTaskBinding>();
            var rawTaskInfos = CollectTaskDirectives(root, jiraTask);

            // Scan root technicalRequirements & acceptanceCriteria for DESIGN_ARTIFACT_MANIFEST / VISUAL_QA_REQUIRED
            foreach (var tr in ReadStringArray(root, "technicalRequirements").Concat(ReadStringArray(root, "acceptanceCriteria")))
            {
                if (!ContainsAnyDirective(tr)) continue;
                var parsed = TryParseDirectiveString(tr, out var isScreenDirective, out var screensList, out var explicitNonUi, out var dCode, out var dErr);
                if (!string.IsNullOrEmpty(dCode))
                    return DesignArtifactValidationResult.Fail(dCode, dErr!);
                if (isScreenDirective && !explicitNonUi && screensList.Count > 0)
                {
                    // Allowed at root as default screen scope
                }
                if (parsed is not null)
                    directives.Add(parsed);
            }

            // Scan task technicalRequirements
            foreach (var t in rawTaskInfos)
            {
                foreach (var tr in t.TechnicalRequirements)
                {
                    if (!ContainsAnyDirective(tr)) continue;
                    var parsed = TryParseDirectiveString(tr, out _, out _, out _, out var dCode, out var dErr);
                    if (!string.IsNullOrEmpty(dCode))
                        return DesignArtifactValidationResult.Fail(dCode, dErr!);
                    if (parsed is not null)
                        directives.Add(parsed);
                }
            }

            var hasInlineJsonObj = root.TryGetProperty("designArtifacts", out var designArtifactsEl) &&
                                   designArtifactsEl.ValueKind == JsonValueKind.Object;

            if (directives.Count == 0 && !hasInlineJsonObj)
            {
                if (rawTaskInfos.Any(t => t.ScreenIds.Count > 0))
                    return DesignArtifactValidationResult.Fail(
                        DesignArtifactErrorCodes.ScreenBindingInvalid,
                        "Task declares DESIGN_SCREENS screenIds, but requirement declares no DESIGN_ARTIFACT_MANIFEST or designArtifacts.");

                // Pure historical/text/non-UI requirement without external pinned design artifacts
                return DesignArtifactValidationResult.NotVisual();
            }

            if (!string.IsNullOrWhiteSpace(repoAuthError))
                return DesignArtifactValidationResult.Fail(DesignArtifactErrorCodes.OriginUnauthorized, repoAuthError);

            if (string.IsNullOrWhiteSpace(pinnedCommit))
                return DesignArtifactValidationResult.Fail(
                    DesignArtifactErrorCodes.OriginUnauthorized,
                    "Design artifact directives require a pinned Knowledge commit SHA; branch refs (such as main) or unpinned commits are forbidden.");

            // Detect conflicting manifest directives
            var distinctManifests = directives
                .Where(d => !string.IsNullOrWhiteSpace(d.ManifestPath))
                .Select(d => $"{d.ManifestPath}@{d.ManifestSha256}")
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
            if (distinctManifests.Count > 1)
                return DesignArtifactValidationResult.Fail(
                    DesignArtifactErrorCodes.ManifestInvalid,
                    $"Conflicting DESIGN_ARTIFACT_MANIFEST directives in requirement: {string.Join(", ", distinctManifests)}.");

            var effectiveRepoUrl = configuredRepoUrl ?? $"https://github.com/{owner}/{repo}";
            var verifiedBytes = new Dictionary<string, byte[]>(StringComparer.Ordinal);
            var verifiedShaByPath = new Dictionary<string, string>(StringComparer.Ordinal);
            long totalBundleBytes = 0;

            async Task<(bool Ok, byte[]? Bytes, string ActualSha, string MediaType, int? Width, int? Height, string? Code, string? Err)>
                FetchAndVerifyFileAsync(string? rawPath, string? expectedSha)
            {
                if (!DesignArtifactSecurityValidator.ValidateRelativeRepoPath(rawPath, out var normPath, out var pCode, out var pErr))
                    return (false, null, "", "", null, null, pCode, pErr);

                if (verifiedShaByPath.TryGetValue(normPath, out var prevExpected))
                {
                    if (!DesignArtifactSecurityValidator.IsValidSha256Hex(expectedSha, out var nextExpected) ||
                        !string.Equals(prevExpected, nextExpected, StringComparison.Ordinal))
                    {
                        return (false, null, "", "", null, null, DesignArtifactErrorCodes.ManifestInvalid,
                            $"Asset '{normPath}' is referenced with conflicting SHA-256 checksums ('{prevExpected}' vs '{expectedSha}').");
                    }

                    var cached = verifiedBytes[normPath];
                    DesignArtifactSecurityValidator.VerifyAssetBytes(cached, prevExpected, normPath, out var cs, out var cm, out var cw, out var ch, out _, out _);
                    return (true, cached, cs, cm, cw, ch, null, null);
                }

                if (verifiedBytes.Count >= DesignArtifactSecurityValidator.MaxAssetsPerManifest)
                    return (false, null, "", "", null, null, DesignArtifactErrorCodes.BundleTooLarge,
                        $"Manifest exceeds maximum allowed asset count ({DesignArtifactSecurityValidator.MaxAssetsPerManifest}).");

                var (isSym, symErr) = await _fetcher.CheckIsSymlinkAsync(owner, repo, normPath, pinnedCommit, token, ct);
                if (isSym || !string.IsNullOrWhiteSpace(symErr))
                    return (false, null, "", "", null, null, DesignArtifactErrorCodes.SymlinkForbidden,
                        symErr ?? $"Symlink forbidden for design asset '{normPath}'.");

                var (found, bytes, fetchErr) = await _fetcher.FetchRawBytesAsync(owner, repo, normPath, pinnedCommit, token, ct);
                if (!found)
                    return (false, null, "", "", null, null, DesignArtifactErrorCodes.AssetMissing,
                        fetchErr ?? $"Design asset '{normPath}' missing at pinned commit '{pinnedCommit}'.");

                if (!DesignArtifactSecurityValidator.VerifyAssetBytes(
                        bytes, expectedSha ?? "", normPath,
                        out var actualSha, out var mediaType, out var w, out var h, out var vCode, out var vErr))
                {
                    return (false, null, "", "", null, null, vCode, vErr);
                }

                totalBundleBytes += bytes!.LongLength;
                if (totalBundleBytes > DesignArtifactSecurityValidator.MaxTotalBundleBytes)
                    return (false, null, "", "", null, null, DesignArtifactErrorCodes.BundleTooLarge,
                        $"Total design bundle size ({totalBundleBytes} bytes) exceeds cap ({DesignArtifactSecurityValidator.MaxTotalBundleBytes} bytes).");

                verifiedBytes[normPath] = bytes;
                verifiedShaByPath[normPath] = actualSha;
                return (true, bytes, actualSha, mediaType, w, h, null, null);
            }

            // Build unified manifest either from pinned manifest.json, designArtifacts JSON, or legacy VISUAL_QA_REQUIRED spec+reference
            var manifest = new DesignArtifactManifest
            {
                SchemaVersion = "1.0",
                DesignArtifactId = $"DES-{requirementId}-v{requirementVersion}-{(payloadHash.Length >= 8 ? payloadHash[..8] : payloadHash)}",
                DesignVersion = $"v{requirementVersion}",
                KnowledgeRepository = effectiveRepoUrl,
                KnowledgeCommit = pinnedCommit,
                VisualRequired = true
            };

            var manifestDirective = directives.FirstOrDefault(d => !string.IsNullOrWhiteSpace(d.ManifestPath));
            var legacyDirective = directives.FirstOrDefault(d => d.IsLegacySpecPair);

            if (manifestDirective is not null)
            {
                var mfRes = await FetchAndVerifyFileAsync(manifestDirective.ManifestPath, manifestDirective.ManifestSha256);
                if (!mfRes.Ok || mfRes.Bytes is null)
                    return DesignArtifactValidationResult.Fail(mfRes.Code!, mfRes.Err!);

                manifest.ManifestPath = DesignArtifactSecurityValidator.ValidateRelativeRepoPath(manifestDirective.ManifestPath, out var mn, out _, out _)
                    ? mn : manifestDirective.ManifestPath!;
                manifest.ManifestSha256 = mfRes.ActualSha;

                var parseErr = await PopulateFromManifestJsonAsync(
                    mfRes.Bytes, manifest, manifestDirective.DeclaredVersion,
                    effectiveRepoUrl, pinnedCommit, FetchAndVerifyFileAsync);
                if (parseErr is not null)
                    return parseErr;
            }
            else if (hasInlineJsonObj)
            {
                if (designArtifactsEl.TryGetProperty("manifestPath", out var mpEl) && mpEl.ValueKind == JsonValueKind.String)
                {
                    var mPath = mpEl.GetString();
                    var mSha = ReadJsonString(designArtifactsEl, "manifestSha256") ?? "";
                    var mfRes = await FetchAndVerifyFileAsync(mPath, mSha);
                    if (!mfRes.Ok || mfRes.Bytes is null)
                        return DesignArtifactValidationResult.Fail(mfRes.Code!, mfRes.Err!);

                    manifest.ManifestPath = mPath!;
                    manifest.ManifestSha256 = mfRes.ActualSha;
                    var parseErr = await PopulateFromManifestJsonAsync(
                        mfRes.Bytes, manifest, ReadJsonString(designArtifactsEl, "designVersion"),
                        effectiveRepoUrl, pinnedCommit, FetchAndVerifyFileAsync);
                    if (parseErr is not null)
                        return parseErr;
                }
                else
                {
                    var rawObjBytes = Encoding.UTF8.GetBytes(designArtifactsEl.GetRawText());
                    manifest.ManifestPath = "inline:designArtifacts";
                    manifest.ManifestSha256 = ComputeSha256Hex(rawObjBytes);
                    var parseErr = await PopulateFromManifestJsonAsync(
                        rawObjBytes, manifest, null, effectiveRepoUrl, pinnedCommit, FetchAndVerifyFileAsync);
                    if (parseErr is not null)
                        return parseErr;
                }
            }
            else if (legacyDirective is not null)
            {
                var specRes = await FetchAndVerifyFileAsync(legacyDirective.SpecPath, legacyDirective.SpecSha256);
                if (!specRes.Ok || specRes.Bytes is null)
                    return DesignArtifactValidationResult.Fail(specRes.Code!, specRes.Err!);

                var refRes = await FetchAndVerifyFileAsync(legacyDirective.ReferencePath, legacyDirective.ReferenceSha256);
                if (!refRes.Ok || refRes.Bytes is null)
                    return DesignArtifactValidationResult.Fail(refRes.Code!, refRes.Err!);

                var specPathNorm = PathNorm(legacyDirective.SpecPath!);
                var refPathNorm = PathNorm(legacyDirective.ReferencePath!);
                manifest.ManifestPath = specPathNorm;
                manifest.ManifestSha256 = specRes.ActualSha;
                manifest.GeneratedFrom = "pinned-legacy-spec";
                manifest.Spec = new DesignArtifactFileRef(
                    specPathNorm, specRes.ActualSha, specRes.Bytes.LongLength, "application/json",
                    DesignArtifactSecurityValidator.BuildImmutableGitHubBlobUrl(effectiveRepoUrl, pinnedCommit, specPathNorm));

                var isRefHtml = string.Equals(refRes.MediaType, "text/html", StringComparison.OrdinalIgnoreCase);
                if (isRefHtml)
                {
                    manifest.ReferenceHtml = new DesignArtifactFileRef(
                        refPathNorm, refRes.ActualSha, refRes.Bytes.LongLength, "text/html",
                        DesignArtifactSecurityValidator.BuildImmutableGitHubBlobUrl(effectiveRepoUrl, pinnedCommit, refPathNorm));
                }

                await PopulateScreensFromLegacySpecAsync(
                    specRes.Bytes, manifest, refPathNorm, refRes.ActualSha, refRes.MediaType, refRes.Bytes.LongLength,
                    refRes.Width, refRes.Height, effectiveRepoUrl, pinnedCommit, FetchAndVerifyFileAsync);
            }

            if (manifest.VisualRequired && manifest.Screens.Count == 0 && manifest.ReferenceHtml is null)
                return DesignArtifactValidationResult.Fail(
                    DesignArtifactErrorCodes.ManifestInvalid,
                    $"Design manifest '{manifest.DesignArtifactId}' requires visual QA but declares 0 screens and no reference prototype.");

            // Verify per-task screenIds bindings strictly against manifest screens
            var validScreenIds = new HashSet<string>(manifest.Screens.Select(s => s.ScreenId), StringComparer.OrdinalIgnoreCase);
            var hasAnyTaskScreenBinding = rawTaskInfos.Any(t => t.ScreenIds.Count > 0 || t.ExplicitNonUi);
            foreach (var t in rawTaskInfos)
            {
                if (t.ExplicitNonUi)
                {
                    taskBindings.Add(new DesignTaskBinding(t.TaskId, t.TaskTitle, false, false, true, [], []));
                    continue;
                }

                if (t.ScreenIds.Count > 0)
                {
                    var unknown = t.ScreenIds.Where(sid => !validScreenIds.Contains(sid)).ToList();
                    if (unknown.Count > 0)
                        return DesignArtifactValidationResult.Fail(
                            DesignArtifactErrorCodes.ScreenBindingInvalid,
                            $"Task '{t.TaskId}' ({t.TaskTitle}) binds unknown screenIds [{string.Join(", ", unknown)}] not present in manifest '{manifest.DesignArtifactId}'.");

                    var assetIds = manifest.Screens
                        .Where(s => t.ScreenIds.Contains(s.ScreenId, StringComparer.OrdinalIgnoreCase))
                        .SelectMany(s => s.SafeAssets)
                        .Select(a => a.AssetId)
                        .ToList();
                    taskBindings.Add(new DesignTaskBinding(t.TaskId, t.TaskTitle, true, manifest.VisualRequired, false, t.ScreenIds, assetIds));
                    continue;
                }

                // Task did not declare DESIGN_SCREENS
                if (t.VisualQaRequired || !hasAnyTaskScreenBinding || LooksLikeUiTask(t.TaskTitle, t.Description, manifest.Screens))
                {
                    var bound = SelectMatchingOrRequiredScreenIds(t.TaskTitle, t.Description, manifest.Screens);
                    var assetIds = manifest.Screens
                        .Where(s => bound.Contains(s.ScreenId, StringComparer.OrdinalIgnoreCase))
                        .SelectMany(s => s.SafeAssets)
                        .Select(a => a.AssetId)
                        .ToList();
                    taskBindings.Add(new DesignTaskBinding(t.TaskId, t.TaskTitle, bound.Count > 0, manifest.VisualRequired && bound.Count > 0, false, bound, assetIds));
                }
                else
                {
                    // Backend/non-UI task in a requirement where UI tasks declare DESIGN_SCREENS
                    taskBindings.Add(new DesignTaskBinding(t.TaskId, t.TaskTitle, false, false, false, [], []));
                }
            }

            manifest.TaskBindings = taskBindings;

            // Compute immutable composite bundle digest
            var bundleEntries = new List<string>
            {
                $"manifest:{manifest.ManifestPath}:{manifest.ManifestSha256}",
                manifest.Spec is not null ? $"spec:{manifest.Spec.Path}:{manifest.Spec.Sha256}" : "spec:none",
                manifest.ReferenceHtml is not null ? $"refhtml:{manifest.ReferenceHtml.Path}:{manifest.ReferenceHtml.Sha256}" : "refhtml:none"
            };
            bundleEntries.AddRange(manifest.Screens
                .SelectMany(s => s.SafeAssets.Select(a => $"{s.ScreenId}:{a.AssetId}:{a.Path}:{a.Sha256}"))
                .OrderBy(x => x, StringComparer.Ordinal));
            manifest.ArtifactBundleSha256 = ComputeSha256Hex(Encoding.UTF8.GetBytes(string.Join("|", bundleEntries)));

            // Persist verified raw bytes to content-addressed blob store BEFORE saving DB metadata
            try
            {
                foreach (var (normPath, bytes) in verifiedBytes)
                    DesignArtifactBlobStore.SaveImmutableBlob(_config, bytes, verifiedShaByPath[normPath]);
            }
            catch (DesignArtifactValidationException ex)
            {
                return DesignArtifactValidationResult.Fail(ex.ErrorCode, ex.DetailMessage);
            }

            var specJsonText = manifest.Spec is not null && verifiedBytes.TryGetValue(manifest.Spec.Path, out var sb)
                ? Encoding.UTF8.GetString(sb)
                : "{}";
            var refHtmlText = manifest.ReferenceHtml is not null && verifiedBytes.TryGetValue(manifest.ReferenceHtml.Path, out var rb)
                ? Encoding.UTF8.GetString(rb)
                : string.Empty;

            var extractedIntent = DesignIntentExtractor.Extract(
                projectId: projectId,
                requirementId: requirementId,
                requirementVersion: requirementVersion,
                payloadHash: payloadHash,
                payloadJson: payloadJson);

            var allAssets = manifest.AllAssets().ToList();
            var artifactId = manifest.DesignArtifactId;
            var now = DateTimeOffset.UtcNow.ToString("O");
            var manifestJson = JsonSerializer.Serialize(manifest, FactoryJson.Options);

            var artifactEntity = new ApprovedDesignArtifact
            {
                Id = artifactId,
                RequirementId = requirementId,
                RequirementVersion = requirementVersion,
                PayloadHash = payloadHash,
                ProjectId = projectId,
                TargetId = Path.GetFileName(Path.GetDirectoryName(manifest.ManifestPath) ?? "") is { Length: > 0 } dir ? dir : requirementId,
                ArtifactSource = DesignArtifactSources.PinnedKnowledge,
                IsUiProject = true,
                UiFrameworkHint = extractedIntent.UiFrameworkHint,
                AppArchetype = extractedIntent.AppArchetype,
                BrandName = !string.IsNullOrWhiteSpace(manifest.Title) ? manifest.Title! : extractedIntent.BrandName,
                DesignIntentJson = JsonSerializer.Serialize(extractedIntent, FactoryJson.Options),
                DesignSpecJson = specJsonText,
                DesignSpecSha256 = manifest.Spec?.Sha256 ?? manifest.ManifestSha256,
                ReferenceHtml = refHtmlText,
                ReferenceHtmlSha256 = manifest.ReferenceHtml?.Sha256 ?? manifest.ArtifactBundleSha256,
                ComponentSpecsJson = JsonSerializer.Serialize(manifest.Screens, FactoryJson.Options),
                AcceptanceCriteriaJson = JsonSerializer.Serialize(
                    manifest.Screens.SelectMany(s => s.SafeAcceptanceCriteria).Concat(extractedIntent.AcceptanceChecklist).Distinct().ToList(),
                    FactoryJson.Options),
                RoutesJson = JsonSerializer.Serialize(manifest.Screens.Select(s => s.Route ?? $"/{s.ScreenId}").Distinct().ToList(), FactoryJson.Options),
                PromptGuidance = BuildUniversalPromptGuidance(manifest),
                KnowledgeCommit = pinnedCommit,
                SpecPath = manifest.Spec?.Path ?? manifest.ManifestPath,
                ReferencePath = manifest.ReferenceHtml?.Path ?? allAssets.FirstOrDefault()?.Path ?? string.Empty,
                DesignVersion = manifest.DesignVersion,
                ManifestPath = manifest.ManifestPath,
                ManifestSha256 = manifest.ManifestSha256,
                ArtifactBundleSha256 = manifest.ArtifactBundleSha256,
                ManifestJson = manifestJson,
                TaskBindingsJson = JsonSerializer.Serialize(taskBindings, FactoryJson.Options),
                AssetCount = allAssets.Count,
                TotalAssetBytes = allAssets.Sum(a => a.SizeBytes),
                HasImageAssets = allAssets.Any(a => a.IsRasterImage),
                HasHtmlPrototype = manifest.ReferenceHtml is not null || allAssets.Any(a => a.IsHtmlPrototype),
                LocalCacheRelativeDir = $"blobs",
                CreatedAtUtc = now
            };

            var assetEntities = manifest.Screens.SelectMany(s => s.SafeAssets.Select(a => new DesignArtifactAssetEntity
            {
                Id = $"{artifactId}:{s.ScreenId}:{a.AssetId}",
                ArtifactId = artifactId,
                RequirementId = requirementId,
                RequirementVersion = requirementVersion,
                PayloadHash = payloadHash,
                KnowledgeCommit = pinnedCommit,
                DesignVersion = manifest.DesignVersion,
                ScreenId = s.ScreenId,
                AssetId = a.AssetId,
                Role = a.Role,
                RepoPath = a.Path,
                LocalRelativePath = a.LocalRelativePath ?? $"screens/{SanitizeSeg(s.ScreenId)}/{SanitizeSeg(a.AssetId)}{Path.GetExtension(a.Path).ToLowerInvariant()}",
                Sha256 = a.Sha256,
                MediaType = a.MediaType,
                SizeBytes = a.SizeBytes,
                Viewport = a.Viewport,
                Width = a.Width,
                Height = a.Height,
                Theme = a.Theme,
                State = a.State,
                Caption = a.Caption,
                ImmutableBlobUrl = a.ImmutableBlobUrl,
                CreatedAt = now
            })).ToList();

            if (persistToDb)
            {
                try
                {
                    artifactEntity = await PersistImmutableArtifactAsync(artifactEntity, ct);
                    if (_store is not null && assetEntities.Count > 0)
                    {
                        _store.SaveDesignArtifactAssetsImmutable(artifactEntity.Id, assetEntities);
                        _store.InvalidateStaleEvidenceForRequirementChange(
                            requirementId,
                            payloadHash,
                            artifactEntity.ArtifactBundleSha256,
                            "Approved requirement payload or design artifact bundle changed.");
                    }
                    else if (assetEntities.Count > 0)
                    {
                        await using var saveDb = await _dbFactory.CreateDbContextAsync(ct);
                        foreach (var ae in assetEntities)
                        {
                            if (!await saveDb.DesignArtifactAssets.AnyAsync(x => x.Id == ae.Id, ct))
                                saveDb.DesignArtifactAssets.Add(ae);
                        }
                        await saveDb.SaveChangesAsync(ct);
                    }
                }
                catch (InvalidOperationException ex)
                {
                    return DesignArtifactValidationResult.Fail(DesignArtifactErrorCodes.ManifestInvalid, ex.Message);
                }
            }

            return new DesignArtifactValidationResult(
                Success: true,
                IsVisualRequirement: manifest.VisualRequired,
                HasPinnedAssets: true,
                Manifest: manifest,
                Artifact: artifactEntity,
                Assets: assetEntities);
        }
    }

    private async Task<DesignArtifactValidationResult?> PopulateFromManifestJsonAsync(
        byte[] manifestBytes,
        DesignArtifactManifest target,
        string? overrideVersion,
        string repoUrl,
        string pinnedCommit,
        Func<string?, string?, Task<(bool Ok, byte[]? Bytes, string ActualSha, string MediaType, int? Width, int? Height, string? Code, string? Err)>> fetchAsync)
    {
        JsonDocument mDoc;
        try
        {
            mDoc = JsonDocument.Parse(manifestBytes);
        }
        catch (JsonException ex)
        {
            return DesignArtifactValidationResult.Fail(DesignArtifactErrorCodes.ManifestInvalid, $"Manifest JSON parse error: {ex.Message}");
        }

        using (mDoc)
        {
            var root = mDoc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return DesignArtifactValidationResult.Fail(DesignArtifactErrorCodes.ManifestInvalid, "Design manifest root must be a JSON object.");

            // Check origin authorization if manifest declares repository or commit
            var mfRepo = ReadJsonString(root, "knowledgeRepository");
            if (!string.IsNullOrWhiteSpace(mfRepo) &&
                !DesignArtifactSecurityValidator.IsAuthorizedKnowledgeRepository(repoUrl, mfRepo))
            {
                return DesignArtifactValidationResult.Fail(
                    DesignArtifactErrorCodes.OriginUnauthorized,
                    $"Design manifest repository '{mfRepo}' is not authorized (expected '{repoUrl}').");
            }

            var mfCommit = ReadJsonString(root, "knowledgeCommit");
            if (!string.IsNullOrWhiteSpace(mfCommit) &&
                !string.Equals(mfCommit.Trim(), pinnedCommit.Trim(), StringComparison.OrdinalIgnoreCase))
            {
                return DesignArtifactValidationResult.Fail(
                    DesignArtifactErrorCodes.ArtifactStale,
                    $"Design manifest pins commit '{mfCommit}' which does not match approved requirement commit '{pinnedCommit}'.");
            }

            var rejectExt = CheckForbiddenUrlFields(root);
            if (rejectExt is not null)
                return DesignArtifactValidationResult.Fail(DesignArtifactErrorCodes.OriginUnauthorized, rejectExt);

            if (ReadJsonString(root, "designArtifactId") is { Length: > 0 } daId)
                target.DesignArtifactId = daId;
            if (overrideVersion is { Length: > 0 } ov)
                target.DesignVersion = ov;
            else if (ReadJsonString(root, "designVersion") is { Length: > 0 } dv)
                target.DesignVersion = dv;
            else if (ReadJsonString(root, "version") is { Length: > 0 } v)
                target.DesignVersion = v;

            target.Title = ReadJsonString(root, "title") ?? target.Title;
            target.GeneratedFrom = ReadJsonString(root, "generatedFrom") ?? "knowledge-manifest";
            if (root.TryGetProperty("visualRequired", out var vrEl) && vrEl.ValueKind is JsonValueKind.True or JsonValueKind.False)
                target.VisualRequired = vrEl.GetBoolean();

            // Optional spec ref
            if (root.TryGetProperty("spec", out var specEl) && specEl.ValueKind == JsonValueKind.Object)
            {
                var sp = ReadJsonString(specEl, "path");
                var ss = ReadJsonString(specEl, "sha256");
                var sf = await fetchAsync(sp, ss);
                if (!sf.Ok || sf.Bytes is null)
                    return DesignArtifactValidationResult.Fail(sf.Code!, sf.Err!);
                var normSp = PathNorm(sp!);
                target.Spec = new DesignArtifactFileRef(
                    normSp, sf.ActualSha, sf.Bytes.LongLength, sf.MediaType,
                    DesignArtifactSecurityValidator.BuildImmutableGitHubBlobUrl(repoUrl, pinnedCommit, normSp));
            }

            // Optional executable HTML prototype ref
            if (root.TryGetProperty("referenceHtml", out var refEl) && refEl.ValueKind == JsonValueKind.Object)
            {
                var rp = ReadJsonString(refEl, "path");
                var rs = ReadJsonString(refEl, "sha256");
                var rf = await fetchAsync(rp, rs);
                if (!rf.Ok || rf.Bytes is null)
                    return DesignArtifactValidationResult.Fail(rf.Code!, rf.Err!);
                var normRp = PathNorm(rp!);
                target.ReferenceHtml = new DesignArtifactFileRef(
                    normRp, rf.ActualSha, rf.Bytes.LongLength, rf.MediaType,
                    DesignArtifactSecurityValidator.BuildImmutableGitHubBlobUrl(repoUrl, pinnedCommit, normRp));
            }

            // Optional thresholds
            if (root.TryGetProperty("qualityThresholds", out var qtEl) && qtEl.ValueKind == JsonValueKind.Object)
            {
                target.Thresholds = new DesignQualityThresholds(
                    MaxMeanPixelDiffRatio: qtEl.TryGetProperty("maxMeanPixelDiffRatio", out var pd) && pd.TryGetDouble(out var pdv) ? Math.Clamp(pdv, 0.01, 1.0) : 0.45,
                    MinLuminanceVariance: qtEl.TryGetProperty("minLuminanceVariance", out var lv) && lv.TryGetDouble(out var lvv) ? Math.Max(0.1, lvv) : 4.0,
                    MinStructuralSimilarity: qtEl.TryGetProperty("minStructuralSimilarity", out var ssEl) && ssEl.TryGetDouble(out var ssv) ? Math.Clamp(ssv, 0.0, 1.0) : 0.50,
                    RequireMultimodalInspection: !qtEl.TryGetProperty("requireMultimodalInspection", out var rm) || rm.GetBoolean(),
                    FailOnConsoleErrors: !qtEl.TryGetProperty("failOnConsoleErrors", out var fc) || fc.GetBoolean(),
                    FailOnPageErrors: !qtEl.TryGetProperty("failOnPageErrors", out var fp) || fp.GetBoolean(),
                    FailOnFailedRequests: !qtEl.TryGetProperty("failOnFailedRequests", out var fr) || fr.GetBoolean(),
                    FailOnBrokenImages: !qtEl.TryGetProperty("failOnBrokenImages", out var fb) || fb.GetBoolean(),
                    FailOnHorizontalOverflow: !qtEl.TryGetProperty("failOnHorizontalOverflow", out var fo) || fo.GetBoolean());
            }

            // Screens
            if (root.TryGetProperty("screens", out var screensEl) && screensEl.ValueKind == JsonValueKind.Array)
            {
                if (screensEl.GetArrayLength() > DesignArtifactSecurityValidator.MaxScreensPerManifest)
                    return DesignArtifactValidationResult.Fail(
                        DesignArtifactErrorCodes.BundleTooLarge,
                        $"Manifest defines too many screens ({screensEl.GetArrayLength()} > {DesignArtifactSecurityValidator.MaxScreensPerManifest}).");

                var seenScreens = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                var idx = 0;
                foreach (var sEl in screensEl.EnumerateArray())
                {
                    idx++;
                    var screenId = ReadJsonString(sEl, "screenId") ?? ReadJsonString(sEl, "id");
                    if (!DesignArtifactSecurityValidator.IsValidIdentifier(screenId, isScreen: true))
                        return DesignArtifactValidationResult.Fail(
                            DesignArtifactErrorCodes.ManifestInvalid,
                            $"Screen #{idx} has missing or invalid screenId '{screenId}'.");
                    if (!seenScreens.Add(screenId!))
                        return DesignArtifactValidationResult.Fail(
                            DesignArtifactErrorCodes.ManifestInvalid,
                            $"Duplicate screenId '{screenId}' in design manifest.");

                    var assets = new List<DesignScreenAsset>();
                    if (sEl.TryGetProperty("assets", out var assetsEl) && assetsEl.ValueKind == JsonValueKind.Array)
                    {
                        var seenAssets = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                        var aIdx = 0;
                        foreach (var aEl in assetsEl.EnumerateArray())
                        {
                            aIdx++;
                            var urlErr = CheckForbiddenUrlFields(aEl);
                            if (urlErr is not null)
                                return DesignArtifactValidationResult.Fail(DesignArtifactErrorCodes.OriginUnauthorized, urlErr);

                            var aPath = ReadJsonString(aEl, "path");
                            var aSha = ReadJsonString(aEl, "sha256");
                            var af = await fetchAsync(aPath, aSha);
                            if (!af.Ok || af.Bytes is null)
                                return DesignArtifactValidationResult.Fail(af.Code!, af.Err!);

                            var assetId = ReadJsonString(aEl, "assetId") ?? ReadJsonString(aEl, "id") ?? $"asset-{aIdx}";
                            if (!DesignArtifactSecurityValidator.IsValidIdentifier(assetId, isScreen: false))
                                return DesignArtifactValidationResult.Fail(
                                    DesignArtifactErrorCodes.ManifestInvalid,
                                    $"Asset '{assetId}' on screen '{screenId}' has an invalid identifier.");
                            if (!seenAssets.Add(assetId))
                                return DesignArtifactValidationResult.Fail(
                                    DesignArtifactErrorCodes.ManifestInvalid,
                                    $"Duplicate assetId '{assetId}' on screen '{screenId}'.");

                            var normAp = PathNorm(aPath!);
                            var ext = Path.GetExtension(normAp).ToLowerInvariant();
                            var localRel = $"screens/{SanitizeSeg(screenId!)}/{SanitizeSeg(assetId)}{ext}";
                            assets.Add(new DesignScreenAsset(
                                AssetId: assetId,
                                Role: ReadJsonString(aEl, "role") ?? (af.MediaType == "text/html" ? "prototype" : "mockup"),
                                Path: normAp,
                                Sha256: af.ActualSha,
                                MediaType: af.MediaType,
                                SizeBytes: af.Bytes.LongLength,
                                Viewport: ReadJsonString(aEl, "viewport") ?? "desktop",
                                Width: af.Width ?? (aEl.TryGetProperty("width", out var wEl) && wEl.TryGetInt32(out var wi) ? wi : null),
                                Height: af.Height ?? (aEl.TryGetProperty("height", out var hEl) && hEl.TryGetInt32(out var hi) ? hi : null),
                                Theme: ReadJsonString(aEl, "theme") ?? "light",
                                State: ReadJsonString(aEl, "state") ?? "default",
                                Caption: ReadJsonString(aEl, "caption") ?? ReadJsonString(aEl, "description"),
                                ImmutableBlobUrl: DesignArtifactSecurityValidator.BuildImmutableGitHubBlobUrl(repoUrl, pinnedCommit, normAp),
                                LocalRelativePath: localRel));
                        }
                    }

                    target.Screens.Add(new DesignScreenDefinition(
                        ScreenId: screenId!,
                        Name: ReadJsonString(sEl, "name") ?? ReadJsonString(sEl, "title") ?? screenId!,
                        Route: ReadJsonString(sEl, "route"),
                        Required: !sEl.TryGetProperty("required", out var rEl) || rEl.ValueKind != JsonValueKind.False,
                        Description: ReadJsonString(sEl, "description"),
                        InteractionSpecs: ReadStringArray(sEl, "interactionSpecs").ToList(),
                        AcceptanceCriteria: ReadStringArray(sEl, "acceptanceCriteria").ToList(),
                        Assets: assets));
                }
            }

            if (target.ReferenceHtml is not null && target.Screens.Count == 0)
            {
                target.Screens.Add(new DesignScreenDefinition(
                    ScreenId: "primary",
                    Name: target.Title ?? "Primary Screen",
                    Route: "/",
                    Required: true,
                    Description: "Executable HTML reference prototype",
                    InteractionSpecs: [],
                    AcceptanceCriteria: [],
                    Assets:
                    [
                        new DesignScreenAsset(
                            AssetId: "reference-prototype",
                            Role: "prototype",
                            Path: target.ReferenceHtml.Path,
                            Sha256: target.ReferenceHtml.Sha256,
                            MediaType: "text/html",
                            SizeBytes: target.ReferenceHtml.SizeBytes,
                            Viewport: "desktop",
                            Theme: "light",
                            State: "default",
                            ImmutableBlobUrl: target.ReferenceHtml.ImmutableBlobUrl,
                            LocalRelativePath: "screens/primary/reference-prototype.html")
                    ]));
            }

            return null;
        }
    }

    private static Task PopulateScreensFromLegacySpecAsync(
        byte[] specBytes,
        DesignArtifactManifest manifest,
        string refPathNorm,
        string refSha256,
        string refMediaType,
        long refSize,
        int? width,
        int? height,
        string repoUrl,
        string pinnedCommit,
        Func<string?, string?, Task<(bool Ok, byte[]? Bytes, string ActualSha, string MediaType, int? Width, int? Height, string? Code, string? Err)>> _)
    {
        try
        {
            using var doc = JsonDocument.Parse(specBytes);
            var root = doc.RootElement;
            if (ReadJsonString(root, "id") is { Length: > 0 } id)
                manifest.Title = id;
            var themes = ReadStringArray(root, "themes");
            var firstTheme = themes.FirstOrDefault() ?? "light";
            var ext = Path.GetExtension(refPathNorm).ToLowerInvariant();
            var asset = new DesignScreenAsset(
                AssetId: "primary-reference",
                Role: refMediaType == "text/html" ? "prototype" : "mockup",
                Path: refPathNorm,
                Sha256: refSha256,
                MediaType: refMediaType,
                SizeBytes: refSize,
                Viewport: "desktop",
                Width: width,
                Height: height,
                Theme: firstTheme,
                State: "default",
                ImmutableBlobUrl: DesignArtifactSecurityValidator.BuildImmutableGitHubBlobUrl(repoUrl, pinnedCommit, refPathNorm),
                LocalRelativePath: $"screens/primary/primary-reference{ext}");

            if (root.TryGetProperty("screens", out var scrEl) && scrEl.ValueKind == JsonValueKind.Array && scrEl.GetArrayLength() > 0)
            {
                var first = true;
                foreach (var s in scrEl.EnumerateArray())
                {
                    var isStr = s.ValueKind == JsonValueKind.String;
                    var sid = isStr ? (s.GetString() ?? "primary") : (ReadJsonString(s, "screenId") ?? ReadJsonString(s, "id") ?? "primary");
                    if (!DesignArtifactSecurityValidator.IsValidIdentifier(sid, isScreen: true))
                        sid = "primary";
                    manifest.Screens.Add(new DesignScreenDefinition(
                        ScreenId: sid,
                        Name: isStr ? sid : (ReadJsonString(s, "name") ?? ReadJsonString(s, "title") ?? sid),
                        Route: isStr ? (sid == "home" ? "/" : $"/{sid}") : (ReadJsonString(s, "route") ?? (sid == "home" ? "/" : $"/{sid}")),
                        Required: isStr || !s.TryGetProperty("required", out var re) || re.ValueKind != JsonValueKind.False,
                        Description: isStr ? null : ReadJsonString(s, "description"),
                        InteractionSpecs: isStr ? [] : ReadStringArray(s, "interactionSpecs").ToList(),
                        AcceptanceCriteria: isStr ? [] : ReadStringArray(s, "acceptanceCriteria").ToList(),
                        Assets: first ? [asset] : []));
                    first = false;
                }
            }
            else
            {
                manifest.Screens.Add(new DesignScreenDefinition(
                    ScreenId: "primary",
                    Name: manifest.Title ?? "Primary View",
                    Route: "/",
                    Required: true,
                    Description: "Approved visual reference",
                    InteractionSpecs: [],
                    AcceptanceCriteria: [],
                    Assets: [asset]));
            }
        }
        catch { }

        return Task.CompletedTask;
    }

    private async Task<ResolvedVisualTarget> BuildTargetFromUniversalArtifactAsync(
        ApprovedDesignArtifact artifact,
        DesignArtifactManifest manifest,
        List<DesignScreenDefinition> boundScreens,
        List<DesignScreenAsset> boundAssets,
        ExtractedDesignIntent fallbackIntent,
        CancellationToken ct)
    {
        var baseTarget = BuildTargetFromArtifact(artifact, fallbackIntent);
        var specBytes = !string.IsNullOrWhiteSpace(artifact.DesignSpecJson)
            ? Encoding.UTF8.GetBytes(artifact.DesignSpecJson)
            : [];

        byte[] refBytes = !string.IsNullOrWhiteSpace(artifact.ReferenceHtml)
            ? Encoding.UTF8.GetBytes(artifact.ReferenceHtml)
            : [];

        if (refBytes.Length == 0 && boundAssets.FirstOrDefault(a => a.IsRasterImage) is { } firstImg)
        {
            var imgBytes = DesignArtifactBlobStore.TryReadVerifiedBlob(_config, firstImg.Sha256, out var err);
            if (imgBytes is null && err is not null)
                return FailUniversal(artifact, artifact.KnowledgeCommit, DesignArtifactErrorCodes.HashMismatch, err);
            if (imgBytes is not null)
                refBytes = imgBytes;
        }

        // Build clean visual cases across all bound screens + declared image variants (responsive/theme/state) or spec.json cases
        var cases = new List<VisualTargetCaseSpec>();
        var specHasMultiStateCases = !string.IsNullOrWhiteSpace(artifact.DesignSpecJson) && artifact.DesignSpecJson != "{}" &&
                                     (artifact.DesignSpecJson.Contains("\"coreStates\"", StringComparison.Ordinal) ||
                                      artifact.DesignSpecJson.Contains("\"extraStates\"", StringComparison.Ordinal));

        if (specHasMultiStateCases)
        {
            cases.AddRange(ParseLegacySpecCases(specBytes));
        }
        else
        {
            foreach (var screen in boundScreens)
            {
                var images = screen.SafeAssets.Where(a => a.IsRasterImage).ToList();
                if (images.Count > 0)
                {
                    foreach (var img in images)
                    {
                        var (vw, vh) = ResolveViewportDimensions(img.Viewport, img.Width, img.Height);
                        cases.Add(new VisualTargetCaseSpec(
                            Key: $"{screen.ScreenId}/{img.AssetId}/{vw}x{vh}/{img.Theme}/{img.State}",
                            State: $"{screen.ScreenId}:{img.State}",
                            Width: vw,
                            Height: vh,
                            Theme: img.Theme,
                            Reference: screen.Required,
                            Description: string.IsNullOrWhiteSpace(screen.Route) ? img.Caption : $"route:{screen.Route} ({img.Caption ?? img.State})"));
                    }
                }
                else
                {
                    cases.Add(new VisualTargetCaseSpec($"{screen.ScreenId}/1440x900/light", screen.ScreenId, 1440, 900, "light", screen.Required, screen.Route));
                    cases.Add(new VisualTargetCaseSpec($"{screen.ScreenId}/390x844/dark", screen.ScreenId, 390, 844, "dark", screen.Required, screen.Route));
                }
            }
        }

        if (cases.Count == 0)
            cases.AddRange(baseTarget.Cases);

        var hasImages = boundAssets.Any(a => a.IsRasterImage);
        await Task.CompletedTask;
        return baseTarget with
        {
            TargetId = artifact.TargetId,
            KnowledgeCommit = artifact.KnowledgeCommit,
            SpecPath = artifact.SpecPath,
            SpecSha256 = artifact.DesignSpecSha256,
            SpecBytes = specBytes.Length > 0 ? specBytes : Encoding.UTF8.GetBytes(artifact.ManifestJson ?? "{}"),
            ReferencePath = artifact.ReferencePath,
            ReferenceSha256 = artifact.ReferenceHtmlSha256,
            ReferenceBytes = refBytes,
            ExpectedCaseCount = cases.Count,
            Cases = cases.ToArray(),
            PromptGuidance = BuildUniversalPromptGuidance(manifest, boundScreens),
            Manifest = manifest,
            BoundScreens = boundScreens,
            BoundAssets = boundAssets,
            ArtifactBundleSha256 = artifact.ArtifactBundleSha256 ?? artifact.ReferenceHtmlSha256,
            DesignVersion = artifact.DesignVersion ?? $"v{artifact.RequirementVersion}",
            RequireMultimodalInspection = hasImages && manifest.Thresholds.RequireMultimodalInspection
        };
    }

    private static (int Width, int Height) ResolveViewportDimensions(string? viewport, int? width, int? height)
    {
        if (width is > 0 && height is > 0)
            return (width.Value, height.Value);
        return (viewport ?? "desktop").Trim().ToLowerInvariant() switch
        {
            "mobile" or "phone" or "sm" => (390, 844),
            "tablet" or "md" => (768, 1024),
            _ => (1440, 900)
        };
    }

    private static string BuildUniversalPromptGuidance(
        DesignArtifactManifest manifest,
        List<DesignScreenDefinition>? boundScreens = null)
    {
        var screens = boundScreens ?? manifest.Screens;
        var sb = new StringBuilder();
        sb.AppendLine($"APPROVED UNIVERSAL DESIGN ARTIFACT '{manifest.DesignArtifactId}' (Version {manifest.DesignVersion}, Commit {manifest.KnowledgeCommit}):");
        sb.AppendLine($"- Bundle SHA-256: {manifest.ArtifactBundleSha256}");
        if (manifest.ReferenceHtml is not null)
            sb.AppendLine($"- Executable HTML Prototype: {manifest.ReferenceHtml.Path} (sha256: {manifest.ReferenceHtml.Sha256})");
        foreach (var screen in screens)
        {
            sb.AppendLine($"- Screen '{screen.ScreenId}' ({screen.Name}, route={screen.Route ?? "/"}): {screen.Description}");
            foreach (var asset in screen.SafeAssets)
                sb.AppendLine($"  * [{asset.Role}/{asset.Viewport}/{asset.Theme}/{asset.State}] {asset.LocalRelativePath ?? asset.Path} ({asset.MediaType}, {asset.Width}x{asset.Height}, sha256={asset.Sha256})");
            foreach (var ac in screen.SafeAcceptanceCriteria)
                sb.AppendLine($"  * AC: {ac}");
        }
        return sb.ToString();
    }

    private static ResolvedVisualTarget FailUniversal(
        ApprovedDesignArtifact? artifact,
        string commitRef,
        string errorCode,
        string errorMessage) =>
        new(
            VisualQaRequired: true,
            TargetId: artifact?.TargetId ?? "unknown",
            KnowledgeCommit: commitRef,
            RequirementId: artifact?.RequirementId ?? "",
            RequirementVersion: artifact?.RequirementVersion ?? 1,
            PayloadHash: artifact?.PayloadHash ?? "",
            SpecPath: artifact?.SpecPath ?? "",
            SpecSha256: artifact?.DesignSpecSha256 ?? "",
            SpecBytes: [],
            ReferencePath: artifact?.ReferencePath ?? "",
            ReferenceSha256: artifact?.ReferenceHtmlSha256 ?? "",
            ReferenceBytes: [],
            VerifierScriptBytes: null,
            VerifierScriptSha256: null,
            ExpectedCaseCount: 0,
            TolerancePx: 8,
            Checks: [],
            CoreRegions: [],
            Cases: [],
            PromptGuidance: string.Empty,
            ResolutionError: $"[{errorCode}] {errorMessage}",
            DesignArtifactId: artifact?.Id,
            ErrorCode: errorCode);

    private async Task<(string Owner, string Repo, string? RepoUrl, string? Token, string? AuthError)> ResolveRepoAndTokenAsync(
        FactoryCentralDbContext db,
        string? sourceBlobUrl,
        string? explicitConfiguredRepoUrl,
        string payloadJsonOrReqId,
        CancellationToken ct)
    {
        var allSources = await db.RequirementSources.AsNoTracking().ToListAsync(ct);
        var src = !string.IsNullOrWhiteSpace(sourceBlobUrl)
            ? allSources.FirstOrDefault(s => sourceBlobUrl.Contains($"/{s.RepoOwner}/{s.RepoName}/", StringComparison.OrdinalIgnoreCase)) ?? allSources.FirstOrDefault()
            : allSources.FirstOrDefault();

        var cfgRepoUrl = explicitConfiguredRepoUrl;
        if (string.IsNullOrWhiteSpace(cfgRepoUrl) && src is not null)
            cfgRepoUrl = $"https://github.com/{src.RepoOwner}/{src.RepoName}";
        if (string.IsNullOrWhiteSpace(cfgRepoUrl))
            cfgRepoUrl = _config["Factory:KnowledgeRepositoryUrl"] ?? _config["KnowledgeSync:RepositoryUrl"];

        string? reqRepo = null;
        try
        {
            if (payloadJsonOrReqId.TrimStart().StartsWith('{'))
            {
                using var doc = JsonDocument.Parse(payloadJsonOrReqId);
                reqRepo = ReadJsonString(doc.RootElement, "knowledgeRepository");
            }
        }
        catch { }

        if (!string.IsNullOrWhiteSpace(cfgRepoUrl) && !string.IsNullOrWhiteSpace(reqRepo) &&
            !DesignArtifactSecurityValidator.IsAuthorizedKnowledgeRepository(cfgRepoUrl, reqRepo))
        {
            return ("", "", cfgRepoUrl, null,
                $"Requirement repository '{reqRepo}' is not an authorized Knowledge origin (expected '{cfgRepoUrl}').");
        }

        var owner = src?.RepoOwner;
        var repo = src?.RepoName;
        if (string.IsNullOrWhiteSpace(owner) || string.IsNullOrWhiteSpace(repo))
        {
            var slug = DesignArtifactSecurityValidator.NormalizeRepoSlug(cfgRepoUrl ?? reqRepo);
            if (!string.IsNullOrWhiteSpace(slug))
            {
                var parts = slug.Split('/', StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length >= 2)
                {
                    owner = parts[^2];
                    repo = parts[^1];
                }
            }
        }

        owner ??= "huynhngocsonuit2000github";
        repo ??= "application-factory-knowledge";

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

        return (owner, repo, cfgRepoUrl ?? $"https://github.com/{owner}/{repo}", token, null);
    }

    private static List<RawTaskDirectiveInfo> CollectTaskDirectives(JsonElement root, JiraTask? jiraTask)
    {
        var list = new List<RawTaskDirectiveInfo>();
        if (root.TryGetProperty("tasks", out var tasksEl) && tasksEl.ValueKind == JsonValueKind.Array)
        {
            foreach (var t in tasksEl.EnumerateArray())
            {
                var tid = ReadJsonString(t, "id") ?? "";
                var ttitle = ReadJsonString(t, "title") ?? ReadJsonString(t, "summary") ?? tid;
                var tdesc = ReadJsonString(t, "description") ?? "";
                var trs = ReadStringArray(t, "technicalRequirements")
                    .Concat(ReadStringArray(t, "acceptanceCriteria"))
                    .ToArray();
                var explicitNonUi = false;
                var visualQaRequired = false;
                var screenIds = new List<string>();

                if (t.TryGetProperty("screenIds", out var sidsEl) && sidsEl.ValueKind == JsonValueKind.Array)
                {
                    foreach (var s in sidsEl.EnumerateArray())
                    {
                        var val = s.GetString();
                        if (!string.IsNullOrWhiteSpace(val))
                            screenIds.Add(val.Trim());
                    }
                }

                foreach (var tr in trs)
                {
                    if (!ContainsAnyDirective(tr)) continue;
                    var parsed = TryParseDirectiveString(tr, out var isScreenDir, out var parsedScreens, out var isNonUi, out _, out _);
                    if (isScreenDir)
                    {
                        if (isNonUi) explicitNonUi = true;
                        else screenIds.AddRange(parsedScreens);
                    }
                    if (parsed is not null)
                        visualQaRequired = true;
                }

                list.Add(new RawTaskDirectiveInfo(
                    tid, ttitle, explicitNonUi, visualQaRequired,
                    screenIds.Distinct(StringComparer.OrdinalIgnoreCase).ToList(),
                    trs, tdesc));
            }
        }
        else if (jiraTask is not null)
        {
            var descText = ExtractTaskDescriptionFromPayload(jiraTask.PayloadJson) ?? "";
            var trs = descText.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            var explicitNonUi = false;
            var screenIds = new List<string>();
            var vqaReq = false;
            foreach (var tr in trs)
            {
                if (!ContainsAnyDirective(tr)) continue;
                var parsed = TryParseDirectiveString(tr, out var isScreenDir, out var parsedScreens, out var isNonUi, out _, out _);
                if (isScreenDir)
                {
                    if (isNonUi) explicitNonUi = true;
                    else screenIds.AddRange(parsedScreens);
                }
                if (parsed is not null) vqaReq = true;
            }
            list.Add(new RawTaskDirectiveInfo(jiraTask.IssueKey, jiraTask.Summary, explicitNonUi, vqaReq, screenIds, trs, descText));
        }

        return list;
    }

    private static bool TryParseTaskScreenDirectiveFromJson(
        string payloadJson,
        out bool explicitNonUi,
        out List<string> screens,
        out string? errorCode,
        out string? errorMessage)
    {
        explicitNonUi = false;
        screens = [];
        errorCode = null;
        errorMessage = null;
        if (!payloadJson.Contains("DESIGN_SCREENS", StringComparison.OrdinalIgnoreCase))
            return false;

        foreach (var line in payloadJson.Split('\n'))
        {
            if (!line.Contains("DESIGN_SCREENS", StringComparison.OrdinalIgnoreCase)) continue;
            var clean = line.Replace("\\n", "\n", StringComparison.Ordinal);
            foreach (var sub in clean.Split('\n'))
            {
                if (!sub.Contains("DESIGN_SCREENS", StringComparison.OrdinalIgnoreCase)) continue;
                TryParseDirectiveString(sub.Trim().Trim('"', ',', '\r'), out var isScreenDir, out var list, out var nonUi, out errorCode, out errorMessage);
                if (errorCode is not null) return true;
                if (isScreenDir)
                {
                    if (nonUi) explicitNonUi = true;
                    else screens.AddRange(list);
                }
            }
        }
        return explicitNonUi || screens.Count > 0;
    }

    private static bool ContainsAnyDirective(string? line) =>
        !string.IsNullOrWhiteSpace(line) && DirectiveTagRegex.IsMatch(line);

    private static ParsedManifestDirective? TryParseDirectiveString(
        string line,
        out bool isScreenDirective,
        out List<string> screensList,
        out bool explicitNonUi,
        out string? errorCode,
        out string? errorMessage)
    {
        isScreenDirective = false;
        screensList = [];
        explicitNonUi = false;
        errorCode = null;
        errorMessage = null;

        var trimmed = line.Trim();
        var match = DirectiveTagRegex.Match(trimmed);
        if (!match.Success)
            return null;

        var keyword = match.Groups[1].Value.ToUpperInvariant();
        var tail = trimmed[(match.Index + match.Length)..].Trim();
        var tokens = tail.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        if (keyword == "DESIGN_SCREENS")
        {
            isScreenDirective = true;
            if (tokens.Length == 0)
            {
                errorCode = DesignArtifactErrorCodes.ScreenBindingInvalid;
                errorMessage = $"Malformed DESIGN_SCREENS directive '{trimmed}': specify 'DESIGN_SCREENS screens=<id1,id2>' or 'DESIGN_SCREENS none'.";
                return null;
            }

            var rawVal = tokens[0];
            if (rawVal.StartsWith("screens=", StringComparison.OrdinalIgnoreCase))
                rawVal = rawVal["screens=".Length..];

            if (string.Equals(rawVal, "none", StringComparison.OrdinalIgnoreCase))
            {
                explicitNonUi = true;
                return null;
            }

            var ids = rawVal.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (ids.Length == 0 || ids.Any(id => !DesignArtifactSecurityValidator.IsValidIdentifier(id, isScreen: true)))
            {
                errorCode = DesignArtifactErrorCodes.ScreenBindingInvalid;
                errorMessage = $"Invalid screenId in directive '{trimmed}'.";
                return null;
            }
            screensList.AddRange(ids);
            return null;
        }

        // Parse key=value attributes for DESIGN_ARTIFACT_MANIFEST or VISUAL_QA_REQUIRED
        var pairs = new List<(string Key, string Value)>();
        foreach (var tok in tokens)
        {
            var eq = tok.IndexOf('=');
            if (eq <= 0) continue;
            pairs.Add((tok[..eq].ToLowerInvariant(), tok[(eq + 1)..]));
        }

        string? manifestPath = null;
        string? manifestSha = null;
        string? declaredVersion = null;
        string? specPath = null;
        string? specSha = null;
        string? refPath = null;
        string? refSha = null;

        for (var i = 0; i < pairs.Count; i++)
        {
            var (k, v) = pairs[i];
            switch (k)
            {
                case "path" or "manifest":
                    manifestPath = v;
                    break;
                case "version":
                    declaredVersion = v;
                    break;
                case "spec":
                    specPath = v;
                    break;
                case "reference":
                    refPath = v;
                    break;
                case "sha256":
                    if (manifestPath is not null && manifestSha is null && specPath is null)
                        manifestSha = v;
                    else if (refPath is not null && refSha is null)
                        refSha = v;
                    else if (specPath is not null && specSha is null)
                        specSha = v;
                    break;
            }
        }

        if (keyword == "DESIGN_ARTIFACT_MANIFEST" || manifestPath is not null)
        {
            if (string.IsNullOrWhiteSpace(manifestPath))
            {
                errorCode = DesignArtifactErrorCodes.ManifestInvalid;
                errorMessage = $"Malformed DESIGN_ARTIFACT_MANIFEST directive '{trimmed}': missing path=<repo-relative-path>.";
                return null;
            }
            if (!DesignArtifactSecurityValidator.ValidateRelativeRepoPath(manifestPath, out _, out errorCode, out errorMessage))
                return null;
            if (!DesignArtifactSecurityValidator.IsValidSha256Hex(manifestSha, out var mShaNorm))
            {
                errorCode = DesignArtifactErrorCodes.HashInvalid;
                errorMessage = $"DESIGN_ARTIFACT_MANIFEST '{manifestPath}' has missing or invalid sha256 '{manifestSha}'.";
                return null;
            }

            errorCode = null;
            errorMessage = null;
            return new ParsedManifestDirective(trimmed, manifestPath, mShaNorm, declaredVersion, null, null, null, null, true, false);
        }

        // Legacy VISUAL_QA_REQUIRED spec=... sha256=... reference=... sha256=...
        if (string.IsNullOrWhiteSpace(specPath) || string.IsNullOrWhiteSpace(refPath))
        {
            errorCode = DesignArtifactErrorCodes.ManifestInvalid;
            errorMessage = $"Malformed VISUAL_QA_REQUIRED directive '{trimmed}': expected manifest=<...> sha256=<...> or spec=<...> sha256=<...> reference=<...> sha256=<...>.";
            return null;
        }
        if (!DesignArtifactSecurityValidator.ValidateRelativeRepoPath(specPath, out _, out errorCode, out errorMessage))
            return null;
        if (!DesignArtifactSecurityValidator.IsValidSha256Hex(specSha, out var sShaNorm))
        {
            errorCode = DesignArtifactErrorCodes.HashInvalid;
            errorMessage = $"VISUAL_QA_REQUIRED spec '{specPath}' has invalid sha256 '{specSha}'.";
            return null;
        }
        if (!DesignArtifactSecurityValidator.ValidateRelativeRepoPath(refPath, out _, out errorCode, out errorMessage))
            return null;
        if (!DesignArtifactSecurityValidator.IsValidSha256Hex(refSha, out var rShaNorm))
        {
            errorCode = DesignArtifactErrorCodes.HashInvalid;
            errorMessage = $"VISUAL_QA_REQUIRED reference '{refPath}' has invalid sha256 '{refSha}'.";
            return null;
        }

        errorCode = null;
        errorMessage = null;
        return new ParsedManifestDirective(trimmed, null, null, null, specPath, sShaNorm, refPath, rShaNorm, false, true);
    }

    private static string? CheckForbiddenUrlFields(JsonElement el)
    {
        foreach (var key in new[] { "url", "href", "src", "downloadUrl", "remoteUrl" })
        {
            if (el.TryGetProperty(key, out var valEl) && valEl.ValueKind == JsonValueKind.String)
            {
                var v = valEl.GetString();
                if (!string.IsNullOrWhiteSpace(v))
                    return $"External asset download URLs are forbidden ('{key}={v}'); all assets must be pinned via repo-relative 'path' and 'sha256'.";
            }
        }
        return null;
    }

    private static bool LooksLikeUiTask(string title, string desc, List<DesignScreenDefinition> screens)
    {
        var combined = $"{title} {desc}".ToLowerInvariant();
        if (combined.Contains("ui") || combined.Contains("frontend") || combined.Contains("screen") ||
            combined.Contains("page") || combined.Contains("component") || combined.Contains("layout") ||
            combined.Contains("modal") || combined.Contains("theme") || combined.Contains("css"))
            return true;

        return screens.Any(s =>
            (!string.IsNullOrWhiteSpace(s.ScreenId) && combined.Contains(s.ScreenId.ToLowerInvariant())) ||
            (!string.IsNullOrWhiteSpace(s.Name) && combined.Contains(s.Name.ToLowerInvariant())));
    }

    private static List<string> SelectMatchingOrRequiredScreenIds(string title, string desc, List<DesignScreenDefinition> screens)
    {
        var combined = $"{title} {desc}".ToLowerInvariant();
        var matched = screens
            .Where(s =>
                combined.Contains(s.ScreenId.ToLowerInvariant()) ||
                (!string.IsNullOrWhiteSpace(s.Name) && combined.Contains(s.Name.ToLowerInvariant())))
            .Select(s => s.ScreenId)
            .ToList();
        if (matched.Count > 0)
            return matched;
        return screens.Where(s => s.Required).Select(s => s.ScreenId).ToList();
    }

    private static string PathNorm(string rawPath) =>
        DesignArtifactSecurityValidator.ValidateRelativeRepoPath(rawPath, out var norm, out _, out _) ? norm : rawPath.Trim();

    private static VisualTargetCaseSpec[] ParseLegacySpecCases(byte[] specBytes)
    {
        var cases = new List<VisualTargetCaseSpec>();
        try
        {
            using var doc = JsonDocument.Parse(specBytes);
            var root = doc.RootElement;
            var coreStates = ReadStringArray(root, "coreStates");
            if (coreStates.Length == 0 && root.TryGetProperty("screens", out var scrArr) && scrArr.ValueKind == JsonValueKind.Array)
            {
                var list = new List<string>();
                foreach (var s in scrArr.EnumerateArray())
                {
                    if (s.ValueKind == JsonValueKind.String && s.GetString() is { Length: > 0 } str) list.Add(str);
                    else if (s.ValueKind == JsonValueKind.Object)
                    {
                        var id = ReadJsonString(s, "screenId") ?? ReadJsonString(s, "id");
                        if (!string.IsNullOrWhiteSpace(id)) list.Add(id);
                    }
                }
                coreStates = list.ToArray();
            }
            var extraStates = ReadStringArray(root, "extraStates");
            var themes = ReadStringArray(root, "themes");
            if (themes.Length == 0) themes = ["light", "dark"];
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
            if (viewports.Count == 0) viewports.Add(("desktop", 1440, 900));

            foreach (var state in coreStates)
                foreach (var (_, w, h) in viewports)
                    foreach (var theme in themes)
                        cases.Add(new VisualTargetCaseSpec($"{state}/{w}x{h}/{theme}", state, w, h, theme, true, null));

            var firstVp = viewports[0];
            var lastVp = viewports[^1];
            foreach (var extra in extraStates)
            {
                cases.Add(new VisualTargetCaseSpec($"{extra}/{lastVp.Width}x{lastVp.Height}/{themes[0]}", extra, lastVp.Width, lastVp.Height, themes[0], false, extra));
                cases.Add(new VisualTargetCaseSpec($"{extra}/{firstVp.Width}x{firstVp.Height}/{themes[^1]}", extra, firstVp.Width, firstVp.Height, themes[^1], false, extra));
            }
        }
        catch { }
        return cases.ToArray();
    }

    private static string SanitizeSeg(string seg)
    {
        var cleaned = new string(seg.Trim().Select(c => char.IsLetterOrDigit(c) || c is '-' or '_' ? c : '-').ToArray());
        return string.IsNullOrWhiteSpace(cleaned) ? "item" : cleaned;
    }

    private static string? ReadJsonString(JsonElement el, string prop) =>
        el.TryGetProperty(prop, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
}
