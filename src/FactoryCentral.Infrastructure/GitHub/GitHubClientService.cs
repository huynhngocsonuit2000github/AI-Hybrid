using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using FactoryCentral.Application.Contracts;
using FactoryCentral.Infrastructure.Connectivity;
using Microsoft.Extensions.Configuration;

namespace FactoryCentral.Infrastructure.GitHub;

public sealed record GitHubTreeEntry(string Path, string Type, string Sha, long Size, string? Mode = null);

public sealed record GitHubCommitProvenance(
    bool Found,
    string Sha,
    string? AuthorLogin,
    string? CommitterLogin,
    string? CommitAuthorName,
    string? CommitAuthorEmail,
    bool SignatureVerified,
    string? SignatureReason,
    string? HtmlUrl,
    string? CommittedAt,
    string? Error = null,
    long? RepositoryId = null,
    long? AuthorId = null,
    int? PullRequestNumber = null,
    bool? PullRequestMerged = null,
    string? PullRequestBaseRef = null,
    long? PullRequestBaseRepoId = null,
    long? PullRequestHeadRepoId = null,
    long? PullRequestUserId = null,
    string? PullRequestUserLogin = null,
    long? MergedById = null,
    string? MergedByLogin = null,
    string? MergeCommitSha = null,
    int? MergeCommitParentCount = null,
    string? FileBlobSha = null,
    int? PullRequestChangedFileCount = null,
    string? PullRequestFileStatus = null,
    bool? FileAbsentInMergeParent = null,
    string? PullRequestHeadFileBlobSha = null);

public sealed partial class GitHubClientService(WorkerSshClient ssh, HttpMessageHandler? httpHandler = null, IConfiguration? config = null) : IDisposable
{
    private readonly string? _loopbackApiOverride = ResolveLoopbackOverride(config);
    private readonly HttpClient _http = new(
        httpHandler ?? new HttpClientHandler
        {
            AllowAutoRedirect = false,
            UseCookies = false
        },
        disposeHandler: httpHandler is null)
    {
        Timeout = TimeSpan.FromSeconds(25)
    };

    private static string? ResolveLoopbackOverride(IConfiguration? config)
    {
        var env = Environment.GetEnvironmentVariable("ASPNETCORE_ENVIRONMENT")
                  ?? Environment.GetEnvironmentVariable("DOTNET_ENVIRONMENT");
        if (!string.Equals(env, "Development", StringComparison.OrdinalIgnoreCase))
            return null;
        var raw = config?["Factory:GitHubApiBaseUrl"];
        if (string.IsNullOrWhiteSpace(raw))
            return null;
        if (Uri.TryCreate(raw.Trim(), UriKind.Absolute, out var uri) &&
            (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps) &&
            uri.IsLoopback)
        {
            return raw.Trim().TrimEnd('/');
        }
        return null;
    }

    public async Task<(bool Success, string AuthStatus, string Detail)> TestCredential(
        string username, string token, CancellationToken cancellation)
    {
        try
        {
            using var request = NewRequest(HttpMethod.Get, "https://api.github.com/user", token);
            using var response = await _http.SendAsync(request, cancellation);
            var body = await response.Content.ReadAsStringAsync(cancellation);
            if (response.StatusCode == HttpStatusCode.Unauthorized)
                return (false, "failed", "GitHub rejected the Personal Access Token (401 Unauthorized).");
            if (response.StatusCode == HttpStatusCode.Forbidden)
                return (false, "failed", RedactMessage(ExtractMessage(body) ?? "GitHub denied access (403 Forbidden).", token));
            if (!response.IsSuccessStatusCode)
                return (false, "failed", $"GitHub returned HTTP {(int)response.StatusCode}.");

            using var json = JsonDocument.Parse(body);
            var login = json.RootElement.TryGetProperty("login", out var loginEl) ? loginEl.GetString() : null;
            if (string.IsNullOrWhiteSpace(login))
                return (false, "failed", "GitHub did not return an authenticated username.");
            if (!string.Equals(login, username, StringComparison.OrdinalIgnoreCase))
                return (false, "failed", $"Token authenticates as '{login}', which does not match '{username}'.");

            var scopes = response.Headers.TryGetValues("X-OAuth-Scopes", out var values)
                ? string.Join(", ", values.Where(v => !string.IsNullOrWhiteSpace(v)))
                : null;
            var detail = string.IsNullOrWhiteSpace(scopes)
                ? $"Authenticated as {login} (fine-grained or scoped token)."
                : $"Authenticated as {login} (scopes: {scopes}).";
            return (true, "authenticated", detail);
        }
        catch (Exception error) when (error is HttpRequestException or JsonException ||
            (error is OperationCanceledException && !cancellation.IsCancellationRequested))
        {
            return (false, "failed", RedactMessage($"Could not reach GitHub API: {error.Message}", token));
        }
    }

