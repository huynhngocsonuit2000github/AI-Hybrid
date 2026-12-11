using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Configuration;

namespace FactoryCentral.Infrastructure.Jira;

public sealed record JiraIssueSummaryDto(
    string Id,
    string Key,
    string Summary,
    string Status,
    string IssueType,
    string? Priority,
    string[] Labels,
    string BrowseUrl);

public sealed record JiraCreateIssueResult(
    bool Success,
    string? Id,
    string? Key,
    string? BrowseUrl,
    string? Error,
    bool AmbiguousNetworkFailure = false);

public sealed record JiraProjectMetadataDto(
    bool Found,
    string ProjectKey,
    string? ProjectName,
    string[] IssueTypes,
    string[] Statuses,
    string[] LinkTypes,
    string? Error = null);

public sealed class JiraConnectionOptions
{
    public string BaseUrl { get; set; } = string.Empty;
    public string? CloudId { get; set; }
    public string Email { get; set; } = string.Empty;
    public string ApiToken { get; set; } = string.Empty;
}

public sealed class JiraRestClient
{
    private readonly HttpClient _http;
    private readonly IConfiguration _config;
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public JiraRestClient(HttpClient http, IConfiguration config)
    {
        _http = http;
        _config = config;
    }

    public JiraConnectionOptions ResolveOptions(JiraConnectionOptions? overrideOptions = null)
    {
        var baseUrl = (overrideOptions?.BaseUrl ?? _config["Factory:JiraBaseUrl"] ?? _config["Architect:JiraBaseUrl"] ?? "").Trim().TrimEnd('/');
        var cloudId = (overrideOptions?.CloudId ?? _config["Factory:JiraCloudId"] ?? _config["Architect:JiraCloudId"] ?? "").Trim();
        var email = (overrideOptions?.Email ?? _config["Factory:JiraEmail"] ?? _config["Architect:JiraEmail"] ?? "").Trim();
        var apiToken = (overrideOptions?.ApiToken ?? _config["Factory:JiraApiToken"] ?? _config["Architect:JiraApiToken"] ?? "").Trim();
        return new JiraConnectionOptions
        {
            BaseUrl = baseUrl,
            CloudId = cloudId,
            Email = email,
            ApiToken = apiToken
        };
    }

    public static bool IsConfigured(JiraConnectionOptions opts) =>
        !string.IsNullOrWhiteSpace(opts.BaseUrl) &&
        !string.IsNullOrWhiteSpace(opts.Email) &&
        !string.IsNullOrWhiteSpace(opts.ApiToken);

    public string BrowseUrlFor(JiraConnectionOptions opts, string issueKey) =>
        string.IsNullOrWhiteSpace(opts.BaseUrl) ? issueKey : $"{opts.BaseUrl}/browse/{issueKey}";

    private static string ApiRoot(JiraConnectionOptions opts) =>
        string.IsNullOrWhiteSpace(opts.CloudId)
            ? opts.BaseUrl
            : $"https://api.atlassian.com/ex/jira/{opts.CloudId}";

    private static HttpRequestMessage CreateRequest(JiraConnectionOptions opts, HttpMethod method, string path, object? payload = null)
    {
        var req = new HttpRequestMessage(method, $"{ApiRoot(opts)}{path}");
        var credentials = Convert.ToBase64String(Encoding.UTF8.GetBytes($"{opts.Email}:{opts.ApiToken}"));
        req.Headers.Authorization = new AuthenticationHeaderValue("Basic", credentials);
        req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        if (payload is not null)
        {
            var json = JsonSerializer.Serialize(payload, JsonOptions);
            req.Content = new StringContent(json, Encoding.UTF8, "application/json");
        }
        return req;
    }

    public async Task<(bool Connected, string? DisplayName, string? Error)> TestConnectionAsync(
        JiraConnectionOptions? optsOverride, CancellationToken ct)
    {
        var opts = ResolveOptions(optsOverride);
        if (!IsConfigured(opts))
            return (false, null, "Jira integration is not configured.");

        try
        {
            using var req = CreateRequest(opts, HttpMethod.Get, "/rest/api/3/myself");
            using var resp = await _http.SendAsync(req, ct);
            var body = await resp.Content.ReadAsStringAsync(ct);
            if (!resp.IsSuccessStatusCode)
                return (false, null, $"Jira returned HTTP {(int)resp.StatusCode}.");
            using var doc = JsonDocument.Parse(body);
            var name = doc.RootElement.TryGetProperty("displayName", out var dn) ? dn.GetString() : opts.Email;
            return (true, name, null);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException)
        {
            return (false, null, $"Could not reach Jira: {ex.Message}");
        }
    }

