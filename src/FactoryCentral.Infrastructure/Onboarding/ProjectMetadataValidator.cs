using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using FactoryCentral.Domain.Requirements;

namespace FactoryCentral.Infrastructure.Onboarding;

public sealed record PublicSourceLink(
    [property: JsonPropertyName("url")] string Url,
    [property: JsonPropertyName("branch")] string Branch);

public sealed record PublicJiraLink(
    [property: JsonPropertyName("url")] string Url);

public sealed record PublicProjectLinksMetadata(
    [property: JsonPropertyName("schemaVersion")] string SchemaVersion,
    [property: JsonPropertyName("projectId")] string ProjectId,
    [property: JsonPropertyName("revision")] int Revision,
    [property: JsonPropertyName("status")] string Status,
    [property: JsonPropertyName("updatedAt")] string UpdatedAt,
    [property: JsonPropertyName("source")] PublicSourceLink? Source,
    [property: JsonPropertyName("jira")] PublicJiraLink? Jira,
    [property: JsonPropertyName("executionEligible")] bool ExecutionEligible);

public static partial class ProjectMetadataValidator
{
    private static readonly Regex ProjectIdRegex = MyProjectIdRegex();
    private static readonly Regex GitHubUrlRegex = MyGitHubUrlRegex();
    private static readonly Regex JiraCloudUrlRegex = MyJiraCloudUrlRegex();
    private static readonly Regex UtcSecRegex = MyUtcSecRegex();
    private static readonly Regex BranchRegex = MyBranchRegex();
    private static readonly JsonSerializerOptions SerializeOpts = new() { WriteIndented = true };

    public static (bool Valid, PublicProjectLinksMetadata? Parsed, List<string> Errors) ValidateJson(string rawJson, string expectedProjectId)
    {
        var errors = new List<string>();
        if (string.IsNullOrWhiteSpace(rawJson))
            return (false, null, ["Metadata payload is empty."]);
        if (System.Text.Encoding.UTF8.GetByteCount(rawJson) > 16384)
            errors.Add("Metadata file exceeds 16384 byte limit.");

        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(rawJson, new JsonDocumentOptions { AllowTrailingCommas = false, CommentHandling = JsonCommentHandling.Disallow });
        }
        catch (JsonException ex)
        {
            return (false, null, [$"Malformed metadata JSON: {ex.Message}"]);
        }

        using (doc)
        {
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return (false, null, ["Metadata root must be a JSON object."]);

            var expectedKeys = new HashSet<string>(StringComparer.Ordinal)
            {
                "schemaVersion", "projectId", "revision", "status", "updatedAt", "source", "jira", "executionEligible"
            };
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var p in root.EnumerateObject())
            {
                seen.Add(p.Name);
                if (!expectedKeys.Contains(p.Name))
                    errors.Add($"Unexpected metadata property '{p.Name}'.");
            }
            if (seen.Count != expectedKeys.Count)
                errors.Add("Missing required metadata properties.");

            var sv = root.TryGetProperty("schemaVersion", out var svEl) && svEl.ValueKind == JsonValueKind.String ? svEl.GetString() : null;
            if (sv != "1.0") errors.Add($"Unsupported schemaVersion '{sv}'. Expected '1.0'.");

            var pid = root.TryGetProperty("projectId", out var pidEl) && pidEl.ValueKind == JsonValueKind.String ? pidEl.GetString() : null;
            if (pid != expectedProjectId || string.IsNullOrEmpty(pid) || !ProjectIdRegex.IsMatch(pid))
                errors.Add($"Invalid projectId '{pid}' (expected '{expectedProjectId}').");

            int rev = 0;
            if (!root.TryGetProperty("revision", out var revEl) || revEl.ValueKind != JsonValueKind.Number || !revEl.TryGetInt32(out rev) || rev < 1)
                errors.Add("Revision must be an integer >= 1.");

            var status = root.TryGetProperty("status", out var stEl) && stEl.ValueKind == JsonValueKind.String ? stEl.GetString() : null;
            if (status != "onboarded") errors.Add($"Status must be 'onboarded', got '{status}'.");

