using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using FactoryCentral.Domain.ControlCenter;
using FactoryCentral.Domain.Deployment;
using FactoryCentral.Domain.Requirements;
using FactoryCentral.Infrastructure.GitHub;
using FactoryCentral.Infrastructure.Knowledge;
using FactoryCentral.Infrastructure.Persistence;
using FactoryCentral.Infrastructure.Security;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using static FactoryCentral.Infrastructure.Deployment.DeploymentPolicy;

namespace FactoryCentral.Infrastructure.Deployment;

public sealed partial class DeploymentKnowledgePublisher
{
    private static readonly JsonSerializerOptions IndentedJson = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    private static readonly TimeSpan ReconcileInterval = TimeSpan.FromSeconds(60);
    private DateTimeOffset _nextReconcileAtUtc = DateTimeOffset.MinValue;

    private sealed record DiscoveredDeploymentRecord(
        string RecordPath,
        string Mode,
        string Environment,
        string Status,
        string? Version,
        string? DeployedCommitSha,
        string Timestamp,
        long SortTimestampMs,
        string? Architecture,
        string? Infrastructure,
        string? ApplicationUrl,
        string RuntimeHealthStatus,
        string LastObservedAt,
        int? PullRequestNumber,
        List<ServiceHealthSnapshot> Services,
        List<RecordedFeatureEntry> Features);

    private sealed record ServiceHealthSnapshot(string Name, string State, string Health);
    private sealed record RecordedFeatureEntry(string IssueKey, bool Deployed);

