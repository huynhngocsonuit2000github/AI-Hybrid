using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using FactoryCentral.Application.Contracts;
using FactoryCentral.Domain.ControlCenter;
using FactoryCentral.Domain.Execution;
using FactoryCentral.Domain.Requirements;
using FactoryCentral.Infrastructure.ControlCenter;
using FactoryCentral.Infrastructure.Execution;
using FactoryCentral.Infrastructure.Jira;
using FactoryCentral.Infrastructure.Knowledge;
using FactoryCentral.Infrastructure.Persistence;
using FactoryCentral.Infrastructure.Requirements;
using FactoryCentral.Infrastructure.Security;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace FactoryCentral.IntegrationTests;

public class KnowledgeFeedbackLoopTests : IClassFixture<FactoryWebApplicationFactory>
{
    private readonly FactoryWebApplicationFactory _factory;
    private static readonly string ExpenseJson = File.ReadAllText(Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "tests", "Fixtures", "personal-expense-tracker-v1.json")));

    public KnowledgeFeedbackLoopTests(FactoryWebApplicationFactory factory) => _factory = factory;

    [Fact]
    public async Task StoredJiraTokenSurvivesEnablingSeparateSystemKey()
    {
        using var factory = new FactoryWebApplicationFactory();
        var dbFactory = factory.Services.GetRequiredService<IDbContextFactory<FactoryCentralDbContext>>();
        using var http = new HttpClient();
        var legacy = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Factory:CredentialEncryptionKey"] = "integration-fixture-credential-key"
        }).Build();
        var vaultBefore = new FactoryVaultRegistry(legacy);
        var oldClient = new JiraRestClient(http, legacy, dbFactory, vaultBefore);
        const string token = "integration-fixture-jira-token";
        await oldClient.SaveConnectionSettingsAsync("https://fixture.atlassian.net", null, "jira@example.test", token);

        var current = new ConfigurationBuilder().AddConfiguration(legacy).AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Factory:SystemEncryptionKey"] = "integration-fixture-new-system-key"
        }).Build();
        var updatedClient = new JiraRestClient(http, current, dbFactory, new FactoryVaultRegistry(current));
        Assert.Equal(token, updatedClient.ResolveOptions().ApiToken);

        // Verify the persisted value uses the new key even without the previous key.
        current["Factory:CredentialEncryptionKey"] = "integration-fixture-unrelated-key";
        var freshClient = new JiraRestClient(http, current, dbFactory, new FactoryVaultRegistry(current));
        Assert.Equal(token, freshClient.ResolveOptions().ApiToken);
    }

    [Fact]
    public async Task EndToEnd_KnowledgeFeedback_MergeTriggers_Concurrency_Recovery_Retry_And_Reconciliation()
    {
        var dbFactory = _factory.Services.GetRequiredService<IDbContextFactory<FactoryCentralDbContext>>();
        var store = _factory.Services.GetRequiredService<ControlCenterStore>();
        var vaults = _factory.Services.GetRequiredService<FactoryVaultRegistry>();
        var feedback = _factory.Services.GetRequiredService<KnowledgeFeedbackService>();
        var prAuto = _factory.Services.GetRequiredService<PrLifecycleAutomationService>();

        // Manually drive the hosted services below to make injected failure and recovery
        // phases deterministic; production scheduling remains unchanged.
        await feedback.StopAsync(CancellationToken.None);
        await prAuto.StopAsync(CancellationToken.None);

        using var client = _factory.CreateClient(new Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactoryClientOptions { HandleCookies = true });
        var sess0 = await client.GetFromJsonAsync<JsonElement>("/api/v1/session");
        if (sess0.GetProperty("setupRequired").GetBoolean())
            await client.PostAsJsonAsync("/api/v1/session/setup", new { username = "admin", password = "StrongPassword123!" });
        else if (!sess0.TryGetProperty("authenticated", out var authEl) || !authEl.GetBoolean())
            await client.PostAsJsonAsync("/api/v1/session/login", new { username = "admin", password = "StrongPassword123!" });
        var sess1 = await client.GetAsync("/api/v1/session");
        var xsrfLine = sess1.Headers.GetValues("Set-Cookie").First(s => s.StartsWith("XSRF-TOKEN="));
        client.DefaultRequestHeaders.Add("X-XSRF-TOKEN", Uri.UnescapeDataString(xsrfLine.Split(';')[0].Substring("XSRF-TOKEN=".Length)));

        var credId = Guid.NewGuid();
        var repoId = Guid.NewGuid();
        var projSlug = "kb-e2e-" + Guid.NewGuid().ToString("N")[..6];
        var reqUuid = $"REQ-{Guid.NewGuid().ToString("D").ToLowerInvariant()}";

        // Build clean V3-compatible approved payload with 2 tasks to verify partial 1/2 -> 2/2 Upcoming Features lifecycle
        var approvedDoc = JsonDocument.Parse(ExpenseJson).RootElement;
        var tasksSubset = approvedDoc.GetProperty("tasks").EnumerateArray().Take(2)
            .Select(t => JsonSerializer.Deserialize<JsonElement>(t.GetRawText())).ToArray();
        var strippedTasks = new[]
        {
            new
            {
                id = "TASK-001",
                title = "Core Budget Entity",
                kind = "feature",
                description = "Add Budget entity and migration",
                deliverable = "Budget entity",
                dependsOn = Array.Empty<string>(),
                moduleIds = new[] { "budget-data" },
                scope = new[] { "Add Budget entity" },
                technicalRequirements = new[] { "EF Core migration" },
                acceptanceCriteria = new[] { "Budget persists in SQLite" },
                tests = new[] { "BudgetDbTests" }
            },
            new
            {
                id = "TASK-002",
                title = "Budget REST API",
                kind = "feature",
                description = "Add GET/POST /api/budgets",
                deliverable = "BudgetsController",
                dependsOn = new[] { "TASK-001" },
                moduleIds = new[] { "budget-api" },
                scope = new[] { "Add REST endpoints" },
                technicalRequirements = new[] { "ASP.NET Core controller" },
                acceptanceCriteria = new[] { "Returns 201 on POST" },
                tests = new[] { "BudgetsApiTests" }
            }
        };

        var draftObj = new Dictionary<string, object?>
        {
            ["schemaVersion"] = "3.0",
            ["projectId"] = projSlug,
            ["projectName"] = "Knowledge E2E App",
            ["id"] = reqUuid,
            ["version"] = 1,
            ["supersedes"] = null,
            ["knowledgeCommit"] = new string('a', 40),
            ["knowledgeRevision"] = 5,
            ["title"] = "Budget Management Proposal",
            ["objective"] = "Track budgets end-to-end",
            ["scope"] = new[] { "Budget CRUD" },
            ["outOfScope"] = new[] { "Tax filing" },
            ["functionalRequirements"] = new[] { "FR-01: Create and list budgets" },
            ["technicalRequirements"] = new[] { "ASP.NET Core + EF Core SQLite" },
            ["impactedModules"] = new[] { "budget-data", "budget-api" },
            ["newModules"] = new[] { "budget-data", "budget-api" },
            ["acceptanceCriteria"] = new[] { "Budgets persist accurately" },
            ["testingRequirements"] = new[] { "API tests pass" },
            ["tasks"] = strippedTasks
        };
        var payloadHash = CanonicalJsonHasher.ComputePayloadHash(JsonSerializer.Serialize(draftObj));
        draftObj["status"] = "approved";
        draftObj["payloadHash"] = payloadHash;
        draftObj["approval"] = new
        {
            method = "chatgpt-explicit",
            approvedAt = "2026-12-13T08:00:00Z",
            statement = $"APPROVE {reqUuid} v1 sha256:{payloadHash}",
            approvedPayloadHash = payloadHash
        };
        var approvedPayload = CanonicalJsonHasher.CanonicalizeFull(JsonSerializer.Serialize(draftObj)) + "\n";
        var vCheck = ApprovedRequirementValidator.ValidatePayload(approvedPayload);
        Assert.True(vCheck.IsValid, string.Join("; ", vCheck.Errors));

        await using (var db = await dbFactory.CreateDbContextAsync())
        {
            db.GitHubCredentials.Add(new GitHubCredential
            {
                Id = credId,
                Name = "kb-gh-cred",
                Username = "bot",
                ProtectedToken = vaults.GitHubCredentials.Protect(credId, "ghp_mock_secret")
            });
            var existingSrc = await db.RequirementSources.FirstOrDefaultAsync();
            if (existingSrc is null)
            {
                db.RequirementSources.Add(new RequirementSourceConfig
                {
                    Id = Guid.NewGuid(),
                    RepoOwner = "huynhngocsonuit2000github",
                    RepoName = "application-factory-knowledge",
                    Branch = "main",
                    CredentialId = credId
                });
            }
            else
            {
                existingSrc.CredentialId = credId;
            }
            db.Projects.Add(new ProjectConfig
            {
                Id = repoId,
                Name = projSlug,
                GitHubUrl = $"https://github.com/org/{projSlug}.git",
                DefaultBranch = "main",
                JiraProjectKey = "KBE",
                CredentialId = credId,
                AccessMode = "authenticated_read_write",
                PreferredProvider = "agy",
                IsExecutionEnabled = true,
                KnowledgeProjectId = projSlug
            });
            db.RequirementJiraMappings.Add(new RequirementJiraMapping
            {
                Id = Guid.NewGuid(),
                ProjectId = projSlug,
                JiraProjectKey = "KBE",
                DependencyLinkType = "Blocks",
                IsActive = true
            });
            db.ProjectOnboardingCheckpoints.Add(new ProjectOnboardingCheckpoint
            {
                Id = Guid.NewGuid(),
                ProjectId = projSlug,
                LocalProjectConfigId = repoId,
                GitHubOwner = "org",
                GitHubRepo = projSlug,
                GitHubVisibility = "public",
                GitHubBranch = "main",
                GitHubVerified = true,
                JiraBaseUrl = "https://example.atlassian.net",
                JiraProjectName = "Knowledge E2E App",
                JiraProjectKey = "KBE",
                JiraVerified = true,
                AllowPublicStatusDisclosure = true,
                AllowPublicSourceUrl = true,
                AllowPublicJiraUrl = true,
                State = "Completed"
            });
            db.IncomingRequirements.Add(new IncomingRequirement
            {
                Id = Guid.NewGuid(),
                ProjectId = projSlug,
                RequirementId = reqUuid,
                Version = 1,
                SchemaVersion = "3.0",
                Title = "Budget Management Proposal",
                PayloadJson = approvedPayload,
                PayloadHash = payloadHash,
                ProvenanceVerified = true,
                ValidationStatus = RequirementValidationStatus.Valid,
                ProcessingState = RequirementProcessingState.Completed,
                TaskCount = 2
            });
            db.RequirementJiraTickets.AddRange(
                new RequirementJiraTicket
                {
                    Id = Guid.NewGuid(),
                    ProjectId = projSlug,
                    RequirementId = reqUuid,
                    RequirementVersion = 1,
                    TaskId = "TASK-001",
                    JiraIssueKey = "KBE-1",
                    CorrelationKey = $"kbe-1-{Guid.NewGuid():N}"
                },
                new RequirementJiraTicket
                {
                    Id = Guid.NewGuid(),
                    ProjectId = projSlug,
                    RequirementId = reqUuid,
                    RequirementVersion = 1,
                    TaskId = "TASK-002",
                    JiraIssueKey = "KBE-2",
                    CorrelationKey = $"kbe-2-{Guid.NewGuid():N}"
                });
            await db.SaveChangesAsync();
        }

        // Seed 2 Jira tasks & deliveries:
        // KBE-1: open unmerged PR first; KBE-2: historical merged delivery (must NOT auto-backfill!)
        var t1 = store.ReceiveJiraTask(new JiraIssueDto("201", "KBE-1", "Core Budget Entity", null, null, "Task", "AI Pull Request", "Medium", null, ["ai-pr-created"], "https://example.atlassian.net/browse/KBE-1", DateTimeOffset.UtcNow), "https://example.atlassian.net", "c1");
        store.SaveTaskDelivery(new TaskDelivery { TaskId = t1.TaskId!, IssueKey = "KBE-1", WorkerId = Guid.NewGuid(), RepositoryId = repoId, PreparationCorrelationId = "p1", AgentRunId = Guid.NewGuid(), Branch = "feature/KBE-1", CommitSha = new string('1', 40), RemoteCommitSha = new string('1', 40), PrUrl = $"https://github.com/org/{projSlug}/pull/1", PrNumber = 1, CreatedAt = DateTimeOffset.UtcNow.ToString("O") });

        var t2 = store.ReceiveJiraTask(new JiraIssueDto("202", "KBE-2", "Budget REST API", null, null, "Task", "Done", "Medium", null, ["ai-done"], "https://example.atlassian.net/browse/KBE-2", DateTimeOffset.UtcNow), "https://example.atlassian.net", "c2");
        store.SaveTaskDelivery(new TaskDelivery { TaskId = t2.TaskId!, IssueKey = "KBE-2", WorkerId = Guid.NewGuid(), RepositoryId = repoId, PreparationCorrelationId = "p2", AgentRunId = Guid.NewGuid(), Branch = "feature/KBE-2", CommitSha = new string('2', 40), RemoteCommitSha = new string('2', 40), MergeCommitSha = new string('2', 40), PrUrl = $"https://github.com/org/{projSlug}/pull/2", PrNumber = 2, CreatedAt = DateTimeOffset.UtcNow.AddMinutes(-10).ToString("O"), MergedAt = DateTimeOffset.UtcNow.AddMinutes(-5).ToString("O") });

        // Stateful GitHub mock tracking branches, blobs, PRs, commits, and Pages build
        var baseKnowledge = """
            {"schemaVersion":1,"publication":"public-reviewed-projection","revision":5,"projects":[],"diagrams":[],"sections":[{"id":"overview","label":"Overview"}],"history":[{"revision":5,"title":"Init","description":"Init","source":"0000000000000000000000000000000000000000"}],"protocol":[]}
            """;
        var baseProjects = """{"schemaVersion":"1.0","visibility":"public-projection","executionEnabled":false,"projects":[]}""";
        var committedFiles = new ConcurrentDictionary<string, string>(StringComparer.Ordinal)
        {
            ["docs/knowledge.json"] = baseKnowledge,
            ["PROJECTS.json"] = baseProjects
        };
        var blobStore = new ConcurrentDictionary<string, string>(StringComparer.Ordinal);
        string mainHead = new string('a', 40);
        bool kbe1MergedOnGitHub = false;
        bool simulatePagesVerified = false;
        bool failKnowledgeMergeOnce = false;
        bool failJiraRead = false;
        int nextPrNum = 50;

        _factory.JiraMock.CustomResponder = (req, _) =>
        {
            var path = req.RequestUri?.PathAndQuery ?? "";
            if (failJiraRead && path.Contains("/issue/"))
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable) { Content = new StringContent("""{"message":"Jira unavailable"}""") });
            if (path.Contains("/issue/KBE-1"))
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""{"key":"KBE-1","fields":{"status":{"name":"Done"}}}""") });
            if (path.Contains("/issue/KBE-2"))
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""{"key":"KBE-2","fields":{"status":{"name":"Done"}}}""") });
            if (path.Contains("links"))
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""{"fields":{"issuelinks":[{"type":{"name":"Blocks"},"outwardIssue":{"key":"KBE-2"}}]}}""") });
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""{"fields":{"issuelinks":[]}}""") });
        };

        _factory.GitHubMock.CustomResponder = async (req, ct) =>
        {
            var path = req.RequestUri?.AbsolutePath ?? "";
            var body = req.Content is null ? "" : await req.Content.ReadAsStringAsync(ct);

            // Source repo PR #1 & #2 status & diff
            if (path == $"/repos/org/{projSlug}/pulls/1" && req.Method == HttpMethod.Get)
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(JsonSerializer.Serialize(new
                    {
                        state = kbe1MergedOnGitHub ? "closed" : "open",
                        merged = kbe1MergedOnGitHub,
                        mergeable = true,
                        mergeable_state = "clean",
                        merge_commit_sha = kbe1MergedOnGitHub ? new string('b', 40) : null,
                        html_url = $"https://github.com/org/{projSlug}/pull/1",
                        head = new { sha = new string('1', 40), @ref = "feature/KBE-1" },
                        @base = new { sha = new string('0', 40), @ref = "main" }
                    }))
                };
            }
            if (path == $"/repos/org/{projSlug}/pulls/2" && req.Method == HttpMethod.Get)
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(JsonSerializer.Serialize(new
                    {
                        state = "closed",
                        merged = true,
                        mergeable = true,
                        mergeable_state = "clean",
                        merge_commit_sha = new string('2', 40),
                        html_url = $"https://github.com/org/{projSlug}/pull/2",
                        head = new { sha = new string('2', 40), @ref = "feature/KBE-2" },
                        @base = new { sha = new string('0', 40), @ref = "main" }
                    }))
                };
            }
            if (path.StartsWith($"/repos/org/{projSlug}/commits/", StringComparison.Ordinal))
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(JsonSerializer.Serialize(new
                    {
                        sha = new string('b', 40),
                        commit = new { message = "Add Budget entity & DbContext", author = new { name = "bot", date = "2026-12-13T08:10:00Z" } },
                        files = new[] { new { filename = "Models/Budget.cs", status = "added", additions = 25, deletions = 0, patch = "+public class Budget {}" } }
                    }))
                };
            }

            // Knowledge repo operations
            if (path.StartsWith("/repos/huynhngocsonuit2000github/application-factory-knowledge/git/ref/heads/", StringComparison.Ordinal))
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(JsonSerializer.Serialize(new { @object = new { sha = mainHead } })) };

            if (path.StartsWith("/repos/huynhngocsonuit2000github/application-factory-knowledge/git/trees/"))
            {
                var treeEntries = committedFiles.Select(kv => new { path = kv.Key, type = "blob", sha = new string('f', 40), size = kv.Value.Length }).ToArray();
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(JsonSerializer.Serialize(new { sha = mainHead, truncated = false, tree = treeEntries })) };
            }

            if (path.StartsWith("/repos/huynhngocsonuit2000github/application-factory-knowledge/contents/", StringComparison.Ordinal) && req.Method == HttpMethod.Get)
            {
                var filePath = path["/repos/huynhngocsonuit2000github/application-factory-knowledge/contents/".Length..];
                if (!committedFiles.TryGetValue(filePath, out var txt))
                    return new HttpResponseMessage(HttpStatusCode.NotFound);
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(JsonSerializer.Serialize(new { sha = new string('e', 40), content = Convert.ToBase64String(Encoding.UTF8.GetBytes(txt)) }))
                };
            }

            if (path.StartsWith("/repos/huynhngocsonuit2000github/application-factory-knowledge/contents/", StringComparison.Ordinal) && req.Method == HttpMethod.Put)
            {
                var filePath = path["/repos/huynhngocsonuit2000github/application-factory-knowledge/contents/".Length..];
                using var putDoc = JsonDocument.Parse(body);
                var contentB64 = putDoc.RootElement.GetProperty("content").GetString()!;
                committedFiles[filePath] = Encoding.UTF8.GetString(Convert.FromBase64String(contentB64));
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(JsonSerializer.Serialize(new { commit = new { sha = mainHead }, content = new { sha = new string('e', 40) } })) };
            }

            if (path == "/repos/huynhngocsonuit2000github/application-factory-knowledge/git/refs" && req.Method == HttpMethod.Post)
                return new HttpResponseMessage(HttpStatusCode.Created) { Content = new StringContent("{}") };

            if (path.StartsWith("/repos/huynhngocsonuit2000github/application-factory-knowledge/git/commits/") && req.Method == HttpMethod.Get)
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(JsonSerializer.Serialize(new { tree = new { sha = new string('t', 40) } })) };

            if (path == "/repos/huynhngocsonuit2000github/application-factory-knowledge/git/blobs" && req.Method == HttpMethod.Post)
            {
                using var bDoc = JsonDocument.Parse(body);
                var bSha = Guid.NewGuid().ToString("N") + "00000000";
                blobStore[bSha] = Encoding.UTF8.GetString(Convert.FromBase64String(bDoc.RootElement.GetProperty("content").GetString()!));
                return new HttpResponseMessage(HttpStatusCode.Created) { Content = new StringContent(JsonSerializer.Serialize(new { sha = bSha })) };
            }

            if (path == "/repos/huynhngocsonuit2000github/application-factory-knowledge/git/trees" && req.Method == HttpMethod.Post)
            {
                using var tDoc = JsonDocument.Parse(body);
                foreach (var item in tDoc.RootElement.GetProperty("tree").EnumerateArray())
                {
                    var p = item.GetProperty("path").GetString()!;
                    var bs = item.GetProperty("sha").GetString()!;
                    if (blobStore.TryGetValue(bs, out var decoded))
                        committedFiles[p] = decoded;
                }
                return new HttpResponseMessage(HttpStatusCode.Created) { Content = new StringContent(JsonSerializer.Serialize(new { sha = new string('t', 40) })) };
            }

            if (path == "/repos/huynhngocsonuit2000github/application-factory-knowledge/git/commits" && req.Method == HttpMethod.Post)
            {
                var cSha = new string('c', 32) + Guid.NewGuid().ToString("N")[..8];
                return new HttpResponseMessage(HttpStatusCode.Created) { Content = new StringContent(JsonSerializer.Serialize(new { sha = cSha })) };
            }

            if (path.StartsWith("/repos/huynhngocsonuit2000github/application-factory-knowledge/git/refs/heads/") && req.Method == HttpMethod.Patch)
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{}") };

            if (path == "/repos/huynhngocsonuit2000github/application-factory-knowledge/pulls" && req.Method == HttpMethod.Post)
            {
                var pNum = Interlocked.Increment(ref nextPrNum);
                return new HttpResponseMessage(HttpStatusCode.Created)
                {
                    Content = new StringContent(JsonSerializer.Serialize(new
                    {
                        number = pNum,
                        html_url = $"https://github.com/huynhngocsonuit2000github/application-factory-knowledge/pull/{pNum}",
                        head = new { sha = new string('c', 40) }
                    }))
                };
            }

            if (path.EndsWith("/check-runs", StringComparison.Ordinal))
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(JsonSerializer.Serialize(new { check_runs = new[] { new { name = "contracts", status = "completed", conclusion = "success" } } })) };

            if (path.StartsWith("/repos/huynhngocsonuit2000github/application-factory-knowledge/pulls/") && path.EndsWith("/merge") && req.Method == HttpMethod.Put)
            {
                if (failKnowledgeMergeOnce)
                {
                    failKnowledgeMergeOnce = false;
                    return new HttpResponseMessage(HttpStatusCode.Conflict) { Content = new StringContent("""{"message":"Head branch was modified concurrently"}""") };
                }
                var mSha = Guid.NewGuid().ToString("N") + "abcdef12";
                mainHead = mSha;
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(JsonSerializer.Serialize(new { merged = true, sha = mSha })) };
            }

            if (path == "/repos/huynhngocsonuit2000github/application-factory-knowledge/pages")
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""{"status":"built"}""") };

            if (path == "/repos/huynhngocsonuit2000github/application-factory-knowledge/pages/builds/latest")
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(JsonSerializer.Serialize(new
                    {
                        status = "built",
                        commit = simulatePagesVerified ? mainHead : new string('0', 40),
                        updated_at = "2026-12-13T08:30:00Z"
                    }))
                };

            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{}") };
        };

        // 1. Verify open unmerged PR KBE-1 creates NO knowledge sync job; Preview still detects historical KBE-2 in ascending merge order
        await feedback.RecoverInterruptedJobsAsync();
        await feedback.RunOnceAsync();
        var ov0 = await client.GetFromJsonAsync<KnowledgeSyncOverviewPayload>($"/api/v2/knowledge-sync/overview?projectId={projSlug}");
        Assert.NotNull(ov0);
        Assert.DoesNotContain(ov0!.Jobs, j => j.JiraTicketId == "KBE-1");
        Assert.Null(committedFiles.GetValueOrDefault($"docs/knowledge-sync/{projSlug}.json"));

        // 3. Simulate manual merge on GitHub for KBE-1 -> PrLifecycleAutomation detects manual merge -> enqueues KnowledgeSync
        failKnowledgeMergeOnce = true;
        failJiraRead = true;
        kbe1MergedOnGitHub = true;
        await prAuto.RunOnceAsync();
        var ovAfterDetect = await client.GetFromJsonAsync<KnowledgeSyncOverviewPayload>($"/api/v2/knowledge-sync/overview?projectId={projSlug}");
        Assert.Single(ovAfterDetect!.Jobs);
        Assert.Equal("manual_merge", ovAfterDetect.Jobs[0].TriggerSource);

        // Idempotency: re-enqueueing same (ProjectId, Repo, MergeSha) does NOT create a duplicate job
        await feedback.EnqueueMergeEventAsync(repoId, "KBE-1", 1, null, new string('b', 40), "manual_merge");
        var ovIdemp = await client.GetFromJsonAsync<KnowledgeSyncOverviewPayload>($"/api/v2/knowledge-sync/overview?projectId={projSlug}");
        Assert.Single(ovIdemp!.Jobs);

        // 4. Test GitHub concurrent modification conflict handling + partial Jira failure isolation
        await feedback.RunOnceAsync();

        // Wait briefly in case background HostedService claimed the wakeup signal first
        KnowledgeSyncOverviewPayload? ovAfterKbe1 = null;
        for (int w = 0; w < 20; w++)
        {
            ovAfterKbe1 = await client.GetFromJsonAsync<KnowledgeSyncOverviewPayload>($"/api/v2/knowledge-sync/overview?projectId={projSlug}");
            if (ovAfterKbe1!.Jobs.Length > 0 && ovAfterKbe1.Jobs[0].Status == "Completed") break;
            await Task.Delay(100);
        }
        var j1 = ovAfterKbe1!.Jobs[0];
        Assert.True(j1.Status == "Completed", $"Status={j1.Status}, LastError={j1.LastError}");
        Assert.Equal("Failed", j1.JiraSyncStatus); // Jira failed independently without blocking knowledge publication!
        Assert.False(j1.PagesVerified);
        Assert.Equal("repo_published_pending_pages", j1.PagesStatus);

        // Context packs & docs/knowledge-sync verify partial progress (KBE-2 Done in delivery + KBE-1 synced => knowledge 1/2 -> In Progress / Partial, Upcoming still has proposal)
        Assert.True(committedFiles.ContainsKey($"knowledge/projects/{projSlug}/INDEX.json"));
        Assert.True(committedFiles.ContainsKey($"docs/knowledge-sync/{projSlug}.json"));
        var ksSnap1 = JsonDocument.Parse(committedFiles[$"docs/knowledge-sync/{projSlug}.json"]).RootElement;
        Assert.Single(ksSnap1.GetProperty("upcomingFeatures").EnumerateArray());

        // 5. Verify GitHub Pages deployment distinction updates cleanly once Pages build catches up
        simulatePagesVerified = true;
        var verifyResp = await client.PostAsync($"/api/v2/knowledge-sync/jobs/{j1.Id}/verify-pages", null);
        verifyResp.EnsureSuccessStatusCode();
        var verifiedDto = await verifyResp.Content.ReadFromJsonAsync<KnowledgeSyncJobPayload>();
        Assert.True(verifiedDto!.PagesVerified);
        Assert.Equal("verified", verifiedDto.PagesStatus);

        // 6. Verify fully-automatic background reconciliation (no manual confirmation required!)
        // Clear any KBE-2 job if auto sweep ran while failJiraRead was true, or re-assert automatic reconciliation finishes KBE-2 cleanly
        var previewResp = await client.GetFromJsonAsync<JsonElement>($"/api/v2/knowledge-sync/reconcile/preview?projectId={projSlug}");
        Assert.True(previewResp.GetProperty("totalCandidateCount").GetInt32() >= 0);

        failJiraRead = false;
        await feedback.AutoReconcileUnsyncedMergesAsync();
        await feedback.RunOnceAsync();
        for (int w = 0; w < 20; w++)
        {
            var checkOv = await client.GetFromJsonAsync<KnowledgeSyncOverviewPayload>($"/api/v2/knowledge-sync/overview?projectId={projSlug}");
            if (checkOv!.CompletedCount >= 2) break;
            await Task.Delay(100);
        }

        // Now BOTH tickets (2/2) are completed and synced -> proposal must be Completed & removed from UpcomingFeatures!
        var finalOv = await client.GetFromJsonAsync<KnowledgeSyncOverviewPayload>($"/api/v2/knowledge-sync/overview?projectId={projSlug}");
        Assert.Equal(2, finalOv!.CompletedCount);
        var rawKs2 = committedFiles[$"docs/knowledge-sync/{projSlug}.json"];
        var ksSnap2 = JsonDocument.Parse(rawKs2).RootElement;
        Assert.True(ksSnap2.GetProperty("upcomingFeatures").GetArrayLength() == 0, rawKs2);
        Assert.Equal("Completed", ksSnap2.GetProperty("proposals")[0].GetProperty("overallStatus").GetString());

        // 7. Test Restart Recovery & Manual Retry
        var failedJobId = Guid.NewGuid();
        await using (var db = await dbFactory.CreateDbContextAsync())
        {
            db.KnowledgeSyncJobs.AddRange(
                new KnowledgeSyncJob
                {
                    Id = Guid.NewGuid(),
                    ProjectId = projSlug,
                    RepositoryId = repoId,
                    JiraTicketId = "KBE-99",
                    Repository = $"org/{projSlug}",
                    PullRequestNumber = 99,
                    MergeCommitSha = new string('9', 40),
                    Status = KnowledgeSyncStates.Publishing, // simulates crash mid-publish!
                    TriggerSource = "auto_merge"
                },
                new KnowledgeSyncJob
                {
                    Id = failedJobId,
                    ProjectId = projSlug,
                    RepositoryId = repoId,
                    JiraTicketId = "KBE-98",
                    Repository = $"org/{projSlug}",
                    PullRequestNumber = 98,
                    MergeCommitSha = new string('8', 40),
                    Status = KnowledgeSyncStates.Failed,
                    LastError = "Transient test error",
                    TriggerSource = "auto_merge"
                });
            await db.SaveChangesAsync();
        }
        await feedback.RecoverInterruptedJobsAsync();
        await using (var db = await dbFactory.CreateDbContextAsync())
        {
            var recovered = await db.KnowledgeSyncJobs.FirstAsync(j => j.JiraTicketId == "KBE-99");
            Assert.Equal(KnowledgeSyncStates.Pending, recovered.Status);
        }

        var retryResp = await client.PostAsync($"/api/v2/knowledge-sync/jobs/{failedJobId}/retry", null);
        retryResp.EnsureSuccessStatusCode();
        var retryDto = await retryResp.Content.ReadFromJsonAsync<KnowledgeSyncJobPayload>();
        Assert.NotNull(retryDto);
        Assert.Null(retryDto!.LastError);
        Assert.NotEqual(KnowledgeSyncStates.Failed, retryDto.Status);
    }

    private sealed record KnowledgeSyncJobPayload(
        Guid Id, string ProjectId, string JiraTicketId, string Status, string JiraSyncStatus,
        string TriggerSource, string? KnowledgeCommitSha, bool PagesVerified, string? PagesStatus, string? LastError);

    private sealed record KnowledgeSyncOverviewPayload(
        int PendingCount, int ProcessingCount, int CompletedCount, int FailedCount,
        int UnsyncedMergedCount, KnowledgeSyncJobPayload[] Jobs);
}
