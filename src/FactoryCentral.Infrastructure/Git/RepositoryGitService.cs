using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using FactoryCentral.Application.Contracts;
using FactoryCentral.Infrastructure.Connectivity;
using FactoryCentral.Infrastructure.Execution;
using FactoryCentral.Infrastructure.ControlCenter;
using FactoryCentral.Infrastructure.GitHub;
using FactoryCentral.Infrastructure.Security;
using Microsoft.Extensions.Configuration;

namespace FactoryCentral.Infrastructure.Git;
public sealed record GitExecutionDetails(
    string Path, WorkerResult Result,
    string? CommitSha = null, string? RemoteCommitSha = null,
    string? PrUrl = null, int? PrNumber = null,
    string? Diff = null, string[]? ChangedFiles = null,
    string? BuildStatus = null, string? TestStatus = null,
    string? EffectiveBranch = null, bool DuplicatePr = false);

public sealed class RepositoryGitService
{
    private readonly WorkerSshClient ssh;
    private readonly ControlCenterStore store;
    private readonly SecretVault repoVault;
    private readonly SecretVault credentialVault;
    private readonly GitHubClientService github;
    private readonly int timeout;

    public RepositoryGitService(WorkerSshClient ssh, ControlCenterStore store, FactoryVaultRegistry vaults,
        GitHubClientService github, IConfiguration configuration)
    {
        this.ssh = ssh;
        this.store = store;
        this.repoVault = vaults.RepositoryTokens;
        this.credentialVault = vaults.GitHubCredentials;
        this.github = github;
        var wt = Math.Clamp(configuration.GetValue("Factory:WorkerTimeoutSeconds",
            configuration.GetValue("Runner:WorkerTimeoutSeconds", 30)), 1, 300);
        this.timeout = Math.Max(wt, 120);
    }

    private const int MaxBundleBytes = 50 * 1024 * 1024;

    public async Task<(string Path, WorkerResult Result)> Run(StoredRepositoryRef stored, StoredWorkerRef worker,
        string operation, string? branch, CancellationToken cancellation, bool isolateTask = false)
    {
        var details = await Execute(stored, worker, operation, branch, null, null, null, null, cancellation, isolateTask);
        return (details.Path, details.Result);
    }

