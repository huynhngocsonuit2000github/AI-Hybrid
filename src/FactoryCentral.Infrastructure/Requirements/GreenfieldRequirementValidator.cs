using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using FactoryCentral.Domain.Requirements;

namespace FactoryCentral.Infrastructure.Requirements;

public sealed record ParsedGreenfieldTask(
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

public sealed record ParsedGreenfieldRequirement(
    string SchemaVersion,
    string RequirementId,
    int Version,
    int? Supersedes,
    string ProjectId,
    string ProjectName,
    string KnowledgeCommit,
    int KnowledgeRevision,
    string Title,
    string Objective,
    string[] OutOfScope,
    string[] TechnicalRequirements,
    string[] TestingRequirements,
    ParsedGreenfieldTask[] Tasks,
    string PayloadHash,
    ParsedApprovalMetadata Approval,
    bool ExecutionEligible,
    int DependencyLinkCount,
    int WaveCount,
    string[][] Waves);

public sealed record GreenfieldValidationOutcome(
    bool IsValid,
    ParsedGreenfieldRequirement? Parsed,
    List<string> Errors);

public static partial class GreenfieldRequirementValidator
{
    private const int MaxApprovedBytes = 2 * 1024 * 1024;
    private static readonly Regex ReqIdRegex = MyReqIdRegex();
    private static readonly Regex ProjectIdRegex = MyProjectIdRegex();
    private static readonly Regex Sha40Regex = MySha40Regex();
    private static readonly Regex Sha64Regex = MySha64Regex();
    private static readonly Regex TaskIdRegex = MyTaskIdRegex();
    private static readonly Regex ModuleIdRegex = MyModuleIdRegex();
    private static readonly Regex UtcSecRegex = MyUtcSecRegex();
    private static readonly HashSet<string> AllowedTaskKinds = new(StringComparer.Ordinal) { "feature", "bugfix", "refactor", "foundation" };

    public static GreenfieldValidationOutcome ValidatePayloadBytes(byte[] rawBytes)
    {
        if (rawBytes is null || rawBytes.Length == 0)
            return new(false, null, ["Greenfield payload is empty."]);
        if (rawBytes.Length > MaxApprovedBytes)
            return new(false, null, [$"Greenfield payload exceeds 2 MiB limit ({rawBytes.Length} bytes)."]);

        string rawJson;
        try
        {
            rawJson = CanonicalJsonHasher.DecodeStrictUtf8WithoutBom(rawBytes);
        }
        catch (Exception ex) when (ex is ArgumentException or DecoderFallbackException)
        {
            return new(false, null, [ex.Message]);
        }

        return ValidatePayload(rawJson, requireCanonicalBytes: true);
    }

    public static GreenfieldValidationOutcome ValidatePayload(string rawJson, bool requireCanonicalBytes = false)
    {
        var errors = new List<string>();
        if (string.IsNullOrWhiteSpace(rawJson))
            return new(false, null, ["Greenfield payload is empty."]);

        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(rawJson, new JsonDocumentOptions { AllowTrailingCommas = false, CommentHandling = JsonCommentHandling.Disallow });
        }
        catch (JsonException ex)
        {
            return new(false, null, [$"Malformed JSON: {ex.Message}"]);
        }

        using (doc)
        {
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return new(false, null, ["Root JSON element must be an object."]);

            if (requireCanonicalBytes)
            {
                try
                {
                    var expectedCanonical = CanonicalJsonHasher.CanonicalizeFull(root) + "\n";
                    if (!string.Equals(rawJson, expectedCanonical, StringComparison.Ordinal))
                        errors.Add("Approved greenfield file must be deterministic canonical JSON plus a single trailing LF.");
                }
                catch (ArgumentException ex)
                {
                    errors.Add(ex.Message);
                }
            }

            var allowedTopKeys = new HashSet<string>(StringComparer.Ordinal)
            {
                "schemaVersion", "id", "version", "supersedes", "projectId", "projectName",
                "knowledgeCommit", "knowledgeRevision", "title", "objective", "scope", "outOfScope",
                "functionalRequirements", "technicalRequirements", "impactedModules", "newModules",
                "acceptanceCriteria", "testingRequirements", "tasks", "status", "payloadHash",
                "approval", "executionEligible"
            };
            foreach (var prop in root.EnumerateObject())
            {
                if (!allowedTopKeys.Contains(prop.Name))
                    errors.Add($"Unexpected/forbidden top-level property '{prop.Name}' in greenfield-1.0 contract.");
            }

            var schemaVersion = ReadString(root, "schemaVersion", true, errors);
            if (schemaVersion is not null && schemaVersion != "greenfield-1.0")
                errors.Add($"Unsupported schemaVersion '{schemaVersion}'. Expected 'greenfield-1.0'.");

            var reqId = ReadString(root, "id", true, errors);
            if (reqId is not null && !ReqIdRegex.IsMatch(reqId))
                errors.Add($"Invalid greenfield requirement id '{reqId}'.");

            var version = ReadInt(root, "version", 1, 9999, errors);
            int? supersedes = null;
            if (!root.TryGetProperty("supersedes", out var supEl))
                errors.Add("Missing required field 'supersedes'.");
            else if (supEl.ValueKind == JsonValueKind.Number && supEl.TryGetInt32(out var sv))
                supersedes = sv;
            else if (supEl.ValueKind != JsonValueKind.Null)
                errors.Add("Field 'supersedes' must be integer or null.");

            if (version.HasValue && ((version.Value == 1 && supersedes is not null) || (version.Value > 1 && supersedes != version.Value - 1)))
                errors.Add($"Invalid supersedes '{supersedes?.ToString() ?? "null"}' for version {version.Value}.");

            var projectId = ReadString(root, "projectId", true, errors);
            if (projectId is not null && !ProjectIdRegex.IsMatch(projectId))
                errors.Add($"Invalid projectId '{projectId}'.");

            var projectName = ReadString(root, "projectName", true, errors);
            var knowledgeCommit = ReadString(root, "knowledgeCommit", true, errors);
            if (knowledgeCommit is not null && !Sha40Regex.IsMatch(knowledgeCommit))
                errors.Add($"Invalid knowledgeCommit '{knowledgeCommit}'.");

            var knowledgeRev = ReadInt(root, "knowledgeRevision", 1, int.MaxValue, errors);
            var title = ReadString(root, "title", true, errors);
            var objective = ReadString(root, "objective", true, errors);

            ReadStringArray(root, "scope", 1, errors);
            var outOfScope = ReadStringArray(root, "outOfScope", 1, errors);
            ReadStringArray(root, "functionalRequirements", 1, errors);
            var techReqs = ReadStringArray(root, "technicalRequirements", 1, errors);
            ReadModuleArray(root, "impactedModules", 1, errors);
            ReadModuleArray(root, "newModules", 0, errors);
            ReadStringArray(root, "acceptanceCriteria", 1, errors);
            var testReqs = ReadStringArray(root, "testingRequirements", 1, errors);

            if (!root.TryGetProperty("executionEligible", out var execEl) || execEl.ValueKind != JsonValueKind.False)
                errors.Add("Field 'executionEligible' must be false for greenfield-1.0.");

            var status = ReadString(root, "status", true, errors);
            if (status is not null && status != "approved")
                errors.Add($"Greenfield requirement status must be 'approved', got '{status}'.");

            var payloadHash = ReadString(root, "payloadHash", true, errors);
            if (payloadHash is not null && !Sha64Regex.IsMatch(payloadHash))
                errors.Add("Field 'payloadHash' must be 64 lowercase hex characters.");

            var parsedTasks = ParseAndValidateTasks(root, errors);
            var (depCount, waves) = ComputeWavesAndCount(parsedTasks, errors);

            ParsedApprovalMetadata? approval = null;
            if (!root.TryGetProperty("approval", out var appEl) || appEl.ValueKind != JsonValueKind.Object)
            {
                errors.Add("Missing required 'approval' object.");
            }
            else
            {
                var method = ReadString(appEl, "method", true, errors);
                var approvedAt = ReadString(appEl, "approvedAt", true, errors);
                var statement = ReadString(appEl, "statement", true, errors);
                var appHash = ReadString(appEl, "approvedPayloadHash", true, errors);
                if (method != "chatgpt-explicit")
                    errors.Add($"Approval method must be 'chatgpt-explicit', got '{method}'.");
                if (approvedAt is not null && !UtcSecRegex.IsMatch(approvedAt))
                    errors.Add("Approval 'approvedAt' must match UTC YYYY-MM-DDTHH:mm:ssZ.");
                if (appHash is not null && payloadHash is not null && !string.Equals(appHash, payloadHash, StringComparison.Ordinal))
                    errors.Add("Approval 'approvedPayloadHash' does not match 'payloadHash'.");

                if (method is not null && approvedAt is not null && statement is not null && appHash is not null)
                    approval = new ParsedApprovalMetadata(method, approvedAt, statement, appHash);
            }

            string? computedHash = null;
            try
            {
                computedHash = CanonicalJsonHasher.ComputePayloadHash(rawJson);
            }
            catch (ArgumentException ex)
            {
                errors.Add($"Canonical hash failed: {ex.Message}");
            }

            if (computedHash is not null && payloadHash is not null)
            {
                if (!string.Equals(computedHash, payloadHash, StringComparison.Ordinal))
                    errors.Add($"Payload hash mismatch: expected '{computedHash}', found '{payloadHash}'.");

                if (reqId is not null && version.HasValue && approval is not null)
                {
                    var expectedStmt = $"APPROVE GREENFIELD {reqId} v{version.Value} sha256:{computedHash}";
                    if (!string.Equals(approval.Statement, expectedStmt, StringComparison.Ordinal))
                        errors.Add($"Approval statement mismatch: expected '{expectedStmt}'.");
                }
            }

            if (errors.Count > 0 || reqId is null || !version.HasValue || projectId is null || projectName is null ||
                knowledgeCommit is null || !knowledgeRev.HasValue || title is null || objective is null ||
                payloadHash is null || approval is null)
            {
                return new(false, null, errors);
            }

            return new(true, new ParsedGreenfieldRequirement(
                schemaVersion!, reqId, version.Value, supersedes, projectId, projectName,
                knowledgeCommit, knowledgeRev.Value, title, objective, outOfScope, techReqs, testReqs,
                parsedTasks.ToArray(), payloadHash, approval, ExecutionEligible: false,
                DependencyLinkCount: depCount, WaveCount: waves.Length, Waves: waves), errors);
        }
    }

    private static List<ParsedGreenfieldTask> ParseAndValidateTasks(JsonElement root, List<string> errors)
    {
        var list = new List<ParsedGreenfieldTask>();
        if (!root.TryGetProperty("tasks", out var tasksEl) || tasksEl.ValueKind != JsonValueKind.Array)
        {
            errors.Add("Missing required 'tasks' array.");
            return list;
        }
        var len = tasksEl.GetArrayLength();
        if (len is < 1 or > 50)
            errors.Add($"Tasks count must be 1..50 (got {len}).");

        var seenIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var tEl in tasksEl.EnumerateArray())
        {
            if (tEl.ValueKind != JsonValueKind.Object) { errors.Add("Task item must be an object."); continue; }
            var id = ReadString(tEl, "id", true, errors);
            if (id is not null)
            {
                if (!TaskIdRegex.IsMatch(id)) errors.Add($"Invalid task id '{id}'.");
                if (!seenIds.Add(id)) errors.Add($"Duplicate task id '{id}'.");
            }
            var kind = ReadString(tEl, "kind", true, errors);
            if (kind is not null && !AllowedTaskKinds.Contains(kind))
                errors.Add($"Invalid task kind '{kind}' on task '{id}'.");
            var title = ReadString(tEl, "title", true, errors);
            var desc = ReadString(tEl, "description", true, errors);
            var deliv = ReadString(tEl, "deliverable", true, errors);
            var scope = ReadStringArray(tEl, "scope", 1, errors);
            var tech = ReadStringArray(tEl, "technicalRequirements", 1, errors);
            var mods = ReadModuleArray(tEl, "moduleIds", 1, errors);
            var deps = ReadTaskIdArray(tEl, "dependsOn", errors);
            var ac = ReadStringArray(tEl, "acceptanceCriteria", 1, errors);
            var tests = ReadStringArray(tEl, "tests", 1, errors);

            if (id is not null && kind is not null && title is not null && desc is not null && deliv is not null)
            {
                list.Add(new ParsedGreenfieldTask(id, kind, title, desc, deliv, scope, tech, mods, deps, ac, tests));
            }
        }
        return list;
    }

    private static (int LinkCount, string[][] Waves) ComputeWavesAndCount(List<ParsedGreenfieldTask> tasks, List<string> errors)
    {
        var map = new Dictionary<string, ParsedGreenfieldTask>(StringComparer.Ordinal);
        foreach (var t in tasks) map[t.Id] = t;

        var linkCount = 0;
        var indegree = new Dictionary<string, int>(StringComparer.Ordinal);
        var dependents = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        foreach (var t in tasks)
        {
            indegree[t.Id] = 0;
            dependents[t.Id] = [];
        }

        foreach (var t in tasks)
        {
            foreach (var dep in t.DependsOn)
            {
                linkCount++;
                if (dep == t.Id)
                {
                    errors.Add($"Task '{t.Id}' cannot depend on itself.");
                    continue;
                }
                if (!map.ContainsKey(dep))
                {
                    errors.Add($"Task '{t.Id}' references unknown dependency '{dep}'.");
                    continue;
                }
                indegree[t.Id]++;
                dependents[dep].Add(t.Id);
            }
        }

        var waves = new List<string[]>();
        var current = tasks.Where(t => indegree[t.Id] == 0).Select(t => t.Id).ToList();
        var visited = 0;
        while (current.Count > 0)
        {
            waves.Add(current.ToArray());
            visited += current.Count;
            var next = new List<string>();
            foreach (var id in current)
            {
                foreach (var child in dependents[id])
                {
                    indegree[child]--;
                    if (indegree[child] == 0) next.Add(child);
                }
            }
            current = next;
        }

        if (visited != tasks.Count)
            errors.Add("Task dependency graph contains a cycle.");

        return (linkCount, waves.ToArray());
    }

    private static string? ReadString(JsonElement obj, string prop, bool required, List<string> errors)
    {
        if (!obj.TryGetProperty(prop, out var el)) { if (required) errors.Add($"Missing required field '{prop}'."); return null; }
        if (el.ValueKind != JsonValueKind.String) { errors.Add($"Field '{prop}' must be a string."); return null; }
        var s = el.GetString();
        if (required && string.IsNullOrWhiteSpace(s)) { errors.Add($"Field '{prop}' must be non-empty."); return null; }
        return s;
    }

    private static int? ReadInt(JsonElement obj, string prop, int min, int max, List<string> errors)
    {
        if (!obj.TryGetProperty(prop, out var el) || el.ValueKind != JsonValueKind.Number || !el.TryGetInt32(out var val))
        {
            errors.Add($"Field '{prop}' must be an integer.");
            return null;
        }
        if (val < min || val > max) errors.Add($"Field '{prop}' out of range [{min}..{max}].");
        return val;
    }

    private static string[] ReadStringArray(JsonElement obj, string prop, int minItems, List<string> errors)
    {
        if (!obj.TryGetProperty(prop, out var el) || el.ValueKind != JsonValueKind.Array)
        {
            errors.Add($"Missing required array '{prop}'.");
            return [];
        }
        var res = new List<string>();
        foreach (var item in el.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(item.GetString()))
                errors.Add($"Array '{prop}' entries must be non-empty strings.");
            else
                res.Add(item.GetString()!);
        }
        if (res.Count < minItems) errors.Add($"Array '{prop}' must contain at least {minItems} item(s).");
        return res.ToArray();
    }

    private static string[] ReadModuleArray(JsonElement obj, string prop, int minItems, List<string> errors)
    {
        var arr = ReadStringArray(obj, prop, minItems, errors);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var m in arr)
        {
            if (!ModuleIdRegex.IsMatch(m)) errors.Add($"Invalid moduleId '{m}' in '{prop}'.");
            if (!seen.Add(m)) errors.Add($"Duplicate moduleId '{m}' in '{prop}'.");
        }
        return arr;
    }

    private static string[] ReadTaskIdArray(JsonElement obj, string prop, List<string> errors)
    {
        var arr = ReadStringArray(obj, prop, 0, errors);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var d in arr)
        {
            if (!TaskIdRegex.IsMatch(d)) errors.Add($"Invalid task dependency '{d}' in '{prop}'.");
            if (!seen.Add(d)) errors.Add($"Duplicate dependency '{d}' in '{prop}'.");
        }
        return arr;
    }

    [GeneratedRegex("^REQ-[0-9a-f]{8}-[0-9a-f]{4}-4[0-9a-f]{3}-[89ab][0-9a-f]{3}-[0-9a-f]{12}$")]
    private static partial Regex MyReqIdRegex();
    [GeneratedRegex("^[a-z][a-z0-9]*(?:-[a-z0-9]+)*$")]
    private static partial Regex MyProjectIdRegex();
    [GeneratedRegex("^[a-f0-9]{40}$")]
    private static partial Regex MySha40Regex();
    [GeneratedRegex("^[a-f0-9]{64}$")]
    private static partial Regex MySha64Regex();
    [GeneratedRegex("^TASK-[0-9]{3,}$")]
    private static partial Regex MyTaskIdRegex();
    [GeneratedRegex("^[a-z][a-z0-9]*(?:-[a-z0-9]+)*$")]
    private static partial Regex MyModuleIdRegex();
    [GeneratedRegex(@"^\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}Z$")]
    private static partial Regex MyUtcSecRegex();
}
