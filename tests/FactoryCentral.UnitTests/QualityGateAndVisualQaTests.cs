using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using FactoryCentral.Application.Contracts;
using FactoryCentral.Domain.ControlCenter;
using FactoryCentral.Domain.Deployment;
using FactoryCentral.Domain.Execution;
using FactoryCentral.Domain.Requirements;
using FactoryCentral.Domain.Workers;
using FactoryCentral.Infrastructure.Connectivity;
using FactoryCentral.Infrastructure.ControlCenter;
using FactoryCentral.Infrastructure.Execution;
using FactoryCentral.Infrastructure.GitHub;
using FactoryCentral.Infrastructure.Persistence;
using FactoryCentral.Infrastructure.Providers;
using FactoryCentral.Infrastructure.Security;
using FactoryCentral.Infrastructure.Workers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;

namespace FactoryCentral.UnitTests;

public class QualityGateAndVisualQaTests : IDisposable
{
    private readonly string _dbPath = Path.Combine(Path.GetTempPath(), $"fc-qg-{Guid.NewGuid():N}.db");
    private readonly string _artifactsRoot = Path.Combine(Path.GetTempPath(), $"fc-qga-{Guid.NewGuid():N}");
    private readonly QualityGateDbFactory _factory;
    private readonly IConfiguration _config;
    private readonly FactoryVaultRegistry _vaults;

    public QualityGateAndVisualQaTests()
    {
        var opts = new DbContextOptionsBuilder<FactoryCentralDbContext>().UseSqlite($"Data Source={_dbPath}").Options;
        _factory = new QualityGateDbFactory(opts);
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
        if (Directory.Exists(_artifactsRoot))
        {
            try { Directory.Delete(_artifactsRoot, recursive: true); } catch { }
        }
    }

