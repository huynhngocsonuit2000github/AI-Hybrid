using System.IO.Compression;
using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using FactoryCentral.Domain.ControlCenter;
using FactoryCentral.Domain.Deployment;
using FactoryCentral.Infrastructure.Deployment;
using FactoryCentral.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using static FactoryCentral.Infrastructure.Deployment.DeploymentPolicy;

namespace FactoryCentral.IntegrationTests;

public sealed class DeploymentManagerTests
{
    private const string First = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
    private const string Second = "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";

    [Fact]
    public async Task AdminOwnsDeploymentSettingsAndSecretsAndEmptyBranchIsSkipped()
    {
        using var factory = new FactoryWebApplicationFactory();
        factory.GitHubMock.CustomResponder = (request, _) => Task.FromResult(NotFound());
        using var runner = factory.CreateClient();
        runner.DefaultRequestHeaders.Add("X-Runner-Api-Key", factory.ApiKey);
        Assert.Equal(HttpStatusCode.Unauthorized, (await runner.GetAsync("/api/v2/deployments")).StatusCode);
        using var admin = await AdminAsync(factory);
        var project = await SeedAsync(factory, "empty");
        var compose = await ConfigureAsync(admin, project, new(DeploymentModes.Compose, TargetAuthorized: true,
            SecretReferences: new() { ["DB_PASSWORD"] = "db-password" }));
        var pages = await ConfigureAsync(admin, project, new(DeploymentModes.Pages));
        Assert.NotEqual(compose.Id, pages.Id);
        Assert.False(pages.AutoDeploy);
        const string value = "integration-secret-fixture";
        using var secret = await admin.PutAsJsonAsync($"/api/v2/deployments/{compose.Id}/secrets/db-password", new { value });
        Assert.Equal(HttpStatusCode.NoContent, secret.StatusCode);
        var response = await admin.GetStringAsync("/api/v2/deployments");
        Assert.DoesNotContain(value, response);
        Assert.Contains("db-password", response);
        await using (var db = await factory.Services.GetRequiredService<IDbContextFactory<FactoryCentralDbContext>>().CreateDbContextAsync())
        {
            var stored = await db.DeploymentSecrets.SingleAsync();
            Assert.DoesNotContain(value, stored.ProtectedValue);
        }
        var key = Guid.NewGuid().ToString("N");
        var first = await QueueAsync(admin, compose.Id, new("Deploy", IdempotencyKey: key));
        var duplicate = await QueueAsync(admin, compose.Id, new("Deploy", IdempotencyKey: key));
        Assert.Equal(first.Id, duplicate.Id);
        var job = await WaitAsync(admin, first.Id, "Skipped");
        Assert.Contains("no source commit", job.ErrorMessage);
        Assert.Equal("Incomplete", job.VerificationStatus);
    }

    [Fact]
    public async Task RateLimitedDeploymentResumesTheSameJobAfterGitHubCooldown()
    {
        using var factory = new FactoryWebApplicationFactory();
        var throttled = true;
        factory.GitHubMock.CustomResponder = (request, _) =>
        {
            var route = request.RequestUri!.AbsolutePath;
            if (route.EndsWith("/git/ref/heads/main"))
                return Task.FromResult(Body(new { @object = new { sha = First } }));
            if (!route.EndsWith($"/git/trees/{First}"))
                return Task.FromResult(NotFound());
            if (!Volatile.Read(ref throttled))
                return Task.FromResult(Body(new { truncated = false, tree = Array.Empty<object>() }));
            var response = new HttpResponseMessage(HttpStatusCode.Forbidden);
            response.Headers.Add("X-RateLimit-Remaining", "0");
            response.Headers.Add("X-RateLimit-Reset", DateTimeOffset.UtcNow.AddMinutes(10).ToUnixTimeSeconds().ToString());
            return Task.FromResult(response);
        };
        using var admin = await AdminAsync(factory);
        var project = await SeedAsync(factory, "rate-limited");
        var target = await ConfigureAsync(admin, project, new(DeploymentModes.Compose, TargetAuthorized: true,
            ReadinessFiles: ["docker-compose.yml"]));
        var queued = await QueueAsync(admin, target.Id, new("Deploy"));
        var waiting = await WaitAsync(admin, queued.Id, "WaitingForGitHub");
        Assert.Null(waiting.CompletedAt);
        Assert.Equal(0, waiting.RetryCount);
        Assert.Equal(First, waiting.TargetCommitSha);
        Assert.Equal(queued.Id, (await QueueAsync(admin, target.Id, new("Deploy"))).Id);
        Assert.InRange(waiting.RunAfter, DateTimeOffset.UtcNow.AddMinutes(9).ToUnixTimeMilliseconds(),
            DateTimeOffset.UtcNow.AddMinutes(11).ToUnixTimeMilliseconds());

        Volatile.Write(ref throttled, false);
        await using (var db = await factory.Services.GetRequiredService<IDbContextFactory<FactoryCentralDbContext>>().CreateDbContextAsync())
        {
            await db.DeploymentJobs.Where(j => j.Id == queued.Id).ExecuteUpdateAsync(update => update.SetProperty(j => j.RunAfter, 0L));
        }
        await WaitAsync(admin, queued.Id, "Skipped");
        Assert.Single((await admin.GetFromJsonAsync<DeploymentJob[]>($"/api/v2/deployments/{target.Id}/jobs", Json))!);
    }

