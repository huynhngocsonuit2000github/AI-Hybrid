using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using FactoryCentral.Domain.System;
using FactoryCentral.Infrastructure.Persistence;
using FactoryCentral.Infrastructure.Security;
using Microsoft.EntityFrameworkCore;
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

public sealed record JiraIssueLinkRecord(
    string LinkId,
    string LinkTypeName,
    string? OutwardIssueKey,
    string? InwardIssueKey,
    string? InwardRelation = null,
    string? OutwardRelation = null);

public sealed record JiraIssueDetailDto(
    string Id,
    string Key,
    string Summary,
    string? DescriptionText,
    JsonElement? DescriptionOriginal,
    string IssueType,
    string Status,
    string? Priority,
    string? AssigneeAccountId,
    string? AssigneeDisplayName,
    string[] Labels,
    string BrowseUrl,
    DateTimeOffset UpdatedAt,
    JiraIssueLinkRecord[] Links);

public sealed record JiraLifecycleSnapshotDto(
    string Status,
    string[] Labels,
    string[] CommentTexts);

public sealed record JiraTransitionDto(
    string Id,
    string Name,
    string? ToStatusName);

public sealed record JiraCreateIssueResult(
    bool Success,
    string? Id,
    string? Key,
    string? BrowseUrl,
    string? Error,
    bool AmbiguousNetworkFailure = false);

public sealed record JiraCreateProjectResult(
    bool Success,
    string? ProjectId,
    string? Key,
    string? Name,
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
    string? Error = null,
    string? ProjectId = null);

public sealed class JiraConnectionOptions
{
    public string BaseUrl { get; set; } = string.Empty;
    public string? CloudId { get; set; }
    public string Email { get; set; } = string.Empty;
    public string ApiToken { get; set; } = string.Empty;
}

public sealed class JiraRestClient
{
    private const string SettingBaseUrl = "jira:baseUrl";
    private const string SettingCloudId = "jira:cloudId";
    private const string SettingEmail = "jira:email";
    private const string SettingApiToken = "jira:apiTokenProtected";
    private static readonly Guid JiraTokenVaultId = new("f1c7a000-4a12-4091-9e12-000000000001");

    private readonly HttpClient _http;
    private readonly IConfiguration _config;
    private readonly IDbContextFactory<FactoryCentralDbContext>? _dbFactory;
    private readonly FactoryVaultRegistry? _vaults;
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public JiraRestClient(
        HttpClient http,
        IConfiguration config,
        IDbContextFactory<FactoryCentralDbContext>? dbFactory = null,
        FactoryVaultRegistry? vaults = null)
    {
        _http = http;
        _config = config;
        _dbFactory = dbFactory;
        _vaults = vaults;
    }

    public JiraConnectionOptions ResolveOptions(JiraConnectionOptions? overrideOptions = null)
    {
        string? dbBaseUrl = null, dbCloudId = null, dbEmail = null, dbToken = null;
        if (_dbFactory is not null)
        {
            try
            {
                using var db = _dbFactory.CreateDbContext();
                var map = db.Settings.AsNoTracking()
                    .Where(s => s.Key == SettingBaseUrl || s.Key == SettingCloudId || s.Key == SettingEmail || s.Key == SettingApiToken)
                    .ToDictionary(s => s.Key, s => s.Value);
                map.TryGetValue(SettingBaseUrl, out dbBaseUrl);
                map.TryGetValue(SettingCloudId, out dbCloudId);
                map.TryGetValue(SettingEmail, out dbEmail);
                if (map.TryGetValue(SettingApiToken, out var protectedTok) &&
                    !string.IsNullOrWhiteSpace(protectedTok) && _vaults is not null)
                {
                    dbToken = ReadStoredToken(db, protectedTok, _vaults);
                }
            }
            catch
            {
                // Fall back to configuration if DB is not initialized yet
            }
        }

        var baseUrl = (overrideOptions?.BaseUrl ?? (!string.IsNullOrWhiteSpace(dbBaseUrl) ? dbBaseUrl : null) ?? _config["Factory:JiraBaseUrl"] ?? _config["Architect:JiraBaseUrl"] ?? "").Trim().TrimEnd('/');
        var cloudId = (overrideOptions?.CloudId ?? (!string.IsNullOrWhiteSpace(dbCloudId) ? dbCloudId : null) ?? _config["Factory:JiraCloudId"] ?? _config["Architect:JiraCloudId"] ?? "").Trim();
        var email = (overrideOptions?.Email ?? (!string.IsNullOrWhiteSpace(dbEmail) ? dbEmail : null) ?? _config["Factory:JiraEmail"] ?? _config["Architect:JiraEmail"] ?? "").Trim();
        var apiToken = (overrideOptions?.ApiToken ?? (!string.IsNullOrWhiteSpace(dbToken) ? dbToken : null) ?? _config["Factory:JiraApiToken"] ?? _config["Architect:JiraApiToken"] ?? "").Trim();
        return new JiraConnectionOptions
        {
            BaseUrl = baseUrl,
            CloudId = cloudId,
            Email = email,
            ApiToken = apiToken
        };
    }