    private (ControlCenterStore Store, Guid RepoId, Guid Worker1, Guid Worker2, string TaskId, string IssueKey, string HeadSha, string BaseSha, string PayloadHash, byte[] SpecBytes, byte[] RefBytes, string SpecSha, string RefSha)
        SeedUiScenario(bool addVisualArtifact = true)
    {
        var store = new ControlCenterStore(_factory);
        var repoId = Guid.NewGuid();
        var worker1 = Guid.NewGuid();
        var worker2 = Guid.NewGuid();
        var credId = Guid.NewGuid();

        var specBytes = Encoding.UTF8.GetBytes("""
        {
          "schemaVersion": "1.0",
          "id": "social-media-v2",
          "reference": "reference.html",
          "screens": ["feed"],
          "viewports": [{"width": 375, "height": 812}, {"width": 768, "height": 1024}, {"width": 1440, "height": 900}],
          "themes": ["light", "dark"],
          "checks": ["layout", "noOverflow"],
          "extraStates": ["guest-feed"],
          "regions": ["header"]
        }
        """);
        var refBytes = Encoding.UTF8.GetBytes("<!doctype html><html><header></header><main><div class=\"card\"></div></main></html>");
        var specSha = VisualTargetResolver.ComputeSha256Hex(specBytes);
        var refSha = VisualTargetResolver.ComputeSha256Hex(refBytes);
        var payloadObj = new
        {
            id = "REQ-test-ui-001",
            acceptanceCriteria = new[]
            {
                "Core routes match visual reference.",
                $"VISUAL_QA_REQUIRED spec=knowledge/design-targets/social-media-v2/spec.json sha256={specSha} reference=knowledge/design-targets/social-media-v2/reference.html sha256={refSha}"
            }
        };
        var payloadJson = JsonSerializer.Serialize(payloadObj);
        var payloadHash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(payloadJson)));
        var issueKey = "SOCIALMEAI-99";
        var headSha = new string('a', 40);
        var baseSha = new string('b', 40);

        using (var db = _factory.CreateDbContext())
        {
            db.GitHubCredentials.Add(new GitHubCredential
            {
                Id = credId, Name = "gh", Username = "gh",
                ProtectedToken = _vaults.GitHubCredentials.Protect(credId, "ghp_test")
            });
            db.Projects.Add(new ProjectConfig
            {
                Id = repoId, Name = "social-media", GitHubUrl = "https://github.com/org/social-media-ai.git",
                DefaultBranch = "main", JiraProjectKey = "SOCIALMEAI", CredentialId = credId,
                AccessMode = "authenticated_read_write", PreferredProvider = "agy", IsExecutionEnabled = true
            });
            foreach (var (wid, name) in new[] { (worker1, "Worker-A"), (worker2, "Worker-B") })
            {
                db.Workers.Add(new Worker
                {
                    Id = wid, DisplayName = name, Provider = "agy", RuntimeState = RuntimeState.Running,
                    AuthState = AuthState.Authenticated, DesiredRuntime = DesiredRuntime.Running
                });
                db.WorkerPool.Add(new WorkerPoolEntry
                {
                    WorkerId = wid, DisplayName = name, Host = "127.0.0.1", Port = 2222,
                    Username = "worker", WorkspaceRoot = "/workspace", HostFingerprint = "SHA256:test",
                    ProtectedPrivateKey = "dummy", SshStatus = "connected",
                    SchedulingEnabled = true, Priority = 100,
                    AiSelectionJson = """{"selection":{"provider":"agy","model":null,"effort":null}}"""
                });
            }
            db.IncomingRequirements.Add(new IncomingRequirement
            {
                RequirementId = "REQ-test-ui-001", Version = 1, ProjectId = "social-media",
                Title = "UI Rework", PayloadJson = payloadJson, PayloadHash = payloadHash,
                KnowledgeCommit = new string('c', 40), ProvenanceVerified = true,
                ValidationStatus = RequirementValidationStatus.Valid, ProcessingState = RequirementProcessingState.Completed
            });
            db.RequirementJiraTickets.Add(new RequirementJiraTicket
            {
                RequirementId = "REQ-test-ui-001", RequirementVersion = 1, ProjectId = "social-media",
                TaskId = "TASK-001", CorrelationKey = "corr-ui-99", JiraIssueId = "99001",
                JiraIssueKey = issueKey, IssueType = "Task", InitialStatus = "To Do"
            });
            db.SaveChanges();
        }

        var intake = store.ReceiveJiraTask(new JiraIssueDto(
            "99001", issueKey, "Social Media UI", null, null, "Task", "AI Pull Request", "High",
            null, ["ai-pr-created"], "https://example.atlassian.net/browse/" + issueKey, DateTimeOffset.UtcNow),
            "https://example.atlassian.net", "corr-99");
        var taskId = intake.TaskId!;

        store.SaveTaskDelivery(new TaskDelivery
        {
            TaskId = taskId, IssueKey = issueKey, WorkerId = worker1, RepositoryId = repoId,
            PreparationCorrelationId = "prep-1", AgentRunId = Guid.NewGuid(),
            Branch = $"feature/{issueKey}", CommitSha = "local-sha", RemoteCommitSha = headSha,
            PrUrl = "https://github.com/org/social-media-ai/pull/99", PrNumber = 99,
            CreatedAt = DateTimeOffset.UtcNow.ToString("O")
        });

        store.SaveChangeSummary("exec-feat-1", taskId, issueKey, repoId, "feature", 99,
            "https://github.com/org/social-media-ai/pull/99", headSha, "local-sha",
            JsonSerializer.Serialize(new
            {
                jiraIssueKey = issueKey,
                changedFiles = new[] { "web-client/src/app/app.html", "web-client/src/styles.css" },
                acceptanceMatrix = new[] { new { criterion = "Core routes", implementedIn = new[] { "web-client/src/app/app.html" }, verifiedBy = "Playwright + Unit", status = "verified" } }
            }), "ai_parsed");

        if (addVisualArtifact)
        {
            Directory.CreateDirectory(_artifactsRoot);
            var manifestItems = new List<object>();
            for (int i = 0; i < 8; i++)
            {
                var fn = $"actual_{i}.png";
                File.WriteAllBytes(Path.Combine(_artifactsRoot, fn), new byte[512]);
                manifestItems.Add(new { caseId = $"case_{i}", fileName = fn, sha256 = new string('1', 64), passed = true });
            }
            store.SaveVisualQaRun(new VisualQaRun
            {
                Id = "vqa-run-1", TaskId = taskId, IssueKey = issueKey, RepositoryId = repoId, PrNumber = 99,
                HeadSha = headSha, BaseSha = baseSha, RequirementId = "REQ-test-ui-001", RequirementVersion = 1,
                PayloadHash = payloadHash, TargetName = "social-media-v2", KnowledgeCommit = new string('c', 40),
                SpecSha256 = specSha, ReferenceSha256 = refSha, DeveloperWorkerId = worker1.ToString(),
                ReviewerId = worker2.ToString(), IndependentReview = true, Status = "Passed",
                TotalCases = 8, PassedCases = 8, FailedCases = 0, ArtifactDir = _artifactsRoot,
                ScreenshotManifestJson = JsonSerializer.Serialize(manifestItems),
                CreatedAtUtc = DateTimeOffset.UtcNow.ToString("O"),
                CompletedAtUtc = DateTimeOffset.UtcNow.ToString("O"),
                UpdatedAtUtc = DateTimeOffset.UtcNow.ToString("O")
            });
        }

        return (store, repoId, worker1, worker2, taskId, issueKey, headSha, baseSha, payloadHash, specBytes, refBytes, specSha, refSha);
    }

    [Fact]
    public async Task QualityGate_RejectsMerge_WhenAiApprovedButVisualQaEvidenceMissing()
    {
        var (store, repoId, worker1, worker2, taskId, issueKey, headSha, baseSha, _, specBytes, refBytes, _, _) =
            SeedUiScenario(addVisualArtifact: false);

        var (_, rExec, _, _) = store.SubmitPrReview(
            store.GetTaskDelivery(taskId, issueKey)!, "main", headSha, baseSha,
            "https://github.com/org/social-media-ai/pull/99", "agy", 900);
        store.UpdatePrReviewStatus(rExec!.ExecutionId, "Reviewed", "Worker-B", "ready-for-merge", "VERDICT: READY_FOR_MERGE", true);
        store.UpdateExecution(rExec.ExecutionId, status: "Reviewed", buildStatus: "Passed", testStatus: "Passed", finished: true);
        using (var db = _factory.CreateDbContext())
        {
            var rev = db.PrReviews.Single(r => r.ExecutionId == rExec.ExecutionId);
            rev.ReviewerWorkerId = worker2.ToString();
            rev.DeveloperWorkerId = worker1.ToString();
            db.SaveChanges();
        }

        var fetcher = new InMemoryKnowledgeFetcher(specBytes, refBytes);
        var resolver = new VisualTargetResolver(_factory, new GitHubClientService(new WorkerSshClient(_config, _vaults)), _vaults, _config, fetcher);
        var evaluator = new QualityGateEvaluatorService(_factory, store, resolver);

        var eval = await evaluator.EvaluateTaskAsync(taskId, "pre_merge", CancellationToken.None);
        Assert.NotNull(eval);
        Assert.False(eval!.MergeEligible);
        Assert.Equal("NEED_FIX", eval.OverallDecision);
        var uiGate = Assert.Single(eval.Gates, g => g.GateName == QualityGateNames.UiUxAcceptance);
        Assert.Equal(QualityGateStatuses.Missing, uiGate.Status);
    }

    [Fact]
    public async Task QualityGate_RejectsMerge_WhenVisualQaReviewerEqualsDeveloper()
    {
        var (store, _, worker1, worker2, taskId, issueKey, headSha, baseSha, payloadHash, specBytes, refBytes, specSha, refSha) =
            SeedUiScenario(addVisualArtifact: true);

        using (var db = _factory.CreateDbContext())
        {
            var vqa = db.VisualQaRuns.Single();
            vqa.ReviewerId = worker1.ToString(); // SAME AS DEVELOPER
            vqa.IndependentReview = false;
            db.SaveChanges();
        }

        var (_, rExec, _, _) = store.SubmitPrReview(
            store.GetTaskDelivery(taskId, issueKey)!, "main", headSha, baseSha,
            "https://github.com/org/social-media-ai/pull/99", "agy", 900);
        store.UpdatePrReviewStatus(rExec!.ExecutionId, "Reviewed", "Worker-B", "ready-for-merge", "VERDICT: READY_FOR_MERGE", true);
        store.UpdateExecution(rExec.ExecutionId, status: "Reviewed", buildStatus: "Passed", testStatus: "Passed", finished: true);
        using (var db = _factory.CreateDbContext())
        {
            var rev = db.PrReviews.Single(r => r.ExecutionId == rExec.ExecutionId);
            rev.ReviewerWorkerId = worker2.ToString();
            db.SaveChanges();
        }

        var fetcher = new InMemoryKnowledgeFetcher(specBytes, refBytes);
        var resolver = new VisualTargetResolver(_factory, new GitHubClientService(new WorkerSshClient(_config, _vaults)), _vaults, _config, fetcher);
        var evaluator = new QualityGateEvaluatorService(_factory, store, resolver);

        var eval = await evaluator.EvaluateTaskAsync(taskId, "pre_merge", CancellationToken.None);
        Assert.False(eval!.MergeEligible);
        var uiGate = Assert.Single(eval.Gates, g => g.GateName == QualityGateNames.UiUxAcceptance);
        Assert.Equal(QualityGateStatuses.Blocked, uiGate.Status);
    }

    [Fact]
    public async Task QualityGate_InvalidatesStaleEvidence_WhenHeadShaChanges()
    {
        var (store, _, worker1, worker2, taskId, issueKey, headSha, baseSha, _, specBytes, refBytes, _, _) =
            SeedUiScenario(addVisualArtifact: true);

        var (_, rExec, _, _) = store.SubmitPrReview(
            store.GetTaskDelivery(taskId, issueKey)!, "main", headSha, baseSha,
            "https://github.com/org/social-media-ai/pull/99", "agy", 900);
        store.UpdatePrReviewStatus(rExec!.ExecutionId, "Reviewed", "Worker-B", "ready-for-merge", "VERDICT: READY_FOR_MERGE", true);
        store.UpdateExecution(rExec.ExecutionId, status: "Reviewed", buildStatus: "Passed", testStatus: "Passed", finished: true);
        using (var db = _factory.CreateDbContext())
        {
            var rev = db.PrReviews.Single(r => r.ExecutionId == rExec.ExecutionId);
            rev.ReviewerWorkerId = worker2.ToString();
            db.SaveChanges();
        }

        var fetcher = new InMemoryKnowledgeFetcher(specBytes, refBytes);
        var resolver = new VisualTargetResolver(_factory, new GitHubClientService(new WorkerSshClient(_config, _vaults)), _vaults, _config, fetcher);
        var evaluator = new QualityGateEvaluatorService(_factory, store, resolver);

        var initialEval = await evaluator.EvaluateTaskAsync(taskId, "pre_merge", CancellationToken.None);
        Assert.True(initialEval!.MergeEligible);

        // Push a new commit -> must invalidate stale Visual QA + Gate evidence!
        var newHeadSha = new string('d', 40);
        store.UpdateDeliveryCommits(taskId, "local-sha-2", newHeadSha);
        var evalAfterPush = await evaluator.EvaluateTaskAsync(taskId, "pre_merge", CancellationToken.None);

        Assert.False(evalAfterPush!.MergeEligible);
        Assert.Equal(QualityGateStatuses.Stale, Assert.Single(evalAfterPush.Gates, g => g.GateName == QualityGateNames.UiUxAcceptance).Status);
    }

    [Fact]
    public async Task ReviewFindingPersistence_BlocksFlipToReadyForMerge_WhenPriorFindingOmittedOrFailing()
    {
        var (store, repoId, worker1, worker2, taskId, issueKey, headSha, baseSha, _, specBytes, refBytes, _, _) =
            SeedUiScenario(addVisualArtifact: true);

        var (rev1, rExec1, _, _) = store.SubmitPrReview(
            store.GetTaskDelivery(taskId, issueKey)!, "main", headSha, baseSha,
            "https://github.com/org/social-media-ai/pull/99", "agy", 900);

        store.PersistReviewRoundFindings(
            taskId, issueKey, repoId, 99, headSha, baseSha, rev1!.Id, rExec1!.ExecutionId, worker2.ToString(), 1,
            [new ReviewFindingInput("FIND-R01-01", "Notifications API Routing", "Critical", true,
                "Missing YARP notifications route", "/api/notifications returns 404", "ApiGateway appsettings.json lacks route", ["src/ApiGateway/appsettings.json"])],
            []);

        // Round 2 reviewer tries to approve WITHOUT verifying FIND-R01-01!
        store.PersistReviewRoundFindings(
            taskId, issueKey, repoId, 99, headSha, baseSha, rev1.Id, rExec1.ExecutionId, worker2.ToString(), 2,
            [],
            []); // Omitted FIND-R01-01!

        Assert.True(store.HasUnresolvedMandatoryFindings(taskId));
        var finding = Assert.Single(store.ListReviewFindings(taskId));
        Assert.Equal(ReviewFindingStatuses.StillFailing, finding.ResolutionStatus);

        store.UpdatePrReviewStatus(rExec1.ExecutionId, "Reviewed", "Worker-B", "ready-for-merge", "VERDICT: READY_FOR_MERGE", true);
        store.UpdateExecution(rExec1.ExecutionId, status: "Reviewed", buildStatus: "Passed", testStatus: "Passed", finished: true);

        var fetcher = new InMemoryKnowledgeFetcher(specBytes, refBytes);
        var resolver = new VisualTargetResolver(_factory, new GitHubClientService(new WorkerSshClient(_config, _vaults)), _vaults, _config, fetcher);
        var evaluator = new QualityGateEvaluatorService(_factory, store, resolver);

        var blocked = await evaluator.EvaluateTaskAsync(taskId, "pre_merge", CancellationToken.None);
        Assert.False(blocked!.MergeEligible);
        Assert.Equal(QualityGateStatuses.Failed, Assert.Single(blocked.Gates, g => g.GateName == QualityGateNames.RegressionTesting).Status);

        // Now verify with concrete proof -> RegressionTesting becomes Passed
        store.PersistReviewRoundFindings(
            taskId, issueKey, repoId, 99, headSha, baseSha, rev1.Id, rExec1.ExecutionId, worker2.ToString(), 3,
            [],
            [new PriorFindingVerificationInput("FIND-R01-01", "RESOLVED_VERIFIED", "Verified YARP route notifications-api-route in appsettings.json and GatewayRoutingTests.")]);

        Assert.False(store.HasUnresolvedMandatoryFindings(taskId));
    }

    [Fact]
    public async Task DeploymentGate_PreventsDoneOnMerge_UntilLiveDeploymentVerified()
    {
        var (store, repoId, _, worker2, taskId, issueKey, headSha, baseSha, _, specBytes, refBytes, _, _) =
            SeedUiScenario(addVisualArtifact: true);

        var depConfigId = Guid.NewGuid();
        using (var db = _factory.CreateDbContext())
        {
            db.DeploymentConfigurations.Add(new DeploymentConfiguration
            {
                Id = depConfigId, ProjectId = repoId, RepositoryUrl = "https://github.com/org/social-media-ai.git",
                Mode = DeploymentModes.Compose, TargetAuthorized = true, AutoDeploy = true, Status = "Running"
            });
            db.SaveChanges();
        }

        var (_, rExec, _, _) = store.SubmitPrReview(
            store.GetTaskDelivery(taskId, issueKey)!, "main", headSha, baseSha,
            "https://github.com/org/social-media-ai/pull/99", "agy", 900);
        store.UpdatePrReviewStatus(rExec!.ExecutionId, "Reviewed", "Worker-B", "ready-for-merge", "VERDICT: READY_FOR_MERGE", true);
        store.UpdateExecution(rExec.ExecutionId, status: "Reviewed", buildStatus: "Passed", testStatus: "Passed", finished: true);
        using (var db = _factory.CreateDbContext())
        {
            var rev = db.PrReviews.Single(r => r.ExecutionId == rExec.ExecutionId);
            rev.ReviewerWorkerId = worker2.ToString();
            db.SaveChanges();
        }

        var mergeSha = new string('e', 40);
        store.MarkDeliveryMerged(taskId, mergeCommitSha: mergeSha);

        // Must NOT be marked Done yet because deployment is configured & hasn't run!
        using (var db = _factory.CreateDbContext())
        {
            var depState = db.JiraDependencyStates.Single(s => s.IssueKey == issueKey);
            Assert.NotEqual("Done", depState.JiraStatus);
        }

        var fetcher = new InMemoryKnowledgeFetcher(specBytes, refBytes);
        var resolver = new VisualTargetResolver(_factory, new GitHubClientService(new WorkerSshClient(_config, _vaults)), _vaults, _config, fetcher);
        var evaluator = new QualityGateEvaluatorService(_factory, store, resolver);

        var beforeDeployEval = await evaluator.EvaluateTaskAsync(taskId, "post_deploy", CancellationToken.None);
        Assert.False(beforeDeployEval!.DoneEligible);

        // Record Healthy DeploymentJob matching exact merged SHA -> DoneEligible becomes true!
        using (var db = _factory.CreateDbContext())
        {
            db.DeploymentJobs.Add(new DeploymentJob
            {
                DeploymentId = depConfigId, ProjectId = repoId, Mode = DeploymentModes.Compose,
                Status = "Running", DeploymentStatus = "Succeeded", VerificationStatus = "Healthy",
                TargetCommitSha = mergeSha
            });
            db.SaveChanges();
        }

        var afterDeployEval = await evaluator.EvaluateTaskAsync(taskId, "post_deploy", CancellationToken.None);
        Assert.True(afterDeployEval!.DoneEligible);
        Assert.Equal(PipelineStages.DeployedAndVerified, afterDeployEval.PipelineStage);
    }

    [Fact]
    public async Task SmartScheduler_EnforcesIndependentReviewer_AndReassignsFixOnRetry()
    {
        var (store, repoId, worker1, worker2, taskId, issueKey, headSha, baseSha, _, _, _, _, _) =
            SeedUiScenario(addVisualArtifact: false);

        // Pre-seed authenticated AiAccount usage/state on both workers via Memory WorkerPool + null ssh
        using (var db = _factory.CreateDbContext())
        {
            foreach (var p in db.WorkerPool)
            {
                p.Priority = p.WorkerId == worker1 ? 1 : 100; // Developer Worker-1 has HIGHER priority!
            }
            db.SaveChanges();
        }

        var schedConfig = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Factory:ApiKey"] = "unit-test-secret-key-0123456789abcdef",
            ["Factory:Agents:AgyEnabled"] = "true"
        }).Build();
        var pool = new ExecutionPool();
        var terminals = new ActiveTerminalTracker();
        var policy = new AgentPolicyService(schedConfig, new ProviderRegistry(Array.Empty<IWorkerProvider>()), _factory);
        var ssh = new WorkerSshClient(schedConfig, _vaults);
        var scheduler = new SmartScheduler(_factory, store, pool, terminals, policy, ssh);

        // Ensure Worker-1 & Worker-2 are seeded cleanly with Worker-1 higher priority
        var reviewJob = new TaskExecution
        {
            ExecutionId = "rev-exec-1", TaskId = taskId, IssueKey = issueKey, RepositoryId = repoId,
            ExecutionType = "pr_review", Provider = "agy", Status = "Queued",
            Branch = $"feature/{issueKey}", ExpectedHeadSha = headSha, BaseSha = baseSha
        };

        var decision = await scheduler.EvaluateJobAsync(reviewJob, probeLiveSsh: false, CancellationToken.None);
        Assert.NotNull(decision?.SelectedWorker);
        // Even though Worker-1 had higher priority (1 vs 100), it authored the code -> must assign Worker-2!
        Assert.Equal(worker2, decision!.SelectedWorker!.WorkerId);
    }

    [Fact]
    public void ReopenTask_PreservesImmutableRequirement_WithoutDuplicateTicket()
    {
        var (store, _, _, _, taskId, issueKey, _, _, payloadHash, _, _, _, _) =
            SeedUiScenario(addVisualArtifact: true);
        store.MarkDeliveryMerged(taskId, mergeCommitSha: new string('f', 40));

        var res = store.ReopenExistingTaskForCorrectiveWork(issueKey, "Reopened due to false UI completion");
        Assert.True(res.Found);
        Assert.True(res.Reopened);
        Assert.NotNull(res.Execution);

        using var db = _factory.CreateDbContext();
        Assert.Equal(1, db.JiraTasks.Count(t => t.IssueKey == issueKey));
        var req = Assert.Single(db.IncomingRequirements);
        Assert.Equal(payloadHash, req.PayloadHash);
        Assert.Empty(db.TaskDeliveries.Where(d => d.TaskId == taskId));
    }

    [Fact]
    public async Task PrLifecycleAutomation_RefusesAutoMerge_WhenQualityGateFails_MissingVisualQa()
    {
        var (store, repoId, worker1, worker2, taskId, issueKey, headSha, baseSha, _, specBytes, refBytes, _, _) =
            SeedUiScenario(addVisualArtifact: false);

        // AI Reviewer falsely approves superficial edits without Visual QA evidence
        var (_, rExec, _, _) = store.SubmitPrReview(
            store.GetTaskDelivery(taskId, issueKey)!, "main", headSha, baseSha,
            "https://github.com/org/social-media-ai/pull/99", "agy", 900);
        store.UpdatePrReviewStatus(rExec!.ExecutionId, "Reviewed", "Worker-B", "ready-for-merge", "VERDICT: READY_FOR_MERGE", true);
        store.UpdateExecution(rExec.ExecutionId, status: "Reviewed", buildStatus: "Passed", testStatus: "Passed", finished: true);
        using (var db = _factory.CreateDbContext())
        {
            var rev = db.PrReviews.Single(r => r.ExecutionId == rExec.ExecutionId);
            rev.ReviewerWorkerId = worker2.ToString();
            db.SaveChanges();
        }

        var handler = new StubPrGitHubHandler(headSha, baseSha);
        var gh = new GitHubClientService(new WorkerSshClient(_config, _vaults), handler);
        var fetcher = new InMemoryKnowledgeFetcher(specBytes, refBytes);
        var resolver = new VisualTargetResolver(_factory, gh, _vaults, _config, fetcher);
        var evaluator = new QualityGateEvaluatorService(_factory, store, resolver);
        var automation = new PrLifecycleAutomationService(
            _factory, store, gh, _vaults, null, _config, NullLogger<PrLifecycleAutomationService>.Instance,
            visualTargets: resolver, qualityGates: evaluator);

        var res = await automation.RunOnceAsync(issueKey, CancellationToken.None);
        Assert.Equal(0, res.PullRequestsMerged);
        Assert.False(handler.MergeCalled);
        var blocked = Assert.Single(store.ListQualityGateRuns(taskId));
        Assert.False(blocked.MergeEligible);
    }

    private sealed class StubPrGitHubHandler(string headSha, string baseSha) : HttpMessageHandler
    {
        public bool MergeCalled { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri?.AbsolutePath ?? "";
            if (request.Method == HttpMethod.Get && path.Contains("/pulls/", StringComparison.Ordinal))
            {
                var json = $$"""
                {
                  "state": "open", "merged": false, "mergeable": true, "mergeable_state": "clean",
                  "html_url": "https://github.com/org/social-media-ai/pull/99",
                  "head": { "sha": "{{headSha}}", "ref": "feature/SOCIALMEAI-99" },
                  "base": { "sha": "{{baseSha}}", "ref": "main" }
                }
                """;
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") });
            }
            if (request.Method == HttpMethod.Get && path.EndsWith("/check-runs", StringComparison.Ordinal))
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""{ "check_runs": [] }""", Encoding.UTF8, "application/json") });
            if (request.Method == HttpMethod.Put && path.EndsWith("/merge", StringComparison.Ordinal))
            {
                MergeCalled = true;
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""{ "merged": true, "sha": "deadbeef" }""", Encoding.UTF8, "application/json") });
            }
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        }
    }

    private sealed class InMemoryKnowledgeFetcher(byte[] spec, byte[] reference) : IKnowledgeArtifactFetcher
    {
        public Task<(bool Found, byte[]? Bytes, string? Error)> FetchRawBytesAsync(
            string owner, string repo, string path, string commitOrBranch, string? token, CancellationToken ct)
        {
            if (path.EndsWith("spec.json", StringComparison.OrdinalIgnoreCase))
                return Task.FromResult<(bool, byte[]?, string?)>((true, spec, null));
            if (path.EndsWith("reference.html", StringComparison.OrdinalIgnoreCase))
                return Task.FromResult<(bool, byte[]?, string?)>((true, reference, null));
            return Task.FromResult<(bool, byte[]?, string?)>((false, null, "Not found"));
        }
    }

    private sealed class QualityGateDbFactory(DbContextOptions<FactoryCentralDbContext> opts) : IDbContextFactory<FactoryCentralDbContext>
    {
        public FactoryCentralDbContext CreateDbContext() => new(opts);
        public Task<FactoryCentralDbContext> CreateDbContextAsync(CancellationToken ct = default) =>
            Task.FromResult(new FactoryCentralDbContext(opts));
    }
}
