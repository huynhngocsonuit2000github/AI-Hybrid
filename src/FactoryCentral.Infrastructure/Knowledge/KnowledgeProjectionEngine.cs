using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using FactoryCentral.Domain.Requirements;
using FactoryCentral.Infrastructure.Requirements;

namespace FactoryCentral.Infrastructure.Knowledge;

public sealed record KnowledgeFeaturePatch(
    string Id,
    string Name,
    string Description,
    string? Status = "source-documented",
    string[]? ModuleIds = null,
    string[]? Rules = null,
    string? Verification = null);

public sealed record KnowledgeModulePatch(
    string Id,
    string Name,
    string Description,
    string? Evidence = null,
    string? Status = "source-documented",
    string[]? DependsOn = null,
    string[]? SourcePaths = null);

public sealed record KnowledgeDetailPatch(
    string Section, // journeys | interfaces | data | quality
    string Id,
    string Title,
    string Summary,
    string[] Items,
    string[]? SourcePaths = null);

public sealed record KnowledgeDecisionPatch(
    string Id,
    string Title,
    string Description,
    string Status = "Documented");

public sealed record KnowledgeDiagramNodePatch(
    string Id,
    string Label,
    string Sub,
    string Kind); // experience | knowledge | service | delivery

public sealed record KnowledgeDiagramEdgePatch(
    string From,
    string To,
    string? Label = null);

public sealed record KnowledgeDiagramPatch(
    string? DiagramId,
    KnowledgeDiagramNodePatch[]? NodesToAdd = null,
    KnowledgeDiagramEdgePatch[]? EdgesToAdd = null);

public sealed record KnowledgePatchDto(
    string SummaryNote,
    string[] ChangedSections,
    KnowledgeFeaturePatch[]? ProductFeatures = null,
    KnowledgeModulePatch[]? Modules = null,
    KnowledgeDetailPatch[]? Details = null,
    KnowledgeDecisionPatch[]? Decisions = null,
    KnowledgeDiagramPatch? DiagramUpdate = null,
    string[]? RoadmapUpdates = null,
    string[]? TechnicalFeatures = null,
    string? HistoryTitle = null,
    string? HistoryDescription = null);

public sealed record ProposalSyncStateDto(
    string RequirementId,
    int Version,
    string Title,
    string ApprovedAt,
    string ApprovalStatus,
    int JiraCreated,
    int JiraTotal,
    int ImplementedCount,
    int KnowledgeSyncedCount,
    string ImplementationStatus,
    string KnowledgeSyncStatus,
    string OverallStatus,
    string? LastSyncedAt,
    string? LastCommitSha,
    string? LastError);

public sealed record ProjectKnowledgeSyncSnapshot(
    string SchemaVersion,
    string ProjectId,
    int Revision,
    string UpdatedAt,
    string? LastKnowledgeSyncAt,
    string? KnowledgeCommitSha,
    int? KnowledgeRevision,
    string PagesStatus,
    string? PagesVerifiedAt,
    bool PublicSourcePublished,
    ProposalSyncStateDto[] Proposals,
    string[] UpcomingFeatures);

public static partial class KnowledgeProjectionEngine
{
    private static readonly JsonSerializerOptions IndentedLf = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    private static readonly string[] RequiredDetailSections = ["journeys", "interfaces", "data", "quality"];
    private static readonly HashSet<string> AllowedDiagramKinds = new(StringComparer.Ordinal)
        { "experience", "knowledge", "service", "delivery" };

    public static IReadOnlyList<string> ScanSensitiveContent(string content)
    {
        var findings = new List<string>();
        if (string.IsNullOrEmpty(content)) return findings;

        if (GitHubPatRegex().IsMatch(content)) findings.Add("GitHub PAT pattern detected");
        if (AtlassianTokenRegex().IsMatch(content)) findings.Add("Atlassian API token pattern detected");
        if (OpenAiKeyRegex().IsMatch(content)) findings.Add("API secret key (sk-*) pattern detected");
        if (GoogleApiKeyRegex().IsMatch(content)) findings.Add("Google API key pattern detected");
        if (PrivateKeyBlockRegex().IsMatch(content)) findings.Add("Private key PEM block detected");
        if (BearerHeaderRegex().IsMatch(content)) findings.Add("Bearer token detected");
        if (SensitiveAssignRegex().IsMatch(content)) findings.Add("Credential/password assignment detected");
        if (WindowsLocalPathRegex().IsMatch(content)) findings.Add("Local Windows path leakage detected");

        return findings;
    }

