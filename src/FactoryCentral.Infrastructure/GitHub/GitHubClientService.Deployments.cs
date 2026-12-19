using System.IO.Compression;
using System.Net;
using System.Text.Json;

namespace FactoryCentral.Infrastructure.GitHub;

internal sealed class DeploymentGitHubUnavailable(string message, DateTimeOffset retryAt, bool rateLimited = false)
    : Exception(message)
{
    public DateTimeOffset RetryAt { get; } = retryAt;
    public bool RateLimited { get; } = rateLimited;
}

public sealed class DeploymentGitHubException(int status, string message) : InvalidOperationException(message)
{
    public int Status { get; } = status;
}

public sealed partial class GitHubClientService
{
    public sealed record DeploymentMerge(int Number, string Sha, string Head, string Url, long MergedAt);

    public async Task<List<DeploymentMerge>> ListDeploymentMergesAsync(string url, string branch, long since, string? token, CancellationToken ct)
    {
        List<DeploymentMerge> result = [];
        for (var page = 1; page <= 10; page++)
        {
            var (_, rows) = await DeploymentRequestAsync(url, HttpMethod.Get,
                $"pulls?state=closed&base={Uri.EscapeDataString(branch)}&sort=updated&direction=desc&per_page=100&page={page}", token, null, ct);
            foreach (var row in rows.EnumerateArray())
            {
                if (DeploymentText(row, "updated_at") is { } updated &&
                    DateTimeOffset.Parse(updated).ToUnixTimeMilliseconds() < since)
                    return result;
                if (DeploymentText(row, "merged_at") is not { } merged)
                    continue;
                var timestamp = DateTimeOffset.Parse(merged).ToUnixTimeMilliseconds();
                if (timestamp < since)
                    continue;
                var number = row.GetProperty("number").GetInt32();
                var sha = DeploymentText(row, "merge_commit_sha");
                if (string.IsNullOrWhiteSpace(sha))
                {
                    var details = await GetPullRequestStatus(url, number, token ?? "", ct, deployment: true);
                    if (details.Error is not null)
                        throw new InvalidOperationException(details.Error);
                    if (!details.Merged)
                        continue;
                    sha = details.MergeCommitSha;
                }
                if (!string.IsNullOrWhiteSpace(sha))
                    result.Add(new(number, sha, DeploymentText(row.GetProperty("head"), "ref") ?? "", DeploymentText(row, "html_url") ?? "", timestamp));
            }
            if (rows.GetArrayLength() < 100)
                return result;
        }
        return result;
    }

    public async Task<GitChangedFileSummary[]> GetDeploymentPullFilesAsync(string url, int number, string? token, CancellationToken ct)
    {
        List<GitChangedFileSummary> files = [];
        for (var page = 1; page <= 3; page++)
        {
            var (_, rows) = await DeploymentRequestAsync(url, HttpMethod.Get, $"pulls/{number}/files?per_page=100&page={page}", token, null, ct);
            files.AddRange(rows.EnumerateArray().Select(r => new GitChangedFileSummary(
                DeploymentText(r, "filename") ?? "", DeploymentText(r, "status") ?? "", 0, 0, null)));
            if (rows.GetArrayLength() < 100)
                break;
        }
        return [.. files];
    }

    public async Task<(int Status, JsonElement Body)> DeploymentRequestAsync(string repoUrl, HttpMethod method,
        string path, string? token, object? payload, CancellationToken ct, bool allowMissing = false, string version = "2022-11-28")
    {
        if (!TryParseOwnerRepo(repoUrl, out var owner, out var repo))
            throw new InvalidOperationException("The repository is not a GitHub repository.");
        var endpoint = $"https://api.github.com/repos/{owner}/{repo}";
        using var request = NewRequest(method, path.Length == 0 ? endpoint : $"{endpoint}/{path}", token);
        request.Headers.Remove("X-GitHub-Api-Version");
        request.Headers.Add("X-GitHub-Api-Version", version);
        if (payload is not null)
            request.Content = JsonBody(payload);
        using var response = await SendGitHubAsync(request, ct, deployment: true, retryUnknownOutcome: method == HttpMethod.Get);
        if (response.StatusCode == HttpStatusCode.NotFound && allowMissing)
            return (404, default);
        if (!response.IsSuccessStatusCode)
            throw new DeploymentGitHubException((int)response.StatusCode,
                $"GitHub {method} {path.Split('?')[0]} returned HTTP {(int)response.StatusCode}.");
        var body = await response.Content.ReadAsStringAsync(ct);
        if (string.IsNullOrWhiteSpace(body))
            return ((int)response.StatusCode, default);
        using var document = JsonDocument.Parse(body);
        return ((int)response.StatusCode, document.RootElement.Clone());
    }

