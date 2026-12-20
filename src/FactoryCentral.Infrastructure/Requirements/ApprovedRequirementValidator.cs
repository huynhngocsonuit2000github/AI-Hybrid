using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using FactoryCentral.Domain.Requirements;
using FactoryCentral.Infrastructure.GitHub;
using FactoryCentral.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace FactoryCentral.Infrastructure.Requirements;

public sealed record ParsedApprovedTask(
    string Id,
    string Kind,
    string Title,
    string Description,
    string Deliverable,
    string[] Scope,
    string[] TechnicalRequirements,
    string[] ModuleIds,
    string[] DependsOn,
    string[] AcceptanceCriteria,
    string[] Tests);

public sealed record ParsedApprovalMetadata(
    string Method,
    string ApprovedAt,
    string Statement,
    string ApprovedPayloadHash);

public sealed record ParsedApprovedRequirement(
    string SchemaVersion,
    string RequirementId,
    int Version,
    int? Supersedes,
    string ProjectId,
    string SourceRepository,
    string SourceCommit,
    string KnowledgeCommit,
    int KnowledgeRevision,
    string Title,
    string Objective,
    string[] Scope,
    string[] OutOfScope,
    string[] FunctionalRequirements,
    string[] TechnicalRequirements,
    string[] ImpactedModules,
    string[] NewModules,
    string[] AcceptanceCriteria,
    string[] TestingRequirements,
    ParsedApprovedTask[] Tasks,
    string Status,
    string PayloadHash,
    ParsedApprovalMetadata Approval,
    bool RequiresSourceResolution = false,
    int DependencyLinkCount = 0,
    int WaveCount = 0,
    string? ProjectName = null,
    bool? ExecutionEligible = null);

public sealed record ValidationOutcome(
    bool IsValid,
    ParsedApprovedRequirement? Parsed,
    IReadOnlyList<string> Errors,
    bool IsDuplicate = false,
    bool IsStaleOrSuperseded = false,
    bool IsUnauthorized = false);

public static partial class ApprovedRequirementValidator
{
    public const int MaxApprovedBytes = 2 * 1024 * 1024;
    public const string ReservedSyntheticSampleId = "REQ-12345678-1234-4234-8234-123456789abc";

    private static readonly HashSet<string> AllowedTaskKinds = new(StringComparer.Ordinal)
    {
        "feature", "bugfix", "refactor", "foundation"
    };

    public static ValidationOutcome ValidatePayloadBytes(byte[] rawBytes)
    {
        if (rawBytes is null || rawBytes.Length == 0)
            return new ValidationOutcome(false, null, ["Requirement JSON payload is empty."]);

        if (rawBytes.Length > MaxApprovedBytes)
            return new ValidationOutcome(false, null, [$"Approved requirement exceeds 2 MiB limit ({rawBytes.Length} bytes)."]);

        string rawJson;
        try
        {
            rawJson = CanonicalJsonHasher.DecodeStrictUtf8WithoutBom(rawBytes);
        }
        catch (Exception ex) when (ex is ArgumentException or DecoderFallbackException)
        {
            return new ValidationOutcome(false, null, [ex.Message]);
        }

        return ValidatePayload(rawJson, requireCanonicalBytes: true);
    }

    public static ValidationOutcome ValidatePayload(string rawJson, bool requireCanonicalBytes = false)
    {
        var errors = new List<string>();
        if (string.IsNullOrWhiteSpace(rawJson))
        {
            errors.Add("Requirement JSON payload is empty.");
            return new ValidationOutcome(false, null, errors);
        }

        var rawByteLen = Encoding.UTF8.GetByteCount(rawJson);
        if (rawByteLen > MaxApprovedBytes)
        {
            errors.Add($"Approved requirement exceeds 2 MiB limit ({rawByteLen} bytes).");
            return new ValidationOutcome(false, null, errors);
        }

        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(rawJson, new JsonDocumentOptions { AllowTrailingCommas = false, CommentHandling = JsonCommentHandling.Disallow });
        }
        catch (JsonException ex)
        {
            errors.Add($"Malformed JSON: {ex.Message}");
            return new ValidationOutcome(false, null, errors);
        }

        using (doc)
        {
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                errors.Add("Root JSON element must be an object.");
                return new ValidationOutcome(false, null, errors);
            }

            if (requireCanonicalBytes)
            {
                try
                {
                    var expectedCanonicalFile = CanonicalJsonHasher.CanonicalizeFull(root) + "\n";
                    if (!string.Equals(rawJson, expectedCanonicalFile, StringComparison.Ordinal))
                    {
                        errors.Add("Approved file bytes must be deterministic canonical JSON plus a single trailing LF (no BOM, CRLF, whitespace, or unsorted keys).");
                    }
                }
                catch (ArgumentException ex)
                {
                    errors.Add(ex.Message);
                }
            }

            var schemaVersion = ReadString(root, "schemaVersion", required: true, errors);
            if (schemaVersion == "greenfield-1.0")
            {
                return ValidateLegacyGreenfield(root, rawJson, requireCanonicalBytes);
            }

            if (schemaVersion is not null && schemaVersion != "2.0" && schemaVersion != "3.0")
                errors.Add($"Unsupported schemaVersion '{schemaVersion}'. Expected '2.0', '3.0', or 'greenfield-1.0'.");

