using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using FactoryCentral.Application.Contracts;
using FactoryCentral.Domain.ControlCenter;
using FactoryCentral.Domain.Execution;
using FactoryCentral.Infrastructure.ControlCenter;
using FactoryCentral.Infrastructure.Execution;
using FactoryCentral.Infrastructure.GitHub;
using Microsoft.Extensions.Logging;

namespace FactoryCentral.Infrastructure.Knowledge;

public sealed record KnowledgeAnalysisInput(
    string ProjectId,
    string ProjectName,
    string JiraTicketId,
    string? TaskId,
    string TicketTitle,
    string TicketDescription,
    string[] AcceptanceCriteria,
    string RepositoryOwnerRepo,
    int PullRequestNumber,
    string MergeCommitSha,
    string? ExecutionChangeSummaryJson,
    GitHubClientService.GitCompareResult MergedDiff,
    string CurrentProjectKnowledgeJson,
    bool AllowPublicSourceUrls);

public sealed record KnowledgeAnalysisResult(
    KnowledgePatchDto Patch,
    bool UsedAiWorker,
    string? WorkerName,
    string? AnalyzerNote);

public interface IKnowledgeAnalyzer
{
    Task<KnowledgeAnalysisResult> AnalyzeAsync(KnowledgeAnalysisInput input, CancellationToken ct);
}