    [Fact]
    public async Task PinnedBackendSourceCannotRunAsPages()
    {
        using var factory = new FactoryWebApplicationFactory();
        var source = new DeploymentGitHubFixture(new() { ["Api.csproj"] = "<Project Sdk=\"Microsoft.NET.Sdk.Web\"/>", ["Program.cs"] = "app.Run();" });
        factory.GitHubMock.CustomResponder = source.RespondAsync;
        using var admin = await AdminAsync(factory);
        var project = await SeedAsync(factory, "backend");
        var target = await ConfigureAsync(admin, project, new(DeploymentModes.Pages, TargetAuthorized: true));
        var queued = await QueueAsync(admin, target.Id, new("Deploy"));
        var job = await WaitAsync(admin, queued.Id, "Failed");
        Assert.Contains("requires a static application", job.ErrorMessage);
        Assert.Equal(First, job.TargetCommitSha);
        Assert.DoesNotContain(factory.GitHubMock.RecordedRequests, r => r.Method != HttpMethod.Get);
    }

    [Fact]
    public async Task BootstrapQueuesOnlyMergedApplicationChangesAndDeduplicatesThem()
    {
        using var factory = new FactoryWebApplicationFactory();
        using var configured = factory.WithWebHostBuilder(host => host.ConfigureAppConfiguration((_, config) =>
            config.AddInMemoryCollection(new Dictionary<string, string?> { ["Factory:Deployments:MergePollSeconds"] = "10" })));
        var source = new DeploymentGitHubFixture(new() { ["index.html"] = "<h1>First implementation</h1>" });
        var exposeEvents = false;
        factory.GitHubMock.CustomResponder = (request, ct) =>
        {
            var uri = request.RequestUri!;
            var route = uri.AbsolutePath.Split('/', 5).Last();
            if (route == "pulls")
            {
                if (!Volatile.Read(ref exposeEvents))
                    return Task.FromResult(Body(Array.Empty<object>()));
                var now = DateTimeOffset.UtcNow;
                return Task.FromResult(Body(new object[] {
                    Event(104, new string('d', 40), "docs/readme", now.AddSeconds(3)),
                    Event(103, new string('c', 40), "factory-deploy/generated", now.AddSeconds(2)),
                    Event(102, new string('b', 40), "feature/closed-without-merge", null),
                    Event(101, null, "feature/application", now)
                }));
            }
            if (route == "pulls/104/files")
                return Task.FromResult(Body(new[] { new { filename = "README.md", status = "modified" } }));
            if (route == "pulls/101/files")
                return Task.FromResult(Body(new[] { new { filename = "index.html", status = "added" } }));
            if (route == "pulls/101")
                return Task.FromResult(Body(new { merged = true, merge_commit_sha = First }));
            return source.RespondAsync(request, ct);
        };
        using var admin = await AdminAsync(configured.CreateClient());
        var project = await SeedAsync(configured.Services, "first-deployment");
        var target = await ConfigureAsync(admin, project, new(DeploymentModes.Pages, TargetAuthorized: true, AutoBootstrap: true));
        Volatile.Write(ref exposeEvents, true);

        DeploymentJob[] jobs = [];
        var deadline = DateTimeOffset.UtcNow.AddSeconds(35);
        while (jobs.Length == 0 && DateTimeOffset.UtcNow < deadline)
        {
            jobs = (await admin.GetFromJsonAsync<DeploymentJob[]>($"/api/v2/deployments/{target.Id}/jobs", Json))!;
            if (jobs.Length == 0)
                await Task.Delay(250);
        }
        var job = Assert.Single(jobs);
        Assert.Equal("Bootstrap", job.Trigger);
        Assert.Equal(101, job.SourcePullRequestNumber);
        Assert.Equal(First, job.TargetCommitSha);
        await WaitAsync(admin, job.Id, "WaitingForWorker");
        using var cancelled = await admin.PostAsync($"/api/v2/deployments/jobs/{job.Id}/cancel", null);
        Assert.Equal(HttpStatusCode.Accepted, cancelled.StatusCode);
        await WaitAsync(admin, job.Id, "Cancelled");
        await Task.Delay(TimeSpan.FromSeconds(11));
        Assert.Single((await admin.GetFromJsonAsync<DeploymentJob[]>($"/api/v2/deployments/{target.Id}/jobs", Json))!);

        static object Event(int number, string? sha, string branch, DateTimeOffset? mergedAt) => new
        {
            number, merge_commit_sha = sha, merged_at = mergedAt, updated_at = DateTimeOffset.UtcNow.AddSeconds(5),
            head = new { @ref = branch }, html_url = $"https://github.com/fixture/first-deployment/pull/{number}"
        };
    }

