using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using FactoryCentral.Domain.Deployment;
using FactoryCentral.Domain.Requirements;
using FactoryCentral.Infrastructure.GitHub;
using FactoryCentral.Infrastructure.Knowledge;
using FactoryCentral.Infrastructure.Persistence;
using FactoryCentral.Infrastructure.Security;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using static FactoryCentral.Infrastructure.Deployment.DeploymentPolicy;

namespace FactoryCentral.Infrastructure.Deployment;

public sealed partial class DeploymentKnowledgePublisher(IDbContextFactory<FactoryCentralDbContext> database,
    GitHubClientService github, FactoryVaultRegistry vaults, ILogger<DeploymentKnowledgePublisher>? logger = null)
{
    public async Task ProcessAsync(CancellationToken ct)
    {
        await using var db = await database.CreateDbContextAsync(ct);
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var anyNewlyPublished = false;
        var jobs = await db.DeploymentJobs.Where(j => (j.KnowledgeStatus == "Pending" || j.KnowledgeStatus == "AwaitingChecks") &&
            j.KnowledgeRunAfter <= now).OrderBy(j => j.CreatedAt).Take(5).ToArrayAsync(ct);
        foreach (var job in jobs)
        {
            try
            {
                var target = await db.DeploymentConfigurations.FindAsync([job.DeploymentId], ct);
                if (target?.PublishKnowledge != true)
                {
                    job.KnowledgeStatus = "None";
                    await db.SaveChangesAsync(ct);
                    continue;
                }
                await PublishAsync(db, target, job, ct);
                if (job.KnowledgeStatus == "Published")
                    anyNewlyPublished = true;
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                job.KnowledgeAttempts++;
                job.KnowledgeError = SecretRedactor.Redact(e.Message);
                job.KnowledgeRunAfter = now + Math.Min(900_000, 30_000 * (1L << Math.Min(job.KnowledgeAttempts, 5)));
                if (job.KnowledgeAttempts >= 8)
                    job.KnowledgeStatus = "Failed";
            }
            await db.SaveChangesAsync(ct);
        }

        await ReconcileAllProjectsAsync(forceSweep: anyNewlyPublished, ct);
    }

    private async Task PublishAsync(FactoryCentralDbContext db, DeploymentConfiguration target, DeploymentJob job, CancellationToken ct)
    {
        var project = await db.Projects.FindAsync([job.ProjectId], ct) ?? throw new InvalidOperationException("The project is no longer registered.");
        var source = await db.RequirementSources.AsNoTracking().FirstOrDefaultAsync(ct) ?? new RequirementSourceConfig();
        var projectId = project.KnowledgeProjectId;
        Require(projectId is not null && KnowledgeProjectName().IsMatch(projectId), "Link this project to an Atlas project ID before publishing deployment knowledge.");
        Require(source.CredentialId.HasValue, "The central requirement source needs a Knowledge repository credential.");
        var credential = await db.GitHubCredentials.FindAsync([source.CredentialId!.Value], ct);
        Require(credential is not null && !string.IsNullOrWhiteSpace(credential.ProtectedToken), "The Atlas repository credential is unavailable.");
        var token = vaults.GitHubCredentials.UnprotectString(credential!.Id, credential.ProtectedToken);
        var url = $"https://github.com/{source.RepoOwner}/{source.RepoName}";
        var metadata = await github.GetRepositoryInfoAsync(source.RepoOwner, source.RepoName, token, ct);
        var sourceHead = await github.VerifyRemoteBranch(url, source.Branch, token, ct);
        Require(metadata.Exists && sourceHead.Exists && sourceHead.HeadSha is not null && (source.ExpectedRepositoryId is null || source.ExpectedRepositoryId == metadata.Id),
            "The Atlas repository could not be verified against the configured knowledge source.");
        var mode = target.Mode == DeploymentModes.Pages ? "github-pages" : "docker-compose";
        var path = $"docs/deployments/{projectId}/{mode}/{job.CreatedAt}-{job.Id:N}.json";
        var branch = $"knowledge-deployment/{job.Id:N}";
        if (job.KnowledgePullRequestNumber is null)
        {
            var head = await github.VerifyRemoteBranch(url, branch, token, ct);
            Require(head.Error is null, head.Error ?? "");
            if (!head.Exists)
            {
                var payload = await BuildRecordAsync(db, target, job, projectId!, mode, project.CredentialId, ct);
                var created = await github.CreateBranchRefAsync(source.RepoOwner, source.RepoName, branch, sourceHead.HeadSha!, token, ct);
                Require(created.Success, created.Error ?? "Could not create an Atlas publication branch.");
                head = (true, sourceHead.HeadSha, null);
                await CommitAsync(payload, head.HeadSha!);
            }
            else
            {
                var file = await github.GetFileContentAsync(source.RepoOwner, source.RepoName, path, head.HeadSha!, token, ct);
                Require(file.Error is null, file.Error ?? "");
                if (!file.Found)
                {
                    var payload = await BuildRecordAsync(db, target, job, projectId!, mode, project.CredentialId, ct);
                    await CommitAsync(payload, head.HeadSha!);
                }
            }
            var opened = await github.CreateDraftPullRequest(url, $"Record {projectId} {mode} deployment", branch, source.Branch,
                "Records Runner's deployment outcome and verified source commit. The record omits runtime configuration and private infrastructure.",
                token, ct, draft: false);
            Require((opened.Success || opened.Duplicate) && opened.PrNumber.HasValue, opened.Message);
            job.KnowledgePullRequestNumber = opened.PrNumber;
            job.KnowledgePullRequestUrl = opened.PrUrl;
            job.KnowledgeStatus = "AwaitingChecks";
            await db.SaveChangesAsync(ct);

            async Task CommitAsync(string payload, string baseSha)
            {
                var commit = await github.CommitFilesToBranchAsync(source.RepoOwner, source.RepoName, branch, baseSha,
                    [new(path, Encoding.UTF8.GetBytes(payload))], "docs: record Factory Central deployment", token, ct);
                Require(commit.Success, commit.Error ?? "Could not commit the Atlas deployment record.");
            }
        }
        var number = job.KnowledgePullRequestNumber!.Value;
        var info = await github.GetPullRequestConflictInfo(url, number, token, ct);
        Require(info.Found && info.BaseRef == source.Branch && IsSha(info.HeadSha), info.Error ?? "Could not verify the Atlas pull request.");
        if (!info.Merged)
        {
            Require(info.IsOpen, "The Atlas deployment pull request was closed without merging.");
            var diff = await github.GetDeploymentPullFilesAsync(url, number, token, ct);
            var proposed = await github.GetFileContentAsync(source.RepoOwner, source.RepoName, path, info.HeadSha!, token, ct);
            Require(diff is [{ Filename: var proposedPath }] && proposedPath == path && proposed.Found &&
                proposed.Content == await BuildRecordAsync(db, target, job, projectId!, mode, project.CredentialId, ct, create: false),
                "The Atlas deployment pull request changed. Review it on GitHub.");
            var checks = await github.GetPullRequestChecksAsync(source.RepoOwner, source.RepoName, info.HeadSha!, token, ct);
            if (checks.AnyPending)
            {
                job.KnowledgeRunAfter = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() + 30_000;
                return;
            }
            Require(checks.AllPassed, "The Atlas deployment pull request checks failed.");
            var result = await github.MergePullRequest(url, number, info.HeadSha!, "Record verified deployment outcome", token, ct);
            Require(result.Merged, result.Message);
        }
        var published = await github.GetFileContentAsync(source.RepoOwner, source.RepoName, path, source.Branch, token, ct);
        Require(published.Found && published.Content == job.KnowledgePayloadJson, "The deployment record could not be verified on the Atlas branch.");
        job.KnowledgeStatus = "Published";
        job.KnowledgeError = null;
    }

    private async Task<string> BuildRecordAsync(FactoryCentralDbContext db, DeploymentConfiguration target, DeploymentJob job,
        string projectId, string mode, Guid? repoCredential, CancellationToken ct, bool create = true)
    {
        if (job.KnowledgePayloadJson is not null)
            return job.KnowledgePayloadJson;
        Require(create, "The original Atlas deployment record is unavailable.");
        var success = job.VerificationStatus == "Healthy";
        string? repoToken = null;
        if (repoCredential is { } id && await db.GitHubCredentials.FindAsync([id], ct) is { } credential)
            repoToken = vaults.GitHubCredentials.UnprotectString(id, credential.ProtectedToken);
        var candidates = await db.KnowledgeSyncJobs.AsNoTracking().Where(k => k.RepositoryId == job.ProjectId &&
            k.Status == KnowledgeSyncStates.Completed).OrderByDescending(k => k.CreatedAt).Take(50).ToArrayAsync(ct);
        var features = new List<object>();
        foreach (var entry in candidates.Where(k => IsSha(k.MergeCommitSha) && JiraTicket().IsMatch(k.JiraTicketId)))
        {
            var containsImplementation = false;
            if (success)
            {
                var comparison = await github.CompareCommits(target.RepositoryUrl, entry.MergeCommitSha, job.TargetCommitSha!, repoToken, ct);
                containsImplementation = comparison.Found && comparison.Status is "ahead" or "identical";
            }
            features.Add(new { issueKey = entry.JiraTicketId, implementationCommit = entry.MergeCommitSha,
                state = containsImplementation ? "Feature Available" : "Feature Implemented", deployed = containsImplementation });
        }
        var appUrl = success && target.PublishUrl ? job.ApplicationUrl : null;
        var payload = JsonSerializer.Serialize(new
        {
            schemaVersion = "1.0",
            projectId,
            mode,
            architecture = mode == "github-pages" ? "Static site on GitHub Pages" : "Docker Compose application with an isolated project network",
            infrastructure = mode == "github-pages" ? "GitHub-hosted build and static artifact" : "Local Docker host and project-managed storage",
            status = success ? "Feature Deployed" : "Deployment Failed",
            version = success ? job.Id.ToString("N") : null,
            deployedCommitSha = success ? job.TargetCommitSha : null,
            timestamp = DateTimeOffset.FromUnixTimeMilliseconds(job.CompletedAt ?? job.CreatedAt).ToString("O"),
            applicationUrl = appUrl,
            features
        }, Json) + "\n";
        Require(SecretRedactor.Redact(payload) == payload, "The Atlas deployment record contains potentially sensitive data.");
        job.KnowledgePayloadJson = payload;
        await db.SaveChangesAsync(ct);
        return payload;
    }

    [GeneratedRegex(@"^[a-z0-9][a-z0-9-]{0,59}$")]
    private static partial Regex KnowledgeProjectName();
    [GeneratedRegex(@"^[A-Z][A-Z0-9_]{1,14}-[0-9]+$")]
    private static partial Regex JiraTicket();
}
