using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using FactoryCentral.Infrastructure.Persistence;
using FactoryCentral.Infrastructure.Security;
using Microsoft.EntityFrameworkCore;

namespace FactoryCentral.Api.DesignBridge;

// Files are durable under Factory:DataDir, never under wwwroot or a worker workspace.
// The package is immutable; metadata is private local authorization, not a requirement.
public sealed record DesignUploadJob(
    string Id, string ProjectId, string DesignId, string ZipSha256, string ManifestSha256,
    string Repository, long RepositoryId, Guid CredentialId, long[] ActorIds,
    DateTimeOffset CreatedAt, string State = "Queued", int Attempts = 0,
    DateTimeOffset? NextAttempt = null, string? Error = null);

public sealed class DesignUploadService(
    IConfiguration config, IDbContextFactory<FactoryCentralDbContext> dbFactory,
    FactoryVaultRegistry vaults, ILogger<DesignUploadService> logger) : BackgroundService
{
    public const long MaxZipBytes = 80L * 1024 * 1024;
    private const long MaxStoredBytes = 2L * 1024 * 1024 * 1024;
    private static readonly Regex Slug = new(@"\A[a-z0-9][a-z0-9-]{0,79}\z");
    private static readonly Regex Hash = new(@"\A[a-f0-9]{64}\z");
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private readonly SemaphoreSlim Gate = new(1, 1);
    private readonly string Root = Path.Combine(config["Factory:DataDir"] ?? config["Manager:DataDir"] ?? Path.Combine(AppContext.BaseDirectory, "data"), "design-uploads");

    private string Dir(string id) => Path.Combine(Root, id);
    private static T? Read<T>(string path) => File.Exists(path) ? JsonSerializer.Deserialize<T>(File.ReadAllText(path), Json) : default;
    private DesignUploadJob? ReadJob(string id) => Hash.IsMatch(id) ? Read<DesignUploadJob>(Path.Combine(Dir(id), "job.json")) : null;
    private void Save(DesignUploadJob job)
    {
        Directory.CreateDirectory(Dir(job.Id));
        var dest = Path.Combine(Dir(job.Id), "job.json");
        var tmp = dest + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(tmp, JsonSerializer.Serialize(job, Json));
            File.Move(tmp, dest, true);
        }
        finally { if (File.Exists(tmp)) File.Delete(tmp); }
    }

    private IEnumerable<DesignUploadJob> Jobs() => Directory.Exists(Root)
        ? Directory.EnumerateDirectories(Root).Select(Path.GetFileName).OfType<string>()
            .Where(id => Hash.IsMatch(id)).Select(ReadJob).OfType<DesignUploadJob>()
        : Array.Empty<DesignUploadJob>();

    private object View(DesignUploadJob job)
    {
        JsonElement? receipt = null;
        try { receipt = Read<JsonElement?>(Path.Combine(Dir(job.Id), "receipt.json")); }
        catch (IOException) { } catch (JsonException) { }
        // Do not expose credentials, private filesystem paths, or raw process output.
        return new { job.Id, job.ProjectId, job.DesignId, job.ZipSha256, job.ManifestSha256,
            job.Repository, job.CreatedAt, job.State, job.Attempts, job.NextAttempt, job.Error, receipt };
    }

    public object[] List() => Jobs().OrderByDescending(j => j.CreatedAt).Take(100).Select(View).ToArray();
    public object? Get(string id) => ReadJob(id) is { } j ? View(j) : null;

    private sealed record Binding(string Repo, long RepoId, Guid CredentialId, long[] ActorIds, string Token);
    private async Task<Binding> ResolveBindingAsync(string project, CancellationToken ct)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var cfg = await db.RequirementSources.AsNoTracking().FirstOrDefaultAsync(ct);
        if (cfg is null || cfg.Branch != "main" || cfg.ExpectedRepositoryId is not > 0 || cfg.CredentialId is not Guid id)
            throw new InvalidOperationException("Configure the Knowledge main repository, numeric repository ID and GitHub credential in Requirement Sync first.");
        var allowedProjects = JsonSerializer.Deserialize<string[]>(cfg.AllowedProjectIdsJson) ?? [];
        if (allowedProjects.Length > 0 && !allowedProjects.Contains(project, StringComparer.OrdinalIgnoreCase))
            throw new InvalidOperationException("Project is not authorized by the Knowledge source configuration.");
        var actors = (JsonSerializer.Deserialize<long[]>(cfg.AuthorizedActorIdsJson) ?? []).Distinct().Order().ToArray();
        var publishers = JsonSerializer.Deserialize<string[]>(cfg.AuthorizedPublishersJson) ?? [];
        var cred = await db.GitHubCredentials.AsNoTracking().FirstOrDefaultAsync(c => c.Id == id, ct);
        if (cred is null || actors.Length == 0 || actors.Any(a => a <= 0) ||
            !publishers.Contains(cred.Username, StringComparer.OrdinalIgnoreCase) || string.IsNullOrWhiteSpace(cred.ProtectedToken))
            throw new InvalidOperationException("Knowledge credential and publisher/actor allowlists must be configured.");
        var token = vaults.GitHubCredentials.UnprotectString(cred.Id, cred.ProtectedToken);
        if (string.IsNullOrWhiteSpace(token)) throw new InvalidOperationException("Knowledge credential is unavailable.");
        return new Binding($"{cfg.RepoOwner}/{cfg.RepoName}", cfg.ExpectedRepositoryId.Value, id, actors, token);
    }

    public async Task<object> SubmitAsync(string project, string design, string zipHash, string manifestHash,
        Stream input, long length, bool publicSafe, CancellationToken ct)
    {
        if (!publicSafe) throw new ArgumentException("Explicit public-safe design-only authorization is required.");
        if (!Slug.IsMatch(project) || !Slug.IsMatch(design) || !Hash.IsMatch(zipHash) || !Hash.IsMatch(manifestHash))
            throw new ArgumentException("Use valid project/design IDs and exact lowercase ZIP/manifest SHA-256 values.");
        if (length <= 0 || length > MaxZipBytes) throw new ArgumentException("ZIP must be 1 byte to 80 MiB.");
        var binding = await ResolveBindingAsync(project, ct);
        var id = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes($"{binding.RepoId}\n{project}\n{design}")));
        Directory.CreateDirectory(Root);
        await Gate.WaitAsync(ct);
        try
        {
            // Check actual uploaded bytes even on idempotent replay before returning an existing job.
            var temp = Path.Combine(Root, Guid.NewGuid().ToString("N") + ".incoming");
            try
            {
                await using (var output = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, true))
                {
                    var buffer = new byte[65536];
                    long total = 0;
                    int n;
                    while ((n = await input.ReadAsync(buffer, ct)) > 0)
                    {
                        total += n;
                        if (total > length || total > MaxZipBytes) throw new ArgumentException("ZIP length exceeds limit.");
                        await output.WriteAsync(buffer.AsMemory(0, n), ct);
                    }
                    if (total != length) throw new ArgumentException("ZIP length mismatch.");
                }
                await using (var stream = File.OpenRead(temp))
                {
                    var actual = Convert.ToHexStringLower(await SHA256.HashDataAsync(stream, ct));
                    if (actual != zipHash) throw new ArgumentException("ZIP SHA-256 mismatch.");
                }
                if (ReadJob(id) is { } prior)
                {
                    if (prior.ZipSha256 != zipHash || prior.ManifestSha256 != manifestHash)
                        throw new InvalidOperationException("Design ID already exists with different bytes. Use a new design ID.");
                    return View(prior);
                }
                if (Jobs().Count(j => j.State is "Queued" or "Running" or "Pending") >= 10 ||
                    Directory.EnumerateFiles(Root, "package.zip", SearchOption.AllDirectories).Sum(p => new FileInfo(p).Length) + length > MaxStoredBytes)
                    throw new InvalidOperationException("Design upload capacity exceeded. Resolve existing jobs or archive local records.");
                Directory.CreateDirectory(Dir(id));
                var package = Path.Combine(Dir(id), "package.zip");
                // Interrupted upload before queue persistence may be recovered only by exact same bytes.
                if (File.Exists(package))
                {
                    await using var existing = File.OpenRead(package);
                    if (Convert.ToHexStringLower(await SHA256.HashDataAsync(existing, ct)) != zipHash)
                        throw new InvalidOperationException("Existing local package conflict.");
                }
                else File.Move(temp, package);
                var job = new DesignUploadJob(id, project, design, zipHash, manifestHash, binding.Repo, binding.RepoId,
                    binding.CredentialId, binding.ActorIds, DateTimeOffset.UtcNow);
                Save(job);
                return View(job);
            }
            finally { if (File.Exists(temp)) File.Delete(temp); }
        }
        finally { Gate.Release(); }
    }

    public async Task<object?> RetryAsync(string id, CancellationToken ct)
    {
        await Gate.WaitAsync(ct);
        try
        {
            if (ReadJob(id) is not { } job) return null;
            if (job.State is "Blocked" or "Pending")
            {
                job = job with { State = "Queued", Attempts = 0, NextAttempt = null, Error = null };
                Save(job);
            }
            return View(job);
        }
        finally { Gate.Release(); }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!config.GetValue("Factory:DesignUpload:EnableWorker", true)) return;
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                DesignUploadJob? job;
                await Gate.WaitAsync(stoppingToken);
                try
                {
                    job = Jobs().OrderBy(j => j.CreatedAt).FirstOrDefault(j =>
                        (j.State is "Queued" or "Running" or "Pending") &&
                        (j.NextAttempt is null || j.NextAttempt <= DateTimeOffset.UtcNow));
                    if (job is not null)
                    {
                        job = job with { State = "Running", Attempts = job.Attempts + 1, NextAttempt = null, Error = null };
                        Save(job);
                    }
                }
                finally { Gate.Release(); }
                if (job is not null) await RunAsync(job, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception ex) { logger.LogWarning("Design upload scheduler error: {Type}", ex.GetType().Name); }
            await Task.Delay(TimeSpan.FromSeconds(5), stoppingToken);
        }
    }

    private async Task RunAsync(DesignUploadJob job, CancellationToken ct)
    {
        try
        {
            // Rebind from current authorized configuration, never from a token or repo inside the ZIP.
            var b = await ResolveBindingAsync(job.ProjectId, ct);
            if (b.Repo != job.Repository || b.RepoId != job.RepositoryId || b.CredentialId != job.CredentialId || !b.ActorIds.SequenceEqual(job.ActorIds))
                throw new InvalidOperationException("Knowledge authorization changed; restore/reconcile the original job binding.");
            var receipt = Path.Combine(Dir(job.Id), "receipt.json");
            // The script overwrites receipt atomically. An old receipt cannot prove this attempt succeeded.
            var script = Path.Combine(AppContext.BaseDirectory, "DesignBridge", "design-artifact-bridge.py");
            if (!File.Exists(script)) throw new InvalidOperationException("Design bridge files are missing from the API publish output.");
            var psi = new ProcessStartInfo
            {
                FileName = config["Factory:DesignUpload:Python"] ?? (OperatingSystem.IsWindows() ? "python" : "python3"),
                UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true
            };
            foreach (var arg in new[] { script, "publish", Path.Combine(Dir(job.Id), "package.zip"),
                "--project", job.ProjectId, "--design", job.DesignId, "--zip-sha256", job.ZipSha256,
                "--manifest-sha256", job.ManifestSha256, "--receipt", receipt, "--repo", job.Repository,
                "--repo-id", job.RepositoryId.ToString(System.Globalization.CultureInfo.InvariantCulture),
                "--public-safe", "--wait-seconds", "90" }) psi.ArgumentList.Add(arg);
            foreach (var actor in job.ActorIds)
            {
                psi.ArgumentList.Add("--actor-id");
                psi.ArgumentList.Add(actor.ToString(System.Globalization.CultureInfo.InvariantCulture));
            }
            psi.Environment["FACTORY_DESIGN_TOKEN"] = b.Token;
            using var process = Process.Start(psi) ?? throw new InvalidOperationException("Design bridge failed to start.");
            // Do not log process streams (may contain untrusted data). Drain them to avoid deadlock.
            var stdout = process.StandardOutput.BaseStream.CopyToAsync(Stream.Null, ct);
            var stderr = process.StandardError.BaseStream.CopyToAsync(Stream.Null, ct);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromMinutes(20));
            try
            {
                await process.WaitForExitAsync(timeout.Token);
                await Task.WhenAll(stdout, stderr);
            }
            catch
            {
                if (!process.HasExited) process.Kill(entireProcessTree: true);
                await process.WaitForExitAsync();
                throw;
            }
            var r = Read<JsonElement?>(receipt);
            var exact = r is JsonElement e && e.ValueKind == JsonValueKind.Object &&
                e.TryGetProperty("zipSha256", out var z) && z.GetString() == job.ZipSha256 &&
                e.TryGetProperty("manifestSha256", out var m) && m.GetString() == job.ManifestSha256 &&
                e.TryGetProperty("projectId", out var p) && p.GetString() == job.ProjectId &&
                e.TryGetProperty("designId", out var d) && d.GetString() == job.DesignId;
            var state = exact && r!.Value.TryGetProperty("state", out var st) ? st.GetString() : null;
            var reason = exact && r!.Value.TryGetProperty("reason", out var why) ? why.GetString() : null;
            var transient = reason is not null && reason.StartsWith("GitHub ", StringComparison.Ordinal) &&
                (reason.Contains("transport error", StringComparison.Ordinal) ||
                 new[] { "HTTP 429 ", "HTTP 500 ", "HTTP 502 ", "HTTP 503 ", "HTTP 504 " }.Any(reason.Contains));
            if (process.ExitCode == 0 && state == "DESIGN_PUBLISHED")
                Save(job with { State = "Published" });
            else if (((process.ExitCode == 2 && state == "PENDING") || (process.ExitCode == 1 && transient)) && job.Attempts < 12)
                Save(job with { State = "Pending", NextAttempt = DateTimeOffset.UtcNow.AddSeconds(60) });
            else
                Save(job with { State = "Blocked", Error = state == "PENDING" ? "CI still pending after automatic retries. Retry the same job." : "Bridge stopped. Inspect receipt and retry after resolving the blocker." });
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; } // Running will be reconciled at next startup.
        catch (Exception ex)
        {
            logger.LogWarning("Design upload {JobId} stopped: {Type}", job.Id, ex.GetType().Name);
            Save(job with { State = "Blocked", Error = ex is InvalidOperationException ? ex.Message : "Bridge could not complete. Verify local Python/Node, configuration, disk and network; retry the same job." });
        }
    }
}
