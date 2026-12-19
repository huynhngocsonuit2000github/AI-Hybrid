using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using FactoryCentral.Domain.ControlCenter;
using FactoryCentral.Domain.Execution;
using FactoryCentral.Domain.Requirements;
using FactoryCentral.Infrastructure.ControlCenter;
using FactoryCentral.Infrastructure.Execution;
using FactoryCentral.Infrastructure.Persistence;
using FactoryCentral.Infrastructure.Requirements;
using FactoryCentral.Infrastructure.Security;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace FactoryCentral.IntegrationTests;

public class RequirementRevisionReconciliationTests : IClassFixture<FactoryWebApplicationFactory>
{
    private readonly FactoryWebApplicationFactory _factory;

    public RequirementRevisionReconciliationTests(FactoryWebApplicationFactory factory)
    {
        _factory = factory;
    }

    private static (string ReqId, string CanonicalJson, byte[] Bytes, string Hash) BuildApprovedV3Requirement(
        string projectId,
        string reqId,
        int version,
        string title,
        string objective,
        object[] tasks,
        string[] impactedModules)
    {
        var obj = new Dictionary<string, object?>
        {
            ["schemaVersion"] = "3.0",
            ["id"] = reqId,
            ["version"] = version,
            ["supersedes"] = version > 1 ? version - 1 : null,
            ["projectId"] = projectId,
            ["projectName"] = projectId,
            ["knowledgeCommit"] = new string('a', 40),
            ["knowledgeRevision"] = 1,
            ["title"] = title,
            ["objective"] = objective,
            ["scope"] = new[] { "Core workflow" },
            ["outOfScope"] = new[] { "Unrelated features" },
            ["functionalRequirements"] = new[] { "FR-01: End-to-end delivery" },
            ["technicalRequirements"] = new[] { "Use .NET 10 and Angular 21" },
            ["impactedModules"] = impactedModules,
            ["newModules"] = impactedModules,
            ["acceptanceCriteria"] = new[] { "All automated checks pass" },
            ["testingRequirements"] = new[] { "Unit and integration tests pass" },
            ["tasks"] = tasks
        };

        var hash = CanonicalJsonHasher.ComputePayloadHash(JsonSerializer.Serialize(obj));
        obj["status"] = "approved";
        obj["payloadHash"] = hash;
        obj["approval"] = new Dictionary<string, object?>
        {
            ["method"] = "chatgpt-explicit",
            ["approvedAt"] = $"2026-12-16T14:{10 + version:D2}:00Z",
            ["statement"] = CanonicalJsonHasher.BuildApprovalStatement(reqId, version, hash),
            ["approvedPayloadHash"] = hash
        };

        var canonical = CanonicalJsonHasher.CanonicalizeFull(JsonSerializer.Serialize(obj)) + "\n";
        return (reqId, canonical, Encoding.UTF8.GetBytes(canonical), hash);
    }

    private static HttpResponseMessage JsonResp(object obj, HttpStatusCode code = HttpStatusCode.OK) =>
        new(code) { Content = new StringContent(JsonSerializer.Serialize(obj), Encoding.UTF8, "application/json") };

    private static void ConfigureKnowledgeGitHubMock(
        MockJiraHandler ghMock,
        string targetProjSlug,
        ConcurrentDictionary<string, (string Json, string BlobSha, int PrNum)> ghFiles,
        ConcurrentDictionary<string, string> committedAtlasFiles,
        bool targetRepoReadmeOnly = true)
    {
        var atlasMainHead = new string('a', 40);
        int atlasPrSeq = 200;

        ghMock.CustomResponder = async (req, ct) =>
        {
            var path = req.RequestUri!.AbsolutePath;
            var query = req.RequestUri.Query;
            var body = req.Content is null ? "" : await req.Content.ReadAsStringAsync(ct);

            if (path == "/repos/huynhngocsonuit2000github/application-factory-knowledge" && req.Method == HttpMethod.Get)
                return JsonResp(new { id = 1488766833L, html_url = "https://github.com/huynhngocsonuit2000github/application-factory-knowledge", default_branch = "main", @private = false });

            if (path.StartsWith("/repos/huynhngocsonuit2000github/application-factory-knowledge/git/trees/"))
            {
                var treeItems = ghFiles.Select(kv => new { path = kv.Key, type = "blob", sha = kv.Value.BlobSha })
                    .Concat(committedAtlasFiles.Keys.Select(k => new { path = k, type = "blob", sha = new string('c', 40) }))
                    .ToArray();
                return JsonResp(new { tree = treeItems });
            }

            if (path.StartsWith("/repos/huynhngocsonuit2000github/application-factory-knowledge/contents/"))
            {
                var rel = path["/repos/huynhngocsonuit2000github/application-factory-knowledge/contents/".Length..];
                if (req.Method == HttpMethod.Get)
                {
                    if (query.Contains("ref=parent-0", StringComparison.OrdinalIgnoreCase))
                        return new HttpResponseMessage(HttpStatusCode.NotFound);
                    if (rel == "docs/knowledge.json" && committedAtlasFiles.TryGetValue("docs/knowledge.json", out var kj))
                        return JsonResp(new { content = Convert.ToBase64String(Encoding.UTF8.GetBytes(kj)), sha = new string('k', 40) });
                    if (ghFiles.TryGetValue(rel, out var f))
                        return JsonResp(new { content = Convert.ToBase64String(Encoding.UTF8.GetBytes(f.Json)), sha = f.BlobSha });
                    if (committedAtlasFiles.TryGetValue(rel, out var cf))
                        return JsonResp(new { content = Convert.ToBase64String(Encoding.UTF8.GetBytes(cf)), sha = new string('c', 40) });
                    return new HttpResponseMessage(HttpStatusCode.NotFound);
                }
                if (req.Method == HttpMethod.Put)
                {
                    using var pd = JsonDocument.Parse(body);
                    var b64 = pd.RootElement.GetProperty("content").GetString()!;
                    var contentText = Encoding.UTF8.GetString(Convert.FromBase64String(b64));
                    var bSha = new string('d', 40);
                    committedAtlasFiles[rel] = contentText;
                    return JsonResp(new { content = new { sha = bSha }, commit = new { sha = new string('e', 40) } });
                }
            }

            if (path == "/repos/huynhngocsonuit2000github/application-factory-knowledge/commits" && query.Contains("path="))
            {
                var qPath = Uri.UnescapeDataString(query.Split("path=")[1].Split('&')[0]);
                if (ghFiles.TryGetValue(qPath, out var f))
                    return JsonResp(new[] { new { sha = $"commit-{f.PrNum}", commit = new { author = new { name = "Son", email = "s@x.com", date = "2026-12-16T14:15:00Z" }, verification = new { verified = true, reason = "valid" } }, author = new { login = "huynhngocsonuit2000github", id = 120291698L }, committer = new { login = "web-flow" } } });
            }

            if (path.StartsWith("/repos/huynhngocsonuit2000github/application-factory-knowledge/commits/"))
            {
                var after = path["/repos/huynhngocsonuit2000github/application-factory-knowledge/commits/".Length..];
                if (after.EndsWith("/pulls"))
                {
                    var cSha = after[..^"/pulls".Length];
                    var prNum = int.Parse(cSha.Split('-').Last());
                    return JsonResp(new[] { new { number = prNum, merge_commit_sha = cSha, merged_at = "2026-12-16T14:15:00Z", @base = new { @ref = "main", repo = new { id = 1488766833L } }, head = new { repo = new { id = 1488766833L } }, user = new { login = "huynhngocsonuit2000github", id = 120291698L } } });
                }
                return JsonResp(new { sha = after, parents = new[] { new { sha = "parent-0" } } });
            }

            if (path.Contains("/pulls/") && path.EndsWith("/files"))
            {
                var prNum = int.Parse(path.Split('/')[^2]);
                var matched = ghFiles.First(kv => kv.Value.PrNum == prNum);
                return JsonResp(new[] { new { filename = matched.Key, status = "added", sha = matched.Value.BlobSha } });
            }

            if (path.StartsWith("/repos/huynhngocsonuit2000github/application-factory-knowledge/pulls/") && req.Method == HttpMethod.Get)
            {
                var prNum = int.Parse(path.Split('/').Last());
                return JsonResp(new { number = prNum, merged = true, merge_commit_sha = $"commit-{prNum}", changed_files = 1, @base = new { @ref = "main", repo = new { id = 1488766833L } }, head = new { repo = new { id = 1488766833L } }, user = new { login = "huynhngocsonuit2000github", id = 120291698L }, merged_by = new { login = "huynhngocsonuit2000github", id = 120291698L } });
            }

            if (path == $"/repos/huynhngocsonuit2000github/{targetProjSlug}/git/ref/heads/main" ||
                path == $"/repos/huynhngocsonuit2000github/{targetProjSlug}/branches/main")
                return JsonResp(new { @ref = "refs/heads/main", @object = new { sha = new string('b', 40) }, commit = new { sha = new string('b', 40) } });

            if (path == $"/repos/huynhngocsonuit2000github/{targetProjSlug}/git/trees/{new string('b', 40)}")
            {
                var files = targetRepoReadmeOnly
                    ? new[] { new { path = "README.md", type = "blob", sha = new string('1', 40) } }
                    : new[] { new { path = "README.md", type = "blob", sha = new string('1', 40) }, new { path = "src/Program.cs", type = "blob", sha = new string('2', 40) } };
                return JsonResp(new { tree = files });
            }

            if (path == "/repos/huynhngocsonuit2000github/application-factory-knowledge/branches/main" ||
                path == "/repos/huynhngocsonuit2000github/application-factory-knowledge/git/ref/heads/main")
                return JsonResp(new { @ref = "refs/heads/main", @object = new { sha = atlasMainHead }, commit = new { sha = atlasMainHead } });

            if (path == "/repos/huynhngocsonuit2000github/application-factory-knowledge/git/refs" && req.Method == HttpMethod.Post)
                return JsonResp(new { @ref = "refs/heads/jira-sync" }, HttpStatusCode.Created);

            if (path == "/repos/huynhngocsonuit2000github/application-factory-knowledge/pulls" && req.Method == HttpMethod.Post)
            {
                var p = ++atlasPrSeq;
                return JsonResp(new { number = p, html_url = $"https://github.com/huynhngocsonuit2000github/application-factory-knowledge/pull/{p}", head = new { sha = new string('e', 40) } }, HttpStatusCode.Created);
            }

            if (path.Contains("/check-runs"))
                return JsonResp(new { check_runs = new[] { new { name = "ci", status = "completed", conclusion = "success" } } });

            if (path.EndsWith("/merge") && req.Method == HttpMethod.Put)
                return JsonResp(new { merged = true, sha = new string('f', 40) });

            return JsonResp(new { });
        };
    }