    public async Task<JiraProjectMetadataDto> DiscoverProjectMetadataAsync(
        string projectKey, JiraConnectionOptions? optsOverride, CancellationToken ct)
    {
        var opts = ResolveOptions(optsOverride);
        if (!IsConfigured(opts))
            return new(false, projectKey, null, [], [], [], "Jira integration is not configured.");

        try
        {
            using var projReq = CreateRequest(opts, HttpMethod.Get, $"/rest/api/3/project/{Uri.EscapeDataString(projectKey)}");
            using var projResp = await _http.SendAsync(projReq, ct);
            if (projResp.StatusCode == HttpStatusCode.NotFound)
                return new(false, projectKey, null, [], [], [], $"Jira project '{projectKey}' was not found.");
            if (!projResp.IsSuccessStatusCode)
                return new(false, projectKey, null, [], [], [], $"Jira returned HTTP {(int)projResp.StatusCode} for project '{projectKey}'.");

            using var projDoc = JsonDocument.Parse(await projResp.Content.ReadAsStringAsync(ct));
            var projectName = projDoc.RootElement.TryGetProperty("name", out var pn) ? pn.GetString() : projectKey;
            var issueTypes = new List<string>();
            if (projDoc.RootElement.TryGetProperty("issueTypes", out var itEl) && itEl.ValueKind == JsonValueKind.Array)
            {
                foreach (var it in itEl.EnumerateArray())
                {
                    var n = it.TryGetProperty("name", out var nn) ? nn.GetString() : null;
                    if (!string.IsNullOrWhiteSpace(n)) issueTypes.Add(n);
                }
            }

            var statuses = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            using var stReq = CreateRequest(opts, HttpMethod.Get, $"/rest/api/3/project/{Uri.EscapeDataString(projectKey)}/statuses");
            using var stResp = await _http.SendAsync(stReq, ct);
            if (stResp.IsSuccessStatusCode)
            {
                using var stDoc = await JsonDocument.ParseAsync(await stResp.Content.ReadAsStreamAsync(ct), default, ct);
                if (stDoc.RootElement.ValueKind == JsonValueKind.Array)
                {
                    foreach (var group in stDoc.RootElement.EnumerateArray())
                    {
                        if (group.TryGetProperty("statuses", out var sArr) && sArr.ValueKind == JsonValueKind.Array)
                        {
                            foreach (var s in sArr.EnumerateArray())
                            {
                                var sn = s.TryGetProperty("name", out var snEl) ? snEl.GetString() : null;
                                if (!string.IsNullOrWhiteSpace(sn)) statuses.Add(sn);
                            }
                        }
                    }
                }
            }

            var linkTypes = new List<string>();
            using var ltReq = CreateRequest(opts, HttpMethod.Get, "/rest/api/3/issueLinkType");
            using var ltResp = await _http.SendAsync(ltReq, ct);
            if (ltResp.IsSuccessStatusCode)
            {
                using var ltDoc = await JsonDocument.ParseAsync(await ltResp.Content.ReadAsStreamAsync(ct), default, ct);
                if (ltDoc.RootElement.TryGetProperty("issueLinkTypes", out var lArr) && lArr.ValueKind == JsonValueKind.Array)
                {
                    foreach (var l in lArr.EnumerateArray())
                    {
                        var ln = l.TryGetProperty("name", out var lnEl) ? lnEl.GetString() : null;
                        if (!string.IsNullOrWhiteSpace(ln)) linkTypes.Add(ln);
                    }
                }
            }

            return new(true, projectKey, projectName, issueTypes.ToArray(), statuses.ToArray(), linkTypes.ToArray());
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException)
        {
            return new(false, projectKey, null, [], [], [], $"Jira metadata discovery failed: {ex.Message}");
        }
    }

