using System.Text.Json;
using System.IO.Enumeration;
using FactoryCentral.Domain.Deployment;
using FactoryCentral.Infrastructure.GitHub;
using static FactoryCentral.Infrastructure.GitHub.GitHubClientService;

namespace FactoryCentral.Infrastructure.Deployment;

public sealed class PagesDeploymentEngine(GitHubClientService github, DeploymentVerifier verifier)
{
    private const string TagPrefix = "factory-pages-";
    private const string EnvironmentPath = "environments/github-pages";

    public async Task ExecuteAsync(DeploymentConfiguration target, DeploymentJob job, string token,
        Func<string, Task> log, Func<string, Task> stage, Func<Task> persist, CancellationToken ct, CancellationToken userCancellation)
    {
        var sha = job.TargetCommitSha!;
        var tag = $"{TagPrefix}{job.Id:N}";
        var repo = target.RepositoryUrl;
        var (_, repository) = await github.DeploymentRequestAsync(repo, HttpMethod.Get, "", token, null, ct);
        DeploymentPolicy.Require(DeploymentText(repository, "default_branch") == target.SourceBranch,
            "The selected GitHub Pages branch is no longer the default branch.");
        var (status, site) = await github.DeploymentRequestAsync(repo, HttpMethod.Get, "pages", token, null, ct, allowMissing: true);
        if (status == 404)
        {
            target.InitializingPagesSite = true;
            await persist();
            await github.DeploymentRequestAsync(repo, HttpMethod.Post, "pages", token, new { build_type = "workflow" }, ct);
            await log("Enabled GitHub Pages with GitHub Actions as its publishing source.");
        }
        else if (DeploymentText(site, "build_type") != "workflow")
        {
            await github.DeploymentRequestAsync(repo, HttpMethod.Put, "pages", token, new { build_type = "workflow" }, ct);
            await log("Changed the authorized GitHub Pages publishing source to GitHub Actions.");
        }
        var workflow = Uri.EscapeDataString(Path.GetFileName(DeploymentPolicy.PagesWorkflow));
        if (!job.DispatchRequested)
            await EnsureTagPolicyAsync(target, tag, token, log, persist, ct);
        if (job.ExternalRunId is null)
        {
            var (refStatus, reference) = await github.DeploymentRequestAsync(repo, HttpMethod.Get, $"git/ref/tags/{tag}", token, null, ct, allowMissing: true);
            if (refStatus == 404)
                await github.DeploymentRequestAsync(repo, HttpMethod.Post, "git/refs", token, new { @ref = $"refs/tags/{tag}", sha }, ct);
            else
                DeploymentPolicy.Require(DeploymentText(reference.GetProperty("object"), "sha") == sha,
                    "The deployment tag exists at a different commit.");

            await stage("Building");
            if (!job.DispatchRequested)
            {
                job.DispatchRequested = true;
                await persist();
                JsonElement dispatched;
                try
                {
                    (_, dispatched) = await github.DeploymentRequestAsync(repo, HttpMethod.Post, $"actions/workflows/{workflow}/dispatches", token,
                        new { @ref = tag, return_run_details = true, inputs = new { deployment_id = job.Id.ToString("N") } },
                        ct, version: "2026-03-10");
                }
                catch (DeploymentGitHubUnavailable e) when (e.RateLimited)
                {
                    job.DispatchRequested = false;
                    await persist();
                    throw;
                }
                catch (DeploymentGitHubException e) when (e.Status is 400 or 401 or 403 or 404 or 422)
                {
                    job.DispatchRequested = false;
                    job.DeploymentStatus = "Failed";
                    await persist();
                    throw;
                }
                if (dispatched.ValueKind == JsonValueKind.Object && dispatched.TryGetProperty("workflow_run_id", out var runId))
                {
                    job.ExternalRunId = runId.GetInt64();
                    await persist();
                }
            }
            for (var attempt = 0; job.ExternalRunId is null && attempt < 18; attempt++)
            {
                var (_, runs) = await github.DeploymentRequestAsync(repo, HttpMethod.Get,
                    $"actions/workflows/{workflow}/runs?event=workflow_dispatch&head_sha={sha}&per_page=50", token, null, ct);
                foreach (var run in runs.GetProperty("workflow_runs").EnumerateArray())
                    if (DeploymentText(run, "head_sha") == sha && DeploymentText(run, "display_title") == $"Factory Pages {job.Id:N}")
                    {
                        job.ExternalRunId = run.GetProperty("id").GetInt64();
                        await persist();
                        break;
                    }
                if (job.ExternalRunId is null)
                    await Task.Delay(TimeSpan.FromSeconds(5), ct);
            }
        }
        DeploymentPolicy.Require(job.ExternalRunId.HasValue, "GitHub Actions did not return a run for the deployment tag. Confirm Actions permissions and environment rules.");
        var id = job.ExternalRunId!.Value;
        try
        {
            await stage(job.Operation == "Rollback" ? "RollingBack" : "Deploying");
            await log($"GitHub Actions run {id} for {sha}.");
            var verifiedRun = false;
            for (var attempt = 0; attempt < 100; attempt++)
            {
                var (_, run) = await github.DeploymentRequestAsync(repo, HttpMethod.Get, $"actions/runs/{id}", token, null, ct);
                var matches = DeploymentText(run, "head_sha") == sha && DeploymentText(run, "event") == "workflow_dispatch" &&
                    DeploymentText(run, "head_branch") == tag && DeploymentText(run, "display_title") == $"Factory Pages {job.Id:N}" &&
                    DeploymentText(run, "path")?.Split('@')[0] == DeploymentPolicy.PagesWorkflow;
                if (!matches && attempt < 5)
                {
                    await Task.Delay(TimeSpan.FromSeconds(3), ct);
                    continue;
                }
                DeploymentPolicy.Require(matches, "The Actions run does not match the pinned source and job.");
                if (DeploymentText(run, "status") == "completed")
                {
                    var (_, jobs) = await github.DeploymentRequestAsync(repo, HttpMethod.Get, $"actions/runs/{id}/jobs", token, null, ct);
                    var build = jobs.GetProperty("jobs").EnumerateArray().FirstOrDefault(j => DeploymentText(j, "name") == "build");
                    job.BuildStatus = DeploymentText(build, "conclusion") == "success" ? "Succeeded" : "Failed";
                    var successful = DeploymentText(run, "conclusion") == "success";
                    job.DeploymentStatus = successful ? "Succeeded" : "Failed";
                    try
                    {
                        foreach (var part in await github.GetDeploymentRunLogsAsync(repo, id, token, ct))
                            await log(part);
                    }
                    catch (Exception e) when (e is not OperationCanceledException)
                    {
                        await log("GitHub Actions logs could not be retrieved.");
                    }
                    DeploymentPolicy.Require(successful && job.BuildStatus == "Succeeded", $"GitHub Actions run {id} did not succeed.");
                    verifiedRun = true;
                    break;
                }
                await Task.Delay(TimeSpan.FromSeconds(8), ct);
            }
            DeploymentPolicy.Require(verifiedRun, $"GitHub Actions run {id} is still active. Retry monitoring after it finishes.");
            await stage("Verifying");
            (_, site) = await github.DeploymentRequestAsync(repo, HttpMethod.Get, "pages", token, null, ct);
            var url = DeploymentText(site, "html_url");
            DeploymentPolicy.Require(Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Scheme == "https" && uri.Query.Length == 0 &&
                uri.Fragment.Length == 0 && uri.UserInfo.Length == 0, "GitHub did not return a valid HTTPS Pages URL.");
            job.ApplicationUrl = url!.TrimEnd('/') + "/";
            for (var attempt = 0; attempt < 12; attempt++)
            {
                var evidence = await verifier.VerifyAsync(target, job.ApplicationUrl, sha, ct);
                evidence.Insert(0, new("GitHub Actions", true, $"Verified successful run {id} for {sha}."));
                job.VerificationJson = JsonSerializer.Serialize(evidence, DeploymentPolicy.Json);
                if (evidence.All(e => e.Passed))
                {
                    job.VerificationStatus = "Healthy";
                    return;
                }
                if (attempt < 11)
                    await Task.Delay(TimeSpan.FromSeconds(8), ct);
            }
            job.VerificationStatus = "Unhealthy";
            throw new InvalidOperationException("GitHub Actions finished, but the actual Pages application failed verification.");
        }
        catch (OperationCanceledException) when (userCancellation.IsCancellationRequested)
        {
            await CancelRunAsync(repo, id, token);
            throw;
        }
    }