    public static (bool Valid, IReadOnlyList<string> Errors) ValidateKnowledgeModelAndRegistry(
        string knowledgeJsonText,
        string projectsJsonText,
        IReadOnlyDictionary<string, string>? expectedGeneratedPacks = null)
    {
        var errors = new List<string>();
        var secretFindings = ScanSensitiveContent(knowledgeJsonText);
        if (secretFindings.Count > 0)
            errors.AddRange(secretFindings.Select(f => $"Sensitive data blocked in docs/knowledge.json: {f}"));

        var regSecrets = ScanSensitiveContent(projectsJsonText);
        if (regSecrets.Count > 0)
            errors.AddRange(regSecrets.Select(f => $"Sensitive data blocked in PROJECTS.json: {f}"));

        JsonNode? mNode;
        JsonNode? rNode;
        try
        {
            mNode = JsonNode.Parse(knowledgeJsonText);
            rNode = JsonNode.Parse(projectsJsonText);
        }
        catch (JsonException ex)
        {
            errors.Add($"Malformed JSON: {ex.Message}");
            return (false, errors);
        }

        if (mNode is not JsonObject m || rNode is not JsonObject reg)
        {
            errors.Add("Root knowledge.json and PROJECTS.json must be JSON objects.");
            return (false, errors);
        }

        if ((m["schemaVersion"]?.GetValue<int?>() ?? 0) != 1)
            errors.Add("knowledge.json schemaVersion must equal 1.");
        if (!string.Equals(m["publication"]?.GetValue<string?>(), "public-reviewed-projection", StringComparison.Ordinal))
            errors.Add("knowledge.json publication must equal 'public-reviewed-projection'.");
        if (reg["executionEnabled"]?.GetValue<bool?>() != false)
            errors.Add("PROJECTS.json executionEnabled must be false.");

        var rev = m["revision"]?.GetValue<int?>() ?? 0;
        var history = m["history"] as JsonArray;
        if (history is null || history.Count == 0 || (history[0]?["revision"]?.GetValue<int?>() ?? -1) != rev)
            errors.Add("knowledge.json history[0].revision must equal top-level revision.");

        var diagrams = m["diagrams"] as JsonArray;
        var diagramIds = new HashSet<string>(StringComparer.Ordinal);
        if (diagrams is not null)
        {
            foreach (var dItem in diagrams)
            {
                if (dItem is not JsonObject d) { errors.Add("Invalid diagram entry."); continue; }
                var did = d["id"]?.GetValue<string?>() ?? "";
                if (string.IsNullOrWhiteSpace(did) || !diagramIds.Add(did))
                    errors.Add($"Duplicate or empty diagram id '{did}'.");
                var width = d["width"]?.GetValue<int?>() ?? 0;
                var height = d["height"]?.GetValue<int?>() ?? 0;
                if (width <= 0 || height <= 0)
                    errors.Add($"Diagram '{did}' must have positive dimensions.");

                var nodeIds = new HashSet<string>(StringComparer.Ordinal);
                if (d["nodes"] is JsonArray nodesArr)
                {
                    foreach (var nItem in nodesArr)
                    {
                        if (nItem is not JsonObject n) continue;
                        var nid = n["id"]?.GetValue<string?>() ?? "";
                        var kind = n["kind"]?.GetValue<string?>() ?? "";
                        var x = n["x"]?.GetValue<int?>() ?? -1;
                        var y = n["y"]?.GetValue<int?>() ?? -1;
                        if (string.IsNullOrWhiteSpace(nid) || !nodeIds.Add(nid))
                            errors.Add($"Diagram '{did}' has duplicate or empty node id '{nid}'.");
                        if (!AllowedDiagramKinds.Contains(kind))
                            errors.Add($"Diagram '{did}' node '{nid}' has invalid kind '{kind}'.");
                        if (x < 0 || y < 0 || x + 220 > width || y + 62 > height)
                            errors.Add($"Diagram '{did}' node '{nid}' exceeds canvas bounds ({x},{y} in {width}x{height}).");
                    }
                }
                if (d["edges"] is JsonArray edgesArr)
                {
                    foreach (var eItem in edgesArr)
                    {
                        if (eItem is not JsonObject e) continue;
                        var from = e["from"]?.GetValue<string?>() ?? "";
                        var to = e["to"]?.GetValue<string?>() ?? "";
                        if (!nodeIds.Contains(from) || !nodeIds.Contains(to))
                            errors.Add($"Diagram '{did}' edge {from}->{to} references missing node.");
                    }
                }
            }
        }

        var projects = m["projects"] as JsonArray;
        var regProjects = reg["projects"] as JsonArray;
        if (projects is null || regProjects is null)
        {
            errors.Add("projects array missing in knowledge.json or PROJECTS.json.");
            return (false, errors);
        }

        var seenRouteIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var pItem in projects)
        {
            if (pItem is not JsonObject p) { errors.Add("Invalid project entry."); continue; }
            var pid = p["projectId"]?.GetValue<string?>() ?? "";
            var routeId = p["id"]?.GetValue<string?>() ?? "";
            if (string.IsNullOrWhiteSpace(routeId) || !seenRouteIds.Add(routeId))
                errors.Add($"Duplicate or missing project route id '{routeId}'.");

            var diagRefs = p["diagramIds"] as JsonArray;
            if (diagRefs is null || diagRefs.Count == 0)
                errors.Add($"Project '{pid}' must reference at least one diagram.");
            else
            {
                foreach (var dr in diagRefs)
                {
                    var id = dr?.GetValue<string?>() ?? "";
                    if (!diagramIds.Contains(id))
                        errors.Add($"Project '{pid}' references unknown diagram '{id}'.");
                }
            }

            var commit = p["source"]?["commit"]?.GetValue<string?>() ?? "";
            if (!Sha40Regex().IsMatch(commit))
                errors.Add($"Project '{pid}' source.commit must be a 40-char lowercase SHA.");

            var regMatch = regProjects.OfType<JsonObject>().FirstOrDefault(x =>
                string.Equals(x["id"]?.GetValue<string?>(), pid, StringComparison.Ordinal) &&
                string.Equals(x["sourceCommit"]?.GetValue<string?>(), commit, StringComparison.Ordinal) &&
                x["executionEnabled"]?.GetValue<bool?>() == false);
            if (regMatch is null)
                errors.Add($"PROJECTS.json entry for '{pid}' missing, sourceCommit mismatch, or executionEnabled != false.");

            if (p["details"] is not JsonObject details)
            {
                errors.Add($"Project '{pid}' missing details object.");
            }
            else
            {
                foreach (var sec in RequiredDetailSections)
                {
                    if (details[sec] is not JsonArray arr || arr.Count == 0)
                    {
                        errors.Add($"Project '{pid}' details.{sec} must be non-empty.");
                        continue;
                    }
                    foreach (var d in arr.OfType<JsonObject>())
                    {
                        if (d["items"] is not JsonArray items || items.Count == 0)
                            errors.Add($"Project '{pid}' details.{sec} entry missing items.");
                        if (d["refs"] is JsonArray refs)
                        {
                            foreach (var rf in refs.OfType<JsonObject>())
                            {
                                var u = rf["url"]?.GetValue<string?>() ?? "";
                                if (!u.StartsWith("https://github.com/", StringComparison.Ordinal))
                                    errors.Add($"Project '{pid}' ref URL must start with https://github.com/: '{u}'.");
                            }
                        }
                    }
                }
            }

            var modIds = new HashSet<string>(StringComparer.Ordinal);
            if (p["moduleRecords"] is JsonArray mods)
            {
                foreach (var mod in mods.OfType<JsonObject>())
                {
                    var mid = mod["id"]?.GetValue<string?>() ?? "";
                    if (string.IsNullOrWhiteSpace(mid) || !modIds.Add(mid))
                        errors.Add($"Project '{pid}' duplicate or empty moduleRecord id '{mid}'.");
                }
                foreach (var mod in mods.OfType<JsonObject>())
                {
                    if (mod["dependsOn"] is JsonArray deps)
                    {
                        foreach (var dep in deps)
                        {
                            var did = dep?.GetValue<string?>() ?? "";
                            if (!modIds.Contains(did))
                                errors.Add($"Project '{pid}' module '{mod["id"]}' dependsOn unknown module '{did}'.");
                        }
                    }
                }
            }

            var featIds = new HashSet<string>(StringComparer.Ordinal);
            if (p["featureRecords"] is JsonArray feats)
            {
                foreach (var f in feats.OfType<JsonObject>())
                {
                    var fid = f["id"]?.GetValue<string?>() ?? "";
                    if (string.IsNullOrWhiteSpace(fid) || !featIds.Add(fid))
                        errors.Add($"Project '{pid}' duplicate or empty featureRecord id '{fid}'.");
                    if (f["moduleIds"] is JsonArray fmods)
                    {
                        foreach (var fm in fmods)
                        {
                            var fmid = fm?.GetValue<string?>() ?? "";
                            if (!modIds.Contains(fmid))
                                errors.Add($"Project '{pid}' feature '{fid}' references unknown module '{fmid}'.");
                        }
                    }
                }
            }

            var ctxPath = p["contextPath"]?.GetValue<string?>() ?? "";
            if (expectedGeneratedPacks is not null && !expectedGeneratedPacks.ContainsKey(ctxPath))
                errors.Add($"Missing generated context pack '{ctxPath}'.");
            var prodPackPath = $"knowledge/projects/{pid}/production.json";
            if (expectedGeneratedPacks is not null && !expectedGeneratedPacks.ContainsKey(prodPackPath))
                errors.Add($"Missing generated context pack '{prodPackPath}'.");
        }