    private static string ReadStoredToken(FactoryCentralDbContext db, string protectedToken, FactoryVaultRegistry vaults)
    {
        try
        {
            return vaults.SystemSecrets.UnprotectString(JiraTokenVaultId, protectedToken);
        }
        catch (System.Security.Cryptography.CryptographicException) when (vaults.PreviousSystemSecrets is not null)
        {
            var token = vaults.PreviousSystemSecrets.UnprotectString(JiraTokenVaultId, protectedToken);
            var replacement = vaults.SystemSecrets.Protect(JiraTokenVaultId, token);
            var updated = db.Settings.Where(s => s.Key == SettingApiToken && s.Value == protectedToken)
                .ExecuteUpdate(update => update.SetProperty(s => s.Value, replacement));
            if (updated > 0)
                return token;

            // A concurrent request migrated or replaced the token. Use the current setting.
            var current = db.Settings.Where(s => s.Key == SettingApiToken).Select(s => s.Value).SingleOrDefault();
            return current is null ? "" : vaults.SystemSecrets.UnprotectString(JiraTokenVaultId, current);
        }
    }

    public async Task SaveConnectionSettingsAsync(string baseUrl, string? cloudId, string email, string? apiToken, CancellationToken ct = default)
    {
        if (_dbFactory is null || _vaults is null)
            throw new InvalidOperationException("Database vault storage unavailable.");

        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        await UpsertSettingAsync(db, SettingBaseUrl, baseUrl.Trim().TrimEnd('/'), ct);
        await UpsertSettingAsync(db, SettingCloudId, (cloudId ?? "").Trim(), ct);
        await UpsertSettingAsync(db, SettingEmail, email.Trim(), ct);
        if (!string.IsNullOrWhiteSpace(apiToken))
        {
            var protectedToken = _vaults.SystemSecrets.Protect(JiraTokenVaultId, apiToken.Trim());
            await UpsertSettingAsync(db, SettingApiToken, protectedToken, ct);
        }
        await db.SaveChangesAsync(ct);
    }