    [Fact]
    public async Task RestartRecoversPersistedInFlightJobAndKeepsItsIdentity()
    {
        using var factory = new FactoryWebApplicationFactory();
        factory.GitHubMock.CustomResponder = (_, _) => Task.FromResult(NotFound());
        using var admin = await AdminAsync(factory);
        var project = await SeedAsync(factory, "restart");
        var target = await ConfigureAsync(admin, project, new(DeploymentModes.Compose, TargetAuthorized: true));
        var original = factory.Services.GetRequiredService<DeploymentManager>();
        await original.StopAsync(CancellationToken.None);
        var interrupted = new DeploymentJob
        {
            DeploymentId = target.Id, ProjectId = project, Mode = target.Mode, Status = "Building",
            ConfigurationRevision = target.Revision, TargetCommitSha = First, SnapshotBound = true
        };
        await using (var db = await factory.Services.GetRequiredService<IDbContextFactory<FactoryCentralDbContext>>().CreateDbContextAsync())
        {
            db.DeploymentJobs.Add(interrupted);
            await db.SaveChangesAsync();
        }
        using var restarted = ActivatorUtilities.CreateInstance<DeploymentManager>(factory.Services);
        await restarted.StartAsync(CancellationToken.None);
        try
        {
            var recovered = await WaitAsync(admin, interrupted.Id, "Skipped");
            Assert.Equal(First, recovered.TargetCommitSha);
            Assert.Equal(interrupted.Id, recovered.Id);
        }
        finally
        {
            await restarted.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task AutoApprovePoliciesBypassAwaitingApprovalAndApprovePendingJobs()
    {
        var recipe = new PagesRecipe(".", ".", "static");
        var files = new Dictionary<string, string>
        {
            ["index.html"] = "<h1>Static site</h1>",
            [PagesWorkflow] = PagesWorkflowTemplate.Render(recipe),
            [PagesRecipePath] = JsonSerializer.Serialize(recipe, Json) + "\n"
        };
        using var factory = new FactoryWebApplicationFactory();
        var source = new DeploymentGitHubFixture(files);
        factory.GitHubMock.CustomResponder = source.RespondAsync;
        var agent = new SensitivePlanAgent(files, recipe);
        using var configured = factory.WithWebHostBuilder(host => host.ConfigureServices(services =>
            services.AddSingleton<IDeploymentAgent>(agent)));
        using var admin = await AdminAsync(configured.CreateClient());

        // 1. Default policy stops a sensitive plan at AwaitingApproval, then enabling global AutoApproveDeployments approves it.
        var globalProject = await SeedAsync(configured.Services, "auto-approve-global");
        var globalTarget = await ConfigureAsync(admin, globalProject, new(DeploymentModes.Pages, TargetAuthorized: true));
        var waitingJob = await QueueAsync(admin, globalTarget.Id, new("Deploy"));
        waitingJob = await WaitAsync(admin, waitingJob.Id, "AwaitingApproval");
        Assert.False(waitingJob.PlanApproved);

        using var enableGlobal = await admin.PutAsJsonAsync("/api/v2/settings/general", new { autoApproveDeployments = true }, Json);
        enableGlobal.EnsureSuccessStatusCode();
        var settingsPayload = await enableGlobal.Content.ReadFromJsonAsync<JsonElement>(Json);
        Assert.True(settingsPayload.GetProperty("autoApproveDeployments").GetBoolean());

        var afterGlobal = await WaitAsync(admin, waitingJob.Id, "Failed");
        Assert.True(afterGlobal.PlanApproved);
        Assert.True(afterGlobal.SnapshotBound);

        // 2. Per-target AutoApprove skips AwaitingApproval even when global AutoApproveDeployments is disabled.
        using var disableGlobal = await admin.PutAsJsonAsync("/api/v2/settings/general", new { autoApproveDeployments = false }, Json);
        disableGlobal.EnsureSuccessStatusCode();

        var localProject = await SeedAsync(configured.Services, "auto-approve-target");
        var localTarget = await ConfigureAsync(admin, localProject, new(DeploymentModes.Pages, TargetAuthorized: true, AutoApprove: true));
        Assert.True(localTarget.AutoApprove);
        var localJob = await QueueAsync(admin, localTarget.Id, new("Deploy"));
        var afterLocal = await WaitAsync(admin, localJob.Id, "Failed");
        Assert.True(afterLocal.PlanApproved);
        Assert.True(afterLocal.SnapshotBound);
    }

    [DockerDeploymentFact]
    public async Task BuildFailureQueuesOneRecoveryWithLogsAndStopsIfThereIsNoFix()
    {
        using var factory = new FactoryWebApplicationFactory();
        var files = FixtureFiles("broken");
        files["Dockerfile"] = "FROM python:3.12-alpine\nRUN exit 37\n";
        var mockSource = new DeploymentGitHubFixture(files);
        factory.GitHubMock.CustomResponder = mockSource.RespondAsync;
        var agent = new NoFixAgent(files);
        using var configured = factory.WithWebHostBuilder(host => host.ConfigureServices(services =>
            services.AddSingleton<IDeploymentAgent>(agent)));
        using var admin = await AdminAsync(configured.CreateClient());
        var project = await SeedAsync(configured.Services, "deployment-build-failure");
        var target = await ConfigureAsync(admin, project, new(DeploymentModes.Compose, TargetAuthorized: true, MaxRecoveryAttempts: 1));
        await using (var db = await configured.Services.GetRequiredService<IDbContextFactory<FactoryCentralDbContext>>().CreateDbContextAsync())
        {
            var configuration = await db.DeploymentConfigurations.SingleAsync(d => d.Id == target.Id);
            configuration.ApprovedRuntimeHash = Fingerprint(files.Where(f => IsDeploymentFile(f.Key))
                .Select(f => new DeploymentFile(f.Key, f.Value)));
            await db.SaveChangesAsync();
        }
        var submitted = await QueueAsync(admin, target.Id, new("Deploy"));
        var failed = await WaitAsync(admin, submitted.Id, "Failed");
        Assert.Equal("Failed", failed.BuildStatus);
        Assert.Contains("exit 37", failed.Logs);
        var history = await admin.GetFromJsonAsync<DeploymentJob[]>($"/api/v2/deployments/{target.Id}/jobs", Json);
        var recovery = Assert.Single(history!, job => job.Trigger == "Recovery");
        var completed = await WaitAsync(admin, recovery.Id, "Failed");
        Assert.Equal(1, completed.RetryCount);
        Assert.Equal(failed.Id, completed.RecoveryOf);
        Assert.Contains("exit 37", agent.Failure);
        Assert.Contains("no deployment configuration change", completed.ErrorMessage);
        Assert.Equal(2, (await admin.GetFromJsonAsync<DeploymentJob[]>($"/api/v2/deployments/{target.Id}/jobs", Json))!.Length);
    }

    [DockerDeploymentFact]
    public async Task LocalComposeLifecycleVerifiesRealServicesAndPreservesTheDatabase()
    {
        using var factory = new FactoryWebApplicationFactory();
        var source = new DeploymentGitHubFixture(FixtureFiles("v1"));
        factory.GitHubMock.CustomResponder = source.RespondAsync;
        using var admin = await AdminAsync(factory);
        var project = await SeedAsync(factory, "deployment-verification");
        var target = await ConfigureAsync(admin, project, new(DeploymentModes.Compose, TargetAuthorized: true, MaxRecoveryAttempts: 0,
            Probes: [new("/health", "ready"), new("/count")]));

        // This fixture starts with reviewed deployment files. The real Runner still validates the pinned Git tree and archive.
        await using (var db = await factory.Services.GetRequiredService<IDbContextFactory<FactoryCentralDbContext>>().CreateDbContextAsync())
        {
            var config = await db.DeploymentConfigurations.SingleAsync(t => t.Id == target.Id);
            config.ApprovedRuntimeHash = Fingerprint(FixtureFiles("v1").Where(f => IsDeploymentFile(f.Key))
                .Select(f => new DeploymentFile(f.Key, f.Value)));
            await db.SaveChangesAsync();
        }
        var reports = new List<DeploymentJob>();
        var first = await Run("Deploy", "Running");
        var url = first.ApplicationUrl!;
        using var browser = new HttpClient { BaseAddress = new Uri(url), Timeout = TimeSpan.FromSeconds(15) };
        Assert.Contains("Fixture v1", await browser.GetStringAsync("/"));
        Assert.Contains("ready", await browser.GetStringAsync("/health"));
        Assert.Equal("1", await browser.GetStringAsync("/increment"));
        var observed = await admin.GetFromJsonAsync<DeploymentRuntimeStatus>($"/api/v2/deployments/{target.Id}/runtime", Json);
        Assert.Equal(2, observed!.Containers.Length);
        Assert.All(observed.Containers, c => Assert.Contains("healthy", c.Health));

        await Run("Stop", "Stopped");
        await Assert.ThrowsAsync<HttpRequestException>(() => browser.GetStringAsync("/"));
        await Run("Start", "Running");
        await Run("Restart", "Running");
        Assert.Equal("1", await browser.GetStringAsync("/count"));
        var conflictProject = await SeedAsync(factory, "deployment-port-conflict");
        var conflictTarget = await ConfigureAsync(admin, conflictProject, new(DeploymentModes.Compose,
            TargetAuthorized: true, MaxRecoveryAttempts: 0, LocalPort: new Uri(url).Port));
        await MarkReviewedAsync(conflictTarget);
        var conflictingJob = await QueueAsync(admin, conflictTarget.Id, new("Deploy"));
        var conflict = await WaitAsync(admin, conflictingJob.Id, "Failed");
        Assert.Equal("Failed", conflict.DeploymentStatus);
        Assert.Contains("port", conflict.ErrorMessage, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Fixture v1", await browser.GetStringAsync("/"));
        reports.Add(conflict);
        source.Advance(FixtureFiles("v2"));
        var second = await Run("Deploy", "Running");
        Assert.Equal(Second, second.TargetCommitSha);
        Assert.Contains("Fixture v2", await browser.GetStringAsync("/"));
        Assert.Equal("1", await browser.GetStringAsync("/count"));
        await Run("Redeploy", "Running");
        Assert.Equal("1", await browser.GetStringAsync("/count"));
        var stale = await QueueAsync(admin, target.Id, new("Deploy", Sha: First));
        Assert.Equal(First, (await WaitAsync(admin, stale.Id, "Superseded")).TargetCommitSha);
        var rollback = await Run("Rollback", "Running", first.Id);
        Assert.Equal(First, rollback.TargetCommitSha);
        Assert.Contains("Fixture v1", await browser.GetStringAsync("/"));
        Assert.Equal("1", await browser.GetStringAsync("/count"));

        if (Environment.GetEnvironmentVariable("FC_DEPLOYMENT_TEST_REPORT") is { Length: > 0 } report)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(report))!);
            await File.WriteAllTextAsync(report, JsonSerializer.Serialize(new { project, target, url, jobs = reports },
                new JsonSerializerOptions(Json) { WriteIndented = true }));
        }
        else
        {
            await Run("Stop", "Stopped");
        }

        async Task<DeploymentJob> Run(string operation, string status, Guid? history = null)
        {
            var queued = await QueueAsync(admin, target.Id, new(operation, HistoryJobId: history));
            var job = await WaitAsync(admin, queued.Id, status);
            reports.Add(job);
            if (status == "Running")
                Assert.Equal("Healthy", job.VerificationStatus);
            return job;
        }

        async Task MarkReviewedAsync(DeploymentConfiguration configuration)
        {
            await using var db = await factory.Services.GetRequiredService<IDbContextFactory<FactoryCentralDbContext>>().CreateDbContextAsync();
            var config = await db.DeploymentConfigurations.SingleAsync(t => t.Id == configuration.Id);
            config.ApprovedRuntimeHash = Fingerprint(FixtureFiles("v1").Where(f => IsDeploymentFile(f.Key))
                .Select(f => new DeploymentFile(f.Key, f.Value)));
            await db.SaveChangesAsync();
        }
    }