            var isV3 = schemaVersion == "3.0";
            var allowedTopKeys = new HashSet<string>(StringComparer.Ordinal)
            {
                "schemaVersion", "id", "version", "supersedes", "projectId",
                "sourceRepository", "sourceCommit", "knowledgeCommit", "knowledgeRevision",
                "title", "objective", "scope", "outOfScope",
                "functionalRequirements", "technicalRequirements",
                "impactedModules", "newModules",
                "acceptanceCriteria", "testingRequirements",
                "tasks", "status", "payloadHash", "approval"
            };
            if (isV3)
            {
                allowedTopKeys.Add("projectName");
                allowedTopKeys.Add("executionEligible");
                allowedTopKeys.Add("sourceBranch");
                allowedTopKeys.Add("designIntent");
                allowedTopKeys.Add("designArtifacts");
            }
            var seenTopKeys = new HashSet<string>(StringComparer.Ordinal);
            foreach (var prop in root.EnumerateObject())
            {
                if (!seenTopKeys.Add(prop.Name))
                    errors.Add($"Duplicate top-level key '{prop.Name}'.");
                if (!allowedTopKeys.Contains(prop.Name))
                    errors.Add($"Unexpected top-level property '{prop.Name}'.");
            }

            var reqId = ReadString(root, "id", required: true, errors);
            if (reqId is not null)
            {
                if (!ReqIdRegex().IsMatch(reqId))
                    errors.Add($"Invalid requirement id '{reqId}'. Expected REQ-<uuid-v4>.");
                if (string.Equals(reqId, ReservedSyntheticSampleId, StringComparison.OrdinalIgnoreCase))
                    errors.Add($"Reserved synthetic sample ID '{ReservedSyntheticSampleId}' cannot be ingested.");
            }

            var version = ReadInt(root, "version", min: 1, max: 9999, errors);

            int? supersedes = null;
            if (!root.TryGetProperty("supersedes", out var supEl))
            {
                errors.Add("Missing required field 'supersedes' (use null for version 1).");
            }
            else if (supEl.ValueKind == JsonValueKind.Null)
            {
                if (version is > 1)
                    errors.Add($"Version {version} must set 'supersedes' to {version.Value - 1}.");
            }
            else if (supEl.ValueKind == JsonValueKind.Number && supEl.TryGetInt32(out var sv) && sv is >= 1 and <= 9998)
            {
                supersedes = sv;
                if (version == 1)
                    errors.Add("Version 1 must set 'supersedes' to null.");
                else if (version.HasValue && sv != version.Value - 1)
                    errors.Add($"Version {version} must supersede exactly prior version {version.Value - 1}, found {sv}.");
            }
            else
            {
                errors.Add("'supersedes' must be integer 1..9998 or null.");
            }

            var projectId = ReadString(root, "projectId", required: true, errors);
            if (projectId is not null && !SlugRegex().IsMatch(projectId))
                errors.Add($"Invalid projectId '{projectId}'. Expected kebab-case slug.");

            var sourceRepo = ReadString(root, "sourceRepository", required: !isV3, errors);
            if (sourceRepo is not null && !RepoSlugRegex().IsMatch(sourceRepo))
                errors.Add($"Invalid sourceRepository '{sourceRepo}'. Expected 'owner/repo'.");

            var sourceCommit = ReadString(root, "sourceCommit", required: !isV3, errors);
            if (sourceCommit is not null && !CommitShaRegex().IsMatch(sourceCommit))
                errors.Add($"Invalid sourceCommit '{sourceCommit}'. Expected 40-char lowercase SHA-1.");

            var projectName = isV3 ? ReadString(root, "projectName", required: false, errors) : null;
            bool? executionEligible = null;
            if (isV3 && root.TryGetProperty("executionEligible", out var eeEl) && eeEl.ValueKind != JsonValueKind.Null)
            {
                if (eeEl.ValueKind is JsonValueKind.True or JsonValueKind.False)
                    executionEligible = eeEl.GetBoolean();
                else
                    errors.Add("Field 'executionEligible' must be boolean or null.");
            }

            var knowledgeCommit = ReadString(root, "knowledgeCommit", required: true, errors);
            if (knowledgeCommit is not null && !CommitShaRegex().IsMatch(knowledgeCommit))
                errors.Add($"Invalid knowledgeCommit '{knowledgeCommit}'. Expected 40-char lowercase SHA-1.");

            var knowledgeRevision = ReadInt(root, "knowledgeRevision", min: 1, max: int.MaxValue, errors);

            var title = ReadString(root, "title", required: true, errors);
            var objective = ReadString(root, "objective", required: true, errors);
            var scope = ReadStringArray(root, "scope", minItems: 1, errors);
            var outOfScope = ReadStringArray(root, "outOfScope", minItems: 1, errors);
            var funcReqs = ReadStringArray(root, "functionalRequirements", minItems: 1, errors);
            var techReqs = ReadStringArray(root, "technicalRequirements", minItems: 1, errors);
            var impactedModules = ReadStringArray(root, "impactedModules", minItems: 1, errors, unique: true, pattern: SlugRegex());
            var newModules = ReadStringArray(root, "newModules", minItems: 0, errors, unique: true, pattern: SlugRegex());
            var acceptanceCriteria = ReadStringArray(root, "acceptanceCriteria", minItems: 1, errors);
            var testingReqs = ReadStringArray(root, "testingRequirements", minItems: 1, errors);

            var impactedSet = new HashSet<string>(impactedModules, StringComparer.Ordinal);
            foreach (var nm in newModules)
            {
                if (!impactedSet.Contains(nm))
                    errors.Add($"Declared newModule '{nm}' must also appear in root impactedModules.");
            }