    private async Task EnsureTagPolicyAsync(DeploymentConfiguration target, string tag, string token, Func<string, Task> log,
        Func<Task> persist, CancellationToken ct)
    {
        var repo = target.RepositoryUrl;
        var (status, environment) = await github.DeploymentRequestAsync(repo, HttpMethod.Get, EnvironmentPath, token, null, ct, allowMissing: true);
        if (status != 404 && environment.TryGetProperty("deployment_branch_policy", out var restriction) &&
            restriction.ValueKind == JsonValueKind.Object)
        {
            var path = $"{EnvironmentPath}/deployment-branch-policies";
            if (restriction.TryGetProperty("custom_branch_policies", out var custom) && custom.ValueKind == JsonValueKind.True)
            {
                var (_, policies) = await github.DeploymentRequestAsync(repo, HttpMethod.Get, $"{path}?per_page=100", token, null, ct);
                var matches = policies.GetProperty("branch_policies").EnumerateArray().Any(policy =>
                    DeploymentText(policy, "type") == "tag" && DeploymentText(policy, "name") is { } pattern &&
                    FileSystemName.MatchesSimpleExpression(pattern, tag, ignoreCase: false));
                if (!matches && target.InitializingPagesSite)
                {
                    await github.DeploymentRequestAsync(repo, HttpMethod.Post, path, token, new { name = $"{TagPrefix}*", type = "tag" }, ct);
                    await log("Enabled Factory Central deployment tags for the new Pages site.");
                    matches = true;
                }
                DeploymentPolicy.Require(matches, "The github-pages environment must allow the Factory Central deployment tag pattern factory-pages-*.");
            }
            else
            {
                throw new InvalidOperationException("The github-pages environment is restricted to protected branches. Authorize the Factory Central tag pattern through GitHub environment settings.");
            }
        }
        if (target.InitializingPagesSite && status != 404)
        {
            target.InitializingPagesSite = false;
            await persist();
        }
    }

    private async Task CancelRunAsync(string repo, long runId, string token)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        try { await github.DeploymentRequestAsync(repo, HttpMethod.Post, $"actions/runs/{runId}/cancel", token, null, timeout.Token); }
        catch (Exception e) when (e is HttpRequestException or InvalidOperationException or OperationCanceledException) { }
    }
}