    private static async Task<HttpClient> AdminAsync(FactoryWebApplicationFactory factory)
        => await AdminAsync(factory.CreateClient());

    private static async Task<HttpClient> AdminAsync(HttpClient client)
    {
        using var setup = await client.PostAsJsonAsync("/api/v1/session/setup",
            new { username = "admin", password = "FixturePassword12345!" });
        setup.EnsureSuccessStatusCode();
        using var login = await client.PostAsJsonAsync("/api/v1/session/login",
            new { username = "admin", password = "FixturePassword12345!" });
        login.EnsureSuccessStatusCode();
        var cookies = login.Headers.GetValues("Set-Cookie");
        var xsrf = cookies.Single(line => line.StartsWith("XSRF-TOKEN=", StringComparison.OrdinalIgnoreCase));
        client.DefaultRequestHeaders.Add("X-XSRF-TOKEN", Uri.UnescapeDataString(xsrf.Split(';')[0]["XSRF-TOKEN=".Length..]));
        return client;
    }

    private static async Task<Guid> SeedAsync(FactoryWebApplicationFactory factory, string projectName)
        => await SeedAsync(factory.Services, projectName);

    private static async Task<Guid> SeedAsync(IServiceProvider services, string projectName)
    {
        await using var db = await services.GetRequiredService<IDbContextFactory<FactoryCentralDbContext>>().CreateDbContextAsync();
        var jiraKey = $"D{Guid.NewGuid():N}"[..8].ToUpperInvariant();
        var project = new ProjectConfig { Name = projectName, GitHubUrl = $"https://github.com/fixture/{projectName}", JiraProjectKey = jiraKey };
        db.Projects.Add(project);
        await db.SaveChangesAsync();
        return project.Id;
    }