    private async Task<HttpResponseMessage> SendGitHubAsync(HttpRequestMessage request, CancellationToken ct,
        bool deployment, bool retryUnknownOutcome = true)
    {
        if (!deployment)
            return await _http.SendAsync(request, ct);

        HttpResponseMessage response;
        try
        {
            response = await _http.SendAsync(request, ct);
        }
        catch (Exception e) when (retryUnknownOutcome &&
            (e is HttpRequestException || e is OperationCanceledException && !ct.IsCancellationRequested))
        {
            throw new DeploymentGitHubUnavailable("GitHub could not be reached. Runner will retry this deployment.",
                DateTimeOffset.UtcNow.AddMinutes(1));
        }

        try
        {
            await RequireDeploymentGitHubAvailableAsync(response, retryUnknownOutcome, ct);
            return response;
        }
        catch
        {
            response.Dispose();
            throw;
        }
    }

    private static async Task RequireDeploymentGitHubAvailableAsync(HttpResponseMessage response, bool retryUnknownOutcome, CancellationToken ct)
    {
        var status = (int)response.StatusCode;
        var now = DateTimeOffset.UtcNow;
        if (status is 403 or 429)
        {
            var remaining = response.Headers.TryGetValues("X-RateLimit-Remaining", out var counts) ? counts.FirstOrDefault() : null;
            var retry = response.Headers.RetryAfter;
            var limited = status == 429 || remaining == "0" || retry is not null ||
                (ExtractMessage(await response.Content.ReadAsStringAsync(ct))?.Contains("rate limit", StringComparison.OrdinalIgnoreCase) ?? false);
            if (limited)
            {
                var retryAt = retry?.Date ?? (retry?.Delta is { } delay ? now + delay : now.AddMinutes(1));
                if (remaining == "0" && response.Headers.TryGetValues("X-RateLimit-Reset", out var resets) &&
                    long.TryParse(resets.FirstOrDefault(), out var reset) && reset > now.ToUnixTimeSeconds() && reset < 253402300799)
                {
                    var resetAt = DateTimeOffset.FromUnixTimeSeconds(reset).AddSeconds(1);
                    retryAt = retry is null || resetAt > retryAt ? resetAt : retryAt;
                }
                if (retryAt <= now)
                    retryAt = now.AddMinutes(1);
                throw new DeploymentGitHubUnavailable("GitHub API rate limit reached. Runner will resume this deployment after the cooldown.",
                    retryAt, rateLimited: true);
            }
        }
        if (retryUnknownOutcome && status is 500 or 502 or 503 or 504)
            throw new DeploymentGitHubUnavailable($"GitHub returned HTTP {status}. Runner will retry this deployment.", now.AddMinutes(1));
    }