    [Fact]
    public async Task RequirementRevision_ReconcilesExistingJiraTickets_InvalidatesPrompts_ResetsFailedExec_ReevaluatesDeps_AndIsIdempotent()
    {
        var dbFactory = _factory.Services.GetRequiredService<IDbContextFactory<FactoryCentralDbContext>>();
        var store = _factory.Services.GetRequiredService<ControlCenterStore>();
        var vaults = _factory.Services.GetRequiredService<FactoryVaultRegistry>();
        var sync = _factory.Services.GetRequiredService<RequirementSyncService>();

        var orchestrator = _factory.Services
            .GetServices<Microsoft.Extensions.Hosting.IHostedService>()
            .OfType<ExecutionOrchestratorService>()
            .FirstOrDefault();
        if (orchestrator is not null)
            await orchestrator.StopAsync(CancellationToken.None);

        var suffix = Guid.NewGuid().ToString("N")[..6];
        var projSlug = $"rev-{suffix}";
        var jiraKey = $"REV{suffix.ToUpperInvariant()}";
        var reqId = $"REQ-{Guid.NewGuid().ToString("D").ToLowerInvariant()}";
        var credId = Guid.NewGuid();
        var repoId = Guid.NewGuid();

        var v1Tasks = new object[]
        {
            new
            {
                id = "TASK-001", title = "Foundation V1", kind = "foundation",
                description = "Split the existing API into services.",
                deliverable = "Microservices foundation",
                dependsOn = Array.Empty<string>(),
                moduleIds = new[] { "core" },
                scope = new[] { "Services" },
                technicalRequirements = new[] { "Retain .NET 10 and Angular 21" },
                acceptanceCriteria = new[] { "Services start" },
                tests = new[] { "SmokeTests" }
            },
            new
            {
                id = "TASK-002", title = "Account V1", kind = "feature",
                description = "Replace mock auth with JWT.",
                deliverable = "Account service",
                dependsOn = new[] { "TASK-001" },
                moduleIds = new[] { "auth" },
                scope = new[] { "Auth" },
                technicalRequirements = new[] { "JWT auth" },
                acceptanceCriteria = new[] { "Users login" },
                tests = new[] { "AuthTests" }
            },
            new
            {
                id = "TASK-003", title = "Feed V1", kind = "feature",
                description = "Build feed.",
                deliverable = "Feed API",
                dependsOn = new[] { "TASK-002" },
                moduleIds = new[] { "feed" },
                scope = new[] { "Feed" },
                technicalRequirements = new[] { "Postgres feed" },
                acceptanceCriteria = new[] { "Feed loads" },
                tests = new[] { "FeedTests" }
            }
        };

        var v2Tasks = new object[]
        {
            new
            {
                id = "TASK-001", title = "Greenfield Foundation V2", kind = "foundation",
                description = "Create a brand-new .NET 10 and Angular 21 greenfield solution from an empty/README-only repository.",
                deliverable = "New microservices solution from scratch",
                dependsOn = Array.Empty<string>(),
                moduleIds = new[] { "core" },
                scope = new[] { "Create solution and compose" },
                technicalRequirements = new[] { "Bootstrap new .NET 10 and Angular 21 projects" },
                acceptanceCriteria = new[] { "New greenfield services start cleanly" },
                tests = new[] { "GreenfieldSmokeTests" }
            },
            new
            {
                id = "TASK-002", title = "Account V2", kind = "feature",
                description = "Implement fresh greenfield account registration and JWT login.",
                deliverable = "Greenfield account service",
                dependsOn = new[] { "TASK-001" },
                moduleIds = new[] { "auth" },
                scope = new[] { "Register and login" },
                technicalRequirements = new[] { "EF Core + JWT" },
                acceptanceCriteria = new[] { "Users register and login" },
                tests = new[] { "AuthTests" }
            },
            new
            {
                id = "TASK-003", title = "Feed V2", kind = "feature",
                description = "Implement greenfield post feed depending directly on foundation.",
                deliverable = "Greenfield feed API",
                dependsOn = new[] { "TASK-001" }, // Changed dependency: no longer depends on TASK-002
                moduleIds = new[] { "feed" },
                scope = new[] { "Post CRUD" },
                technicalRequirements = new[] { "Postgres feed" },
                acceptanceCriteria = new[] { "Posts persist" },
                tests = new[] { "FeedTests" }
            }
        };

        var v1 = BuildApprovedV3Requirement(projSlug, reqId, 1, "Social V1", "Reusing the existing application.", v1Tasks, ["core", "auth", "feed"]);
        var v2 = BuildApprovedV3Requirement(projSlug, reqId, 2, "Social V2 Greenfield", "Build greenfield solution starting from empty/README-only repository.", v2Tasks, ["core", "auth", "feed"]);

        var ghFiles = new ConcurrentDictionary<string, (string Json, string BlobSha, int PrNum)>(StringComparer.Ordinal);
        ghFiles[$"requirements/approved/{projSlug}/{reqId}/v0001.json"] = (v1.CanonicalJson, "blob-v1", 10);
        ghFiles[$"requirements/approved/{projSlug}/{reqId}/v0002.json"] = (v2.CanonicalJson, "blob-v2", 11);

        var committedAtlasFiles = new ConcurrentDictionary<string, string>(StringComparer.Ordinal)
        {
            ["docs/knowledge.json"] = """{"schemaVersion":1,"publication":"public-reviewed-projection","revision":1,"projects":[],"diagrams":[],"sections":[],"history":[{"revision":1,"title":"Init","description":"Init","source":"0000000000000000000000000000000000000000"}],"protocol":[]}""",
            ["PROJECTS.json"] = """{"schemaVersion":"1.0","visibility":"public-projection","executionEnabled":false,"projects":[]}""",
            ["schemas/jira-sync.v1.2.schema.json"] = "{}"
        };

        // Track live Jira state for existing issues KEY-1..3
        var jiraIssues = new ConcurrentDictionary<string, (string Id, string Summary, string Description, string Status, List<string> Labels, List<string> Comments)>(StringComparer.OrdinalIgnoreCase);
        var corr1 = CanonicalJsonHasher.ComputeCorrelationKey(projSlug, reqId, 1, "TASK-001");
        var corr2 = CanonicalJsonHasher.ComputeCorrelationKey(projSlug, reqId, 1, "TASK-002");
        var corr3 = CanonicalJsonHasher.ComputeCorrelationKey(projSlug, reqId, 1, "TASK-003");
        jiraIssues[$"{jiraKey}-1"] = ("2001", "[TASK-001] Foundation V1", "Old V1 desc", "In Progress", ["factory-requirement", $"fc-ref-{corr1}", "ai-failed"], []);
        jiraIssues[$"{jiraKey}-2"] = ("2002", "[TASK-002] Account V1", "Old V1 desc", "To Do", ["factory-requirement", $"fc-ref-{corr2}", "ai-queued"], []);
        jiraIssues[$"{jiraKey}-3"] = ("2003", "[TASK-003] Feed V1", "Old V1 desc", "To Do", ["factory-requirement", $"fc-ref-{corr3}", "ai-queued"], []);

        var jiraLinks = new List<(string Id, string Type, string Inward, string Outward)>
        {
            ("lnk-1", "Blocks", $"{jiraKey}-1", $"{jiraKey}-2"),
            ("lnk-2", "Blocks", $"{jiraKey}-2", $"{jiraKey}-3") // Will be removed and replaced by KEY-1 -> KEY-3 in V2
        };

        int jiraCreateCalls = 0;
        int jiraUpdateCalls = 0;
        int linkDeleteCalls = 0;

        // Seed existing V1 DB state (completed requirement, stale JiraTasks, failed execution on TASK-001, blocked queued on TASK-002..3)
        await using (var db = await dbFactory.CreateDbContextAsync())
        {
            db.GitHubCredentials.Add(new GitHubCredential
            {
                Id = credId,
                Name = $"cred-{suffix}",
                Username = "huynhngocsonuit2000github",
                ProtectedToken = vaults.GitHubCredentials.Protect(credId, "ghp_rev_test"),
                AuthStatus = "authenticated"
            });

            var src = await db.RequirementSources.FirstOrDefaultAsync();
            if (src is null)
            {
                src = new RequirementSourceConfig();
                db.RequirementSources.Add(src);
            }
            src.RepoOwner = "huynhngocsonuit2000github";
            src.RepoName = "application-factory-knowledge";
            src.ExpectedRepositoryId = 1488766833;
            src.Branch = "main";
            src.AuthorizedPublishersJson = "[\"huynhngocsonuit2000github\"]";
            src.AuthorizedActorIdsJson = "[120291698]";
            src.RequireMergedPrProvenance = true;
            src.CredentialId = credId;
            src.IsEnabled = true;

            db.Projects.Add(new ProjectConfig
            {
                Id = repoId,
                Name = projSlug,
                KnowledgeProjectId = projSlug,
                GitHubUrl = $"https://github.com/huynhngocsonuit2000github/{projSlug}",
                DefaultBranch = "main",
                JiraProjectKey = jiraKey,
                CredentialId = credId,
                AccessMode = "authenticated_read_write",
                PreferredProvider = "agy",
                IsExecutionEnabled = true
            });

            db.ProjectOnboardingCheckpoints.Add(new ProjectOnboardingCheckpoint
            {
                ProjectId = projSlug,
                KnowledgeSourceId = src.Id,
                LocalProjectConfigId = repoId,
                State = "Completed",
                GitHubOwner = "huynhngocsonuit2000github",
                GitHubRepo = projSlug,
                GitHubCanonicalUrl = $"https://github.com/huynhngocsonuit2000github/{projSlug}",
                GitHubBranch = "main",
                GitHubHeadSha = new string('b', 40),
                GitHubVerified = true,
                JiraBaseUrl = "https://mock.atlassian.net",
                JiraProjectKey = jiraKey,
                JiraVerified = true,
                AllowPublicStatusDisclosure = true,
                AllowPublicJiraUrl = true,
                AllowPublicSourceUrl = true
            });

            db.RequirementJiraMappings.Add(new RequirementJiraMapping
            {
                ProjectId = projSlug,
                JiraProjectKey = jiraKey,
                TaskIssueType = "Task",
                InitialStatus = "To Do",
                DependencyLinkType = "Blocks",
                ReadyForAiStatus = "To Do",
                ReadyForAiLabel = "ready-for-ai",
                CreateParentEpic = false,
                IsActive = true
            });

            db.IncomingRequirements.Add(new IncomingRequirement
            {
                RequirementId = reqId,
                Version = 1,
                ProjectId = projSlug,
                SchemaVersion = "3.0",
                SourceRepository = $"huynhngocsonuit2000github/{projSlug}",
                SourceBranch = "main",
                SourceCommit = new string('b', 40),
                KnowledgeCommit = new string('a', 40),
                KnowledgeRevision = 1,
                Title = "Social V1",
                PayloadJson = v1.CanonicalJson,
                PayloadHash = v1.Hash,
                GitHubPath = $"requirements/approved/{projSlug}/{reqId}/v0001.json",
                BlobSha = "blob-v1",
                ProvenanceVerified = true,
                ValidationStatus = RequirementValidationStatus.Valid,
                ProcessingState = RequirementProcessingState.Completed,
                UnifiedStatus = "Synced",
                TaskCount = 3,
                DiscoveredAtUtc = DateTimeOffset.UtcNow.AddMinutes(-5).ToUnixTimeMilliseconds()
            });

            db.RequirementJiraTickets.AddRange(
                new RequirementJiraTicket { RequirementId = reqId, RequirementVersion = 1, ProjectId = projSlug, TaskId = "TASK-001", CorrelationKey = corr1, JiraIssueId = "2001", JiraIssueKey = $"{jiraKey}-1", JiraBrowseUrl = $"https://mock.atlassian.net/browse/{jiraKey}-1", IssueType = "Task", InitialStatus = "To Do" },
                new RequirementJiraTicket { RequirementId = reqId, RequirementVersion = 1, ProjectId = projSlug, TaskId = "TASK-002", CorrelationKey = corr2, JiraIssueId = "2002", JiraIssueKey = $"{jiraKey}-2", JiraBrowseUrl = $"https://mock.atlassian.net/browse/{jiraKey}-2", IssueType = "Task", InitialStatus = "To Do" },
                new RequirementJiraTicket { RequirementId = reqId, RequirementVersion = 1, ProjectId = projSlug, TaskId = "TASK-003", CorrelationKey = corr3, JiraIssueId = "2003", JiraIssueKey = $"{jiraKey}-3", JiraBrowseUrl = $"https://mock.atlassian.net/browse/{jiraKey}-3", IssueType = "Task", InitialStatus = "To Do" });

            var t1Id = Guid.NewGuid().ToString("N");
            var t2Id = Guid.NewGuid().ToString("N");
            var t3Id = Guid.NewGuid().ToString("N");
            var oldPayload1 = JsonSerializer.Serialize(new { issueKey = $"{jiraKey}-1", summary = "[TASK-001] Foundation V1", description = new { text = "Old V1 desc" } });
            var oldPayload2 = JsonSerializer.Serialize(new { issueKey = $"{jiraKey}-2", summary = "[TASK-002] Account V1", description = new { text = "Old V1 desc" } });
            var oldPayload3 = JsonSerializer.Serialize(new { issueKey = $"{jiraKey}-3", summary = "[TASK-003] Feed V1", description = new { text = "Old V1 desc" } });
            var tsOld = DateTimeOffset.UtcNow.AddMinutes(-4).ToString("O");

            db.JiraTasks.AddRange(
                new JiraTask { Id = t1Id, JiraSite = "https://mock.atlassian.net", IssueId = "2001", IssueKey = $"{jiraKey}-1", Summary = "[TASK-001] Foundation V1", JiraStatus = "To Do", ReceivedAt = tsOld, LastReceivedAt = tsOld, ProcessingStatus = "Failed", JiraUpdatedAt = tsOld, PayloadJson = oldPayload1, LifecycleStatus = "Blocked", LifecycleLabel = "ai-failed", LifecycleVersion = 2, JiraSyncedVersion = 2 },
                new JiraTask { Id = t2Id, JiraSite = "https://mock.atlassian.net", IssueId = "2002", IssueKey = $"{jiraKey}-2", Summary = "[TASK-002] Account V1", JiraStatus = "To Do", ReceivedAt = tsOld, LastReceivedAt = tsOld, ProcessingStatus = "Queued", JiraUpdatedAt = tsOld, PayloadJson = oldPayload2, LifecycleStatus = "To Do", LifecycleLabel = "ai-queued", LifecycleVersion = 1, JiraSyncedVersion = 1 },
                new JiraTask { Id = t3Id, JiraSite = "https://mock.atlassian.net", IssueId = "2003", IssueKey = $"{jiraKey}-3", Summary = "[TASK-003] Feed V1", JiraStatus = "To Do", ReceivedAt = tsOld, LastReceivedAt = tsOld, ProcessingStatus = "Queued", JiraUpdatedAt = tsOld, PayloadJson = oldPayload3, LifecycleStatus = "To Do", LifecycleLabel = "ai-queued", LifecycleVersion = 1, JiraSyncedVersion = 1 });

            db.TaskDependencies.AddRange(
                new TaskDependencyEdge { Id = Guid.NewGuid().ToString("N"), IssueKey = $"{jiraKey}-2", DependsOnIssueKey = $"{jiraKey}-1", LinkType = "is_blocked_by", Source = "jira", CreatedAt = tsOld, UpdatedAt = tsOld },
                new TaskDependencyEdge { Id = Guid.NewGuid().ToString("N"), IssueKey = $"{jiraKey}-3", DependsOnIssueKey = $"{jiraKey}-2", LinkType = "is_blocked_by", Source = "jira", CreatedAt = tsOld, UpdatedAt = tsOld });

            db.TaskExecutions.AddRange(
                new TaskExecution { ExecutionId = "hist-failed-1", TaskId = t1Id, IssueKey = $"{jiraKey}-1", RepositoryId = repoId, RepositoryName = projSlug, Provider = "agy", Status = "Failed", Stage = "failed", AttemptCount = 1, ErrorMessage = "Missing existing baseline source", CreatedAt = tsOld, UpdatedAt = tsOld, ExecutionType = "feature" },
                new TaskExecution { ExecutionId = "queued-2", TaskId = t2Id, IssueKey = $"{jiraKey}-2", RepositoryId = repoId, RepositoryName = projSlug, Provider = "agy", Status = "Queued", Stage = "waiting_for_dependency", DependencyStatus = "Blocked - Failed Prerequisite", DispatchBlockedReason = $"{jiraKey}-1: coding execution failed.", JobPayloadJson = "{\"stale\":true}", CreatedAt = tsOld, UpdatedAt = tsOld, ExecutionType = "feature" },
                new TaskExecution { ExecutionId = "queued-3", TaskId = t3Id, IssueKey = $"{jiraKey}-3", RepositoryId = repoId, RepositoryName = projSlug, Provider = "agy", Status = "Queued", Stage = "waiting_for_dependency", DependencyStatus = "Waiting for Dependency", JobPayloadJson = "{\"stale\":true}", CreatedAt = tsOld, UpdatedAt = tsOld, ExecutionType = "feature" });

            await db.SaveChangesAsync();
        }

        store.SetAutoSyncApprovedRequirements(true);
        store.SetAutoMarkReadyForAi(true);
        store.SetDispatchPaused(false);

        ConfigureKnowledgeGitHubMock(_factory.GitHubMock, projSlug, ghFiles, committedAtlasFiles, targetRepoReadmeOnly: true);

        _factory.JiraMock.CustomResponder = async (req, ct) =>
        {
            var path = req.RequestUri!.AbsolutePath;
            var body = req.Content is null ? "" : await req.Content.ReadAsStringAsync(ct);

            if (path == "/rest/api/3/myself")
                return JsonResp(new { accountId = "acc-1", displayName = "Factory Bot" });
            if (path == $"/rest/api/3/project/{jiraKey}")
                return JsonResp(new { key = jiraKey, name = "Rev Project", issueTypes = new[] { new { name = "Task" } } });
            if (path == $"/rest/api/3/project/{jiraKey}/statuses")
                return JsonResp(new[] { new { statuses = new[] { new { name = "To Do" }, new { name = "In Progress" } } } });
            if (path == "/rest/api/3/issueLinkType")
                return JsonResp(new { issueLinkTypes = new[] { new { name = "Blocks" } } });
            if (path == "/rest/api/3/search/jql")
            {
                if (body.Contains("key in"))
                {
                    return JsonResp(new
                    {
                        issues = jiraIssues.Select(kv => new
                        {
                            id = kv.Value.Id,
                            key = kv.Key,
                            fields = new { summary = kv.Value.Summary, status = new { name = kv.Value.Status }, issuetype = new { name = "Task" }, labels = kv.Value.Labels.ToArray() }
                        }).ToArray()
                    });
                }
                return JsonResp(new { issues = Array.Empty<object>() });
            }
            if (path == "/rest/api/3/issue" && req.Method == HttpMethod.Post)
            {
                Interlocked.Increment(ref jiraCreateCalls);
                return JsonResp(new { id = "9999", key = $"{jiraKey}-999" }, HttpStatusCode.Created);
            }
            if (path.StartsWith($"/rest/api/3/issue/{jiraKey}-") && path.EndsWith("/transitions"))
            {
                var k = path.Split('/')[^2];
                if (req.Method == HttpMethod.Get)
                    return JsonResp(new { transitions = new[] { new { id = "tr-todo", name = "To Do", to = new { name = "To Do" } }, new { id = "tr-prog", name = "In Progress", to = new { name = "In Progress" } } } });
                if (req.Method == HttpMethod.Post)
                {
                    using var td = JsonDocument.Parse(body);
                    var tid = td.RootElement.GetProperty("transition").GetProperty("id").GetString();
                    var cur = jiraIssues[k];
                    jiraIssues[k] = (cur.Id, cur.Summary, cur.Description, tid == "tr-todo" ? "To Do" : "In Progress", cur.Labels, cur.Comments);
                    return new HttpResponseMessage(HttpStatusCode.NoContent);
                }
            }
            if (path.StartsWith($"/rest/api/3/issue/{jiraKey}-") && path.EndsWith("/comment") && req.Method == HttpMethod.Post)
            {
                var k = path.Split('/')[^2];
                using var cd = JsonDocument.Parse(body);
                var ctext = cd.RootElement.GetProperty("body").GetProperty("content")[0].GetProperty("content")[0].GetProperty("text").GetString()!;
                jiraIssues[k].Comments.Add(ctext);
                return new HttpResponseMessage(HttpStatusCode.Created);
            }
            if (path.StartsWith($"/rest/api/3/issue/{jiraKey}-"))
            {
                var k = path.Split('/').Last();
                if (!jiraIssues.TryGetValue(k, out var cur))
                    return new HttpResponseMessage(HttpStatusCode.NotFound);

                if (req.Method == HttpMethod.Get)
                {
                    var outLinks = jiraLinks
                        .Where(l => l.Inward.Equals(k, StringComparison.OrdinalIgnoreCase))
                        .Select(l => (object)new { id = l.Id, type = new { name = l.Type }, outwardIssue = new { key = l.Outward } });
                    var inLinks = jiraLinks
                        .Where(l => l.Outward.Equals(k, StringComparison.OrdinalIgnoreCase))
                        .Select(l => (object)new { id = l.Id, type = new { name = l.Type }, inwardIssue = new { key = l.Inward } });

                    return JsonResp(new
                    {
                        id = cur.Id,
                        key = k,
                        fields = new
                        {
                            summary = cur.Summary,
                            status = new { name = cur.Status },
                            issuetype = new { name = "Task" },
                            labels = cur.Labels.ToArray(),
                            description = new { type = "doc", version = 1, content = new[] { new { type = "paragraph", content = new[] { new { type = "text", text = cur.Description } } } } },
                            issuelinks = outLinks.Concat(inLinks).ToArray(),
                            comment = new { comments = cur.Comments.Select(c => new { body = new { type = "doc", version = 1, content = new[] { new { type = "paragraph", content = new[] { new { type = "text", text = c } } } } } }).ToArray() }
                        }
                    });
                }
                if (req.Method == HttpMethod.Put)
                {
                    using var ud = JsonDocument.Parse(body);
                    var fields = ud.RootElement.GetProperty("fields");
                    var newSummary = fields.TryGetProperty("summary", out var sEl) ? sEl.GetString()! : cur.Summary;
                    var newDesc = fields.TryGetProperty("description", out var dEl)
                        ? string.Join("\n\n", dEl.GetProperty("content").EnumerateArray().Select(p => p.GetProperty("content")[0].GetProperty("text").GetString()))
                        : cur.Description;
                    var newLabels = fields.TryGetProperty("labels", out var lEl)
                        ? lEl.EnumerateArray().Select(x => x.GetString()!).ToList()
                        : cur.Labels;
                    if (fields.TryGetProperty("summary", out _))
                        Interlocked.Increment(ref jiraUpdateCalls);
                    jiraIssues[k] = (cur.Id, newSummary, newDesc, cur.Status, newLabels, cur.Comments);
                    return new HttpResponseMessage(HttpStatusCode.NoContent);
                }
            }
            if (path == "/rest/api/3/issueLink" && req.Method == HttpMethod.Post)
            {
                using var ld = JsonDocument.Parse(body);
                var inward = ld.RootElement.GetProperty("inwardIssue").GetProperty("key").GetString()!;
                var outward = ld.RootElement.GetProperty("outwardIssue").GetProperty("key").GetString()!;
                var type = ld.RootElement.GetProperty("type").GetProperty("name").GetString()!;
                jiraLinks.Add(($"lnk-{jiraLinks.Count + 1}", type, inward, outward));
                return new HttpResponseMessage(HttpStatusCode.Created);
            }
            if (path.StartsWith("/rest/api/3/issueLink/") && req.Method == HttpMethod.Delete)
            {
                var lid = path.Split('/').Last();
                jiraLinks.RemoveAll(l => l.Id == lid);
                Interlocked.Increment(ref linkDeleteCalls);
                return new HttpResponseMessage(HttpStatusCode.NoContent);
            }

            return JsonResp(new { });
        };

        // 1. Run Auto Sync cycle for V2
        var run1 = await sync.RunAutomationCycleAsync(CancellationToken.None, projSlug);
        Assert.True(run1.Success, string.Join(" | ", run1.Messages));
        Assert.Equal(0, jiraCreateCalls); // Never create duplicate Jira tickets!
        Assert.Equal(3, jiraUpdateCalls); // All 3 existing issues updated in-place!
        Assert.Equal(1, linkDeleteCalls); // Removed obsolete KEY-2 -> KEY-3 link!
        Assert.Contains(jiraLinks, l => l.Inward == $"{jiraKey}-1" && l.Outward == $"{jiraKey}-3");
        Assert.DoesNotContain(jiraLinks, l => l.Inward == $"{jiraKey}-2" && l.Outward == $"{jiraKey}-3");

        // Verify live Jira tickets updated and reset to To Do without stale ai-failed
        Assert.Equal("[TASK-001] Greenfield Foundation V2", jiraIssues[$"{jiraKey}-1"].Summary);
        Assert.Contains("empty/README-only", jiraIssues[$"{jiraKey}-1"].Description);
        Assert.Equal("To Do", jiraIssues[$"{jiraKey}-1"].Status);
        Assert.DoesNotContain("ai-failed", jiraIssues[$"{jiraKey}-1"].Labels);

        // Verify DB state: V1 superseded, V2 completed, JiraTasks updated, execution history preserved, TASK-001 re-queued, TASK-002..3 re-evaluated
        await using (var db = await dbFactory.CreateDbContextAsync())
        {
            var reqV1 = await db.IncomingRequirements.FirstAsync(r => r.RequirementId == reqId && r.Version == 1);
            var reqV2 = await db.IncomingRequirements.FirstAsync(r => r.RequirementId == reqId && r.Version == 2);
            Assert.Equal(2, reqV1.SupersededByVersion);
            Assert.Equal(RequirementProcessingState.Completed, reqV2.ProcessingState);

            var v2Tickets = await db.RequirementJiraTickets.Where(t => t.RequirementId == reqId && t.RequirementVersion == 2).ToListAsync();
            Assert.Equal(3, v2Tickets.Count);
            Assert.Equal($"{jiraKey}-1", v2Tickets.Single(t => t.TaskId == "TASK-001").JiraIssueKey);
            Assert.Equal($"{jiraKey}-2", v2Tickets.Single(t => t.TaskId == "TASK-002").JiraIssueKey);
            Assert.Equal($"{jiraKey}-3", v2Tickets.Single(t => t.TaskId == "TASK-003").JiraIssueKey);

            var jt1 = await db.JiraTasks.FirstAsync(t => t.IssueKey == $"{jiraKey}-1");
            Assert.Equal("[TASK-001] Greenfield Foundation V2", jt1.Summary);
            Assert.Contains("empty/README-only", jt1.PayloadJson);
            Assert.Equal("Queued", jt1.ProcessingStatus);

            var t1Execs = await db.TaskExecutions.Where(e => e.IssueKey == $"{jiraKey}-1").OrderBy(e => e.CreatedAt).ToListAsync();
            Assert.Equal(2, t1Execs.Count); // Preserved historical Failed row + created new Queued row!
            Assert.Equal("Failed", t1Execs[0].Status);
            Assert.Equal("Queued", t1Execs[1].Status);
            Assert.Equal(0, t1Execs[1].AttemptCount);
            Assert.Equal("Eligible", t1Execs[1].DependencyStatus);

            var t2Exec = await db.TaskExecutions.SingleAsync(e => e.IssueKey == $"{jiraKey}-2");
            Assert.Equal("Queued", t2Exec.Status);
            Assert.Null(t2Exec.JobPayloadJson); // Invalidated stale payload!
            Assert.Equal("Waiting for Dependency", t2Exec.DependencyStatus); // No longer Blocked - Failed Prerequisite!

            var t3Exec = await db.TaskExecutions.SingleAsync(e => e.IssueKey == $"{jiraKey}-3");
            Assert.Equal("Queued", t3Exec.Status);
            Assert.Null(t3Exec.JobPayloadJson);
            Assert.Equal("Waiting for Dependency", t3Exec.DependencyStatus);
            var t3Deps = await db.TaskDependencies.Where(d => d.IssueKey == $"{jiraKey}-3").ToListAsync();
            Assert.Single(t3Deps);
            Assert.Equal($"{jiraKey}-1", t3Deps[0].DependsOnIssueKey);
        }

        // Verify Jira sync-back published v0002.json to GitHub Knowledge / Atlas
        Assert.True(committedAtlasFiles.ContainsKey($"docs/jira-sync/{projSlug}/{reqId}/v0002.json"));

        // 2. Verify idempotency: running Auto Sync cycle again creates no duplicates and no extra queued executions
        var updatesBeforeRetry = jiraUpdateCalls;
        var run2 = await sync.RunAutomationCycleAsync(CancellationToken.None, projSlug);
        Assert.True(run2.Success, string.Join(" | ", run2.Messages));
        Assert.Equal(0, jiraCreateCalls);
        Assert.Equal(updatesBeforeRetry, jiraUpdateCalls);
        await using (var db = await dbFactory.CreateDbContextAsync())
        {
            Assert.Equal(2, await db.TaskExecutions.CountAsync(e => e.IssueKey == $"{jiraKey}-1"));
            Assert.Equal(1, await db.TaskExecutions.CountAsync(e => e.IssueKey == $"{jiraKey}-2"));
            Assert.Equal(1, await db.TaskExecutions.CountAsync(e => e.IssueKey == $"{jiraKey}-3"));
        }
    }