    private static async Task<DeploymentConfiguration> ConfigureAsync(HttpClient admin, Guid project, DeploymentOptions options)
    {
        using var saved = await admin.PutAsJsonAsync($"/api/v2/deployments/projects/{project}", options, Json);
        Assert.True(saved.IsSuccessStatusCode, await saved.Content.ReadAsStringAsync());
        return (await saved.Content.ReadFromJsonAsync<DeploymentConfiguration>(Json))!;
    }

    private static async Task<DeploymentJob> QueueAsync(HttpClient admin, Guid id, DeploymentCommand command)
    {
        using var response = await admin.PostAsJsonAsync($"/api/v2/deployments/{id}/jobs", command, Json);
        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
        return (await response.Content.ReadFromJsonAsync<DeploymentJob>(Json))!;
    }

    private static async Task<DeploymentJob> WaitAsync(HttpClient admin, Guid id, string expected)
    {
        var deadline = DateTimeOffset.UtcNow.AddMinutes(3);
        DeploymentJob? job = null;
        while (DateTimeOffset.UtcNow < deadline)
        {
            job = await admin.GetFromJsonAsync<DeploymentJob>($"/api/v2/deployments/jobs/{id}", Json);
            if (job?.Status == expected)
                return job;
            if (job?.Status is "Failed" or "Skipped" or "Superseded" or "Rejected" or "Cancelled")
                break;
            await Task.Delay(250);
        }
        Assert.Fail($"Expected {expected}, got {job?.Status}. {job?.ErrorMessage}\n{job?.Logs}");
        return job!;
    }

