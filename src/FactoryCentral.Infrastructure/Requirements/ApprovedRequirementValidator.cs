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
    string Title,
    string Description,
    string[] TechnicalInstructions,
    string[] ImpactedModules,
    string[] AcceptanceCriteria,
    string[] TestingRequirements,
    string[] DependsOn);

public sealed record ParsedApprovalMetadata(
    string ApprovedBy,
    string ApprovedAt,
    string Channel,
    string PublisherLogin,
    string ApprovalReference,
    string? Rationale);

public sealed record ParsedApprovedRequirement(
    string SchemaVersion,
    string RequirementId,
    int Version,
    string Status,
    string ProjectId,
    string Title,
    string Objective,
    string[] Scope,
    string[] OutOfScope,
    string SourceRepository,
    string SourceCommit,
    int KnowledgeRevision,
    string[] FunctionalRequirements,
    string[] TechnicalRequirements,
    string[] ImpactedModules,
    string[] AcceptanceCriteria,
    string[] TestingRequirements,
    int? SupersedesVersion,
    ParsedApprovedTask[] Tasks,
    string PayloadHash,
    ParsedApprovalMetadata Approval);

public sealed record ValidationOutcome(
    bool IsValid,
    ParsedApprovedRequirement? Parsed,
    IReadOnlyList<string> Errors,
    bool IsDuplicate = false,
    bool IsStaleOrSuperseded = false,
    bool IsUnauthorized = false);