    public async Task ReconcileAllProjectsAsync(bool forceSweep, CancellationToken ct)
    {
        var now = DateTimeOffset.UtcNow;
        if (!forceSweep && now < _nextReconcileAtUtc)
            return;
        _nextReconcileAtUtc = now + ReconcileInterval;

        try
        {
            await using var db = await database.CreateDbContextAsync(ct);
            var source = await db.RequirementSources.AsNoTracking().FirstOrDefaultAsync(ct);
            if (source?.CredentialId is null)
                return;

            var credential = await db.GitHubCredentials.FindAsync([source.CredentialId.Value], ct);
            if (credential is null || string.IsNullOrWhiteSpace(credential.ProtectedToken))
                return;

            var token = vaults.GitHubCredentials.UnprotectString(credential.Id, credential.ProtectedToken);
            if (string.IsNullOrWhiteSpace(token))
                return;

            var targets = await db.DeploymentConfigurations.AsNoTracking().ToListAsync(ct);
            var publishedJobs = await db.DeploymentJobs.AsNoTracking()
                .Where(j => j.KnowledgeStatus == "Published")
                .OrderByDescending(j => j.CompletedAt ?? j.CreatedAt)
                .ToListAsync(ct);

            var candidateProjectIds = targets
                .Where(t => t.PublishKnowledge)
                .Select(t => t.ProjectId)
                .Concat(publishedJobs.Select(j => j.ProjectId))
                .Distinct()
                .ToArray();

            if (candidateProjectIds.Length == 0)
                return;

            var projects = await db.Projects.AsNoTracking()
                .Where(p => candidateProjectIds.Contains(p.Id) && p.KnowledgeProjectId != null)
                .ToListAsync(ct);

            foreach (var project in projects)
            {
                if (string.IsNullOrWhiteSpace(project.KnowledgeProjectId) ||
                    !KnowledgeProjectName().IsMatch(project.KnowledgeProjectId))
                {
                    continue;
                }

                try
                {
                    var projectTargets = targets.Where(t => t.ProjectId == project.Id).ToArray();
                    if (projectTargets.Length > 0 && projectTargets.All(t => !t.PublishKnowledge))
                        continue;

                    await ReconcileProjectProductionAsync(
                        db, source, token, project, projectTargets,
                        publishedJobs.Where(j => j.ProjectId == project.Id).ToArray(),
                        ct);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    logger?.LogWarning("Production knowledge reconciliation failed for project {ProjectId}: {Reason}",
                        project.KnowledgeProjectId, SecretRedactor.Redact(ex.Message));
                }
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger?.LogDebug("Production knowledge reconciliation sweep skipped: {Reason}", SecretRedactor.Redact(ex.Message));
        }
    }

    private async Task ReconcileProjectProductionAsync(
        FactoryCentralDbContext db,
        RequirementSourceConfig source,
        string knowledgeToken,
        ProjectConfig project,
        DeploymentConfiguration[] projectTargets,
        DeploymentJob[] publishedJobs,
        CancellationToken ct)
    {
        var pid = project.KnowledgeProjectId!.Trim().ToLowerInvariant();
        var knowledgeRepoUrl = $"https://github.com/{source.RepoOwner}/{source.RepoName}";
        var metadata = await github.GetRepositoryInfoAsync(source.RepoOwner, source.RepoName, knowledgeToken, ct);
        if (!metadata.Exists || (source.ExpectedRepositoryId.HasValue && source.ExpectedRepositoryId != metadata.Id))
            return;

        // Resolve repository token so we can check whether deployedCommitSha includes latestSourceSha
        string? repoToken = null;
        if (project.CredentialId is { } repoCredId &&
            await db.GitHubCredentials.FindAsync([repoCredId], ct) is { } repoCred &&
            !string.IsNullOrWhiteSpace(repoCred.ProtectedToken))
        {
            repoToken = vaults.GitHubCredentials.UnprotectString(repoCredId, repoCred.ProtectedToken);
        }

        // Gather known completed tickets in case there are newer implemented tickets pending deploy
        var completedTicketKeys = await db.KnowledgeSyncJobs.AsNoTracking()
            .Where(k => k.RepositoryId == project.Id && k.Status == KnowledgeSyncStates.Completed)
            .Select(k => k.JiraTicketId)
            .Distinct()
            .ToListAsync(ct);

        await KnowledgeFeedbackService.AcquirePublishLockAsync(ct);
        try
        {
            const int maxAttempts = 2;
            for (var attempt = 1; attempt <= maxAttempts; attempt++)
            {
                var head = await github.VerifyRemoteBranch(knowledgeRepoUrl, source.Branch, knowledgeToken, ct);
                if (!head.Exists || string.IsNullOrWhiteSpace(head.HeadSha))
                    return;

                var mainHeadSha = head.HeadSha;
                var (kjOk, currentKnowledgeJson, _) = await github.GetFileContentAsync(
                    source.RepoOwner, source.RepoName, "docs/knowledge.json", mainHeadSha, knowledgeToken, ct);
                var (pjOk, currentProjectsJson, _) = await github.GetFileContentAsync(
                    source.RepoOwner, source.RepoName, "PROJECTS.json", mainHeadSha, knowledgeToken, ct);
                if (!kjOk || string.IsNullOrWhiteSpace(currentKnowledgeJson) || !pjOk || string.IsNullOrWhiteSpace(currentProjectsJson))
                    return;

                var kRoot = JsonNode.Parse(currentKnowledgeJson)?.AsObject();
                var projectObj = (kRoot?["projects"] as JsonArray)?.OfType<JsonObject>()
                    .FirstOrDefault(p => string.Equals(p["projectId"]?.GetValue<string?>(), pid, StringComparison.OrdinalIgnoreCase));
                if (projectObj is null)
                    return;

                var latestMergedSource = (projectObj["source"] as JsonObject)?.DeepClone() as JsonObject ?? new JsonObject();
                var latestSourceSha = latestMergedSource["commit"]?.GetValue<string?>() ?? "";

                // Collect deployment records from GitHub directory + local published jobs
                var recordsByPath = new Dictionary<string, DiscoveredDeploymentRecord>(StringComparer.OrdinalIgnoreCase);

                var treePrefix = $"docs/deployments/{pid}/";
                var (treeOk, treeEntries, _, _) = await github.GetTreeRecursiveAsync(
                    source.RepoOwner, source.RepoName, mainHeadSha, knowledgeToken, ct);
                if (treeOk)
                {
                    var recordPaths = treeEntries
                        .Where(e => string.Equals(e.Type, "blob", StringComparison.OrdinalIgnoreCase) &&
                                    HistoricalRecordPathRegex().IsMatch(e.Path) &&
                                    e.Path.StartsWith(treePrefix, StringComparison.OrdinalIgnoreCase))
                        .Select(e => e.Path)
                        .OrderByDescending(p => p, StringComparer.OrdinalIgnoreCase)
                        .Take(15)
                        .ToArray();

                    foreach (var recPath in recordPaths)
                    {
                        var (rfOk, rfContent, _) = await github.GetFileContentAsync(
                            source.RepoOwner, source.RepoName, recPath, mainHeadSha, knowledgeToken, ct);
                        if (!rfOk || string.IsNullOrWhiteSpace(rfContent)) continue;

                        var parsed = TryBuildRecordFromJson(recPath, rfContent, projectTargets, publishedJobs);
                        if (parsed is not null)
                            recordsByPath[recPath] = parsed;
                    }
                }

                foreach (var job in publishedJobs.Where(j => !string.IsNullOrWhiteSpace(j.KnowledgePayloadJson)))
                {
                    var mode = job.Mode == DeploymentModes.Pages ? "github-pages" : "docker-compose";
                    var recPath = $"docs/deployments/{pid}/{mode}/{job.CreatedAt}-{job.Id:N}.json";
                    if (recordsByPath.ContainsKey(recPath)) continue;

                    var parsed = TryBuildRecordFromJson(recPath, job.KnowledgePayloadJson!, projectTargets, publishedJobs);
                    if (parsed is not null)
                        recordsByPath[recPath] = parsed;
                }

                if (recordsByPath.Count == 0)
                    return;

                var orderedRecords = recordsByPath.Values
                    .OrderByDescending(r => r.SortTimestampMs)
                    .ThenByDescending(r => r.RecordPath, StringComparer.OrdinalIgnoreCase)
                    .ToList();

                var nowIso = DateTimeOffset.UtcNow.ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ssZ");
                var latestRecord = orderedRecords[0];
                var byEnvironment = orderedRecords
                    .GroupBy(r => r.Environment, StringComparer.OrdinalIgnoreCase)
                    .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);

                var filesToBuild = new Dictionary<string, string>(StringComparer.Ordinal);
                var envSummaries = new JsonObject();

                foreach (var (envName, envRec) in byEnvironment.OrderBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase))
                {
                    var envSlug = SlugifyEnvironment(envName);
                    var envSnapshotPath = $"docs/deployments/{pid}/environments/{envSlug}.json";
                    var envFeatures = BuildFeaturesNode(envRec, completedTicketKeys);
                    var matchesSource = !string.IsNullOrWhiteSpace(envRec.DeployedCommitSha) &&
                                        !string.IsNullOrWhiteSpace(latestSourceSha) &&
                                        string.Equals(envRec.DeployedCommitSha, latestSourceSha, StringComparison.OrdinalIgnoreCase);
                    var includesSource = matchesSource;
                    if (!includesSource && IsSha(envRec.DeployedCommitSha) && IsSha(latestSourceSha))
                    {
                        var cmp = await github.CompareCommits(project.GitHubUrl, latestSourceSha, envRec.DeployedCommitSha!, repoToken, ct);
                        includesSource = cmp.Found && cmp.Status is "ahead" or "identical";
                    }

                    var envOutcome = BuildOutcomeNode(envRec);
                    var envObs = BuildObservedHealthNode(envRec);
                    var envDeployedVersion = BuildDeployedVersionNode(envRec, matchesSource, includesSource);

                    var envDoc = new JsonObject
                    {
                        ["schemaVersion"] = "1.0",
                        ["projectId"] = pid,
                        ["environment"] = envRec.Environment,
                        ["generatedAt"] = nowIso,
                        ["latestMergedSource"] = latestMergedSource.DeepClone(),
                        ["deployedVersion"] = envDeployedVersion.DeepClone(),
                        ["sourceCommitMatchesDeployed"] = matchesSource,
                        ["includesLatestMergedSource"] = includesSource,
                        ["lastDeploymentOutcome"] = envOutcome.DeepClone(),
                        ["observedRuntimeHealth"] = envObs.DeepClone(),
                        ["features"] = envFeatures.DeepClone(),
                        ["recentRecords"] = BuildRecentRecordsNode(orderedRecords.Where(r => string.Equals(r.Environment, envRec.Environment, StringComparison.OrdinalIgnoreCase)).Take(10))
                    };
                    filesToBuild[envSnapshotPath] = SerializeLf(envDoc);

                    envSummaries[envSlug] = new JsonObject
                    {
                        ["environment"] = envRec.Environment,
                        ["mode"] = envRec.Mode,
                        ["outcomeStatus"] = envRec.Status,
                        ["version"] = envRec.Version,
                        ["deployedCommitSha"] = envRec.DeployedCommitSha,
                        ["deployedAt"] = envRec.Timestamp,
                        ["runtimeHealthStatus"] = envRec.RuntimeHealthStatus,
                        ["lastObservedAt"] = envRec.LastObservedAt,
                        ["isLiveCheck"] = false,
                        ["applicationUrl"] = envRec.ApplicationUrl,
                        ["snapshotPath"] = envSnapshotPath,
                        ["recordPath"] = envRec.RecordPath
                    };
                }

                var latestMatchesSource = !string.IsNullOrWhiteSpace(latestRecord.DeployedCommitSha) &&
                                          !string.IsNullOrWhiteSpace(latestSourceSha) &&
                                          string.Equals(latestRecord.DeployedCommitSha, latestSourceSha, StringComparison.OrdinalIgnoreCase);
                var latestIncludesSource = latestMatchesSource;
                if (!latestIncludesSource && IsSha(latestRecord.DeployedCommitSha) && IsSha(latestSourceSha))
                {
                    var cmp = await github.CompareCommits(project.GitHubUrl, latestSourceSha, latestRecord.DeployedCommitSha!, repoToken, ct);
                    latestIncludesSource = cmp.Found && cmp.Status is "ahead" or "identical";
                }
                var latestFeatures = BuildFeaturesNode(latestRecord, completedTicketKeys);
                var latestOutcome = BuildOutcomeNode(latestRecord);
                var latestObs = BuildObservedHealthNode(latestRecord);
                var latestDeployedVersion = BuildDeployedVersionNode(latestRecord, latestMatchesSource, latestIncludesSource);
                var recentNodes = BuildRecentRecordsNode(orderedRecords.Take(10));
                var latestSnapshotPath = $"docs/deployments/{pid}/latest.json";

                var productionModelNode = new JsonObject
                {
                    ["updatedAt"] = nowIso,
                    ["deployedVersion"] = latestDeployedVersion.DeepClone(),
                    ["lastDeploymentOutcome"] = latestOutcome.DeepClone(),
                    ["observedRuntimeHealth"] = latestObs.DeepClone(),
                    ["features"] = latestFeatures.DeepClone(),
                    ["environments"] = envSummaries.DeepClone(),
                    ["recentRecords"] = recentNodes.DeepClone(),
                    ["snapshotPath"] = latestSnapshotPath
                };

                var latestDoc = new JsonObject
                {
                    ["schemaVersion"] = "1.0",
                    ["projectId"] = pid,
                    ["updatedAt"] = nowIso,
                    ["latestMergedSource"] = latestMergedSource.DeepClone(),
                    ["deployedVersion"] = latestDeployedVersion.DeepClone(),
                    ["sourceCommitMatchesDeployed"] = latestMatchesSource,
                    ["includesLatestMergedSource"] = latestIncludesSource,
                    ["lastDeploymentOutcome"] = latestOutcome.DeepClone(),
                    ["observedRuntimeHealth"] = latestObs.DeepClone(),
                    ["features"] = latestFeatures.DeepClone(),
                    ["environments"] = envSummaries.DeepClone(),
                    ["recentRecords"] = recentNodes.DeepClone(),
                    ["snapshotPath"] = latestSnapshotPath
                };
                filesToBuild[latestSnapshotPath] = SerializeLf(latestDoc);

                // Check idempotency before opening PR
                var currentProdJson = (projectObj["production"] as JsonObject)?.ToJsonString();
                var (_, existingLatest, _) = await github.GetFileContentAsync(
                    source.RepoOwner, source.RepoName, latestSnapshotPath, mainHeadSha, knowledgeToken, ct);
                var (_, existingPack, _) = await github.GetFileContentAsync(
                    source.RepoOwner, source.RepoName, $"knowledge/projects/{pid}/production.json", mainHeadSha, knowledgeToken, ct);

                var envMatches = true;
                foreach (var (path, content) in filesToBuild.Where(kv => kv.Key.Contains("/environments/", StringComparison.Ordinal)))
                {
                    var (efFound, efContent, _) = await github.GetFileContentAsync(
                        source.RepoOwner, source.RepoName, path, mainHeadSha, knowledgeToken, ct);
                    if (!efFound || !SemanticJsonEquals(efContent, content, "generatedAt"))
                    {
                        envMatches = false;
                        break;
                    }
                }

                if (envMatches &&
                    SemanticJsonEquals(currentProdJson, productionModelNode.ToJsonString(), "updatedAt") &&
                    SemanticJsonEquals(existingLatest, filesToBuild[latestSnapshotPath], "updatedAt") &&
                    !string.IsNullOrWhiteSpace(existingPack))
                {
                    return;
                }

                var shortSha = latestRecord.DeployedCommitSha is { Length: >= 8 } sha
                    ? sha[..8]
                    : "unpinned";
                var histTitle = $"{project.Name}: Production {latestRecord.Mode} {latestRecord.Status} ({shortSha})";
                var histDesc = $"Reconciled deployment snapshot for {pid} ({latestRecord.Environment} / {latestRecord.Mode}): outcome {latestRecord.Status}, observed health {latestRecord.RuntimeHealthStatus} (historical check, isLiveCheck: false), deployed features {((latestFeatures["deployedTickets"] as JsonArray)?.Count ?? 0)}.";

                var (foundInModel, updatedKnowledgeJson, updatedProjectsJson, contextPacks, nextRevision) =
                    KnowledgeProjectionEngine.ApplyProductionProjection(
                        currentKnowledgeJson,
                        currentProjectsJson,
                        pid,
                        productionModelNode,
                        histTitle,
                        histDesc,
                        latestRecord.DeployedCommitSha);

                if (!foundInModel)
                    return;

                var (validModel, valErrors) = KnowledgeProjectionEngine.ValidateKnowledgeModelAndRegistry(
                    updatedKnowledgeJson, updatedProjectsJson, contextPacks);
                if (!validModel)
                    throw new InvalidOperationException("Production knowledge projection failed validation: " + string.Join("; ", valErrors));

                filesToBuild["docs/knowledge.json"] = updatedKnowledgeJson;
                filesToBuild["PROJECTS.json"] = updatedProjectsJson;
                foreach (var (packPath, packContent) in contextPacks)
                    filesToBuild[packPath] = packContent;

                var (tdFound, tdContent, _) = await github.GetFileContentAsync(
                    source.RepoOwner, source.RepoName, "templates/requirement.draft.json", mainHeadSha, knowledgeToken, ct);
                var updatedDraft = tdFound
                    ? KnowledgeProjectionEngine.UpdateTemplateDraftRevisionIfPresent(tdContent, nextRevision)
                    : null;
                if (!string.IsNullOrWhiteSpace(updatedDraft))
                    filesToBuild["templates/requirement.draft.json"] = updatedDraft;

                var commitEntries = new List<GitHubClientService.CommitFileEntry>(filesToBuild.Count);
                foreach (var (filePath, fileContent) in filesToBuild)
                {
                    var normalized = fileContent.Replace("\r\n", "\n");
                    Require(SecretRedactor.Redact(normalized) == normalized, $"Sensitive content blocked in {filePath}.");
                    var findings = KnowledgeProjectionEngine.ScanSensitiveContent(normalized);
                    Require(findings.Count == 0, $"Sensitive content blocked in {filePath}: {string.Join(", ", findings)}");
                    commitEntries.Add(new(filePath, Encoding.UTF8.GetBytes(normalized)));
                }

                var prBranch = $"knowledge-production/{pid}-{DateTimeOffset.UtcNow.ToUnixTimeSeconds()}-a{attempt}";
                var created = await github.CreateBranchRefAsync(
                    source.RepoOwner, source.RepoName, prBranch, mainHeadSha, knowledgeToken, ct);
                if (!created.Success)
                    throw new InvalidOperationException(created.Error ?? "Could not create production knowledge branch.");

                var commitMsg = $"docs(production): update {pid} production knowledge & context packs";
                var commit = await github.CommitFilesToBranchAsync(
                    source.RepoOwner, source.RepoName, prBranch, mainHeadSha, commitEntries, commitMsg, knowledgeToken, ct);
                if (!commit.Success || string.IsNullOrWhiteSpace(commit.NewCommitSha))
                    throw new InvalidOperationException(commit.Error ?? "Could not commit production knowledge files.");

                var prBody = $"""
                    Automated production knowledge consolidation and Atlas context pack regeneration.

                    - **Project**: `{pid}`
                    - **Environment / Mode**: `{latestRecord.Environment}` / `{latestRecord.Mode}`
                    - **Outcome**: `{latestRecord.Status}`
                    - **Deployed Commit**: `{latestRecord.DeployedCommitSha ?? "none"}`
                    - **Observed Runtime Health**: `{latestRecord.RuntimeHealthStatus}` (`isLiveCheck: false`, observed `{latestRecord.LastObservedAt}`)
                    """;

                var pr = await github.CreateDraftPullRequest(
                    knowledgeRepoUrl,
                    $"docs(production): {pid} {latestRecord.Environment} ({latestRecord.Status})",
                    prBranch,
                    source.Branch,
                    prBody,
                    knowledgeToken,
                    ct,
                    draft: false);
                if (!pr.Success || !pr.PrNumber.HasValue)
                    throw new InvalidOperationException(pr.Message);

                var prHeadSha = pr.HeadSha ?? commit.NewCommitSha;
                var checks = await WaitForProductionPrChecksAsync(source.RepoOwner, source.RepoName, prHeadSha, knowledgeToken, ct);
                if (!checks.AllPassed)
                    throw new InvalidOperationException($"Production knowledge PR #{pr.PrNumber} checks did not pass: {checks.Summary}");

                var merge = await github.MergePullRequest(knowledgeRepoUrl, pr.PrNumber.Value, prHeadSha, commitMsg, knowledgeToken, ct);
                if (!merge.Merged)
                {
                    if (attempt < maxAttempts) continue;
                    throw new InvalidOperationException($"Production knowledge PR #{pr.PrNumber} merge failed: {merge.Message}");
                }

                return;
            }
        }
        finally
        {
            KnowledgeFeedbackService.ReleasePublishLock();
        }
    }

    private async Task<(bool AllPassed, bool AnyPending, string Summary)> WaitForProductionPrChecksAsync(
        string owner, string repo, string headSha, string token, CancellationToken ct)
    {
        for (var i = 0; i < 24; i++)
        {
            var res = await github.GetPullRequestChecksAsync(owner, repo, headSha, token, ct);
            if (res.AllPassed || !res.AnyPending)
                return res;
            if (i < 23)
                await Task.Delay(TimeSpan.FromSeconds(5), ct);
        }
        return await github.GetPullRequestChecksAsync(owner, repo, headSha, token, ct);
    }

    private static DiscoveredDeploymentRecord? TryBuildRecordFromJson(
        string recordPath,
        string rawJson,
        DeploymentConfiguration[] projectTargets,
        DeploymentJob[] publishedJobs)
    {
        try
        {
            using var doc = JsonDocument.Parse(rawJson);
            var root = doc.RootElement;
            var mode = root.TryGetProperty("mode", out var modeEl) ? modeEl.GetString() ?? "docker-compose" : "docker-compose";
            var recStatus = root.TryGetProperty("status", out var statusEl) ? statusEl.GetString() ?? "Unknown" : "Unknown";
            var version = root.TryGetProperty("version", out var verEl) && verEl.ValueKind == JsonValueKind.String ? verEl.GetString() : null;
            var sha = root.TryGetProperty("deployedCommitSha", out var shaEl) && shaEl.ValueKind == JsonValueKind.String ? shaEl.GetString() : null;
            var timestamp = root.TryGetProperty("timestamp", out var tsEl) && tsEl.ValueKind == JsonValueKind.String ? tsEl.GetString() ?? "" : "";
            var arch = root.TryGetProperty("architecture", out var archEl) && archEl.ValueKind == JsonValueKind.String ? archEl.GetString() : null;
            var infra = root.TryGetProperty("infrastructure", out var infraEl) && infraEl.ValueKind == JsonValueKind.String ? infraEl.GetString() : null;
            var recUrl = root.TryGetProperty("applicationUrl", out var urlEl) && urlEl.ValueKind == JsonValueKind.String ? urlEl.GetString() : null;

            var features = new List<RecordedFeatureEntry>();
            if (root.TryGetProperty("features", out var featsEl) && featsEl.ValueKind == JsonValueKind.Array)
            {
                foreach (var f in featsEl.EnumerateArray())
                {
                    var key = f.TryGetProperty("issueKey", out var kEl) ? kEl.GetString() ?? "" : "";
                    var deployed = f.TryGetProperty("deployed", out var dEl) && dEl.ValueKind == JsonValueKind.True;
                    if (!string.IsNullOrWhiteSpace(key))
                        features.Add(new(key, deployed));
                }
            }

            // Correlate with local DB job and DeploymentConfiguration when available
            var job = publishedJobs.FirstOrDefault(j =>
                (!string.IsNullOrWhiteSpace(version) && string.Equals(j.Id.ToString("N"), version, StringComparison.OrdinalIgnoreCase)) ||
                recordPath.EndsWith($"-{j.Id:N}.json", StringComparison.OrdinalIgnoreCase));

            var targetMode = mode == "github-pages" ? DeploymentModes.Pages : DeploymentModes.Compose;
            var target = (job is not null ? projectTargets.FirstOrDefault(t => t.Id == job.DeploymentId) : null)
                ?? projectTargets.FirstOrDefault(t => t.Mode == targetMode);

            var environment = !string.IsNullOrWhiteSpace(target?.Environment) ? target!.Environment.Trim() : "production";
            var allowUrl = target?.PublishUrl ?? false;
            var safeUrl = allowUrl ? (recUrl ?? job?.ApplicationUrl) : null;
            if (!allowUrl && safeUrl is not null)
                safeUrl = null;

            var services = job is not null ? ParseSanitizedServices(job.ServicesJson) : [];
            var runtimeHealthStatus = job is not null
                ? (string.IsNullOrWhiteSpace(job.VerificationStatus) ? (recStatus == "Feature Deployed" ? "Healthy" : "Unhealthy") : job.VerificationStatus)
                : (recStatus == "Feature Deployed" ? "Healthy" : "Unhealthy");

            var outcomeStatus = job is not null && !string.IsNullOrWhiteSpace(job.Status)
                ? job.Status
                : (recStatus == "Feature Deployed" ? "Success" : recStatus);

            var observedAt = job?.CompletedAt is { } completedMs
                ? DateTimeOffset.FromUnixTimeMilliseconds(completedMs).ToString("O")
                : (!string.IsNullOrWhiteSpace(timestamp) ? timestamp : DateTimeOffset.UtcNow.ToString("O"));

            var sortMs = job?.CompletedAt ?? job?.CreatedAt ?? ParseTimestampMs(recordPath, timestamp);

            return new DiscoveredDeploymentRecord(
                RecordPath: recordPath,
                Mode: mode,
                Environment: environment,
                Status: outcomeStatus,
                Version: version ?? job?.Id.ToString("N"),
                DeployedCommitSha: sha,
                Timestamp: string.IsNullOrWhiteSpace(timestamp) ? observedAt : timestamp,
                SortTimestampMs: sortMs,
                Architecture: arch,
                Infrastructure: infra,
                ApplicationUrl: safeUrl,
                RuntimeHealthStatus: runtimeHealthStatus,
                LastObservedAt: observedAt,
                PullRequestNumber: job?.KnowledgePullRequestNumber,
                Services: services,
                Features: features);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static List<ServiceHealthSnapshot> ParseSanitizedServices(string? servicesJson)
    {
        var result = new List<ServiceHealthSnapshot>();
        if (string.IsNullOrWhiteSpace(servicesJson))
            return result;
        try
        {
            using var doc = JsonDocument.Parse(servicesJson);
            JsonElement arrEl;
            if (doc.RootElement.ValueKind == JsonValueKind.Object &&
                doc.RootElement.TryGetProperty("containers", out var cEl) &&
                cEl.ValueKind == JsonValueKind.Array)
            {
                arrEl = cEl;
            }
            else if (doc.RootElement.ValueKind == JsonValueKind.Array)
            {
                arrEl = doc.RootElement;
            }
            else
            {
                return result;
            }

            foreach (var item in arrEl.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object) continue;
                var name = item.TryGetProperty("name", out var nEl) ? nEl.GetString()
                    : (item.TryGetProperty("service", out var svEl) ? svEl.GetString() : null);
                var state = item.TryGetProperty("state", out var stEl) ? stEl.GetString() : "unknown";
                var health = item.TryGetProperty("health", out var hEl) ? hEl.GetString() : "none";
                if (!string.IsNullOrWhiteSpace(name))
                {
                    result.Add(new ServiceHealthSnapshot(
                        name.Trim(),
                        string.IsNullOrWhiteSpace(state) ? "unknown" : state.Trim(),
                        string.IsNullOrWhiteSpace(health) ? "none" : health.Trim()));
                }
            }
        }
        catch (JsonException) { }
        return result;
    }

    private static JsonObject BuildDeployedVersionNode(DiscoveredDeploymentRecord rec, bool matchesSource, bool includesSource) => new()
    {
        ["mode"] = rec.Mode,
        ["environment"] = rec.Environment,
        ["version"] = rec.Version,
        ["deployedCommitSha"] = rec.DeployedCommitSha,
        ["deployedAt"] = rec.Timestamp,
        ["applicationUrl"] = rec.ApplicationUrl,
        ["sourceCommitMatchesDeployed"] = matchesSource,
        ["includesLatestMergedSource"] = includesSource,
        ["architecture"] = rec.Architecture,
        ["infrastructure"] = rec.Infrastructure
    };

    private static JsonObject BuildOutcomeNode(DiscoveredDeploymentRecord rec) => new()
    {
        ["status"] = rec.Status,
        ["mode"] = rec.Mode,
        ["environment"] = rec.Environment,
        ["version"] = rec.Version,
        ["deployedCommitSha"] = rec.DeployedCommitSha,
        ["timestamp"] = rec.Timestamp,
        ["architecture"] = rec.Architecture,
        ["infrastructure"] = rec.Infrastructure,
        ["applicationUrl"] = rec.ApplicationUrl,
        ["recordPath"] = rec.RecordPath,
        ["pullRequestNumber"] = rec.PullRequestNumber
    };

    private static JsonObject BuildObservedHealthNode(DiscoveredDeploymentRecord rec)
    {
        var svcs = new JsonArray();
        foreach (var s in rec.Services)
        {
            svcs.Add(new JsonObject
            {
                ["name"] = s.Name,
                ["state"] = s.State,
                ["health"] = s.Health
            });
        }
        return new JsonObject
        {
            ["status"] = rec.RuntimeHealthStatus,
            ["lastObservedAt"] = rec.LastObservedAt,
            ["isLiveCheck"] = false,
            ["summary"] = $"Historical verification observed at {rec.LastObservedAt} during {rec.Mode} deployment ({rec.RuntimeHealthStatus}). Static public knowledge does not continuously poll live runtime health.",
            ["services"] = svcs
        };
    }

    private static JsonObject BuildFeaturesNode(DiscoveredDeploymentRecord rec, List<string> completedTicketKeys)
    {
        var deployed = rec.Features
            .Where(f => f.Deployed)
            .Select(f => f.IssueKey)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(k => k, StringComparer.OrdinalIgnoreCase)
            .ToList();

        var fromRecordImpl = rec.Features
            .Select(f => f.IssueKey)
            .Distinct(StringComparer.OrdinalIgnoreCase);

        var implemented = fromRecordImpl
            .Concat(completedTicketKeys.Where(k => JiraTicket().IsMatch(k)))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(k => k, StringComparer.OrdinalIgnoreCase)
            .ToList();

        var pending = implemented
            .Where(k => !deployed.Contains(k, StringComparer.OrdinalIgnoreCase))
            .ToList();

        return new JsonObject
        {
            ["implementedTickets"] = ToStringArray(implemented),
            ["deployedTickets"] = ToStringArray(deployed),
            ["implementedPendingDeployTickets"] = ToStringArray(pending)
        };
    }

    private static JsonArray BuildRecentRecordsNode(IEnumerable<DiscoveredDeploymentRecord> records)
    {
        var arr = new JsonArray();
        foreach (var r in records)
        {
            arr.Add(new JsonObject
            {
                ["mode"] = r.Mode,
                ["environment"] = r.Environment,
                ["status"] = r.Status,
                ["version"] = r.Version,
                ["deployedCommitSha"] = r.DeployedCommitSha,
                ["timestamp"] = r.Timestamp,
                ["runtimeHealthStatus"] = r.RuntimeHealthStatus,
                ["recordPath"] = r.RecordPath
            });
        }
        return arr;
    }

    private static bool SemanticJsonEquals(string? a, string? b, params string[] volatileKeys)
    {
        if (string.IsNullOrWhiteSpace(a) || string.IsNullOrWhiteSpace(b))
            return false;
        try
        {
            var na = JsonNode.Parse(a);
            var nb = JsonNode.Parse(b);
            if (na is null || nb is null) return false;
            StripKeys(na, volatileKeys);
            StripKeys(nb, volatileKeys);
            return string.Equals(na.ToJsonString(), nb.ToJsonString(), StringComparison.Ordinal);
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static void StripKeys(JsonNode node, string[] volatileKeys)
    {
        if (node is JsonObject obj)
        {
            foreach (var k in volatileKeys)
                obj.Remove(k);
            foreach (var kv in obj.ToList())
            {
                if (kv.Value is not null)
                    StripKeys(kv.Value, volatileKeys);
            }
        }
        else if (node is JsonArray arr)
        {
            foreach (var item in arr)
            {
                if (item is not null)
                    StripKeys(item, volatileKeys);
            }
        }
    }

    private static JsonArray ToStringArray(IEnumerable<string> values)
    {
        var arr = new JsonArray();
        foreach (var v in values)
            arr.Add(JsonValue.Create(v));
        return arr;
    }

    private static long ParseTimestampMs(string recordPath, string timestamp)
    {
        var file = Path.GetFileNameWithoutExtension(recordPath);
        var dash = file.IndexOf('-');
        if (dash > 0 && long.TryParse(file[..dash], out var ms))
            return ms;
        if (DateTimeOffset.TryParse(timestamp, out var dto))
            return dto.ToUnixTimeMilliseconds();
        return 0;
    }

    private static string SlugifyEnvironment(string raw)
    {
        var s = EnvSlugRegex().Replace(raw.Trim().ToLowerInvariant(), "-").Trim('-');
        return string.IsNullOrWhiteSpace(s) ? "production" : s;
    }

    private static string SerializeLf(JsonNode node)
        => node.ToJsonString(IndentedJson).Replace("\r\n", "\n") + "\n";

    [GeneratedRegex(@"^docs/deployments/[a-z0-9-]+/(?:docker-compose|github-pages)/\d+-[a-f0-9]+\.json$", RegexOptions.IgnoreCase)]
    private static partial Regex HistoricalRecordPathRegex();

    [GeneratedRegex(@"[^a-z0-9-]+")]
    private static partial Regex EnvSlugRegex();
}