    private static async Task UpsertSettingAsync(FactoryCentralDbContext db, string key, string value, CancellationToken ct)
    {
        var row = await db.Settings.FirstOrDefaultAsync(s => s.Key == key, ct);
        if (row is null)
        {
            db.Settings.Add(new AppSetting { Key = key, Value = value });
        }
        else
        {
            row.Value = value;
            row.UpdatedAtUtc = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        }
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
            var projectId = projDoc.RootElement.TryGetProperty("id", out var idEl) ? idEl.GetString() : null;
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

            return new(true, projectKey, projectName, issueTypes.ToArray(), statuses.ToArray(), linkTypes.ToArray(), ProjectId: projectId);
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

    public async Task<(bool Exists, JiraIssueDetailDto? Issue, string? Error)> GetIssueDetailsAsync(
        string issueKey, JiraConnectionOptions? optsOverride, CancellationToken ct)
    {
        var opts = ResolveOptions(optsOverride);
        if (!IsConfigured(opts))
            return (false, null, "Jira integration is not configured.");
        using var req = CreateRequest(opts, HttpMethod.Get,
            $"/rest/api/3/issue/{Uri.EscapeDataString(issueKey)}?fields=summary,description,issuetype,status,priority,assignee,labels,updated,issuelinks");
        using var resp = await _http.SendAsync(req, ct);
        if (resp.StatusCode == HttpStatusCode.NotFound)
            return (false, null, $"Jira issue {issueKey} was not found.");
        if (!resp.IsSuccessStatusCode)
            return (false, null, $"Jira returned HTTP {(int)resp.StatusCode} when reading {issueKey}.");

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

        string? assigneeId = null;
        string? assigneeName = null;
        if (fields.ValueKind == JsonValueKind.Object && fields.TryGetProperty("assignee", out var aEl) && aEl.ValueKind == JsonValueKind.Object)
        {
            assigneeId = aEl.TryGetProperty("accountId", out var aidEl) ? aidEl.GetString() : null;
            assigneeName = aEl.TryGetProperty("displayName", out var adnEl) ? adnEl.GetString() : null;
        }

        var updatedAt = DateTimeOffset.UtcNow;
        if (fields.ValueKind == JsonValueKind.Object && fields.TryGetProperty("updated", out var updEl) &&
            updEl.ValueKind == JsonValueKind.String && DateTimeOffset.TryParse(updEl.GetString(), out var parsedUpd))
        {
            updatedAt = parsedUpd.ToUniversalTime();
        }

        string? descText = null;
        JsonElement? descOrig = null;
        if (fields.ValueKind == JsonValueKind.Object && fields.TryGetProperty("description", out var dEl) &&
            dEl.ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined))
        {
            descOrig = dEl.Clone();
            descText = ExtractAdfText(dEl);
        }

        var links = ParseIssueLinks(fields);
        return (true, new(
            id, key, summary, descText, descOrig, issueType, status, priority,
            assigneeId, assigneeName, labels, BrowseUrlFor(opts, key), updatedAt, links.ToArray()), null);
    }

    private static List<JiraIssueLinkRecord> ParseIssueLinks(JsonElement fields)
    {
        var list = new List<JiraIssueLinkRecord>();
        if (fields.ValueKind != JsonValueKind.Object ||
            !fields.TryGetProperty("issuelinks", out var linksEl) ||
            linksEl.ValueKind != JsonValueKind.Array)
            return list;

        foreach (var link in linksEl.EnumerateArray())
        {
            var linkId = link.TryGetProperty("id", out var idEl) ? idEl.GetString() ?? "" : "";
            var hasType = link.TryGetProperty("type", out var tEl) && tEl.ValueKind == JsonValueKind.Object;
            var typeName = hasType && tEl.TryGetProperty("name", out var tnEl) ? tnEl.GetString() ?? "" : "";
            var inwardRel = hasType && tEl.TryGetProperty("inward", out var irEl) ? irEl.GetString() : null;
            var outwardRel = hasType && tEl.TryGetProperty("outward", out var orEl) ? orEl.GetString() : null;
            var outwardKey = link.TryGetProperty("outwardIssue", out var oEl) && oEl.TryGetProperty("key", out var okEl) ? okEl.GetString() : null;
            var inwardKey = link.TryGetProperty("inwardIssue", out var iEl) && iEl.TryGetProperty("key", out var ikEl) ? ikEl.GetString() : null;
            if (!string.IsNullOrWhiteSpace(linkId))
                list.Add(new(linkId, typeName, outwardKey, inwardKey, inwardRel, outwardRel));
        }
        return list;
    }