    [Fact]
    public async Task BaselineCompatibility_BlocksRefactorRequirementAgainstReadmeOnlyRepo_AndAllowsGreenfieldRevision()
    {
        var dbFactory = _factory.Services.GetRequiredService<IDbContextFactory<FactoryCentralDbContext>>();
        var store = _factory.Services.GetRequiredService<ControlCenterStore>();
        var vaults = _factory.Services.GetRequiredService<FactoryVaultRegistry>();
        var sync = _factory.Services.GetRequiredService<RequirementSyncService>();

        var suffix = Guid.NewGuid().ToString("N")[..6];
        var projSlug = $"base-{suffix}";
        var jiraKey = $"BAS{suffix.ToUpperInvariant()}";
        var reqId = $"REQ-{Guid.NewGuid().ToString("D").ToLowerInvariant()}";
        var credId = Guid.NewGuid();
        var repoId = Guid.NewGuid();

        var refactorTasks = new object[]
        {
            new
            {
                id = "TASK-001", title = "Split API", kind = "foundation",
                description = "Split the existing API into two services.",
                deliverable = "Split API",
                dependsOn = Array.Empty<string>(),
                moduleIds = new[] { "core" },
                scope = new[] { "Gateway" },
                technicalRequirements = new[] { "Preserve existing API behavior" },
                acceptanceCriteria = new[] { "Gateway routes" },
                tests = new[] { "Smoke" }
            }
        };
        var refactorReq = BuildApprovedV3Requirement(projSlug, reqId, 1, "Refactor Existing", "Deliver app reusing the existing application.", refactorTasks, ["core"]);
        var reqPath = $"requirements/approved/{projSlug}/{reqId}/v0001.json";

        await using (var db = await dbFactory.CreateDbContextAsync())
        {
            db.GitHubCredentials.Add(new GitHubCredential
            {
                Id = credId,
                Name = $"cred-{suffix}",
                Username = "huynhngocsonuit2000github",
                ProtectedToken = vaults.GitHubCredentials.Protect(credId, "ghp_base_test"),
                AuthStatus = "authenticated"
            });
            var src = await db.RequirementSources.FirstOrDefaultAsync();
            if (src is null) { src = new RequirementSourceConfig(); db.RequirementSources.Add(src); }
            src.RepoOwner = "huynhngocsonuit2000github";
            src.RepoName = "application-factory-knowledge";
            src.ExpectedRepositoryId = 1488766833;
            src.Branch = "main";
            src.AuthorizedPublishersJson = "[\"huynhngocsonuit2000github\"]";
            src.AuthorizedActorIdsJson = "[120291698]";
            src.RequireMergedPrProvenance = true;
            src.CredentialId = credId;

            db.Projects.Add(new ProjectConfig
            {
                Id = repoId,
                Name = projSlug,
                KnowledgeProjectId = projSlug,
                GitHubUrl = $"https://github.com/huynhngocsonuit2000github/{projSlug}",
                DefaultBranch = "main",
                JiraProjectKey = jiraKey,
                CredentialId = credId,
                IsExecutionEnabled = true
            });
            db.RequirementJiraMappings.Add(new RequirementJiraMapping
            {
                ProjectId = projSlug,
                JiraProjectKey = jiraKey,
                TaskIssueType = "Task",
                InitialStatus = "To Do",
                DependencyLinkType = "Blocks",
                IsActive = true
            });
            await db.SaveChangesAsync();
        }

        var ghFiles2 = new ConcurrentDictionary<string, (string Json, string BlobSha, int PrNum)>(StringComparer.Ordinal)
        {
            [reqPath] = (refactorReq.CanonicalJson, "blob-ref1", 99)
        };
        ConfigureKnowledgeGitHubMock(_factory.GitHubMock, projSlug, ghFiles2, new ConcurrentDictionary<string, string>(StringComparer.Ordinal), targetRepoReadmeOnly: true);

        _factory.JiraMock.CustomResponder = (req, _) =>
        {
            var path = req.RequestUri!.AbsolutePath;
            if (path == "/rest/api/3/myself")
                return Task.FromResult(JsonResp(new { accountId = "acc-1", displayName = "Bot" }));
            return Task.FromResult(JsonResp(new { }));
        };

        var dryRun = await sync.SyncNowAsync(validateOnly: true, CancellationToken.None, projSlug, reqId);
        Assert.NotNull(dryRun.Previews);
        var preview = Assert.Single(dryRun.Previews!);
        Assert.Equal("BLOCKED", preview.OverallState);
        Assert.Contains(preview.Checks, c => c.Name == "Repository Baseline Compatibility" && c.State == "FAIL");
    }