    public async Task<List<JiraIssueSummaryDto>> SearchIssuesAsync(
        string jql, int maxResults, JiraConnectionOptions? optsOverride, CancellationToken ct)
    {
        var opts = ResolveOptions(optsOverride);
        if (!IsConfigured(opts)) return [];
        using var req = CreateRequest(opts, HttpMethod.Post, "/rest/api/3/search/jql", new
        {
            jql,
            fields = new[] { "summary", "status", "issuetype", "priority", "labels" },
            maxResults
        });
        using var resp = await _http.SendAsync(req, ct);
        if (!resp.IsSuccessStatusCode) return [];
        using var doc = await JsonDocument.ParseAsync(await resp.Content.ReadAsStreamAsync(ct), default, ct);
        if (!doc.RootElement.TryGetProperty("issues", out var issuesEl) || issuesEl.ValueKind != JsonValueKind.Array)
            return [];

        var list = new List<JiraIssueSummaryDto>();
        foreach (var item in issuesEl.EnumerateArray())
        {
            var id = item.TryGetProperty("id", out var idEl) ? idEl.GetString() ?? "" : "";
            var key = item.TryGetProperty("key", out var kEl) ? kEl.GetString() ?? "" : "";
            var fields = item.TryGetProperty("fields", out var fEl) ? fEl : default;
            var summary = fields.ValueKind == JsonValueKind.Object && fields.TryGetProperty("summary", out var sEl) ? sEl.GetString() ?? "" : "";
            var status = fields.ValueKind == JsonValueKind.Object && fields.TryGetProperty("status", out var stEl) && stEl.TryGetProperty("name", out var sn) ? sn.GetString() ?? "" : "";
            var issueType = fields.ValueKind == JsonValueKind.Object && fields.TryGetProperty("issuetype", out var itEl) && itEl.TryGetProperty("name", out var itn) ? itn.GetString() ?? "" : "";
            var priority = fields.ValueKind == JsonValueKind.Object && fields.TryGetProperty("priority", out var pEl) && pEl.ValueKind == JsonValueKind.Object && pEl.TryGetProperty("name", out var pn) ? pn.GetString() : null;
            var labels = fields.ValueKind == JsonValueKind.Object && fields.TryGetProperty("labels", out var lEl) && lEl.ValueKind == JsonValueKind.Array
                ? lEl.EnumerateArray().Select(x => x.GetString() ?? "").Where(x => x.Length > 0).ToArray()
                : [];
            if (!string.IsNullOrEmpty(key))
                list.Add(new(id, key, summary, status, issueType, priority, labels, BrowseUrlFor(opts, key)));
        }
        return list;
    }

    public async Task<(bool Exists, JiraIssueSummaryDto? Issue, string? Error)> GetIssueAsync(
        string issueKey, JiraConnectionOptions? optsOverride, CancellationToken ct)
    {
        var opts = ResolveOptions(optsOverride);
        if (!IsConfigured(opts))
            return (false, null, "Jira integration is not configured.");
        using var req = CreateRequest(opts, HttpMethod.Get,
            $"/rest/api/3/issue/{Uri.EscapeDataString(issueKey)}?fields=summary,status,issuetype,priority,labels");
        using var resp = await _http.SendAsync(req, ct);
        if (resp.StatusCode == HttpStatusCode.NotFound)
            return (false, null, $"Jira issue {issueKey} was not found.");
        if (!resp.IsSuccessStatusCode)
            return (false, null, $"Jira returned HTTP {(int)resp.StatusCode} when checking {issueKey}.");

        using var doc = await JsonDocument.ParseAsync(await resp.Content.ReadAsStreamAsync(ct), default, ct);
        var root = doc.RootElement;
        var id = root.TryGetProperty("id", out var idEl) ? idEl.GetString() ?? "" : "";
        var key = root.TryGetProperty("key", out var kEl) ? kEl.GetString() ?? issueKey : issueKey;
        var fields = root.TryGetProperty("fields", out var fEl) ? fEl : default;
        var summary = fields.ValueKind == JsonValueKind.Object && fields.TryGetProperty("summary", out var sEl) ? sEl.GetString() ?? "" : "";
        var status = fields.ValueKind == JsonValueKind.Object && fields.TryGetProperty("status", out var stEl) && stEl.TryGetProperty("name", out var sn) ? sn.GetString() ?? "" : "";
        var issueType = fields.ValueKind == JsonValueKind.Object && fields.TryGetProperty("issuetype", out var itEl) && itEl.TryGetProperty("name", out var itn) ? itn.GetString() ?? "" : "";
        var priority = fields.ValueKind == JsonValueKind.Object && fields.TryGetProperty("priority", out var pEl) && pEl.ValueKind == JsonValueKind.Object && pEl.TryGetProperty("name", out var pn) ? pn.GetString() : null;
        var labels = fields.ValueKind == JsonValueKind.Object && fields.TryGetProperty("labels", out var lEl) && lEl.ValueKind == JsonValueKind.Array
            ? lEl.EnumerateArray().Select(x => x.GetString() ?? "").Where(x => x.Length > 0).ToArray()
            : [];
        return (true, new(id, key, summary, status, issueType, priority, labels, BrowseUrlFor(opts, key)), null);
    }

