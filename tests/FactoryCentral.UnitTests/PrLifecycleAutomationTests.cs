using System.Net;
using System.Text;
using FactoryCentral.Application.Contracts;
using FactoryCentral.Domain.ControlCenter;
using FactoryCentral.Domain.Execution;
using FactoryCentral.Infrastructure.Connectivity;
using FactoryCentral.Infrastructure.ControlCenter;
using FactoryCentral.Infrastructure.Execution;
using FactoryCentral.Infrastructure.GitHub;
using FactoryCentral.Infrastructure.Persistence;
using FactoryCentral.Infrastructure.Security;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;

namespace FactoryCentral.UnitTests;

public class PrLifecycleAutomationTests : IDisposable
{
    private readonly string _dbPath = Path.Combine(Path.GetTempPath(), $"fc-prauto-{Guid.NewGuid():N}.db");
    private readonly TestDbFactory _factory;
    private readonly IConfiguration _config;
    private readonly FactoryVaultRegistry _vaults;

    public PrLifecycleAutomationTests()
    {
        var opts = new DbContextOptionsBuilder<FactoryCentralDbContext>().UseSqlite($"Data Source={_dbPath}").Options;
        _factory = new TestDbFactory(opts);
        using var db = _factory.CreateDbContext();
        db.Database.EnsureCreated();

        _config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Factory:ApiKey"] = "unit-test-secret-key-0123456789abcdef",
            ["Factory:PrAutomation:AutoMergeEnabled"] = "true"
        }).Build();
        _vaults = new FactoryVaultRegistry(_config);
    }

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        if (File.Exists(_dbPath)) File.Delete(_dbPath);
    }

    private (ControlCenterStore Store, Guid RepoId, string TaskId) SeedProjectAndDelivery(string issueKey = "TODOAPP-1", int prNumber = 1)
    {
        var store = new ControlCenterStore(_factory);
        var credId = Guid.NewGuid();
        var repoId = Guid.NewGuid();

        using (var db = _factory.CreateDbContext())
        {
            db.GitHubCredentials.Add(new GitHubCredential
            {
                Id = credId,
                Name = "gh-bot",
                Username = "gh-bot",
                ProtectedToken = _vaults.GitHubCredentials.Protect(credId, "ghp_test_token")
            });
            db.Projects.Add(new ProjectConfig
            {
                Id = repoId,
                Name = "todo-app",
                GitHubUrl = "https://github.com/org/todo-app.git",
                DefaultBranch = "main",
                JiraProjectKey = "TODOAPP",
                CredentialId = credId,
                AccessMode = "authenticated_read_write",
                PreferredProvider = "agy",
                IsExecutionEnabled = true
            });
            db.SaveChanges();
        }

        var intake = store.ReceiveJiraTask(new JiraIssueDto(
            "10001", issueKey, "Init API", null, null, "Task", "AI Pull Request", "Medium",
            null, ["ai-pr-created"], $"https://example.atlassian.net/browse/{issueKey}", DateTimeOffset.UtcNow),
            "https://example.atlassian.net", "corr-1");

        store.SaveTaskDelivery(new TaskDelivery
        {
            TaskId = intake.TaskId!,
            IssueKey = issueKey,
            WorkerId = Guid.NewGuid(),
            RepositoryId = repoId,
            PreparationCorrelationId = "prep-1",
            AgentRunId = Guid.NewGuid(),
            Branch = $"feature/{issueKey}",
            CommitSha = "sha-local",
            RemoteCommitSha = "sha-head-1",
            PrUrl = $"https://github.com/org/todo-app/pull/{prNumber}",
            PrNumber = prNumber,
            CreatedAt = DateTimeOffset.UtcNow.ToString("O")
        });

        return (store, repoId, intake.TaskId!);
    }

    [Fact]
    public async Task RunOnceAsync_QueuesReview_ThenFix_ThenAutoMerges_AndMarksDone()
    {
        var (store, repoId, taskId) = SeedProjectAndDelivery();
        var handler = new StubGitHubHandler { Classification = "clean", MergeableState = "clean" };
        var github = new GitHubClientService(new WorkerSshClient(_config, _vaults), handler);
        var svc = new PrLifecycleAutomationService(_factory, store, github, _vaults, null, _config, NullLogger<PrLifecycleAutomationService>.Instance);

        // 1. Clean open unreviewed PR -> queues AI review
        var step1 = await svc.RunOnceAsync(null, CancellationToken.None);
        Assert.Equal(1, step1.ReviewsQueued);
        var reviewExecId = store.ListPrReviews().Single().ExecutionId!;

        // Simulate review finishing with verdict = need-fix
        store.UpdatePrReviewStatus(reviewExecId, "Reviewed", "Worker-2k", "need-fix", "Missing tests", true);
        store.UpdateExecution(reviewExecId, status: "Reviewed", stage: "reviewed", finished: true);

        // 2. Reviewed as need-fix -> queues review fix
        var step2 = await svc.RunOnceAsync(null, CancellationToken.None);
        Assert.Equal(1, step2.ReviewFixesQueued);
        var fixExecId = store.ListPrReviews().Single().FixExecutionId!;

        var needFixState = Assert.Single(store.ListPrDeliveryLifecycles(repoId, "TODOAPP-1"));
        Assert.Equal("Fixing", needFixState.PrStatus);
        Assert.Contains(needFixState.AuditEvents, a => a.Outcome == "pr_fix_queued");

        // Simulate review fix pushing sha-head-2 and marking old review stale
        store.UpdateDeliveryCommits(taskId, "sha-local-2", "sha-head-2");
        store.UpdateReviewFixStatus(fixExecId, "PR Updated");
        store.UpdateExecution(fixExecId, status: "PR Updated", stage: "pr_updated", remoteCommitSha: "sha-head-2", finished: true);
        handler.HeadSha = "sha-head-2";

        // 3. New head SHA -> queues fresh AI review
        var step3 = await svc.RunOnceAsync(null, CancellationToken.None);
        Assert.Equal(1, step3.ReviewsQueued);
        var review2ExecId = store.ListPrReviews().OrderByDescending(r => r.UpdatedAt).First().ExecutionId!;

        // Simulate review2 approving PR (ready-for-merge)
        store.UpdatePrReviewStatus(review2ExecId, "Reviewed", "Worker-2k", "ready-for-merge", "VERDICT: READY_FOR_MERGE", true);
        store.UpdateExecution(review2ExecId, status: "Reviewed", stage: "reviewed", finished: true);

        var readyState = Assert.Single(store.ListPrDeliveryLifecycles(repoId, "TODOAPP-1"));
        Assert.Equal("Ready to Merge", readyState.PrStatus);
        Assert.Equal("ready-for-merge", readyState.ReviewVerdict);

        // 4. Reviewed as ready-for-merge + checks passed -> auto-merges PR and marks Done
        var step4 = await svc.RunOnceAsync(null, CancellationToken.None);
        Assert.Equal(1, step4.PullRequestsMerged);
        Assert.Empty(store.PendingMergeDeliveries());

        // Regression guard: multiple audit events sharing the same correlation ID (e.g. executionId) must not collide
        store.RecordAuditLog(review2ExecId, "pr_reviewed", "Second audit entry with same executionId", true, "TODOAPP-1");

        var mergedState = Assert.Single(store.ListPrDeliveryLifecycles(repoId, "TODOAPP-1"));
        Assert.Equal("Merged", mergedState.PrStatus);
        Assert.NotNull(mergedState.MergedAt);
        Assert.Contains(mergedState.AuditEvents, a => a.Outcome == "pr_merged");
        var queueMeta = store.GetQueueLifecycleMetadata();
        Assert.Equal("Merged", queueMeta.DeliveryStatuses[taskId]);
        Assert.Equal("ready-for-merge", queueMeta.ReviewVerdicts[review2ExecId]);

        var pendingJira = store.PendingJiraLifecycleSync();
        var doneSync = Assert.Single(pendingJira, x => x.IssueKey == "TODOAPP-1");
        Assert.Equal("Done", doneSync.TargetJiraStatus);
        Assert.Equal("ai-done", doneSync.TargetLabel);
    }

    [Theory]
    [InlineData("You must install or update .NET to run this application.\nFramework: 'Microsoft.NETCore.App', version '8.0.0'", true)]
    [InlineData("error NETSDK1045: The current .NET SDK does not support targeting .NET 8.0.", true)]
    [InlineData("RUNNER_VERIFICATION:environment_blocked Angular tests require Chromium.", true)]
    [InlineData("Failed TodoApp.Tests.CategoryTests. Expected: 3. Actual: 2.", false)]
    public void VerificationFailure_DistinguishesEnvironmentFromSourceFailure(string stderr, bool expected)
    {
        var result = new WorkerResult(false, "ok", "", stderr, 1, 0, "Command failed.");
        Assert.Equal(expected, AgentVerification.IsEnvironmentFailure(result));
    }

    [Fact]
    public async Task RunOnceAsync_VerificationBlocked_DoesNotQueueFixOrMerge()
    {
        var (store, repoId, taskId) = SeedProjectAndDelivery();
        var handler = new StubGitHubHandler { Classification = "clean", MergeableState = "clean" };
        var github = new GitHubClientService(new WorkerSshClient(_config, _vaults), handler);
        var svc = new PrLifecycleAutomationService(_factory, store, github, _vaults, null, _config, NullLogger<PrLifecycleAutomationService>.Instance);

        var first = await svc.RunOnceAsync(null, CancellationToken.None);
        Assert.Equal(1, first.ReviewsQueued);
        var reviewExecId = Assert.Single(store.ListPrReviews()).ExecutionId!;
        store.UpdatePrReviewStatus(reviewExecId, "VerificationBlocked", reviewComment: "Worker is missing .NET 8.");
        store.UpdateExecution(reviewExecId, status: "Failed", buildStatus: "passed",
            testStatus: AgentVerification.EnvironmentBlocked, finished: true);

        var delivery = Assert.Single(store.PendingMergeDeliveries());
        store.UpsertDetectedConflict(delivery, "main", "previous-head", "previous-base", delivery.PrUrl);
        store.UpdateConflictStatus(taskId, "PRUpdated", [], null, "sha-head-1");

        var blocked = Assert.Single(store.ListPrDeliveryLifecycles(repoId, "TODOAPP-1"));
        Assert.Equal("Verification Blocked", blocked.PrStatus);
        var next = await svc.RunOnceAsync(null, CancellationToken.None);
        Assert.Equal(0, next.ReviewsQueued);
        Assert.Equal(0, next.ReviewFixesQueued);
        Assert.Equal(0, next.PullRequestsMerged);
    }

    [Fact]
    public async Task RunOnceAsync_QueuesConflictResolution_WhenPrIsConflicted()
    {
        var (store, _, _) = SeedProjectAndDelivery("TODOAPP-2", 2);
        var handler = new StubGitHubHandler { Classification = "conflicted", Mergeable = false, MergeableState = "dirty" };
        var github = new GitHubClientService(new WorkerSshClient(_config, _vaults), handler);
        var svc = new PrLifecycleAutomationService(_factory, store, github, _vaults, null, _config, NullLogger<PrLifecycleAutomationService>.Instance);

        var res = await svc.RunOnceAsync(null, CancellationToken.None);
        Assert.Equal(1, res.ConflictsQueued);
        Assert.Equal(0, res.ReviewsQueued);

        var conflict = Assert.Single(store.ListConflicts());
        Assert.Equal("WaitingForWorker", conflict.Status);
    }

    [Fact]
    public void MarkDeliveryMerged_CancelsRecoveryRequiredAndQueuedExecutions_AndResolvesConflicts()
    {
        var (store, repoId, taskId) = SeedProjectAndDelivery("TODOAPP-15", 16);
        var workerId = Guid.NewGuid();
        var conflict = store.UpsertDetectedConflict(
            store.GetTaskDelivery(taskId, "TODOAPP-15")!, "main", "sha-head-1", "sha-base",
            "https://github.com/org/todo-app/pull/16");
        Assert.Equal("MergeConflictDetected", conflict.Status);

        var (exec, created, _) = store.SubmitConflictResolution(taskId, "agy", null, 900, approveWithoutChecks: true);
        Assert.True(created);
        using (var db = _factory.CreateDbContext())
        {
            var row = db.TaskExecutions.Single(e => e.ExecutionId == exec!.ExecutionId);
            row.WorkerId = workerId;
            row.WorkerName = "Worker-2k";
            row.Status = "Preparing";
            db.SaveChanges();
        }
        Assert.Equal(1, store.RecoverInterruptedExecutions());

        Assert.True(store.WorkerReserved(workerId));
        Assert.True(store.MarkDeliveryMerged(taskId, mergeCommitSha: "abc123"));

        Assert.False(store.WorkerReserved(workerId));
        var updatedExec = store.GetExecution(exec!.ExecutionId);
        Assert.Equal("Cancelled", updatedExec!.Status);
        var retry = store.RetryExecution(exec.ExecutionId);
        Assert.True(retry.Found);
        Assert.False(retry.Retried);
        var updatedConflict = Assert.Single(store.ListConflicts());
        Assert.Equal("Resolved", updatedConflict.Status);
    }

    [Fact]
    public async Task RunOnceAsync_RequeuesConflictResolution_WhenPRUpdatedRemainsConflictedWithCachedBaseSha()
    {
        var (store, _, taskId) = SeedProjectAndDelivery("TODOAPP-14", 15);
        var handler = new StubGitHubHandler { Classification = "conflicted", Mergeable = false, MergeableState = "dirty" };
        var github = new GitHubClientService(new WorkerSshClient(_config, _vaults), handler);
        var svc = new PrLifecycleAutomationService(_factory, store, github, _vaults, null, _config, NullLogger<PrLifecycleAutomationService>.Instance);

        // 1. First conflict -> WaitingForWorker (attempt 1)
        var step1 = await svc.RunOnceAsync(null, CancellationToken.None);
        Assert.Equal(1, step1.ConflictsQueued);
        var exec1 = Assert.Single(store.ListConflicts()).ExecutionId!;

        // 2. Conflict worker pushes PRUpdated, yet GitHub still returns conflicted with cached base SHA
        store.UpdateExecution(exec1, status: "PR Updated", stage: "pr_updated", finished: true);
        store.UpdateConflictStatus(taskId, "PRUpdated");

        var step2 = await svc.RunOnceAsync(null, CancellationToken.None);
        Assert.Equal(1, step2.ConflictsQueued);
        var conflict = Assert.Single(store.ListConflicts());
        Assert.Equal("WaitingForWorker", conflict.Status);
        Assert.Equal(2, conflict.AttemptCount);
    }

    [Fact]
    public async Task AutoMerge_BlockedWhenReviewExecutionBuildFailed()
    {
        var (store, repoId, _) = SeedProjectAndDelivery("TODOAPP-99", 99);
        var delivery = Assert.Single(store.PendingMergeDeliveries());
        var (_, exec, created, _) = store.SubmitPrReview(
            delivery, "main", "sha-head-1", "sha-base", delivery.PrUrl, "agy", 900);
        Assert.True(created);
        Assert.NotNull(exec);
        store.UpdateExecution(exec!.ExecutionId, status: "Reviewed", stage: "reviewed", buildStatus: "failed", testStatus: "not_configured", finished: true);
        store.UpdatePrReviewStatus(exec.ExecutionId, "Reviewed", "Worker-1", "ready-for-merge", "Looks good", true);

        var gh = new GitHubClientService(new WorkerSshClient(_config, _vaults), new StubGitHubHandler { HeadSha = "sha-head-1" });
        var svc = new PrLifecycleAutomationService(_factory, store, gh, _vaults, null, _config, NullLogger<PrLifecycleAutomationService>.Instance);

        var res = await svc.RunOnceAsync(null, CancellationToken.None);
        Assert.Equal(0, res.PullRequestsMerged);
        var lifecycle = Assert.Single(store.ListPrDeliveryLifecycles(repoId, "TODOAPP-99"));
        Assert.NotEqual("Merged", lifecycle.PrStatus);
    }

    [Fact]
    public void RecordVisualQaFailureNeedFix_PersistsNeedFixReviewAndMandatoryFinding()
    {
        var (store, repoId, taskId) = SeedProjectAndDelivery("SOCIALMEAI-99", 99);
        var delivery = Assert.Single(store.PendingMergeDeliveries());
        var vqaRun = new FactoryCentral.Domain.Execution.VisualQaRun
        {
            Id = "vqarun-fail-1",
            TaskId = taskId,
            IssueKey = "SOCIALMEAI-99",
            RepositoryId = repoId,
            PrNumber = 99,
            HeadSha = "sha-head-1",
            BaseSha = "sha-base",
            RequirementId = "REQ-TEST",
            PayloadHash = new string('a', 64),
            DeveloperWorkerId = delivery.WorkerId.ToString(),
            ReviewerId = "qa-reviewer-other",
            IndependentReview = true,
            Status = "Failed",
            TotalCases = 54,
            PassedCases = 40,
            FailedCases = 14,
            Summary = "14 visual cases exceeded 8px tolerance.",
            FailureReasonsJson = "[\"notifications/375x812/light failed\"]",
            CreatedAtUtc = DateTimeOffset.UtcNow.ToString("O"),
            UpdatedAtUtc = DateTimeOffset.UtcNow.ToString("O")
        };
        store.SaveVisualQaRun(vqaRun);

        var rev = store.RecordVisualQaFailureNeedFix(delivery, "main", "sha-head-1", "sha-base", vqaRun);
        Assert.Equal("Reviewed", rev.Status);
        Assert.Equal("need-fix", rev.Verdict);
        var finding = Assert.Single(store.ListReviewFindings(taskId, "SOCIALMEAI-99", onlyUnresolved: true));
        Assert.Equal("VQA-R01-01", finding.FindingCode);
        Assert.True(finding.Mandatory);
    }

    [Fact]
    public void ReviewFixRetry_ResumesExistingPr_PreservesHistory_AndBoundsRetries()
    {
        var (store, repoId, taskId) = SeedProjectAndDelivery("SOCIALMEAI-1", 1);
        var delivery = Assert.Single(store.PendingMergeDeliveries());
        var (_, revExec, revCreated, _) = store.SubmitPrReview(
            delivery, "main", "sha-head-1", "sha-base", delivery.PrUrl, "agy", 900);
        Assert.True(revCreated);
        store.UpdateExecution(revExec!.ExecutionId, status: "Reviewed", stage: "reviewed", finished: true);
        store.UpdatePrReviewStatus(revExec.ExecutionId, "Reviewed", "Worker-2k1", "need-fix", "ng build failed", true);

        var (_, fix1, fixCreated, _) = store.SubmitReviewFix("SOCIALMEAI-1", "agy", null, 900, approveWithoutChecks: true, maxReviewFixCycles: 3);
        Assert.True(fixCreated);
        Assert.NotNull(fix1);
        Assert.Equal(1, fix1!.PrNumber);
        Assert.Equal(delivery.PrUrl, fix1.PrUrl);

        // Simulate recoverable pre-commit failure on review_fix #1
        store.UpdateExecution(fix1.ExecutionId, status: "Failed", stage: "failed",
            errorMessage: "Pre-commit check failed. Uncommitted changes were preserved.", finished: true);
        store.UpdateReviewFixStatus(fix1.ExecutionId, "Failed");

        // Retry creates a new execution row preserving fix1 in audit history and resuming PR #1
        var (found1, retried1, fix2, _) = store.RetryExecution(fix1.ExecutionId, maxAttempts: 2);
        Assert.True(found1);
        Assert.True(retried1);
        Assert.NotNull(fix2);
        Assert.NotEqual(fix1.ExecutionId, fix2!.ExecutionId);
        Assert.Equal(1, fix2.PrNumber);
        Assert.Equal(delivery.PrUrl, fix2.PrUrl);
        Assert.Equal("Queued", fix2.Status);
        Assert.Equal(1, fix2.AttemptCount);
        Assert.Equal(fix2.ExecutionId, store.ListPrReviews().Single().FixExecutionId);

        // Fail fix2 and retry once more (attempt 2/2)
        store.UpdateExecution(fix2.ExecutionId, status: "Failed", stage: "failed", errorMessage: "Transient error", finished: true);
        var (_, retried2, fix3, _) = store.RetryExecution(fix2.ExecutionId, maxAttempts: 2);
        Assert.True(retried2);
        Assert.Equal(2, fix3!.AttemptCount);

        // Attempt 3 exceeds maxAttempts=2 -> bounded, refuses infinite retry loop
        store.UpdateExecution(fix3.ExecutionId, status: "Failed", stage: "failed", errorMessage: "Transient error", finished: true);
        var (_, retried3, _, msg3) = store.RetryExecution(fix3.ExecutionId, maxAttempts: 2);
        Assert.False(retried3);
        Assert.Contains("retry limit", msg3, StringComparison.OrdinalIgnoreCase);

        var lifecycle = Assert.Single(store.ListPrDeliveryLifecycles(repoId, "SOCIALMEAI-1"));
        Assert.Equal(3, lifecycle.FixCount); // All attempts preserved in history
    }

    private sealed class StubGitHubHandler : HttpMessageHandler
    {
        public string HeadSha { get; set; } = "sha-head-1";
        public string Classification { get; set; } = "clean";
        public bool Mergeable { get; set; } = true;
        public string MergeableState { get; set; } = "clean";

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri?.AbsolutePath ?? "";
            if (request.Method == HttpMethod.Get && path.Contains("/pulls/", StringComparison.Ordinal))
            {
                var json = $$"""
                {
                  "state": "open",
                  "merged": false,
                  "mergeable": {{(Mergeable ? "true" : "false")}},
                  "mergeable_state": "{{MergeableState}}",
                  "html_url": "https://github.com/org/todo-app/pull/1",
                  "head": { "sha": "{{HeadSha}}", "ref": "feature/TODOAPP-1" },
                  "base": { "sha": "sha-base", "ref": "main" }
                }
                """;
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(json, Encoding.UTF8, "application/json")
                });
            }

            if (request.Method == HttpMethod.Get && path.EndsWith("/check-runs", StringComparison.Ordinal))
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{ "check_runs": [] }""", Encoding.UTF8, "application/json")
                });
            }

            if (request.Method == HttpMethod.Put && path.EndsWith("/merge", StringComparison.Ordinal))
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{ "merged": true, "sha": "sha-merged-1", "message": "Pull Request successfully merged" }""", Encoding.UTF8, "application/json")
                });
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        }
    }

    private sealed class TestDbFactory(DbContextOptions<FactoryCentralDbContext> opts) : IDbContextFactory<FactoryCentralDbContext>
    {
        public FactoryCentralDbContext CreateDbContext() => new(opts);
    }
}