    private static HttpResponseMessage NotFound() => new(HttpStatusCode.NotFound) { Content = new StringContent("{}") };
    private static HttpResponseMessage Body(object value) => new(HttpStatusCode.OK) { Content = JsonContent.Create(value) };

    private sealed class SensitivePlanAgent(Dictionary<string, string> files, PagesRecipe recipe) : IDeploymentAgent
    {
        public Task<DeploymentRepository> InspectAsync(DeploymentConfiguration target, string sha, string? token, CancellationToken ct) =>
            Task.FromResult(new DeploymentRepository([.. files.Keys],
                files.Where(f => IsDeploymentFile(f.Key)).ToDictionary(), new Dictionary<string, string>()));

        public Task<DeploymentPlan> AnalyzeAsync(DeploymentConfiguration target, DeploymentJob job, DeploymentRepository source,
            string? failure, Func<Task> persist, CancellationToken ct) =>
            Task.FromResult(new DeploymentPlan(["Static"], ["pages"], [], [PagesWorkflow, PagesRecipePath],
                "Static site", [], [], [], Pages: recipe, RequiresExplicitApproval: true));

        public Task<string> ReviewAsync(DeploymentConfiguration target, DeploymentJob job, DeploymentPlan plan, Func<Task> persist, CancellationToken ct) =>
            Task.FromResult("Reviewed.");
    }