    public async Task<(bool Success, string PermissionStatus, string Detail)> VerifyRepository(
        string repoUrl, string defaultBranch, string accessMode, string? token, CancellationToken cancellation)
    {
        if (!TryParseOwnerRepo(repoUrl, out var owner, out var repo))
            return (false, "failed", "Repository URL must be a valid GitHub HTTPS URL.");
        if (accessMode is not "public" && string.IsNullOrEmpty(token))
            return (false, "failed", "Select a saved GitHub credential for authenticated access.");

        try
        {
            var effectiveToken = accessMode == "public" ? null : token;
            using var request = NewRequest(HttpMethod.Get, $"https://api.github.com/repos/{owner}/{repo}", effectiveToken);
            using var response = await _http.SendAsync(request, cancellation);
            var body = await response.Content.ReadAsStringAsync(cancellation);

            if (response.StatusCode == HttpStatusCode.Unauthorized)
                return (false, "failed", "GitHub rejected the assigned credential (401 Unauthorized).");
            if (response.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Forbidden)
            {
                return accessMode == "public"
                    ? (false, "failed", "Repository is private or not accessible publicly.")
                    : (false, "failed", RedactMessage(
                        ExtractMessage(body) ?? $"Credential cannot access {owner}/{repo} (HTTP {(int)response.StatusCode}).",
                        effectiveToken));
            }
            if (!response.IsSuccessStatusCode)
                return (false, "failed", $"GitHub returned HTTP {(int)response.StatusCode}.");

            using var json = JsonDocument.Parse(body);
            var root = json.RootElement;
            var isPrivate = root.TryGetProperty("private", out var priv) && priv.ValueKind == JsonValueKind.True;

            if (accessMode == "public")
            {
                if (isPrivate)
                    return (false, "failed", "Repository is private; select Authenticated Read or Read/Write.");
                return (true, "verified", $"Public read access verified for {owner}/{repo} (default branch: {defaultBranch}).");
            }

            var hasPull = false;
            var hasPush = false;
            if (root.TryGetProperty("permissions", out var perms) && perms.ValueKind == JsonValueKind.Object)
            {
                hasPull = perms.TryGetProperty("pull", out var pullEl) && pullEl.ValueKind == JsonValueKind.True;
                hasPush = perms.TryGetProperty("push", out var pushEl) && pushEl.ValueKind == JsonValueKind.True;
            }

            var scopes = response.Headers.TryGetValues("X-OAuth-Scopes", out var scopeHeaders)
                ? scopeHeaders.SelectMany(h => h.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
                    .ToHashSet(StringComparer.OrdinalIgnoreCase)
                : null;

            if (accessMode == "authenticated_read")
            {
                if (!hasPull)
                    return (false, "failed", $"Credential lacks read (pull) permission on {owner}/{repo}.");
                return (true, "verified", $"Authenticated read access verified for {owner}/{repo}.");
            }

            if (!hasPull || !hasPush)
                return (false, "failed", $"Credential has read-only access on {owner}/{repo}; write (push) permission is required.");
            if (scopes is not null && !scopes.Contains("repo") && (isPrivate || !scopes.Contains("public_repo")))
                return (false, "failed", "Classic PAT lacks the 'repo' (or 'public_repo' for public repos) scope required to push.");

            return (true, "verified", $"Authenticated read/write access verified for {owner}/{repo} (push permitted).");
        }
        catch (Exception error) when (error is HttpRequestException or JsonException ||
            (error is OperationCanceledException && !cancellation.IsCancellationRequested))
        {
            return (false, "failed", RedactMessage($"Could not verify repository permissions: {error.Message}", token));
        }
    }

    public async Task<(bool Exists, string? HeadSha, string? Error)> VerifyRemoteBranch(
        string repoUrl, string branch, string? token, CancellationToken cancellation, bool deployment = false)
    {
        if (!TryParseOwnerRepo(repoUrl, out var owner, out var repo))
            return (false, null, "Invalid GitHub repository URL.");
        try
        {
            var escapedBranch = string.Join("/", branch.Split('/').Select(Uri.EscapeDataString));
            using var request = NewRequest(HttpMethod.Get,
                $"https://api.github.com/repos/{owner}/{repo}/git/ref/heads/{escapedBranch}", token);
            using var response = await SendGitHubAsync(request, cancellation, deployment);
            var body = await response.Content.ReadAsStringAsync(cancellation);
            if (response.StatusCode == HttpStatusCode.NotFound)
                return (false, null, null);
            if (!response.IsSuccessStatusCode)
                return (false, null, RedactMessage(ExtractMessage(body) ?? $"GitHub returned HTTP {(int)response.StatusCode}.", token));
            using var json = JsonDocument.Parse(body);
            var sha = json.RootElement.TryGetProperty("object", out var obj) && obj.TryGetProperty("sha", out var shaEl)
                ? shaEl.GetString() : null;
            return (true, sha, null);
        }
        catch (Exception error) when (error is HttpRequestException or JsonException ||
            (error is OperationCanceledException && !cancellation.IsCancellationRequested))
        {
            return (false, null, RedactMessage($"Could not check remote branch: {error.Message}", token));
        }
    }

    public async Task<(bool Found, string? PrUrl, int? PrNumber, string? Error)> FindOpenPullRequest(
        string repoUrl, string headBranch, string baseBranch, string token, CancellationToken cancellation, bool deployment = false)
    {
        if (!TryParseOwnerRepo(repoUrl, out var owner, out var repo))
            return (false, null, null, "Invalid GitHub repository URL.");
        try
        {
            var headParam = Uri.EscapeDataString($"{owner}:{headBranch}");
            var baseParam = Uri.EscapeDataString(baseBranch);
            using var request = NewRequest(HttpMethod.Get,
                $"https://api.github.com/repos/{owner}/{repo}/pulls?state=open&head={headParam}&base={baseParam}", token);
            using var response = await SendGitHubAsync(request, cancellation, deployment);
            var body = await response.Content.ReadAsStringAsync(cancellation);
            if (!response.IsSuccessStatusCode)
                return (false, null, null, RedactMessage(ExtractMessage(body) ?? $"GitHub returned HTTP {(int)response.StatusCode}.", token));
            using var json = JsonDocument.Parse(body);
            if (json.RootElement.ValueKind == JsonValueKind.Array && json.RootElement.GetArrayLength() > 0)
            {
                var first = json.RootElement[0];
                var url = first.TryGetProperty("html_url", out var urlEl) ? urlEl.GetString() : null;
                var number = first.TryGetProperty("number", out var numEl) && numEl.TryGetInt32(out var n) ? n : (int?)null;
                return (true, url, number, null);
            }
            return (false, null, null, null);
        }
        catch (Exception error) when (error is HttpRequestException or JsonException ||
            (error is OperationCanceledException && !cancellation.IsCancellationRequested))
        {
            return (false, null, null, RedactMessage($"Could not query pull requests: {error.Message}", token));
        }
    }

    public async Task<(bool Success, string? PrUrl, int? PrNumber, string? HeadSha, bool Duplicate, string Message)>
        CreateDraftPullRequest(string repoUrl, string title, string headBranch, string baseBranch, string? prBody,
            string token, CancellationToken cancellation, bool draft = true, bool deployment = false)
    {
        if (!TryParseOwnerRepo(repoUrl, out var owner, out var repo))
            return (false, null, null, null, false, "Invalid GitHub repository URL.");

        var (exists, remoteSha, branchErr) = await VerifyRemoteBranch(repoUrl, headBranch, token, cancellation, deployment);
        if (branchErr is not null)
            return (false, null, null, null, false, branchErr);
        if (!exists)
            return (false, null, null, null, false,
                $"Branch '{headBranch}' does not exist on GitHub yet. Push the branch before creating a pull request.");

        var (duplicate, existingUrl, existingNumber, findErr) =
            await FindOpenPullRequest(repoUrl, headBranch, baseBranch, token, cancellation, deployment);
        if (findErr is not null)
            return (false, null, null, null, false, findErr);
        if (duplicate)
            return (false, existingUrl, existingNumber, remoteSha, true,
                $"An open pull request already exists for '{headBranch}' (#{existingNumber}): {existingUrl}");

        try
        {
            using var request = NewRequest(HttpMethod.Post, $"https://api.github.com/repos/{owner}/{repo}/pulls", token);
            var jsonPayload = JsonSerializer.Serialize(new Dictionary<string, object?>
            {
                ["title"] = title,
                ["head"] = headBranch,
                ["base"] = baseBranch,
                ["body"] = prBody ?? "",
                ["draft"] = draft
            }, FactoryJson.Options);
            request.Content = new StringContent(jsonPayload, Encoding.UTF8, "application/json");
            using var response = await SendGitHubAsync(request, cancellation, deployment);
            var body = await response.Content.ReadAsStringAsync(cancellation);
            if (!response.IsSuccessStatusCode)
            {
                var err = ExtractMessage(body) ?? $"GitHub returned HTTP {(int)response.StatusCode}.";
                return (false, null, null, null, false, RedactMessage($"Failed to create PR: {err}", token));
            }
            using var json = JsonDocument.Parse(body);
            var root = json.RootElement;
            var prUrl = root.TryGetProperty("html_url", out var u) ? u.GetString() : null;
            var prNumber = root.TryGetProperty("number", out var numEl) && numEl.TryGetInt32(out var n) ? n : (int?)null;
            var headSha = root.TryGetProperty("head", out var h) && h.TryGetProperty("sha", out var s) ? s.GetString() : remoteSha;
            var kindLabel = draft ? "Draft pull request" : "Pull request";
            return (true, prUrl, prNumber, headSha, false, $"{kindLabel} #{prNumber} created.");
        }
        catch (Exception error) when (error is HttpRequestException or JsonException ||
            (error is OperationCanceledException && !cancellation.IsCancellationRequested))
        {
            return (false, null, null, null, false, RedactMessage($"Failed to create Draft PR: {error.Message}", token));
        }
    }

    public async Task<(bool Found, bool Merged, string? MergeCommitSha, string? MergedBy, string? MergedAt, string? PrUrl, string? Error)>
        GetPullRequestStatus(string repoUrl, int prNumber, string token, CancellationToken cancellation, bool deployment = false)
    {
        if (!TryParseOwnerRepo(repoUrl, out var owner, out var repo))
            return (false, false, null, null, null, null, "Invalid GitHub repository URL.");
        try
        {
            using var request = NewRequest(HttpMethod.Get, $"https://api.github.com/repos/{owner}/{repo}/pulls/{prNumber}", token);
            using var response = await SendGitHubAsync(request, cancellation, deployment);
            var body = await response.Content.ReadAsStringAsync(cancellation);
            if (response.StatusCode == HttpStatusCode.NotFound)
                return (false, false, null, null, null, null, null);
            if (!response.IsSuccessStatusCode)
                return (false, false, null, null, null, null,
                    RedactMessage(ExtractMessage(body) ?? $"GitHub returned HTTP {(int)response.StatusCode}.", token));
            using var json = JsonDocument.Parse(body);
            var root = json.RootElement;
            var merged = root.TryGetProperty("merged", out var m) && m.ValueKind == JsonValueKind.True;
            var mergeSha = root.TryGetProperty("merge_commit_sha", out var mc) && mc.ValueKind == JsonValueKind.String ? mc.GetString() : null;
            var mergedAt = root.TryGetProperty("merged_at", out var ma) && ma.ValueKind == JsonValueKind.String ? ma.GetString() : null;
            var prUrl = root.TryGetProperty("html_url", out var u) && u.ValueKind == JsonValueKind.String ? u.GetString() : null;
            var mergedBy = root.TryGetProperty("merged_by", out var mb) && mb.ValueKind == JsonValueKind.Object &&
                mb.TryGetProperty("login", out var login) && login.ValueKind == JsonValueKind.String ? login.GetString() : null;
            return (true, merged, mergeSha, mergedBy, mergedAt, prUrl, null);
        }
        catch (Exception error) when (error is HttpRequestException or JsonException ||
            (error is OperationCanceledException && !cancellation.IsCancellationRequested))
        {
            return (false, false, null, null, null, null,
                RedactMessage($"Could not query pull request #{prNumber}: {error.Message}", token));
        }
    }

    public async Task<PullRequestConflictInfo> GetPullRequestConflictInfo(
        string repoUrl, int prNumber, string token, CancellationToken cancellation, bool deployment = false)
    {
        if (!TryParseOwnerRepo(repoUrl, out var owner, out var repo))
            return new(false, "invalid", false, false, null, null, null, null, null, null, "Invalid GitHub repository URL.");
        try
        {
            using var request = NewRequest(HttpMethod.Get, $"https://api.github.com/repos/{owner}/{repo}/pulls/{prNumber}", token);
            using var response = await SendGitHubAsync(request, cancellation, deployment);
            var body = await response.Content.ReadAsStringAsync(cancellation);
            if (response.StatusCode == HttpStatusCode.NotFound)
                return new(false, "not_found", false, false, null, null, null, null, null, null, null);
            if (!response.IsSuccessStatusCode)
                return new(false, "error", false, false, null, null, null, null, null, null,
                    RedactMessage(ExtractMessage(body) ?? $"GitHub returned HTTP {(int)response.StatusCode}.", token));

            using var json = JsonDocument.Parse(body);
            var root = json.RootElement;
            var state = root.TryGetProperty("state", out var st) ? st.GetString() ?? "" : "";
            var merged = root.TryGetProperty("merged", out var m) && m.ValueKind == JsonValueKind.True;
            var prUrl = root.TryGetProperty("html_url", out var u) && u.ValueKind == JsonValueKind.String ? u.GetString() : null;
            bool? mergeable = root.TryGetProperty("mergeable", out var mg) && mg.ValueKind is JsonValueKind.True or JsonValueKind.False
                ? mg.GetBoolean()
                : null;
            var mergeableState = root.TryGetProperty("mergeable_state", out var ms) && ms.ValueKind == JsonValueKind.String
                ? ms.GetString() ?? ""
                : "";

            var headSha = root.TryGetProperty("head", out var h) && h.TryGetProperty("sha", out var hs) ? hs.GetString() : null;
            var headRef = root.TryGetProperty("head", out var h2) && h2.TryGetProperty("ref", out var hr) ? hr.GetString() : null;
            var baseSha = root.TryGetProperty("base", out var b) && b.TryGetProperty("sha", out var bs) ? bs.GetString() : null;
            var baseRef = root.TryGetProperty("base", out var b2) && b2.TryGetProperty("ref", out var br) ? br.GetString() : null;

            string classification;
            if (merged) classification = "merged";
            else if (!string.Equals(state, "open", StringComparison.OrdinalIgnoreCase)) classification = "closed";
            else if (mergeable is null || string.Equals(mergeableState, "unknown", StringComparison.OrdinalIgnoreCase)) classification = "pending";
            else if (mergeable == false && string.Equals(mergeableState, "dirty", StringComparison.OrdinalIgnoreCase)) classification = "conflicted";
            else if (string.Equals(mergeableState, "unstable", StringComparison.OrdinalIgnoreCase) ||
                     string.Equals(mergeableState, "blocked", StringComparison.OrdinalIgnoreCase)) classification = "ci_or_policy";
            else classification = "clean";

            return new(true, classification, merged, string.Equals(state, "open", StringComparison.OrdinalIgnoreCase),
                headSha, baseSha, headRef, baseRef, prUrl, mergeableState, null);
        }
        catch (Exception error) when (error is HttpRequestException or JsonException ||
            (error is OperationCanceledException && !cancellation.IsCancellationRequested))
        {
            return new(false, "error", false, false, null, null, null, null, null, null,
                RedactMessage($"Could not query pull request #{prNumber}: {error.Message}", token));
        }
    }

    public async Task<(bool Success, string Message)> PostPullRequestComment(
        string repoUrl, int prNumber, string commentBody, string token, CancellationToken cancellation)
    {
        if (!TryParseOwnerRepo(repoUrl, out var owner, out var repo))
            return (false, "Invalid GitHub repository URL.");
        try
        {
            using var request = NewRequest(HttpMethod.Post,
                $"https://api.github.com/repos/{owner}/{repo}/issues/{prNumber}/comments", token);
            var jsonPayload = JsonSerializer.Serialize(new { body = commentBody }, FactoryJson.Options);
            request.Content = new StringContent(jsonPayload, Encoding.UTF8, "application/json");
            using var response = await _http.SendAsync(request, cancellation);
            var body = await response.Content.ReadAsStringAsync(cancellation);
            if (!response.IsSuccessStatusCode)
            {
                var err = ExtractMessage(body) ?? $"GitHub returned HTTP {(int)response.StatusCode}.";
                return (false, RedactMessage($"Failed to post PR comment: {err}", token));
            }
            return (true, $"Posted review comment on PR #{prNumber}.");
        }
        catch (Exception error) when (error is HttpRequestException or JsonException ||
            (error is OperationCanceledException && !cancellation.IsCancellationRequested))
        {
            return (false, RedactMessage($"Could not post PR comment on #{prNumber}: {error.Message}", token));
        }
    }

    public async Task<(bool Merged, string? MergeSha, string Message)> MergePullRequest(
        string repoUrl, int prNumber, string expectedHeadSha, string commitTitle, string token, CancellationToken cancellation, bool deployment = false)
    {
        if (!TryParseOwnerRepo(repoUrl, out var owner, out var repo))
            return (false, null, "Invalid GitHub repository URL.");
        try
        {
            using var request = NewRequest(HttpMethod.Put,
                $"https://api.github.com/repos/{owner}/{repo}/pulls/{prNumber}/merge", token);
            var jsonPayload = JsonSerializer.Serialize(new
            {
                commit_title = commitTitle,
                sha = expectedHeadSha,
                merge_method = "squash"
            }, FactoryJson.Options);
            request.Content = new StringContent(jsonPayload, Encoding.UTF8, "application/json");
            using var response = await SendGitHubAsync(request, cancellation, deployment);
            var body = await response.Content.ReadAsStringAsync(cancellation);
            if (!response.IsSuccessStatusCode)
            {
                var err = ExtractMessage(body) ?? $"GitHub returned HTTP {(int)response.StatusCode}.";
                return (false, null, RedactMessage($"Could not merge PR #{prNumber}: {err}", token));
            }
            using var json = JsonDocument.Parse(body);
            var merged = json.RootElement.TryGetProperty("merged", out var m) && m.ValueKind == JsonValueKind.True;
            var sha = json.RootElement.TryGetProperty("sha", out var s) ? s.GetString() : null;
            var msg = json.RootElement.TryGetProperty("message", out var msgEl) ? msgEl.GetString() : null;
            return (merged, sha, msg ?? $"Merged PR #{prNumber}.");
        }
        catch (Exception error) when (error is HttpRequestException or JsonException ||
            (error is OperationCanceledException && !cancellation.IsCancellationRequested))
        {
            return (false, null, RedactMessage($"Could not merge PR #{prNumber}: {error.Message}", token));
        }
    }

    public sealed record GitCommitSummary(string Sha, string Message, string? Author, string? Date);
    public sealed record GitChangedFileSummary(string Filename, string Status, int Additions, int Deletions, string? Patch);
    public sealed record GitCompareResult(bool Found, string? Status, int AheadBy, int BehindBy,
        string? MergeBaseSha, GitCommitSummary[] Commits, GitChangedFileSummary[] Files, string? Error);

    public async Task<GitCompareResult> CompareCommits(
        string repoUrl, string baseRef, string headRef, string? token, CancellationToken cancellation, bool deployment = false)
    {
        if (!TryParseOwnerRepo(repoUrl, out var owner, out var repo))
            return new(false, null, 0, 0, null, [], [], "Invalid GitHub repository URL.");
        try
        {
            var spec = $"{Uri.EscapeDataString(baseRef)}...{Uri.EscapeDataString(headRef)}";
            using var request = NewRequest(HttpMethod.Get,
                $"https://api.github.com/repos/{owner}/{repo}/compare/{spec}", token);
            using var response = await SendGitHubAsync(request, cancellation, deployment);
            var body = await response.Content.ReadAsStringAsync(cancellation);
            if (response.StatusCode == HttpStatusCode.NotFound)
                return new(false, "not_found", 0, 0, null, [], [], "Base or head ref not found on GitHub.");
            if (!response.IsSuccessStatusCode)
                return new(false, "error", 0, 0, null, [], [],
                    RedactMessage(ExtractMessage(body) ?? $"GitHub returned HTTP {(int)response.StatusCode}.", token));

            using var json = JsonDocument.Parse(body);
            var root = json.RootElement;
            var status = root.TryGetProperty("status", out var st) ? st.GetString() : null;
            var aheadBy = root.TryGetProperty("ahead_by", out var ab) && ab.TryGetInt32(out var a) ? a : 0;
            var behindBy = root.TryGetProperty("behind_by", out var bb) && bb.TryGetInt32(out var b) ? b : 0;
            string? mergeBaseSha = null;
            if (root.TryGetProperty("merge_base_commit", out var mb) && mb.TryGetProperty("sha", out var mbs))
                mergeBaseSha = mbs.GetString();

            var commits = new List<GitCommitSummary>();
            if (root.TryGetProperty("commits", out var commitsEl) && commitsEl.ValueKind == JsonValueKind.Array)
            {
                foreach (var c in commitsEl.EnumerateArray())
                {
                    var sha = c.TryGetProperty("sha", out var s) ? s.GetString() ?? "" : "";
                    var commitObj = c.TryGetProperty("commit", out var co) ? co : default;
                    var msg = commitObj.ValueKind == JsonValueKind.Object && commitObj.TryGetProperty("message", out var m)
                        ? m.GetString() ?? "" : "";
                    string? author = null, date = null;
                    if (commitObj.ValueKind == JsonValueKind.Object && commitObj.TryGetProperty("author", out var au) &&
                        au.ValueKind == JsonValueKind.Object)
                    {
                        author = au.TryGetProperty("name", out var an) ? an.GetString() : null;
                        date = au.TryGetProperty("date", out var ad) ? ad.GetString() : null;
                    }
                    if (!string.IsNullOrEmpty(sha))
                        commits.Add(new(sha, msg, author, date));
                }
            }

            var files = new List<GitChangedFileSummary>();
            if (root.TryGetProperty("files", out var filesEl) && filesEl.ValueKind == JsonValueKind.Array)
            {
                foreach (var f in filesEl.EnumerateArray())
                {
                    var filename = f.TryGetProperty("filename", out var fn) ? fn.GetString() ?? "" : "";
                    var fStatus = f.TryGetProperty("status", out var fst) ? fst.GetString() ?? "modified" : "modified";
                    var adds = f.TryGetProperty("additions", out var ad) && ad.TryGetInt32(out var ai) ? ai : 0;
                    var dels = f.TryGetProperty("deletions", out var de) && de.TryGetInt32(out var di) ? di : 0;
                    var patch = f.TryGetProperty("patch", out var p) ? p.GetString() : null;
                    if (patch is { Length: > 4000 })
                        patch = patch[..4000] + "\n... [patch truncated]";
                    if (!string.IsNullOrEmpty(filename))
                        files.Add(new(filename, fStatus, adds, dels, patch));
                }
            }

            return new(true, status, aheadBy, behindBy, mergeBaseSha, commits.ToArray(), files.ToArray(), null);
        }
        catch (Exception error) when (error is HttpRequestException or JsonException ||
            (error is OperationCanceledException && !cancellation.IsCancellationRequested))
        {
            return new(false, "error", 0, 0, null, [], [], RedactMessage($"GitHub compare failed: {error.Message}", token));
        }
    }

    // ------------------------------------------------------------------
    // Requirement Synchronization GitHub API Helpers
    // ------------------------------------------------------------------

    public async Task<(bool Success, GitHubTreeEntry[] Entries, string? Error, bool RateLimited)> GetTreeRecursiveAsync(
        string owner, string repo, string treeSha, string? token, CancellationToken ct)
    {
        try
        {
            using var request = NewRequest(HttpMethod.Get,
                $"https://api.github.com/repos/{Uri.EscapeDataString(owner)}/{Uri.EscapeDataString(repo)}/git/trees/{Uri.EscapeDataString(treeSha)}?recursive=1",
                token);
            using var response = await _http.SendAsync(request, ct);
            var body = await response.Content.ReadAsStringAsync(ct);
            var rateLimited = response.StatusCode == (HttpStatusCode)429 ||
                (response.StatusCode == HttpStatusCode.Forbidden && body.Contains("rate limit", StringComparison.OrdinalIgnoreCase));
            if (!response.IsSuccessStatusCode)
                return (false, [], RedactMessage(ExtractMessage(body) ?? $"GitHub returned HTTP {(int)response.StatusCode}.", token), rateLimited);

            using var doc = JsonDocument.Parse(body);
            var list = new List<GitHubTreeEntry>();
            if (doc.RootElement.TryGetProperty("tree", out var treeEl) && treeEl.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in treeEl.EnumerateArray())
                {
                    var path = item.TryGetProperty("path", out var p) ? p.GetString() ?? "" : "";
                    var type = item.TryGetProperty("type", out var t) ? t.GetString() ?? "" : "";
                    var sha = item.TryGetProperty("sha", out var s) ? s.GetString() ?? "" : "";
                    var size = item.TryGetProperty("size", out var sz) && sz.TryGetInt64(out var szv) ? szv : 0;
                    var mode = item.TryGetProperty("mode", out var md) ? md.GetString() : null;
                    if (!string.IsNullOrEmpty(path))
                        list.Add(new(path, type, sha, size, mode));
                }
            }
            return (true, list.ToArray(), null, false);
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException ||
            (ex is OperationCanceledException && !ct.IsCancellationRequested))
        {
            return (false, [], RedactMessage($"GitHub tree query failed: {ex.Message}", token), false);
        }
    }