    public async Task<JiraCreateIssueResult> CreateIssueAsync(
        string projectKey,
        string summary,
        string descriptionText,
        string issueType,
        string? priority,
        string[] labels,
        string[]? components,
        string? parentIssueKey,
        string? correlationFieldId,
        string? correlationKey,
        JiraConnectionOptions? optsOverride,
        CancellationToken ct)
    {
        var opts = ResolveOptions(optsOverride);
        if (!IsConfigured(opts))
            return new(false, null, null, null, "Jira integration is not configured.");

        var fields = new Dictionary<string, object?>
        {
            ["project"] = new { key = projectKey },
            ["summary"] = summary,
            ["issuetype"] = new { name = issueType },
            ["description"] = ToAdfDocument(descriptionText),
            ["labels"] = labels
        };
        if (!string.IsNullOrWhiteSpace(priority))
            fields["priority"] = new { name = priority };
        if (components is { Length: > 0 })
            fields["components"] = components.Select(c => new { name = c }).ToArray();
        if (!string.IsNullOrWhiteSpace(parentIssueKey))
            fields["parent"] = new { key = parentIssueKey };
        if (!string.IsNullOrWhiteSpace(correlationFieldId) && !string.IsNullOrWhiteSpace(correlationKey))
            fields[correlationFieldId] = correlationKey;

        try
        {
            using var req = CreateRequest(opts, HttpMethod.Post, "/rest/api/3/issue", new { fields });
            using var resp = await _http.SendAsync(req, ct);
            var body = await resp.Content.ReadAsStringAsync(ct);
            if (!resp.IsSuccessStatusCode)
                return new(false, null, null, null, $"Jira issue creation failed (HTTP {(int)resp.StatusCode}): {body}");

            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;
            var id = root.TryGetProperty("id", out var idEl) ? idEl.GetString() : null;
            var key = root.TryGetProperty("key", out var keyEl) ? keyEl.GetString() : null;
            if (string.IsNullOrWhiteSpace(key))
                return new(false, id, null, null, "Jira did not return an issue key.", AmbiguousNetworkFailure: true);
            return new(true, id, key, BrowseUrlFor(opts, key), null);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or IOException)
        {
            return new(false, null, null, null,
                $"Ambiguous Jira response while creating issue: {ex.Message}",
                AmbiguousNetworkFailure: true);
        }
    }

    public async Task<(bool Success, string? Error)> CreateIssueLinkAsync(
        string blockerIssueKey,
        string blockedIssueKey,
        string linkType,
        JiraConnectionOptions? optsOverride,
        CancellationToken ct)
    {
        var opts = ResolveOptions(optsOverride);
        if (!IsConfigured(opts))
            return (false, "Jira integration is not configured.");
        using var req = CreateRequest(opts, HttpMethod.Post, "/rest/api/3/issueLink", new
        {
            type = new { name = string.IsNullOrWhiteSpace(linkType) ? "Blocks" : linkType },
            inwardIssue = new { key = blockerIssueKey },
            outwardIssue = new { key = blockedIssueKey }
        });
        using var resp = await _http.SendAsync(req, ct);
        if (resp.IsSuccessStatusCode) return (true, null);
        var body = await resp.Content.ReadAsStringAsync(ct);
        return (false, $"Jira issue link creation failed (HTTP {(int)resp.StatusCode}): {body}");
    }

    public static object ToAdfDocument(string text)
    {
        var blocks = (text ?? "").Replace("\r\n", "\n").Split("\n\n", StringSplitOptions.RemoveEmptyEntries)
            .Select(paragraph => new
            {
                type = "paragraph",
                content = new[] { new { type = "text", text = paragraph.Trim() } }
            })
            .ToArray();
        if (blocks.Length == 0)
            blocks = [new { type = "paragraph", content = new[] { new { type = "text", text = "" } } }];
        return new { type = "doc", version = 1, content = blocks };
    }
}