    private sealed class NoFixAgent(Dictionary<string, string> files) : IDeploymentAgent
    {
        public string? Failure { get; private set; }

        public Task<DeploymentRepository> InspectAsync(DeploymentConfiguration target, string sha, string? token, CancellationToken ct) =>
            Task.FromResult(new DeploymentRepository([.. files.Keys],
                files.Where(f => IsDeploymentFile(f.Key)).ToDictionary(), new Dictionary<string, string>()));

        public Task<DeploymentPlan> AnalyzeAsync(DeploymentConfiguration target, DeploymentJob job, DeploymentRepository source,
            string? failure, Func<Task> persist, CancellationToken ct)
        {
            Failure = failure;
            return Task.FromResult(new DeploymentPlan(["Python"], ["frontend", "backend"], [], ["compose.yaml"],
                "Compose fixture", [], ["Fixture intentionally fails to build."], [], ComposeFile: "compose.yaml"));
        }

        public Task<string> ReviewAsync(DeploymentConfiguration target, DeploymentJob job, DeploymentPlan plan, Func<Task> persist, CancellationToken ct) =>
            throw new InvalidOperationException("A plan with no changes cannot create a PR.");
    }

    private sealed class DeploymentGitHubFixture(Dictionary<string, string> initial)
    {
        private Dictionary<string, string>? _advanced;

        public void Advance(Dictionary<string, string> files) => Volatile.Write(ref _advanced, files);