    public async Task<(bool Found, string? Content, string? Error)> GetFileContentAsync(
        string owner, string repo, string path, string gitRef, string? token, CancellationToken ct, bool deployment = false)
    {
        try
        {
            var escapedPath = string.Join("/", path.Split('/').Select(Uri.EscapeDataString));
            using var request = NewRequest(HttpMethod.Get,
                $"https://api.github.com/repos/{Uri.EscapeDataString(owner)}/{Uri.EscapeDataString(repo)}/contents/{escapedPath}?ref={Uri.EscapeDataString(gitRef)}",
                token);
            using var response = await SendGitHubAsync(request, ct, deployment);
            var body = await response.Content.ReadAsStringAsync(ct);
            if (response.StatusCode == HttpStatusCode.NotFound)
                return (false, null, null);
            if (!response.IsSuccessStatusCode)
                return (false, null, RedactMessage(ExtractMessage(body) ?? $"GitHub returned HTTP {(int)response.StatusCode}.", token));

            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.TryGetProperty("content", out var contentEl) && contentEl.ValueKind == JsonValueKind.String)
            {
                var encoding = doc.RootElement.TryGetProperty("encoding", out var encEl) ? encEl.GetString() : "base64";
                var raw = contentEl.GetString() ?? "";
                if (string.Equals(encoding, "base64", StringComparison.OrdinalIgnoreCase))
                {
                    var cleaned = raw.Replace("\n", "", StringComparison.Ordinal).Replace("\r", "", StringComparison.Ordinal);
                    return (true, Encoding.UTF8.GetString(Convert.FromBase64String(cleaned)), null);
                }
                return (true, raw, null);
            }
            return (false, null, "File content missing from GitHub response.");
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or FormatException ||
            (ex is OperationCanceledException && !ct.IsCancellationRequested))
        {
            return (false, null, RedactMessage($"GitHub file fetch failed: {ex.Message}", token));
        }
    }

    public async Task<GitHubCommitProvenance> GetLatestFileCommitProvenanceAsync(
        string owner, string repo, string branch, string path, string? token, CancellationToken ct)
    {
        try
        {
            var url = $"https://api.github.com/repos/{Uri.EscapeDataString(owner)}/{Uri.EscapeDataString(repo)}/commits?sha={Uri.EscapeDataString(branch)}&path={Uri.EscapeDataString(path)}&per_page=1";
            using var request = NewRequest(HttpMethod.Get, url, token);
            using var response = await _http.SendAsync(request, ct);
            var body = await response.Content.ReadAsStringAsync(ct);
            if (!response.IsSuccessStatusCode)
                return new(false, "", null, null, null, null, false, null, null, null,
                    RedactMessage(ExtractMessage(body) ?? $"GitHub returned HTTP {(int)response.StatusCode}.", token));

            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.ValueKind != JsonValueKind.Array || doc.RootElement.GetArrayLength() == 0)
                return new(false, "", null, null, null, null, false, null, null, null, "No commits found for requirement file.");

            var c = doc.RootElement[0];
            var sha = c.TryGetProperty("sha", out var s) ? s.GetString() ?? "" : "";
            var htmlUrl = c.TryGetProperty("html_url", out var hu) ? hu.GetString() : null;
            var authorLogin = c.TryGetProperty("author", out var al) && al.ValueKind == JsonValueKind.Object && al.TryGetProperty("login", out var aln)
                ? aln.GetString() : null;
            var committerLogin = c.TryGetProperty("committer", out var cl) && cl.ValueKind == JsonValueKind.Object && cl.TryGetProperty("login", out var cln)
                ? cln.GetString() : null;

            string? commitAuthorName = null, commitAuthorEmail = null, committedAt = null, sigReason = null;
            bool verified = false;
            if (c.TryGetProperty("commit", out var commitObj) && commitObj.ValueKind == JsonValueKind.Object)
            {
                if (commitObj.TryGetProperty("author", out var ca) && ca.ValueKind == JsonValueKind.Object)
                {
                    commitAuthorName = ca.TryGetProperty("name", out var can) ? can.GetString() : null;
                    commitAuthorEmail = ca.TryGetProperty("email", out var cae) ? cae.GetString() : null;
                }
                if (commitObj.TryGetProperty("committer", out var cc) && cc.ValueKind == JsonValueKind.Object)
                    committedAt = cc.TryGetProperty("date", out var cd) ? cd.GetString() : null;
                if (commitObj.TryGetProperty("verification", out var ver) && ver.ValueKind == JsonValueKind.Object)
                {
                    verified = ver.TryGetProperty("verified", out var vv) && vv.ValueKind == JsonValueKind.True;
                    sigReason = ver.TryGetProperty("reason", out var vr) ? vr.GetString() : null;
                }
            }

            return new(true, sha, authorLogin, committerLogin, commitAuthorName, commitAuthorEmail,
                verified, sigReason, htmlUrl, committedAt);
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException ||
            (ex is OperationCanceledException && !ct.IsCancellationRequested))
        {
            return new(false, "", null, null, null, null, false, null, null, null,
                RedactMessage($"GitHub commit provenance lookup failed: {ex.Message}", token));
        }
    }

    public async Task<(bool Success, byte[]? Bytes, string? BlobSha, string? Error)> GetRawFileBytesAsync(
        string owner, string repo, string path, string gitRef, string? token, CancellationToken ct)
    {
        try
        {
            var escapedPath = string.Join("/", path.Split('/').Select(Uri.EscapeDataString));
            using var request = NewRequest(HttpMethod.Get,
                $"https://api.github.com/repos/{Uri.EscapeDataString(owner)}/{Uri.EscapeDataString(repo)}/contents/{escapedPath}?ref={Uri.EscapeDataString(gitRef)}",
                token);
            using var response = await _http.SendAsync(request, ct);
            var body = await response.Content.ReadAsStringAsync(ct);
            if (response.StatusCode == HttpStatusCode.NotFound)
                return (false, null, null, $"File '{path}' not found at ref '{gitRef}'.");
            if (!response.IsSuccessStatusCode)
                return (false, null, null, RedactMessage(ExtractMessage(body) ?? $"GitHub returned HTTP {(int)response.StatusCode}.", token));

            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;
            if (root.TryGetProperty("type", out var typeEl) && typeEl.ValueKind == JsonValueKind.String)
            {
                var entryType = typeEl.GetString();
                if (!string.Equals(entryType, "file", StringComparison.OrdinalIgnoreCase))
                    return (false, null, null, $"Entry '{path}' has type '{entryType}'; symlinks, submodules, and directories are forbidden.");
            }
            if (root.TryGetProperty("size", out var sizeEl) && sizeEl.TryGetInt64(out var declaredSize) &&
                declaredSize > 16L * 1024 * 1024)
            {
                return (false, null, null, $"File '{path}' declared size ({declaredSize} bytes) exceeds 16 MiB fetch cap.");
            }
            var sha = root.TryGetProperty("sha", out var sEl) ? sEl.GetString() : null;
            if (!string.IsNullOrEmpty(sha))
            {
                using var blobReq = NewRequest(HttpMethod.Get,
                    $"https://api.github.com/repos/{Uri.EscapeDataString(owner)}/{Uri.EscapeDataString(repo)}/git/blobs/{Uri.EscapeDataString(sha)}",
                    token);
                using var blobResp = await _http.SendAsync(blobReq, ct);
                var blobBody = await blobResp.Content.ReadAsStringAsync(ct);
                if (blobResp.IsSuccessStatusCode)
                {
                    using var blobDoc = JsonDocument.Parse(blobBody);
                    if (blobDoc.RootElement.TryGetProperty("content", out var bContent) && bContent.ValueKind == JsonValueKind.String)
                    {
                        var rawB64 = (bContent.GetString() ?? "").Replace("\n", "", StringComparison.Ordinal).Replace("\r", "", StringComparison.Ordinal);
                        return (true, Convert.FromBase64String(rawB64), sha, null);
                    }
                }
            }

            if (root.TryGetProperty("content", out var contentEl) && contentEl.ValueKind == JsonValueKind.String)
            {
                var cleaned = (contentEl.GetString() ?? "").Replace("\n", "", StringComparison.Ordinal).Replace("\r", "", StringComparison.Ordinal);
                return (true, Convert.FromBase64String(cleaned), sha, null);
            }

            return (false, null, sha, "File bytes missing from GitHub response.");
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or FormatException ||
            (ex is OperationCanceledException && !ct.IsCancellationRequested))
        {
            return (false, null, null, RedactMessage($"GitHub raw file fetch failed: {ex.Message}", token));
        }
    }

    public async Task<GitHubCommitProvenance> GetMergedPrProvenanceAsync(
        string owner, string repo, string branch, string path, string? fileBlobShaOnBranch, string? token, CancellationToken ct)
    {
        var baseCommit = await GetLatestFileCommitProvenanceAsync(owner, repo, branch, path, token, ct);
        if (!baseCommit.Found || string.IsNullOrWhiteSpace(baseCommit.Sha))
            return baseCommit;

        try
        {
            long? repoId = null;
            using (var repoReq = NewRequest(HttpMethod.Get, $"https://api.github.com/repos/{Uri.EscapeDataString(owner)}/{Uri.EscapeDataString(repo)}", token))
            using (var repoResp = await _http.SendAsync(repoReq, ct))
            {
                if (!repoResp.IsSuccessStatusCode)
                    return baseCommit with { Error = $"Failed querying repository metadata: HTTP {(int)repoResp.StatusCode}." };
                using var rDoc = JsonDocument.Parse(await repoResp.Content.ReadAsStringAsync(ct));
                if (rDoc.RootElement.TryGetProperty("id", out var idEl) && idEl.TryGetInt64(out var rid))
                    repoId = rid;
            }

            // Inspect merge commit parents
            string? parentSha = null;
            int parentCount = 0;
            using (var commitReq = NewRequest(HttpMethod.Get,
                $"https://api.github.com/repos/{Uri.EscapeDataString(owner)}/{Uri.EscapeDataString(repo)}/commits/{Uri.EscapeDataString(baseCommit.Sha)}", token))
            using (var commitResp = await _http.SendAsync(commitReq, ct))
            {
                if (!commitResp.IsSuccessStatusCode)
                    return baseCommit with { RepositoryId = repoId, Error = $"Failed inspecting commit {baseCommit.Sha}: HTTP {(int)commitResp.StatusCode}." };
                using var cDoc = JsonDocument.Parse(await commitResp.Content.ReadAsStringAsync(ct));
                if (cDoc.RootElement.TryGetProperty("parents", out var parentsEl) && parentsEl.ValueKind == JsonValueKind.Array)
                {
                    parentCount = parentsEl.GetArrayLength();
                    if (parentCount > 0 && parentsEl[0].TryGetProperty("sha", out var ps))
                        parentSha = ps.GetString();
                }
            }

            // Check whether file was absent in merge parent commit
            bool? absentInParent = null;
            if (!string.IsNullOrWhiteSpace(parentSha))
            {
                var escapedPath = string.Join("/", path.Split('/').Select(Uri.EscapeDataString));
                using var parentFileReq = NewRequest(HttpMethod.Get,
                    $"https://api.github.com/repos/{Uri.EscapeDataString(owner)}/{Uri.EscapeDataString(repo)}/contents/{escapedPath}?ref={Uri.EscapeDataString(parentSha)}", token);
                using var parentFileResp = await _http.SendAsync(parentFileReq, ct);
                absentInParent = parentFileResp.StatusCode == HttpStatusCode.NotFound;
            }

            // Lookup associated PRs for this commit
            int? prNumber = null;
            using (var pullsReq = NewRequest(HttpMethod.Get,
                $"https://api.github.com/repos/{Uri.EscapeDataString(owner)}/{Uri.EscapeDataString(repo)}/commits/{Uri.EscapeDataString(baseCommit.Sha)}/pulls", token))
            using (var pullsResp = await _http.SendAsync(pullsReq, ct))
            {
                if (pullsResp.IsSuccessStatusCode)
                {
                    using var pArr = JsonDocument.Parse(await pullsResp.Content.ReadAsStringAsync(ct));
                    if (pArr.RootElement.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var prEl in pArr.RootElement.EnumerateArray())
                        {
                            var mcSha = prEl.TryGetProperty("merge_commit_sha", out var mcEl) ? mcEl.GetString() : null;
                            var baseRef = prEl.TryGetProperty("base", out var bEl) && bEl.TryGetProperty("ref", out var brEl) ? brEl.GetString() : null;
                            if (string.Equals(mcSha, baseCommit.Sha, StringComparison.OrdinalIgnoreCase) &&
                                string.Equals(baseRef, branch, StringComparison.Ordinal))
                            {
                                prNumber = prEl.TryGetProperty("number", out var numEl) && numEl.TryGetInt32(out var pn) ? pn : null;
                                break;
                            }
                        }
                    }
                }
            }

            if (!prNumber.HasValue)
            {
                return baseCommit with
                {
                    RepositoryId = repoId,
                    MergeCommitSha = baseCommit.Sha,
                    MergeCommitParentCount = parentCount,
                    FileBlobSha = fileBlobShaOnBranch,
                    FileAbsentInMergeParent = absentInParent
                };
            }

            bool prMerged = false;
            string? prBaseRef = null, mergeSha = null, prUserLogin = null, mergedByLogin = null, prHeadSha = null;
            long? baseRepoId = null, headRepoId = null, prUserId = null, mergedById = null;
            using (var prReq = NewRequest(HttpMethod.Get,
                $"https://api.github.com/repos/{Uri.EscapeDataString(owner)}/{Uri.EscapeDataString(repo)}/pulls/{prNumber.Value}", token))
            using (var prResp = await _http.SendAsync(prReq, ct))
            {
                if (!prResp.IsSuccessStatusCode)
                    return baseCommit with { RepositoryId = repoId, PullRequestNumber = prNumber, Error = $"Failed inspecting PR #{prNumber}: HTTP {(int)prResp.StatusCode}." };
                using var prDoc = JsonDocument.Parse(await prResp.Content.ReadAsStringAsync(ct));
                var prRoot = prDoc.RootElement;
                prMerged = prRoot.TryGetProperty("merged", out var mEl) && mEl.ValueKind == JsonValueKind.True;
                mergeSha = prRoot.TryGetProperty("merge_commit_sha", out var mcsEl) ? mcsEl.GetString() : null;
                if (prRoot.TryGetProperty("base", out var bObj))
                {
                    prBaseRef = bObj.TryGetProperty("ref", out var r) ? r.GetString() : null;
                    if (bObj.TryGetProperty("repo", out var brObj) && brObj.TryGetProperty("id", out var brid) && brid.TryGetInt64(out var brIdVal))
                        baseRepoId = brIdVal;
                }
                if (prRoot.TryGetProperty("head", out var hObj))
                {
                    prHeadSha = hObj.TryGetProperty("sha", out var hs) ? hs.GetString() : null;
                    if (hObj.TryGetProperty("repo", out var hrObj) && hrObj.ValueKind == JsonValueKind.Object &&
                        hrObj.TryGetProperty("id", out var hrid) && hrid.TryGetInt64(out var hrIdVal))
                        headRepoId = hrIdVal;
                }
                if (prRoot.TryGetProperty("user", out var uObj) && uObj.ValueKind == JsonValueKind.Object)
                {
                    prUserLogin = uObj.TryGetProperty("login", out var ul) ? ul.GetString() : null;
                    if (uObj.TryGetProperty("id", out var uid) && uid.TryGetInt64(out var uidVal))
                        prUserId = uidVal;
                }
                if (prRoot.TryGetProperty("merged_by", out var mbObj) && mbObj.ValueKind == JsonValueKind.Object)
                {
                    mergedByLogin = mbObj.TryGetProperty("login", out var mbl) ? mbl.GetString() : null;
                    if (mbObj.TryGetProperty("id", out var mbid) && mbid.TryGetInt64(out var mbIdVal))
                        mergedById = mbIdVal;
                }
            }

            int changedFileCount = 0;
            string? prFileStatus = null;
            string? prFileBlobSha = null;
            using (var filesReq = NewRequest(HttpMethod.Get,
                $"https://api.github.com/repos/{Uri.EscapeDataString(owner)}/{Uri.EscapeDataString(repo)}/pulls/{prNumber.Value}/files?per_page=10", token))
            using (var filesResp = await _http.SendAsync(filesReq, ct))
            {
                if (filesResp.IsSuccessStatusCode)
                {
                    using var fDoc = JsonDocument.Parse(await filesResp.Content.ReadAsStringAsync(ct));
                    if (fDoc.RootElement.ValueKind == JsonValueKind.Array)
                    {
                        changedFileCount = fDoc.RootElement.GetArrayLength();
                        foreach (var f in fDoc.RootElement.EnumerateArray())
                        {
                            var fn = f.TryGetProperty("filename", out var fnEl) ? fnEl.GetString() : null;
                            if (string.Equals(fn, path, StringComparison.Ordinal))
                            {
                                prFileStatus = f.TryGetProperty("status", out var stEl) ? stEl.GetString() : null;
                                prFileBlobSha = f.TryGetProperty("sha", out var shEl) ? shEl.GetString() : null;
                            }
                        }
                    }
                }
            }

            return baseCommit with
            {
                RepositoryId = repoId,
                PullRequestNumber = prNumber,
                PullRequestMerged = prMerged,
                PullRequestBaseRef = prBaseRef,
                PullRequestBaseRepoId = baseRepoId,
                PullRequestHeadRepoId = headRepoId,
                PullRequestUserId = prUserId,
                PullRequestUserLogin = prUserLogin,
                MergedById = mergedById,
                MergedByLogin = mergedByLogin,
                MergeCommitSha = mergeSha ?? baseCommit.Sha,
                MergeCommitParentCount = parentCount,
                FileBlobSha = fileBlobShaOnBranch,
                PullRequestChangedFileCount = changedFileCount,
                PullRequestFileStatus = prFileStatus,
                FileAbsentInMergeParent = absentInParent,
                PullRequestHeadFileBlobSha = prFileBlobSha
            };
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException ||
            (ex is OperationCanceledException && !ct.IsCancellationRequested))
        {
            return baseCommit with { Error = RedactMessage($"GitHub merged PR provenance lookup failed: {ex.Message}", token) };
        }
    }

    public static bool TryParseOwnerRepo(string url, out string owner, out string repo)
    {
        var match = RepoUrlPattern().Match(url ?? "");
        if (!match.Success)
        {
            owner = "";
            repo = "";
            return false;
        }
        owner = match.Groups[1].Value;
        repo = match.Groups[2].Value;
        return true;
    }

    private HttpRequestMessage NewRequest(HttpMethod method, string url, string? token)
    {
        var targetUrl = url;
        if (_loopbackApiOverride is not null &&
            url.StartsWith("https://api.github.com/", StringComparison.OrdinalIgnoreCase))
        {
            targetUrl = _loopbackApiOverride + url["https://api.github.com".Length..];
        }
        else if (_loopbackApiOverride is not null &&
                 string.Equals(url, "https://api.github.com", StringComparison.OrdinalIgnoreCase))
        {
            targetUrl = _loopbackApiOverride;
        }
        var request = new HttpRequestMessage(method, targetUrl);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
        request.Headers.UserAgent.ParseAdd("FactoryCentral/2.0");
        request.Headers.Add("X-GitHub-Api-Version", "2022-11-28");
        if (!string.IsNullOrEmpty(token))
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return request;
    }

    public async Task<(bool Exists, long? Id, string? CanonicalUrl, string? DefaultBranch, bool IsPrivate, string? HeadSha, string? Error)> GetRepositoryInfoAsync(
        string owner, string repo, string? token, CancellationToken ct)
    {
        try
        {
            using var req = NewRequest(HttpMethod.Get,
                $"https://api.github.com/repos/{Uri.EscapeDataString(owner)}/{Uri.EscapeDataString(repo)}", token);
            using var resp = await _http.SendAsync(req, ct);
            if (resp.StatusCode == HttpStatusCode.NotFound)
                return (false, null, null, null, false, null, $"GitHub repository '{owner}/{repo}' not found.");
            var body = await resp.Content.ReadAsStringAsync(ct);
            if (!resp.IsSuccessStatusCode)
                return (false, null, null, null, false, null, ExtractMessage(body) ?? $"GitHub returned HTTP {(int)resp.StatusCode}.");

            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;
            long? id = root.TryGetProperty("id", out var idEl) && idEl.TryGetInt64(out var v) ? v : null;
            var htmlUrl = root.TryGetProperty("html_url", out var hEl) ? hEl.GetString() : $"https://github.com/{owner}/{repo}";
            var defBranch = root.TryGetProperty("default_branch", out var dbEl) ? dbEl.GetString() : "main";
            var isPrivate = root.TryGetProperty("private", out var prEl) && prEl.ValueKind == JsonValueKind.True;

            string? headSha = null;
            if (!string.IsNullOrWhiteSpace(defBranch))
            {
                var br = await VerifyRemoteBranch($"https://github.com/{owner}/{repo}", defBranch, token, ct);
                headSha = br.HeadSha;
            }
            return (true, id, htmlUrl, defBranch, isPrivate, headSha, null);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException or IOException)
        {
            return (false, null, null, null, false, null, RedactMessage($"GitHub repository lookup failed: {ex.Message}", token));
        }
    }

    public async Task<(bool Success, long? Id, string? CanonicalUrl, string? DefaultBranch, string? HeadSha, bool AmbiguousNetworkFailure, string? Error)> CreateRepositoryAsync(
        string owner, string repo, bool isPrivate, bool autoInitReadme, string? description, string token, CancellationToken ct)
    {
        try
        {
            string? authLogin = null;
            using (var meReq = NewRequest(HttpMethod.Get, "https://api.github.com/user", token))
            using (var meResp = await _http.SendAsync(meReq, ct))
            {
                if (meResp.IsSuccessStatusCode)
                {
                    using var meDoc = JsonDocument.Parse(await meResp.Content.ReadAsStringAsync(ct));
                    authLogin = meDoc.RootElement.TryGetProperty("login", out var lEl) ? lEl.GetString() : null;
                }
            }

            var endpoint = string.Equals(authLogin, owner, StringComparison.OrdinalIgnoreCase) || string.IsNullOrWhiteSpace(authLogin)
                ? "https://api.github.com/user/repos"
                : $"https://api.github.com/orgs/{Uri.EscapeDataString(owner)}/repos";

            using var req = NewRequest(HttpMethod.Post, endpoint, token);
            req.Content = JsonBody(new
            {
                name = repo,
                @private = isPrivate,
                auto_init = autoInitReadme,
                description = description ?? "Managed by Factory Central"
            });

            using var resp = await _http.SendAsync(req, ct);
            var body = await resp.Content.ReadAsStringAsync(ct);
            if (!resp.IsSuccessStatusCode)
                return (false, null, null, null, null, false, ExtractMessage(body) ?? $"GitHub repo creation failed (HTTP {(int)resp.StatusCode}).");

            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;
            long? id = root.TryGetProperty("id", out var idEl) && idEl.TryGetInt64(out var v) ? v : null;
            var htmlUrl = root.TryGetProperty("html_url", out var hEl) ? hEl.GetString() : $"https://github.com/{owner}/{repo}";
            var defBranch = root.TryGetProperty("default_branch", out var dbEl) ? dbEl.GetString() : "main";
            string? headSha = null;
            if (!string.IsNullOrWhiteSpace(defBranch))
            {
                var br = await VerifyRemoteBranch($"https://github.com/{owner}/{repo}", defBranch, token, ct);
                headSha = br.HeadSha;
            }
            return (true, id, htmlUrl, defBranch, headSha, false, null);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or IOException)
        {
            return (false, null, null, null, null, true, RedactMessage($"Ambiguous GitHub create response: {ex.Message}", token));
        }
    }

    public async Task<(bool Success, string? RefSha, string? Error)> CreateBranchRefAsync(
        string owner, string repo, string branchName, string fromSha, string token, CancellationToken ct, bool deployment = false)
    {
        try
        {
            using var req = NewRequest(HttpMethod.Post,
                $"https://api.github.com/repos/{Uri.EscapeDataString(owner)}/{Uri.EscapeDataString(repo)}/git/refs", token);
            req.Content = JsonBody(new { @ref = $"refs/heads/{branchName}", sha = fromSha });
            using var resp = await SendGitHubAsync(req, ct, deployment);
            var body = await resp.Content.ReadAsStringAsync(ct);
            if (!resp.IsSuccessStatusCode)
                return (false, null, ExtractMessage(body) ?? $"Failed creating branch '{branchName}' (HTTP {(int)resp.StatusCode}).");
            return (true, fromSha, null);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or IOException)
        {
            return (false, null, RedactMessage($"GitHub branch create failed: {ex.Message}", token));
        }
    }

    public async Task<(bool Success, string? CommitSha, string? BlobSha, string? Error)> PutFileContentAsync(
        string owner, string repo, string path, byte[] rawBytes, string message, string branch, string? existingBlobSha, string token, CancellationToken ct)
    {
        try
        {
            var escapedPath = string.Join("/", path.Split('/').Select(Uri.EscapeDataString));
            using var req = NewRequest(HttpMethod.Put,
                $"https://api.github.com/repos/{Uri.EscapeDataString(owner)}/{Uri.EscapeDataString(repo)}/contents/{escapedPath}", token);
            object bodyObj = existingBlobSha is not null
                ? new { message, content = Convert.ToBase64String(rawBytes), branch, sha = existingBlobSha }
                : new { message, content = Convert.ToBase64String(rawBytes), branch };
            req.Content = JsonBody(bodyObj);
            using var resp = await _http.SendAsync(req, ct);
            var respBody = await resp.Content.ReadAsStringAsync(ct);
            if (!resp.IsSuccessStatusCode)
                return (false, null, null, ExtractMessage(respBody) ?? $"GitHub file commit failed (HTTP {(int)resp.StatusCode}).");

            using var doc = JsonDocument.Parse(respBody);
            var commitSha = doc.RootElement.TryGetProperty("commit", out var cEl) && cEl.TryGetProperty("sha", out var cs) ? cs.GetString() : null;
            var blobSha = doc.RootElement.TryGetProperty("content", out var ctEl) && ctEl.TryGetProperty("sha", out var bs) ? bs.GetString() : null;
            return (true, commitSha, blobSha, null);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or IOException)
        {
            return (false, null, null, RedactMessage($"GitHub file PUT failed: {ex.Message}", token));
        }
    }

    public async Task<(bool AllPassed, bool AnyPending, string Summary)> GetPullRequestChecksAsync(
        string owner, string repo, string headSha, string? token, CancellationToken ct, bool deployment = false)
    {
        try
        {
            using var req = NewRequest(HttpMethod.Get,
                $"https://api.github.com/repos/{Uri.EscapeDataString(owner)}/{Uri.EscapeDataString(repo)}/commits/{Uri.EscapeDataString(headSha)}/check-runs", token);
            using var resp = await SendGitHubAsync(req, ct, deployment);
            if (!resp.IsSuccessStatusCode)
                return (false, true, $"Check runs query returned HTTP {(int)resp.StatusCode}.");

            using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct));
            if (!doc.RootElement.TryGetProperty("check_runs", out var runs) || runs.ValueKind != JsonValueKind.Array || runs.GetArrayLength() == 0)
                return (true, false, "No check-runs reported.");

            bool anyPending = false;
            var failed = new List<string>();
            int passed = 0;
            foreach (var r in runs.EnumerateArray())
            {
                var name = r.TryGetProperty("name", out var nEl) ? nEl.GetString() ?? "check" : "check";
                var status = r.TryGetProperty("status", out var sEl) ? sEl.GetString() ?? "" : "";
                var conclusion = r.TryGetProperty("conclusion", out var cEl) && cEl.ValueKind == JsonValueKind.String ? cEl.GetString() : null;
                if (!string.Equals(status, "completed", StringComparison.OrdinalIgnoreCase))
                    anyPending = true;
                else if (conclusion is "success" or "neutral" or "skipped")
                    passed++;
                else
                    failed.Add($"{name}={conclusion ?? "failed"}");
            }
            if (failed.Count > 0)
                return (false, false, "CI checks failed: " + string.Join(", ", failed));
            if (anyPending)
                return (false, true, "CI checks are still pending.");
            return (true, false, $"{passed} check run(s) passed.");
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException)
        {
            return (false, true, RedactMessage($"Check runs lookup failed: {ex.Message}", token));
        }
    }

    public sealed record CommitFileEntry(string Path, byte[] RawBytes);

    public async Task<(bool Success, string? NewCommitSha, string? Error)> CommitFilesToBranchAsync(
        string owner,
        string repo,
        string branch,
        string expectedBaseCommitSha,
        IReadOnlyList<CommitFileEntry> files,
        string message,
        string token,
        CancellationToken ct, bool deployment = false)
    {
        if (files.Count == 0)
            return (false, null, "No files supplied for commit.");

        try
        {
            var eo = Uri.EscapeDataString(owner);
            var er = Uri.EscapeDataString(repo);

            // 1. Resolve base tree SHA from expected base commit
            using var baseCommitReq = NewRequest(HttpMethod.Get,
                $"https://api.github.com/repos/{eo}/{er}/git/commits/{Uri.EscapeDataString(expectedBaseCommitSha)}", token);
            using var baseCommitResp = await SendGitHubAsync(baseCommitReq, ct, deployment);
            var baseCommitBody = await baseCommitResp.Content.ReadAsStringAsync(ct);
            if (!baseCommitResp.IsSuccessStatusCode)
                return (false, null, ExtractMessage(baseCommitBody) ?? $"Failed resolving base commit (HTTP {(int)baseCommitResp.StatusCode}).");

            string? baseTreeSha;
            using (var baseDoc = JsonDocument.Parse(baseCommitBody))
            {
                baseTreeSha = baseDoc.RootElement.TryGetProperty("tree", out var treeEl) &&
                              treeEl.TryGetProperty("sha", out var ts) ? ts.GetString() : null;
            }
            if (string.IsNullOrWhiteSpace(baseTreeSha))
                return (false, null, "Base commit does not expose a valid tree SHA.");

            // 2. Create blobs for each file
            var treeItems = new List<object>(files.Count);
            foreach (var file in files)
            {
                using var blobReq = NewRequest(HttpMethod.Post,
                    $"https://api.github.com/repos/{eo}/{er}/git/blobs", token);
                blobReq.Content = JsonBody(new
                {
                    content = Convert.ToBase64String(file.RawBytes),
                    encoding = "base64"
                });
                using var blobResp = await SendGitHubAsync(blobReq, ct, deployment);
                var blobBody = await blobResp.Content.ReadAsStringAsync(ct);
                if (!blobResp.IsSuccessStatusCode)
                    return (false, null, ExtractMessage(blobBody) ?? $"Blob creation failed for '{file.Path}' (HTTP {(int)blobResp.StatusCode}).");

                using var blobDoc = JsonDocument.Parse(blobBody);
                var blobSha = blobDoc.RootElement.TryGetProperty("sha", out var bs) ? bs.GetString() : null;
                if (string.IsNullOrWhiteSpace(blobSha))
                    return (false, null, $"GitHub returned empty blob SHA for '{file.Path}'.");

                treeItems.Add(new
                {
                    path = file.Path.Replace('\\', '/').TrimStart('/'),
                    mode = "100644",
                    type = "blob",
                    sha = blobSha
                });
            }

            // 3. Create new tree
            using var treeReq = NewRequest(HttpMethod.Post,
                $"https://api.github.com/repos/{eo}/{er}/git/trees", token);
            treeReq.Content = JsonBody(new
            {
                base_tree = baseTreeSha,
                tree = treeItems
            });
            using var treeResp = await SendGitHubAsync(treeReq, ct, deployment);
            var treeBody = await treeResp.Content.ReadAsStringAsync(ct);
            if (!treeResp.IsSuccessStatusCode)
                return (false, null, ExtractMessage(treeBody) ?? $"Tree creation failed (HTTP {(int)treeResp.StatusCode}).");

            string? newTreeSha;
            using (var treeDoc = JsonDocument.Parse(treeBody))
            {
                newTreeSha = treeDoc.RootElement.TryGetProperty("sha", out var nts) ? nts.GetString() : null;
            }
            if (string.IsNullOrWhiteSpace(newTreeSha))
                return (false, null, "GitHub returned empty tree SHA.");

            // 4. Create commit
            using var commitReq = NewRequest(HttpMethod.Post,
                $"https://api.github.com/repos/{eo}/{er}/git/commits", token);
            commitReq.Content = JsonBody(new
            {
                message,
                tree = newTreeSha,
                parents = new[] { expectedBaseCommitSha }
            });
            using var commitResp = await SendGitHubAsync(commitReq, ct, deployment);
            var commitBody = await commitResp.Content.ReadAsStringAsync(ct);
            if (!commitResp.IsSuccessStatusCode)
                return (false, null, ExtractMessage(commitBody) ?? $"Commit creation failed (HTTP {(int)commitResp.StatusCode}).");

            string? newCommitSha;
            using (var commitDoc = JsonDocument.Parse(commitBody))
            {
                newCommitSha = commitDoc.RootElement.TryGetProperty("sha", out var ncs) ? ncs.GetString() : null;
            }
            if (string.IsNullOrWhiteSpace(newCommitSha))
                return (false, null, "GitHub returned empty commit SHA.");

            // 5. Fast-forward branch ref (force = false prevents silent overwrites!)
            var escapedBranch = string.Join("/", branch.Split('/').Select(Uri.EscapeDataString));
            using var refReq = NewRequest(HttpMethod.Patch,
                $"https://api.github.com/repos/{eo}/{er}/git/refs/heads/{escapedBranch}", token);
            refReq.Content = JsonBody(new { sha = newCommitSha, force = false });
            using var refResp = await SendGitHubAsync(refReq, ct, deployment);
            var refBody = await refResp.Content.ReadAsStringAsync(ct);
            if (!refResp.IsSuccessStatusCode)
                return (false, null, ExtractMessage(refBody) ?? $"Failed advancing branch '{branch}' (HTTP {(int)refResp.StatusCode}).");

            return (true, newCommitSha, null);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException or IOException)
        {
            return (false, null, RedactMessage($"Multi-file GitHub commit failed: {ex.Message}", token));
        }
    }

    public async Task<GitCompareResult> GetCommitDiffAsync(
        string repoUrl, string commitSha, string? token, CancellationToken ct)
    {
        if (!TryParseOwnerRepo(repoUrl, out var owner, out var repo))
            return new(false, null, 0, 0, null, [], [], "Invalid GitHub repository URL.");
        try
        {
            using var request = NewRequest(HttpMethod.Get,
                $"https://api.github.com/repos/{Uri.EscapeDataString(owner)}/{Uri.EscapeDataString(repo)}/commits/{Uri.EscapeDataString(commitSha)}",
                token);
            using var response = await _http.SendAsync(request, ct);
            var body = await response.Content.ReadAsStringAsync(ct);
            if (response.StatusCode == HttpStatusCode.NotFound)
                return new(false, "not_found", 0, 0, null, [], [], $"Commit {commitSha} not found on GitHub.");
            if (!response.IsSuccessStatusCode)
                return new(false, "error", 0, 0, null, [], [],
                    RedactMessage(ExtractMessage(body) ?? $"GitHub returned HTTP {(int)response.StatusCode}.", token));

            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;
            var sha = root.TryGetProperty("sha", out var sEl) ? sEl.GetString() ?? commitSha : commitSha;
            var commitObj = root.TryGetProperty("commit", out var co) ? co : default;
            var msg = commitObj.ValueKind == JsonValueKind.Object && commitObj.TryGetProperty("message", out var m)
                ? m.GetString() ?? "" : "";
            string? author = null, date = null;
            if (commitObj.ValueKind == JsonValueKind.Object && commitObj.TryGetProperty("author", out var au) &&
                au.ValueKind == JsonValueKind.Object)
            {
                author = au.TryGetProperty("name", out var an) ? an.GetString() : null;
                date = au.TryGetProperty("date", out var ad) ? ad.GetString() : null;
            }

            var files = new List<GitChangedFileSummary>();
            if (root.TryGetProperty("files", out var filesEl) && filesEl.ValueKind == JsonValueKind.Array)
            {
                foreach (var f in filesEl.EnumerateArray())
                {
                    var filename = f.TryGetProperty("filename", out var fn) ? fn.GetString() ?? "" : "";
                    var fStatus = f.TryGetProperty("status", out var fst) ? fst.GetString() ?? "modified" : "modified";
                    var adds = f.TryGetProperty("additions", out var ad) && ad.TryGetInt32(out var ai) ? ai : 0;
                    var dels = f.TryGetProperty("deletions", out var de) && de.TryGetInt32(out var di) ? di : 0;
                    var patch = f.TryGetProperty("patch", out var p) ? p.GetString() : null;
                    if (patch is { Length: > 4000 })
                        patch = patch[..4000] + "\n... [patch truncated]";
                    if (!string.IsNullOrEmpty(filename))
                        files.Add(new(filename, fStatus, adds, dels, patch));
                }
            }

            return new(true, "commit", 1, 0, sha, [new GitCommitSummary(sha, msg, author, date)], files.ToArray(), null);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException)
        {
            return new(false, "error", 0, 0, null, [], [], RedactMessage($"Commit diff lookup failed: {ex.Message}", token));
        }
    }

    public async Task<(bool Enabled, string Status, string? BuiltCommitSha, string? UpdatedAt, string Detail)> GetPagesDeploymentStatusAsync(
        string owner, string repo, string? expectedCommitSha, string? token, CancellationToken ct)
    {
        try
        {
            var eo = Uri.EscapeDataString(owner);
            var er = Uri.EscapeDataString(repo);
            using var pagesReq = NewRequest(HttpMethod.Get, $"https://api.github.com/repos/{eo}/{er}/pages", token);
            using var pagesResp = await _http.SendAsync(pagesReq, ct);
            if (pagesResp.StatusCode == HttpStatusCode.NotFound)
                return (false, "not_enabled", null, null, "GitHub Pages is not enabled for this repository.");
            if (!pagesResp.IsSuccessStatusCode)
                return (false, "unknown", null, null, $"Pages status query returned HTTP {(int)pagesResp.StatusCode}.");

            using var buildReq = NewRequest(HttpMethod.Get, $"https://api.github.com/repos/{eo}/{er}/pages/builds/latest", token);
            using var buildResp = await _http.SendAsync(buildReq, ct);
            if (!buildResp.IsSuccessStatusCode)
                return (true, "repo_published_pending_pages", null, null, $"Pages builds lookup returned HTTP {(int)buildResp.StatusCode}.");

            using var doc = JsonDocument.Parse(await buildResp.Content.ReadAsStringAsync(ct));
            var root = doc.RootElement;
            var status = root.TryGetProperty("status", out var st) ? st.GetString() ?? "unknown" : "unknown";
            var commit = root.TryGetProperty("commit", out var c) ? c.GetString() : null;
            var updatedAt = root.TryGetProperty("updated_at", out var u) ? u.GetString() : null;

            if (string.Equals(status, "built", StringComparison.OrdinalIgnoreCase) &&
                !string.IsNullOrWhiteSpace(expectedCommitSha))
            {
                if (!string.IsNullOrWhiteSpace(commit) && string.Equals(commit, expectedCommitSha, StringComparison.OrdinalIgnoreCase))
                    return (true, "verified", commit, updatedAt, $"GitHub Pages built commit {commit[..Math.Min(8, commit.Length)]}.");
                var shortExpected = expectedCommitSha[..Math.Min(8, expectedCommitSha.Length)];
                var shortBuilt = commit is not null ? commit[..Math.Min(8, commit.Length)] : "unknown";
                return (true, "repo_published_pending_pages", commit, updatedAt,
                    $"Repository updated ({shortExpected}), Pages latest build is at {shortBuilt}.");
            }

            return (true, status, commit, updatedAt, $"GitHub Pages latest build status: {status}.");
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException)
        {
            return (false, "unknown", null, null, RedactMessage($"Pages lookup failed: {ex.Message}", token));
        }
    }

    private static StringContent JsonBody(object payload) =>
        new(JsonSerializer.Serialize(payload, FactoryJson.Options), Encoding.UTF8, "application/json");

    private string RedactMessage(string message, string? token)
    {
        if (!string.IsNullOrEmpty(token))
            message = message.Replace(token, "[redacted]", StringComparison.Ordinal);
        return ssh.Redact(message);
    }

    private static string? ExtractMessage(string body)
    {
        try
        {
            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;
            var msg = root.TryGetProperty("message", out var m) && m.ValueKind == JsonValueKind.String
                ? m.GetString() : null;
            if (root.TryGetProperty("errors", out var errors) && errors.ValueKind == JsonValueKind.Array)
            {
                var details = new List<string>();
                foreach (var item in errors.EnumerateArray())
                {
                    if (item.ValueKind == JsonValueKind.Object &&
                        item.TryGetProperty("message", out var em) && em.ValueKind == JsonValueKind.String &&
                        !string.IsNullOrWhiteSpace(em.GetString()))
                        details.Add(em.GetString()!);
                }
                if (details.Count > 0)
                    return msg is null ? string.Join("; ", details) : $"{msg}: {string.Join("; ", details)}";
            }
            return msg;
        }
        catch (JsonException) { }
        return null;
    }

    public void Dispose() => _http.Dispose();

    [GeneratedRegex(@"\Ahttps://github\.com/([A-Za-z0-9-]{1,39})/([A-Za-z0-9_.-]{1,100}?)(?:\.git)?/?\z", RegexOptions.IgnoreCase)]
    private static partial Regex RepoUrlPattern();
}
