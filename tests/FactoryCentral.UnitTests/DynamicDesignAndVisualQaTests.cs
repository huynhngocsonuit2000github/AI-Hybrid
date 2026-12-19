using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using FactoryCentral.Application.Contracts;
using FactoryCentral.Domain.ControlCenter;
using FactoryCentral.Domain.Execution;
using FactoryCentral.Domain.Requirements;
using FactoryCentral.Domain.Workers;
using FactoryCentral.Infrastructure.Connectivity;
using FactoryCentral.Infrastructure.ControlCenter;
using FactoryCentral.Infrastructure.Execution;
using FactoryCentral.Infrastructure.GitHub;
using FactoryCentral.Infrastructure.Persistence;
using FactoryCentral.Infrastructure.Requirements;
using FactoryCentral.Infrastructure.Security;
using FactoryCentral.Infrastructure.Workers;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;

namespace FactoryCentral.UnitTests;

public sealed class DynamicDesignAndVisualQaTests : IDisposable
{
    private readonly SqliteConnection _conn;
    private readonly DbContextOptions<FactoryCentralDbContext> _dbOpts;
    private readonly TestDbFactory _factory;
    private readonly IConfiguration _config;
    private readonly FactoryVaultRegistry _vaults;
    private readonly string _tempRoot;