        public Task<HttpResponseMessage> RespondAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var uri = request.RequestUri!;
            var route = Uri.UnescapeDataString(uri.AbsolutePath).Split('/', 5).Last();
            var updated = Volatile.Read(ref _advanced);
            var current = updated is null ? First : Second;
            var query = Uri.UnescapeDataString(uri.Query);
            if (route == "git/ref/heads/main")
                return Task.FromResult(Body(new { @object = new { sha = current } }));
            if (route.StartsWith("compare/", StringComparison.Ordinal))
            {
                var refs = route["compare/".Length..].Split("...");
                return Task.FromResult(Body(new { status = refs[0] == refs[1] ? "identical" : refs[0] == First ? "ahead" : "behind" }));
            }
            var files = (route.EndsWith(Second, StringComparison.Ordinal) || query.Contains(Second, StringComparison.Ordinal)) && updated is not null
                ? updated : initial;
            if (route.StartsWith("git/trees/", StringComparison.Ordinal))
                return Task.FromResult(Body(new { truncated = false, tree = files.Select(f => new { path = f.Key, type = "blob", sha = current, size = f.Value.Length }) }));
            if (route.StartsWith("contents/", StringComparison.Ordinal) && files.TryGetValue(route["contents/".Length..], out var contents))
                return Task.FromResult(Body(new { content = Convert.ToBase64String(Encoding.UTF8.GetBytes(contents)), encoding = "base64" }));
            if (route.StartsWith("zipball/", StringComparison.Ordinal))
            {
                using var output = new MemoryStream();
                using (var archive = new ZipArchive(output, ZipArchiveMode.Create, leaveOpen: true))
                    foreach (var (path, text) in files)
                    {
                        using var writer = new StreamWriter(archive.CreateEntry("fixture-repository-" + current[..7] + "/" + path).Open());
                        writer.Write(text);
                    }
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(output.ToArray()) });
            }
            return Task.FromResult(NotFound());
        }
    }

    private sealed class DockerDeploymentFactAttribute : FactAttribute
    {
        public DockerDeploymentFactAttribute()
        {
            if (Environment.GetEnvironmentVariable("FC_RUN_DOCKER_DEPLOYMENT_TESTS") != "1")
                Skip = "Set FC_RUN_DOCKER_DEPLOYMENT_TESTS=1 to run against a local Docker daemon.";
        }
    }

    private static Dictionary<string, string> FixtureFiles(string version) => new()
    {
        ["Dockerfile"] = """
            FROM python:3.12-alpine
            WORKDIR /app
            COPY app.py web.py ./
            """,
        [".dockerignore"] = ".env\n.git\n",
        ["compose.yaml"] = """
            services:
              backend:
                build: .
                command: [python, app.py]
                volumes: [database:/data]
                healthcheck:
                  test: [CMD, python, -c, "from urllib.request import urlopen; assert urlopen('http://127.0.0.1:8081/health').read() == b'ready'"]
                  interval: 2s
                  timeout: 2s
                  retries: 10
              frontend:
                build: .
                command: [python, web.py]
                ports: ['8080']
                depends_on:
                  backend:
                    condition: service_healthy
                healthcheck:
                  test: [CMD, python, -c, "from urllib.request import urlopen; assert urlopen('http://127.0.0.1:8080/health').read() == b'ready'"]
                  interval: 2s
                  timeout: 2s
                  retries: 10
            volumes:
              database:
            """,
        ["app.py"] = """
            from http.server import BaseHTTPRequestHandler, HTTPServer
            import sqlite3

            class App(BaseHTTPRequestHandler):
                def do_GET(self):
                    with sqlite3.connect("/data/counter.db") as connection:
                        connection.execute("create table if not exists counter(value integer)")
                        if not connection.execute("select count(*) from counter").fetchone()[0]:
                            connection.execute("insert into counter values (0)")
                        if self.path == "/increment":
                            connection.execute("update counter set value=value+1")
                        body = b"ready" if self.path == "/health" else str(connection.execute("select value from counter").fetchone()[0]).encode()
                    self.send_response(200)
                    self.end_headers()
                    self.wfile.write(body)

            HTTPServer(("0.0.0.0", 8081), App).serve_forever()
            """,
        ["web.py"] = """
            from http.server import BaseHTTPRequestHandler, HTTPServer
            from urllib.request import urlopen

            class Web(BaseHTTPRequestHandler):
                def do_GET(self):
                    self.send_response(200)
                    self.send_header("content-type", "text/html" if self.path == "/" else "text/plain")
                    self.end_headers()
                    if self.path == "/":
                        self.wfile.write(b"<!doctype html><title>Factory deployment fixture</title><h1>Fixture VERSION</h1><p>Frontend, backend and persistent SQLite database.</p>")
                    else:
                        self.wfile.write(urlopen("http://backend:8081" + self.path, timeout=3).read())

            HTTPServer(("0.0.0.0", 8080), Web).serve_forever()
            """.Replace("VERSION", version, StringComparison.Ordinal)
    };
}