            var status = ReadString(root, "status", required: true, errors);
            if (status is not null && status != "approved")
                errors.Add($"Requirement status must be 'approved', found '{status}'. Draft requirements cannot execute.");

            var payloadHash = ReadString(root, "payloadHash", required: true, errors);
            if (payloadHash is not null && !Sha256Regex().IsMatch(payloadHash))
                errors.Add("Invalid 'payloadHash'. Expected 64 lowercase hex characters.");

            var approval = ReadApproval(root, errors);
            var tasks = ReadTasks(root, impactedSet, errors);

            // Check that every root impactedModule is assigned to at least one task
            var usedByTasks = tasks.SelectMany(t => t.ModuleIds).ToHashSet(StringComparer.Ordinal);
            foreach (var im in impactedModules)
            {
                if (!usedByTasks.Contains(im))
                    errors.Add($"Impacted module '{im}' is not assigned to any task's moduleIds.");
            }

            if (payloadHash is not null)
            {
                try
                {
                    var computedHash = CanonicalJsonHasher.ComputePayloadHash(root);
                    if (!string.Equals(computedHash, payloadHash, StringComparison.Ordinal))
                        errors.Add($"Payload integrity check failed: expected SHA-256 '{computedHash}', payloadHash was '{payloadHash}'.");

                    if (approval is not null)
                    {
                        if (!string.Equals(approval.ApprovedPayloadHash, payloadHash, StringComparison.Ordinal))
                            errors.Add($"approval.approvedPayloadHash '{approval.ApprovedPayloadHash}' does not match payloadHash '{payloadHash}'.");

                        if (reqId is not null && version.HasValue)
                        {
                            var expectedStmt = CanonicalJsonHasher.BuildApprovalStatement(reqId, version.Value, computedHash);
                            if (!string.Equals(approval.Statement, expectedStmt, StringComparison.Ordinal))
                                errors.Add($"approval.statement must equal '{expectedStmt}'.");
                        }
                    }
                }
                catch (ArgumentException ex)
                {
                    errors.Add($"Canonical JSON serialization error: {ex.Message}");
                }
            }

            if (errors.Count > 0 || schemaVersion is null || reqId is null || !version.HasValue || status is null ||
                projectId is null || title is null || objective is null || (!isV3 && (sourceRepo is null || sourceCommit is null)) ||
                knowledgeCommit is null || !knowledgeRevision.HasValue || payloadHash is null || approval is null)
            {
                return new ValidationOutcome(false, null, errors);
            }

            var (linkCount, waveCount) = ComputeDagStats(tasks);
            var parsed = new ParsedApprovedRequirement(
                schemaVersion,
                reqId,
                version.Value,
                supersedes,
                projectId,
                sourceRepo ?? string.Empty,
                sourceCommit ?? string.Empty,
                knowledgeCommit,
                knowledgeRevision.Value,
                title,
                objective,
                scope,
                outOfScope,
                funcReqs,
                techReqs,
                impactedModules,
                newModules,
                acceptanceCriteria,
                testingReqs,
                tasks,
                status,
                payloadHash,
                approval,
                RequiresSourceResolution: isV3 || string.IsNullOrWhiteSpace(sourceRepo) || string.IsNullOrWhiteSpace(sourceCommit),
                DependencyLinkCount: linkCount,
                WaveCount: waveCount,
                ProjectName: projectName,
                ExecutionEligible: executionEligible);