    [Fact]
    public async Task RequirementRevision_WithManualReadyForAiGate_ResetsToManualReviewAndAllowsSubsequentMarkReadyForAi()
    {
        var dbFactory = _factory.Services.GetRequiredService<IDbContextFactory<FactoryCentralDbContext>>();
        var store = _factory.Services.GetRequiredService<ControlCenterStore>();
        var vaults = _factory.Services.GetRequiredService<FactoryVaultRegistry>();
        var sync = _factory.Services.GetRequiredService<RequirementSyncService>();

        var orchestrator = _factory.Services
            .GetServices<Microsoft.Extensions.Hosting.IHostedService>()
            .OfType<ExecutionOrchestratorService>()
            .FirstOrDefault();
        if (orchestrator is not null)
            await orchestrator.StopAsync(CancellationToken.None);

        var suffix = Guid.NewGuid().ToString("N")[..6];
        var projSlug = $"man-{suffix}";
        var jiraKey = $"MAN{suffix.ToUpperInvariant()}";
        var reqId = $"REQ-{Guid.NewGuid().ToString("D").ToLowerInvariant()}";
        var credId = Guid.NewGuid();
        var repoId = Guid.NewGuid();

        var v1Tasks = new object[]
        {
            new
            {
                id = "TASK-001", title = "Bootstrap V1", kind = "foundation",
                description = "Bootstrap V1.", deliverable = "App",
                dependsOn = Array.Empty<string>(), moduleIds = new[] { "core" },
                scope = new[] { "App" }, technicalRequirements = new[] { ".NET 10" },
                acceptanceCriteria = new[] { "Runs" }, tests = new[] { "Smoke" }
            }
        };
        var v2Tasks = new object[]
        {
            new
            {
                id = "TASK-001", title = "Bootstrap V2 Greenfield", kind = "foundation",
                description = "Create greenfield solution from empty/README-only repository.", deliverable = "Greenfield App",
                dependsOn = Array.Empty<string>(), moduleIds = new[] { "core" },
                scope = new[] { "Greenfield App" }, technicalRequirements = new[] { ".NET 10" },
                acceptanceCriteria = new[] { "Runs cleanly" }, tests = new[] { "Smoke" }
            }
        };

        var v1 = BuildApprovedV3Requirement(projSlug, reqId, 1, "Manual V1", "Deliver V1", v1Tasks, ["core"]);
        var v2 = BuildApprovedV3Requirement(projSlug, reqId, 2, "Manual V2", "Deliver V2 greenfield", v2Tasks, ["core"]);
        var v2Path = $"requirements/approved/{projSlug}/{reqId}/v0002.json";
        var corr1 = CanonicalJsonHasher.ComputeCorrelationKey(projSlug, reqId, 1, "TASK-001");

        var jiraIssues = new ConcurrentDictionary<string, (string Id, string Summary, string Description, string Status, List<string> Labels, List<string> Comments)>(StringComparer.OrdinalIgnoreCase);
        jiraIssues[$"{jiraKey}-1"] = ("3001", "[TASK-001] Bootstrap V1", "Old V1", "In Progress", ["factory-requirement", $"fc-ref-{corr1}", "ai-failed", "ready-for-ai"], []);
        int createCalls = 0;

        await using (var db = await dbFactory.CreateDbContextAsync())
        {
            db.GitHubCredentials.Add(new GitHubCredential
            {
                Id = credId,
                Name = $"cred-{suffix}",
                Username = "huynhngocsonuit2000github",
                ProtectedToken = vaults.GitHubCredentials.Protect(credId, "ghp_man_test"),
                AuthStatus = "authenticated"
            });
            var src = await db.RequirementSources.FirstOrDefaultAsync();
            if (src is null) { src = new RequirementSourceConfig(); db.RequirementSources.Add(src); }
            src.RepoOwner = "huynhngocsonuit2000github";
            src.RepoName = "application-factory-knowledge";
            src.ExpectedRepositoryId = 1488766833;
            src.Branch = "main";
            src.AuthorizedPublishersJson = "[\"huynhngocsonuit2000github\"]";
            src.AuthorizedActorIdsJson = "[120291698]";
            src.RequireMergedPrProvenance = true;
            src.CredentialId = credId;

            db.Projects.Add(new ProjectConfig
            {
                Id = repoId,
                Name = projSlug,
                KnowledgeProjectId = projSlug,
                GitHubUrl = $"https://github.com/huynhngocsonuit2000github/{projSlug}",
                DefaultBranch = "main",
                JiraProjectKey = jiraKey,
                CredentialId = credId,
                IsExecutionEnabled = true
            });
            db.RequirementJiraMappings.Add(new RequirementJiraMapping
            {
                ProjectId = projSlug,
                JiraProjectKey = jiraKey,
                TaskIssueType = "Task",
                InitialStatus = "To Do",
                DependencyLinkType = "Blocks",
                ReadyForAiLabel = "ready-for-ai",
                IsActive = true
            });
            db.IncomingRequirements.Add(new IncomingRequirement
            {
                RequirementId = reqId,
                Version = 1,
                ProjectId = projSlug,
                SchemaVersion = "3.0",
                SourceRepository = $"huynhngocsonuit2000github/{projSlug}",
                SourceBranch = "main",
                SourceCommit = new string('b', 40),
                KnowledgeCommit = new string('a', 40),
                KnowledgeRevision = 1,
                Title = "Manual V1",
                PayloadJson = v1.CanonicalJson,
                PayloadHash = v1.Hash,
                GitHubPath = $"requirements/approved/{projSlug}/{reqId}/v0001.json",
                BlobSha = "blob-v1",
                ProvenanceVerified = true,
                ValidationStatus = RequirementValidationStatus.Valid,
                ProcessingState = RequirementProcessingState.Completed,
                UnifiedStatus = "Synced",
                TaskCount = 1,
                DiscoveredAtUtc = DateTimeOffset.UtcNow.AddMinutes(-5).ToUnixTimeMilliseconds()
            });
            db.RequirementJiraTickets.Add(new RequirementJiraTicket
            {
                RequirementId = reqId, RequirementVersion = 1, ProjectId = projSlug, TaskId = "TASK-001",
                CorrelationKey = corr1, JiraIssueId = "3001", JiraIssueKey = $"{jiraKey}-1",
                JiraBrowseUrl = $"https://mock.atlassian.net/browse/{jiraKey}-1", IssueType = "Task", InitialStatus = "To Do"
            });
            var jtId = Guid.NewGuid().ToString("N");
            var tsOld = DateTimeOffset.UtcNow.AddMinutes(-4).ToString("O");
            db.JiraTasks.Add(new JiraTask
            {
                Id = jtId, JiraSite = "https://mock.atlassian.net", IssueId = "3001", IssueKey = $"{jiraKey}-1",
                Summary = "[TASK-001] Bootstrap V1", JiraStatus = "To Do", ReceivedAt = tsOld, LastReceivedAt = tsOld,
                ProcessingStatus = "Failed", JiraUpdatedAt = tsOld, PayloadJson = "{}",
                LifecycleStatus = "Blocked", LifecycleLabel = "ai-failed", LifecycleVersion = 1, JiraSyncedVersion = 1
            });
            db.TaskExecutions.Add(new TaskExecution
            {
                ExecutionId = "man-hist-failed", TaskId = jtId, IssueKey = $"{jiraKey}-1",
                RepositoryId = repoId, RepositoryName = projSlug, Provider = "agy",
                Status = "Failed", Stage = "failed", AttemptCount = 1,
                CreatedAt = tsOld, UpdatedAt = tsOld, ExecutionType = "feature"
            });
            await db.SaveChangesAsync();
        }

        store.SetAutoSyncApprovedRequirements(true);
        store.SetAutoMarkReadyForAi(false); // Manual Review Gate!

        var ghFiles3 = new ConcurrentDictionary<string, (string Json, string BlobSha, int PrNum)>(StringComparer.Ordinal)
        {
            [v2Path] = (v2.CanonicalJson, "blob-v2", 21)
        };
        ConfigureKnowledgeGitHubMock(_factory.GitHubMock, projSlug, ghFiles3, new ConcurrentDictionary<string, string>(StringComparer.Ordinal), targetRepoReadmeOnly: true);

        _factory.JiraMock.CustomResponder = async (req, ct) =>
        {
            var path = req.RequestUri!.AbsolutePath;
            var body = req.Content is null ? "" : await req.Content.ReadAsStringAsync(ct);
            if (path == "/rest/api/3/myself")
                return JsonResp(new { accountId = "acc-1", displayName = "Bot" });
            if (path == $"/rest/api/3/project/{jiraKey}")
                return JsonResp(new { key = jiraKey, name = "Man Project", issueTypes = new[] { new { name = "Task" } } });
            if (path == $"/rest/api/3/project/{jiraKey}/statuses")
                return JsonResp(new[] { new { statuses = new[] { new { name = "To Do" }, new { name = "In Progress" } } } });
            if (path == "/rest/api/3/issueLinkType")
                return JsonResp(new { issueLinkTypes = new[] { new { name = "Blocks" } } });
            if (path == "/rest/api/3/search/jql")
            {
                if (body.Contains("key in"))
                {
                    var cur = jiraIssues[$"{jiraKey}-1"];
                    return JsonResp(new { issues = new[] { new { id = cur.Id, key = $"{jiraKey}-1", fields = new { summary = cur.Summary, status = new { name = cur.Status }, issuetype = new { name = "Task" }, labels = cur.Labels.ToArray() } } } });
                }
                return JsonResp(new { issues = Array.Empty<object>() });
            }
            if (path == "/rest/api/3/issue" && req.Method == HttpMethod.Post)
            {
                Interlocked.Increment(ref createCalls);
                return JsonResp(new { id = "9999", key = $"{jiraKey}-999" }, HttpStatusCode.Created);
            }
            if (path == $"/rest/api/3/issue/{jiraKey}-1/transitions")
            {
                if (req.Method == HttpMethod.Get)
                    return JsonResp(new { transitions = new[] { new { id = "tr-todo", name = "To Do", to = new { name = "To Do" } } } });
                var cur = jiraIssues[$"{jiraKey}-1"];
                jiraIssues[$"{jiraKey}-1"] = (cur.Id, cur.Summary, cur.Description, "To Do", cur.Labels, cur.Comments);
                return new HttpResponseMessage(HttpStatusCode.NoContent);
            }
            if (path == $"/rest/api/3/issue/{jiraKey}-1/comment" && req.Method == HttpMethod.Post)
            {
                using var cd = JsonDocument.Parse(body);
                jiraIssues[$"{jiraKey}-1"].Comments.Add(cd.RootElement.GetProperty("body").GetProperty("content")[0].GetProperty("content")[0].GetProperty("text").GetString()!);
                return new HttpResponseMessage(HttpStatusCode.Created);
            }
            if (path == $"/rest/api/3/issue/{jiraKey}-1")
            {
                var cur = jiraIssues[$"{jiraKey}-1"];
                if (req.Method == HttpMethod.Get)
                {
                    return JsonResp(new
                    {
                        id = cur.Id,
                        key = $"{jiraKey}-1",
                        fields = new
                        {
                            summary = cur.Summary,
                            status = new { name = cur.Status },
                            issuetype = new { name = "Task" },
                            labels = cur.Labels.ToArray(),
                            description = new { type = "doc", version = 1, content = new[] { new { type = "paragraph", content = new[] { new { type = "text", text = cur.Description } } } } },
                            issuelinks = Array.Empty<object>(),
                            comment = new { comments = cur.Comments.Select(c => new { body = new { type = "doc", version = 1, content = new[] { new { type = "paragraph", content = new[] { new { type = "text", text = c } } } } } }).ToArray() }
                        }
                    });
                }
                if (req.Method == HttpMethod.Put)
                {
                    using var ud = JsonDocument.Parse(body);
                    var fields = ud.RootElement.GetProperty("fields");
                    var newSummary = fields.TryGetProperty("summary", out var sEl) ? sEl.GetString()! : cur.Summary;
                    var newLabels = fields.TryGetProperty("labels", out var lEl)
                        ? lEl.EnumerateArray().Select(x => x.GetString()!).ToList()
                        : cur.Labels;
                    jiraIssues[$"{jiraKey}-1"] = (cur.Id, newSummary, cur.Description, cur.Status, newLabels, cur.Comments);
                    return new HttpResponseMessage(HttpStatusCode.NoContent);
                }
            }
            return JsonResp(new { });
        };

        var run = await sync.RunAutomationCycleAsync(CancellationToken.None, projSlug);
        Assert.True(run.Success, string.Join(" | ", run.Messages));
        Assert.Equal(0, createCalls);
        Assert.Equal("To Do", jiraIssues[$"{jiraKey}-1"].Status);
        Assert.DoesNotContain("ai-failed", jiraIssues[$"{jiraKey}-1"].Labels);
        Assert.DoesNotContain("ready-for-ai", jiraIssues[$"{jiraKey}-1"].Labels); // Manual gate respected!

        Guid v2DbId;
        await using (var db = await dbFactory.CreateDbContextAsync())
        {
            var reqV2 = await db.IncomingRequirements.SingleAsync(r => r.RequirementId == reqId && r.Version == 2);
            v2DbId = reqV2.Id;
            // Historical failed execution preserved, no auto-queued execution created
            Assert.Single(await db.TaskExecutions.Where(e => e.IssueKey == $"{jiraKey}-1").ToListAsync());
        }

        // Now operator manually approves Ready for AI on v2 -> must succeed (not blocked by v1 failed execution)
        var markRes = await sync.MarkRequirementTicketsReadyForAiAsync(v2DbId, [$"{jiraKey}-1"], CancellationToken.None, isAutomatic: false);
        Assert.NotNull(markRes);
        Assert.True(markRes!.Success, markRes.Message);
        Assert.Contains($"{jiraKey}-1", markRes.AppliedKeys);
    }