        return (errors.Count == 0, errors);
    }

    public static (string KnowledgeJson, string ProjectsJson, Dictionary<string, string> ContextPacks) ApplyIncrementalUpdate(
        string currentKnowledgeJson,
        string currentProjectsJson,
        string projectId,
        string projectDisplayName,
        string sourceRepoOwnerRepo,
        string sourceBranch,
        string sourceMergeSha,
        bool includePublicSourceLinks,
        string jiraTicketId,
        int pullRequestNumber,
        ParsedApprovedRequirement? approvedRequirement,
        KnowledgePatchDto patch,
        string[] upcomingFeatures)
    {
        var model = JsonNode.Parse(currentKnowledgeJson)?.AsObject()
            ?? throw new InvalidOperationException("docs/knowledge.json is not a valid JSON object.");
        var registry = JsonNode.Parse(currentProjectsJson)?.AsObject()
            ?? throw new InvalidOperationException("PROJECTS.json is not a valid JSON object.");

        var normalizedSlug = projectId.Trim().ToLowerInvariant();
        var nextRevision = (model["revision"]?.GetValue<int?>() ?? 0) + 1;
        model["revision"] = nextRevision;

        var projectsArr = model["projects"] as JsonArray ?? [];
        if (model["projects"] is null) model["projects"] = projectsArr;

        var diagramsArr = model["diagrams"] as JsonArray ?? [];
        if (model["diagrams"] is null) model["diagrams"] = diagramsArr;

        var projectObj = projectsArr.OfType<JsonObject>().FirstOrDefault(p =>
            string.Equals(p["projectId"]?.GetValue<string?>(), normalizedSlug, StringComparison.OrdinalIgnoreCase));

        if (projectObj is null)
        {
            projectObj = BootstrapProjectEntry(
                normalizedSlug,
                projectDisplayName,
                sourceRepoOwnerRepo,
                sourceBranch,
                sourceMergeSha,
                approvedRequirement,
                diagramsArr);
            projectsArr.Add(projectObj);
        }

        // Update pinned source commit & status for this project ONLY
        if (projectObj["source"] is not JsonObject srcObj)
        {
            srcObj = new JsonObject();
            projectObj["source"] = srcObj;
        }
        srcObj["repository"] = sourceRepoOwnerRepo;
        srcObj["branch"] = sourceBranch;
        srcObj["commit"] = sourceMergeSha.ToLowerInvariant();
        srcObj["version"] = $"sync-{DateTimeOffset.UtcNow:yyyyMMdd}-r{nextRevision}";
        srcObj["status"] = $"Merged implementation verified via PR #{pullRequestNumber}; knowledge synchronized.";

        if (projectObj["production"] is JsonObject existingProd)
        {
            RefreshProductionAgainstMergedSource(existingProd, sourceMergeSha.ToLowerInvariant(), jiraTicketId);
        }

        var baseBlobRefUrl = $"https://github.com/{sourceRepoOwnerRepo}/blob/{sourceMergeSha.ToLowerInvariant()}/";
        if (!includePublicSourceLinks)
            baseBlobRefUrl = "https://github.com/huynhngocsonuit2000github/application-factory-knowledge/blob/main/PROJECTS.json";

        // 1. Update featureRecords & concise features summary (deduplicated, never overwrites unrelated features)
        var featureRecords = EnsureArray(projectObj, "featureRecords");
        var summaryFeatures = EnsureArray(projectObj, "features");
        if (patch.ProductFeatures is { Length: > 0 })
        {
            foreach (var f in patch.ProductFeatures)
            {
                var fid = Slugify(f.Id, "feature");
                var existing = featureRecords.OfType<JsonObject>()
                    .FirstOrDefault(x => string.Equals(x["id"]?.GetValue<string?>(), fid, StringComparison.OrdinalIgnoreCase) ||
                                         string.Equals(x["name"]?.GetValue<string?>(), f.Name, StringComparison.OrdinalIgnoreCase));
                var modIds = (f.ModuleIds ?? [])
                    .Select(x => Slugify(x, "mod"))
                    .Where(x => !string.IsNullOrWhiteSpace(x))
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToArray();

                if (existing is null)
                {
                    featureRecords.Add(new JsonObject
                    {
                        ["id"] = fid,
                        ["name"] = f.Name.Trim(),
                        ["description"] = f.Description.Trim(),
                        ["status"] = f.Status ?? "source-documented",
                        ["moduleIds"] = ToJsonArray(modIds),
                        ["rules"] = ToJsonArray(f.Rules is { Length: > 0 } ? f.Rules : ["Preserve merged behavior and API contracts."]),
                        ["verification"] = f.Verification ?? $"Verified via merged PR #{pullRequestNumber}."
                    });
                }
                else
                {
                    existing["description"] = f.Description.Trim();
                    existing["status"] = f.Status ?? existing["status"]?.GetValue<string?>() ?? "source-documented";
                    existing["verification"] = f.Verification ?? $"Updated via merged PR #{pullRequestNumber}.";
                    if (modIds.Length > 0)
                    {
                        var curMods = existing["moduleIds"] as JsonArray ?? [];
                        var mergedMods = curMods.Select(n => n?.GetValue<string?>() ?? "")
                            .Concat(modIds)
                            .Where(s => !string.IsNullOrWhiteSpace(s))
                            .Distinct(StringComparer.OrdinalIgnoreCase);
                        existing["moduleIds"] = ToJsonArray(mergedMods);
                    }
                    if (f.Rules is { Length: > 0 })
                    {
                        var curRules = existing["rules"] as JsonArray ?? [];
                        var mergedRules = curRules.Select(n => n?.GetValue<string?>() ?? "")
                            .Concat(f.Rules)
                            .Where(s => !string.IsNullOrWhiteSpace(s))
                            .Distinct(StringComparer.Ordinal);
                        existing["rules"] = ToJsonArray(mergedRules);
                    }
                }

                // Sync short feature pair [name, description]
                var pairIdx = FindPairIndex(summaryFeatures, f.Name);
                var newPair = new JsonArray(JsonValue.Create(f.Name.Trim()), JsonValue.Create(f.Description.Trim()));
                if (pairIdx >= 0) summaryFeatures[pairIdx] = newPair;
                else summaryFeatures.Add(newPair);
            }
        }

        // 2. Update moduleRecords & concise modules table
        var moduleRecords = EnsureArray(projectObj, "moduleRecords");
        var summaryModules = EnsureArray(projectObj, "modules");
        if (patch.Modules is { Length: > 0 })
        {
            foreach (var m in patch.Modules)
            {
                var mid = Slugify(m.Id, "module");
                var existing = moduleRecords.OfType<JsonObject>()
                    .FirstOrDefault(x => string.Equals(x["id"]?.GetValue<string?>(), mid, StringComparison.OrdinalIgnoreCase));

                var srcArr = new JsonArray();
                foreach (var sp in (m.SourcePaths ?? []).Where(s => !string.IsNullOrWhiteSpace(s)).Distinct(StringComparer.OrdinalIgnoreCase).Take(6))
                {
                    var cleanPath = sp.Trim().TrimStart('/');
                    srcArr.Add(new JsonObject
                    {
                        ["path"] = cleanPath,
                        ["url"] = includePublicSourceLinks ? baseBlobRefUrl + cleanPath : baseBlobRefUrl
                    });
                }

                if (existing is null)
                {
                    moduleRecords.Add(new JsonObject
                    {
                        ["id"] = mid,
                        ["name"] = m.Name.Trim(),
                        ["description"] = m.Description.Trim(),
                        ["evidence"] = m.Evidence ?? $"Merged PR #{pullRequestNumber}",
                        ["status"] = m.Status ?? "source-documented",
                        ["dependsOn"] = new JsonArray(),
                        ["relationType"] = "logical; updated from merged PR diff",
                        ["sources"] = srcArr
                    });
                }
                else
                {
                    existing["description"] = m.Description.Trim();
                    existing["evidence"] = m.Evidence ?? $"Updated via PR #{pullRequestNumber}";
                    existing["status"] = m.Status ?? existing["status"]?.GetValue<string?>() ?? "source-documented";
                    if (srcArr.Count > 0) existing["sources"] = srcArr;
                }

                var modPairIdx = FindPairIndex(summaryModules, m.Name);
                var modRow = new JsonArray(JsonValue.Create(m.Name.Trim()), JsonValue.Create(m.Description.Trim()), JsonValue.Create(m.Status ?? "Implemented"));
                if (modPairIdx >= 0) summaryModules[modPairIdx] = modRow;
                else summaryModules.Add(modRow);
            }

            // Second pass: link dependsOn only to valid existing module IDs
            var validModIds = moduleRecords.OfType<JsonObject>()
                .Select(x => x["id"]?.GetValue<string?>() ?? "")
                .Where(x => !string.IsNullOrWhiteSpace(x))
                .ToHashSet(StringComparer.OrdinalIgnoreCase);

            foreach (var m in patch.Modules)
            {
                var mid = Slugify(m.Id, "module");
                var target = moduleRecords.OfType<JsonObject>()
                    .FirstOrDefault(x => string.Equals(x["id"]?.GetValue<string?>(), mid, StringComparison.OrdinalIgnoreCase));
                if (target is null || m.DependsOn is null || m.DependsOn.Length == 0) continue;

                var existingDeps = (target["dependsOn"] as JsonArray ?? [])
                    .Select(x => x?.GetValue<string?>() ?? "");
                var merged = existingDeps
                    .Concat(m.DependsOn.Select(d => Slugify(d, "module")))
                    .Where(d => !string.IsNullOrWhiteSpace(d) && !string.Equals(d, mid, StringComparison.OrdinalIgnoreCase) && validModIds.Contains(d))
                    .Distinct(StringComparer.OrdinalIgnoreCase);
                target["dependsOn"] = ToJsonArray(merged);
            }
        }

        // Ensure every featureRecord.moduleIds references only valid modules
        var allModIds = moduleRecords.OfType<JsonObject>()
            .Select(x => x["id"]?.GetValue<string?>() ?? "")
            .Where(x => !string.IsNullOrWhiteSpace(x))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var fr in featureRecords.OfType<JsonObject>())
        {
            if (fr["moduleIds"] is JsonArray fmods)
            {
                var filtered = fmods.Select(x => x?.GetValue<string?>() ?? "")
                    .Where(id => allModIds.Contains(id))
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToArray();
                fr["moduleIds"] = ToJsonArray(filtered);
            }
        }

        // 3. Targeted details updates (journeys, interfaces, data, quality)
        if (projectObj["details"] is not JsonObject detailsObj)
        {
            detailsObj = new JsonObject();
            projectObj["details"] = detailsObj;
        }
        if (patch.Details is { Length: > 0 })
        {
            foreach (var d in patch.Details)
            {
                var secKey = RequiredDetailSections.Contains(d.Section, StringComparer.OrdinalIgnoreCase)
                    ? d.Section.ToLowerInvariant()
                    : "interfaces";
                var secArr = EnsureArray(detailsObj, secKey);
                var did = Slugify(d.Id, secKey);
                var refs = new JsonArray();
                foreach (var sp in (d.SourcePaths ?? []).Where(s => !string.IsNullOrWhiteSpace(s)).Distinct(StringComparer.OrdinalIgnoreCase).Take(4))
                {
                    var cleanPath = sp.Trim().TrimStart('/');
                    refs.Add(new JsonObject
                    {
                        ["label"] = cleanPath,
                        ["url"] = includePublicSourceLinks ? baseBlobRefUrl + cleanPath : baseBlobRefUrl
                    });
                }

                var ex = secArr.OfType<JsonObject>().FirstOrDefault(x =>
                    string.Equals(x["id"]?.GetValue<string?>(), did, StringComparison.OrdinalIgnoreCase));
                if (ex is null)
                {
                    secArr.Add(new JsonObject
                    {
                        ["id"] = did,
                        ["title"] = d.Title.Trim(),
                        ["summary"] = d.Summary.Trim(),
                        ["items"] = ToJsonArray(d.Items.Where(x => !string.IsNullOrWhiteSpace(x)).Distinct(StringComparer.Ordinal)),
                        ["refs"] = refs
                    });
                }
                else
                {
                    ex["title"] = d.Title.Trim();
                    ex["summary"] = d.Summary.Trim();
                    var prevItems = (ex["items"] as JsonArray ?? []).Select(x => x?.GetValue<string?>() ?? "");
                    ex["items"] = ToJsonArray(prevItems.Concat(d.Items).Where(x => !string.IsNullOrWhiteSpace(x)).Distinct(StringComparer.Ordinal));
                    if (refs.Count > 0) ex["refs"] = refs;
                }
            }
        }

        // 4. Decisions
        var decisionsArr = EnsureArray(projectObj, "decisions");
        if (patch.Decisions is { Length: > 0 })
        {
            foreach (var dec in patch.Decisions)
            {
                var decIdx = FindPairIndex(decisionsArr, dec.Id);
                var row = new JsonArray(JsonValue.Create(dec.Id.Trim()), JsonValue.Create(dec.Title.Trim()),
                    JsonValue.Create(dec.Description.Trim()), JsonValue.Create(dec.Status));
                if (decIdx >= 0) decisionsArr[decIdx] = row;
                else decisionsArr.Add(row);
            }
        }

        // 5. Architecture diagram update (only when required)
        if (patch.DiagramUpdate is not null &&
            ((patch.DiagramUpdate.NodesToAdd?.Length ?? 0) > 0 || (patch.DiagramUpdate.EdgesToAdd?.Length ?? 0) > 0))
        {
            var projDiagIds = EnsureArray(projectObj, "diagramIds");
            var targetDiagId = !string.IsNullOrWhiteSpace(patch.DiagramUpdate.DiagramId)
                ? patch.DiagramUpdate.DiagramId!
                : (projDiagIds.FirstOrDefault()?.GetValue<string?>() ?? $"{normalizedSlug}-architecture");
            var diagObj = diagramsArr.OfType<JsonObject>()
                .FirstOrDefault(d => string.Equals(d["id"]?.GetValue<string?>(), targetDiagId, StringComparison.Ordinal));
            if (diagObj is not null)
            {
                ApplyDiagramPatch(diagObj, patch.DiagramUpdate);
            }
        }

        // 6. Store lightweight Upcoming Features + Last Knowledge Sync metadata on project projection
        projectObj["upcomingFeatures"] = ToJsonArray(upcomingFeatures);
        projectObj["lastKnowledgeSync"] = new JsonObject
        {
            ["syncedAt"] = DateTimeOffset.UtcNow.ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ssZ"),
            ["ticket"] = jiraTicketId,
            ["pullRequestNumber"] = pullRequestNumber,
            ["sourceCommit"] = sourceMergeSha.ToLowerInvariant(),
            ["revision"] = nextRevision
        };

        // 7. Prepend history entry at index 0 (validate.cjs asserts history[0].revision === m.revision)
        var historyArr = EnsureArray(model, "history");
        var histTitle = !string.IsNullOrWhiteSpace(patch.HistoryTitle)
            ? patch.HistoryTitle!.Trim()
            : $"{projectDisplayName}: {patch.SummaryNote}";
        if (histTitle.Length > 120) histTitle = histTitle[..117] + "...";
        var histDesc = !string.IsNullOrWhiteSpace(patch.HistoryDescription)
            ? patch.HistoryDescription!.Trim()
            : $"{patch.SummaryNote} (PR #{pullRequestNumber}; sections: {string.Join(", ", patch.ChangedSections)}).";

        historyArr.Insert(0, new JsonObject
        {
            ["revision"] = nextRevision,
            ["title"] = histTitle,
            ["description"] = histDesc,
            ["source"] = sourceMergeSha.ToLowerInvariant()
        });

        // 8. Ensure PROJECTS.json has matching project row & generate all context packs identically to build-context.cjs
        var regProjects = EnsureArray(registry, "projects");
        var regRow = regProjects.OfType<JsonObject>()
            .FirstOrDefault(x => string.Equals(x["id"]?.GetValue<string?>(), normalizedSlug, StringComparison.Ordinal));
        if (regRow is null)
        {
            regRow = new JsonObject
            {
                ["id"] = normalizedSlug,
                ["routeId"] = projectObj["id"]?.GetValue<string?>() ?? normalizedSlug,
                ["source"] = sourceRepoOwnerRepo,
                ["branch"] = sourceBranch,
                ["sourceCommit"] = sourceMergeSha.ToLowerInvariant(),
                ["knowledgeRevision"] = nextRevision,
                ["projection"] = "docs/knowledge.json",
                ["executionEnabled"] = false,
                ["contextIndex"] = $"knowledge/projects/{normalizedSlug}/INDEX.json"
            };
            regProjects.Add(regRow);
        }

        var contextPacks = GenerateContextPacksAndUpdateRegistry(model, registry);

        var knowledgeOut = SerializeLf(model);
        var projectsOut = SerializeLf(registry);
        return (knowledgeOut, projectsOut, contextPacks);
    }

    public static Dictionary<string, string> GenerateContextPacksAndUpdateRegistry(JsonObject model, JsonObject registry)
    {
        var packs = new Dictionary<string, string>(StringComparer.Ordinal);
        var rev = model["revision"]?.GetValue<int?>() ?? 1;
        var diagramsById = (model["diagrams"] as JsonArray ?? [])
            .OfType<JsonObject>()
            .ToDictionary(d => d["id"]?.GetValue<string?>() ?? "", d => d, StringComparer.Ordinal);

        var regProjects = EnsureArray(registry, "projects");
        foreach (var p in (model["projects"] as JsonArray ?? []).OfType<JsonObject>())
        {
            var pid = p["projectId"]?.GetValue<string?>() ?? "";
            var routeId = p["id"]?.GetValue<string?>() ?? pid;
            var source = p["source"]?.AsObject() ?? new JsonObject();
            var sourceCommit = source["commit"]?.GetValue<string?>() ?? "";
            var prefix = $"knowledge/projects/{pid}/";
            var details = p["details"]?.AsObject() ?? new JsonObject();
            var productionPack = BuildProductionPack(p, rev);
            var productionSummary = BuildProductionSummary(p, productionPack);

            var topicPayloads = new Dictionary<string, JsonObject>(StringComparer.Ordinal)
            {
                ["product"] = new JsonObject
                {
                    ["schemaVersion"] = 1,
                    ["projectId"] = pid,
                    ["revision"] = rev,
                    ["visibility"] = "public",
                    ["sourceCommit"] = sourceCommit,
                    ["features"] = (p["featureRecords"] ?? new JsonArray()).DeepClone(),
                    ["journeys"] = (details["journeys"] ?? new JsonArray()).DeepClone()
                },
                ["technical"] = new JsonObject
                {
                    ["schemaVersion"] = 1,
                    ["projectId"] = pid,
                    ["revision"] = rev,
                    ["visibility"] = "public",
                    ["sourceCommit"] = sourceCommit,
                    ["modules"] = (p["moduleRecords"] ?? new JsonArray()).DeepClone(),
                    ["interfaces"] = (details["interfaces"] ?? new JsonArray()).DeepClone(),
                    ["data"] = (details["data"] ?? new JsonArray()).DeepClone()
                },
                ["operations"] = new JsonObject
                {
                    ["schemaVersion"] = 1,
                    ["projectId"] = pid,
                    ["revision"] = rev,
                    ["visibility"] = "public",
                    ["sourceCommit"] = sourceCommit,
                    ["quality"] = (details["quality"] ?? new JsonArray()).DeepClone(),
                    ["roadmap"] = (p["roadmap"] ?? new JsonArray()).DeepClone(),
                    ["decisions"] = (p["decisions"] ?? new JsonArray()).DeepClone(),
                    ["production"] = productionSummary.DeepClone()
                },
                ["production"] = productionPack,
                ["visuals"] = new JsonObject
                {
                    ["schemaVersion"] = 1,
                    ["projectId"] = pid,
                    ["revision"] = rev,
                    ["visibility"] = "public",
                    ["sourceCommit"] = sourceCommit,
                    ["diagrams"] = BuildDiagramRefsArray(p["diagramIds"] as JsonArray, diagramsById)
                },
                ["questions"] = new JsonObject
                {
                    ["schemaVersion"] = 1,
                    ["projectId"] = pid,
                    ["revision"] = rev,
                    ["visibility"] = "public",
                    ["sourceCommit"] = sourceCommit,
                    ["questions"] = (p["questions"] ?? new JsonArray()).DeepClone()
                }
            };

            var topicIndex = new JsonArray();
            foreach (var (topicId, payload) in topicPayloads)
            {
                topicIndex.Add(new JsonObject
                {
                    ["id"] = topicId,
                    ["path"] = $"{prefix}{topicId}.json"
                });
                packs[$"{prefix}{topicId}.json"] = SerializeLf(payload);
            }

            var indexObj = new JsonObject
            {
                ["schemaVersion"] = 1,
                ["projectId"] = pid,
                ["routeId"] = routeId,
                ["revision"] = rev,
                ["visibility"] = "public",
                ["executionEnabled"] = false,
                ["source"] = source.DeepClone(),
                ["productionSummary"] = productionSummary.DeepClone(),
                ["topics"] = topicIndex
            };
            packs[$"{prefix}INDEX.json"] = SerializeLf(indexObj);

            var regRow = regProjects.OfType<JsonObject>().FirstOrDefault(x =>
                string.Equals(x["id"]?.GetValue<string?>(), pid, StringComparison.Ordinal))
                ?? throw new InvalidOperationException($"Missing project '{pid}' in PROJECTS.json.");
            regRow["knowledgeRevision"] = rev;
            regRow["sourceCommit"] = sourceCommit;
            regRow["contextIndex"] = $"{prefix}INDEX.json";
            if (p["production"] is not null)
                regRow["productionSummary"] = productionSummary.DeepClone();
            else
                regRow.Remove("productionSummary");
        }

        return packs;
    }

    public static (bool Found, string KnowledgeJson, string ProjectsJson, Dictionary<string, string> ContextPacks, int NextRevision) ApplyProductionProjection(
        string currentKnowledgeJson,
        string currentProjectsJson,
        string projectId,
        JsonObject productionPayload,
        string historyTitle,
        string historyDescription,
        string? sourceCommitSha = null)
    {
        var model = JsonNode.Parse(currentKnowledgeJson)?.AsObject()
            ?? throw new InvalidOperationException("docs/knowledge.json is not a valid JSON object.");
        var registry = JsonNode.Parse(currentProjectsJson)?.AsObject()
            ?? throw new InvalidOperationException("PROJECTS.json is not a valid JSON object.");

        var normalizedSlug = projectId.Trim().ToLowerInvariant();
        var projectsArr = model["projects"] as JsonArray ?? [];
        var projectObj = projectsArr.OfType<JsonObject>().FirstOrDefault(p =>
            string.Equals(p["projectId"]?.GetValue<string?>(), normalizedSlug, StringComparison.OrdinalIgnoreCase));
        if (projectObj is null)
            return (false, currentKnowledgeJson, currentProjectsJson, new Dictionary<string, string>(StringComparer.Ordinal), model["revision"]?.GetValue<int?>() ?? 0);

        var nextRevision = (model["revision"]?.GetValue<int?>() ?? 0) + 1;
        model["revision"] = nextRevision;

        projectObj["production"] = productionPayload.DeepClone();

        var effectiveSourceSha = !string.IsNullOrWhiteSpace(sourceCommitSha) && Sha40Regex().IsMatch(sourceCommitSha.Trim().ToLowerInvariant())
            ? sourceCommitSha.Trim().ToLowerInvariant()
            : (projectObj["source"]?["commit"]?.GetValue<string?>() ?? new string('0', 40));

        var historyArr = EnsureArray(model, "history");
        var cleanTitle = historyTitle.Trim();
        if (cleanTitle.Length > 120) cleanTitle = cleanTitle[..117] + "...";
        historyArr.Insert(0, new JsonObject
        {
            ["revision"] = nextRevision,
            ["title"] = cleanTitle,
            ["description"] = historyDescription.Trim(),
            ["source"] = effectiveSourceSha
        });

        var packs = GenerateContextPacksAndUpdateRegistry(model, registry);
        return (true, SerializeLf(model), SerializeLf(registry), packs, nextRevision);
    }

    public static string? UpdateTemplateDraftRevisionIfPresent(string? templateJsonText, int nextRevision)
    {
        if (string.IsNullOrWhiteSpace(templateJsonText)) return null;
        if (JsonNode.Parse(templateJsonText) is not JsonObject obj) return null;
        obj["knowledgeRevision"] = nextRevision;
        return SerializeLf(obj);
    }

    public static JsonObject BuildProductionPack(JsonObject projectObj, int revision)
    {
        var pid = projectObj["projectId"]?.GetValue<string?>() ?? "";
        var prefix = $"knowledge/projects/{pid}/";
        var source = projectObj["source"] as JsonObject ?? new JsonObject();
        var sourceCommit = source["commit"]?.GetValue<string?>() ?? "";
        var prod = projectObj["production"] as JsonObject;
        if (prod is null)
        {
            return new JsonObject
            {
                ["schemaVersion"] = 1,
                ["projectId"] = pid,
                ["revision"] = revision,
                ["visibility"] = "public",
                ["sourceCommit"] = sourceCommit,
                ["latestMergedSource"] = source.DeepClone(),
                ["deployedVersion"] = null,
                ["sourceCommitMatchesDeployed"] = false,
                ["includesLatestMergedSource"] = false,
                ["lastDeploymentOutcome"] = new JsonObject
                {
                    ["status"] = "Not Deployed",
                    ["mode"] = null,
                    ["environment"] = null,
                    ["version"] = null,
                    ["deployedCommitSha"] = null,
                    ["timestamp"] = null,
                    ["architecture"] = null,
                    ["infrastructure"] = null,
                    ["applicationUrl"] = null,
                    ["recordPath"] = null
                },
                ["observedRuntimeHealth"] = new JsonObject
                {
                    ["status"] = "Not Deployed",
                    ["lastObservedAt"] = null,
                    ["isLiveCheck"] = false,
                    ["summary"] = "No deployment verification has been recorded in public knowledge.",
                    ["services"] = new JsonArray()
                },
                ["implementedTickets"] = new JsonObject { ["count"] = 0, ["tickets"] = new JsonArray() },
                ["deployedTickets"] = new JsonObject { ["count"] = 0, ["tickets"] = new JsonArray() },
                ["implementedPendingDeployTickets"] = new JsonArray(),
                ["environments"] = new JsonObject(),
                ["recentRecords"] = new JsonArray(),
                ["snapshotPath"] = null,
                ["productionPack"] = $"{prefix}production.json"
            };
        }

        var dv = prod["deployedVersion"] as JsonObject;
        var deployedSha = dv?["deployedCommitSha"]?.GetValue<string?>();
        var featObj = prod["features"] as JsonObject;
        var deployedList = ReadStringList(featObj?["deployedTickets"] as JsonArray);
        var pendingList = ReadStringList(featObj?["implementedPendingDeployTickets"] as JsonArray);
        var implList = featObj?["implementedTickets"] is JsonArray implArr
            ? ReadStringList(implArr)
            : [.. deployedList.Concat(pendingList).Distinct(StringComparer.OrdinalIgnoreCase)];
        var matches = !string.IsNullOrWhiteSpace(deployedSha) &&
                      !string.IsNullOrWhiteSpace(sourceCommit) &&
                      string.Equals(deployedSha, sourceCommit, StringComparison.OrdinalIgnoreCase);
        var includesLatest = dv?["includesLatestMergedSource"]?.GetValue<bool?>() ?? matches;
        var obs = prod["observedRuntimeHealth"] as JsonObject;
        var obsServices = obs?["services"] is JsonArray svcArr ? (JsonNode)svcArr.DeepClone() : new JsonArray();
        var outcome = prod["lastDeploymentOutcome"] as JsonObject;

        return new JsonObject
        {
            ["schemaVersion"] = 1,
            ["projectId"] = pid,
            ["revision"] = revision,
            ["visibility"] = "public",
            ["sourceCommit"] = sourceCommit,
            ["updatedAt"] = prod["updatedAt"]?.DeepClone(),
            ["latestMergedSource"] = source.DeepClone(),
            ["deployedVersion"] = dv?.DeepClone(),
            ["sourceCommitMatchesDeployed"] = matches,
            ["includesLatestMergedSource"] = includesLatest,
            ["lastDeploymentOutcome"] = outcome is not null
                ? outcome.DeepClone()
                : new JsonObject { ["status"] = "Not Deployed" },
            ["observedRuntimeHealth"] = new JsonObject
            {
                ["status"] = obs?["status"]?.GetValue<string?>() ?? "Unknown",
                ["lastObservedAt"] = obs?["lastObservedAt"]?.DeepClone(),
                ["isLiveCheck"] = false,
                ["summary"] = obs?["summary"]?.GetValue<string?>()
                    ?? "Historical verification snapshot; static public knowledge does not poll live runtime health continuously.",
                ["services"] = obsServices
            },
            ["implementedTickets"] = new JsonObject
            {
                ["count"] = implList.Count,
                ["tickets"] = ToJsonArray(implList)
            },
            ["deployedTickets"] = new JsonObject
            {
                ["count"] = deployedList.Count,
                ["tickets"] = ToJsonArray(deployedList)
            },
            ["implementedPendingDeployTickets"] = ToJsonArray(pendingList),
            ["environments"] = (prod["environments"] as JsonObject)?.DeepClone() ?? new JsonObject(),
            ["recentRecords"] = (prod["recentRecords"] as JsonArray)?.DeepClone() ?? new JsonArray(),
            ["snapshotPath"] = prod["snapshotPath"]?.DeepClone(),
            ["productionPack"] = $"{prefix}production.json"
        };
    }

    public static JsonObject BuildProductionSummary(JsonObject projectObj, JsonObject? productionPack = null)
    {
        var pid = projectObj["projectId"]?.GetValue<string?>() ?? "";
        var prefix = $"knowledge/projects/{pid}/";
        var pack = productionPack ?? BuildProductionPack(projectObj, 1);
        var dv = pack["deployedVersion"] as JsonObject;
        var outcome = pack["lastDeploymentOutcome"] as JsonObject;
        var obs = pack["observedRuntimeHealth"] as JsonObject;
        var source = projectObj["source"] as JsonObject;
        var deployedCount = pack["deployedTickets"]?["count"]?.GetValue<int?>() ?? 0;
        var pendingCount = (pack["implementedPendingDeployTickets"] as JsonArray)?.Count ?? 0;

        return new JsonObject
        {
            ["status"] = outcome?["status"]?.GetValue<string?>() ?? "Not Deployed",
            ["environment"] = dv?["environment"]?.DeepClone() ?? outcome?["environment"]?.DeepClone(),
            ["mode"] = dv?["mode"]?.DeepClone() ?? outcome?["mode"]?.DeepClone(),
            ["version"] = dv?["version"]?.DeepClone(),
            ["deployedCommitSha"] = dv?["deployedCommitSha"]?.DeepClone(),
            ["latestMergedCommit"] = source?["commit"]?.DeepClone(),
            ["sourceCommitMatchesDeployed"] = pack["sourceCommitMatchesDeployed"]?.GetValue<bool?>() ?? false,
            ["includesLatestMergedSource"] = pack["includesLatestMergedSource"]?.GetValue<bool?>() ?? false,
            ["lastDeploymentAt"] = outcome?["timestamp"]?.DeepClone(),
            ["lastObservedRuntimeHealth"] = obs?["status"]?.GetValue<string?>() ?? "Not Deployed",
            ["lastObservedAt"] = obs?["lastObservedAt"]?.DeepClone(),
            ["isLiveCheck"] = false,
            ["deployedFeaturesCount"] = deployedCount,
            ["implementedPendingDeployCount"] = pendingCount,
            ["applicationUrl"] = dv?["applicationUrl"]?.DeepClone(),
            ["snapshotPath"] = pack["snapshotPath"]?.DeepClone(),
            ["productionPack"] = $"{prefix}production.json"
        };
    }

    private static void RefreshProductionAgainstMergedSource(JsonObject existingProd, string mergedCommitSha, string jiraTicketId)
    {
        if (existingProd["deployedVersion"] is JsonObject dv)
        {
            var deployedSha = dv["deployedCommitSha"]?.GetValue<string?>();
            var matches = !string.IsNullOrWhiteSpace(deployedSha) &&
                          string.Equals(deployedSha, mergedCommitSha, StringComparison.OrdinalIgnoreCase);
            dv["includesLatestMergedSource"] = matches;
        }
        if (!string.IsNullOrWhiteSpace(jiraTicketId))
        {
            if (existingProd["features"] is not JsonObject feat)
            {
                feat = new JsonObject();
                existingProd["features"] = feat;
            }
            var deployed = ReadStringList(feat["deployedTickets"] as JsonArray);
            var impl = ReadStringList(feat["implementedTickets"] as JsonArray);
            var pending = ReadStringList(feat["implementedPendingDeployTickets"] as JsonArray);
            if (!impl.Contains(jiraTicketId, StringComparer.OrdinalIgnoreCase))
                impl.Add(jiraTicketId);
            if (!deployed.Contains(jiraTicketId, StringComparer.OrdinalIgnoreCase) &&
                !pending.Contains(jiraTicketId, StringComparer.OrdinalIgnoreCase))
                pending.Add(jiraTicketId);
            feat["implementedTickets"] = ToJsonArray(impl);
            feat["deployedTickets"] = ToJsonArray(deployed);
            feat["implementedPendingDeployTickets"] = ToJsonArray(pending);
        }
    }

    private static List<string> ReadStringList(JsonArray? arr)
    {
        var list = new List<string>();
        if (arr is null) return list;
        foreach (var item in arr)
        {
            var s = item?.GetValue<string?>();
            if (!string.IsNullOrWhiteSpace(s) && !list.Contains(s, StringComparer.OrdinalIgnoreCase))
                list.Add(s);
        }
        return list;
    }

    public static string SerializeKnowledgeSyncSnapshot(ProjectKnowledgeSyncSnapshot snapshot)
        => JsonSerializer.Serialize(snapshot, IndentedLf).Replace("\r\n", "\n") + "\n";

    private static JsonArray BuildDiagramRefsArray(JsonArray? diagramIds, Dictionary<string, JsonObject> diagramsById)
    {
        var arr = new JsonArray();
        if (diagramIds is null) return arr;
        foreach (var idNode in diagramIds)
        {
            var id = idNode?.GetValue<string?>() ?? "";
            if (diagramsById.TryGetValue(id, out var diag))
                arr.Add(diag.DeepClone());
        }
        return arr;
    }

    private static JsonObject BootstrapProjectEntry(
        string slug,
        string displayName,
        string sourceRepoOwnerRepo,
        string sourceBranch,
        string sourceCommitSha,
        ParsedApprovedRequirement? req,
        JsonArray diagramsArr)
    {
        var diagId = $"{slug}-architecture";
        if (!diagramsArr.OfType<JsonObject>().Any(d => string.Equals(d["id"]?.GetValue<string?>(), diagId, StringComparison.Ordinal)))
        {
            diagramsArr.Add(new JsonObject
            {
                ["id"] = diagId,
                ["title"] = $"{displayName} architecture",
                ["type"] = "System",
                ["summary"] = "High-level product and technical architecture updated from merged implementation PRs.",
                ["width"] = 960,
                ["height"] = 300,
                ["nodes"] = new JsonArray
                {
                    new JsonObject { ["id"] = "client", ["label"] = "Frontend UI", ["sub"] = "User flows & views", ["kind"] = "experience", ["x"] = 40, ["y"] = 110 },
                    new JsonObject { ["id"] = "api", ["label"] = "Application API", ["sub"] = "REST endpoints & validation", ["kind"] = "service", ["x"] = 360, ["y"] = 110 },
                    new JsonObject { ["id"] = "data", ["label"] = "Persistence Store", ["sub"] = "Domain entities & DB", ["kind"] = "knowledge", ["x"] = 680, ["y"] = 110 }
                },
                ["edges"] = new JsonArray
                {
                    new JsonObject { ["from"] = "client", ["to"] = "api", ["label"] = "HTTP/JSON" },
                    new JsonObject { ["from"] = "api", ["to"] = "data", ["label"] = "ORM / SQL" }
                }
            });
        }

        var blobRef = $"https://github.com/{sourceRepoOwnerRepo}/blob/{sourceCommitSha.ToLowerInvariant()}/README.md";
        var objText = req?.Objective ?? $"{displayName} implementation knowledge projection.";

        return new JsonObject
        {
            ["id"] = slug,
            ["name"] = displayName,
            ["icon"] = "layers",
            ["tag"] = "Application knowledge",
            ["state"] = "Active development · Knowledge synced from merged PRs",
            ["description"] = objText,
            ["stack"] = ToJsonArray(["GitHub", "Jira", "Factory Central"]),
            ["diagramIds"] = ToJsonArray([diagId]),
            ["features"] = new JsonArray(),
            ["modules"] = new JsonArray(),
            ["roadmap"] = new JsonArray
            {
                new JsonArray(JsonValue.Create("M1"), JsonValue.Create("Core feature implementation"), JsonValue.Create("In progress via merged PR feedback"))
            },
            ["decisions"] = new JsonArray
            {
                new JsonArray(JsonValue.Create("D-01"), JsonValue.Create("Incremental PR-grounded knowledge"), JsonValue.Create("Only merged code changes update canonical product and technical knowledge."), JsonValue.Create("Documented"))
            },
            ["projectId"] = slug,
            ["source"] = new JsonObject
            {
                ["repository"] = sourceRepoOwnerRepo,
                ["branch"] = sourceBranch,
                ["commit"] = sourceCommitSha.ToLowerInvariant(),
                ["version"] = "0.1.0",
                ["status"] = "Synchronized from merged pull requests."
            },
            ["details"] = new JsonObject
            {
                ["journeys"] = new JsonArray
                {
                    new JsonObject
                    {
                        ["id"] = "core-flows",
                        ["title"] = "Core user flows",
                        ["summary"] = objText,
                        ["items"] = ToJsonArray(["Capabilities are added incrementally as approved tickets merge."]),
                        ["refs"] = new JsonArray { new JsonObject { ["label"] = "README.md", ["url"] = blobRef } }
                    }
                },
                ["interfaces"] = new JsonArray
                {
                    new JsonObject
                    {
                        ["id"] = "api-contracts",
                        ["title"] = "API & integration contracts",
                        ["summary"] = "Public service and integration contracts captured from merged PRs.",
                        ["items"] = ToJsonArray(["Contracts update when API endpoints or payloads change in merged PRs."]),
                        ["refs"] = new JsonArray { new JsonObject { ["label"] = "README.md", ["url"] = blobRef } }
                    }
                },
                ["data"] = new JsonArray
                {
                    new JsonObject
                    {
                        ["id"] = "data-persistence",
                        ["title"] = "Database schema & state",
                        ["summary"] = "Persistent entities and state management.",
                        ["items"] = ToJsonArray(["Entity schema updates when migrations or models merge."]),
                        ["refs"] = new JsonArray { new JsonObject { ["label"] = "README.md", ["url"] = blobRef } }
                    }
                },
                ["quality"] = new JsonArray
                {
                    new JsonObject
                    {
                        ["id"] = "verification-coverage",
                        ["title"] = "Quality & test verification",
                        ["summary"] = "Automated tests and review verification across merged PRs.",
                        ["items"] = ToJsonArray(["Each feature PR undergoes automated checks and AI review before merge."]),
                        ["refs"] = new JsonArray { new JsonObject { ["label"] = "README.md", ["url"] = blobRef } }
                    }
                }
            },
            ["moduleRecords"] = new JsonArray(),
            ["featureRecords"] = new JsonArray(),
            ["questions"] = new JsonArray
            {
                new JsonObject
                {
                    ["q"] = $"What capabilities are currently implemented in {displayName}?",
                    ["answer"] = "Inspect product.json and Management Status Overview for verified merged features vs pending proposals.",
                    ["section"] = "product"
                }
            },
            ["contextPath"] = $"knowledge/projects/{slug}/INDEX.json"
        };
    }

    private static void ApplyDiagramPatch(JsonObject diagObj, KnowledgeDiagramPatch patch)
    {
        var nodes = EnsureArray(diagObj, "nodes");
        var edges = EnsureArray(diagObj, "edges");
        var width = diagObj["width"]?.GetValue<int?>() ?? 960;
        var height = diagObj["height"]?.GetValue<int?>() ?? 300;

        var existingIds = nodes.OfType<JsonObject>()
            .Select(n => n["id"]?.GetValue<string?>() ?? "")
            .Where(s => !string.IsNullOrWhiteSpace(s))
            .ToHashSet(StringComparer.Ordinal);

        if (patch.NodesToAdd is { Length: > 0 })
        {
            foreach (var n in patch.NodesToAdd)
            {
                var nid = Slugify(n.Id, "node");
                if (existingIds.Contains(nid)) continue;
                var kind = AllowedDiagramKinds.Contains(n.Kind) ? n.Kind : "service";
                var idx = nodes.Count;
                var col = idx % 3;
                var row = idx / 3;
                var x = 40 + col * 290;
                var y = 30 + row * 100;
                if (x + 220 > width) width = x + 260;
                if (y + 62 > height) height = y + 90;
                nodes.Add(new JsonObject
                {
                    ["id"] = nid,
                    ["label"] = n.Label.Length > 26 ? n.Label[..23] + "..." : n.Label,
                    ["sub"] = n.Sub.Length > 34 ? n.Sub[..31] + "..." : n.Sub,
                    ["kind"] = kind,
                    ["x"] = x,
                    ["y"] = y
                });
                existingIds.Add(nid);
            }
            diagObj["width"] = width;
            diagObj["height"] = height;
        }

        if (patch.EdgesToAdd is { Length: > 0 })
        {
            foreach (var e in patch.EdgesToAdd)
            {
                var from = Slugify(e.From, "node");
                var to = Slugify(e.To, "node");
                if (!existingIds.Contains(from) || !existingIds.Contains(to)) continue;
                var dup = edges.OfType<JsonObject>().Any(x =>
                    string.Equals(x["from"]?.GetValue<string?>(), from, StringComparison.Ordinal) &&
                    string.Equals(x["to"]?.GetValue<string?>(), to, StringComparison.Ordinal));
                if (!dup)
                {
                    var eo = new JsonObject { ["from"] = from, ["to"] = to };
                    if (!string.IsNullOrWhiteSpace(e.Label)) eo["label"] = e.Label.Trim();
                    edges.Add(eo);
                }
            }
        }
    }

    private static JsonArray EnsureArray(JsonObject obj, string key)
    {
        if (obj[key] is JsonArray existing) return existing;
        var arr = new JsonArray();
        obj[key] = arr;
        return arr;
    }

    private static JsonArray ToJsonArray(IEnumerable<string> items)
    {
        var arr = new JsonArray();
        foreach (var item in items)
            arr.Add(JsonValue.Create(item));
        return arr;
    }

    private static int FindPairIndex(JsonArray arr, string firstCol)
    {
        for (int i = 0; i < arr.Count; i++)
        {
            if (arr[i] is JsonArray pair && pair.Count > 0 &&
                string.Equals(pair[0]?.GetValue<string?>(), firstCol.Trim(), StringComparison.OrdinalIgnoreCase))
                return i;
        }
        return -1;
    }

    private static string Slugify(string? raw, string fallback)
    {
        if (string.IsNullOrWhiteSpace(raw)) return fallback;
        var clean = SlugCleanRegex().Replace(raw.Trim().ToLowerInvariant(), "-").Trim('-');
        return string.IsNullOrWhiteSpace(clean) ? fallback : clean;
    }

    private static string SerializeLf(JsonNode node)
        => node.ToJsonString(IndentedLf).Replace("\r\n", "\n") + "\n";

    [GeneratedRegex(@"[^a-z0-9-]+")]
    private static partial Regex SlugCleanRegex();

    [GeneratedRegex(@"^[a-f0-9]{40}$")]
    private static partial Regex Sha40Regex();

    [GeneratedRegex(@"\b(?:ghp|gho|ghu|ghs)_[A-Za-z0-9]{20,}\b|\bgithub_pat_[A-Za-z0-9_]{20,}\b")]
    private static partial Regex GitHubPatRegex();

    [GeneratedRegex(@"\bATATT[A-Za-z0-9\-_=]{20,}\b")]
    private static partial Regex AtlassianTokenRegex();

    [GeneratedRegex(@"\bsk-[A-Za-z0-9\-_]{20,}\b")]
    private static partial Regex OpenAiKeyRegex();

    [GeneratedRegex(@"\bAIza[0-9A-Za-z\-_]{30,}\b")]
    private static partial Regex GoogleApiKeyRegex();

    [GeneratedRegex(@"-----BEGIN [A-Z0-9 ]*PRIVATE KEY-----")]
    private static partial Regex PrivateKeyBlockRegex();

    [GeneratedRegex(@"\bBearer\s+(?:eyJ[A-Za-z0-9\-_]+\.[A-Za-z0-9\-_.]+|(?=[A-Za-z0-9\-._~+/=]*[0-9._~+/=])[A-Za-z0-9\-._~+/]{12,}=*|[A-Za-z0-9\-._~+/]{24,}=*)", RegexOptions.IgnoreCase)]
    private static partial Regex BearerHeaderRegex();

    [GeneratedRegex(@"(?:Password|ApiToken|ClientSecret|TokenCiphertext|SecretKey)\s*[:=]\s*[^\s""',;]{6,}", RegexOptions.IgnoreCase)]
    private static partial Regex SensitiveAssignRegex();

    [GeneratedRegex(@"[A-Za-z]:\\(?:Users|Workers|N8n-Workers)\\[^\s""']+", RegexOptions.IgnoreCase)]
    private static partial Regex WindowsLocalPathRegex();
}
