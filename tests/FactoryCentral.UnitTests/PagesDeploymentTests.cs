using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using FactoryCentral.Domain.Deployment;
using FactoryCentral.Infrastructure.Deployment;
using FactoryCentral.Infrastructure.GitHub;
using Microsoft.Extensions.Configuration;

namespace FactoryCentral.UnitTests;

public sealed class PagesDeploymentTests
{
    private static readonly string Sha = new('a', 40);

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CreatesOrReusesPagesAndVerifiesPinnedArtifact(bool existingSite)
    {
        var alreadyConfigured = existingSite;
        var target = Target();
        var job = new DeploymentJob { DeploymentId = target.Id, Mode = target.Mode, TargetCommitSha = Sha };
        List<string> paths = [];
        string? tagSha = null;
        using var github = new GitHubClientService(null!, new Handler(async request =>
        {
            var path = request.RequestUri!.AbsolutePath;
            var method = request.Method.Method;
            paths.Add($"{method} {path}");
            if (path.EndsWith("/fixture/web"))
                return Ok(new { default_branch = "main" });
            if (path.EndsWith("/pages"))
            {
                if (method == "POST")
                    existingSite = true;
                return existingSite ? Ok(new { build_type = "workflow", html_url = "https://fixture.github.io/web/" }) : Missing();
            }
            if (path.EndsWith("/environments/github-pages"))
                return Ok(new { deployment_branch_policy = new { custom_branch_policies = true } });
            if (path.EndsWith("/deployment-branch-policies"))
                return Ok(new
                {
                    branch_policies = alreadyConfigured
                        ? new[] { new { name = "factory-pages-*", type = "tag" } }
                        : new[] { new { name = "main", type = "branch" } }
                });
            if (path.Contains("/git/ref/tags/"))
                return Missing();
            if (path.EndsWith("/git/refs"))
            {
                var payload = await request.Content!.ReadFromJsonAsync<JsonElement>();
                tagSha = payload.GetProperty("sha").GetString();
                Assert.Equal($"refs/tags/factory-pages-{job.Id:N}", payload.GetProperty("ref").GetString());
                return Ok(new { });
            }
            if (path.EndsWith("/dispatches"))
            {
                var payload = await request.Content!.ReadFromJsonAsync<JsonElement>();
                Assert.Equal($"factory-pages-{job.Id:N}", payload.GetProperty("ref").GetString());
                Assert.Equal(job.Id.ToString("N"), payload.GetProperty("inputs").GetProperty("deployment_id").GetString());
                return Ok(new { workflow_run_id = 1901 });
            }
            if (path.EndsWith("/actions/runs/1901"))
                return Ok(new { head_sha = Sha, display_title = $"Factory Pages {job.Id:N}", @event = "workflow_dispatch",
                    head_branch = $"factory-pages-{job.Id:N}", path = DeploymentPolicy.PagesWorkflow, status = "completed", conclusion = "success" });
            if (path.EndsWith("/jobs"))
                return Ok(new { jobs = new[] { new { name = "build", conclusion = "success" } } });
            return Missing();
        }));
        List<string> probes = [];
        using var verifier = new DeploymentVerifier(new ConfigurationBuilder().Build(), new Handler(request =>
        {
            var path = request.RequestUri!.AbsolutePath;
            probes.Add(path);
            var body = path switch
            {
                "/web/" => "<html><script src=\"app.js\"></script><h1>Application fixture</h1></html>",
                "/web/factory-deployment-sha.txt" => Sha,
                "/web/app.js" => "console.log('fixture');",
                _ => null
            };
            return Task.FromResult(body is null ? Missing() : new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body) });
        }));
        List<string> stages = [];
        var engine = new PagesDeploymentEngine(github, verifier);
        await engine.ExecuteAsync(target, job, "fake-fixture-token", _ => Task.CompletedTask, stage =>
        {
            stages.Add(stage);
            return Task.CompletedTask;
        }, () => Task.CompletedTask, CancellationToken.None, CancellationToken.None);
        Assert.Equal(Sha, tagSha);
        Assert.Equal("Succeeded", job.BuildStatus);
        Assert.Equal("Succeeded", job.DeploymentStatus);
        Assert.Equal("Healthy", job.VerificationStatus);
        Assert.Equal("https://fixture.github.io/web/", job.ApplicationUrl);
        Assert.Contains("/web/app.js", probes);
        Assert.Contains("Verifying", stages);
        Assert.Equal(!alreadyConfigured, paths.Any(path => path.StartsWith("POST ", StringComparison.Ordinal) &&
            path.EndsWith("/deployment-branch-policies", StringComparison.Ordinal)));
        var evidence = JsonSerializer.Deserialize<DeploymentEvidence[]>(job.VerificationJson, DeploymentPolicy.Json);
        Assert.All(evidence!, item => Assert.True(item.Passed));
    }

    [Fact]
    public async Task SuccessfulHttpResponseWithStaleMarkerOrHtmlFallbackForAssetFailsVerification()
    {
        using var verifier = new DeploymentVerifier(new ConfigurationBuilder().Build(), new Handler(request =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(request.RequestUri!.AbsolutePath.EndsWith(".txt")
                    ? new string('b', 40)
                    : "<html><script src=\"app.js\"></script><h1>Application fixture</h1></html>")
            })));
        var result = await verifier.VerifyAsync(Target(), "https://fixture.github.io/web/", Sha, CancellationToken.None);
        Assert.Contains(result, item => item.Check == "Deployed commit" && !item.Passed);
        Assert.Contains(result, item => item.Check == "Static asset" && !item.Passed);
    }

    [Fact]
    public async Task ArchiveDownloadFollowsTrustedGitHubRedirectWithoutLeakingTokenAndRejectsUntrustedTargets()
    {
        var temp = Path.Combine(Path.GetTempPath(), $"fc-zip-{Guid.NewGuid():N}.zip");
        try
        {
            string? redirectedAuth = "unexpected";
            using var github = new GitHubClientService(null!, new Handler(request =>
            {
                if (request.RequestUri!.Host == "api.github.com")
                {
                    Assert.Equal("Bearer", request.Headers.Authorization?.Scheme);
                    var redirect = new HttpResponseMessage(HttpStatusCode.Found);
                    redirect.Headers.Location = new Uri("https://codeload.github.com/fixture/web/legacy.zip/" + Sha);
                    return Task.FromResult(redirect);
                }
                Assert.Equal("codeload.github.com", request.RequestUri.Host);
                redirectedAuth = request.Headers.Authorization?.ToString();
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent([1, 2, 3, 4]) });
            }));
            await github.DownloadDeploymentArchiveAsync("https://github.com/fixture/web", Sha, "fixture-token", temp, CancellationToken.None);
            Assert.Null(redirectedAuth);
            Assert.Equal(new byte[] { 1, 2, 3, 4 }, await File.ReadAllBytesAsync(temp));

            using var untrusted = new GitHubClientService(null!, new Handler(_ =>
            {
                var redirect = new HttpResponseMessage(HttpStatusCode.Found);
                redirect.Headers.Location = new Uri("https://untrusted.example/archive.zip");
                return Task.FromResult(redirect);
            }));
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                untrusted.DownloadDeploymentArchiveAsync("https://github.com/fixture/web", Sha, "fixture-token", temp + ".bad", CancellationToken.None));
        }
        finally
        {
            if (File.Exists(temp)) File.Delete(temp);
            if (File.Exists(temp + ".bad")) File.Delete(temp + ".bad");
        }
    }

    private static DeploymentConfiguration Target() => new()
    {
        Mode = DeploymentModes.Pages, RepositoryUrl = "https://github.com/fixture/web", TargetAuthorized = true,
        ProbesJson = "[{\"path\":\"/\",\"expectedContent\":\"Application fixture\"}]"
    };

    private static HttpResponseMessage Ok(object value) => new(HttpStatusCode.OK) { Content = JsonContent.Create(value) };
    private static HttpResponseMessage Missing() => new(HttpStatusCode.NotFound) { Content = new StringContent("{}") };

    private sealed class Handler(Func<HttpRequestMessage, Task<HttpResponseMessage>> response) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => response(request);
    }
}
