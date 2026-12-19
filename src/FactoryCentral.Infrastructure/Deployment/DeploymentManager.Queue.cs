using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using FactoryCentral.Domain.ControlCenter;
using FactoryCentral.Domain.Deployment;
using FactoryCentral.Infrastructure.ControlCenter;
using FactoryCentral.Infrastructure.GitHub;
using FactoryCentral.Infrastructure.Persistence;
using FactoryCentral.Infrastructure.Security;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using static FactoryCentral.Infrastructure.Deployment.DeploymentPolicy;

namespace FactoryCentral.Infrastructure.Deployment;

public sealed partial class DeploymentManager
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!configuration.GetValue("Factory:Deployments:Enabled", true))
            return;
        logger.LogInformation("Deployment queue started.");
        Directory.CreateDirectory(workspace.Root);
        FileStream owner;
        try
        {
            owner = new FileStream(Path.Combine(workspace.Root, ".runner.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        }
        catch (IOException)
        {
            logger.LogWarning("The deployment workspace is in use by another Runner.");
            return;
        }
        await using (owner)
        {
            await using (var db = await database.CreateDbContextAsync(stoppingToken))
            {
                await db.DeploymentJobs.Where(j => Processing.Contains(j.Status)).ExecuteUpdateAsync(update =>
                    update.SetProperty(j => j.Status, j => j.CancelRequested ? "Cancelled" : "Pending")
                        .SetProperty(j => j.RunAfter, 0L), stoppingToken);
            }
            try
            {
                while (!stoppingToken.IsCancellationRequested)
                {
                    try
                    {
                        await DispatchAsync(stoppingToken);
                        if (_nextObservation <= Now)
                        {
                            _nextObservation = Now + Math.Clamp(configuration.GetValue("Factory:Deployments:MergePollSeconds", 30), 10, 600) * 1000L;
                            await ObserveMergesAsync(stoppingToken);
                            await knowledge.ProcessAsync(stoppingToken);
                        }
                    }
                    catch (Exception e) when (e is not OperationCanceledException)
                    {
                        logger.LogWarning("Deployment queue polling failed: {Reason}", SecretRedactor.Redact(e.Message));
                    }
                    await _signal.WaitAsync(TimeSpan.FromSeconds(3), stoppingToken);
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
            finally
            {
                await Task.WhenAll(_projectRuns.Values);
            }
        }
    }

    private async Task DispatchAsync(CancellationToken stoppingToken)
    {
        var limit = Math.Clamp(configuration.GetValue("Factory:Deployments:Concurrency", 2), 1, 8);
        if (_projectRuns.Count >= limit)
            return;
        await _mutations.WaitAsync(stoppingToken);
        try
        {
            await using var db = await database.CreateDbContextAsync(stoppingToken);
            var now = Now;
            var candidates = await db.DeploymentJobs.AsNoTracking().Where(j => Dispatchable.Contains(j.Status) && j.RunAfter <= now)
                .OrderByDescending(j => j.DispatchRequested).ThenBy(j => j.CreatedAt).Take(100).ToArrayAsync(stoppingToken);
            foreach (var candidate in candidates)
            {
                if (_projectRuns.Count >= limit)
                    break;
                var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                if (!_projectRuns.TryAdd(candidate.ProjectId, completion.Task))
                    continue;
                _ = RunAndReleaseAsync(candidate, completion, stoppingToken);
            }
        }
        finally { _mutations.Release(); }
    }

    private async Task RunAndReleaseAsync(DeploymentJob candidate, TaskCompletionSource completion, CancellationToken stop)
    {
        using var userCancellation = new CancellationTokenSource();
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(stop, userCancellation.Token);
        _running[candidate.Id] = userCancellation;
        try
        {
            await RunJobAsync(candidate.Id, stop, userCancellation.Token, linked.Token);
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        catch (Exception e)
        {
            logger.LogError("Deployment job {Job} interrupted: {Reason}", candidate.Id, SecretRedactor.Redact(e.Message));
        }
        finally
        {
            _running.TryRemove(candidate.Id, out _);
            _projectRuns.TryRemove(candidate.ProjectId, out _);
            completion.SetResult();
            Wake();
        }
    }

    private async Task RunJobAsync(Guid id, CancellationToken stop, CancellationToken userCancellation, CancellationToken ct)
    {
        await using var db = await database.CreateDbContextAsync(stop);
        var job = await db.DeploymentJobs.FindAsync([id], stop);
        if (job is null || !Dispatchable.Contains(job.Status))
            return;
        var target = await db.DeploymentConfigurations.FindAsync([job.DeploymentId], stop);
        if (target is null)
            return;
        var priorStatus = job.Status;
        var project = await db.Projects.FindAsync([target.ProjectId], stop);
        using var writes = new SemaphoreSlim(1, 1);
        string? token = null;
        string?[] secretValues = [];
        try
        {
            if (job.CancelRequested)
            {
                await Finish("Cancelled");
                return;
            }
            Require(project is not null && CanonicalRepository(project.GitHubUrl) == target.RepositoryUrl, "The registered deployment repository changed.");
            Require(target.Revision == job.ConfigurationRevision, "Deployment settings changed. Queue a new deployment to use the updated configuration.");
            token = await TokenAsync(db, project!, ct);
            if (job.Operation != "Analyze" || job.PlanApproved)
                Require(target.TargetAuthorized, "Authorize this deployment target before executing operations.");

            var saved = job.RestoreFrom is { } restore ? await db.DeploymentJobs.AsNoTracking().FirstOrDefaultAsync(j => j.Id == restore, ct) : null;
            if (job.Operation is "Start" or "Stop" or "Restart" or "Redeploy")
                Require(target.CurrentJobId == job.RestoreFrom, "The verified deployment changed while the action was queued. Queue the action again.");
            if (saved is not null)
            {
                Require(saved.DeploymentId == target.Id && saved.VerificationStatus == "Healthy", "The requested history entry is not a verified deployment.");
                job.RuntimeHash = saved.RuntimeHash;
                job.SnapshotBound = true;
            }

            if (job.DispatchRequested && job.DeploymentStatus == "Pending")
                Require(target.Mode == DeploymentModes.Pages, "Only Pages deployments have a remote workflow run.");
            if (priorStatus == "WaitingForMerge" || (job.PreparedHeadSha is not null && !job.SnapshotBound))
            {
                if (job.PullRequestNumber is null)
                    await PreparePullRequestAsync(job, target, ReadPlan(job), token, Stage, Persist, ct);
                if (!await ObservePreparedMergeAsync(job, target, token, Persist, Log, ct))
                {
                    job.ErrorMessage = null;
                    job.RunAfter = Now + 12_000;
                    await Stage("WaitingForMerge");
                    return;
                }
            }

            var branch = await github.VerifyRemoteBranch(target.RepositoryUrl, target.SourceBranch, token, ct, deployment: true);
            if (branch.Error is not null)
                throw new InvalidOperationException(branch.Error);
            if (!branch.Exists || !IsSha(branch.HeadSha))
            {
                job.ErrorMessage = "The repository has no source commit on the deployment branch.";
                await Finish("Skipped");
                return;
            }
            job.TargetCommitSha ??= branch.HeadSha;
            job.StartedAt ??= Now;
            var sha = job.TargetCommitSha!;
            Require(IsSha(sha), "Deployment requires a full pinned commit SHA.");
            if (!job.DispatchRequested && saved is null && sha != branch.HeadSha)
                await RequireAncestorAsync(target, sha, branch.HeadSha!, token, ct);
            if (!job.DispatchRequested && saved is null && target.CurrentCommitSha is { } current && current != sha)
            {
                var relation = await github.CompareCommits(target.RepositoryUrl, current, sha, token, ct, deployment: true);
                if (!relation.Found || relation.Status is not "ahead")
                {
                    job.ErrorMessage = "The candidate cannot advance the current verified deployment. Select Rollback to restore older history.";
                    await Finish("Superseded");
                    return;
                }
            }
            await Persist();

            var source = await devops.InspectAsync(target, sha, token, ct);
            if (!IsReady(source.Paths, JsonSerializer.Deserialize<string[]>(target.ReadinessFilesJson, Json) ?? []))
            {
                job.ErrorMessage = "The pinned source does not meet the first deployment readiness criteria.";
                await Finish("Skipped");
                return;
            }
            DeploymentRuntime? runtime;
            try
            {
                runtime = DevOpsAgent.InspectRuntime(target, source);
            }
            catch (Exception e) when (!job.SnapshotBound && !job.PlanApproved && target.Mode == DeploymentModes.Compose &&
                e is InvalidOperationException or YamlDotNet.Core.YamlException)
            {
                runtime = null;
                var msg = "Existing Compose configuration requires review. " + e.Message;
                if (!job.Logs.Contains(msg, StringComparison.Ordinal))
                    await Log(msg);
            }
            var sensitiveMerge = false;
            if (!job.PlanApproved && !job.SnapshotBound && job.SourcePullRequestNumber is int sourcePr)
            {
                var changed = await github.GetDeploymentPullFilesAsync(target.RepositoryUrl, sourcePr, token, ct);
                sensitiveMerge = changed.Any(f => SensitivePath().IsMatch(f.Filename));
            }
            if (job.SnapshotBound)
                Require(runtime is not null && runtime.Hash == job.RuntimeHash, "The pinned configuration differs from the verified or reviewed deployment.");
            else if (job.PlanApproved && job.PlanJson is not null)
            {
                var plan = ReadPlan(job);
                runtime = DevOpsAgent.InspectRuntime(target, source, plan);
                Require(runtime is not null && runtime.Hash == job.RuntimeHash, "Configuration changed after the deployment plan was approved.");
                if (plan.Files.Length > 0)
                {
                    await PreparePullRequestAsync(job, target, plan, token, Stage, Persist, ct);
                    job.RunAfter = Now + 10_000;
                    await Stage("WaitingForMerge");
                    return;
                }
                job.SnapshotBound = true;
            }
            else if (job.Operation == "Analyze" || runtime is null || runtime.Hash != target.ApprovedRuntimeHash || sensitiveMerge || job.Trigger == "Recovery")
            {
                await Stage("Analyzing");
                string? failure = null;
                if (job.Trigger == "Recovery" && job.RecoveryOf is { } failedId &&
                    await db.DeploymentJobs.AsNoTracking().FirstOrDefaultAsync(j => j.Id == failedId, ct) is { } failed)
                    failure = $"{failed.ErrorMessage}\n{failed.Logs}";
                var plan = await devops.AnalyzeAsync(target, job, source, failure, Persist, ct);
                runtime = DevOpsAgent.InspectRuntime(target, source, plan)!;
                var sensitive = sensitiveMerge || plan.RequiresExplicitApproval || plan.Files.Any(f => SensitiveConfig().IsMatch(f.Content));
                if (!sensitive && target.Mode == DeploymentModes.Compose && target.CurrentCommitSha is { } last && runtime.Hash != target.ApprovedRuntimeHash)
                {
                    var deployed = await devops.InspectAsync(target, last, token, ct);
                    sensitive = HasInfrastructureChanges(deployed, source, plan);
                }
                plan = plan with { RequiresExplicitApproval = sensitive };
                job.PlanJson = JsonSerializer.Serialize(plan, Json);
                job.RuntimeHash = runtime.Hash;
                var autoApproveSetting = await db.Settings.AsNoTracking()
                    .Where(s => s.Key == ControlCenterStore.AutoApproveDeploymentsSettingKey)
                    .Select(s => s.Value)
                    .FirstOrDefaultAsync(ct);
                var autoApprovePolicy = target.AutoApprove || string.Equals(autoApproveSetting, "true", StringComparison.OrdinalIgnoreCase);
                var automaticallyApproved = target.TargetAuthorized && job.Operation != "Analyze" &&
                    (autoApprovePolicy || (!sensitive && (target.AutoBootstrap || job.Trigger == "Recovery")));
                if (!automaticallyApproved)
                {
                    job.ErrorMessage = null;
                    await Stage("AwaitingApproval");
                    return;
                }
                job.PlanApproved = true;
                await Persist();
                if (plan.Files.Length > 0)
                {
                    await PreparePullRequestAsync(job, target, plan, token, Stage, Persist, ct);
                    job.RunAfter = Now + 10_000;
                    await Stage("WaitingForMerge");
                    return;
                }
                if (job.Trigger == "Recovery")
                    throw new InvalidOperationException("The DevOps agent found no deployment configuration change to retry.");
                job.SnapshotBound = true;
            }

            Require(runtime is not null, "The deployment configuration is missing.");
            job.RuntimeHash = runtime!.Hash;
            job.SnapshotBound = true;
            if (!job.DispatchRequested)
                job.PreviousCommitSha = target.CurrentCommitSha;
            job.ErrorMessage = null;
            await Persist();
            if (target.Mode == DeploymentModes.Compose)
            {
                var variables = await VariablesAsync(db, target, ct);
                secretValues = variables.Values.Cast<string?>().ToArray();
                var checkout = await workspace.CheckoutAsync(target, job, token, ct);
                foreach (var (path, content) in source.Configuration.Where(p => IsDeploymentFile(p.Key)))
                    Require(DeploymentWorkspace.ReadText(checkout, path)?.ReplaceLineEndings("\n") == content.ReplaceLineEndings("\n"),
                        $"The downloaded configuration '{path}' does not match the approved Git tree.");
                await docker.ExecuteAsync(target, job, checkout, runtime.ComposeFile!, variables, Log, Stage, ct);
            }
            else
            {
                Require(!string.IsNullOrWhiteSpace(token), "Pages deployment requires a server-side GitHub repository credential.");
                await pages.ExecuteAsync(target, job, token!, Log, Stage, Persist, ct, userCancellation);
            }
            if (job.Operation == "Stop")
            {
                target.Status = "Stopped";
                await Finish("Stopped");
                return;
            }
            Require(job.VerificationStatus == "Healthy", "Deployment verification has not passed.");
            if (target.CurrentCommitSha != sha)
                target.PreviousCommitSha = target.CurrentCommitSha;
            target.CurrentCommitSha = sha;
            target.CurrentJobId = job.Id;
            target.ApplicationUrl = job.ApplicationUrl;
            target.ApprovedRuntimeHash = runtime.Hash;
            target.Status = "Running";
            target.LastDeploymentAt = Now;
            job.KnowledgeStatus = target.PublishKnowledge ? "Pending" : "None";
            await Finish("Running");
            await PromotePostDeployVerifiedDeliveriesAsync(target.ProjectId, sha, ct);
        }
        catch (DevOpsWorkerUnavailable e)
        {
            job.ErrorMessage = e.Message;
            job.RunAfter = Now + 15_000;
            await Stage("WaitingForWorker");
        }
        catch (DeploymentGitHubUnavailable e)
        {
            var changed = job.ErrorMessage != e.Message;
            job.ErrorMessage = e.Message;
            job.RunAfter = e.RetryAt.ToUnixTimeMilliseconds();
            await Stage("WaitingForGitHub");
            if (changed)
                await Log(e.Message);
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException) when (userCancellation.IsCancellationRequested)
        {
            if (job.Status is "Building" or "Deploying" or "Verifying" or "RollingBack")
                target.Status = "VerificationIncomplete";
            await Finish("Cancelled");
        }
        catch (Exception e)
        {
            var runtimeFailure = job.Status is "Building" or "Deploying" or "Verifying" or "RollingBack";
            var missingVar = ExtractMissingVariableName(e.Message);
            var recoverableMissingNonSecret = missingVar is not null && !SecretKey().IsMatch(missingVar);
            job.ErrorMessage = SecretRedactor.Redact(e.Message, [token, .. secretValues]);
            await Log(job.ErrorMessage);
            if (runtimeFailure)
            {
                target.Status = job.VerificationStatus == "Unhealthy" ? "Unhealthy" : "Failed";
                if (target.PublishKnowledge)
                    job.KnowledgeStatus = "Pending";
            }
            if ((runtimeFailure || recoverableMissingNonSecret) && !job.CancelRequested && job.Operation == "Deploy" && job.SnapshotBound &&
                job.RetryCount < target.MaxRecoveryAttempts && target.TargetAuthorized &&
                (!job.DispatchRequested || job.DeploymentStatus != "Pending"))
            {
                var retry = NewJob(target, "Deploy", "Recovery", job.TargetCommitSha, $"recovery:{job.Id:N}");
                if (!await db.DeploymentJobs.AnyAsync(j => j.DeploymentId == retry.DeploymentId && j.EventKey == retry.EventKey, CancellationToken.None))
                {
                    retry.RecoveryOf = job.Id;
                    retry.RetryCount = job.RetryCount + 1;
                    retry.RunAfter = Now + 5000;
                    db.DeploymentJobs.Add(retry);
                }
            }
            await Finish("Failed");
        }

        async Task Finish(string status)
        {
            job.CompletedAt = Now;
            await Stage(status);
        }

        async Task Stage(string status)
        {
            job.Status = status;
            if (status is "Building" or "Deploying" or "Verifying" or "RollingBack")
                target.Status = status;
            await Persist();
            await Broadcast(job);
        }

        async Task Persist()
        {
            await writes.WaitAsync(CancellationToken.None);
            try { await db.SaveChangesAsync(CancellationToken.None); }
            finally { writes.Release(); }
        }

        async Task Log(string line)
        {
            var safe = SecretRedactor.Redact(line, [token, .. secretValues]);
            await writes.WaitAsync(CancellationToken.None);
            try
            {
                job.Logs += $"[{DateTimeOffset.UtcNow:O}] {safe.TrimEnd()}\n";
                if (job.Logs.Length > 128_000)
                    job.Logs = job.Logs[^128_000..];
                await db.SaveChangesAsync(CancellationToken.None);
            }
            finally { writes.Release(); }
            await Broadcast(job, safe);
        }
    }

    private async Task RequireAncestorAsync(DeploymentConfiguration target, string ancestor, string head, string? token, CancellationToken ct)
    {
        var relation = await github.CompareCommits(target.RepositoryUrl, ancestor, head, token, ct, deployment: true);
        Require(relation.Found && relation.Status is "ahead" or "identical", "The pinned commit is not part of the configured deployment branch.");
    }

    private async Task PreparePullRequestAsync(DeploymentJob job, DeploymentConfiguration target, DeploymentPlan plan, string? token,
        Func<string, Task> stage, Func<Task> persist, CancellationToken ct)
    {
        Require(job.PlanApproved && plan.Files.Length > 0 && !string.IsNullOrWhiteSpace(token),
            "Preparing deployment files requires an approved plan and a write-enabled GitHub credential.");
        await stage("PreparingConfiguration");
        ValidatePlan(plan, target.Mode);
        var branch = ManagedBranchPrefix + job.Id.ToString("N");
        GitHubClientService.TryParseOwnerRepo(target.RepositoryUrl, out var owner, out var repo);
        var upstream = await github.VerifyRemoteBranch(target.RepositoryUrl, branch, token, ct, deployment: true);
        var sha = job.TargetCommitSha!;
        Require(upstream.Error is null, upstream.Error ?? "");
        if (!upstream.Exists)
        {
            var created = await github.CreateBranchRefAsync(owner, repo, branch, sha, token!, ct, deployment: true);
            Require(created.Success, created.Error ?? "Unable to create a deployment configuration branch.");
        }
        if (upstream.HeadSha is null || upstream.HeadSha == sha)
        {
            var files = plan.Files.Select(f => new GitHubClientService.CommitFileEntry(f.Path, Encoding.UTF8.GetBytes(f.Content))).ToArray();
            var written = await github.CommitFilesToBranchAsync(owner, repo, branch, sha, files,
                "Prepare Factory Central deployment configuration", token!, ct, deployment: true);
            if (!written.Success && target.Mode == DeploymentModes.Pages && string.Equals(written.Error, "Not Found", StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("GitHub could not write the Pages workflow. Check repository access and Workflows write permission on the credential.");
            Require(written.Success && IsSha(written.NewCommitSha), written.Error ?? "Unable to commit the reviewed deployment files.");
            job.PreparedHeadSha = written.NewCommitSha;
            await persist();
        }
        else
        {
            await RequirePreparedFilesAsync(target, plan, sha, upstream.HeadSha, token, ct, exactDiff: true);
            job.PreparedHeadSha = upstream.HeadSha;
            await persist();
        }
        var pull = await github.CreateDraftPullRequest(target.RepositoryUrl, $"Prepare {target.Mode} deployment", branch, target.SourceBranch,
            "Factory Central prepared deployment configuration for review. Merge after the repository's review and checks pass. Runner verifies the merged files and tests the application before recording a successful deployment.",
            token!, ct, draft: false, deployment: true);
        Require((pull.Success || pull.Duplicate) && pull.PrNumber.HasValue && pull.HeadSha == job.PreparedHeadSha, pull.Message);
        job.PullRequestNumber = pull.PrNumber;
        job.PullRequestUrl = pull.PrUrl;
        await persist();
    }

    private async Task<bool> ObservePreparedMergeAsync(DeploymentJob job, DeploymentConfiguration target, string? token,
        Func<Task> persist, Func<string, Task> log, CancellationToken ct)
    {
        Require(job.PullRequestNumber.HasValue && token is not null, "A deployment configuration pull request or credential is missing.");
        var number = job.PullRequestNumber!.Value;
        var pr = await github.GetPullRequestConflictInfo(target.RepositoryUrl, number, token!, ct, deployment: true);
        Require(pr.Found, pr.Error ?? "The deployment configuration pull request is unavailable.");
        Require(pr.BaseRef == target.SourceBranch && pr.HeadSha == job.PreparedHeadSha,
            "The deployment pull request differs from the reviewed head or base branch.");
        Require(pr.Merged || pr.IsOpen, "The deployment configuration pull request closed without merging.");
        if (job.ReviewedHeadSha != job.PreparedHeadSha)
        {
            var plan = ReadPlan(job);
            await RequirePreparedFilesAsync(target, plan, job.TargetCommitSha!, job.PreparedHeadSha!, token, ct, exactDiff: true);
            job.ReviewSummary = await devops.ReviewAsync(target, job, plan, persist, ct);
            job.ReviewedHeadSha = job.PreparedHeadSha;
            await persist();
            await log($"DevOps reviewed configuration head {job.ReviewedHeadSha}. {job.ReviewSummary}");
        }
        GitHubClientService.TryParseOwnerRepo(target.RepositoryUrl, out var owner, out var repo);
        var checks = await github.GetPullRequestChecksAsync(owner, repo, job.ReviewedHeadSha!, token, ct, deployment: true);
        if (checks.AnyPending)
            return false;
        Require(checks.AllPassed, $"Deployment configuration did not pass GitHub checks. {checks.Summary}");
        string? mergeSha;
        if (pr.Merged)
        {
            var result = await github.GetPullRequestStatus(target.RepositoryUrl, number, token!, ct, deployment: true);
            Require(result.Merged, "GitHub did not confirm the configuration pull request merge.");
            mergeSha = result.MergeCommitSha;
        }
        else
        {
            var canMerge = configuration.GetValue("Factory:PrAutomation:Enabled", true) &&
                configuration.GetValue("Factory:PrAutomation:AutoMergeEnabled", true) &&
                pr.Classification is not ("pending" or "conflicted") && pr.MergeableState is not ("dirty" or "blocked");
            if (!canMerge)
                return false;
            var outcome = await github.MergePullRequest(target.RepositoryUrl, number, job.ReviewedHeadSha!,
                $"Prepare {target.Mode} deployment", token!, ct, deployment: true);
            if (!outcome.Merged)
                return false;
            mergeSha = outcome.MergeSha;
        }
        Require(IsSha(mergeSha), "GitHub did not confirm the configuration merge commit.");
        await RequirePreparedFilesAsync(target, ReadPlan(job), job.TargetCommitSha!, mergeSha!, token, ct, exactDiff: false);
        job.TargetCommitSha = mergeSha;
        job.SnapshotBound = true;
        return true;
    }

    private async Task RequirePreparedFilesAsync(DeploymentConfiguration target, DeploymentPlan plan, string baseSha, string sha,
        string? token, CancellationToken ct, bool exactDiff)
    {
        GitHubClientService.TryParseOwnerRepo(target.RepositoryUrl, out var owner, out var repo);
        if (exactDiff)
        {
            var diff = await github.CompareCommits(target.RepositoryUrl, baseSha, sha, token, ct, deployment: true);
            Require(diff.Found && diff.Status == "ahead" && diff.AheadBy == 1 &&
                diff.Files.Select(f => f.Filename).ToHashSet(StringComparer.Ordinal).SetEquals(plan.Files.Select(f => f.Path)),
                "The deployment configuration branch contains unreviewed changes.");
        }
        foreach (var expected in plan.Files)
        {
            var file = await github.GetFileContentAsync(owner, repo, expected.Path, sha, token, ct, deployment: true);
            Require(file.Found && file.Content == expected.Content, $"Merged or prepared file '{expected.Path}' differs from the approved plan.");
        }
    }

    private async Task ObserveMergesAsync(CancellationToken ct)
    {
        await using var db = await database.CreateDbContextAsync(ct);
        var targets = await db.DeploymentConfigurations.AsNoTracking().Where(t => t.TargetAuthorized &&
            (t.AutoDeploy || (t.AutoBootstrap && t.CurrentCommitSha == null))).ToArrayAsync(ct);
        logger.LogDebug("Checking merged pull requests for {TargetCount} automatic deployment targets.", targets.Length);
        foreach (var target in targets)
        {
            if (_projectRuns.ContainsKey(target.ProjectId) || await db.DeploymentJobs.AnyAsync(j => j.DeploymentId == target.Id &&
                (!Terminal.Contains(j.Status) || (j.DispatchRequested && j.DeploymentStatus == "Pending")), ct))
                continue;
            try
            {
                var project = await db.Projects.AsNoTracking().FirstOrDefaultAsync(p => p.Id == target.ProjectId, ct);
                if (project is null || CanonicalRepository(project.GitHubUrl) != target.RepositoryUrl)
                    continue;
                var token = await TokenAsync(db, project, ct);
                var since = target.ObserveAfter;
                var merges = await github.ListDeploymentMergesAsync(target.RepositoryUrl, target.SourceBranch, since, token, ct);
                logger.LogDebug("GitHub returned {MergeCount} merged pull requests for deployment target {Target}.", merges.Count, target.Id);
                foreach (var merge in merges.Where(m => IsSha(m.Sha) && !m.Head.StartsWith(ManagedBranchPrefix, StringComparison.Ordinal))
                    .OrderByDescending(m => m.MergedAt).ThenByDescending(m => m.Number))
                {
                    var eventKey = $"merge:{merge.Sha}";
                    if (await db.DeploymentJobs.AnyAsync(j => j.DeploymentId == target.Id && j.EventKey == eventKey, ct))
                        break;
                    if (target.CurrentCommitSha == merge.Sha)
                        break;
                    var changed = await github.GetDeploymentPullFilesAsync(target.RepositoryUrl, merge.Number, token, ct);
                    if (changed.Length == 0 || changed.All(f => IsDocumentation(f.Filename)))
                        continue;
                    await _mutations.WaitAsync(ct);
                    try
                    {
                        var live = await db.DeploymentConfigurations.AsNoTracking().FirstOrDefaultAsync(t => t.Id == target.Id, ct);
                        if (live?.Revision != target.Revision || await db.DeploymentJobs.AnyAsync(j => j.DeploymentId == target.Id &&
                            (j.EventKey == eventKey || !Terminal.Contains(j.Status)), ct))
                            break;
                        var job = NewJob(target, "Deploy", target.CurrentCommitSha is null && target.AutoBootstrap ? "Bootstrap" : "MergedPullRequest", merge.Sha, eventKey);
                        job.SourcePullRequestNumber = merge.Number;
                        job.PullRequestUrl = merge.Url;
                        db.DeploymentJobs.Add(job);
                        await db.SaveChangesAsync(ct);
                        logger.LogInformation("Queued deployment {Job} for merged PR {PullRequest} at {Commit}.", job.Id, merge.Number, merge.Sha);
                        await Broadcast(job);
                        Wake();
                    }
                    finally { _mutations.Release(); }
                    break;
                }
            }
            catch (DeploymentGitHubUnavailable e)
            {
                _nextObservation = e.RetryAt.ToUnixTimeMilliseconds();
                logger.LogInformation("Deployment merge polling will resume at {RetryAt}. {Reason}", e.RetryAt, e.Message);
                break;
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                logger.LogWarning("Deployment merge observation for {Target} failed: {Reason}", target.Id, SecretRedactor.Redact(e.Message));
            }
        }
    }

    private async Task PromotePostDeployVerifiedDeliveriesAsync(Guid projectId, string deployedSha, CancellationToken ct)
    {
        if (controlCenter is null || qualityGates is null)
            return;

        try
        {
            await using var db = await database.CreateDbContextAsync(ct);
            var candidates = await db.TaskDeliveries.AsNoTracking()
                .Where(d => d.RepositoryId == projectId && d.MergedAt != null &&
                            (d.DeployedVerifiedAt == null || d.DeployedCommitSha != deployedSha))
                .ToListAsync(ct);

            foreach (var d in candidates)
            {
                var expectedSha = d.MergeCommitSha ?? d.RemoteCommitSha;
                if (!string.IsNullOrWhiteSpace(expectedSha) &&
                    !string.Equals(expectedSha, deployedSha, StringComparison.OrdinalIgnoreCase))
                    continue;

                var eval = await qualityGates.EvaluateTaskAsync(d.TaskId, "post_deploy", ct);
                if (eval is not null && eval.DoneEligible)
                {
                    controlCenter.UpdateDeliveryPipelineStage(
                        d.TaskId,
                        Domain.Execution.PipelineStages.DeployedAndVerified,
                        deployedCommitSha: deployedSha,
                        deployedVerified: true);
                    controlCenter.SetTaskLifecycle(
                        d.TaskId,
                        "Done",
                        "ai-done",
                        prUrl: d.PrUrl,
                        commentBody: $"Live deployment verified on commit {deployedSha[..Math.Min(8, deployedSha.Length)]} with smoke checks passing; all quality gates verified DONE.");
                    controlCenter.SyncDependencies([
                        new Application.Contracts.TaskDependencySyncItem(d.IssueKey, "Done", ["ai-done"], IsCodeTask: true, IsAccessible: true)
                    ]);
                    controlCenter.RecordAuditLog(
                        d.TaskId,
                        "deployment_verified_done",
                        $"Marked {d.IssueKey} Deployed and Verified after live deployment commit {deployedSha[..Math.Min(8, deployedSha.Length)]} passed verification.",
                        true,
                        d.IssueKey);
                }
            }

            controlCenter.RefreshQueuedDependencies();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Post-deploy quality gate promotion check failed for project {ProjectId}.", projectId);
        }
    }

    private static DeploymentPlan ReadPlan(DeploymentJob job) => JsonSerializer.Deserialize<DeploymentPlan>(job.PlanJson ?? "", Json) ??
        throw new InvalidOperationException("The reviewed deployment plan does not exist.");

    private static bool HasInfrastructureChanges(DeploymentRepository deployed, DeploymentRepository source, DeploymentPlan plan)
    {
        var replacement = plan.Files.FirstOrDefault(f => f.Path == plan.ComposeFile);
        var afterFile = replacement?.Content ?? source.Configuration.GetValueOrDefault(plan.ComposeFile ?? "");
        var beforePath = ComposePaths.FirstOrDefault(deployed.Configuration.ContainsKey);
        if (beforePath is null || afterFile is null)
            return true;
        try
        {
            var before = ComposeDeploymentPolicy.InfrastructureFingerprint(deployed.Configuration[beforePath]);
            var after = ComposeDeploymentPolicy.InfrastructureFingerprint(afterFile);
            return before != after;
        }
        catch (Exception e) when (e is InvalidOperationException or YamlDotNet.Core.YamlException)
        {
            return true;
        }
    }
    private static string CanonicalRepository(string url) => GitHubClientService.TryParseOwnerRepo(url, out var owner, out var repo)
        ? $"https://github.com/{owner}/{repo}".ToLowerInvariant() : "";

    private static string? ExtractMissingVariableName(string message)
    {
        var match = MissingVariableMessage().Match(message);
        return match.Success ? match.Groups[1].Value : null;
    }

    [GeneratedRegex(@"^Configure the required deployment variable '([A-Za-z_][A-Za-z0-9_]*)'\.$")]
    private static partial Regex MissingVariableMessage();
    [GeneratedRegex(@"(?i)(?:^|/)(?:migrations?|schema-migrations)(?:/|$)|(?:\.tf|\.sql)$")]
    private static partial Regex SensitivePath();
    [GeneratedRegex(@"(?i)\b(?:dotnet ef database update|prisma migrate|alembic upgrade|manage\.py migrate|drop\s+(?:database|table)|flyway migrate)\b")]
    private static partial Regex SensitiveConfig();
}