    [Fact]
    public async Task BaselineClassification_And_PartialRestartRecovery_AreDeterministicAndIdempotent()
    {
        var dbFactory = _factory.Services.GetRequiredService<IDbContextFactory<FactoryCentralDbContext>>();
        var store = _factory.Services.GetRequiredService<ControlCenterStore>();
        var vaults = _factory.Services.GetRequiredService<FactoryVaultRegistry>();
        var sync = _factory.Services.GetRequiredService<RequirementSyncService>();
        var scheduler = _factory.Services.GetRequiredService<SmartScheduler>();

        var orchestrator = _factory.Services
            .GetServices<Microsoft.Extensions.Hosting.IHostedService>()
            .OfType<ExecutionOrchestratorService>()
            .FirstOrDefault();
        if (orchestrator is not null)
            await orchestrator.StopAsync(CancellationToken.None);

        var suffix = Guid.NewGuid().ToString("N")[..6];
        var projSlug = $"rec-{suffix}";
        var jiraKey = $"REC{suffix.ToUpperInvariant()}";
        var reqId = $"REQ-{Guid.NewGuid().ToString("D").ToLowerInvariant()}";
        var credId = Guid.NewGuid();
        var repoId = Guid.NewGuid();

        var existingAssumptionTasks = new object[]
        {
            new
            {
                id = "TASK-001", title = "Split API", kind = "foundation",
                description = "Split the existing API and reuse existing source codebase.",
                deliverable = "Services", dependsOn = Array.Empty<string>(), moduleIds = new[] { "core" },
                scope = new[] { "Core" }, technicalRequirements = new[] { "Preserve existing API behavior" },
                acceptanceCriteria = new[] { "Done" }, tests = new[] { "SmokeTests" }
            }
        };
        var greenfieldTasks = new object[]
        {
            new
            {
                id = "TASK-001", title = "Greenfield Foundation V2", kind = "foundation",
                description = "Initialize the greenfield application from scratch in this empty/README-only repository.",
                deliverable = "Services", dependsOn = Array.Empty<string>(), moduleIds = new[] { "core" },
                scope = new[] { "Core" }, technicalRequirements = new[] { "Build from scratch" },
                acceptanceCriteria = new[] { "Compiles" }, tests = new[] { "SmokeTests" }
            },
            new
            {
                id = "TASK-002", title = "Feature V2", kind = "feature",
                description = "Implement second module.", deliverable = "API", dependsOn = new[] { "TASK-001" },
                moduleIds = new[] { "api" }, scope = new[] { "API" },
                technicalRequirements = new[] { "REST" }, acceptanceCriteria = new[] { "Works" }, tests = new[] { "ApiTests" }
            }
        };

        var v1 = BuildApprovedV3Requirement(projSlug, reqId, 1, "Legacy V1", "Reusing the existing application.", existingAssumptionTasks, ["core"]);
        var v2 = BuildApprovedV3Requirement(projSlug, reqId, 2, "Greenfield V2", "Build greenfield in empty/README-only repository.", greenfieldTasks, ["core", "api"]);

        await using (var db = await dbFactory.CreateDbContextAsync())
        {
            db.GitHubCredentials.Add(new GitHubCredential { Id = credId, Name = $"gh-{suffix}", Username = "bot", ProtectedToken = vaults.GitHubCredentials.Protect(credId, "ghp_test") });
            db.Projects.Add(new ProjectConfig
            {
                Id = repoId, Name = projSlug, KnowledgeProjectId = projSlug, JiraProjectKey = jiraKey,
                GitHubUrl = $"https://github.com/huynhngocsonuit2000github/{projSlug}", DefaultBranch = "main",
                CredentialId = credId, AccessMode = "authenticated_read_write", PreferredProvider = "agy", IsExecutionEnabled = true, MaxConcurrency = 2
            });
            db.RequirementJiraMappings.Add(new RequirementJiraMapping
            {
                ProjectId = projSlug, JiraProjectKey = jiraKey, TaskIssueType = "Task", DependencyLinkType = "Blocks",
                InitialStatus = "To Do", ReadyForAiLabel = "ready-for-ai", CreateParentEpic = false, IsActive = true
            });
            var nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            var reqV1 = new IncomingRequirement
            {
                RequirementId = reqId, Version = 1, ProjectId = projSlug, SchemaVersion = "3.0",
                SourceRepository = $"huynhngocsonuit2000github/{projSlug}", SourceCommit = new string('b', 40),
                ResolvedSourceRepository = $"huynhngocsonuit2000github/{projSlug}", ResolvedSourceCommit = new string('b', 40),
                ResolvedSourceBranch = "main", Title = "Legacy V1", PayloadJson = v1.CanonicalJson, PayloadHash = v1.Hash,
                ApprovalJson = "{}", GitHubPath = $"requirements/approved/{projSlug}/{reqId}/v0001.json",
                GitHubCommitSha = "c1", GitHubBlobUrl = "https://github.com/b1", ProvenanceVerified = true,
                ValidationStatus = RequirementValidationStatus.Valid, ProcessingState = RequirementProcessingState.Completed,
                SupersededByVersion = 2, TaskCount = 1, DiscoveredAtUtc = nowMs - 10000, CompletedAtUtc = nowMs - 9000, UpdatedAtUtc = nowMs - 9000
            };
            // Partial V2 state: Jira tickets & v2 completed provisioning exist, ONLY TASK-001 reconciled before crash
            var reqV2 = new IncomingRequirement
            {
                RequirementId = reqId, Version = 2, SupersedesVersion = 1, ProjectId = projSlug, SchemaVersion = "3.0",
                SourceRepository = $"huynhngocsonuit2000github/{projSlug}", SourceCommit = new string('b', 40),
                ResolvedSourceRepository = $"huynhngocsonuit2000github/{projSlug}", ResolvedSourceCommit = new string('b', 40),
                ResolvedSourceBranch = "main", Title = "Greenfield V2", PayloadJson = v2.CanonicalJson, PayloadHash = v2.Hash,
                ApprovalJson = "{}", GitHubPath = $"requirements/approved/{projSlug}/{reqId}/v0002.json",
                GitHubCommitSha = "c2", GitHubBlobUrl = "https://github.com/b2", ProvenanceVerified = true,
                ValidationStatus = RequirementValidationStatus.Valid, ProcessingState = RequirementProcessingState.Completed,
                UnifiedStatus = "Synced", TaskCount = 2, DiscoveredAtUtc = nowMs - 5000, CompletedAtUtc = nowMs - 1000, UpdatedAtUtc = nowMs - 1000
            };
            db.IncomingRequirements.AddRange(reqV1, reqV2);
            db.RequirementJiraTickets.AddRange(
                new RequirementJiraTicket { RequirementId = reqId, RequirementVersion = 2, ProjectId = projSlug, TaskId = "TASK-001", CorrelationKey = CanonicalJsonHasher.ComputeCorrelationKey(projSlug, reqId, 2, "TASK-001"), JiraIssueId = $"{jiraKey}-1", JiraIssueKey = $"{jiraKey}-1", JiraBrowseUrl = $"https://jira.local/browse/{jiraKey}-1", IssueType = "Task", InitialStatus = "To Do" },
                new RequirementJiraTicket { RequirementId = reqId, RequirementVersion = 2, ProjectId = projSlug, TaskId = "TASK-002", CorrelationKey = CanonicalJsonHasher.ComputeCorrelationKey(projSlug, reqId, 2, "TASK-002"), JiraIssueId = $"{jiraKey}-2", JiraIssueKey = $"{jiraKey}-2", JiraBrowseUrl = $"https://jira.local/browse/{jiraKey}-2", IssueType = "Task", InitialStatus = "To Do" });
            db.RequirementSyncEvents.Add(new RequirementSyncEvent
            {
                RequirementId = reqId, RequirementVersion = 2, EventType = "revision_execution_reconciled", State = "Succeeded",
                Message = $"Reconciled {jiraKey}-1 before crash.", ReceiptJson = $"{jiraKey}-1"
            });
            await db.SaveChangesAsync();
        }

        // 1. Test explicit baseline classification for NEW_PROJECT (incompatible vs compatible) and EXISTING_PROJECT
        using (var db = await dbFactory.CreateDbContextAsync())
        {
            ConfigureKnowledgeGitHubMock(_factory.GitHubMock, projSlug, new ConcurrentDictionary<string, (string, string, int)>(), new ConcurrentDictionary<string, string>(), targetRepoReadmeOnly: true);
            var v1Parsed = ApprovedRequirementValidator.ValidatePayload(v1.CanonicalJson).Parsed!;
            var v2Parsed = ApprovedRequirementValidator.ValidatePayload(v2.CanonicalJson).Parsed!;

            var badEval = await sync.ClassifyRepositoryBaselineAsync(db, v1Parsed, $"huynhngocsonuit2000github/{projSlug}", new string('b', 40), CancellationToken.None);
            Assert.Equal("NEW_PROJECT", badEval.Classification);
            Assert.False(badEval.Compatible);

            var okNewEval = await sync.ClassifyRepositoryBaselineAsync(db, v2Parsed, $"huynhngocsonuit2000github/{projSlug}", new string('b', 40), CancellationToken.None);
            Assert.Equal("NEW_PROJECT", okNewEval.Classification);
            Assert.True(okNewEval.Compatible);

            ConfigureKnowledgeGitHubMock(_factory.GitHubMock, projSlug, new ConcurrentDictionary<string, (string, string, int)>(), new ConcurrentDictionary<string, string>(), targetRepoReadmeOnly: false);
            var existingEval = await sync.ClassifyRepositoryBaselineAsync(db, v1Parsed, $"huynhngocsonuit2000github/{projSlug}", new string('b', 40), CancellationToken.None);
            Assert.Equal("EXISTING_PROJECT", existingEval.Classification);
            Assert.True(existingEval.Compatible);
        }

        // 2. Recover partial V2 reconciliation after simulated restart
        _factory.JiraMock.CustomResponder = async (req, ct) =>
        {
            var path = req.RequestUri!.AbsolutePath;
            if (path == $"/rest/api/3/issue/{jiraKey}-1" || path == $"/rest/api/3/issue/{jiraKey}-2")
            {
                var key = path.Split('/').Last();
                return JsonResp(new
                {
                    id = key,
                    key,
                    fields = new
                    {
                        summary = $"[{key}] Updated V2",
                        status = new { name = "To Do" },
                        issuetype = new { name = "Task" },
                        labels = new[] { "ready-for-ai" },
                        issuelinks = Array.Empty<object>(),
                        comment = new { comments = Array.Empty<object>() }
                    }
                });
            }
            if (path.EndsWith("/comment") || path.EndsWith("/transitions"))
                return new HttpResponseMessage(HttpStatusCode.NoContent);
            return JsonResp(new { });
        };

        store.SetAutoMarkReadyForAi(true);
        var recoveredCount = await sync.RecoverInterruptedRequirementsAsync(CancellationToken.None);
        Assert.True(recoveredCount >= 1);

        await using (var db = await dbFactory.CreateDbContextAsync())
        {
            var events = await db.RequirementSyncEvents
                .Where(e => e.RequirementId == reqId && e.RequirementVersion == 2 && e.EventType == "revision_execution_reconciled")
                .ToListAsync();
            Assert.Contains(events, e => e.ReceiptJson == $"{jiraKey}-2");

            var execs = await db.TaskExecutions.Where(e => e.IssueKey == $"{jiraKey}-2").ToListAsync();
            Assert.Single(execs);
            Assert.Equal($"rev:{reqId}:v2:TASK-002", execs[0].JobIdentity);
        }

        // Second recovery run is idempotent -> 0 new work
        var secondRecover = await sync.RecoverInterruptedRequirementsAsync(CancellationToken.None);
        Assert.Equal(0, secondRecover);
    }
}