            var updatedAt = root.TryGetProperty("updatedAt", out var uaEl) && uaEl.ValueKind == JsonValueKind.String ? uaEl.GetString() : null;
            if (updatedAt is null || !UtcSecRegex.IsMatch(updatedAt) ||
                !DateTimeOffset.TryParseExact(updatedAt, "yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out _))
                errors.Add("Field 'updatedAt' must be UTC second-precision ISO-8601 (YYYY-MM-DDTHH:mm:ssZ).");

            if (!root.TryGetProperty("executionEligible", out var eeEl) || eeEl.ValueKind != JsonValueKind.False)
                errors.Add("Field 'executionEligible' must be false.");

            PublicSourceLink? source = null;
            if (!root.TryGetProperty("source", out var srcEl))
                errors.Add("Missing 'source' property.");
            else if (srcEl.ValueKind == JsonValueKind.Object)
            {
                var url = srcEl.TryGetProperty("url", out var uEl) && uEl.ValueKind == JsonValueKind.String ? uEl.GetString() : null;
                var br = srcEl.TryGetProperty("branch", out var bEl) && bEl.ValueKind == JsonValueKind.String ? bEl.GetString() : null;
                var propCount = srcEl.EnumerateObject().Count();
                if (propCount != 2 || url is null || br is null)
                    errors.Add("Source object must contain only 'url' and 'branch'.");
                else
                {
                    if (!GitHubUrlRegex.IsMatch(url) || url.Split('/').TakeLast(2).Any(seg => seg is "." or ".."))
                        errors.Add($"Invalid public GitHub URL '{url}'.");
                    if (!BranchRegex.IsMatch(br) || br.Contains("..") || br.Contains("//") || br.EndsWith('/'))
                        errors.Add($"Invalid branch '{br}'.");
                    source = new(url, br);
                }
            }
            else if (srcEl.ValueKind != JsonValueKind.Null)
                errors.Add("'source' must be an object or null.");

            PublicJiraLink? jira = null;
            if (!root.TryGetProperty("jira", out var jEl))
                errors.Add("Missing 'jira' property.");
            else if (jEl.ValueKind == JsonValueKind.Object)
            {
                var jUrl = jEl.TryGetProperty("url", out var juEl) && juEl.ValueKind == JsonValueKind.String ? juEl.GetString() : null;
                var propCount = jEl.EnumerateObject().Count();
                if (propCount != 1 || jUrl is null || !JiraCloudUrlRegex.IsMatch(jUrl))
                    errors.Add($"Invalid public Jira Cloud URL '{jUrl}'. Expected https://<tenant>.atlassian.net/browse/<KEY>.");
                else
                    jira = new(jUrl);
            }
            else if (jEl.ValueKind != JsonValueKind.Null)
                errors.Add("'jira' must be an object or null.");

            if (errors.Count > 0 || pid is null || updatedAt is null)
                return (false, null, errors);

            return (true, new PublicProjectLinksMetadata("1.0", pid, rev, "onboarded", updatedAt, source, jira, false), errors);
        }
    }

    public static PublicProjectLinksMetadata? BuildFromConsent(
        string projectId,
        int revision,
        DateTimeOffset nowUtc,
        bool allowPublicStatus,
        bool allowPublicSourceUrl,
        string? canonicalGitHubUrl,
        string? defaultBranch,
        bool gitHubVerified,
        bool isPrivateRepo,
        bool allowPublicJiraUrl,
        string? jiraBaseUrl,
        string? jiraProjectKey,
        bool jiraVerified)
    {
        if (!allowPublicStatus || string.IsNullOrWhiteSpace(projectId) || !ProjectIdRegex.IsMatch(projectId))
            return null;

        PublicSourceLink? src = null;
        if (allowPublicSourceUrl && gitHubVerified && !isPrivateRepo &&
            !string.IsNullOrWhiteSpace(canonicalGitHubUrl) &&
            !string.IsNullOrWhiteSpace(defaultBranch))
        {
            var normalizedGitHub = canonicalGitHubUrl.Trim().TrimEnd('/');
            if (normalizedGitHub.EndsWith(".git", StringComparison.OrdinalIgnoreCase))
                normalizedGitHub = normalizedGitHub[..^4];
            if (GitHubUrlRegex.IsMatch(normalizedGitHub) && BranchRegex.IsMatch(defaultBranch.Trim()))
                src = new(normalizedGitHub, defaultBranch.Trim());
        }

        PublicJiraLink? jira = null;
        if (allowPublicJiraUrl && jiraVerified &&
            !string.IsNullOrWhiteSpace(jiraBaseUrl) &&
            !string.IsNullOrWhiteSpace(jiraProjectKey))
        {
            var candidateJira = $"{jiraBaseUrl.Trim().TrimEnd('/')}/browse/{jiraProjectKey.Trim().ToUpperInvariant()}";
            if (JiraCloudUrlRegex.IsMatch(candidateJira))
                jira = new(candidateJira);
        }

        var utcSec = nowUtc.ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ss'Z'", CultureInfo.InvariantCulture);
        var meta = new PublicProjectLinksMetadata("1.0", projectId, Math.Max(1, revision), "onboarded", utcSec, src, jira, false);
        var serialized = Serialize(meta);
        var (ok, _, errs) = ValidateJson(serialized, projectId);
        if (!ok) throw new InvalidOperationException("Built invalid metadata: " + string.Join("; ", errs));
        return meta;
    }

    public static bool IsLogicallyEqual(PublicProjectLinksMetadata a, PublicProjectLinksMetadata b) =>
        a.Source == b.Source && a.Jira == b.Jira;

    public static string Serialize(PublicProjectLinksMetadata meta) =>
        JsonSerializer.Serialize(meta, SerializeOpts) + "\n";

    [GeneratedRegex("^[a-z][a-z0-9]*(?:-[a-z0-9]+)*$")]
    private static partial Regex MyProjectIdRegex();
    [GeneratedRegex(@"^https://github\.com/[A-Za-z0-9_.-]+/[A-Za-z0-9_.-]+$")]
    private static partial Regex MyGitHubUrlRegex();
    [GeneratedRegex(@"^https://[a-z0-9][a-z0-9-]*\.atlassian\.net/browse/[A-Z][A-Z0-9]{1,19}$")]
    private static partial Regex MyJiraCloudUrlRegex();
    [GeneratedRegex(@"^\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}Z$")]
    private static partial Regex MyUtcSecRegex();
    [GeneratedRegex(@"^[A-Za-z0-9][A-Za-z0-9._/-]{0,199}$")]
    private static partial Regex MyBranchRegex();
}