            return new ValidationOutcome(true, parsed, errors);
        }
    }

    private static ValidationOutcome ValidateLegacyGreenfield(JsonElement root, string rawJson, bool requireCanonicalBytes)
    {
        var gfOutcome = GreenfieldRequirementValidator.ValidatePayload(rawJson, requireCanonicalBytes);
        if (!gfOutcome.IsValid || gfOutcome.Parsed is null)
            return new ValidationOutcome(false, null, gfOutcome.Errors);

        var g = gfOutcome.Parsed;
        var dummyErr = new List<string>();
        var scope = ReadStringArray(root, "scope", 1, dummyErr);
        var funcReqs = ReadStringArray(root, "functionalRequirements", 1, dummyErr);
        var impactedMods = ReadStringArray(root, "impactedModules", 1, dummyErr);
        var newMods = ReadStringArray(root, "newModules", 0, dummyErr);
        var ac = ReadStringArray(root, "acceptanceCriteria", 1, dummyErr);
        var tasks = g.Tasks.Select(t => new ParsedApprovedTask(
            t.Id, t.Kind, t.Title, t.Description, t.Deliverable,
            t.Scope, t.TechnicalRequirements, t.ModuleIds, t.DependsOn,
            t.AcceptanceCriteria, t.Tests)).ToArray();

        var parsed = new ParsedApprovedRequirement(
            SchemaVersion: g.SchemaVersion,
            RequirementId: g.RequirementId,
            Version: g.Version,
            Supersedes: g.Supersedes,
            ProjectId: g.ProjectId,
            SourceRepository: string.Empty,
            SourceCommit: string.Empty,
            KnowledgeCommit: g.KnowledgeCommit,
            KnowledgeRevision: g.KnowledgeRevision,
            Title: g.Title,
            Objective: g.Objective,
            Scope: scope,
            OutOfScope: g.OutOfScope,
            FunctionalRequirements: funcReqs,
            TechnicalRequirements: g.TechnicalRequirements,
            ImpactedModules: impactedMods,
            NewModules: newMods,
            AcceptanceCriteria: ac,
            TestingRequirements: g.TestingRequirements,
            Tasks: tasks,
            Status: "approved",
            PayloadHash: g.PayloadHash,
            Approval: g.Approval,
            RequiresSourceResolution: true,
            DependencyLinkCount: g.DependencyLinkCount,
            WaveCount: g.WaveCount,
            ProjectName: g.ProjectName,
            ExecutionEligible: g.ExecutionEligible);

        return new ValidationOutcome(true, parsed, []);
    }

    public static (int LinkCount, int WaveCount) ComputeDagStats(ParsedApprovedTask[] tasks)
    {
        int linkCount = tasks.Sum(t => t.DependsOn.Length);
        var remaining = tasks.ToDictionary(t => t.Id, t => new HashSet<string>(t.DependsOn, StringComparer.Ordinal), StringComparer.Ordinal);
        int waves = 0;
        while (remaining.Count > 0)
        {
            var ready = remaining.Where(kv => kv.Value.Count == 0).Select(kv => kv.Key).ToList();
            if (ready.Count == 0) break;
            waves++;
            foreach (var r in ready) remaining.Remove(r);
            foreach (var deps in remaining.Values)
            {
                foreach (var r in ready) deps.Remove(r);
            }
        }
        return (linkCount, waves);
    }

    public static IReadOnlyList<string> VerifyPinnedKnowledgeSnapshot(ParsedApprovedRequirement parsed, string snapshotJson)
    {
        var errors = new List<string>();
        try
        {
            using var doc = JsonDocument.Parse(snapshotJson);
            var root = doc.RootElement;
            if (!root.TryGetProperty("revision", out var revEl) || !revEl.TryGetInt32(out var rev) || rev != parsed.KnowledgeRevision)
            {
                errors.Add($"Knowledge snapshot revision mismatch at commit {parsed.KnowledgeCommit}: requirement claims {parsed.KnowledgeRevision}.");
            }

            if (!root.TryGetProperty("projects", out var projectsEl) || projectsEl.ValueKind != JsonValueKind.Array)
            {
                errors.Add("Knowledge snapshot missing 'projects' array.");
                return errors;
            }

            JsonElement? projMatch = null;
            foreach (var p in projectsEl.EnumerateArray())
            {
                if (p.TryGetProperty("projectId", out var pidEl) && string.Equals(pidEl.GetString(), parsed.ProjectId, StringComparison.Ordinal))
                {
                    projMatch = p;
                    break;
                }
            }

            if (projMatch is null)
            {
                if (!parsed.RequiresSourceResolution)
                    errors.Add($"Project '{parsed.ProjectId}' not found in pinned knowledge snapshot at commit {parsed.KnowledgeCommit}.");
                return errors;
            }

            var pVal = projMatch.Value;
            if (!parsed.RequiresSourceResolution &&
                !string.IsNullOrWhiteSpace(parsed.SourceRepository) &&
                !string.IsNullOrWhiteSpace(parsed.SourceCommit) &&
                pVal.TryGetProperty("source", out var srcObj) && srcObj.ValueKind == JsonValueKind.Object)
            {
                var snapRepo = srcObj.TryGetProperty("repository", out var rEl) ? rEl.GetString() : null;
                var snapCommit = srcObj.TryGetProperty("commit", out var cEl) ? cEl.GetString() : null;
                if (!string.Equals(snapRepo, parsed.SourceRepository, StringComparison.Ordinal) ||
                    !string.Equals(snapCommit, parsed.SourceCommit, StringComparison.Ordinal))
                {
                    errors.Add($"Source pin mismatch: knowledge snapshot pins '{snapRepo}@{snapCommit}', requirement pins '{parsed.SourceRepository}@{parsed.SourceCommit}'.");
                }
            }

            var knownModules = new HashSet<string>(StringComparer.Ordinal);
            if (pVal.TryGetProperty("moduleRecords", out var modEl) && modEl.ValueKind == JsonValueKind.Array)
            {
                foreach (var m in modEl.EnumerateArray())
                {
                    if (m.TryGetProperty("id", out var idEl) && idEl.GetString() is { Length: > 0 } mid)
                        knownModules.Add(mid);
                }
            }

            var newSet = new HashSet<string>(parsed.NewModules, StringComparer.Ordinal);
            foreach (var nm in parsed.NewModules)
            {
                if (knownModules.Contains(nm))
                    errors.Add($"Declared newModule '{nm}' already exists in pinned knowledge snapshot.");
            }
            foreach (var im in parsed.ImpactedModules)
            {
                if (!knownModules.Contains(im) && !newSet.Contains(im))
                    errors.Add($"Impacted module '{im}' is neither in pinned knowledge snapshot nor declared in newModules.");
            }
        }
        catch (Exception ex) when (ex is JsonException or FormatException)
        {
            errors.Add($"Invalid knowledge snapshot JSON: {ex.Message}");
        }
        return errors;
    }

    public static (bool Trusted, string Detail) VerifyPublicationProvenance(
        RequirementSourceConfig source,
        string repoOwner,
        string repoName,
        string branch,
        GitHubCommitProvenance provenance,
        ParsedApprovedRequirement? parsed = null)
    {
        if (!string.Equals(repoOwner, source.RepoOwner, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(repoName, source.RepoName, StringComparison.OrdinalIgnoreCase))
        {
            return (false, $"Repository '{repoOwner}/{repoName}' is not allowlisted (expected '{source.RepoOwner}/{source.RepoName}').");
        }

        if (!string.Equals(branch, source.Branch, StringComparison.Ordinal))
        {
            return (false, $"Branch '{branch}' is not allowlisted (expected '{source.Branch}').");
        }

        if (source.ExpectedRepositoryId.HasValue)
        {
            if (!provenance.RepositoryId.HasValue || provenance.RepositoryId.Value != source.ExpectedRepositoryId.Value)
                return (false, $"Fail-closed: GitHub repository numeric ID {provenance.RepositoryId?.ToString() ?? "missing"} does not match pinned ExpectedRepositoryId {source.ExpectedRepositoryId.Value}.");
        }

        if (!provenance.Found || string.IsNullOrWhiteSpace(provenance.Sha))
        {
            return (false, $"Commit provenance unavailable: {provenance.Error ?? "no commit history returned from GitHub"}.");
        }

        if (!string.IsNullOrWhiteSpace(provenance.Error))
        {
            return (false, $"Fail-closed provenance error: {provenance.Error}");
        }

        // Project allowlist policy when explicitly configured
        if (parsed is not null)
        {
            var allowedProjects = ParseStringArray(source.AllowedProjectIdsJson);
            if (allowedProjects.Length > 0 &&
                !allowedProjects.Any(p => string.Equals(p, parsed.ProjectId, StringComparison.Ordinal)))
            {
                return (false, $"Project '{parsed.ProjectId}' is not in the Trusted Publication Policy allowed projects list.");
            }
        }

        var allowlistedPublishers = ParseStringArray(source.AuthorizedPublishersJson);
        var allowlistedActorIds = ParseLongArray(source.AuthorizedActorIdsJson);
        if (allowlistedPublishers.Length == 0 && allowlistedActorIds.Length == 0)
        {
            return (false, "Fail-closed: Both AuthorizedPublishers and AuthorizedActorIds allowlists are empty.");
        }

        if (source.RequireMergedPrProvenance)
        {
            if (!provenance.PullRequestNumber.HasValue || provenance.PullRequestMerged != true)
                return (false, "Fail-closed: Direct push or unmerged commit rejected — approved files must arrive via a merged Pull Request.");

            if (!string.Equals(provenance.PullRequestBaseRef, source.Branch, StringComparison.Ordinal))
                return (false, $"PR #{provenance.PullRequestNumber} targeted base '{provenance.PullRequestBaseRef}', expected '{source.Branch}'.");

            if (!provenance.PullRequestBaseRepoId.HasValue || !provenance.PullRequestHeadRepoId.HasValue ||
                provenance.PullRequestHeadRepoId.Value != provenance.PullRequestBaseRepoId.Value)
                return (false, $"PR #{provenance.PullRequestNumber} rejected: fork or missing repository ID evidence (head={provenance.PullRequestHeadRepoId}, base={provenance.PullRequestBaseRepoId}).");

            if (source.ExpectedRepositoryId.HasValue && provenance.PullRequestBaseRepoId.Value != source.ExpectedRepositoryId.Value)
                return (false, $"PR #{provenance.PullRequestNumber} base repo ID {provenance.PullRequestBaseRepoId} mismatch.");

            if (!string.Equals(provenance.MergeCommitSha, provenance.Sha, StringComparison.OrdinalIgnoreCase))
                return (false, $"PR #{provenance.PullRequestNumber} merge_commit_sha '{provenance.MergeCommitSha}' does not match commit '{provenance.Sha}'.");

            if (provenance.MergeCommitParentCount is > 1)
                return (false, $"PR #{provenance.PullRequestNumber} merge commit must be a single-parent squash commit (found {provenance.MergeCommitParentCount} parents).");

            if (provenance.FileAbsentInMergeParent == false)
                return (false, $"Append-only violation: requirement file already existed in merge parent commit of PR #{provenance.PullRequestNumber}.");

            if (provenance.PullRequestChangedFileCount != 1 ||
                !string.Equals(provenance.PullRequestFileStatus, "added", StringComparison.OrdinalIgnoreCase))
            {
                return (false, $"PR #{provenance.PullRequestNumber} must add exactly 1 approved file (found {provenance.PullRequestChangedFileCount} file(s), status='{provenance.PullRequestFileStatus}').");
            }

            if (!string.IsNullOrWhiteSpace(provenance.PullRequestHeadFileBlobSha) &&
                !string.IsNullOrWhiteSpace(provenance.FileBlobSha) &&
                !string.Equals(provenance.PullRequestHeadFileBlobSha, provenance.FileBlobSha, StringComparison.OrdinalIgnoreCase))
            {
                return (false, $"Blob mismatch between PR #{provenance.PullRequestNumber} file and current branch blob.");
            }

            if (!provenance.PullRequestUserId.HasValue || !provenance.MergedById.HasValue)
                return (false, $"PR #{provenance.PullRequestNumber} missing authenticated numeric actor ID evidence (creator={provenance.PullRequestUserId}, mergedBy={provenance.MergedById}).");

            if (allowlistedActorIds.Length > 0)
            {
                if (!allowlistedActorIds.Contains(provenance.PullRequestUserId.Value))
                    return (false, $"PR #{provenance.PullRequestNumber} creator account ID {provenance.PullRequestUserId.Value} ({provenance.PullRequestUserLogin}) is not allowlisted.");
                if (!allowlistedActorIds.Contains(provenance.MergedById.Value))
                    return (false, $"PR #{provenance.PullRequestNumber} merge actor account ID {provenance.MergedById.Value} ({provenance.MergedByLogin}) is not allowlisted.");
            }

            if (allowlistedPublishers.Length > 0)
            {
                if (string.IsNullOrWhiteSpace(provenance.PullRequestUserLogin) ||
                    !allowlistedPublishers.Any(a => string.Equals(a, provenance.PullRequestUserLogin, StringComparison.OrdinalIgnoreCase)))
                    return (false, $"PR #{provenance.PullRequestNumber} creator '{provenance.PullRequestUserLogin}' is not in AuthorizedPublishers.");
                if (string.IsNullOrWhiteSpace(provenance.MergedByLogin) ||
                    !allowlistedPublishers.Any(a => string.Equals(a, provenance.MergedByLogin, StringComparison.OrdinalIgnoreCase)))
                    return (false, $"PR #{provenance.PullRequestNumber} merged_by '{provenance.MergedByLogin}' is not in AuthorizedPublishers.");
            }
        }
        else
        {
            var actor = provenance.AuthorLogin;
            if (string.IsNullOrWhiteSpace(actor))
                return (false, "Fail-closed: GitHub commit does not carry an authenticated GitHub account login.");

            if (allowlistedPublishers.Length > 0 &&
                !allowlistedPublishers.Any(a => string.Equals(a, actor.Trim(), StringComparison.OrdinalIgnoreCase)))
                return (false, $"Publisher GitHub identity '{actor}' is not in the authorized publishers allowlist.");

            if (allowlistedActorIds.Length > 0 && provenance.AuthorId.HasValue && !allowlistedActorIds.Contains(provenance.AuthorId.Value))
                return (false, $"Publisher GitHub numeric ID {provenance.AuthorId.Value} is not in AuthorizedActorIds.");
        }

        if (source.RequireCommitSignature && !provenance.SignatureVerified)
        {
            return (false, $"Commit signature verification required by policy, but GitHub verification is false (reason: {provenance.SignatureReason ?? "unsigned"}).");
        }

        var prText = provenance.PullRequestNumber.HasValue
            ? $"PR #{provenance.PullRequestNumber} merged by {provenance.MergedByLogin} (id={provenance.MergedById})"
            : $"commit actor {provenance.AuthorLogin}";
        return (true, $"Verified {prText} at commit {provenance.Sha[..Math.Min(12, provenance.Sha.Length)]}.");
    }

    public static async Task<ValidationOutcome> ValidatePolicyAgainstDatabaseAsync(
        FactoryCentralDbContext db,
        ParsedApprovedRequirement parsed,
        string path,
        CancellationToken ct)
    {
        var errors = new List<string>();
        var folder = string.Equals(parsed.SchemaVersion, "greenfield-1.0", StringComparison.Ordinal) ? "greenfield" : "approved";
        var expectedPath = $"requirements/{folder}/{parsed.ProjectId}/{parsed.RequirementId}/v{parsed.Version:D4}.json";
        if (!string.Equals(path, expectedPath, StringComparison.Ordinal) &&
            !path.EndsWith($"{parsed.ProjectId}/{parsed.RequirementId}/v{parsed.Version:D4}.json", StringComparison.Ordinal))
        {
            errors.Add($"Requirement path '{path}' must match canonical location '{expectedPath}'.");
        }

        var mapping = await db.RequirementJiraMappings.AsNoTracking()
            .FirstOrDefaultAsync(m => m.ProjectId == parsed.ProjectId && m.IsActive, ct);
        if (mapping is null)
        {
            errors.Add($"No active Jira mapping exists for projectId '{parsed.ProjectId}'. Configure Jira mapping inside Control Center -> Projects first.");
        }

        var existingSame = await db.IncomingRequirements.AsNoTracking()
            .FirstOrDefaultAsync(r => r.RequirementId == parsed.RequirementId && r.Version == parsed.Version, ct);
        if (existingSame is not null)
        {
            if (existingSame.PayloadHash != parsed.PayloadHash)
            {
                errors.Add($"Immutable violation: {parsed.RequirementId} v{parsed.Version} already exists with different payloadHash '{existingSame.PayloadHash}'.");
                return new ValidationOutcome(false, parsed, errors, IsStaleOrSuperseded: true);
            }
            if (existingSame.ProcessingState == RequirementProcessingState.Completed)
            {
                return new ValidationOutcome(true, parsed, [], IsDuplicate: true);
            }
        }

        var anyOtherProject = await db.IncomingRequirements.AsNoTracking()
            .FirstOrDefaultAsync(r => r.RequirementId == parsed.RequirementId && r.ProjectId != parsed.ProjectId, ct);
        if (anyOtherProject is not null)
        {
            errors.Add($"Requirement ID '{parsed.RequirementId}' already belongs to project '{anyOtherProject.ProjectId}' and cannot be reused by '{parsed.ProjectId}'.");
            return new ValidationOutcome(false, parsed, errors, IsStaleOrSuperseded: true);
        }

        var newer = await db.IncomingRequirements.AsNoTracking()
            .Where(r => r.RequirementId == parsed.RequirementId && r.Version > parsed.Version && r.ProcessingState != RequirementProcessingState.Rejected)
            .OrderByDescending(r => r.Version)
            .FirstOrDefaultAsync(ct);
        if (newer is not null)
        {
            errors.Add($"Superseded conflict: newer version v{newer.Version} already exists for '{parsed.RequirementId}'. Stale version v{parsed.Version} is blocked.");
            return new ValidationOutcome(false, parsed, errors, IsStaleOrSuperseded: true);
        }

        if (parsed.Version > 1)
        {
            var prior = await db.IncomingRequirements.AsNoTracking()
                .FirstOrDefaultAsync(r => r.RequirementId == parsed.RequirementId && r.Version == parsed.Version - 1, ct);
            if (prior is null)
            {
                errors.Add($"Missing predecessor version v{parsed.Version - 1} for '{parsed.RequirementId}'.");
                return new ValidationOutcome(false, parsed, errors, IsStaleOrSuperseded: true);
            }
        }

        return new ValidationOutcome(errors.Count == 0, parsed, errors);
    }

    private static ParsedApprovalMetadata? ReadApproval(JsonElement root, List<string> errors)
    {
        if (!root.TryGetProperty("approval", out var appEl) || appEl.ValueKind != JsonValueKind.Object)
        {
            errors.Add("Approved requirement must include non-null 'approval' metadata object.");
            return null;
        }

        var allowed = new HashSet<string>(StringComparer.Ordinal)
        {
            "method", "approvedAt", "statement", "approvedPayloadHash"
        };
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var prop in appEl.EnumerateObject())
        {
            if (!seen.Add(prop.Name))
                errors.Add($"Duplicate approval key '{prop.Name}'.");
            if (!allowed.Contains(prop.Name))
                errors.Add($"Unexpected approval field '{prop.Name}'.");
        }

        var method = ReadString(appEl, "method", true, errors, "approval.method");
        if (method is not null && method != "chatgpt-explicit")
            errors.Add($"approval.method must be 'chatgpt-explicit', found '{method}'.");

        var approvedAt = ReadString(appEl, "approvedAt", true, errors, "approval.approvedAt");
        if (approvedAt is not null)
        {
            if (!IsoUtcSecondsRegex().IsMatch(approvedAt) ||
                !DateTimeOffset.TryParseExact(approvedAt, "yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out _))
            {
                errors.Add($"approval.approvedAt '{approvedAt}' must match UTC format YYYY-MM-DDTHH:MM:SSZ.");
            }
        }

        var statement = ReadString(appEl, "statement", true, errors, "approval.statement");
        var approvedHash = ReadString(appEl, "approvedPayloadHash", true, errors, "approval.approvedPayloadHash");
        if (approvedHash is not null && !Sha256Regex().IsMatch(approvedHash))
            errors.Add("approval.approvedPayloadHash must be 64 lowercase hex characters.");

        if (method is null || approvedAt is null || statement is null || approvedHash is null)
            return null;

        return new ParsedApprovalMetadata(method, approvedAt, statement, approvedHash);
    }

    private static ParsedApprovedTask[] ReadTasks(JsonElement root, HashSet<string> declaredModuleSet, List<string> errors)
    {
        if (!root.TryGetProperty("tasks", out var tasksEl) || tasksEl.ValueKind != JsonValueKind.Array)
        {
            errors.Add("'tasks' array is required.");
            return [];
        }

        var count = tasksEl.GetArrayLength();
        if (count is < 1 or > 50)
        {
            errors.Add($"'tasks' must contain between 1 and 50 tasks (found {count}).");
            return [];
        }

        var seenTaskIds = new HashSet<string>(StringComparer.Ordinal);
        var list = new List<ParsedApprovedTask>(count);
        var allowedTaskKeys = new HashSet<string>(StringComparer.Ordinal)
        {
            "id", "kind", "title", "description", "deliverable", "scope",
            "technicalRequirements", "moduleIds", "dependsOn", "acceptanceCriteria", "tests"
        };

        int index = 0;
        foreach (var item in tasksEl.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object)
            {
                errors.Add($"tasks[{index}] must be an object.");
                index++;
                continue;
            }

            var seenKeys = new HashSet<string>(StringComparer.Ordinal);
            foreach (var prop in item.EnumerateObject())
            {
                if (!seenKeys.Add(prop.Name))
                    errors.Add($"tasks[{index}] duplicate key '{prop.Name}'.");
                if (!allowedTaskKeys.Contains(prop.Name))
                    errors.Add($"tasks[{index}] contains unexpected property '{prop.Name}'.");
            }

            var id = ReadString(item, "id", true, errors, $"tasks[{index}].id");
            if (id is not null)
            {
                if (!TaskIdRegex().IsMatch(id))
                    errors.Add($"tasks[{index}].id '{id}' must match '^TASK-[0-9]{{3,}}$'.");
                if (!seenTaskIds.Add(id))
                    errors.Add($"Duplicate task id '{id}'.");
            }

            var kind = ReadString(item, "kind", true, errors, $"tasks[{index}].kind");
            if (kind is not null && !AllowedTaskKinds.Contains(kind))
                errors.Add($"tasks[{index}].kind '{kind}' must be feature, bugfix, refactor, or foundation.");

            var tTitle = ReadString(item, "title", true, errors, $"tasks[{index}].title");
            var desc = ReadString(item, "description", true, errors, $"tasks[{index}].description");
            var deliverable = ReadString(item, "deliverable", true, errors, $"tasks[{index}].deliverable");
            var tScope = ReadStringArray(item, "scope", 1, errors, $"tasks[{index}].scope");
            var techReqs = ReadStringArray(item, "technicalRequirements", 1, errors, $"tasks[{index}].technicalRequirements");
            var mods = ReadStringArray(item, "moduleIds", 1, errors, $"tasks[{index}].moduleIds", unique: true, pattern: SlugRegex());
            var deps = ReadStringArray(item, "dependsOn", 0, errors, $"tasks[{index}].dependsOn", unique: true, pattern: TaskIdRegex());
            var ac = ReadStringArray(item, "acceptanceCriteria", 1, errors, $"tasks[{index}].acceptanceCriteria");
            var tests = ReadStringArray(item, "tests", 1, errors, $"tasks[{index}].tests");

            foreach (var m in mods)
            {
                if (!declaredModuleSet.Contains(m))
                    errors.Add($"Task '{id ?? $"#{index}"}' references undeclared module '{m}'.");
            }

            if (id is not null && kind is not null && tTitle is not null && desc is not null && deliverable is not null)
            {
                list.Add(new ParsedApprovedTask(id, kind, tTitle, desc, deliverable, tScope, techReqs, mods, deps, ac, tests));
            }
            index++;
        }

        // Validate dependency targets + DAG
        var remaining = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        foreach (var task in list)
        {
            foreach (var dep in task.DependsOn)
            {
                if (!seenTaskIds.Contains(dep))
                    errors.Add($"Task '{task.Id}' depends on unknown task '{dep}'.");
                else if (dep == task.Id)
                    errors.Add($"Task '{task.Id}' cannot depend on itself.");
            }
            remaining[task.Id] = new HashSet<string>(task.DependsOn, StringComparer.Ordinal);
        }

        if (errors.Count == 0)
        {
            while (remaining.Count > 0)
            {
                var ready = remaining.Where(kv => kv.Value.Count == 0).Select(kv => kv.Key).ToList();
                if (ready.Count == 0)
                {
                    errors.Add($"Dependency cycle detected among tasks: {string.Join(", ", remaining.Keys)}.");
                    break;
                }
                foreach (var r in ready) remaining.Remove(r);
                foreach (var deps in remaining.Values)
                {
                    foreach (var r in ready) deps.Remove(r);
                }
            }
        }

        return list.ToArray();
    }

    private static string? ReadString(JsonElement obj, string propName, bool required, List<string> errors, string? label = null)
    {
        var display = label ?? propName;
        if (!obj.TryGetProperty(propName, out var el))
        {
            if (required) errors.Add($"Missing required string field '{display}'.");
            return null;
        }
        if (el.ValueKind == JsonValueKind.Null && !required)
            return null;
        if (el.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(el.GetString()))
        {
            errors.Add($"Field '{display}' must be a non-empty string.");
            return null;
        }
        return el.GetString()!.Trim();
    }

    private static int? ReadInt(JsonElement obj, string propName, int min, int max, List<string> errors)
    {
        if (!obj.TryGetProperty(propName, out var el) || el.ValueKind != JsonValueKind.Number || !el.TryGetInt32(out var val))
        {
            errors.Add($"Field '{propName}' must be an integer.");
            return null;
        }
        if (val < min || val > max)
        {
            errors.Add($"Field '{propName}' must be between {min} and {max}.");
            return null;
        }
        return val;
    }

    private static string[] ReadStringArray(
        JsonElement obj, string propName, int minItems, List<string> errors,
        string? label = null, bool unique = false, Regex? pattern = null)
    {
        var display = label ?? propName;
        if (!obj.TryGetProperty(propName, out var el) || el.ValueKind != JsonValueKind.Array)
        {
            errors.Add($"Field '{display}' must be an array.");
            return [];
        }
        var items = new List<string>();
        foreach (var item in el.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(item.GetString()))
            {
                errors.Add($"Field '{display}' entries must be non-empty strings.");
            }
            else
            {
                var s = item.GetString()!.Trim();
                if (pattern is not null && !pattern.IsMatch(s))
                    errors.Add($"Field '{display}' entry '{s}' does not match required pattern.");
                items.Add(s);
            }
        }
        if (items.Count < minItems)
            errors.Add($"Field '{display}' must have at least {minItems} item(s).");
        if (unique && items.Distinct(StringComparer.Ordinal).Count() != items.Count)
            errors.Add($"Field '{display}' contains duplicate items.");
        return items.ToArray();
    }

    private static string[] ParseStringArray(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return [];
        try
        {
            return (JsonSerializer.Deserialize<string[]>(json, FactoryCentral.Application.Contracts.FactoryJson.Options) ?? [])
                .Where(s => !string.IsNullOrWhiteSpace(s))
                .Select(s => s.Trim())
                .ToArray();
        }
        catch { return []; }
    }

    private static long[] ParseLongArray(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return [];
        try { return JsonSerializer.Deserialize<long[]>(json) ?? []; }
        catch { return []; }
    }

    [GeneratedRegex(@"^REQ-[0-9a-f]{8}-[0-9a-f]{4}-4[0-9a-f]{3}-[89ab][0-9a-f]{3}-[0-9a-f]{12}$")]
    private static partial Regex ReqIdRegex();

    [GeneratedRegex(@"^TASK-[0-9]{3,}$")]
    private static partial Regex TaskIdRegex();

    [GeneratedRegex(@"^[a-z][a-z0-9]*(?:-[a-z0-9]+)*$")]
    private static partial Regex SlugRegex();

    [GeneratedRegex(@"^[A-Za-z0-9_.-]+/[A-Za-z0-9_.-]+$")]
    private static partial Regex RepoSlugRegex();

    [GeneratedRegex(@"^[a-f0-9]{40}$")]
    private static partial Regex CommitShaRegex();

    [GeneratedRegex(@"^[a-f0-9]{64}$")]
    private static partial Regex Sha256Regex();

    [GeneratedRegex(@"^\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}Z$")]
    private static partial Regex IsoUtcSecondsRegex();
}