    public async Task DownloadDeploymentArchiveAsync(string url, string sha, string? token, string destination, CancellationToken ct)
    {
        if (!TryParseOwnerRepo(url, out var owner, out var repo))
            throw new InvalidOperationException("The repository is not a GitHub repository.");
        using var response = await SendDeploymentDownloadAsync(
            $"https://api.github.com/repos/{owner}/{repo}/zipball/{Uri.EscapeDataString(sha)}", token, ct);
        await RequireDeploymentGitHubAvailableAsync(response, retryUnknownOutcome: true, ct);
        if (!response.IsSuccessStatusCode)
            throw new DeploymentGitHubException((int)response.StatusCode,
                $"GitHub archive download returned HTTP {(int)response.StatusCode}.");
        await using var input = await response.Content.ReadAsStreamAsync(ct);
        await using var file = new FileStream(destination, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        await CopyDeploymentBytesAsync(input, file, 128 * 1024 * 1024, ct);
    }

    public async Task<string[]> GetDeploymentRunLogsAsync(string url, long runId, string token, CancellationToken ct)
    {
        if (!TryParseOwnerRepo(url, out var owner, out var repo))
            return [];
        using var response = await SendDeploymentDownloadAsync(
            $"https://api.github.com/repos/{owner}/{repo}/actions/runs/{runId}/logs", token, ct);
        if (!response.IsSuccessStatusCode)
            return [$"Actions logs are unavailable (HTTP {(int)response.StatusCode})."];
        await using var input = await response.Content.ReadAsStreamAsync(ct);
        using var archive = new MemoryStream();
        await CopyDeploymentBytesAsync(input, archive, 8 * 1024 * 1024, ct);
        archive.Position = 0;
        using var zip = new ZipArchive(archive);
        List<string> logs = [];
        foreach (var entry in zip.Entries.Where(e => e.Length is > 0 and <= 256_000).Take(20))
        {
            using var reader = new StreamReader(entry.Open());
            var contents = await reader.ReadToEndAsync(ct);
            logs.Add($"{entry.Name}\n{contents[^Math.Min(contents.Length, 12_000)..]}");
        }
        return [.. logs];
    }

    private async Task<HttpResponseMessage> SendDeploymentDownloadAsync(string url, string? token, CancellationToken ct)
    {
        var currentUrl = url;
        var currentToken = token;
        for (var hop = 0; hop < 4; hop++)
        {
            using var request = NewRequest(HttpMethod.Get, currentUrl, currentToken);
            var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
            if (!IsRedirectStatus(response.StatusCode))
                return response;
            var location = response.Headers.Location;
            response.Dispose();
            if (location is null)
                throw new InvalidOperationException("GitHub returned a redirect without a target location.");
            var next = location.IsAbsoluteUri ? location : new Uri(request.RequestUri!, location);
            if (!IsAllowedDownloadRedirect(next))
                throw new InvalidOperationException("GitHub redirected the deployment download to an untrusted location.");
            currentToken = string.Equals(next.Host, "api.github.com", StringComparison.OrdinalIgnoreCase) ? token : null;
            currentUrl = next.AbsoluteUri;
        }
        throw new InvalidOperationException("GitHub returned too many redirects while downloading the deployment resource.");
    }

    private static bool IsRedirectStatus(HttpStatusCode status) => status is HttpStatusCode.MovedPermanently
        or HttpStatusCode.Found or HttpStatusCode.SeeOther or HttpStatusCode.TemporaryRedirect or HttpStatusCode.PermanentRedirect;

    private static bool IsAllowedDownloadRedirect(Uri uri) => uri.Scheme == Uri.UriSchemeHttps &&
        (uri.Host.Equals("github.com", StringComparison.OrdinalIgnoreCase) ||
         uri.Host.EndsWith(".github.com", StringComparison.OrdinalIgnoreCase) ||
         uri.Host.EndsWith(".githubusercontent.com", StringComparison.OrdinalIgnoreCase) ||
         uri.Host.EndsWith(".blob.core.windows.net", StringComparison.OrdinalIgnoreCase));

    public static string? DeploymentText(JsonElement value, string property) =>
        value.ValueKind == JsonValueKind.Object && value.TryGetProperty(property, out var item) && item.ValueKind == JsonValueKind.String
            ? item.GetString() : null;

    internal static async Task CopyDeploymentBytesAsync(Stream source, Stream output, long limit, CancellationToken ct)
    {
        var buffer = new byte[65536];
        long size = 0;
        int read;
        while ((read = await source.ReadAsync(buffer, ct)) > 0)
        {
            size += read;
            if (size > limit)
                throw new InvalidOperationException("The deployment archive exceeds the size limit.");
            await output.WriteAsync(buffer.AsMemory(0, read), ct);
        }
    }
}