    public DynamicDesignAndVisualQaTests()
    {
        _conn = new SqliteConnection("DataSource=:memory:");
        _conn.Open();
        _dbOpts = new DbContextOptionsBuilder<FactoryCentralDbContext>().UseSqlite(_conn).Options;
        using (var db = new FactoryCentralDbContext(_dbOpts))
            db.Database.EnsureCreated();
        _factory = new TestDbFactory(_dbOpts);

        _tempRoot = Path.Combine(Path.GetTempPath(), $"fc-dyn-des-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempRoot);

        _config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Factory:DataDir"] = _tempRoot,
                ["Factory:VaultDir"] = Path.Combine(_tempRoot, "vaults")
            })
            .Build();
        _vaults = new FactoryVaultRegistry(_config);
    }

    public void Dispose()
    {
        _conn.Dispose();
        try { if (Directory.Exists(_tempRoot)) Directory.Delete(_tempRoot, recursive: true); } catch { }
    }

    [Fact]
    public void ExtractorAndGenerator_ProduceOriginalProjectSpecificDesigns_AcrossDiverseArchetypes()
    {
        var financeReq = """
        {
          "title": "Personal Expense Tracker",
          "objective": "Track personal spending, monthly category budgets, and transaction history cleanly like a modern emerald fintech wallet.",
          "scope": ["Overview KPIs at /overview", "Transactions ledger at /transactions", "Category budgets at /budgets"],
          "functionalRequirements": ["Add and categorize expense transactions", "Filter transactions by month and category", "Dark and light theme switch"],
          "technicalRequirements": ["Angular SPA", "Responsive desktop and mobile layout"],
          "impactedModules": ["expense-web-ui"],
          "outOfScope": ["No mandatory login wall for local ledger"]
        }
        """;

        var commerceReq = """
        {
          "title": "Artisan Home Goods Storefront",
          "objective": "E-commerce marketplace inspired by boutique storefronts featuring product catalog browsing, category filters, wishlist, and cart checkout drawer.",
          "scope": ["Catalog grid on /catalog", "Shopping cart checkout at /cart", "Saved favorites at /saved"],
          "functionalRequirements": ["Browse and search catalog products", "Add items to cart and adjust quantities", "Filter products by category and price"],
          "technicalRequirements": ["React storefront with Tailwind CSS", "Amber accent palette"],
          "impactedModules": ["storefront-frontend"],
          "outOfScope": ["Third-party warehouse ERP"]
        }
        """;

        var mediaReq = """
        {
          "title": "IndieFilm Studio Streamer",
          "objective": "Video streaming platform inspired by curated cinema portals with watch view, playlists, channel subscriptions, and responsive comments.",
          "scope": ["Browse showcase", "Watch player and playlist rail", "Search films"],
          "functionalRequirements": ["Play trailers with playlist queue sidebar", "Search films and save to playlist", "Light and dark mode support"],
          "technicalRequirements": ["Vue 3 web client", "Violet editorial typography"],
          "impactedModules": ["media-web-client"],
          "outOfScope": ["Live DRM transcoding"]
        }
        """;

        var financeIntent = DesignIntentExtractor.Extract("personal-expense-tracker", "REQ-1", 1, new string('a', 64), financeReq);
        var commerceIntent = DesignIntentExtractor.Extract("artisan-goods", "REQ-2", 1, new string('b', 64), commerceReq);
        var mediaIntent = DesignIntentExtractor.Extract("indiefilm-studio", "REQ-3", 1, new string('c', 64), mediaReq);

        Assert.True(financeIntent.IsUiProject);
        Assert.Equal("finance_ledger", financeIntent.AppArchetype);
        Assert.Equal("angular", financeIntent.UiFrameworkHint);
        Assert.Contains(financeIntent.Screens, s => s.Path == "/transactions");
        Assert.Contains(financeIntent.Screens, s => s.Path == "/budgets");

        Assert.True(commerceIntent.IsUiProject);
        Assert.Equal("marketplace_commerce", commerceIntent.AppArchetype);
        Assert.Equal("react", commerceIntent.UiFrameworkHint);
        Assert.Contains(commerceIntent.Screens, s => s.Path == "/catalog");
        Assert.Contains(commerceIntent.Screens, s => s.Path == "/cart");

        Assert.True(mediaIntent.IsUiProject);
        Assert.Equal("media_streaming", mediaIntent.AppArchetype);
        Assert.Equal("vue", mediaIntent.UiFrameworkHint);

        // Distinct original identities and palettes per project (zero hard-coded cloning)
        Assert.NotEqual(financeIntent.LightTokens.AccentPrimary, commerceIntent.LightTokens.AccentPrimary);
        Assert.NotEqual(commerceIntent.LightTokens.AccentPrimary, mediaIntent.LightTokens.AccentPrimary);

        var financeBundle = DesignReferenceGenerator.Generate(financeIntent);
        var commerceBundle = DesignReferenceGenerator.Generate(commerceIntent);

        Assert.Contains("Personal Expense Tracker", financeBundle.ReferenceHtml);
        Assert.DoesNotContain("Social Media", financeBundle.ReferenceHtml, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Facebook", financeBundle.ReferenceHtml, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Lazada", commerceBundle.ReferenceHtml, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Artisan Home Goods Storefront", commerceBundle.ReferenceHtml);
        Assert.NotEmpty(financeBundle.Entity.DesignSpecSha256);
        Assert.NotEmpty(financeBundle.Entity.ReferenceHtmlSha256);
    }

    [Fact]
    public async Task ImmutableDesignArtifacts_VersionedByRequirementAndHash_NeverMutatePriorVersions()
    {
        var store = new ControlCenterStore(_factory);
        var gh = new GitHubClientService(new WorkerSshClient(_config, _vaults));
        var resolver = new VisualTargetResolver(_factory, gh, _vaults, _config, store: store);

        var v1Hash = new string('1', 64);
        var v2Hash = new string('2', 64);
        var reqId = "REQ-11111111-1111-4111-8111-111111111111";

        var reqV1 = new IncomingRequirement
        {
            Id = Guid.NewGuid(),
            RequirementId = reqId,
            Version = 1,
            PayloadHash = v1Hash,
            ProjectId = "todo-app",
            PayloadJson = """{"title":"Todo Flow","objective":"Manage daily tasks and checklists in /workspace","scope":["Task board"],"functionalRequirements":["Create and filter tasks"],"technicalRequirements":["Angular SPA"],"impactedModules":["todo-web"]}"""
        };

        var artV1First = await resolver.EnsureDesignArtifactForRequirementAsync(reqV1);
        var artV1Second = await resolver.EnsureDesignArtifactForRequirementAsync(reqV1);

        Assert.Equal(artV1First.Id, artV1Second.Id);
        Assert.Equal(artV1First.DesignSpecSha256, artV1Second.DesignSpecSha256);
        Assert.Equal(artV1First.ReferenceHtmlSha256, artV1Second.ReferenceHtmlSha256);
        Assert.Equal(DesignArtifactSources.GeneratedFromIntent, artV1First.ArtifactSource);

        var reqV2 = new IncomingRequirement
        {
            Id = Guid.NewGuid(),
            RequirementId = reqId,
            Version = 2,
            PayloadHash = v2Hash,
            ProjectId = "todo-app",
            PayloadJson = """{"title":"Todo Flow Pro","objective":"Manage tasks with calendar timeline at /calendar and analytics","scope":["Task board","Calendar timeline at /calendar"],"functionalRequirements":["Create tasks","View calendar timeline"],"technicalRequirements":["Angular SPA"],"impactedModules":["todo-web"]}"""
        };

        var artV2 = await resolver.EnsureDesignArtifactForRequirementAsync(reqV2);
        Assert.NotEqual(artV1First.Id, artV2.Id);
        Assert.NotEqual(artV1First.DesignSpecSha256, artV2.DesignSpecSha256);

        var persistedV1 = store.GetApprovedDesignArtifact(reqId, 1, v1Hash);
        var persistedV2 = store.GetApprovedDesignArtifact(reqId, 2, v2Hash);
        Assert.NotNull(persistedV1);
        Assert.NotNull(persistedV2);
        Assert.Equal(artV1First.ReferenceHtmlSha256, persistedV1!.ReferenceHtmlSha256);
        Assert.Contains("/calendar", persistedV2!.RoutesJson);
        Assert.DoesNotContain("/calendar", persistedV1.RoutesJson);
    }

    [Fact]
    public async Task QualityGate_BlocksMergeForNonPinnedUiProject_WhenVisualQaMissingOrDeviating()
    {
        var store = new ControlCenterStore(_factory);
        var repoId = Guid.NewGuid();
        var worker1 = Guid.NewGuid();
        var worker2 = Guid.NewGuid();
        var issueKey = "SHOP-10";
        var taskId = "task-shop-10";
        var reqId = "REQ-22222222-2222-4222-8222-222222222222";
        var headSha = new string('e', 40);
        var baseSha = new string('f', 40);
        var payloadJson = """{"title":"Curated Market","objective":"Online storefront with /catalog, /cart, filter drawer and dark mode","scope":["Catalog page","Cart drawer"],"functionalRequirements":["Browse products and add to cart"],"technicalRequirements":["React + Vite SPA"],"impactedModules":["market-web"]}""";
        var payloadHash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(payloadJson)));

        using (var db = _factory.CreateDbContext())
        {
            db.Projects.Add(new ProjectConfig
            {
                Id = repoId,
                Name = "market",
                GitHubUrl = "https://github.com/org/market",
                DefaultBranch = "main",
                BuildCommand = "npm run build",
                TestCommand = "npm test"
            });
            db.Workers.AddRange(
                new Worker
                {
                    Id = worker1, DisplayName = "Worker-A", Provider = "agy", RuntimeState = RuntimeState.Running,
                    AuthState = AuthState.Authenticated, DesiredRuntime = DesiredRuntime.Running
                },
                new Worker
                {
                    Id = worker2, DisplayName = "Worker-B", Provider = "agy", RuntimeState = RuntimeState.Running,
                    AuthState = AuthState.Authenticated, DesiredRuntime = DesiredRuntime.Running
                });
            db.WorkerPool.AddRange(
                new WorkerPoolEntry
                {
                    WorkerId = worker1, DisplayName = "Worker-A", Host = "127.0.0.1", Port = 2222,
                    Username = "worker", WorkspaceRoot = "/workspace", HostFingerprint = "SHA256:test",
                    ProtectedPrivateKey = "dummy", SshStatus = "connected",
                    SchedulingEnabled = true, Priority = 100
                },
                new WorkerPoolEntry
                {
                    WorkerId = worker2, DisplayName = "Worker-B", Host = "127.0.0.1", Port = 2223,
                    Username = "worker", WorkspaceRoot = "/workspace", HostFingerprint = "SHA256:test",
                    ProtectedPrivateKey = "dummy", SshStatus = "connected",
                    SchedulingEnabled = true, Priority = 100
                });
            db.IncomingRequirements.Add(new IncomingRequirement
            {
                Id = Guid.NewGuid(),
                RequirementId = reqId,
                Version = 1,
                ProjectId = "curated-market",
                PayloadHash = payloadHash,
                PayloadJson = payloadJson,
                KnowledgeCommit = new string('9', 40),
                ProvenanceVerified = true
            });
            db.RequirementJiraTickets.Add(new RequirementJiraTicket
            {
                Id = Guid.NewGuid(),
                RequirementId = reqId,
                RequirementVersion = 1,
                ProjectId = "curated-market",
                TaskId = "TASK-1",
                CorrelationKey = "curated-market:REQ:v1:TASK-1",
                JiraIssueKey = issueKey,
                JiraIssueId = "10010"
            });
            db.SaveChanges();
        }

        var intake = store.ReceiveJiraTask(new JiraIssueDto(
            "10010", issueKey, "[TASK-1] Build curated marketplace UI", null, null, "Task", "AI Pull Request", "High",
            null, ["ai-pr-created"], "https://example.atlassian.net/browse/" + issueKey, DateTimeOffset.UtcNow),
            "https://example.atlassian.net", "corr-shop-10");
        taskId = intake.TaskId!;

        store.SaveTaskDelivery(new TaskDelivery
        {
            TaskId = taskId,
            IssueKey = issueKey,
            RepositoryId = repoId,
            WorkerId = worker1,
            PreparationCorrelationId = "prep-shop-10",
            AgentRunId = Guid.NewGuid(),
            Branch = "feature/SHOP-10",
            CommitSha = headSha,
            RemoteCommitSha = headSha,
            PrNumber = 10,
            PrUrl = "https://github.com/org/market/pull/10",
            CreatedAt = DateTimeOffset.UtcNow.ToString("O")
        });

        store.SaveChangeSummary("exec-dev-10", taskId, issueKey, repoId, "feature", 10,
            "https://github.com/org/market/pull/10", headSha, headSha,
            JsonSerializer.Serialize(new
            {
                jiraIssueKey = issueKey,
                changedFiles = new[] { "src/App.tsx", "src/pages/Catalog.tsx" },
                acceptanceMatrix = new[]
                {
                    new { criterion = "Render /catalog and /cart with light/dark theme", implementedIn = new[] { "src/App.tsx", "src/pages/Catalog.tsx" }, verifiedBy = "Playwright + Unit", status = "verified" }
                }
            }), "ai_parsed");

        using (var db = _factory.CreateDbContext())
        {
            db.TaskExecutions.Add(new TaskExecution
            {
                ExecutionId = "exec-dev-10",
                TaskId = taskId,
                IssueKey = issueKey,
                RepositoryId = repoId,
                WorkerId = worker1,
                WorkerName = "Worker-A",
                Provider = "agy",
                ExecutionType = "feature",
                Status = "Delivered",
                BuildStatus = "Passed",
                TestStatus = "Passed",
                CreatedAt = DateTimeOffset.UtcNow.AddMinutes(-5).ToString("O"),
                UpdatedAt = DateTimeOffset.UtcNow.ToString("O")
            });
            db.SaveChanges();
        }

        var (_, rExec, _, _) = store.SubmitPrReview(
            store.GetTaskDelivery(taskId, issueKey)!, "main", headSha, baseSha,
            "https://github.com/org/market/pull/10", "agy", 900);
        store.UpdatePrReviewStatus(rExec!.ExecutionId, "Reviewed", "Worker-B", "ready-for-merge", "VERDICT: READY_FOR_MERGE", true);
        store.UpdateExecution(rExec.ExecutionId, status: "Reviewed", buildStatus: "Passed", testStatus: "Passed", finished: true);
        using (var db = _factory.CreateDbContext())
        {
            var rev = db.PrReviews.Single(r => r.ExecutionId == rExec.ExecutionId);
            rev.ReviewerWorkerId = worker2.ToString();
            rev.DeveloperWorkerId = worker1.ToString();
            db.SaveChanges();
        }

        var gh = new GitHubClientService(new WorkerSshClient(_config, _vaults));
        var resolver = new VisualTargetResolver(_factory, gh, _vaults, _config, store: store);
        var evaluator = new QualityGateEvaluatorService(_factory, store, resolver);

        // 1. Even with NO VISUAL_QA_REQUIRED marker, non-pinned storefront project resolves a dynamic immutable design artifact and blocks Missing Visual QA
        var evalMissing = await evaluator.EvaluateTaskAsync(taskId, "pre_merge");
        Assert.NotNull(evalMissing);
        Assert.False(evalMissing!.MergeEligible);
        var uiMissing = Assert.Single(evalMissing.Gates, g => g.GateName == QualityGateNames.UiUxAcceptance);
        Assert.Equal(QualityGateStatuses.Missing, uiMissing.Status);

        var resolved = await resolver.ResolveForTaskAsync(taskId, issueKey, ["src/App.tsx"], CancellationToken.None);
        Assert.NotNull(resolved);
        Assert.Equal(DesignArtifactSources.GeneratedFromIntent, resolved!.ArtifactSource);
        Assert.NotEmpty(resolved.SpecSha256);
        Assert.NotEmpty(resolved.ReferenceSha256);

        // 2. Material design deviation reported in Visual QA -> UiUxAcceptance = Failed, MergeEligible = false
        var shotDir = Path.Combine(_tempRoot, "shots");
        Directory.CreateDirectory(shotDir);
        File.WriteAllBytes(Path.Combine(shotDir, "actual_catalog_1440x900_light.png"), new byte[400]);

        store.SaveVisualQaRun(new VisualQaRun
        {
            Id = "vqa-dev-fail",
            TaskId = taskId,
            IssueKey = issueKey,
            RepositoryId = repoId,
            PrNumber = 10,
            HeadSha = headSha,
            BaseSha = baseSha,
            RequirementId = reqId,
            RequirementVersion = 1,
            PayloadHash = payloadHash,
            TargetName = resolved.TargetId,
            SpecSha256 = resolved.SpecSha256,
            ReferenceSha256 = resolved.ReferenceSha256,
            DeveloperWorkerId = worker1.ToString(),
            ReviewerId = worker2.ToString(),
            IndependentReview = true,
            Status = "Passed",
            TotalCases = resolved.ExpectedCaseCount,
            PassedCases = resolved.ExpectedCaseCount,
            FailedCases = 0,
            ArtifactDir = shotDir,
            DesignArtifactId = resolved.DesignArtifactId,
            DesignArtifactSource = DesignArtifactSources.GeneratedFromIntent,
            DeviationsJson = JsonSerializer.Serialize(new[]
            {
                new { code = "DEV-THEME-IGNORED", severity = "High", criterion = "Dark Theme", detail = "Dark mode rendered light surface." }
            }),
            ScreenshotManifestJson = JsonSerializer.Serialize(Enumerable.Range(0, resolved.ExpectedCaseCount).Select(i => new
            {
                caseId = $"case-{i}",
                fileName = "actual_catalog_1440x900_light.png",
                passed = true
            })),
            CreatedAtUtc = DateTimeOffset.UtcNow.AddSeconds(1).ToString("O"),
            UpdatedAtUtc = DateTimeOffset.UtcNow.AddSeconds(1).ToString("O")
        });

        var evalDeviation = await evaluator.EvaluateTaskAsync(taskId, "pre_merge");
        Assert.False(evalDeviation!.MergeEligible);
        Assert.Equal(QualityGateStatuses.Failed, Assert.Single(evalDeviation.Gates, g => g.GateName == QualityGateNames.UiUxAcceptance).Status);

        // 3. Passing clean Visual QA matching immutable SpecSha256 + ReferenceSha256 -> UiUxAcceptance = Passed & MergeEligible = true
        store.SaveVisualQaRun(new VisualQaRun
        {
            Id = "vqa-clean-pass",
            TaskId = taskId,
            IssueKey = issueKey,
            RepositoryId = repoId,
            PrNumber = 10,
            HeadSha = headSha,
            BaseSha = baseSha,
            RequirementId = reqId,
            RequirementVersion = 1,
            PayloadHash = payloadHash,
            TargetName = resolved.TargetId,
            SpecSha256 = resolved.SpecSha256,
            ReferenceSha256 = resolved.ReferenceSha256,
            DeveloperWorkerId = worker1.ToString(),
            ReviewerId = worker2.ToString(),
            IndependentReview = true,
            Status = "Passed",
            TotalCases = resolved.ExpectedCaseCount,
            PassedCases = resolved.ExpectedCaseCount,
            FailedCases = 0,
            ArtifactDir = shotDir,
            DesignArtifactId = resolved.DesignArtifactId,
            DesignArtifactSource = DesignArtifactSources.GeneratedFromIntent,
            DeviationsJson = "[]",
            ScreenshotManifestJson = JsonSerializer.Serialize(Enumerable.Range(0, resolved.ExpectedCaseCount).Select(i => new
            {
                caseId = $"case-{i}",
                fileName = "actual_catalog_1440x900_light.png",
                passed = true
            })),
            CreatedAtUtc = DateTimeOffset.UtcNow.AddSeconds(2).ToString("O"),
            UpdatedAtUtc = DateTimeOffset.UtcNow.AddSeconds(2).ToString("O")
        });

        var evalPass = await evaluator.EvaluateTaskAsync(taskId, "pre_merge");
        Assert.True(evalPass!.MergeEligible);
        Assert.Equal(QualityGateStatuses.Passed, Assert.Single(evalPass.Gates, g => g.GateName == QualityGateNames.UiUxAcceptance).Status);
    }

    private sealed class TestDbFactory(DbContextOptions<FactoryCentralDbContext> opts) : IDbContextFactory<FactoryCentralDbContext>
    {
        public FactoryCentralDbContext CreateDbContext() => new(opts);
        public Task<FactoryCentralDbContext> CreateDbContextAsync(CancellationToken ct = default) =>
            Task.FromResult(new FactoryCentralDbContext(opts));
    }
}