public sealed partial class WorkerKnowledgeAnalyzer(
    ControlCenterStore store,
    AgentRunnerService agents,
    ILogger<WorkerKnowledgeAnalyzer> logger) : IKnowledgeAnalyzer
{
    private static readonly JsonSerializerOptions ReadOpts = new() { PropertyNameCaseInsensitive = true };

    public async Task<KnowledgeAnalysisResult> AnalyzeAsync(KnowledgeAnalysisInput input, CancellationToken ct)
    {
        // Try an existing online, non-busy worker first (no source clone required; scoped diff + existing project JSON only)
        var prompt = BuildTargetedPrompt(input);
        var workerCandidate = SelectIdleWorker();
        if (workerCandidate is { } candidate)
        {
            var (wRef, entry, aiSel) = candidate;
            var provider = aiSel?.Provider is "codex" or "agy" ? aiSel.Provider : "agy";

            try
            {
                var (ok, message, err) = await agents.RunPromptReadOnlyAsync(
                    provider, wRef, prompt, 90, ct, aiSel);

                if (ok && !string.IsNullOrWhiteSpace(message) && TryExtractPatch(message, out var parsed) && parsed is not null)
                {
                    logger.LogInformation(
                        "Worker {Worker} generated targeted knowledge patch for {Project} {Ticket} ({Sections}).",
                        entry.DisplayName, input.ProjectId, input.JiraTicketId, string.Join(", ", parsed.ChangedSections));
                    return new(parsed, true, entry.DisplayName, "Analyzed via AI worker.");
                }

                logger.LogWarning(
                    "Worker {Worker} knowledge analysis returned fallback for {Project} {Ticket}: {Error}",
                    entry.DisplayName, input.ProjectId, input.JiraTicketId, err);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning(ex, "Worker knowledge analysis exception for {Project} {Ticket}; falling back to deterministic diff extraction.",
                    input.ProjectId, input.JiraTicketId);
            }
        }

        var deterministic = SynthesizePatchFromDiff(input);
        return new(deterministic, false, null, "Synthesized conservatively from verified merged diff & ExecutionChangeSummary.");
    }

    public static KnowledgePatchDto SynthesizePatchFromDiff(KnowledgeAnalysisInput input)
    {
        var files = input.MergedDiff.Files
            .Select(f => f.Filename)
            .Where(f => !string.IsNullOrWhiteSpace(f))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();

        // Fallback to ExecutionChangeSummary filenames only if GitHub commit diff had zero file entries
        string? summaryText = null;
        if (!string.IsNullOrWhiteSpace(input.ExecutionChangeSummaryJson))
        {
            try
            {
                using var doc = JsonDocument.Parse(input.ExecutionChangeSummaryJson);
                if (doc.RootElement.TryGetProperty("summary", out var sEl) && sEl.ValueKind == JsonValueKind.String)
                    summaryText = sEl.GetString();
                if (files.Length == 0 && doc.RootElement.TryGetProperty("changedFiles", out var cf) && cf.ValueKind == JsonValueKind.Array)
                {
                    files = cf.EnumerateArray()
                        .Select(e => e.GetString() ?? "")
                        .Where(s => !string.IsNullOrWhiteSpace(s))
                        .Distinct(StringComparer.OrdinalIgnoreCase)
                        .ToArray();
                }
            }
            catch (JsonException) { }
        }

        var shortTitle = CleanTicketTitle(input.TicketTitle);
        var featureId = !string.IsNullOrWhiteSpace(input.TaskId)
            ? input.TaskId!.ToLowerInvariant()
            : $"pr-{input.PullRequestNumber}-{Slug(shortTitle)}";

        var moduleBuckets = GroupFilesIntoModules(files);
        var changedSections = new HashSet<string>(StringComparer.Ordinal)
        {
            "Product Features",
            "Technical Features",
            "Components and Modules",
            "Version History",
            "Context Packs"
        };

        var details = new List<KnowledgeDetailPatch>();
        var apiFiles = files.Where(f => IsApiOrRouteFile(f)).Take(6).ToArray();
        if (apiFiles.Length > 0)
        {
            changedSections.Add("API Documentation");
            details.Add(new KnowledgeDetailPatch(
                "interfaces",
                $"api-{featureId}",
                $"{shortTitle} endpoints & contracts",
                summaryText ?? $"API/contract changes introduced via PR #{input.PullRequestNumber}.",
                [$"{shortTitle}: modified {string.Join(", ", apiFiles)} (PR #{input.PullRequestNumber})."],
                input.AllowPublicSourceUrls ? apiFiles : null));
        }

        var dataFiles = files.Where(f => IsDataOrSchemaFile(f)).Take(6).ToArray();
        if (dataFiles.Length > 0)
        {
            changedSections.Add("Database Schema Knowledge");
            details.Add(new KnowledgeDetailPatch(
                "data",
                $"data-{featureId}",
                $"{shortTitle} persistence & schema",
                $"Database models or state persistence updated via PR #{input.PullRequestNumber}.",
                [$"{shortTitle}: updated {string.Join(", ", dataFiles)} (PR #{input.PullRequestNumber})."],
                input.AllowPublicSourceUrls ? dataFiles : null));
        }

        var testFiles = files.Where(f => IsTestFile(f)).Take(6).ToArray();
        if (testFiles.Length > 0)
        {
            changedSections.Add("Business Rules");
            details.Add(new KnowledgeDetailPatch(
                "quality",
                $"quality-{featureId}",
                $"{shortTitle} automated tests",
                $"Tests merged in PR #{input.PullRequestNumber}.",
                [$"Verified tests added/updated in {string.Join(", ", testFiles)}."],
                input.AllowPublicSourceUrls ? testFiles : null));
        }

        var uiFiles = files.Where(f => IsUiFile(f)).Take(6).ToArray();
        if (uiFiles.Length > 0)
        {
            details.Add(new KnowledgeDetailPatch(
                "journeys",
                $"ux-{featureId}",
                $"{shortTitle} UI flow",
                summaryText ?? $"User interface flow implemented in PR #{input.PullRequestNumber}.",
                [$"UI components updated: {string.Join(", ", uiFiles)} (PR #{input.PullRequestNumber})."],
                input.AllowPublicSourceUrls ? uiFiles : null));
        }

        var rules = input.AcceptanceCriteria.Length > 0
            ? input.AcceptanceCriteria.Take(4).ToArray()
            : [$"Behavior verified against merged PR #{input.PullRequestNumber}."];

        var modPatches = moduleBuckets
            .Select(b => new KnowledgeModulePatch(
                b.Id,
                b.Name,
                $"Handles {b.Name.ToLowerInvariant()} ({string.Join(", ", b.Files.Take(4))}).",
                $"Verified from merged PR #{input.PullRequestNumber} ({input.MergeCommitSha[..Math.Min(8, input.MergeCommitSha.Length)]})",
                "source-documented",
                [],
                input.AllowPublicSourceUrls ? b.Files.Take(5).ToArray() : null))
            .ToArray();

        var featureDesc = !string.IsNullOrWhiteSpace(summaryText)
            ? $"{summaryText} (Files: {string.Join(", ", files.Take(5))})"
            : $"Implemented {shortTitle} across {files.Length} merged file(s) ({string.Join(", ", files.Take(5))}) in PR #{input.PullRequestNumber}.";

        var featPatch = new KnowledgeFeaturePatch(
            featureId,
            shortTitle,
            featureDesc,
            "source-documented",
            modPatches.Select(m => m.Id).ToArray(),
            rules,
            $"Merged PR #{input.PullRequestNumber} @ {input.MergeCommitSha[..Math.Min(12, input.MergeCommitSha.Length)]}");

        var historyNote = $"{shortTitle} merged via PR #{input.PullRequestNumber}";

        return new KnowledgePatchDto(
            SummaryNote: historyNote,
            ChangedSections: [.. changedSections],
            ProductFeatures: [featPatch],
            Modules: modPatches,
            Details: [.. details],
            HistoryTitle: $"{input.ProjectName}: {shortTitle}",
            HistoryDescription: $"{historyNote} ({files.Length} changed file(s) grounded from GitHub diff).");
    }

    public static bool TryExtractPatch(string rawText, out KnowledgePatchDto? patch)
    {
        patch = null;
        if (string.IsNullOrWhiteSpace(rawText)) return false;

        string jsonText;
        var tagged = TaggedPatchRegex().Match(rawText);
        if (tagged.Success)
            jsonText = tagged.Groups[1].Value.Trim();
        else
        {
            var fenced = FencedJsonRegex().Match(rawText);
            jsonText = fenced.Success ? fenced.Groups[1].Value.Trim() : rawText.Trim();
        }

        try
        {
            var dto = JsonSerializer.Deserialize<KnowledgePatchDto>(jsonText, ReadOpts);
            if (dto is null || string.IsNullOrWhiteSpace(dto.SummaryNote)) return false;
            patch = dto with { ChangedSections = dto.ChangedSections ?? ["Version History", "Context Packs"] };
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private (StoredWorkerRef Ref, WorkerPoolEntry Entry, WorkerAiSelection? Selection)? SelectIdleWorker()
    {
        var entries = store.ListWorkerPoolEntries();
        var busyWorkerIds = store.ListExecutions(limit: 50, offset: 0).Items
            .Where(e => e.Status is "Preparing" or "Coding" or "Verifying" or "Delivering")
            .Where(e => e.WorkerId.HasValue)
            .Select(e => e.WorkerId!.Value)
            .ToHashSet();

        foreach (var entry in entries)
        {
            if (!entry.SchedulingEnabled || entry.IsPaused || entry.IsDraining) continue;
            if (!string.Equals(entry.SshStatus, "connected", StringComparison.OrdinalIgnoreCase)) continue;
            if (busyWorkerIds.Contains(entry.WorkerId)) continue;
            var wRef = store.GetWorker(entry.WorkerId);
            if (wRef is null) continue;
            if (wRef.Public.Status is "stopped" or "offline" or "unreachable") continue;
            WorkerAiSelection? sel = null;
            if (!string.IsNullOrWhiteSpace(entry.AiSelectionJson))
            {
                try { sel = JsonSerializer.Deserialize<WorkerAiSelection>(entry.AiSelectionJson, ReadOpts); }
                catch (JsonException) { }
            }
            return (wRef, entry, sel);
        }
        return null;
    }

    private static string BuildTargetedPrompt(KnowledgeAnalysisInput input)
    {
        var sb = new StringBuilder();
        sb.AppendLine("You are the Factory Central Knowledge Feedback Analyzer.");
        sb.AppendLine("Analyze ONLY the merged pull request below and output a targeted, conservative public-safe knowledge patch.");
        sb.AppendLine("STRICT RULES:");
        sb.AppendLine("1. Update ONLY affected sections; do NOT regenerate unrelated features/modules.");
        sb.AppendLine("2. Ground EVERY claim directly in the merged diff or approved acceptance criteria; never invent unmerged behavior.");
        sb.AppendLine("3. NEVER include secrets, tokens, passwords, environment variable values, emails, local paths, or sensitive internal data.");
        sb.AppendLine("4. If AllowPublicSourceUrls is false, omit sourcePaths.");
        sb.AppendLine();
        sb.AppendLine($"Project: {input.ProjectName} ({input.ProjectId})");
        sb.AppendLine($"Ticket: {input.JiraTicketId} / Task: {input.TaskId ?? "n/a"}");
        sb.AppendLine($"PR #{input.PullRequestNumber} Merge Commit: {input.MergeCommitSha}");
        sb.AppendLine($"AllowPublicSourceUrls: {input.AllowPublicSourceUrls}");
        sb.AppendLine($"Title: {input.TicketTitle}");
        if (!string.IsNullOrWhiteSpace(input.TicketDescription))
            sb.AppendLine($"Description: {input.TicketDescription}");
        if (input.AcceptanceCriteria.Length > 0)
            sb.AppendLine("Acceptance Criteria:\n- " + string.Join("\n- ", input.AcceptanceCriteria.Take(8)));
        if (!string.IsNullOrWhiteSpace(input.ExecutionChangeSummaryJson))
            sb.AppendLine("ExecutionChangeSummary JSON:\n" + Truncate(input.ExecutionChangeSummaryJson, 2500));

        sb.AppendLine("\nActual Merged Git Diff Files:");
        foreach (var f in input.MergedDiff.Files.Take(25))
        {
            sb.AppendLine($"- [{f.Status}] {f.Filename} (+{f.Additions}/-{f.Deletions})");
            if (!string.IsNullOrWhiteSpace(f.Patch))
                sb.AppendLine("```diff\n" + Truncate(f.Patch, 900) + "\n```");
        }

        sb.AppendLine("\nCurrent Existing Project Knowledge JSON (preserve existing IDs when updating, do not duplicate):");
        sb.AppendLine(Truncate(input.CurrentProjectKnowledgeJson, 4500));

        sb.AppendLine("""

Return ONLY one JSON object wrapped inside <KNOWLEDGE_PATCH_JSON> ... </KNOWLEDGE_PATCH_JSON> matching this schema:
{
  "summaryNote": "concise 1-line summary of merged change",
  "changedSections": ["Product Features", "Technical Features", "API Documentation", "Database Schema Knowledge", "Components and Modules", "Architecture Diagrams", "Business Rules", "Technical Decisions", "Version History", "Context Packs"],
  "productFeatures": [{ "id": "kebab-id", "name": "Feature Name", "description": "Updated grounded description", "status": "source-documented", "moduleIds": ["module-id"], "rules": ["business rule"], "verification": "Verified via merged PR" }],
  "modules": [{ "id": "module-id", "name": "Module Name", "description": "What this module owns", "evidence": "Merged PR #N", "status": "source-documented", "dependsOn": [], "sourcePaths": ["relative/path.cs"] }],
  "details": [{ "section": "interfaces|data|journeys|quality", "id": "kebab-id", "title": "Title", "summary": "Summary", "items": ["concrete point"], "sourcePaths": ["relative/path.cs"] }],
  "decisions": [{ "id": "D-XX", "title": "Title", "description": "Rationale", "status": "Documented" }],
  "diagramUpdate": null,
  "historyTitle": "Short title",
  "historyDescription": "1-2 sentence grounded summary"
}
""");
        return sb.ToString();
    }

    private sealed record ModuleBucket(string Id, string Name, List<string> Files);

    private static List<ModuleBucket> GroupFilesIntoModules(string[] files)
    {
        var map = new Dictionary<string, ModuleBucket>(StringComparer.Ordinal);
        foreach (var file in files)
        {
            var norm = file.Replace('\\', '/');
            string id, name;
            if (IsTestFile(norm)) { id = "automated-tests"; name = "Automated Tests"; }
            else if (norm.Contains("Controllers", StringComparison.OrdinalIgnoreCase) ||
                     norm.Contains("Endpoints", StringComparison.OrdinalIgnoreCase) ||
                     norm.EndsWith(".api.ts", StringComparison.OrdinalIgnoreCase))
            { id = "backend-api"; name = "Backend API & Endpoints"; }
            else if (IsDataOrSchemaFile(norm)) { id = "data-persistence"; name = "Persistence & Data Model"; }
            else if (IsUiFile(norm)) { id = "frontend-ui"; name = "Frontend UI"; }
            else { id = "core-application"; name = "Application Core"; }

            if (!map.TryGetValue(id, out var bucket))
            {
                bucket = new ModuleBucket(id, name, []);
                map[id] = bucket;
            }
            bucket.Files.Add(norm);
        }
        if (map.Count == 0)
            map["core-application"] = new ModuleBucket("core-application", "Application Core", []);
        return [.. map.Values];
    }

    private static string CleanTicketTitle(string title)
        => TicketPrefixRegex().Replace(title ?? "Implemented change", "").Trim();

    private static string Slug(string s)
        => Regex.Replace(s.ToLowerInvariant(), @"[^a-z0-9]+", "-").Trim('-');

    private static bool IsApiOrRouteFile(string path)
        => path.Contains("Controller", StringComparison.OrdinalIgnoreCase) ||
           path.Contains("Endpoint", StringComparison.OrdinalIgnoreCase) ||
           path.Contains("Program.cs", StringComparison.OrdinalIgnoreCase) ||
           path.Contains("Service", StringComparison.OrdinalIgnoreCase) && !IsUiFile(path);

    private static bool IsDataOrSchemaFile(string path)
        => path.Contains("Migration", StringComparison.OrdinalIgnoreCase) ||
           path.Contains("DbContext", StringComparison.OrdinalIgnoreCase) ||
           path.Contains("Entity", StringComparison.OrdinalIgnoreCase) ||
           path.Contains("Model", StringComparison.OrdinalIgnoreCase) ||
           path.EndsWith(".sql", StringComparison.OrdinalIgnoreCase);

    private static bool IsTestFile(string path)
        => path.Contains("Test", StringComparison.OrdinalIgnoreCase) ||
           path.EndsWith(".spec.ts", StringComparison.OrdinalIgnoreCase) ||
           path.EndsWith(".test.ts", StringComparison.OrdinalIgnoreCase) ||
           path.EndsWith(".test.js", StringComparison.OrdinalIgnoreCase) ||
           path.EndsWith(".test.cjs", StringComparison.OrdinalIgnoreCase);

    private static bool IsUiFile(string path)
        => path.EndsWith(".html", StringComparison.OrdinalIgnoreCase) ||
           path.EndsWith(".css", StringComparison.OrdinalIgnoreCase) ||
           path.EndsWith(".scss", StringComparison.OrdinalIgnoreCase) ||
           path.EndsWith(".tsx", StringComparison.OrdinalIgnoreCase) ||
           path.EndsWith(".component.ts", StringComparison.OrdinalIgnoreCase) ||
           path.Contains("/app/", StringComparison.OrdinalIgnoreCase) ||
           path.Contains("/components/", StringComparison.OrdinalIgnoreCase);

    private static string Truncate(string s, int max) => s.Length <= max ? s : s[..max] + "\n... [truncated]";

    [GeneratedRegex(@"^\[TASK-\d+\]\s*", RegexOptions.IgnoreCase)]
    private static partial Regex TicketPrefixRegex();

    [GeneratedRegex(@"<KNOWLEDGE_PATCH_JSON>\s*([\s\S]*?)\s*</KNOWLEDGE_PATCH_JSON>", RegexOptions.IgnoreCase)]
    private static partial Regex TaggedPatchRegex();

    [GeneratedRegex(@"```(?:json)?\s*([\s\S]*?)\s*```", RegexOptions.IgnoreCase)]
    private static partial Regex FencedJsonRegex();
}