    public async Task<GitExecutionDetails> Execute(
        StoredRepositoryRef stored, StoredWorkerRef worker, string operation, string? branch,
        string? commitMessage, string? baseBranch, string? prTitle, string? prBody,
        CancellationToken cancellation, bool isolateTask = false, string? explicitCheckoutPath = null,
        bool draftPr = true, bool allowMergeHead = false)
    {
        var repository = stored.Config;
        string basePath;
        string alternate;
        if (!string.IsNullOrEmpty(explicitCheckoutPath))
        {
            basePath = explicitCheckoutPath;
            alternate = explicitCheckoutPath;
        }
        else
        {
            basePath = $"{worker.Public.Connection.WorkspaceRoot.TrimEnd('/')}/repositories/{repository.Name}";
            var slug = repository.Url[(repository.Url.LastIndexOf('/') + 1)..^4].ToLowerInvariant();
            var hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(repository.Url.ToLowerInvariant())));
            if (isolateTask && operation == "prepare")
            {
                var task = branch!["feature/".Length..].ToLowerInvariant();
                basePath = $"{basePath}--jira-{task}-{hash[..8]}";
            }
            alternate = $"{basePath}--{slug[..Math.Min(slug.Length, 28)]}-{hash[..8]}";
        }

        return operation switch
        {
            "diff" => await RunDiff(stored, worker, basePath, alternate, cancellation),
            "commit" => await RunCommit(stored, worker, basePath, alternate, branch, commitMessage, cancellation, allowMergeHead),
            "push" => await RunPush(stored, worker, basePath, alternate, branch, cancellation),
            "create_pr" => await RunCreatePr(stored, worker, basePath, alternate, branch, baseBranch, prTitle, prBody, cancellation, draftPr),
            _ => await RunStandard(stored, worker, operation, basePath, branch, alternate, cancellation)
        };
    }

    public async Task<(bool Success, string? CheckoutPath, string[] ConflictingFiles, string? MergeState, WorkerResult Result)>
        PrepareConflictMerge(
            StoredRepositoryRef stored,
            StoredWorkerRef worker,
            string branch,
            string baseBranch,
            string? expectedHeadSha,
            CancellationToken cancellation)
    {
        var repository = stored.Config;
        var timer = Stopwatch.StartNew();
        var (token, username, err) = ResolveToken(stored);
        if (repository.AccessMode != "public" && (err is not null || token is null))
            return (false, null, [], null, new(false, "not_attempted", "", "", null, 0, err ?? "Missing GitHub credential."));

        var hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(repository.Url.ToLowerInvariant())));
        var taskSlug = branch.StartsWith("feature/", StringComparison.OrdinalIgnoreCase)
            ? branch["feature/".Length..].ToLowerInvariant()
            : branch.Replace('/', '-').ToLowerInvariant();
        var checkoutPath = $"{worker.Public.Connection.WorkspaceRoot.TrimEnd('/')}/repositories/{repository.Name}--conflict-{taskSlug}-{hash[..8]}";

        var isolatedDir = CreateIsolatedTempDir("runner-conflict-prep-");
        var remoteBundle = $"/tmp/runner-conflict-{Guid.NewGuid():N}.bundle";
        try
        {
            var bareDir = Path.Combine(isolatedDir, "isolated.git");
            var localBundle = Path.Combine(isolatedDir, "conflict.bundle");
            var initRes = await RunLocalGit(["init", "--bare", "--template=", bareDir], null, null, null, cancellation);
            if (!initRes.Success)
                return (false, null, [], null, new(false, "not_attempted", "", initRes.Stderr, initRes.ExitCode,
                    timer.ElapsedMilliseconds, "Runner failed to initialize isolated Git repository."));

            var auth = string.IsNullOrEmpty(token) ? null : EncodeBasicAuth(username ?? "x-access-token", token);
            var fetchRes = await RunLocalGit([
                "fetch", "--no-tags", "--no-recurse-submodules", "--",
                repository.Url,
                $"refs/heads/{branch}:refs/heads/{branch}",
                $"refs/heads/{baseBranch}:refs/heads/{baseBranch}"
            ], bareDir, auth, token, cancellation);
            if (!fetchRes.Success)
                return (false, null, [], null, new(false, "not_attempted", "", fetchRes.Stderr, fetchRes.ExitCode,
                    timer.ElapsedMilliseconds, $"Could not fetch '{branch}' and '{baseBranch}' from GitHub."));

            if (!string.IsNullOrWhiteSpace(expectedHeadSha))
            {
                var revRes = await RunLocalGit(["rev-parse", $"refs/heads/{branch}"], bareDir, null, null, cancellation);
                var actualSha = revRes.Stdout.Trim();
                if (!revRes.Success || !string.Equals(actualSha, expectedHeadSha, StringComparison.OrdinalIgnoreCase))
                {
                    return (false, null, [], null, new(false, "not_attempted", "",
                        $"Expected remote head {expectedHeadSha}, found {actualSha}.", 1, timer.ElapsedMilliseconds,
                        "Remote PR head changed before conflict preparation."));
                }
            }

            var bundleRes = await RunLocalGit([
                "bundle", "create", localBundle, $"refs/heads/{branch}", $"refs/heads/{baseBranch}"
            ], bareDir, null, null, cancellation);
            if (!bundleRes.Success)
                return (false, null, [], null, new(false, "not_attempted", "", bundleRes.Stderr, bundleRes.ExitCode,
                    timer.ElapsedMilliseconds, "Could not create conflict resolution bundle."));

            var bundleBytes = await File.ReadAllBytesAsync(localBundle, cancellation);
            var uploadRes = await ssh.Publish(worker, remoteBundle, bundleBytes, timeout, cancellation);
            if (!uploadRes.Success)
                return (false, null, [], null, uploadRes with { DurationMs = timer.ElapsedMilliseconds });

            var cmd = "set -- " + string.Join(" ", new[] { checkoutPath, repository.Url, branch, baseBranch, remoteBundle }.Select(Quote))
                + "\n" + ConflictPrepareScript.ReplaceLineEndings("\n");
            var prepRes = await ssh.RunGit(worker, cmd, "", null, timeout, cancellation);
            if (!prepRes.Success)
            {
                var msg = prepRes.ExitCode.HasValue ? "Could not prepare conflict merge checkout on worker." : prepRes.Message;
                return (false, checkoutPath, [], null, prepRes with { Message = msg, DurationMs = timer.ElapsedMilliseconds });
            }

            var mergeState = ExtractLineValue(prepRes.Stdout, "RUNNER_MERGE_STATE:") ?? "clean";
            var files = ExtractBlock(prepRes.Stdout, "RUNNER_CONFLICT_FILES_START", "RUNNER_CONFLICT_FILES_END")
                .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

            return (true, checkoutPath, files, mergeState,
                prepRes with
                {
                    DurationMs = timer.ElapsedMilliseconds,
                    Message = mergeState == "conflicted"
                        ? $"Prepared merge conflict checkout with {files.Length} conflicting file(s)."
                        : $"Merged '{baseBranch}' into '{branch}' cleanly with no conflicts."
                });
        }
        finally
        {
            TryDeleteDirectory(isolatedDir);
        }
    }

    public async Task<(bool Success, string? CheckoutPath, string Diff, WorkerResult Result)>
        PrepareReviewCheckout(
            StoredRepositoryRef stored,
            StoredWorkerRef worker,
            string branch,
            string baseBranch,
            string? expectedHeadSha,
            CancellationToken cancellation)
    {
        var repository = stored.Config;
        var timer = Stopwatch.StartNew();
        var (token, username, err) = ResolveToken(stored);
        if (repository.AccessMode != "public" && (err is not null || token is null))
            return (false, null, "", new(false, "not_attempted", "", "", null, 0, err ?? "Missing GitHub credential."));

        var hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(repository.Url.ToLowerInvariant())));
        var taskSlug = branch.StartsWith("feature/", StringComparison.OrdinalIgnoreCase)
            ? branch["feature/".Length..].ToLowerInvariant()
            : branch.Replace('/', '-').ToLowerInvariant();
        var checkoutPath = $"{worker.Public.Connection.WorkspaceRoot.TrimEnd('/')}/repositories/{repository.Name}--review-{taskSlug}-{hash[..8]}";

        var isolatedDir = CreateIsolatedTempDir("runner-review-prep-");
        var remoteBundle = $"/tmp/runner-review-{Guid.NewGuid():N}.bundle";
        try
        {
            var bareDir = Path.Combine(isolatedDir, "isolated.git");
            var localBundle = Path.Combine(isolatedDir, "review.bundle");
            var initRes = await RunLocalGit(["init", "--bare", "--template=", bareDir], null, null, null, cancellation);
            if (!initRes.Success)
                return (false, null, "", new(false, "not_attempted", "", initRes.Stderr, initRes.ExitCode,
                    timer.ElapsedMilliseconds, "Runner failed to initialize isolated Git repository."));

            var auth = string.IsNullOrEmpty(token) ? null : EncodeBasicAuth(username ?? "x-access-token", token);
            var fetchRes = await RunLocalGit([
                "fetch", "--no-tags", "--no-recurse-submodules", "--",
                repository.Url,
                $"refs/heads/{branch}:refs/heads/{branch}",
                $"refs/heads/{baseBranch}:refs/heads/{baseBranch}"
            ], bareDir, auth, token, cancellation);
            if (!fetchRes.Success)
                return (false, null, "", new(false, "not_attempted", "", fetchRes.Stderr, fetchRes.ExitCode,
                    timer.ElapsedMilliseconds, $"Could not fetch '{branch}' and '{baseBranch}' from GitHub."));

            if (!string.IsNullOrWhiteSpace(expectedHeadSha))
            {
                var revRes = await RunLocalGit(["rev-parse", $"refs/heads/{branch}"], bareDir, null, null, cancellation);
                var actualSha = revRes.Stdout.Trim();
                if (!revRes.Success || !string.Equals(actualSha, expectedHeadSha, StringComparison.OrdinalIgnoreCase))
                {
                    return (false, null, "", new(false, "not_attempted", "",
                        $"Expected remote head {expectedHeadSha}, found {actualSha}.", 1, timer.ElapsedMilliseconds,
                        "Remote PR head changed before review preparation."));
                }
            }

            var diffRes = await RunLocalGit(["diff", $"refs/heads/{baseBranch}...refs/heads/{branch}"], bareDir, null, null, cancellation);
            var diffText = diffRes.Success ? diffRes.Stdout : "";
            if (diffText.Length > 24000)
                diffText = diffText[..24000] + "\n... [diff truncated]";

            var bundleRes = await RunLocalGit([
                "bundle", "create", localBundle, $"refs/heads/{branch}", $"refs/heads/{baseBranch}"
            ], bareDir, null, null, cancellation);
            if (!bundleRes.Success)
                return (false, null, "", new(false, "not_attempted", "", bundleRes.Stderr, bundleRes.ExitCode,
                    timer.ElapsedMilliseconds, "Could not create review bundle."));

            var bundleBytes = await File.ReadAllBytesAsync(localBundle, cancellation);
            var uploadRes = await ssh.Publish(worker, remoteBundle, bundleBytes, timeout, cancellation);
            if (!uploadRes.Success)
                return (false, null, "", uploadRes with { DurationMs = timer.ElapsedMilliseconds });

            var cmd = "set -- " + string.Join(" ", new[] { checkoutPath, repository.Url, branch, baseBranch, remoteBundle }.Select(Quote))
                + "\n" + ReviewPrepareScript.ReplaceLineEndings("\n");
            var prepRes = await ssh.RunGit(worker, cmd, "", null, timeout, cancellation);
            if (!prepRes.Success)
            {
                var msg = prepRes.ExitCode.HasValue ? "Could not prepare review checkout on worker." : prepRes.Message;
                return (false, checkoutPath, "", prepRes with { Message = msg, DurationMs = timer.ElapsedMilliseconds });
            }

            return (true, checkoutPath, diffText,
                prepRes with { DurationMs = timer.ElapsedMilliseconds, Message = $"Prepared isolated review checkout for {branch}." });
        }
        finally
        {
            TryDeleteDirectory(isolatedDir);
        }
    }

    public async Task<(bool Success, string? CheckoutPath, string? ResolvedCommitSha, WorkerResult Result)>
        PrepareReadOnlyCheckout(
            StoredRepositoryRef stored,
            StoredWorkerRef worker,
            string branch,
            string? expectedCommitSha,
            string slug,
            CancellationToken cancellation)
    {
        var repository = stored.Config;
        var timer = Stopwatch.StartNew();
        var (token, username, err) = ResolveToken(stored);
        if (repository.AccessMode != "public" && (err is not null || token is null))
            return (false, null, null, new(false, "not_attempted", "", "", null, 0, err ?? "Missing GitHub credential."));

        var hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(repository.Url.ToLowerInvariant())));
        var safeSlug = new string(slug.Where(c => char.IsLetterOrDigit(c) || c == '-').ToArray()).ToLowerInvariant();
        if (string.IsNullOrEmpty(safeSlug)) safeSlug = "job";
        var checkoutPath = $"{worker.Public.Connection.WorkspaceRoot.TrimEnd('/')}/repositories/{repository.Name}--arch-{safeSlug[..Math.Min(safeSlug.Length, 24)]}-{hash[..8]}";

        var isolatedDir = CreateIsolatedTempDir("runner-arch-prep-");
        var remoteBundle = $"/tmp/runner-arch-{Guid.NewGuid():N}.bundle";
        try
        {
            var bareDir = Path.Combine(isolatedDir, "isolated.git");
            var localBundle = Path.Combine(isolatedDir, "arch.bundle");
            var initRes = await RunLocalGit(["init", "--bare", "--template=", bareDir], null, null, null, cancellation);
            if (!initRes.Success)
                return (false, null, null, new(false, "not_attempted", "", initRes.Stderr, initRes.ExitCode,
                    timer.ElapsedMilliseconds, "Runner failed to initialize isolated Git repository."));

            var auth = string.IsNullOrEmpty(token) ? null : EncodeBasicAuth(username ?? "x-access-token", token);
            var fetchRes = await RunLocalGit([
                "fetch", "--no-tags", "--no-recurse-submodules", "--",
                repository.Url,
                $"refs/heads/{branch}:refs/heads/{branch}"
            ], bareDir, auth, token, cancellation);
            if (!fetchRes.Success)
                return (false, null, null, new(false, "not_attempted", "", fetchRes.Stderr, fetchRes.ExitCode,
                    timer.ElapsedMilliseconds, $"Could not fetch '{branch}' from GitHub."));

            var targetRef = string.IsNullOrWhiteSpace(expectedCommitSha) ? $"refs/heads/{branch}" : expectedCommitSha.Trim();
            var revRes = await RunLocalGit(["rev-parse", "--verify", targetRef], bareDir, null, null, cancellation);
            if (!revRes.Success || string.IsNullOrWhiteSpace(revRes.Stdout))
                return (false, null, null, new(false, "not_attempted", "", revRes.Stderr, revRes.ExitCode,
                    timer.ElapsedMilliseconds, $"Commit '{targetRef}' could not be resolved on '{branch}'."));
            var resolvedSha = revRes.Stdout.Trim();

            var bundleRes = await RunLocalGit([
                "bundle", "create", localBundle, $"refs/heads/{branch}"
            ], bareDir, null, null, cancellation);
            if (!bundleRes.Success)
                return (false, null, null, new(false, "not_attempted", "", bundleRes.Stderr, bundleRes.ExitCode,
                    timer.ElapsedMilliseconds, "Could not create read-only checkout bundle."));

            var bundleBytes = await File.ReadAllBytesAsync(localBundle, cancellation);
            var uploadRes = await ssh.Publish(worker, remoteBundle, bundleBytes, timeout, cancellation);
            if (!uploadRes.Success)
                return (false, null, null, uploadRes with { DurationMs = timer.ElapsedMilliseconds });

            var cmd = "set -- " + string.Join(" ", new[] { checkoutPath, repository.Url, branch, resolvedSha, remoteBundle }.Select(Quote))
                + "\n" + ArchitectPrepareScript.ReplaceLineEndings("\n");
            var prepRes = await ssh.RunGit(worker, cmd, "", null, timeout, cancellation);
            if (!prepRes.Success)
            {
                var msg = prepRes.ExitCode.HasValue ? "Could not prepare read-only checkout on worker." : prepRes.Message;
                return (false, checkoutPath, null, prepRes with { Message = msg, DurationMs = timer.ElapsedMilliseconds });
            }

            return (true, checkoutPath, resolvedSha,
                prepRes with { DurationMs = timer.ElapsedMilliseconds, Message = $"Prepared read-only checkout for {branch} at {resolvedSha[..Math.Min(8, resolvedSha.Length)]}." });
        }
        finally
        {
            TryDeleteDirectory(isolatedDir);
        }
    }

    public async Task<(bool Success, string SyncState, string[] ConflictingFiles, string? MergeMessage, WorkerResult Result)>
        SyncWithBaseBeforePushAsync(
            StoredRepositoryRef stored,
            StoredWorkerRef worker,
            string checkoutPath,
            string expectedBranch,
            string baseBranch,
            CancellationToken cancellation)
    {
        var repository = stored.Config;
        var timer = Stopwatch.StartNew();
        var (token, username, err) = ResolveToken(stored);
        if (repository.AccessMode != "authenticated_read_write" && repository.AccessMode != "public" && (err is not null || token is null))
            return (false, "error", [], null, new(false, "not_attempted", "", "", null, 0, err ?? "Missing GitHub credential."));

        var isolatedDir = CreateIsolatedTempDir("runner-base-sync-");
        var remoteBundle = $"/tmp/runner-base-{Guid.NewGuid():N}.bundle";
        try
        {
            var bareDir = Path.Combine(isolatedDir, "isolated.git");
            var localBundle = Path.Combine(isolatedDir, "base.bundle");
            var initRes = await RunLocalGit(["init", "--bare", "--template=", bareDir], null, null, null, cancellation);
            if (!initRes.Success)
                return (false, "error", [], null, new(false, "not_attempted", "", initRes.Stderr, initRes.ExitCode,
                    timer.ElapsedMilliseconds, "Runner failed to initialize isolated Git repository for base sync."));

            var auth = string.IsNullOrEmpty(token) ? null : EncodeBasicAuth(username ?? "x-access-token", token);
            var fetchRes = await RunLocalGit([
                "fetch", "--no-tags", "--no-recurse-submodules", "--",
                repository.Url,
                $"refs/heads/{baseBranch}:refs/heads/{baseBranch}"
            ], bareDir, auth, token, cancellation);
            if (!fetchRes.Success)
                return (false, "error", [], null, new(false, "not_attempted", "", fetchRes.Stderr, fetchRes.ExitCode,
                    timer.ElapsedMilliseconds, $"Could not fetch latest '{baseBranch}' from GitHub before push."));

            var bundleRes = await RunLocalGit([
                "bundle", "create", localBundle, $"refs/heads/{baseBranch}"
            ], bareDir, null, null, cancellation);
            if (!bundleRes.Success)
                return (false, "error", [], null, new(false, "not_attempted", "", bundleRes.Stderr, bundleRes.ExitCode,
                    timer.ElapsedMilliseconds, $"Could not pack latest '{baseBranch}' bundle."));

            var bundleBytes = await File.ReadAllBytesAsync(localBundle, cancellation);
            var uploadRes = await ssh.Publish(worker, remoteBundle, bundleBytes, timeout, cancellation);
            if (!uploadRes.Success)
                return (false, "error", [], null, uploadRes with { DurationMs = timer.ElapsedMilliseconds });

            var gitUser = "Runner";
            if (repository.CredentialId is { } cid && store.GetCredential(cid) is { } cred)
                gitUser = cred.Username;
            var gitEmail = $"{gitUser}@users.noreply.github.com";

            var cmd = "set -- " + string.Join(" ", new[] { checkoutPath, repository.Url, expectedBranch, baseBranch, remoteBundle, gitUser, gitEmail }.Select(Quote))
                + "\n" + SyncBaseMergeScript.ReplaceLineEndings("\n");
            var syncRes = await ssh.RunGit(worker, cmd, "", null, timeout, cancellation);
            if (!syncRes.Success)
                return (false, "error", [], null, syncRes with { DurationMs = timer.ElapsedMilliseconds, Message = syncRes.Message });

            var state = ExtractLineValue(syncRes.Stdout, "RUNNER_SYNC_STATE:") ?? "error";
            var conflicts = ExtractBlock(syncRes.Stdout, "RUNNER_CONFLICT_FILES_START", "RUNNER_CONFLICT_FILES_END")
                .Split('\n', StringSplitOptions.RemoveEmptyEntries);
            return (state is "up_to_date" or "merged_clean" or "conflicted", state, conflicts,
                syncRes.Message, syncRes with { DurationMs = timer.ElapsedMilliseconds });
        }
        finally
        {
            TryDeleteDirectory(isolatedDir);
        }
    }

    public async Task<(bool Passed, string BuildStatus, string TestStatus, string Message)> RunVerificationChecks(
        StoredRepositoryRef stored, StoredWorkerRef worker, string checkoutPath, CancellationToken cancellation)
    {
        var (passed, buildStatus, testStatus, message, _, _) = await RunBuildAndTestChecksAsync(
            stored.Config, worker, checkoutPath, cancellation);
        return (passed, buildStatus, testStatus, message);
    }

    public async Task<WorkerResult> RunVerificationChecksAsWorkerResult(
        StoredRepositoryRef stored, StoredWorkerRef worker, string checkoutPath, CancellationToken cancellation)
    {
        var (passed, buildStatus, testStatus, message, output, failedStepOutput) = await RunBuildAndTestChecksAsync(
            stored.Config, worker, checkoutPath, cancellation);
        var outcome = AgentVerification.EnvironmentBlocked == buildStatus || AgentVerification.EnvironmentBlocked == testStatus
            ? AgentVerification.EnvironmentBlocked
            : passed ? "ok" : "failed";
        return new WorkerResult(passed, outcome, output, passed ? "" : (failedStepOutput ?? output),
            passed ? 0 : 1, 0, $"{message} (build: {buildStatus}, test: {testStatus})");
    }

    public async Task<WorkerResult> VerifyPreCommitAsync(
        StoredRepositoryRef stored, StoredWorkerRef worker, string checkoutPath, string? expectedBranch,
        CancellationToken cancellation, bool allowMergeHead = false)
    {
        var repository = stored.Config;
        var preArgs = new[] { checkoutPath, repository.Url, repository.DefaultBranch, expectedBranch ?? "", checkoutPath, allowMergeHead ? "1" : "0" };
        var preCmd = "set -- " + string.Join(" ", preArgs.Select(Quote)) + "\n" + PreCommitCheckScript.ReplaceLineEndings("\n");
        var preRes = await ssh.RunGit(worker, preCmd, "", null, timeout, cancellation);
        if (preRes.Success)
            return preRes;
        var detail = ExtractFailureExcerpt(preRes.Stderr, preRes.Stdout, preRes.Message, 1500);
        if (detail.Contains("No changed or untracked files to commit.", StringComparison.OrdinalIgnoreCase) && allowMergeHead)
            return new WorkerResult(true, preRes.SshStatus, preRes.Stdout, "", 0, preRes.DurationMs, "Merge checkout clean.");
        var msg = string.IsNullOrWhiteSpace(detail)
            ? "Pre-commit check failed."
            : $"Pre-commit check failed ({detail}).";
        return preRes with { Message = msg, Stderr = string.IsNullOrWhiteSpace(preRes.Stderr) ? detail : preRes.Stderr };
    }

    private async Task<(bool Passed, string BuildStatus, string TestStatus, string Message, string Output, string? FailedStepOutput)> RunBuildAndTestChecksAsync(
        RepositoryConfigDto repository, StoredWorkerRef worker, string checkoutPath, CancellationToken cancellation)
    {
        var logs = new StringBuilder();
        var hasExplicitBuild = !string.IsNullOrWhiteSpace(repository.BuildCommand);
        var hasExplicitTest = !string.IsNullOrWhiteSpace(repository.TestCommand);
        var buildCmd = hasExplicitBuild ? repository.BuildCommand! : AutoBuildScript.ReplaceLineEndings("\n");

        var buildRes = await ssh.Run(worker, buildCmd, checkoutPath, timeout, cancellation);
        var buildLabel = hasExplicitBuild ? repository.BuildCommand! : "auto-detected build";
        logs.AppendLine($"Build check ({buildLabel}): {(buildRes.Success ? "PASSED" : "FAILED")}");
        if (!string.IsNullOrWhiteSpace(buildRes.Stdout)) logs.AppendLine(buildRes.Stdout);
        if (!string.IsNullOrWhiteSpace(buildRes.Stderr)) logs.AppendLine(buildRes.Stderr);
        if (!buildRes.Success)
        {
            var testStatusOnFail = hasExplicitTest ? "not_run" : "not_configured";
            var detail = ExtractFailureExcerpt(buildRes.Stdout, buildRes.Stderr, buildRes.Message, 2500);
            var status = AgentVerification.IsEnvironmentFailure(buildRes) ? AgentVerification.EnvironmentBlocked : "failed";
            var failedStep = CombineStreams(buildRes.Stdout, buildRes.Stderr) ?? buildRes.Message;
            return (false, status, testStatusOnFail, $"Build verification failed ({status}): {detail}", logs.ToString().TrimEnd(), failedStep);
        }
        var buildStatus = !hasExplicitBuild && buildRes.Stdout.Contains("RUNNER_VERIFICATION:not_applicable", StringComparison.Ordinal)
            ? "not_applicable"
            : "passed";

        var testStatus = "not_configured";
        var testCmd = hasExplicitTest ? repository.TestCommand! : AutoTestScript.ReplaceLineEndings("\n");
        var testLabel = hasExplicitTest ? repository.TestCommand! : "auto-detected test";
        var testRes = await ssh.Run(worker, testCmd, checkoutPath, Math.Max(timeout, 240), cancellation);
        logs.AppendLine($"Test check ({testLabel}): {(testRes.Success ? "PASSED" : "FAILED")}");
        if (!string.IsNullOrWhiteSpace(testRes.Stdout)) logs.AppendLine(testRes.Stdout);
        if (!string.IsNullOrWhiteSpace(testRes.Stderr)) logs.AppendLine(testRes.Stderr);
        if (!testRes.Success)
        {
            var detail = ExtractFailureExcerpt(testRes.Stdout, testRes.Stderr, testRes.Message, 2500);
            var status = AgentVerification.IsEnvironmentFailure(testRes) ? AgentVerification.EnvironmentBlocked : "failed";
            var failedStep = CombineStreams(testRes.Stdout, testRes.Stderr) ?? testRes.Message;
            return (false, buildStatus, status, $"Test verification failed ({status}): {detail}", logs.ToString().TrimEnd(), failedStep);
        }
        testStatus = !hasExplicitTest && testRes.Stdout.Contains("RUNNER_VERIFICATION:not_applicable", StringComparison.Ordinal)
            ? "not_applicable"
            : "passed";

        return (true, buildStatus, testStatus, "Verification checks passed.", logs.ToString().TrimEnd(), null);
    }

    private static string? CombineStreams(string? stdout, string? stderr)
    {
        var combined = string.Join("\n", new[] { stdout?.Trim(), stderr?.Trim() }.Where(s => !string.IsNullOrWhiteSpace(s)));
        return string.IsNullOrWhiteSpace(combined) ? null : combined;
    }

    private static readonly Regex AnsiEscapeRegex = new(@"\x1B\[[0-9;?]*[ -/]*[@-~]", RegexOptions.Compiled);
    private static readonly Regex KarmaSuccessLineRegex = new(@":\s*Executed\s+\d+\s+of\s+\d+\s+SUCCESS\b", RegexOptions.Compiled);
    private static readonly Regex ProgressBarLineRegex = new(@"^\|\s*[■ ]*\|\s*\d+%\s+of\b", RegexOptions.Compiled);
    private static readonly Regex RootCauseLineRegex = new(
        @"(?:\bError Message:|^\s*Error:\s|\b[A-Za-z0-9_.]+Exception\b|\bExpected\s|\bAssertionError\b|\berror\s+(?:CS|TS|MSB)\d+|\bERROR\b(?=:|\s+\[)|\b(?:SyntaxError|TypeError|ReferenceError)\b|\bUnhandled\b|\bnpm error\b|Sensitive file or secret detected:|RUNNER_VERIFICATION:)",
        RegexOptions.Compiled);
    private static readonly Regex FailureLineRegex = new(
        @"(?:\bFAILED\b|\[FAIL\]|^\s*FAIL\b|\bFailed!|^\s*Failed\s+\S|\bTest Run Failed\b)",
        RegexOptions.Compiled);

    /// <summary>
    /// Strips ANSI/progress noise and prioritizes root-cause diagnostics, failure blocks, and the tail.
    /// </summary>
    public static string ExtractFailureExcerpt(string? stdout, string? stderr, string fallback, int maxChars = 1500)
    {
        var combined = CombineStreams(stdout, stderr);
        if (string.IsNullOrWhiteSpace(combined))
            return fallback;

        var normalized = AnsiEscapeRegex.Replace(combined, string.Empty)
            .Replace("\r\n", "\n", StringComparison.Ordinal)
            .Replace('\r', '\n');
        var rawLines = normalized.Split('\n');
        var lines = rawLines
            .Select(l => l.TrimEnd())
            .Where(l => !string.IsNullOrWhiteSpace(l))
            .Where(l => !KarmaSuccessLineRegex.IsMatch(l) && !ProgressBarLineRegex.IsMatch(l))
            .ToList();

        if (lines.Count == 0)
            lines = rawLines.Select(l => l.TrimEnd()).Where(l => !string.IsNullOrWhiteSpace(l)).ToList();
        if (lines.Count == 0)
            return fallback;

        var cleaned = string.Join("\n", lines);
        if (cleaned.Length <= maxChars)
            return cleaned;

        var selectedIndices = new SortedSet<int>();
        var estimatedChars = 0;

        void AddRange(int start, int end, int charLimit)
        {
            for (var j = Math.Max(0, start); j <= Math.Min(lines.Count - 1, end); j++)
            {
                if (selectedIndices.Contains(j)) continue;
                var lineCost = lines[j].Length + 1;
                if (estimatedChars + lineCost > charLimit && selectedIndices.Count > 0)
                    return;
                selectedIndices.Add(j);
                estimatedChars += lineCost;
            }
        }

        // Priority 1: Root-cause exception / compiler error / security check lines (never crowded out by [FAIL] test lists).
        var rootCauseBudget = (int)(maxChars * 0.7);
        for (var i = 0; i < lines.Count && estimatedChars < rootCauseBudget; i++)
        {
            if (RootCauseLineRegex.IsMatch(lines[i]))
                AddRange(i - 2, i + 6, rootCauseBudget);
        }

        // Priority 2: Final summary tail lines.
        AddRange(lines.Count - 6, lines.Count - 1, (int)(maxChars * 0.85));

        // Priority 3: General failure markers until maxChars is reached.
        for (var i = 0; i < lines.Count && estimatedChars < maxChars; i++)
        {
            if (FailureLineRegex.IsMatch(lines[i]))
                AddRange(i - 1, i + 4, maxChars);
        }

        if (selectedIndices.Count == 0)
            return cleaned[^maxChars..];

        var sb = new StringBuilder();
        var prev = -2;
        foreach (var idx in selectedIndices)
        {
            if (prev >= 0 && idx > prev + 1 && sb.Length > 0)
                sb.AppendLine("...");
            if (sb.Length + lines[idx].Length + 1 > maxChars)
                break;
            sb.AppendLine(lines[idx]);
            prev = idx;
        }

        var result = sb.ToString().TrimEnd();
        return result.Length <= maxChars ? result : result[..maxChars];
    }

    private static readonly HashSet<string> SafeNpmrcKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "legacy-peer-deps", "strict-peer-deps", "engine-strict", "save-exact", "fund", "audit",
        "audit-level", "loglevel", "prefer-offline", "offline", "package-lock", "auto-install-peers",
        "shamefully-hoist", "node-linker", "public-hoist-pattern", "fetch-retries",
        "fetch-retry-mintimeout", "fetch-retry-maxtimeout", "maxsockets", "progress", "color"
    };

    private static readonly Regex UnsafeNpmrcValueOrSecretRegex = new(
        @"(-----BEGIN [A-Z0-9 ]*PRIVATE KEY-----|gh[pousr]_[A-Za-z0-9_]{15,}|github_pat_[A-Za-z0-9_]{15,}|AKIA[0-9A-Z]{16}|AIza[A-Za-z0-9_-]{30,}|sk-(?:proj-)?[A-Za-z0-9_-]{20,}|xox[baprs]-[A-Za-z0-9-]{10,}|\$\{|http://|://[^/]*@)",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly Regex SafeNpmrcValueRegex = new(
        @"^(true|false|[0-9]+|warn|error|info|silent|notice|http|silly|low|moderate|high|critical|hoisted|isolated|pnp|\*?)$",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    public static (bool IsSafe, string? Reason) ValidateProjectNpmrc(string? content)
    {
        if (content is null) return (false, "Missing .npmrc content.");
        if (Encoding.UTF8.GetByteCount(content) > 65536) return (false, ".npmrc exceeds maximum allowed size.");
        if (UnsafeNpmrcValueOrSecretRegex.IsMatch(content))
            return (false, "Detected secret, variable interpolation, insecure HTTP URL, or embedded credentials.");

        foreach (var rawLine in content.Split('\n'))
        {
            var line = rawLine.Trim();
            if (string.IsNullOrEmpty(line) || line.StartsWith('#') || line.StartsWith(';'))
                continue;

            var eq = line.IndexOf('=');
            var key = (eq >= 0 ? line[..eq] : line).Trim();
            var value = (eq >= 0 ? line[(eq + 1)..] : string.Empty).Trim();

            if (key.StartsWith("//", StringComparison.Ordinal) || key.StartsWith('@') ||
                key.Contains("auth", StringComparison.OrdinalIgnoreCase) ||
                key.Contains("token", StringComparison.OrdinalIgnoreCase) ||
                key.Contains("password", StringComparison.OrdinalIgnoreCase) ||
                key.Contains("passwd", StringComparison.OrdinalIgnoreCase) ||
                key.Contains("secret", StringComparison.OrdinalIgnoreCase) ||
                key.Contains("credential", StringComparison.OrdinalIgnoreCase))
            {
                return (false, $"Disallowed authentication or credential key '{key}' in .npmrc.");
            }

            if (string.Equals(key, "registry", StringComparison.OrdinalIgnoreCase))
            {
                if (!value.Equals("https://registry.npmjs.org", StringComparison.OrdinalIgnoreCase) &&
                    !value.Equals("https://registry.npmjs.org/", StringComparison.OrdinalIgnoreCase) &&
                    !value.Equals("https://registry.yarnpkg.com", StringComparison.OrdinalIgnoreCase) &&
                    !value.Equals("https://registry.yarnpkg.com/", StringComparison.OrdinalIgnoreCase))
                {
                    return (false, $"Untrusted npm registry '{value}' in .npmrc.");
                }
                continue;
            }

            if (!SafeNpmrcKeys.Contains(key))
                return (false, $"Disallowed or unsafe npm config key '{key}' in .npmrc.");

            if (!string.IsNullOrEmpty(value) && !SafeNpmrcValueRegex.IsMatch(value))
                return (false, $"Unsafe value for '{key}' in .npmrc.");
        }

        return (true, null);
    }

    public async Task<(bool Clean, string Message)> VerifyNoConflictMarkers(
        StoredWorkerRef worker, string checkoutPath, CancellationToken cancellation)
    {
        var cmd = "set -- " + Quote(checkoutPath) + "\n" + """
            path=$1
            set -e
            if git -C "$path" grep -nE '^(<<<<<<<|=======|>>>>>>>)' >/dev/null 2>&1; then
                echo "Conflict markers (<<<<<<<, =======, >>>>>>>) still remain in tracked files." >&2
                exit 1
            fi
            """.ReplaceLineEndings("\n");
        var res = await ssh.Run(worker, cmd, checkoutPath, 30, cancellation);
        return res.Success
            ? (true, "No unresolved conflict markers remain.")
            : (false, string.IsNullOrWhiteSpace(res.Stderr) ? res.Message : res.Stderr.Trim());
    }

    public async Task<(bool Conflict, string? Message, string? PrUrl, int? PrNumber)> CheckExistingBranchOrPr(
        StoredRepositoryRef stored, string branch, CancellationToken cancellation)
    {
        var repository = stored.Config;
        if (repository.AccessMode == "public") return (false, null, null, null);
        var (token, _, err) = ResolveToken(stored);
        if (err is not null || token is null) return (false, null, null, null);

        var (foundPr, prUrl, prNumber, _) = await github.FindOpenPullRequest(
            repository.Url, branch, repository.DefaultBranch, token, cancellation);
        if (foundPr)
        {
            return (true, $"An open pull request already exists for '{branch}' (#{prNumber}): {prUrl}. Refusing to overwrite.",
                prUrl, prNumber);
        }

        var (branchExists, _, _) = await github.VerifyRemoteBranch(repository.Url, branch, token, cancellation);
        if (branchExists)
        {
            return (true, $"Remote branch '{branch}' already exists on GitHub. Refusing to overwrite an existing branch.",
                null, null);
        }
        return (false, null, null, null);
    }

    private (string? Token, string? Username, string? Error) ResolveToken(StoredRepositoryRef stored)
    {
        var repo = stored.Config;
        if (repo.AccessMode == "public") return (null, null, null);
        if (repo.CredentialId is { } credId)
        {
            var cred = store.GetCredential(credId);
            if (cred is null)
                return (null, null, "Assigned GitHub credential was not found. Reassign a credential on the Repositories page.");
            try
            {
                var bytes = credentialVault.Unprotect(credId, cred.ProtectedToken);
                try { return (Encoding.UTF8.GetString(bytes), cred.Username, null); }
                finally { CryptographicOperations.ZeroMemory(bytes); }
            }
            catch (Exception error) when (error is CryptographicException or FormatException)
            {
                return (null, null, "Assigned GitHub credential could not be decrypted. Save the token again.");
            }
        }
        if (stored.ProtectedToken is { } legacy)
        {
            try
            {
                var bytes = repoVault.Unprotect(repo.Id, legacy);
                try { return (Encoding.UTF8.GetString(bytes), "x-access-token", null); }
                finally { CryptographicOperations.ZeroMemory(bytes); }
            }
            catch (Exception error) when (error is CryptographicException or FormatException)
            {
                return (null, null, "GitHub token could not be decrypted. Save it again.");
            }
        }
        return (null, null, "Repository requires authenticated access, but no GitHub credential is assigned.");
    }

    private static string EncodeBasicAuth(string username, string token) =>
        Convert.ToBase64String(Encoding.UTF8.GetBytes($"{username}:{token}"));

    private static string ComputePathFromStdout(string basePath, string alternate, ref WorkerResult result)
    {
        var path = basePath;
        var end = result.Stdout.IndexOf('\n');
        if (end >= 0)
        {
            var line = result.Stdout[..end];
            if (line is "runner-workspace=default" or "runner-workspace=alternate")
            {
                if (line == "runner-workspace=alternate") path = alternate;
                result = result with { Stdout = result.Stdout[(end + 1)..] };
            }
        }
        return path;
    }

    private async Task<GitExecutionDetails> RunStandard(StoredRepositoryRef stored, StoredWorkerRef worker,
        string operation, string basePath, string? branch, string alternate, CancellationToken cancellation)
    {
        var repository = stored.Config;
        var needsRemote = operation is "test" or "clone" or "fetch" or "pull" or "branch" or "prepare";
        string? token = null;
        string? username = null;
        if (needsRemote && repository.AccessMode != "public")
        {
            var (t, u, err) = ResolveToken(stored);
            if (err is not null)
                return new(basePath, new(false, "not_attempted", "", "", null, 0, err));
            token = t;
            username = u;
        }

        // Public repos (no token) run directly on worker with zero credentials.
        if (token is null)
        {
            var args = new[] { operation, basePath, repository.Url, repository.DefaultBranch, branch ?? "", alternate };
            var command = "set -- " + string.Join(" ", args.Select(Quote)) + "\n" + WorkerScript.ReplaceLineEndings("\n");
            var result = await ssh.RunGit(worker, command, "", null, timeout, cancellation);
            var path = ComputePathFromStdout(basePath, alternate, ref result);
            result = result.Success
                ? result with { Message = operation == "test" ? "GitHub connection verified. Use Clone to prepare the checkout." : "Git operation completed." }
                : result.ExitCode.HasValue ? result with { Message = "Git operation failed. See stderr." } : result;
            return new(path, result, EffectiveBranch: branch);
        }

        // Authenticated repos: NEVER send GitHub credentials to the worker.
        var auth = EncodeBasicAuth(username ?? "x-access-token", token);
        var lsRemote = await RunLocalGit(["ls-remote", "--heads", "--", repository.Url], null, auth, token, cancellation);
        if (!lsRemote.Success)
        {
            return new(basePath, new(false, "not_attempted", "", lsRemote.Stderr, lsRemote.ExitCode, lsRemote.DurationMs,
                "GitHub connection check failed from Runner."));
        }
        var heads = lsRemote.Stdout;
        var defaultRef = $"refs/heads/{repository.DefaultBranch}";
        var hasDefault = FindRefSha(heads, defaultRef) is not null;

        if (operation == "test")
        {
            // Also verify worker SSH and workspace path selection without sending any token.
            var checkArgs = new[] { "check_workspace", basePath, repository.Url, repository.DefaultBranch, "", alternate };
            var checkCmd = "set -- " + string.Join(" ", checkArgs.Select(Quote)) + "\n" + WorkerScript.ReplaceLineEndings("\n");
            var workerCheck = await ssh.RunGit(worker, checkCmd, "", null, timeout, cancellation);
            var path = ComputePathFromStdout(basePath, alternate, ref workerCheck);
            if (!workerCheck.Success)
                return new(path, workerCheck);
            if (string.IsNullOrWhiteSpace(heads))
            {
                return new(path, new(true, workerCheck.SshStatus,
                    "GitHub is reachable. This repository has no branches yet. Create its first commit on GitHub before preparing a feature branch.",
                    "", 0, lsRemote.DurationMs + workerCheck.DurationMs,
                    "GitHub connection verified. Use Clone to prepare the checkout."));
            }
            if (!hasDefault)
            {
                var available = string.Join("\n", heads.Split('\n', StringSplitOptions.RemoveEmptyEntries)
                    .Take(10).Select(l => "  " + l.Split('\t').ElementAtOrDefault(1)?.Replace("refs/heads/", "")));
                return new(path, new(false, workerCheck.SshStatus, "",
                    $"Branch \"{repository.DefaultBranch}\" is missing. Available branches:\n{available}",
                    1, lsRemote.DurationMs + workerCheck.DurationMs, "Git operation failed. See stderr."));
            }
            var refLine = heads.Split('\n').FirstOrDefault(l => l.EndsWith("\t" + defaultRef, StringComparison.Ordinal)) ?? "";
            return new(path, new(true, workerCheck.SshStatus, refLine, "", 0,
                lsRemote.DurationMs + workerCheck.DurationMs,
                "GitHub connection verified. Use Clone to prepare the checkout."));
        }

        if (string.IsNullOrWhiteSpace(heads))
        {
            if (operation != "clone")
                return new(basePath, new(false, "not_attempted", "",
                    "This repository has no branches yet. Create its first commit on GitHub before fetching or switching branches.",
                    1, lsRemote.DurationMs, "Git operation failed. See stderr."));

            var emptyArgs = new[] { "clone_empty", basePath, repository.Url, repository.DefaultBranch, "", alternate };
            var emptyCmd = "set -- " + string.Join(" ", emptyArgs.Select(Quote)) + "\n" + WorkerScript.ReplaceLineEndings("\n");
            var emptyRes = await ssh.RunGit(worker, emptyCmd, "", null, timeout, cancellation);
            var emptyPath = ComputePathFromStdout(basePath, alternate, ref emptyRes);
            emptyRes = emptyRes.Success
                ? emptyRes with { Message = "Git operation completed." }
                : emptyRes.ExitCode.HasValue ? emptyRes with { Message = "Git operation failed. See stderr." } : emptyRes;
            return new(emptyPath, emptyRes);
        }

        if (!hasDefault)
        {
            var available = string.Join("\n", heads.Split('\n', StringSplitOptions.RemoveEmptyEntries)
                .Take(10).Select(l => "  " + l.Split('\t').ElementAtOrDefault(1)?.Replace("refs/heads/", "")));
            return new(basePath, new(false, "not_attempted", "",
                $"Branch \"{repository.DefaultBranch}\" is missing. Available branches:\n{available}",
                1, lsRemote.DurationMs, "Git operation failed. See stderr."));
        }

        // Fetch on Runner into an isolated bare repo and transfer bundle via SFTP to worker.
        var syncDir = CreateIsolatedTempDir("runner-sync-");
        var remoteBundle = $"/tmp/runner-in-{Guid.NewGuid():N}.bundle";
        try
        {
            var bareDir = Path.Combine(syncDir, "repo.git");
            var localBundle = Path.Combine(syncDir, "sync.bundle");
            var initRes = await RunLocalGit(["init", "--bare", "--template=", bareDir], null, null, null, cancellation);
            if (!initRes.Success)
                return new(basePath, new(false, "not_attempted", "", initRes.Stderr, initRes.ExitCode, initRes.DurationMs,
                    "Runner could not initialize isolated Git repository."));

            var fetchRes = await RunLocalGit(["fetch", "--no-tags", "--no-recurse-submodules", "--",
                repository.Url, $"{defaultRef}:{defaultRef}"], bareDir, auth, token, cancellation);
            if (!fetchRes.Success)
                return new(basePath, new(false, "not_attempted", "", fetchRes.Stderr, fetchRes.ExitCode, fetchRes.DurationMs,
                    "Runner failed to fetch repository from GitHub."));

            var bundleRes = await RunLocalGit(["bundle", "create", localBundle, defaultRef], bareDir, null, null, cancellation);
            if (!bundleRes.Success)
                return new(basePath, new(false, "not_attempted", "", bundleRes.Stderr, bundleRes.ExitCode, bundleRes.DurationMs,
                    "Runner failed to package Git bundle."));

            var bundleBytes = await File.ReadAllBytesAsync(localBundle, cancellation);
            var uploadRes = await ssh.UploadBundle(worker, remoteBundle, bundleBytes, timeout, cancellation);
            if (!uploadRes.Success)
                return new(basePath, uploadRes);

            var workerArgs = new[] { operation, basePath, repository.Url, repository.DefaultBranch, branch ?? "", alternate, remoteBundle };
            var workerCmd = "set -- " + string.Join(" ", workerArgs.Select(Quote)) + "\n" + WorkerBundleSyncScript.ReplaceLineEndings("\n");
            var result = await ssh.RunGit(worker, workerCmd, "", null, timeout, cancellation);
            var path = ComputePathFromStdout(basePath, alternate, ref result);
            result = result.Success
                ? result with { Message = "Git operation completed." }
                : result.ExitCode.HasValue ? result with { Message = "Git operation failed. See stderr." } : result;
            return new(path, result, EffectiveBranch: branch);
        }
        finally
        {
            TryDeleteDirectory(syncDir);
            try { await ssh.Run(worker, $"rm -f -- {Quote(remoteBundle)}", "/", 8, CancellationToken.None); }
            catch { /* Best effort remote temp bundle cleanup. */ }
        }
    }

    private async Task<GitExecutionDetails> RunDiff(StoredRepositoryRef stored, StoredWorkerRef worker,
        string basePath, string alternate, CancellationToken cancellation)
    {
        var repository = stored.Config;
        var args = new[] { basePath, repository.Url, alternate };
        var cmd = "set -- " + string.Join(" ", args.Select(Quote)) + "\n" + DiffScript.ReplaceLineEndings("\n");
        var res = await ssh.RunGit(worker, cmd, "", null, timeout, cancellation);
        var path = ComputePathFromStdout(basePath, alternate, ref res);
        if (!res.Success)
        {
            var failed = res.ExitCode.HasValue ? res with { Message = "Git diff failed. See stderr." } : res;
            return new(path, failed);
        }

        var (branch, head, statusText, diffText) = ParseDiffOutput(res.Stdout);
        var changed = statusText.Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(line => line.Length > 3 ? line[3..].Trim() : line)
            .ToArray();
        var summary = new StringBuilder();
        summary.AppendLine($"Branch: {branch} (HEAD {head})");
        if (changed.Length == 0)
            summary.AppendLine("Working tree clean. No changes detected.");
        else
        {
            summary.AppendLine("Status:");
            summary.AppendLine(statusText);
            if (!string.IsNullOrWhiteSpace(diffText))
            {
                summary.AppendLine();
                summary.Append(diffText);
            }
        }
        var cleanRes = res with
        {
            Stdout = summary.ToString().TrimEnd(),
            Message = changed.Length == 0 ? "Working tree is clean." : $"Diff retrieved ({changed.Length} changed file(s))."
        };
        return new(path, cleanRes, CommitSha: head == "(unborn)" ? null : head,
            Diff: diffText, ChangedFiles: changed, EffectiveBranch: branch);
    }

    private async Task<GitExecutionDetails> RunCommit(StoredRepositoryRef stored, StoredWorkerRef worker,
        string basePath, string alternate, string? expectedBranch, string? commitMessage, CancellationToken cancellation,
        bool allowMergeHead = false)
    {
        var repository = stored.Config;
        string cleanMessage;
        try { cleanMessage = RepositoryValidation.ReadCommitMessage(commitMessage); }
        catch (ArgumentException error)
        {
            return new(basePath, new(false, "not_attempted", "", "", null, 0, error.Message));
        }

        var timer = Stopwatch.StartNew();
        // Step 1-2: Connect, verify repo, branch, changed files, and sensitive files before touching index or running checks.
        var preArgs = new[] { basePath, repository.Url, repository.DefaultBranch, expectedBranch ?? "", alternate, allowMergeHead ? "1" : "0" };
        var preCmd = "set -- " + string.Join(" ", preArgs.Select(Quote)) + "\n" + PreCommitCheckScript.ReplaceLineEndings("\n");
        var preRes = await ssh.RunGit(worker, preCmd, "", null, timeout, cancellation);
        var path = ComputePathFromStdout(basePath, alternate, ref preRes);
        if (!preRes.Success)
        {
            var preDetail = ExtractFailureExcerpt(preRes.Stderr, preRes.Stdout, string.Empty, 500);
            var msg = string.IsNullOrWhiteSpace(preDetail)
                ? "Pre-commit check failed. Uncommitted changes were preserved."
                : $"Pre-commit check failed ({preDetail}). Uncommitted changes were preserved.";
            var failed = preRes.ExitCode.HasValue ? preRes with { Message = msg } : preRes;
            return new(path, failed);
        }

        var currentBranch = ExtractLineValue(preRes.Stdout, "RUNNER_BRANCH:") ?? "";
        if (RepositoryValidation.IsProtectedBranch(currentBranch, repository.DefaultBranch))
        {
            return new(path, new(false, preRes.SshStatus, "", "", 1, timer.ElapsedMilliseconds,
                $"Cannot commit directly to protected branch '{currentBranch}'. Switch to a feature branch first."),
                EffectiveBranch: currentBranch);
        }

        var logs = new StringBuilder();
        // Step 3: Run configured or auto-detected build and test checks inside the worker checkout.
        var (checksPassed, buildStatus, testStatus, checkMessage, checkOutput, _) = await RunBuildAndTestChecksAsync(
            repository, worker, path, cancellation);
        if (!string.IsNullOrWhiteSpace(checkOutput))
            logs.AppendLine(checkOutput);
        if (!checksPassed)
        {
            return new(path, new(false, "ok", logs.ToString().TrimEnd(), checkMessage,
                1, timer.ElapsedMilliseconds,
                $"{checkMessage} Commit aborted and uncommitted changes were preserved."),
                BuildStatus: buildStatus, TestStatus: testStatus, EffectiveBranch: currentBranch);
        }

        // Step 4: Create commit with explicit commit message (pass message via stdin, never shell interpolation).
        var gitUser = "Runner";
        if (repository.CredentialId is { } cid && store.GetCredential(cid) is { } cred)
            gitUser = cred.Username;
        var gitEmail = $"{gitUser}@users.noreply.github.com";

        var commitArgs = new[] { path, repository.Url, currentBranch, gitUser, gitEmail };
        var commitCmd = "set -- " + string.Join(" ", commitArgs.Select(Quote)) + "\n" + CommitScript.ReplaceLineEndings("\n");
        var commitRes = await ssh.RunGit(worker, commitCmd, cleanMessage, null, timeout, cancellation);
        if (!commitRes.Success)
        {
            var errMsg = commitRes.ExitCode.HasValue
                ? "Git commit failed; uncommitted changes were preserved."
                : commitRes.Message;
            return new(path, commitRes with { Stdout = logs.ToString().TrimEnd(), DurationMs = timer.ElapsedMilliseconds, Message = errMsg },
                BuildStatus: buildStatus, TestStatus: testStatus, EffectiveBranch: currentBranch);
        }

        var commitSha = ExtractLineValue(commitRes.Stdout, "RUNNER_COMMIT_SHA:");
        var changedFiles = ExtractBlock(commitRes.Stdout, "RUNNER_FILES_START", "RUNNER_FILES_END")
            .Split('\n', StringSplitOptions.RemoveEmptyEntries);
        logs.AppendLine($"Committed {commitSha} on {currentBranch} ({changedFiles.Length} file(s)).");
        logs.AppendLine($"Build: {buildStatus} · Tests: {testStatus}");
        if (changedFiles.Length > 0)
            logs.AppendLine("Files:\n" + string.Join("\n", changedFiles));

        var note = testStatus == "not_configured"
            ? $"Committed {commitSha?[..Math.Min(8, commitSha.Length)]} on {currentBranch} (no test command configured)."
            : $"Committed {commitSha?[..Math.Min(8, commitSha.Length)]} on {currentBranch} (tests passed).";

        return new(path, new(true, commitRes.SshStatus, logs.ToString().TrimEnd(), commitRes.Stderr, 0,
            timer.ElapsedMilliseconds, note),
            CommitSha: commitSha, ChangedFiles: changedFiles, BuildStatus: buildStatus, TestStatus: testStatus,
            EffectiveBranch: currentBranch);
    }

    private async Task<GitExecutionDetails> RunPush(StoredRepositoryRef stored, StoredWorkerRef worker,
        string basePath, string alternate, string? expectedBranch, CancellationToken cancellation)
    {
        var repository = stored.Config;
        if (repository.AccessMode != "authenticated_read_write")
        {
            return new(basePath, new(false, "not_attempted", "", "", null, 0,
                "Push requires 'Authenticated Read/Write' access mode and a saved GitHub credential."));
        }

        var (token, username, err) = ResolveToken(stored);
        if (err is not null || token is null)
            return new(basePath, new(false, "not_attempted", "", "", null, 0, err ?? "Missing GitHub credential."));

        var timer = Stopwatch.StartNew();
        var remoteBundle = $"/tmp/runner-out-{Guid.NewGuid():N}.bundle";
        var prepArgs = new[] { basePath, repository.Url, repository.DefaultBranch, expectedBranch ?? "", alternate, remoteBundle };
        var prepCmd = "set -- " + string.Join(" ", prepArgs.Select(Quote)) + "\n" + BundleExportScript.ReplaceLineEndings("\n");
        var prepRes = await ssh.RunGit(worker, prepCmd, "", null, timeout, cancellation);
        var path = ComputePathFromStdout(basePath, alternate, ref prepRes);
        if (!prepRes.Success)
        {
            var msg = prepRes.ExitCode.HasValue ? "Could not prepare Git bundle on worker. See stderr." : prepRes.Message;
            return new(path, prepRes with { Message = msg, DurationMs = timer.ElapsedMilliseconds });
        }

        var currentBranch = ExtractLineValue(prepRes.Stdout, "RUNNER_BRANCH:") ?? "";
        var workerSha = ExtractLineValue(prepRes.Stdout, "RUNNER_HEAD:") ?? "";
        if (string.IsNullOrWhiteSpace(currentBranch) || string.IsNullOrWhiteSpace(workerSha))
        {
            await CleanupWorkerFile(worker, remoteBundle);
            return new(path, new(false, prepRes.SshStatus, "", "Worker did not report a valid branch and HEAD commit.",
                1, timer.ElapsedMilliseconds, "Push aborted."));
        }
        if (RepositoryValidation.IsProtectedBranch(currentBranch, repository.DefaultBranch))
        {
            await CleanupWorkerFile(worker, remoteBundle);
            return new(path, new(false, prepRes.SshStatus, "", "", 1, timer.ElapsedMilliseconds,
                $"Safety rule: pushing directly to protected branch '{currentBranch}' is forbidden."),
                EffectiveBranch: currentBranch);
        }

        var isolatedDir = CreateIsolatedTempDir("runner-push-");
        try
        {
            // Step 5: Download Git bundle via SFTP (never sending write credentials to worker).
            var (dlRes, bundleBytes) = await ssh.Download(worker, remoteBundle, MaxBundleBytes, timeout, cancellation);
            await CleanupWorkerFile(worker, remoteBundle);
            if (!dlRes.Success || bundleBytes is null)
                return new(path, dlRes with { DurationMs = timer.ElapsedMilliseconds }, EffectiveBranch: currentBranch);

            var localBundle = Path.Combine(isolatedDir, "delivery.bundle");
            var bareDir = Path.Combine(isolatedDir, "isolated.git");
            await File.WriteAllBytesAsync(localBundle, bundleBytes, cancellation);

            // Step 6: Import and validate bundle in an isolated Runner-side bare Git repository (no hooks, no worktree).
            var initRes = await RunLocalGit(["init", "--bare", "--template=", bareDir], null, null, null, cancellation);
            if (!initRes.Success)
                return new(path, new(false, dlRes.SshStatus, "", initRes.Stderr, initRes.ExitCode, timer.ElapsedMilliseconds,
                    "Runner failed to initialize isolated Git repository."), EffectiveBranch: currentBranch);

            var verifyRes = await RunLocalGit(["bundle", "verify", localBundle], bareDir, null, null, cancellation);
            if (!verifyRes.Success)
                return new(path, new(false, dlRes.SshStatus, "", verifyRes.Stderr, verifyRes.ExitCode, timer.ElapsedMilliseconds,
                    "Git bundle verification failed."), EffectiveBranch: currentBranch);

            var headsRes = await RunLocalGit(["bundle", "list-heads", localBundle], bareDir, null, null, cancellation);
            if (!headsRes.Success)
                return new(path, new(false, dlRes.SshStatus, "", headsRes.Stderr, headsRes.ExitCode, timer.ElapsedMilliseconds,
                    "Could not inspect bundle heads."), EffectiveBranch: currentBranch);

            var targetRef = $"refs/heads/{currentBranch}";
            var bundleLines = headsRes.Stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries);
            var bundleSha = FindRefSha(headsRes.Stdout, targetRef);
            if (bundleLines.Length != 1 || !string.Equals(bundleSha, workerSha, StringComparison.OrdinalIgnoreCase))
            {
                return new(path, new(false, dlRes.SshStatus, "",
                    $"Bundle validation failed: expected single ref '{targetRef}' at {workerSha}.", 1,
                    timer.ElapsedMilliseconds, "Git bundle contents did not match the expected commit."),
                    EffectiveBranch: currentBranch);
            }

            var unbundleRes = await RunLocalGit(["bundle", "unbundle", localBundle], bareDir, null, null, cancellation);
            if (!unbundleRes.Success)
                return new(path, new(false, dlRes.SshStatus, "", unbundleRes.Stderr, unbundleRes.ExitCode, timer.ElapsedMilliseconds,
                    "Could not unbundle commit into isolated Runner repository."), EffectiveBranch: currentBranch);

            var updateRefRes = await RunLocalGit(["update-ref", targetRef, workerSha], bareDir, null, null, cancellation);
            if (!updateRefRes.Success)
                return new(path, new(false, dlRes.SshStatus, "", updateRefRes.Stderr, updateRefRes.ExitCode, timer.ElapsedMilliseconds,
                    "Could not update ref in isolated Runner repository."), EffectiveBranch: currentBranch);

            var fsckRes = await RunLocalGit(["fsck", "--full", "--strict"], bareDir, null, null, cancellation);
            if (!fsckRes.Success)
                return new(path, new(false, dlRes.SshStatus, "", fsckRes.Stderr, fsckRes.ExitCode, timer.ElapsedMilliseconds,
                    "Git object integrity check (fsck) failed on bundle."), EffectiveBranch: currentBranch);

            // Step 7: Check remote branch state (prevent force-push / non-fast-forward) and push with Runner credentials.
            var auth = EncodeBasicAuth(username ?? "x-access-token", token);
            var beforeLs = await RunLocalGit(["ls-remote", "--heads", "--", repository.Url, targetRef],
                bareDir, auth, token, cancellation);
            if (!beforeLs.Success)
                return new(path, new(false, dlRes.SshStatus, "", beforeLs.Stderr, beforeLs.ExitCode, timer.ElapsedMilliseconds,
                    "Could not inspect remote branch on GitHub."), EffectiveBranch: currentBranch);

            var existingRemoteSha = FindRefSha(beforeLs.Stdout, targetRef);
            if (existingRemoteSha is not null)
            {
                var remoteTrackingRef = $"refs/remotes/origin/{currentBranch}";
                var fetchRemote = await RunLocalGit(["fetch", "--no-tags", "--no-recurse-submodules", "--",
                    repository.Url, $"{targetRef}:{remoteTrackingRef}"], bareDir, auth, token, cancellation);
                if (!fetchRemote.Success)
                    return new(path, new(false, dlRes.SshStatus, "", fetchRemote.Stderr, fetchRemote.ExitCode, timer.ElapsedMilliseconds,
                        "Could not fetch existing remote branch to verify fast-forward."), EffectiveBranch: currentBranch);

                var ancestor = await RunLocalGit(["merge-base", "--is-ancestor", remoteTrackingRef, targetRef],
                    bareDir, null, null, cancellation);
                if (!ancestor.Success)
                    return new(path, new(false, dlRes.SshStatus, "",
                        $"Remote branch '{currentBranch}' ({existingRemoteSha}) is not an ancestor of {workerSha}. Force push is disabled.",
                        1, timer.ElapsedMilliseconds, "Push rejected: remote branch has diverged. Force pushing is disabled."),
                        CommitSha: workerSha, RemoteCommitSha: existingRemoteSha, EffectiveBranch: currentBranch);
            }

            // Push strictly without --force and without '+' refspec prefix.
            var pushRes = await RunLocalGit(["push", "--no-recurse-submodules", "--", repository.Url,
                $"{targetRef}:{targetRef}"], bareDir, auth, token, cancellation);
            if (!pushRes.Success)
                return new(path, new(false, dlRes.SshStatus, pushRes.Stdout, pushRes.Stderr, pushRes.ExitCode, timer.ElapsedMilliseconds,
                    "Git push to GitHub failed. See stderr."), CommitSha: workerSha, EffectiveBranch: currentBranch);

            // Verify remote commit SHA matches delivered commit SHA.
            var afterLs = await RunLocalGit(["ls-remote", "--heads", "--", repository.Url, targetRef],
                bareDir, auth, token, cancellation);
            var remoteSha = afterLs.Success ? FindRefSha(afterLs.Stdout, targetRef) : null;
            if (!string.Equals(remoteSha, workerSha, StringComparison.OrdinalIgnoreCase))
            {
                return new(path, new(false, dlRes.SshStatus, pushRes.Stdout,
                    $"Remote SHA '{remoteSha ?? "missing"}' did not match delivered commit '{workerSha}'.", 1,
                    timer.ElapsedMilliseconds, "Remote commit verification failed after push."),
                    CommitSha: workerSha, RemoteCommitSha: remoteSha, EffectiveBranch: currentBranch);
            }

            var outText = $"Pushed {currentBranch} ({workerSha}) to {repository.Url}\nRemote commit SHA verified: {remoteSha}";
            return new(path, new(true, dlRes.SshStatus, outText, pushRes.Stderr, 0, timer.ElapsedMilliseconds,
                $"Pushed {currentBranch} ({workerSha[..8]}) and verified remote SHA."),
                CommitSha: workerSha, RemoteCommitSha: remoteSha, EffectiveBranch: currentBranch);
        }
        finally
        {
            TryDeleteDirectory(isolatedDir);
            await CleanupWorkerFile(worker, remoteBundle);
        }
    }

    private async Task<GitExecutionDetails> RunCreatePr(StoredRepositoryRef stored, StoredWorkerRef worker,
        string basePath, string alternate, string? branch, string? baseBranch, string? prTitle, string? prBody,
        CancellationToken cancellation, bool draftPr = true)
    {
        var repository = stored.Config;
        if (repository.AccessMode != "authenticated_read_write")
        {
            return new(basePath, new(false, "not_attempted", "", "", null, 0,
                "Creating a Draft Pull Request requires 'Authenticated Read/Write' access mode and a saved GitHub credential."));
        }

        var (token, _, err) = ResolveToken(stored);
        if (err is not null || token is null)
            return new(basePath, new(false, "not_attempted", "", "", null, 0, err ?? "Missing GitHub credential."));

        var timer = Stopwatch.StartNew();
        var effectivePath = basePath;
        var sshStatus = "not_attempted";
        var headBranch = branch?.Trim();
        string? commitSha = null;

        // Inspect worker branch if branch was not explicitly specified.
        var inspectArgs = new[] { basePath, repository.Url, alternate };
        var inspectCmd = "set -- " + string.Join(" ", inspectArgs.Select(Quote)) + "\n" + InspectBranchScript.ReplaceLineEndings("\n");
        var inspectRes = await ssh.RunGit(worker, inspectCmd, "", null, timeout, cancellation);
        effectivePath = ComputePathFromStdout(basePath, alternate, ref inspectRes);
        sshStatus = inspectRes.SshStatus;
        if (inspectRes.Success)
        {
            var workerBranch = ExtractLineValue(inspectRes.Stdout, "RUNNER_BRANCH:");
            var workerHead = ExtractLineValue(inspectRes.Stdout, "RUNNER_HEAD:");
            if (string.IsNullOrEmpty(headBranch)) headBranch = workerBranch;
            if (string.Equals(headBranch, workerBranch, StringComparison.Ordinal)) commitSha = workerHead;
        }
        else if (string.IsNullOrEmpty(headBranch))
        {
            return new(effectivePath, inspectRes with { DurationMs = timer.ElapsedMilliseconds });
        }

        if (string.IsNullOrWhiteSpace(headBranch) || !RepositoryValidation.IsBranch(headBranch))
            return new(effectivePath, new(false, sshStatus, "", "", 1, timer.ElapsedMilliseconds, "Enter a valid feature branch name."));

        var targetBase = string.IsNullOrWhiteSpace(baseBranch) ? repository.DefaultBranch : baseBranch.Trim();
        if (!RepositoryValidation.IsBranch(targetBase))
            return new(effectivePath, new(false, sshStatus, "", "", 1, timer.ElapsedMilliseconds, "Enter a valid base branch name."));

        if (RepositoryValidation.IsProtectedBranch(headBranch, targetBase) ||
            RepositoryValidation.IsProtectedBranch(headBranch, repository.DefaultBranch))
        {
            return new(effectivePath, new(false, sshStatus, "", "", 1, timer.ElapsedMilliseconds,
                $"Safety rule: cannot open a pull request from protected branch '{headBranch}'."),
                EffectiveBranch: headBranch);
        }

        var title = string.IsNullOrWhiteSpace(prTitle) ? $"Draft: {headBranch}" : prTitle.Trim();
        var body = string.IsNullOrWhiteSpace(prBody) ? $"Automated draft pull request from Runner for branch `{headBranch}`." : prBody.Trim();

        var (ok, prUrl, prNumber, headSha, duplicate, message) =
            await github.CreateDraftPullRequest(repository.Url, title, headBranch!, targetBase, body, token, cancellation, draftPr);

        var finalSha = headSha ?? commitSha;
        var stdout = prUrl is not null
            ? $"Branch: {headBranch} -> {targetBase}\nCommit: {finalSha ?? "—"}\nPR #{prNumber}: {prUrl}\nDraft: {draftPr.ToString().ToLowerInvariant()}"
            : "";
        return new(effectivePath, new(ok, sshStatus, stdout, ok ? "" : message, ok ? 0 : 1,
            timer.ElapsedMilliseconds, message),
            CommitSha: finalSha, PrUrl: prUrl, PrNumber: prNumber, EffectiveBranch: headBranch, DuplicatePr: duplicate);
    }

    private async Task CleanupWorkerFile(StoredWorkerRef worker, string remotePath)
    {
        try { await ssh.Run(worker, $"rm -f -- {Quote(remotePath)}", "/", 8, CancellationToken.None); }
        catch { /* Best effort remote temp file cleanup. */ }
    }

    private async Task<(bool Success, string Stdout, string Stderr, int ExitCode, long DurationMs)> RunLocalGit(
        IReadOnlyList<string> args, string? workingDirectory, string? authorization, string? secretToken,
        CancellationToken cancellation)
    {
        var timer = Stopwatch.StartNew();
        var psi = new ProcessStartInfo("git")
        {
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        if (!string.IsNullOrEmpty(workingDirectory))
            psi.WorkingDirectory = workingDirectory;

        foreach (var key in new[] { "GIT_DIR", "GIT_WORK_TREE", "GIT_INDEX_FILE", "GIT_CONFIG",
            "GIT_CONFIG_PARAMETERS", "GIT_TRACE", "GIT_TRACE_PACKET", "GIT_TRACE_CURL", "GIT_CURL_VERBOSE" })
        {
            psi.Environment.Remove(key);
        }
        psi.Environment["GIT_CONFIG_NOSYSTEM"] = "1";
        psi.Environment["GIT_CONFIG_GLOBAL"] = "/dev/null";
        psi.Environment["GIT_TERMINAL_PROMPT"] = "0";
        if (!string.IsNullOrEmpty(authorization))
        {
            psi.Environment["GIT_CONFIG_COUNT"] = "1";
            psi.Environment["GIT_CONFIG_KEY_0"] = "http.https://github.com/.extraHeader";
            psi.Environment["GIT_CONFIG_VALUE_0"] = $"Authorization: Basic {authorization}";
        }
        else
        {
            psi.Environment["GIT_CONFIG_COUNT"] = "0";
        }

        // Strict Git security flags: disable hooks, fsmonitor, symlinks, credential helpers, and insecure protocols.
        var safetyConfigs = new[]
        {
            "-c", "core.hooksPath=/dev/null",
            "-c", "core.fsmonitor=false",
            "-c", "core.symlinks=false",
            "-c", "credential.helper=",
            "-c", "http.followRedirects=false",
            "-c", "http.sslVerify=true",
            "-c", "protocol.allow=never",
            "-c", "protocol.https.allow=always",
            "-c", "transfer.fsckObjects=true",
            "-c", "fetch.fsckObjects=true",
            "-c", "receive.fsckObjects=true",
            "-c", "submodule.recurse=false"
        };
        foreach (var item in safetyConfigs)
            psi.ArgumentList.Add(item);
        foreach (var arg in args)
            psi.ArgumentList.Add(arg);

        using var process = new Process { StartInfo = psi };
        process.Start();
        process.StandardInput.Close();

        using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        budget.CancelAfter(TimeSpan.FromSeconds(timeout));
        var stdoutTask = process.StandardOutput.ReadToEndAsync(budget.Token);
        var stderrTask = process.StandardError.ReadToEndAsync(budget.Token);
        try
        {
            await process.WaitForExitAsync(budget.Token);
        }
        catch (OperationCanceledException)
        {
            try { process.Kill(entireProcessTree: true); } catch { }
            return (false, "", "Git operation timed out or was cancelled.", 124, timer.ElapsedMilliseconds);
        }

        var stdout = ssh.Redact(await stdoutTask, secretToken, authorization);
        var stderr = ssh.Redact(await stderrTask, secretToken, authorization);
        return (process.ExitCode == 0, stdout.TrimEnd(), stderr.TrimEnd(), process.ExitCode, timer.ElapsedMilliseconds);
    }

    private static string? FindRefSha(string lsRemoteOutput, string targetRef)
    {
        foreach (var line in lsRemoteOutput.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var tab = line.IndexOfAny(['\t', ' ']);
            if (tab <= 0) continue;
            var sha = line[..tab].Trim();
            var refName = line[(tab + 1)..].Trim();
            if (string.Equals(refName, targetRef, StringComparison.Ordinal))
                return sha;
        }
        return null;
    }

    private static string? ExtractLineValue(string text, string prefix)
    {
        foreach (var line in text.Split('\n'))
        {
            var trimmed = line.TrimEnd('\r');
            if (trimmed.StartsWith(prefix, StringComparison.Ordinal))
                return trimmed[prefix.Length..].Trim();
        }
        return null;
    }

    private static string ExtractBlock(string text, string startMarker, string endMarker)
    {
        var start = text.IndexOf(startMarker + "\n", StringComparison.Ordinal);
        if (start < 0) return "";
        start += startMarker.Length + 1;
        var end = text.IndexOf("\n" + endMarker, start, StringComparison.Ordinal);
        if (end < 0) end = text.IndexOf(endMarker, start, StringComparison.Ordinal);
        return end < 0 ? text[start..] : text[start..end];
    }

    private static (string Branch, string Head, string Status, string Diff) ParseDiffOutput(string stdout)
    {
        var branch = ExtractLineValue(stdout, "RUNNER_BRANCH:") ?? "";
        var head = ExtractLineValue(stdout, "RUNNER_HEAD:") ?? "";
        var status = ExtractBlock(stdout, "RUNNER_STATUS_START", "RUNNER_STATUS_END").TrimEnd('\r', '\n');
        var diff = ExtractBlock(stdout, "RUNNER_DIFF_START", "RUNNER_DIFF_END").TrimEnd('\r', '\n');
        return (branch, head, status, diff);
    }

    private static string CreateIsolatedTempDir(string prefix)
    {
        var path = Path.Combine(Path.GetTempPath(), prefix + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path);
        return path;
    }

    private static void TryDeleteDirectory(string path)
    {
        try { if (Directory.Exists(path)) Directory.Delete(path, recursive: true); }
        catch { /* Best effort temp cleanup. */ }
    }

    private static string Quote(string value) => "'" + value.Replace("'", "'\"'\"'") + "'";

    private const string CommonWorkerPrelude = """
        set -eu
        unset GIT_DIR GIT_WORK_TREE GIT_INDEX_FILE GIT_CONFIG GIT_CONFIG_PARAMETERS
        unset GIT_TRACE GIT_TRACE_PACKET GIT_TRACE_CURL GIT_CURL_VERBOSE
        export GIT_CONFIG_NOSYSTEM=1 GIT_CONFIG_GLOBAL=/dev/null GIT_TERMINAL_PROMPT=0 GIT_CONFIG_COUNT=0
        die() { printf '%s\n' "$1" >&2; exit 1; }
        git_safe() {
            git -c core.hooksPath=/dev/null -c core.fsmonitor=false -c credential.helper= \
                -c http.followRedirects=false -c http.sslVerify=true -c protocol.allow=never \
                -c protocol.https.allow=always "$@"
        }
        g() { git_safe -C "$path" "$@"; }
        is_clone() {
            [ ! -L "$1" ] && [ ! -L "$1/.git" ] && [ -d "$1/.git" ]
        }
        select_checkout() {
            [ ! -L "$base" ] || die "Refusing a symbolic link at the repositories directory."
            if is_clone "$path"; then
                original=$(g remote get-url origin)
                [ "$original" = "$url" ] || path=$alternate
            elif [ ! -e "$path" ] && [ ! -L "$path" ] && [ -e "$alternate" ]; then
                path=$alternate
            fi
            if [ "$path" = "$alternate" ]; then
                printf 'runner-workspace=alternate\n'
            else
                printf 'runner-workspace=default\n'
            fi
        }
        verify_clone() {
            is_clone "$path" ||
                die "Expected a standalone clone in the worker workspace. Use Clone if it does not exist."
            remote=$(g remote get-url origin)
            [ "$remote" = "$url" ] || die "The selected workspace belongs to a different GitHub repository."
        }
        require_clean() {
            for state in MERGE_HEAD CHERRY_PICK_HEAD REVERT_HEAD rebase-apply rebase-merge sequencer; do
                [ ! -e "$path/.git/$state" ] || die "Finish the Git operation already in progress."
            done
            changes=$(g -c core.quotePath=false status --porcelain=v1 --untracked-files=all)
            [ -z "$changes" ] || die "Working tree has changes. Commit or stash them manually before continuing."
        }
        prepare_or_require_clean() {
            if [ "$op" = prepare ]; then
                case "$path" in
                    *--jira-*|*--pr-*|*--review-*|*--conflict-*)
                        for state in MERGE_HEAD CHERRY_PICK_HEAD REVERT_HEAD rebase-apply rebase-merge sequencer; do
                            rm -rf "$path/.git/$state" 2>/dev/null || true
                        done
                        g reset --hard -q
                        g clean -fdq
                        return 0
                        ;;
                esac
            fi
            require_clean
        }
        """;

    private const string WorkerScript = CommonWorkerPrelude + "\n" + """
        op=$1 path=$2 url=$3 default=$4 branch=$5 alternate=$6
        IFS= read -r authorization
        if [ -n "$authorization" ]; then
            export GIT_CONFIG_COUNT=1
            export GIT_CONFIG_KEY_0=http.https://github.com/.extraHeader
            export GIT_CONFIG_VALUE_0="Authorization: Basic $authorization"
        fi
        unset authorization

        read_remote_heads() {
            heads=$(git_safe ls-remote --heads -- "$url")
        }
        show_default_ref() {
            if ! printf '%s\n' "$heads" | awk -v ref="refs/heads/$default" '$2 == ref { print; found = 1 } END { exit !found }'; then
                printf 'Branch "%s" is missing. Available branches:\n' "$default" >&2
                printf '%s\n' "$heads" | awk 'NR <= 10 { sub(/^refs\/heads\//, "", $2); print "  " $2 }' >&2
                exit 1
            fi
        }
        empty_remote_notice() {
            printf '%s\n' "GitHub is reachable. This repository has no branches yet. Create its first commit on GitHub before preparing a feature branch."
        }
        clone_if_missing() {
            [ ! -L "$base" ] && [ ! -L "$path" ] || die "Refusing a symbolic link at the clone location."
            if [ ! -e "$path" ]; then
                [ "${heads+x}" = x ] || read_remote_heads
                mkdir -p -- "$base"
                if [ -z "$heads" ]; then
                    git_safe -c init.defaultBranch="$default" clone -- "$url" "$path"
                else
                    show_default_ref
                    git_safe clone --branch "$default" -- "$url" "$path"
                fi
            fi
            verify_clone
        }
        fetch_default() {
            if ! g rev-parse --verify --quiet HEAD >/dev/null; then
                read_remote_heads
                [ -n "$heads" ] || die "This repository has no branches yet. Create its first commit on GitHub before fetching or switching branches."
                show_default_ref
            fi
            g fetch --no-recurse-submodules -- "$url" "+refs/heads/$default:refs/remotes/origin/$default"
        }

        git_safe check-ref-format "refs/heads/$default" || die "Invalid default branch."
        base=${path%/*}
        select_checkout
        if [ "$op" = check_workspace ]; then
            exit 0
        fi
        if [ "$op" = clone_empty ]; then
            [ ! -L "$base" ] && [ ! -L "$path" ] || die "Refusing a symbolic link at the clone location."
            if [ ! -e "$path" ]; then
                mkdir -p -- "$base"
                git_safe -c init.defaultBranch="$default" init -q "$path"
                g remote add origin "$url"
            fi
            verify_clone
            g status --short --branch
            empty_remote_notice
            exit 0
        fi
        if [ "$op" = test ]; then
            read_remote_heads
            if [ -z "$heads" ]; then empty_remote_notice; else show_default_ref; fi
            exit
        fi
        if [ "$op" = prepare ]; then
            read_remote_heads
            [ -n "$heads" ] || die "This repository has no branches yet. Create its first commit on GitHub before preparing a feature branch."
            show_default_ref >/dev/null
        fi
        if [ "$op" = clone ] || [ "$op" = prepare ]; then
            clone_if_missing
        else
            verify_clone
        fi
        case "$op" in
            clone)
                g status --short --branch
                if ! g rev-parse --verify --quiet HEAD >/dev/null; then empty_remote_notice; fi
                ;;
            status) g status --short --branch ;;
            branches) g branch --all --no-color ;;
            fetch) fetch_default ;;
            pull)
                require_clean
                current=$(g symbolic-ref --quiet --short HEAD) || die "Switch to the default branch before pulling."
                [ "$current" = "$default" ] || die "Switch to the default branch before pulling."
                fetch_default
                if g rev-parse --verify --quiet HEAD >/dev/null; then
                    g merge-base --is-ancestor HEAD "refs/remotes/origin/$default" ||
                        die "The local default branch has commits not on the remote. Resolve it manually."
                fi
                g merge --ff-only --no-autostash --no-overwrite-ignore "refs/remotes/origin/$default"
                ;;
            branch|prepare)
                git_safe check-ref-format "refs/heads/$branch" || die "Invalid branch name."
                prepare_or_require_clean
                fetch_default
                if g show-ref --verify --quiet "refs/heads/$branch"; then
                    if [ "$op" = prepare ] && g merge-base --is-ancestor "refs/heads/$branch" "refs/remotes/origin/$default"; then
                        g switch --no-track --no-overwrite-ignore --no-recurse-submodules -C "$branch" "refs/remotes/origin/$default"
                    else
                        g switch --no-guess --no-overwrite-ignore --no-recurse-submodules "$branch"
                    fi
                else
                    g switch --no-track --no-overwrite-ignore --no-recurse-submodules -c "$branch" "refs/remotes/origin/$default"
                fi
                g status --short --branch
                ;;
        esac
        """;

    private const string WorkerBundleSyncScript = CommonWorkerPrelude + "\n" + """
        op=$1 path=$2 url=$3 default=$4 branch=$5 alternate=$6 bundle=$7
        IFS= read -r _unused || true
        trap 'rm -f -- "$bundle"' EXIT

        git_safe check-ref-format "refs/heads/$default" || die "Invalid default branch."
        base=${path%/*}
        select_checkout

        clone_from_bundle() {
            [ ! -L "$base" ] && [ ! -L "$path" ] || die "Refusing a symbolic link at the clone location."
            if [ ! -e "$path" ]; then
                mkdir -p -- "$base"
                git -c core.hooksPath=/dev/null -c core.fsmonitor=false clone --branch "$default" -- "$bundle" "$path"
                g remote set-url origin "$url"
            fi
            verify_clone
        }

        fetch_from_bundle() {
            git -c core.hooksPath=/dev/null -c core.fsmonitor=false -C "$path" \
                fetch --no-recurse-submodules -- "$bundle" "+refs/heads/$default:refs/remotes/origin/$default"
        }

        if [ "$op" = clone ] || [ "$op" = prepare ]; then
            clone_from_bundle
        else
            verify_clone
        fi

        case "$op" in
            clone)
                g status --short --branch
                ;;
            fetch)
                fetch_from_bundle
                ;;
            pull)
                require_clean
                current=$(g symbolic-ref --quiet --short HEAD) || die "Switch to the default branch before pulling."
                [ "$current" = "$default" ] || die "Switch to the default branch before pulling."
                fetch_from_bundle
                if g rev-parse --verify --quiet HEAD >/dev/null; then
                    g merge-base --is-ancestor HEAD "refs/remotes/origin/$default" ||
                        die "The local default branch has commits not on the remote. Resolve it manually."
                fi
                g merge --ff-only --no-autostash --no-overwrite-ignore "refs/remotes/origin/$default"
                ;;
            branch|prepare)
                git_safe check-ref-format "refs/heads/$branch" || die "Invalid branch name."
                prepare_or_require_clean
                fetch_from_bundle
                if g show-ref --verify --quiet "refs/heads/$branch"; then
                    if [ "$op" = prepare ] && g merge-base --is-ancestor "refs/heads/$branch" "refs/remotes/origin/$default"; then
                        g switch --no-track --no-overwrite-ignore --no-recurse-submodules -C "$branch" "refs/remotes/origin/$default"
                    else
                        g switch --no-guess --no-overwrite-ignore --no-recurse-submodules "$branch"
                    fi
                else
                    g switch --no-track --no-overwrite-ignore --no-recurse-submodules -c "$branch" "refs/remotes/origin/$default"
                fi
                g status --short --branch
                ;;
        esac
        """;

    private const string DiffScript = CommonWorkerPrelude + "\n" + """
        path=$1 url=$2 alternate=$3
        IFS= read -r _unused || true
        base=${path%/*}
        select_checkout
        verify_clone
        current=$(g symbolic-ref --quiet --short HEAD) || die "Worker is in detached HEAD state. Switch to a branch first."
        head=$(g rev-parse --verify --quiet HEAD || printf '(unborn)')
        printf 'RUNNER_BRANCH:%s\n' "$current"
        printf 'RUNNER_HEAD:%s\n' "$head"
        printf 'RUNNER_STATUS_START\n'
        g -c core.quotePath=false status --porcelain=v1 --untracked-files=all
        printf '\nRUNNER_STATUS_END\n'
        printf 'RUNNER_DIFF_START\n'
        if [ "$head" = "(unborn)" ]; then
            g diff --cached --no-ext-diff --no-textconv --no-color --
        else
            g diff --no-ext-diff --no-textconv --no-color HEAD --
        fi
        count=0
        g -c core.quotePath=false ls-files --others --exclude-standard | while IFS= read -r file; do
            [ -n "$file" ] || continue
            count=$((count + 1))
            [ "$count" -le 20 ] || { printf '... untracked diff output truncated ...\n'; break; }
            full="$path/$file"
            [ -f "$full" ] && [ ! -L "$full" ] || continue
            size=$(wc -c < "$full" 2>/dev/null || printf 0)
            [ "$size" -le 65536 ] || { printf '--- /dev/null\n+++ b/%s\n(binary or large file omitted)\n' "$file"; continue; }
            set +e
            (cd -- "$path" && git -c core.hooksPath=/dev/null diff --no-index --no-ext-diff --no-textconv --no-color -- /dev/null "$file")
            rc=$?
            set -e
            [ "$rc" -eq 0 ] || [ "$rc" -eq 1 ] || true
        done
        printf '\nRUNNER_DIFF_END\n'
        """;

    private const string PreCommitCheckScript = CommonWorkerPrelude + "\n" + """
        path=$1 url=$2 default=$3 expectedBranch=$4 alternate=$5 allowMerge=${6:-0}
        IFS= read -r _unused || true
        base=${path%/*}
        select_checkout
        verify_clone
        if [ "$allowMerge" = "1" ]; then
            for state in CHERRY_PICK_HEAD REVERT_HEAD rebase-apply rebase-merge sequencer; do
                [ ! -e "$path/.git/$state" ] || die "Finish the Git operation already in progress."
            done
            if g grep -nE '^(<<<<<<<|=======|>>>>>>>)' >/dev/null 2>&1; then
                die "Conflict markers still remain in tracked files."
            fi
        else
            for state in MERGE_HEAD CHERRY_PICK_HEAD REVERT_HEAD rebase-apply rebase-merge sequencer; do
                [ ! -e "$path/.git/$state" ] || die "Finish the Git operation already in progress."
            done
        fi
        current=$(g symbolic-ref --quiet --short HEAD) || die "Worker is in detached HEAD state. Switch to a branch first."
        if [ -n "$expectedBranch" ] && [ "$current" != "$expectedBranch" ]; then
            die "Worker is on '$current', expected '$expectedBranch'."
        fi
        changes=$(g -c core.quotePath=false status --porcelain=v1 --untracked-files=all)
        [ -n "$changes" ] || die "No changed or untracked files to commit."

        flagged=""
        add_flag() {
            if [ -z "$flagged" ]; then flagged="$1"; else flagged="$flagged, $1"; fi
        }
        changed_files=$(
            { g -c core.quotePath=false diff --name-only; g -c core.quotePath=false diff --cached --name-only; g -c core.quotePath=false ls-files --others --exclude-standard; } | sort -u
        )
        old_ifs=$IFS
        IFS='
        '
        validate_npmrc() {
            npmrc_file=$1
            [ -f "$npmrc_file" ] && [ ! -L "$npmrc_file" ] || return 1
            npmrc_size=$(wc -c < "$npmrc_file" 2>/dev/null || printf 999999)
            [ "$npmrc_size" -le 65536 ] || return 1
            if grep -Eq '-----BEGIN [A-Z0-9 ]*PRIVATE KEY-----|gh[pousr]_[A-Za-z0-9_]{15,}|github_pat_[A-Za-z0-9_]{15,}|AKIA[0-9A-Z]{16}|AIza[A-Za-z0-9_-]{30,}|sk-(proj-)?[A-Za-z0-9_-]{20,}|xox[baprs]-[A-Za-z0-9-]{10,}' -- "$npmrc_file" 2>/dev/null; then
                return 1
            fi
            awk '
            BEGIN { bad = 0 }
            {
                sub(/\r$/, "")
                gsub(/^[ \t]+|[ \t]+$/, "")
                if ($0 == "" || $0 ~ /^[#;]/) next
                if ($0 ~ /\$\{/ || $0 ~ /http:\/\// || $0 ~ /:\/\/[^\/]*@/) { bad = 1; exit }
                idx = index($0, "=")
                if (idx > 0) {
                    k = tolower(substr($0, 1, idx - 1))
                    v = substr($0, idx + 1)
                    gsub(/^[ \t]+|[ \t]+$/, "", k)
                    gsub(/^[ \t]+|[ \t]+$/, "", v)
                } else {
                    k = tolower($0)
                    v = ""
                }
                if (k ~ /^(\/\/|@|.*auth|.*token|.*password|.*passwd|.*secret|.*credential|username|email|cert|key|ca|proxy|script-shell|onload-script|browser|editor|strict-ssl)/) {
                    bad = 1; exit
                }
                if (k == "registry") {
                    if (v !~ /^https:\/\/registry\.(npmjs\.org|yarnpkg\.com)\/?$/) { bad = 1; exit }
                } else if (k !~ /^(legacy-peer-deps|strict-peer-deps|engine-strict|save-exact|fund|audit|audit-level|loglevel|prefer-offline|offline|package-lock|auto-install-peers|shamefully-hoist|node-linker|public-hoist-pattern|fetch-retries|fetch-retry-mintimeout|fetch-retry-maxtimeout|maxsockets|progress|color)$/) {
                    bad = 1; exit
                }
                if (k != "registry" && v !~ /^(true|false|[0-9]+|warn|error|info|silent|notice|http|silly|low|moderate|high|critical|hoisted|isolated|pnp|\*?)$/) {
                    bad = 1; exit
                }
            }
            END { exit bad }
            ' "$npmrc_file"
        }
        for file in $changed_files; do
            [ -n "$file" ] || continue
            base_name=${file##*/}
            if [ "$base_name" = ".npmrc" ]; then
                full="$path/$file"
                if [ -e "$full" ]; then
                    if ! validate_npmrc "$full"; then
                        add_flag "$file (unsafe npm configuration or secret)"
                    fi
                fi
                continue
            fi
            case "$base_name" in
                .env.example|.env.sample|.env.template) ;;
                .env|.env.*|*.pem|*.key|*.p12|*.pfx|*.jks|*.keystore|*.ppk|*.kdbx|id_rsa|id_ed25519|id_ecdsa|id_dsa|credentials.json|secrets.json|secrets.yml|secrets.yaml|.pypirc|.netrc|.git-credentials|auth.json)
                    add_flag "$file (sensitive filename)"
                    continue
                    ;;
            esac
            case "$file" in
                .ssh/*|*/.ssh/*|.aws/*|*/.aws/*|.kube/config|*/.kube/config|runner.sqlite*|*/runner.sqlite*)
                    add_flag "$file (sensitive path)"
                    continue
                    ;;
            esac
            full="$path/$file"
            if [ -f "$full" ] && [ ! -L "$full" ]; then
                size=$(wc -c < "$full" 2>/dev/null || printf 0)
                if [ "$size" -le 2097152 ]; then
                    if grep -Eq '-----BEGIN [A-Z0-9 ]*PRIVATE KEY-----|gh[pousr]_[A-Za-z0-9_]{15,}|github_pat_[A-Za-z0-9_]{15,}|AKIA[0-9A-Z]{16}|AIza[A-Za-z0-9_-]{30,}|sk-(proj-)?[A-Za-z0-9_-]{20,}|xox[baprs]-[A-Za-z0-9-]{10,}' -- "$full" 2>/dev/null; then
                        add_flag "$file (secret pattern)"
                    fi
                fi
            fi
        done
        IFS=$old_ifs
        [ -z "$flagged" ] || die "Sensitive file or secret detected: $flagged. Remove or unstage before committing."
        printf 'RUNNER_BRANCH:%s\n' "$current"
        """;

    private const string CommitScript = CommonWorkerPrelude + "\n" + """
        path=$1 url=$2 expectedBranch=$3 gitUser=$4 gitEmail=$5
        base=${path%/*}
        verify_clone
        current=$(g symbolic-ref --quiet --short HEAD) || die "Worker is in detached HEAD state."
        [ "$current" = "$expectedBranch" ] || die "Branch changed unexpectedly to '$current'."
        find "$path" -name "__pycache__" -type d -exec rm -rf {} + 2>/dev/null || true
        find "$path" -name "*.pyc" -type f -delete 2>/dev/null || true
        g add -A
        if ! g -c user.name="$gitUser" -c user.email="$gitEmail" commit --no-verify -F - >/dev/null; then
            g reset -q >/dev/null 2>&1 || true
            die "Git commit failed; uncommitted changes were preserved."
        fi
        sha=$(g rev-parse --verify HEAD)
        printf 'RUNNER_COMMIT_SHA:%s\n' "$sha"
        printf 'RUNNER_FILES_START\n'
        g -c core.quotePath=false diff-tree --no-commit-id --name-only -r HEAD
        printf '\nRUNNER_FILES_END\n'
        """;

    private const string BundleExportScript = CommonWorkerPrelude + "\n" + """
        path=$1 url=$2 default=$3 expectedBranch=$4 alternate=$5 bundle=$6
        IFS= read -r _unused || true
        base=${path%/*}
        select_checkout
        verify_clone
        require_clean
        current=$(g symbolic-ref --quiet --short HEAD) || die "Worker is in detached HEAD state. Switch to a branch first."
        if [ -n "$expectedBranch" ] && [ "$current" != "$expectedBranch" ]; then
            die "Worker is on '$current', expected '$expectedBranch'."
        fi
        head=$(g rev-parse --verify HEAD) || die "Branch '$current' has no commits yet."
        rm -f -- "$bundle"
        g bundle create "$bundle" "refs/heads/$current" >/dev/null
        printf 'RUNNER_BRANCH:%s\n' "$current"
        printf 'RUNNER_HEAD:%s\n' "$head"
        """;

    private const string InspectBranchScript = CommonWorkerPrelude + "\n" + """
        path=$1 url=$2 alternate=$3
        IFS= read -r _unused || true
        base=${path%/*}
        select_checkout
        verify_clone
        current=$(g symbolic-ref --quiet --short HEAD) || die "Worker is in detached HEAD state."
        head=$(g rev-parse --verify --quiet HEAD || printf '')
        printf 'RUNNER_BRANCH:%s\n' "$current"
        printf 'RUNNER_HEAD:%s\n' "$head"
        """;

    private const string SyncBaseMergeScript = CommonWorkerPrelude + "\n" + """
        path=$1 url=$2 expectedBranch=$3 baseBranch=$4 bundle=$5 gitUser=$6 gitEmail=$7
        IFS= read -r _unused || true
        trap 'rm -f -- "$bundle"' EXIT

        base=${path%/*}
        verify_clone
        require_clean
        current=$(g symbolic-ref --quiet --short HEAD) || die "Worker is in detached HEAD state."
        [ "$current" = "$expectedBranch" ] || die "Expected branch '$expectedBranch', found '$current'."
        git -C "$path" -c core.hooksPath=/dev/null -c core.fsmonitor=false -c protocol.file.allow=always \
            fetch --no-tags -- "$bundle" "refs/heads/$baseBranch:refs/remotes/origin/$baseBranch" >/dev/null
        if g merge-base --is-ancestor "refs/remotes/origin/$baseBranch" HEAD >/dev/null 2>&1; then
            printf 'RUNNER_SYNC_STATE:up_to_date\n'
            exit 0
        fi
        set +e
        g -c user.name="$gitUser" -c user.email="$gitEmail" merge --no-edit --no-commit "refs/remotes/origin/$baseBranch" >/dev/null 2>&1
        merge_rc=$?
        set -e
        conflicts=$(g diff --name-only --diff-filter=U || true)
        if [ "$merge_rc" -ne 0 ] || [ -n "$conflicts" ]; then
            printf 'RUNNER_SYNC_STATE:conflicted\n'
        else
            printf 'RUNNER_SYNC_STATE:merged_clean\n'
        fi
        printf 'RUNNER_CONFLICT_FILES_START\n'
        if [ -n "$conflicts" ]; then
            printf '%s\n' "$conflicts"
        fi
        printf '\nRUNNER_CONFLICT_FILES_END\n'
        """;

    private const string ConflictPrepareScript = CommonWorkerPrelude + "\n" + """
        path=$1 url=$2 branch=$3 baseBranch=$4 bundle=$5
        IFS= read -r _unused || true
        trap 'rm -f -- "$bundle"' EXIT

        base=${path%/*}
        mkdir -p "$base"
        [ ! -L "$base" ] && [ ! -L "$path" ] || die "Refusing a symbolic link at the checkout location."
        rm -rf -- "$path"
        unset GIT_ALLOW_PROTOCOL
        git -c core.hooksPath=/dev/null -c core.fsmonitor=false init -- "$path" >/dev/null
        g remote add origin "$url"
        git -C "$path" -c core.hooksPath=/dev/null -c core.fsmonitor=false -c protocol.file.allow=always \
            fetch --no-tags -- "$bundle" "refs/heads/$branch:refs/heads/$branch" "refs/heads/$baseBranch:refs/heads/$baseBranch" >/dev/null
        g checkout -f "$branch" >/dev/null
        set +e
        g -c user.name="Runner" -c user.email="runner@users.noreply.github.com" merge --no-ff --no-commit "$baseBranch" >/dev/null 2>&1
        merge_rc=$?
        set -e
        conflicts=$(g diff --name-only --diff-filter=U || true)
        if [ "$merge_rc" -ne 0 ] || [ -n "$conflicts" ]; then
            printf 'RUNNER_MERGE_STATE:conflicted\n'
        else
            printf 'RUNNER_MERGE_STATE:clean\n'
        fi
        printf 'RUNNER_CONFLICT_FILES_START\n'
        if [ -n "$conflicts" ]; then
            printf '%s\n' "$conflicts"
        fi
        printf '\nRUNNER_CONFLICT_FILES_END\n'
        """;

    private const string ReviewPrepareScript = CommonWorkerPrelude + "\n" + """
        path=$1 url=$2 branch=$3 baseBranch=$4 bundle=$5
        IFS= read -r _unused || true
        trap 'rm -f -- "$bundle"' EXIT

        base=${path%/*}
        mkdir -p "$base"
        [ ! -L "$base" ] && [ ! -L "$path" ] || die "Refusing a symbolic link at the checkout location."
        rm -rf -- "$path"
        unset GIT_ALLOW_PROTOCOL
        git -c core.hooksPath=/dev/null -c core.fsmonitor=false init -- "$path" >/dev/null
        g remote add origin "$url"
        git -C "$path" -c core.hooksPath=/dev/null -c core.fsmonitor=false -c protocol.file.allow=always \
            fetch --no-tags -- "$bundle" "refs/heads/$branch:refs/heads/$branch" "refs/heads/$baseBranch:refs/heads/$baseBranch" >/dev/null
        g checkout -f "$branch" >/dev/null
        """;

    private const string ArchitectPrepareScript = CommonWorkerPrelude + "\n" + """
        path=$1 url=$2 branch=$3 commitSha=$4 bundle=$5
        IFS= read -r _unused || true
        trap 'rm -f -- "$bundle"' EXIT

        base=${path%/*}
        mkdir -p "$base"
        [ ! -L "$base" ] && [ ! -L "$path" ] || die "Refusing a symbolic link at the checkout location."
        rm -rf -- "$path"
        unset GIT_ALLOW_PROTOCOL
        git -c core.hooksPath=/dev/null -c core.fsmonitor=false init -- "$path" >/dev/null
        g remote add origin "$url"
        git -C "$path" -c core.hooksPath=/dev/null -c core.fsmonitor=false -c protocol.file.allow=always \
            fetch --no-tags -- "$bundle" "refs/heads/$branch:refs/heads/$branch" >/dev/null
        g checkout -B "$branch" "$commitSha" >/dev/null
        """;

    private const string AutoBuildScript = """
        set -eu
        path=$PWD
        if [ -d "$path/.git" ]; then
            exclude_file="$path/.git/info/exclude"
            mkdir -p -- "$path/.git/info"
            touch -- "$exclude_file"
            for pat in node_modules/ dist/ bin/ obj/ .angular/ .vite/ .pytest_cache/ .mypy_cache/ __pycache__/; do
                grep -Fxq "$pat" "$exclude_file" 2>/dev/null || printf '%s\n' "$pat" >> "$exclude_file"
            done
        fi
        ran_flag=$(mktemp)
        fail_flag=$(mktemp)
        rm -f -- "$ran_flag" "$fail_flag"
        trap 'rm -f -- "$ran_flag" "$fail_flag"' EXIT

        slns=$(find . -maxdepth 3 \( -name .git -o -name node_modules -o -name bin -o -name obj \) -prune -o -type f \( -name '*.sln' -o -name '*.slnx' \) -print | sort)
        if [ -n "$slns" ] && command -v dotnet >/dev/null 2>&1; then
            printf '%s\n' "$slns" | while IFS= read -r sln; do
                [ -n "$sln" ] || continue
                : > "$ran_flag"
                echo "Building .NET solution $sln..."
                dotnet build "$sln" --nologo || { : > "$fail_flag"; break; }
            done
            [ ! -e "$fail_flag" ] || exit 1
        elif command -v dotnet >/dev/null 2>&1; then
            csprojs=$(find . -maxdepth 4 \( -name .git -o -name node_modules -o -name bin -o -name obj \) -prune -o -type f -name '*.csproj' -print | sort)
            if [ -n "$csprojs" ]; then
                printf '%s\n' "$csprojs" | while IFS= read -r proj; do
                    [ -n "$proj" ] || continue
                    : > "$ran_flag"
                    echo "Building .NET project $proj..."
                    dotnet build "$proj" --nologo || { : > "$fail_flag"; break; }
                done
                [ ! -e "$fail_flag" ] || exit 1
            fi
        fi

        pkgs=$(find . -maxdepth 3 \( -name .git -o -name node_modules -o -name dist -o -name bin -o -name obj -o -name coverage \) -prune -o -type f -name 'package.json' -print | sort)
        if [ -n "$pkgs" ] && command -v node >/dev/null 2>&1; then
            printf '%s\n' "$pkgs" | while IFS= read -r pkg; do
                [ -n "$pkg" ] || continue
                dir=${pkg%/*}
                has_build=$(node -e "const p=require(process.argv[1]); process.stdout.write(p.scripts && typeof p.scripts.build==='string' ? '1' : '0')" "$path/${pkg#./}" 2>/dev/null || printf '0')
                if [ "$has_build" = "1" ] || [ -f "$dir/tsconfig.json" ]; then
                    : > "$ran_flag"
                    (
                        set -eu
                        cd -- "$dir"
                        if [ ! -d node_modules ]; then
                            if [ -f package-lock.json ]; then
                                npm ci --no-audit --no-fund || { echo "npm ci failed; falling back to clean npm install..."; rm -rf node_modules; npm install --no-audit --no-fund --no-package-lock || { echo "npm install failed; retrying with --legacy-peer-deps..."; rm -rf node_modules; npm install --no-audit --no-fund --no-package-lock --legacy-peer-deps; }; }
                            else
                                npm install --no-audit --no-fund --no-package-lock || { echo "npm install failed; retrying with --legacy-peer-deps..."; rm -rf node_modules; npm install --no-audit --no-fund --no-package-lock --legacy-peer-deps; }
                            fi
                        fi
                        if [ "$has_build" = "1" ]; then
                            echo "Building Node project in $dir (npm run build)..."
                            npm run build
                        else
                            echo "Typechecking TypeScript project in $dir..."
                            if [ -x ./node_modules/.bin/tsc ]; then
                                ./node_modules/.bin/tsc --noEmit
                            else
                                npx --no-install tsc --noEmit
                            fi
                        fi
                    ) || { : > "$fail_flag"; break; }
                fi
            done
            [ ! -e "$fail_flag" ] || exit 1
        fi

        py_files=$(find . -maxdepth 4 \( -name .git -o -name .venv -o -name venv -o -name node_modules -o -name __pycache__ \) -prune -o -type f -name '*.py' -print | head -n 200)
        if [ -n "$py_files" ] && command -v python3 >/dev/null 2>&1; then
            printf '%s\n' "$py_files" | while IFS= read -r py; do
                [ -n "$py" ] || continue
                : > "$ran_flag"
                python3 -m py_compile "$py" || { : > "$fail_flag"; break; }
            done
            [ ! -e "$fail_flag" ] || exit 1
        fi

        if [ -f go.mod ] && command -v go >/dev/null 2>&1; then
            : > "$ran_flag"
            echo "Building Go module..."
            go build ./...
        fi

        if [ -f Cargo.toml ] && command -v cargo >/dev/null 2>&1; then
            : > "$ran_flag"
            echo "Checking Rust crate..."
            cargo check
        fi

        if [ ! -e "$ran_flag" ]; then
            echo "RUNNER_VERIFICATION:not_applicable"
        fi
        """;

    private const string AutoTestScript = """
        set -eu
        path=$PWD
        ran_flag=$(mktemp)
        fail_flag=$(mktemp)
        rm -f -- "$ran_flag" "$fail_flag"
        trap 'rm -f -- "$ran_flag" "$fail_flag"' EXIT

        slns=$(find . -maxdepth 3 \( -name .git -o -name node_modules -o -name bin -o -name obj \) -prune -o -type f \( -name '*.sln' -o -name '*.slnx' \) -print | sort)
        if [ -n "$slns" ] && command -v dotnet >/dev/null 2>&1; then
            dotnet_dir=${DOTNET_ROOT:-/usr/share/dotnet}
            [ -d "$dotnet_dir" ] || dotnet_dir=$(dirname "$(command -v dotnet)")
            needed_nets=$(find . -maxdepth 4 \( -name .git -o -name node_modules -o -name bin -o -name obj \) -prune -o -type f -name '*.csproj' -exec grep -ohE 'net[0-9]+\.[0-9]+' {} + 2>/dev/null | sed 's/^net//' | sort -u || true)
            for net_ver in $needed_nets; do
                [ -n "$net_ver" ] || continue
                has_core=$(find "$dotnet_dir/shared/Microsoft.NETCore.App" "$HOME/.dotnet/shared/Microsoft.NETCore.App" -maxdepth 1 -type d -name "${net_ver}.*" 2>/dev/null | head -n 1 || true)
                has_asp=$(find "$dotnet_dir/shared/Microsoft.AspNetCore.App" "$HOME/.dotnet/shared/Microsoft.AspNetCore.App" -maxdepth 1 -type d -name "${net_ver}.*" 2>/dev/null | head -n 1 || true)
                if [ -z "$has_core" ] || [ -z "$has_asp" ]; then
                    echo "Required .NET ${net_ver} runtime missing; installing automatically..."
                    if command -v curl >/dev/null 2>&1 && curl -fsSL https://dot.net/v1/dotnet-install.sh -o /tmp/dotnet-install.sh; then
                        target_dotnet=$dotnet_dir
                        if [ ! -w "$target_dotnet" ] && command -v sudo >/dev/null 2>&1 && sudo -n true 2>/dev/null; then
                            sudo -n bash /tmp/dotnet-install.sh --channel "$net_ver" --runtime aspnetcore --install-dir "$target_dotnet" || true
                        else
                            if [ ! -w "$target_dotnet" ]; then
                                target_dotnet="$HOME/.dotnet"
                                mkdir -p "$target_dotnet"
                                # Never symlink host/sdk to read-only /usr/share/dotnet: dotnet-install needs a writable host/fxr
                                # and vstest resolves testhost relative to sdk/, which would point back to /usr/share/dotnet.
                                if [ -L "$target_dotnet/host" ]; then rm -f "$target_dotnet/host"; fi
                                if [ -L "$target_dotnet/sdk" ]; then rm -f "$target_dotnet/sdk"; fi
                                for fw in Microsoft.NETCore.App Microsoft.AspNetCore.App; do
                                    if [ -d "$dotnet_dir/shared/$fw" ]; then
                                        mkdir -p "$target_dotnet/shared/$fw"
                                        for d in "$dotnet_dir/shared/$fw"/*; do
                                            [ -e "$d" ] || continue
                                            bn=${d##*/}
                                            [ -e "$target_dotnet/shared/$fw/$bn" ] || ln -s "$d" "$target_dotnet/shared/$fw/$bn" 2>/dev/null || true
                                        done
                                    fi
                                done
                                bash /tmp/dotnet-install.sh --channel "$net_ver" --install-dir "$target_dotnet" || true
                            else
                                bash /tmp/dotnet-install.sh --channel "$net_ver" --runtime aspnetcore --install-dir "$target_dotnet" || true
                            fi
                        fi
                        rm -f /tmp/dotnet-install.sh
                        dotnet_dir=$target_dotnet
                        export DOTNET_ROOT="$dotnet_dir"
                        export PATH="$dotnet_dir:$PATH"
                    fi
                fi
            done
            if [ -d "$HOME/.dotnet/shared/Microsoft.NETCore.App" ] && [ "$dotnet_dir" != "$HOME/.dotnet" ]; then
                export DOTNET_ROOT="$HOME/.dotnet"
                export PATH="$HOME/.dotnet:$PATH"
            fi
            printf '%s\n' "$slns" | while IFS= read -r sln; do
                [ -n "$sln" ] || continue
                : > "$ran_flag"
                echo "Testing .NET solution $sln..."
                dotnet test "$sln" --no-build --nologo || { : > "$fail_flag"; break; }
            done
            [ ! -e "$fail_flag" ] || exit 1
        fi

        pkgs=$(find . -maxdepth 3 \( -name .git -o -name node_modules -o -name dist -o -name bin -o -name obj -o -name coverage \) -prune -o -type f -name 'package.json' -print | sort)
        if [ -n "$pkgs" ] && command -v node >/dev/null 2>&1; then
            printf '%s\n' "$pkgs" | while IFS= read -r pkg; do
                [ -n "$pkg" ] || continue
                dir=${pkg%/*}
                test_script=$(node -e "const p=require(process.argv[1]); process.stdout.write(p.scripts && typeof p.scripts.test==='string' ? p.scripts.test : '')" "$path/${pkg#./}" 2>/dev/null || printf '')
                case "$test_script" in
                    ""|*"no test specified"*) continue ;;
                esac
                : > "$ran_flag"
                (
                    set -eu
                    cd -- "$dir"
                    export CI=true
                    if printf '%s' "$test_script" | grep -qE '(^| )ng test'; then
                        find_chrome() {
                            for b in "${CHROME_BIN:-}" "$(command -v google-chrome 2>/dev/null || true)" "$(command -v chromium 2>/dev/null || true)" "$(command -v chromium-browser 2>/dev/null || true)"; do
                                if [ -n "$b" ] && [ -x "$b" ]; then printf '%s' "$b"; return 0; fi
                            done
                            find "${HOME:-/home/worker}/.cache/ms-playwright" /root/.cache/ms-playwright /tmp/pw-runner -maxdepth 5 -type f \( -name chrome -o -name headless_shell -o -name chrome-headless-shell \) 2>/dev/null | head -n 1 || true
                        }
                        if [ ! -d node_modules ]; then
                            if [ -f package-lock.json ]; then
                                npm ci --no-audit --no-fund || { echo "npm ci failed; falling back to clean npm install..."; rm -rf node_modules; npm install --no-audit --no-fund --no-package-lock || { echo "npm install failed; retrying with --legacy-peer-deps..."; rm -rf node_modules; npm install --no-audit --no-fund --no-package-lock --legacy-peer-deps; }; }
                            else
                                npm install --no-audit --no-fund --no-package-lock || { echo "npm install failed; retrying with --legacy-peer-deps..."; rm -rf node_modules; npm install --no-audit --no-fund --no-package-lock --legacy-peer-deps; }
                            fi
                        fi
                        real_chrome=$(find_chrome)
                        if [ -z "$real_chrome" ]; then
                            echo "Headless browser not found in worker; installing Chromium automatically for Angular tests..."
                            if [ "$(id -u)" -eq 0 ] && command -v apt-get >/dev/null 2>&1; then
                                DEBIAN_FRONTEND=noninteractive apt-get update -qq && (apt-get install -y -qq --no-install-recommends chromium || apt-get install -y -qq --no-install-recommends chromium-browser) || true
                            elif command -v sudo >/dev/null 2>&1 && sudo -n true 2>/dev/null && command -v apt-get >/dev/null 2>&1; then
                                sudo -n DEBIAN_FRONTEND=noninteractive apt-get update -qq && sudo -n sh -c 'apt-get install -y -qq --no-install-recommends chromium || apt-get install -y -qq --no-install-recommends chromium-browser' || true
                            fi
                            real_chrome=$(find_chrome)
                        fi
                        if [ -z "$real_chrome" ] && command -v npm >/dev/null 2>&1; then
                            mkdir -p /tmp/pw-runner
                            npm --prefix /tmp/pw-runner install --no-save --no-audit --no-fund playwright >/dev/null 2>&1 || true
                            if [ -x /tmp/pw-runner/node_modules/.bin/playwright ]; then
                                /tmp/pw-runner/node_modules/.bin/playwright install chromium || true
                                if [ "$(id -u)" -eq 0 ]; then
                                    /tmp/pw-runner/node_modules/.bin/playwright install-deps chromium >/dev/null 2>&1 || true
                                elif command -v sudo >/dev/null 2>&1 && sudo -n true 2>/dev/null; then
                                    sudo -n /tmp/pw-runner/node_modules/.bin/playwright install-deps chromium >/dev/null 2>&1 || true
                                fi
                            fi
                            real_chrome=$(find_chrome)
                        fi
                        if [ -n "$real_chrome" ]; then
                            wrapper=$(mktemp "${TMPDIR:-/tmp}/runner-chrome-bin.XXXXXX") || exit 1
                            trap 'rm -f -- "$wrapper"' EXIT
                            printf '#!/bin/sh\nexec "%s" --no-sandbox --disable-dev-shm-usage "$@"\n' "$real_chrome" > "$wrapper"
                            chmod +x "$wrapper"
                            export CHROME_BIN="$wrapper"
                            if "$CHROME_BIN" --version >/dev/null 2>&1; then
                                if [ -f angular.json ] && grep -qE '@angular/build:unit-test|vitest' angular.json && ! grep -q 'karma' angular.json; then
                                    echo "Testing Angular 21+ Vitest project in $dir..."
                                    npm test -- --watch=false
                                else
                                    echo "Testing Angular project in $dir (CHROME_BIN=$CHROME_BIN)..."
                                    npm test -- --watch=false --browsers=ChromeHeadless
                                fi
                            else
                                echo "RUNNER_VERIFICATION:environment_blocked installed Chromium cannot run. Check worker system libraries." >&2
                                exit 1
                            fi
                        else
                            echo "RUNNER_VERIFICATION:environment_blocked Angular tests require a working Chrome or Chromium." >&2
                            exit 1
                        fi
                    else
                        if [ ! -d node_modules ]; then
                            if [ -f package-lock.json ]; then
                                npm ci --no-audit --no-fund || { echo "npm ci failed; falling back to clean npm install..."; rm -rf node_modules; npm install --no-audit --no-fund --no-package-lock || { echo "npm install failed; retrying with --legacy-peer-deps..."; rm -rf node_modules; npm install --no-audit --no-fund --no-package-lock --legacy-peer-deps; }; }
                            else
                                npm install --no-audit --no-fund --no-package-lock || { echo "npm install failed; retrying with --legacy-peer-deps..."; rm -rf node_modules; npm install --no-audit --no-fund --no-package-lock --legacy-peer-deps; }
                            fi
                        fi
                        echo "Testing Node project in $dir (npm test)..."
                        npm test
                    fi
                ) || { : > "$fail_flag"; break; }
            done
            [ ! -e "$fail_flag" ] || exit 1
        fi

        if [ ! -e "$ran_flag" ]; then
            echo "RUNNER_VERIFICATION:not_applicable"
        fi
        """;
}