public static partial class ApprovedRequirementValidator
{
    public static ValidationOutcome ValidatePayload(string rawJson)
    {
        var errors = new List<string>();
        if (string.IsNullOrWhiteSpace(rawJson))
        {
            errors.Add("Requirement JSON payload is empty.");
            return new ValidationOutcome(false, null, errors);
        }

        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(rawJson);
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

            var allowedTopKeys = new HashSet<string>(StringComparer.Ordinal)
            {
                "schemaVersion", "id", "version", "status", "projectId", "title", "objective",
                "scope", "outOfScope", "sourceRepository", "sourceCommit", "knowledgeRevision",
                "functionalRequirements", "technicalRequirements", "impactedModules",
                "acceptanceCriteria", "testingRequirements", "supersedesVersion",
                "tasks", "payloadHash", "approval"
            };
            foreach (var prop in root.EnumerateObject())
            {
                if (!allowedTopKeys.Contains(prop.Name))
                    errors.Add($"Unexpected top-level property '{prop.Name}'.");
            }

            var schemaVersion = ReadString(root, "schemaVersion", required: true, errors);
            if (schemaVersion is not null && schemaVersion != "2.0")
                errors.Add($"Unsupported schemaVersion '{schemaVersion}'. Expected '2.0'.");

            var reqId = ReadString(root, "id", required: true, errors);
            if (reqId is not null && !ReqIdRegex().IsMatch(reqId))
                errors.Add($"Invalid requirement id '{reqId}'. Expected REQ-<uuid-v4>.");

            var version = ReadInt(root, "version", min: 1, errors);

            var status = ReadString(root, "status", required: true, errors);
            if (status is not null && status != "approved")
                errors.Add($"Requirement status must be 'approved', found '{status}'. Draft requirements are never executable.");

            var projectId = ReadString(root, "projectId", required: true, errors);
            var title = ReadString(root, "title", required: true, errors);
            var objective = ReadString(root, "objective", required: true, errors);
            var scope = ReadStringArray(root, "scope", minItems: 1, errors);
            var outOfScope = ReadStringArray(root, "outOfScope", minItems: 0, errors);

            var sourceRepo = ReadString(root, "sourceRepository", required: true, errors);
            if (sourceRepo is not null && !RepoSlugRegex().IsMatch(sourceRepo))
                errors.Add($"Invalid sourceRepository '{sourceRepo}'. Expected 'owner/repo'.");

            var sourceCommit = ReadString(root, "sourceCommit", required: true, errors);
            if (sourceCommit is not null && !CommitShaRegex().IsMatch(sourceCommit))
                errors.Add($"Invalid sourceCommit '{sourceCommit}'. Expected 40-char lowercase SHA-1.");

            var knowledgeRevision = ReadInt(root, "knowledgeRevision", min: 1, errors);
            var funcReqs = ReadStringArray(root, "functionalRequirements", minItems: 1, errors);
            var techReqs = ReadStringArray(root, "technicalRequirements", minItems: 1, errors);
            var impactedModules = ReadStringArray(root, "impactedModules", minItems: 1, errors);
            var acceptanceCriteria = ReadStringArray(root, "acceptanceCriteria", minItems: 1, errors);
            var testingReqs = ReadStringArray(root, "testingRequirements", minItems: 1, errors);

            int? supersedesVersion = null;
            if (!root.TryGetProperty("supersedesVersion", out var supEl))
            {
                errors.Add("Missing required field 'supersedesVersion' (use null for version 1).");
            }
            else if (supEl.ValueKind == JsonValueKind.Null)
            {
                if (version is > 1)
                    errors.Add($"Version {version} must specify 'supersedesVersion' (< {version}).");
            }
            else if (supEl.ValueKind == JsonValueKind.Number && supEl.TryGetInt32(out var sv) && sv >= 1)
            {
                supersedesVersion = sv;
                if (version == 1)
                    errors.Add("Version 1 must set 'supersedesVersion' to null.");
                else if (version.HasValue && sv >= version.Value)
                    errors.Add($"'supersedesVersion' ({sv}) must be less than 'version' ({version}).");
            }
            else
            {
                errors.Add("'supersedesVersion' must be a positive integer or null.");
            }

            var payloadHash = ReadString(root, "payloadHash", required: true, errors);
            if (payloadHash is not null && !Sha256Regex().IsMatch(payloadHash))
                errors.Add("Invalid 'payloadHash'. Expected 64 lowercase hex characters.");

            var approval = ReadApproval(root, errors);
            var tasks = ReadTasks(root, impactedModules, errors);

            if (payloadHash is not null)
            {
                var computedHash = CanonicalJsonHasher.ComputePayloadHash(root);
                if (!string.Equals(computedHash, payloadHash, StringComparison.Ordinal))
                    errors.Add($"Payload integrity check failed: expected SHA-256 '{computedHash}', payloadHash was '{payloadHash}'.");
            }

            if (errors.Count > 0 || schemaVersion is null || reqId is null || !version.HasValue || status is null ||
                projectId is null || title is null || objective is null || sourceRepo is null || sourceCommit is null ||
                !knowledgeRevision.HasValue || payloadHash is null || approval is null)
            {
                return new ValidationOutcome(false, null, errors);
            }

            var parsed = new ParsedApprovedRequirement(
                schemaVersion,
                reqId,
                version.Value,
                status,
                projectId,
                title,
                objective,
                scope,
                outOfScope,
                sourceRepo,
                sourceCommit,
                knowledgeRevision.Value,
                funcReqs,
                techReqs,
                impactedModules,
                acceptanceCriteria,
                testingReqs,
                supersedesVersion,
                tasks,
                payloadHash,
                approval);

            return new ValidationOutcome(true, parsed, errors);
        }
    }

    public static (bool Trusted, string Detail) VerifyPublicationProvenance(
        RequirementSourceConfig source,
        string repoOwner,
        string repoName,
        string branch,
        GitHubCommitProvenance provenance,
        ParsedApprovalMetadata? approval)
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

        if (!provenance.Found || string.IsNullOrWhiteSpace(provenance.Sha))
        {
            return (false, $"Commit provenance unavailable: {provenance.Error ?? "no commit history returned from GitHub"}.");
        }

        string[] allowlistedPublishers;
        try
        {
            allowlistedPublishers = JsonSerializer.Deserialize<string[]>(source.AuthorizedPublishersJson) ?? [];
        }
        catch
        {
            allowlistedPublishers = [];
        }

        if (allowlistedPublishers.Length == 0)
        {
            return (false, "Fail-closed: AuthorizedPublishers allowlist is empty.");
        }

        var actor = provenance.AuthorLogin;
        if (string.IsNullOrWhiteSpace(actor))
        {
            return (false, "Fail-closed: GitHub commit does not carry an authenticated GitHub account login (unattributed git author/email strings are rejected).");
        }

        var isAuthorized = allowlistedPublishers.Any(a => string.Equals(a.Trim(), actor.Trim(), StringComparison.OrdinalIgnoreCase));
        if (!isAuthorized)
        {
            return (false, $"Publisher GitHub identity '{actor}' is not in the authorized publishers allowlist.");
        }

        if (approval is not null &&
            !string.Equals(approval.PublisherLogin.Trim(), actor.Trim(), StringComparison.OrdinalIgnoreCase))
        {
            return (false, $"Approval publisherLogin '{approval.PublisherLogin}' does not match verified GitHub commit author '{actor}'.");
        }

        if (source.RequireCommitSignature && !provenance.SignatureVerified)
        {
            return (false, $"Commit signature verification required by policy, but GitHub verification is false (reason: {provenance.SignatureReason ?? "unsigned"}).");
        }

        var sigText = provenance.SignatureVerified
            ? $"commit-signed ({provenance.SignatureReason})"
            : "authenticated GitHub commit actor verified (unsigned commit)";

        return (true, $"Authorized publisher '{actor}' at commit {provenance.Sha[..Math.Min(12, provenance.Sha.Length)]} ({sigText}).");
    }

    public static async Task<ValidationOutcome> ValidatePolicyAgainstDatabaseAsync(
        FactoryCentralDbContext db,
        ParsedApprovedRequirement parsed,
        string path,
        CancellationToken ct)
    {
        var errors = new List<string>();
        var expectedPrefix = $"{parsed.ProjectId}/{parsed.RequirementId}/v{parsed.Version:D4}.json";
        if (!path.EndsWith(expectedPrefix, StringComparison.Ordinal))
        {
            errors.Add($"Requirement path '{path}' must match canonical location '.../{expectedPrefix}'.");
        }

        var mapping = await db.RequirementJiraMappings.AsNoTracking()
            .FirstOrDefaultAsync(m => m.ProjectId == parsed.ProjectId && m.IsActive, ct);
        if (mapping is null)
        {
            errors.Add($"No active Jira mapping exists for projectId '{parsed.ProjectId}'.");
        }

        var existingSame = await db.IncomingRequirements.AsNoTracking()
            .FirstOrDefaultAsync(r => r.RequirementId == parsed.RequirementId && r.Version == parsed.Version, ct);
        if (existingSame is not null)
        {
            if (existingSame.PayloadHash != parsed.PayloadHash)
            {
                errors.Add($"Immutable violation: {parsed.RequirementId} v{parsed.Version} already exists with different payloadHash '{existingSame.PayloadHash}'. Bump version instead of modifying an approved version.");
                return new ValidationOutcome(false, parsed, errors, IsStaleOrSuperseded: true);
            }
            if (existingSame.ProcessingState == RequirementProcessingState.Completed)
            {
                return new ValidationOutcome(true, parsed, [], IsDuplicate: true);
            }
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

        if (parsed.Version > 1 && parsed.SupersedesVersion.HasValue)
        {
            var prior = await db.IncomingRequirements.AsNoTracking()
                .FirstOrDefaultAsync(r => r.RequirementId == parsed.RequirementId && r.Version == parsed.SupersedesVersion.Value, ct);
            if (prior is not null && prior.ProjectId != parsed.ProjectId)
            {
                errors.Add($"Cross-project supersession rejected: v{prior.Version} belonged to '{prior.ProjectId}', v{parsed.Version} claims '{parsed.ProjectId}'.");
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
            "approvedBy", "approvedAt", "channel", "publisherLogin", "approvalReference", "rationale"
        };
        foreach (var prop in appEl.EnumerateObject())
        {
            if (!allowed.Contains(prop.Name))
                errors.Add($"Unexpected approval field '{prop.Name}'.");
        }

        var approvedBy = ReadString(appEl, "approvedBy", true, errors);
        var approvedAt = ReadString(appEl, "approvedAt", true, errors);
        if (approvedAt is not null && !DateTimeOffset.TryParse(approvedAt, out _))
            errors.Add($"approval.approvedAt '{approvedAt}' is not a valid ISO-8601 timestamp.");
        var channel = ReadString(appEl, "channel", true, errors);
        var publisherLogin = ReadString(appEl, "publisherLogin", true, errors);
        var approvalRef = ReadString(appEl, "approvalReference", true, errors);
        var rationale = ReadString(appEl, "rationale", false, errors);

        if (approvedBy is null || approvedAt is null || channel is null || publisherLogin is null || approvalRef is null)
            return null;

        return new ParsedApprovalMetadata(approvedBy, approvedAt, channel, publisherLogin, approvalRef, rationale);
    }

    private static ParsedApprovedTask[] ReadTasks(JsonElement root, string[] declaredModules, List<string> errors)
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

        var moduleSet = new HashSet<string>(declaredModules, StringComparer.Ordinal);
        var seenTaskIds = new HashSet<string>(StringComparer.Ordinal);
        var list = new List<ParsedApprovedTask>(count);
        var allowedTaskKeys = new HashSet<string>(StringComparer.Ordinal)
        {
            "id", "title", "description", "technicalInstructions",
            "impactedModules", "acceptanceCriteria", "testingRequirements", "dependsOn"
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

            foreach (var prop in item.EnumerateObject())
            {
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

            var tTitle = ReadString(item, "title", true, errors, $"tasks[{index}].title");
            var desc = ReadString(item, "description", true, errors, $"tasks[{index}].description");
            var techInst = ReadStringArray(item, "technicalInstructions", 1, errors, $"tasks[{index}].technicalInstructions");
            var mods = ReadStringArray(item, "impactedModules", 1, errors, $"tasks[{index}].impactedModules");
            var ac = ReadStringArray(item, "acceptanceCriteria", 1, errors, $"tasks[{index}].acceptanceCriteria");
            var tests = ReadStringArray(item, "testingRequirements", 1, errors, $"tasks[{index}].testingRequirements");
            var deps = ReadStringArray(item, "dependsOn", 0, errors, $"tasks[{index}].dependsOn", unique: true);

            foreach (var m in mods)
            {
                if (!moduleSet.Contains(m))
                    errors.Add($"Task '{id ?? $"#{index}"}' references undeclared module '{m}'.");
            }

            if (id is not null && tTitle is not null && desc is not null)
            {
                list.Add(new ParsedApprovedTask(id, tTitle, desc, techInst, mods, ac, tests, deps));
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

    private static int? ReadInt(JsonElement obj, string propName, int min, List<string> errors)
    {
        if (!obj.TryGetProperty(propName, out var el) || el.ValueKind != JsonValueKind.Number || !el.TryGetInt32(out var val))
        {
            errors.Add($"Field '{propName}' must be an integer.");
            return null;
        }
        if (val < min)
        {
            errors.Add($"Field '{propName}' must be >= {min}.");
            return null;
        }
        return val;
    }

    private static string[] ReadStringArray(JsonElement obj, string propName, int minItems, List<string> errors, string? label = null, bool unique = false)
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
                errors.Add($"Field '{display}' entries must be non-empty strings.");
            else
                items.Add(item.GetString()!.Trim());
        }
        if (items.Count < minItems)
            errors.Add($"Field '{display}' must have at least {minItems} item(s).");
        if (unique && items.Distinct(StringComparer.Ordinal).Count() != items.Count)
            errors.Add($"Field '{display}' contains duplicate items.");
        return items.ToArray();
    }

    [GeneratedRegex(@"^REQ-[0-9a-f]{8}-[0-9a-f]{4}-4[0-9a-f]{3}-[89ab][0-9a-f]{3}-[0-9a-f]{12}$")]
    private static partial Regex ReqIdRegex();

    [GeneratedRegex(@"^TASK-[0-9]{3,}$")]
    private static partial Regex TaskIdRegex();

    [GeneratedRegex(@"^[A-Za-z0-9_.-]+/[A-Za-z0-9_.-]+$")]
    private static partial Regex RepoSlugRegex();

    [GeneratedRegex(@"^[a-f0-9]{40}$")]
    private static partial Regex CommitShaRegex();

    [GeneratedRegex(@"^[a-f0-9]{64}$")]
    private static partial Regex Sha256Regex();
}