    public static string? ExtractAdfText(JsonElement element)
    {
        if (element.ValueKind == JsonValueKind.String)
            return element.GetString();
        if (element.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
            return null;

        var sb = new StringBuilder();
        AppendAdfText(element, sb);
        var result = sb.ToString().Trim();
        return result.Length == 0 ? null : result;
    }

    private static void AppendAdfText(JsonElement node, StringBuilder sb)
    {
        switch (node.ValueKind)
        {
            case JsonValueKind.String:
                sb.Append(node.GetString());
                break;
            case JsonValueKind.Array:
                foreach (var child in node.EnumerateArray())
                    AppendAdfText(child, sb);
                break;
            case JsonValueKind.Object:
                var type = node.TryGetProperty("type", out var typeEl) ? typeEl.GetString() : null;
                if (type == "hardBreak")
                {
                    sb.Append('\n');
                    return;
                }
                if (node.TryGetProperty("text", out var textEl) && textEl.ValueKind == JsonValueKind.String)
                    sb.Append(textEl.GetString());
                if (node.TryGetProperty("content", out var contentEl) && contentEl.ValueKind == JsonValueKind.Array)
                {
                    foreach (var child in contentEl.EnumerateArray())
                        AppendAdfText(child, sb);
                    if (type is "paragraph" or "heading" or "listItem" or "codeBlock" or "blockquote")
                        sb.Append('\n');
                }
                break;
        }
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

    public async Task<(bool Success, bool Transient, string? Error)> UpdateIssueAsync(
        string issueKey,
        string summary,
        string descriptionText,
        string[]? labels,
        string[]? components,
        JiraConnectionOptions? optsOverride,
        CancellationToken ct)
    {
        var opts = ResolveOptions(optsOverride);
        if (!IsConfigured(opts))
            return (false, false, "Jira integration is not configured.");

        var fields = new Dictionary<string, object?>
        {
            ["summary"] = summary,
            ["description"] = ToAdfDocument(descriptionText)
        };
        if (labels is not null)
        {
            fields["labels"] = labels
                .Where(l => !string.IsNullOrWhiteSpace(l))
                .Select(l => l.Trim())
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();
        }
        if (components is { Length: > 0 })
            fields["components"] = components.Select(c => new { name = c }).ToArray();

        try
        {
            using var req = CreateRequest(opts, HttpMethod.Put,
                $"/rest/api/3/issue/{Uri.EscapeDataString(issueKey)}",
                new { fields });
            using var resp = await _http.SendAsync(req, ct);
            if (resp.IsSuccessStatusCode)
                return (true, false, null);

            var body = await resp.Content.ReadAsStringAsync(ct);
            var code = (int)resp.StatusCode;
            var transient = code is 429 or 502 or 503 or 504;
            return (false, transient, $"Jira issue update failed for {issueKey} (HTTP {code}): {body}");
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or IOException)
        {
            return (false, true, $"Transient Jira response while updating issue {issueKey}: {ex.Message}");
        }
    }

    // In Jira Cloud POST /rest/api/3/issueLink for type "Blocks" (outward="blocks", inward="is blocked by"),
    // inwardIssue is the blocker (ET-1) and outwardIssue is the blocked target (ET-2/ET-3).
    public static object BuildIssueLinkPayload(string blockerIssueKey, string blockedIssueKey, string linkType) => new
    {
        type = new { name = string.IsNullOrWhiteSpace(linkType) ? "Blocks" : linkType },
        inwardIssue = new { key = blockerIssueKey },
        outwardIssue = new { key = blockedIssueKey }
    };

    public async Task<(bool Exists, List<JiraIssueLinkRecord> Links, string? Error)> GetIssueLinksAsync(
        string issueKey, JiraConnectionOptions? optsOverride, CancellationToken ct)
    {
        var opts = ResolveOptions(optsOverride);
        if (!IsConfigured(opts))
            return (false, [], "Jira integration is not configured.");
        using var req = CreateRequest(opts, HttpMethod.Get,
            $"/rest/api/3/issue/{Uri.EscapeDataString(issueKey)}?fields=issuelinks");
        using var resp = await _http.SendAsync(req, ct);
        if (resp.StatusCode == HttpStatusCode.NotFound)
            return (false, [], $"Jira issue {issueKey} was not found.");
        if (!resp.IsSuccessStatusCode)
            return (false, [], $"Jira returned HTTP {(int)resp.StatusCode} when reading links for {issueKey}.");

        using var doc = await JsonDocument.ParseAsync(await resp.Content.ReadAsStreamAsync(ct), default, ct);
        var list = doc.RootElement.TryGetProperty("fields", out var fields)
            ? ParseIssueLinks(fields)
            : [];
        return (true, list, null);
    }

    public async Task<(bool Success, string? Error)> DeleteIssueLinkAsync(
        string linkId, JiraConnectionOptions? optsOverride, CancellationToken ct)
    {
        var opts = ResolveOptions(optsOverride);
        if (!IsConfigured(opts))
            return (false, "Jira integration is not configured.");
        using var req = CreateRequest(opts, HttpMethod.Delete, $"/rest/api/3/issueLink/{Uri.EscapeDataString(linkId)}");
        using var resp = await _http.SendAsync(req, ct);
        if (resp.IsSuccessStatusCode || resp.StatusCode == HttpStatusCode.NoContent) return (true, null);
        var body = await resp.Content.ReadAsStringAsync(ct);
        return (false, $"Jira issue link delete failed (HTTP {(int)resp.StatusCode}): {body}");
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
        using var req = CreateRequest(
            opts,
            HttpMethod.Post,
            "/rest/api/3/issueLink",
            BuildIssueLinkPayload(blockerIssueKey, blockedIssueKey, linkType));
        using var resp = await _http.SendAsync(req, ct);
        if (resp.IsSuccessStatusCode) return (true, null);
        var body = await resp.Content.ReadAsStringAsync(ct);
        return (false, $"Jira issue link creation failed (HTTP {(int)resp.StatusCode}): {body}");
    }

    public async Task<(bool Ok, string? AccountId, string? DisplayName, string? Error)> GetCurrentUserIdentityAsync(
        JiraConnectionOptions? optsOverride, CancellationToken ct)
    {
        var opts = ResolveOptions(optsOverride);
        if (!IsConfigured(opts))
            return (false, null, null, "Jira integration is not configured.");
        try
        {
            using var req = CreateRequest(opts, HttpMethod.Get, "/rest/api/3/myself");
            using var resp = await _http.SendAsync(req, ct);
            var body = await resp.Content.ReadAsStringAsync(ct);
            if (!resp.IsSuccessStatusCode)
                return (false, null, null, $"Jira /myself returned HTTP {(int)resp.StatusCode}.");
            using var doc = JsonDocument.Parse(body);
            var acct = doc.RootElement.TryGetProperty("accountId", out var aEl) ? aEl.GetString() : null;
            var name = doc.RootElement.TryGetProperty("displayName", out var dEl) ? dEl.GetString() : null;
            return (true, acct, name, null);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException or IOException)
        {
            return (false, null, null, $"Failed reading Jira identity: {ex.Message}");
        }
    }

    public async Task<JiraCreateProjectResult> CreateProjectAsync(
        string name,
        string key,
        string projectTypeKey,
        string? templateKey,
        string? leadAccountId,
        JiraConnectionOptions? optsOverride,
        CancellationToken ct)
    {
        var opts = ResolveOptions(optsOverride);
        if (!IsConfigured(opts))
            return new(false, null, null, null, null, "Jira integration is not configured.");
        try
        {
            var resolvedLead = leadAccountId;
            if (string.IsNullOrWhiteSpace(resolvedLead))
            {
                var me = await GetCurrentUserIdentityAsync(opts, ct);
                if (!me.Ok || string.IsNullOrWhiteSpace(me.AccountId))
                    return new(false, null, null, null, null, me.Error ?? "Could not resolve Jira leadAccountId.");
                resolvedLead = me.AccountId;
            }

            var payload = new Dictionary<string, object?>
            {
                ["key"] = key.Trim().ToUpperInvariant(),
                ["name"] = name.Trim(),
                ["projectTypeKey"] = string.IsNullOrWhiteSpace(projectTypeKey) ? "software" : projectTypeKey.Trim(),
                ["leadAccountId"] = resolvedLead
            };
            if (!string.IsNullOrWhiteSpace(templateKey))
                payload["projectTemplateKey"] = templateKey.Trim();

            using var req = CreateRequest(opts, HttpMethod.Post, "/rest/api/3/project", payload);
            using var resp = await _http.SendAsync(req, ct);
            var body = await resp.Content.ReadAsStringAsync(ct);
            if (!resp.IsSuccessStatusCode)
                return new(false, null, null, null, null, $"Jira project creation failed (HTTP {(int)resp.StatusCode}): {body}");

            using var doc = JsonDocument.Parse(body);
            var pid = doc.RootElement.TryGetProperty("id", out var idEl) ? idEl.ValueKind == JsonValueKind.Number ? idEl.GetRawText() : idEl.GetString() : null;
            var pKey = doc.RootElement.TryGetProperty("key", out var kEl) ? kEl.GetString() ?? key : key;
            return new(true, pid, pKey, name.Trim(), BrowseUrlFor(opts, pKey), null);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or IOException)
        {
            return new(false, null, null, null, null, $"Ambiguous Jira project creation response: {ex.Message}", AmbiguousNetworkFailure: true);
        }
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

    public async Task<(bool Exists, JiraLifecycleSnapshotDto? Snapshot, string? Error)> GetIssueLifecycleSnapshotAsync(
        string issueKey, JiraConnectionOptions? optsOverride, CancellationToken ct)
    {
        var opts = ResolveOptions(optsOverride);
        if (!IsConfigured(opts))
            return (false, null, "Jira integration is not configured.");
        using var req = CreateRequest(opts, HttpMethod.Get,
            $"/rest/api/3/issue/{Uri.EscapeDataString(issueKey)}?fields=status,labels,comment");
        using var resp = await _http.SendAsync(req, ct);
        if (resp.StatusCode == HttpStatusCode.NotFound)
            return (false, null, $"Jira issue {issueKey} was not found.");
        if (!resp.IsSuccessStatusCode)
            return (false, null, $"Jira returned HTTP {(int)resp.StatusCode} when reading {issueKey}.");

        using var doc = await JsonDocument.ParseAsync(await resp.Content.ReadAsStreamAsync(ct), default, ct);
        var fields = doc.RootElement.TryGetProperty("fields", out var fEl) ? fEl : default;
        var status = fields.ValueKind == JsonValueKind.Object && fields.TryGetProperty("status", out var stEl) && stEl.TryGetProperty("name", out var sn)
            ? sn.GetString() ?? ""
            : "";
        var labels = fields.ValueKind == JsonValueKind.Object && fields.TryGetProperty("labels", out var lEl) && lEl.ValueKind == JsonValueKind.Array
            ? lEl.EnumerateArray().Select(x => x.GetString() ?? "").Where(x => x.Length > 0).ToArray()
            : [];

        var comments = new List<string>();
        if (fields.ValueKind == JsonValueKind.Object &&
            fields.TryGetProperty("comment", out var cEl) &&
            cEl.ValueKind == JsonValueKind.Object &&
            cEl.TryGetProperty("comments", out var listEl) &&
            listEl.ValueKind == JsonValueKind.Array)
        {
            foreach (var c in listEl.EnumerateArray())
            {
                if (c.TryGetProperty("body", out var bodyEl))
                {
                    var text = ExtractAdfText(bodyEl);
                    if (!string.IsNullOrWhiteSpace(text))
                        comments.Add(text);
                }
            }
        }

        return (true, new(status, labels, comments.ToArray()), null);
    }

    public async Task<(bool Success, string? Error)> SetIssueLabelsAsync(
        string issueKey, string[] labels, JiraConnectionOptions? optsOverride, CancellationToken ct)
    {
        var opts = ResolveOptions(optsOverride);
        if (!IsConfigured(opts))
            return (false, "Jira integration is not configured.");
        using var req = CreateRequest(opts, HttpMethod.Put,
            $"/rest/api/3/issue/{Uri.EscapeDataString(issueKey)}",
            new { fields = new { labels } });
        using var resp = await _http.SendAsync(req, ct);
        if (resp.IsSuccessStatusCode) return (true, null);
        var body = await resp.Content.ReadAsStringAsync(ct);
        return (false, $"Jira label update failed (HTTP {(int)resp.StatusCode}): {body}");
    }

    public async Task<(bool Success, List<JiraTransitionDto> Transitions, string? Error)> GetIssueTransitionsAsync(
        string issueKey, JiraConnectionOptions? optsOverride, CancellationToken ct)
    {
        var opts = ResolveOptions(optsOverride);
        if (!IsConfigured(opts))
            return (false, [], "Jira integration is not configured.");
        using var req = CreateRequest(opts, HttpMethod.Get,
            $"/rest/api/3/issue/{Uri.EscapeDataString(issueKey)}/transitions");
        using var resp = await _http.SendAsync(req, ct);
        if (!resp.IsSuccessStatusCode)
        {
            var errBody = await resp.Content.ReadAsStringAsync(ct);
            return (false, [], $"Jira transitions query failed (HTTP {(int)resp.StatusCode}): {errBody}");
        }

        using var doc = await JsonDocument.ParseAsync(await resp.Content.ReadAsStreamAsync(ct), default, ct);
        var list = new List<JiraTransitionDto>();
        if (doc.RootElement.TryGetProperty("transitions", out var tEl) && tEl.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in tEl.EnumerateArray())
            {
                var id = item.TryGetProperty("id", out var idEl) ? idEl.GetString() ?? "" : "";
                var name = item.TryGetProperty("name", out var nEl) ? nEl.GetString() ?? "" : "";
                var toName = item.TryGetProperty("to", out var toEl) && toEl.ValueKind == JsonValueKind.Object && toEl.TryGetProperty("name", out var tnEl)
                    ? tnEl.GetString()
                    : null;
                if (!string.IsNullOrWhiteSpace(id))
                    list.Add(new(id, name, toName));
            }
        }
        return (true, list, null);
    }

    public async Task<(bool Success, string? Error)> TransitionIssueAsync(
        string issueKey, string transitionId, JiraConnectionOptions? optsOverride, CancellationToken ct)
    {
        var opts = ResolveOptions(optsOverride);
        if (!IsConfigured(opts))
            return (false, "Jira integration is not configured.");
        using var req = CreateRequest(opts, HttpMethod.Post,
            $"/rest/api/3/issue/{Uri.EscapeDataString(issueKey)}/transitions",
            new { transition = new { id = transitionId } });
        using var resp = await _http.SendAsync(req, ct);
        if (resp.IsSuccessStatusCode) return (true, null);
        var body = await resp.Content.ReadAsStringAsync(ct);
        return (false, $"Jira transition failed (HTTP {(int)resp.StatusCode}): {body}");
    }

    public async Task<(bool Success, string? Error)> AddIssueCommentAsync(
        string issueKey, string commentText, JiraConnectionOptions? optsOverride, CancellationToken ct)
    {
        var opts = ResolveOptions(optsOverride);
        if (!IsConfigured(opts))
            return (false, "Jira integration is not configured.");
        using var req = CreateRequest(opts, HttpMethod.Post,
            $"/rest/api/3/issue/{Uri.EscapeDataString(issueKey)}/comment",
            new { body = ToAdfDocument(commentText) });
        using var resp = await _http.SendAsync(req, ct);
        if (resp.IsSuccessStatusCode) return (true, null);
        var body = await resp.Content.ReadAsStringAsync(ct);
        return (false, $"Jira comment failed (HTTP {(int)resp.StatusCode}): {body}");
    }
}
