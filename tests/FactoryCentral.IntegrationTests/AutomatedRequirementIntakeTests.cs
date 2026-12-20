using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using FactoryCentral.Application.Contracts;
using FactoryCentral.Domain.ControlCenter;
using FactoryCentral.Domain.Execution;
using FactoryCentral.Domain.Requirements;
using FactoryCentral.Domain.Workers;
using FactoryCentral.Infrastructure.ControlCenter;
using FactoryCentral.Infrastructure.Execution;
using FactoryCentral.Infrastructure.Jira;
using FactoryCentral.Infrastructure.Knowledge;
using FactoryCentral.Infrastructure.Persistence;
using FactoryCentral.Infrastructure.Requirements;
using FactoryCentral.Infrastructure.Security;
using FactoryCentral.Infrastructure.Workers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace FactoryCentral.IntegrationTests;

public class AutomatedRequirementIntakeTests : IClassFixture<FactoryWebApplicationFactory>
{
    private readonly FactoryWebApplicationFactory _factory;

    public AutomatedRequirementIntakeTests(FactoryWebApplicationFactory factory)
    {
        _factory = factory;
    }

    private static (string ReqId, string CanonicalJson, byte[] Bytes, string Hash) BuildApprovedV3Requirement(
        string projectId,
        string title,
        string? reqIdOverride = null,
        string status = "approved",
        bool tamperHash = false)
    {
        var reqId = reqIdOverride ?? $"REQ-{Guid.NewGuid().ToString("D").ToLowerInvariant()}";
        var tasks = new[]
        {
            new
            {
                id = "TASK-001",
                title = "Core Data Model",
                kind = "foundation",
                description = "Add domain model and persistence",
                deliverable = "Domain model",
                dependsOn = Array.Empty<string>(),
                moduleIds = new[] { "core-domain" },
                scope = new[] { "Domain model" },
                technicalRequirements = new[] { "EF Core entity" },
                acceptanceCriteria = new[] { "Model persists cleanly" },
                tests = new[] { "DomainUnitTests" }
            },
            new
            {
                id = "TASK-002",
                title = "REST Endpoint",
                kind = "feature",
                description = "Expose REST endpoint using domain model",
                deliverable = "REST endpoint",
                dependsOn = new[] { "TASK-001" },
                moduleIds = new[] { "api-surface" },
                scope = new[] { "HTTP endpoint" },
                technicalRequirements = new[] { "Minimal API endpoint" },
                acceptanceCriteria = new[] { "Endpoint returns 200 OK" },
                tests = new[] { "ApiIntegrationTests" }
            }
        };

        var obj = new Dictionary<string, object?>
        {
            ["schemaVersion"] = "3.0",
            ["id"] = reqId,
            ["version"] = 1,
            ["supersedes"] = null,
            ["projectId"] = projectId,
            ["projectName"] = projectId,
            ["knowledgeCommit"] = new string('a', 40),
            ["knowledgeRevision"] = 1,
            ["title"] = title,
            ["objective"] = $"Deliver {title}",
            ["scope"] = new[] { "Core workflow" },
            ["outOfScope"] = new[] { "Unrelated features" },
            ["functionalRequirements"] = new[] { "FR-01: Automated requirement intake" },
            ["technicalRequirements"] = new[] { "Deterministic validation and clean APIs" },
            ["impactedModules"] = new[] { "core-domain", "api-surface" },
            ["newModules"] = new[] { "core-domain", "api-surface" },
            ["acceptanceCriteria"] = new[] { "All automated checks pass" },
            ["testingRequirements"] = new[] { "Unit and integration tests pass" },
            ["tasks"] = tasks
        };

        var hash = CanonicalJsonHasher.ComputePayloadHash(JsonSerializer.Serialize(obj));
        if (tamperHash)
            hash = new string('f', 64);

        obj["status"] = status;
        obj["payloadHash"] = hash;
        obj["approval"] = new Dictionary<string, object?>
        {
            ["method"] = "chatgpt-explicit",
            ["approvedAt"] = "2026-12-13T12:00:00Z",
            ["statement"] = CanonicalJsonHasher.BuildApprovalStatement(reqId, 1, hash),
            ["approvedPayloadHash"] = hash
        };

        var canonical = CanonicalJsonHasher.CanonicalizeFull(JsonSerializer.Serialize(obj)) + "\n";
        return (reqId, canonical, Encoding.UTF8.GetBytes(canonical), hash);
    }

    private async Task<HttpClient> CreateAuthenticatedClientAsync()
    {
        var client = _factory.CreateClient(new Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactoryClientOptions { HandleCookies = true });
        var sess0 = await client.GetFromJsonAsync<JsonElement>("/api/v1/session");
        if (sess0.GetProperty("setupRequired").GetBoolean())
            await client.PostAsJsonAsync("/api/v1/session/setup", new { username = "admin", password = "StrongPassword123!" });
        else if (!sess0.TryGetProperty("authenticated", out var authEl) || !authEl.GetBoolean())
            await client.PostAsJsonAsync("/api/v1/session/login", new { username = "admin", password = "StrongPassword123!" });

        var sess1 = await client.GetAsync("/api/v1/session");
        var xsrf = sess1.Headers.GetValues("Set-Cookie").First(s => s.StartsWith("XSRF-TOKEN="));
        client.DefaultRequestHeaders.Add("X-XSRF-TOKEN", Uri.UnescapeDataString(xsrf.Split(';')[0]["XSRF-TOKEN=".Length..]));
        return client;
    }

    private static HttpResponseMessage JsonResp(object obj, HttpStatusCode code = HttpStatusCode.OK) =>
        new(code) { Content = new StringContent(JsonSerializer.Serialize(obj), Encoding.UTF8, "application/json") };

    [Fact]
    public async Task AllFourAutomationCombinations_EndToEnd_Intake_Dependencies_WorkerDispatch_Recovery_And_AtlasSync()
    {
        var dbFactory = _factory.Services.GetRequiredService<IDbContextFactory<FactoryCentralDbContext>>();
        var store = _factory.Services.GetRequiredService<ControlCenterStore>();
        var vaults = _factory.Services.GetRequiredService<FactoryVaultRegistry>();
        var sync = _factory.Services.GetRequiredService<RequirementSyncService>();
        var poller = _factory.Services.GetRequiredService<JiraTaskPollingService>();
        var scheduler = _factory.Services.GetRequiredService<SmartScheduler>();
        var feedback = _factory.Services.GetRequiredService<KnowledgeFeedbackService>();

        // The cycle, polling and feedback services are driven explicitly by this integration
        // test; stop their scheduled loops so crash recovery and log assertions cannot race.
        await sync.StopAsync(CancellationToken.None);
        await poller.StopAsync(CancellationToken.None);
        await feedback.StopAsync(CancellationToken.None);

        // Stop background ExecutionOrchestratorService in this test host so it doesn't race or
        // invalidate the synthetic worker's SshStatus by probing mock 127.0.0.1:2222 over real SSH.
        var orchestrator = _factory.Services
            .GetServices<Microsoft.Extensions.Hosting.IHostedService>()
            .OfType<ExecutionOrchestratorService>()
            .FirstOrDefault();
        if (orchestrator is not null)
            await orchestrator.StopAsync(CancellationToken.None);

        using var client = await CreateAuthenticatedClientAsync();

        // 0. Verify defaults are disabled without needing restart
        var initSettings = await client.GetFromJsonAsync<JsonElement>("/api/v2/settings");
        var initGeneral = initSettings.GetProperty("general");
        Assert.False(initGeneral.GetProperty("autoSyncApprovedRequirements").GetBoolean());
        Assert.False(initGeneral.GetProperty("autoMarkReadyForAi").GetBoolean());
        Assert.Equal("Manual Workflow", initGeneral.GetProperty("automationMode").GetString());

        var suffix = Guid.NewGuid().ToString("N")[..6];
        var projSlug = $"auto-{suffix}";
        var jiraKey = $"AUT{suffix.ToUpperInvariant()}";
        var unmappedProjSlug = $"unmapped-{suffix}";
        var credId = Guid.NewGuid();
        var repoId = Guid.NewGuid();
        var workerId = Guid.NewGuid();
        var unauthorizedWorkerId = Guid.NewGuid();

        var reqCombo1 = BuildApprovedV3Requirement(projSlug, "Combo 1 Manual");
        var reqCombo2 = BuildApprovedV3Requirement(projSlug, "Combo 2 AutoSync Only");
        var reqCombo3 = BuildApprovedV3Requirement(projSlug, "Combo 3 ManualSync AutoReady");
        var reqCombo4 = BuildApprovedV3Requirement(projSlug, "Combo 4 Full Auto E2E");
        var reqPartial = BuildApprovedV3Requirement(projSlug, "Partial Failure Recovery");
        var reqInvalidHash = BuildApprovedV3Requirement(projSlug, "Tampered Invalid Req", tamperHash: true);
        var reqDraft = BuildApprovedV3Requirement(projSlug, "Unapproved Draft Req", status: "draft");
        var reqUnmapped = BuildApprovedV3Requirement(unmappedProjSlug, "Missing Mapping Req");

        // Maintain mock GitHub files published over time (simulating ChatGPT -> Approve & Publish PR merges)
        var ghFiles = new ConcurrentDictionary<string, (string Json, string BlobSha, int PrNum)>(StringComparer.Ordinal);
        const string initialKnowledgeJson = """{"schemaVersion":1,"publication":"public-reviewed-projection","revision":1,"projects":[],"diagrams":[],"sections":[{"id":"overview","label":"Overview"}],"history":[{"revision":1,"title":"Init","description":"Init","source":"0000000000000000000000000000000000000000"}],"protocol":[]}""";
        var committedAtlasFiles = new ConcurrentDictionary<string, string>(StringComparer.Ordinal)
        {
            ["docs/knowledge.json"] = initialKnowledgeJson,
            ["PROJECTS.json"] = """{"schemaVersion":"1.0","visibility":"public-projection","executionEnabled":false,"projects":[]}""",
            ["schemas/jira-sync.v1.2.schema.json"] = "{}"
        };
        var blobStore = new ConcurrentDictionary<string, string>(StringComparer.Ordinal);
        string atlasMainHead = new string('a', 40);
        int atlasPrSeq = 100;
        bool task1MergedOnGitHub = false;
        bool task2MergedOnGitHub = false;

        void PublishToMockGitHub((string ReqId, string CanonicalJson, byte[] Bytes, string Hash) r, string path, int prNum)
        {
            ghFiles[path] = (r.CanonicalJson, $"blob-{r.ReqId[..12]}", prNum);
        }

        // Start with historical completed requirement + Combo 1 requirement + invalid/draft/unmapped requirements
        var reqHistorical = BuildApprovedV3Requirement(projSlug, "Historical Completed Req");
        var histPath = $"requirements/approved/{projSlug}/{reqHistorical.ReqId}/v0001.json";
        PublishToMockGitHub(reqHistorical, histPath, 1);

        var path1 = $"requirements/approved/{projSlug}/{reqCombo1.ReqId}/v0001.json";
        var pathInvalid = $"requirements/approved/{projSlug}/{reqInvalidHash.ReqId}/v0001.json";
        var pathDraft = $"requirements/drafts/{projSlug}/{reqDraft.ReqId}/v0001.json";
        var pathUnmapped = $"requirements/approved/{unmappedProjSlug}/{reqUnmapped.ReqId}/v0001.json";
        PublishToMockGitHub(reqCombo1, path1, 2);
        PublishToMockGitHub(reqInvalidHash, pathInvalid, 3);
        PublishToMockGitHub(reqDraft, pathDraft, 4);
        PublishToMockGitHub(reqUnmapped, pathUnmapped, 5);

        await using (var db = await dbFactory.CreateDbContextAsync())
        {
            db.GitHubCredentials.Add(new GitHubCredential
            {
                Id = credId,
                Name = $"auto-cred-{suffix}",
                Username = "huynhngocsonuit2000github",
                ProtectedToken = vaults.GitHubCredentials.Protect(credId, "ghp_auto_test_token"),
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
                GitHubUrl = $"https://github.com/huynhngocsonuit2000github/{projSlug}.git",
                DefaultBranch = "main",
                JiraProjectKey = jiraKey,
                CredentialId = credId,
                AccessMode = "authenticated_read_write",
                PreferredProvider = "codex",
                MaxConcurrency = 2,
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
                CreateParentEpic = false,
                IsActive = true
            });

            db.ProjectOnboardingCheckpoints.Add(new ProjectOnboardingCheckpoint
            {
                ProjectId = projSlug,
                LocalProjectConfigId = repoId,
                GitHubOwner = "huynhngocsonuit2000github",
                GitHubRepo = projSlug,
                GitHubVisibility = "public",
                GitHubBranch = "main",
                GitHubHeadSha = new string('1', 40),
                GitHubVerified = true,
                JiraBaseUrl = "https://mock-tenant.atlassian.net",
                JiraProjectName = projSlug,
                JiraProjectKey = jiraKey,
                JiraVerified = true,
                AllowPublicStatusDisclosure = true,
                AllowPublicSourceUrl = true,
                AllowPublicJiraUrl = true,
                State = "Completed"
            });

            // Authorized running & authenticated worker pinned to projSlug, plus an unauthorized paused worker
            db.Workers.AddRange(
                new Worker
                {
                    Id = workerId,
                    DisplayName = $"worker-auth-{suffix}",
                    Provider = "codex",
                    RuntimeState = RuntimeState.Running,
                    DesiredRuntime = DesiredRuntime.Running,
                    AuthState = AuthState.Authenticated
                },
                new Worker
                {
                    Id = unauthorizedWorkerId,
                    DisplayName = $"worker-paused-{suffix}",
                    Provider = "codex",
                    RuntimeState = RuntimeState.Running,
                    DesiredRuntime = DesiredRuntime.Running,
                    AuthState = AuthState.Authenticated
                });

            db.WorkerPool.AddRange(
                new WorkerPoolEntry
                {
                    WorkerId = workerId,
                    DisplayName = $"worker-auth-{suffix}",
                    Host = "127.0.0.1",
                    Port = 2222,
                    Username = "worker",
                    WorkspaceRoot = "/workspace",
                    HostFingerprint = "SHA256:auth",
                    ProtectedPrivateKey = "dummy-key",
                    SshStatus = "connected",
                    SchedulingEnabled = true,
                    Priority = 10,
                    AiSelectionJson = JsonSerializer.Serialize(new WorkerAiSelection("codex"), FactoryJson.Options)
                },
                new WorkerPoolEntry
                {
                    WorkerId = unauthorizedWorkerId,
                    DisplayName = $"worker-paused-{suffix}",
                    Host = "127.0.0.1",
                    Port = 2223,
                    Username = "worker",
                    WorkspaceRoot = "/workspace",
                    HostFingerprint = "SHA256:paused",
                    ProtectedPrivateKey = "dummy-key",
                    SshStatus = "connected",
                    SchedulingEnabled = false,
                    IsPaused = true,
                    PausedReason = "Unauthorized for testing",
                    Priority = 1,
                    AiSelectionJson = JsonSerializer.Serialize(new WorkerAiSelection("codex"), FactoryJson.Options)
                });

            db.ProjectWorkerAssignments.Add(new ProjectWorkerAssignment
            {
                ProjectId = projSlug.GetHashCode() == 0 ? repoId : repoId, // assigned to projSlug
                WorkerId = workerId
            });

            // Seed historical already-completed requirement & Jira ticket (must NEVER be auto-relabeled!)
            db.IncomingRequirements.Add(new IncomingRequirement
            {
                RequirementId = reqHistorical.ReqId,
                Version = 1,
                ProjectId = projSlug,
                SchemaVersion = "3.0",
                Title = "Historical Completed Req",
                PayloadJson = reqHistorical.CanonicalJson,
                PayloadHash = reqHistorical.Hash,
                GitHubPath = histPath,
                BlobSha = $"blob-{reqHistorical.ReqId[..12]}",
                ProvenanceVerified = true,
                ValidationStatus = RequirementValidationStatus.Valid,
                ProcessingState = RequirementProcessingState.Completed,
                UnifiedStatus = "Synced",
                TaskCount = 2
            });
            db.RequirementJiraTickets.AddRange(
                new RequirementJiraTicket
                {
                    RequirementId = reqHistorical.ReqId,
                    RequirementVersion = 1,
                    ProjectId = projSlug,
                    TaskId = "TASK-001",
                    CorrelationKey = $"hist1-{suffix}",
                    JiraIssueId = "9001",
                    JiraIssueKey = $"{jiraKey}-9001",
                    IssueType = "Task",
                    InitialStatus = "To Do"
                },
                new RequirementJiraTicket
                {
                    RequirementId = reqHistorical.ReqId,
                    RequirementVersion = 1,
                    ProjectId = projSlug,
                    TaskId = "TASK-002",
                    CorrelationKey = $"hist2-{suffix}",
                    JiraIssueId = "9002",
                    JiraIssueKey = $"{jiraKey}-9002",
                    IssueType = "Task",
                    InitialStatus = "To Do"
                });

            await db.SaveChangesAsync();
        }

        // Stateful Jira Mock
        int jiraSeq = 0;
        var jiraIssues = new ConcurrentDictionary<string, (string Id, string Key, string Summary, string Status, string[] Labels)>(StringComparer.OrdinalIgnoreCase);
        var jiraLinks = new ConcurrentBag<(string Inward, string Outward, string Type)>();
        int failCreateOnCount = 0;

        jiraIssues[$"{jiraKey}-9001"] = ("9001", $"{jiraKey}-9001", "Historical 1", "To Do", ["factory-requirement"]);
        jiraIssues[$"{jiraKey}-9002"] = ("9002", $"{jiraKey}-9002", "Historical 2", "Done", ["factory-requirement", "ai-done"]);

        _factory.JiraMock.CustomResponder = async (req, ct) =>
        {
            var path = req.RequestUri!.AbsolutePath;
            var body = req.Content is null ? "" : await req.Content.ReadAsStringAsync(ct);

            if (path.EndsWith("/rest/api/3/myself"))
                return JsonResp(new { accountId = "acct-1", displayName = "Factory Bot" });
            if (path.EndsWith($"/rest/api/3/project/{jiraKey}"))
                return JsonResp(new { id = "10100", key = jiraKey, name = projSlug, issueTypes = new[] { new { name = "Task" }, new { name = "Epic" } } });
            if (path.EndsWith($"/rest/api/3/project/{jiraKey}/statuses"))
                return JsonResp(new[] { new { statuses = new[] { new { name = "To Do" }, new { name = "In Progress" }, new { name = "Done" } } } });
            if (path.EndsWith("/rest/api/3/issueLinkType"))
                return JsonResp(new { issueLinkTypes = new[] { new { name = "Blocks" } } });

            if (path.EndsWith("/rest/api/3/search/jql"))
            {
                using var jdoc = JsonDocument.Parse(body);
                var jql = jdoc.RootElement.GetProperty("jql").GetString() ?? "";
                var matched = new List<object>();
                foreach (var kv in jiraIssues.Values.OrderBy(v => v.Key, StringComparer.Ordinal))
                {
                    if (jql.Contains("labels = \"ready-for-ai\"", StringComparison.OrdinalIgnoreCase))
                    {
                        if (kv.Key.StartsWith(jiraKey + "-", StringComparison.OrdinalIgnoreCase) &&
                            kv.Status.Equals("To Do", StringComparison.OrdinalIgnoreCase) &&
                            kv.Labels.Contains("ready-for-ai", StringComparer.OrdinalIgnoreCase))
                        {
                            matched.Add(new { id = kv.Id, key = kv.Key, fields = new { summary = kv.Summary, status = new { name = kv.Status }, issuetype = new { name = "Task" }, labels = kv.Labels } });
                        }
                    }
                    else if (jql.Contains("labels = \"fc-ref-", StringComparison.OrdinalIgnoreCase))
                    {
                        if (kv.Labels.Any(l => l.StartsWith("fc-ref-", StringComparison.OrdinalIgnoreCase) && jql.Contains(l, StringComparison.OrdinalIgnoreCase)))
                        {
                            matched.Add(new { id = kv.Id, key = kv.Key, fields = new { summary = kv.Summary, status = new { name = kv.Status }, issuetype = new { name = "Task" }, labels = kv.Labels } });
                        }
                    }
                    else if (jql.Contains("key in (", StringComparison.OrdinalIgnoreCase))
                    {
                        if (jql.Contains(kv.Key, StringComparison.OrdinalIgnoreCase))
                        {
                            matched.Add(new { id = kv.Id, key = kv.Key, fields = new { summary = kv.Summary, status = new { name = kv.Status }, issuetype = new { name = "Task" }, labels = kv.Labels } });
                        }
                    }
                }
                return JsonResp(new { issues = matched });
            }

            if (path == "/rest/api/3/issue" && req.Method == HttpMethod.Post)
            {
                if (failCreateOnCount > 0 && --failCreateOnCount == 0)
                {
                    return JsonResp(new { errorMessages = new[] { "Transient Jira 503" } }, HttpStatusCode.ServiceUnavailable);
                }
                using var doc = JsonDocument.Parse(body);
                var fields = doc.RootElement.GetProperty("fields");
                var summary = fields.GetProperty("summary").GetString() ?? "Task";
                var labels = fields.GetProperty("labels").EnumerateArray().Select(x => x.GetString()!).ToArray();
                var seq = Interlocked.Increment(ref jiraSeq);
                var key = $"{jiraKey}-{seq}";
                var id = (10000 + seq).ToString();
                jiraIssues[key] = (id, key, summary, "To Do", labels);
                return JsonResp(new { id, key }, HttpStatusCode.Created);
            }

            if (path.StartsWith("/rest/api/3/issue/") && req.Method == HttpMethod.Put)
            {
                var k = path.Split('/').Last();
                if (!jiraIssues.TryGetValue(k, out var cur))
                    return new HttpResponseMessage(HttpStatusCode.NotFound);
                using var doc = JsonDocument.Parse(body);
                if (doc.RootElement.TryGetProperty("fields", out var fEl) && fEl.TryGetProperty("labels", out var lEl))
                {
                    var nextLabels = lEl.EnumerateArray().Select(x => x.GetString()!).ToArray();
                    jiraIssues[k] = (cur.Id, cur.Key, cur.Summary, cur.Status, nextLabels);
                }
                return new HttpResponseMessage(HttpStatusCode.NoContent);
            }

            if (path.StartsWith("/rest/api/3/issue/") && req.Method == HttpMethod.Get)
            {
                var k = path.Split('/').Last();
                if (!jiraIssues.TryGetValue(k, out var cur))
                    return new HttpResponseMessage(HttpStatusCode.NotFound);
                var issueLinks = jiraLinks
                    .Where(l => string.Equals(l.Inward, k, StringComparison.OrdinalIgnoreCase) || string.Equals(l.Outward, k, StringComparison.OrdinalIgnoreCase))
                    .Select((l, idx) => string.Equals(l.Inward, k, StringComparison.OrdinalIgnoreCase)
                        ? (object)new { id = $"lnk-{idx}", type = new { name = l.Type, inward = "is blocked by", outward = "blocks" }, outwardIssue = new { key = l.Outward } }
                        : new { id = $"lnk-{idx}", type = new { name = l.Type, inward = "is blocked by", outward = "blocks" }, inwardIssue = new { key = l.Inward } })
                    .ToArray();
                return JsonResp(new
                {
                    id = cur.Id,
                    key = cur.Key,
                    fields = new
                    {
                        summary = cur.Summary,
                        status = new { name = cur.Status },
                        issuetype = new { name = "Task" },
                        labels = cur.Labels,
                        issuelinks = issueLinks
                    }
                });
            }

            if (path == "/rest/api/3/issueLink" && req.Method == HttpMethod.Post)
            {
                using var ldoc = JsonDocument.Parse(body);
                var inward = ldoc.RootElement.GetProperty("inwardIssue").GetProperty("key").GetString()!;
                var outward = ldoc.RootElement.GetProperty("outwardIssue").GetProperty("key").GetString()!;
                var type = ldoc.RootElement.GetProperty("type").GetProperty("name").GetString()!;
                jiraLinks.Add((inward, outward, type));
                return new HttpResponseMessage(HttpStatusCode.Created);
            }

            return JsonResp(new { });
        };

        // Stateful GitHub Mock (Knowledge Repo + Source Repo)
        _factory.GitHubMock.CustomResponder = async (req, ct) =>
        {
            var url = req.RequestUri!.ToString();
            var path = req.RequestUri!.AbsolutePath;
            var body = req.Content is null ? "" : await req.Content.ReadAsStringAsync(ct);

            if (url.EndsWith($"/repos/huynhngocsonuit2000github/{projSlug}") && req.Method == HttpMethod.Get)
                return JsonResp(new { id = 200001L, html_url = $"https://github.com/huynhngocsonuit2000github/{projSlug}", default_branch = "main", @private = false });
            if (url.Contains($"/repos/huynhngocsonuit2000github/{projSlug}/git/ref/heads/main"))
                return JsonResp(new { @object = new { sha = new string('1', 40) } });

            if (path.StartsWith($"/repos/huynhngocsonuit2000github/{projSlug}/pulls/") && req.Method == HttpMethod.Get)
            {
                var prNum = int.Parse(path.Split('/').Last());
                var merged = prNum == 1 ? task1MergedOnGitHub : task2MergedOnGitHub;
                var sha = prNum == 1 ? new string('b', 40) : new string('c', 40);
                return JsonResp(new
                {
                    state = merged ? "closed" : "open",
                    merged,
                    mergeable = true,
                    mergeable_state = "clean",
                    merge_commit_sha = merged ? sha : null,
                    html_url = $"https://github.com/huynhngocsonuit2000github/{projSlug}/pull/{prNum}",
                    head = new { sha, @ref = $"feature/{jiraKey}-pr-{prNum}" },
                    @base = new { sha = new string('1', 40), @ref = "main" }
                });
            }

            if (path.StartsWith($"/repos/huynhngocsonuit2000github/{projSlug}/commits/"))
            {
                var sha = path.Split('/').Last();
                return JsonResp(new
                {
                    sha,
                    commit = new { message = "Implement automated feature", author = new { name = "worker", date = "2026-12-13T12:15:00Z" } },
                    files = new[] { new { filename = "src/Feature.cs", status = "added", additions = 20, deletions = 0, patch = "+public sealed class Feature {}" } }
                });
            }

            // Knowledge Repo
            if (url.EndsWith("/repos/huynhngocsonuit2000github/application-factory-knowledge") && req.Method == HttpMethod.Get)
                return JsonResp(new { id = 1488766833L, html_url = "https://github.com/huynhngocsonuit2000github/application-factory-knowledge", default_branch = "main", @private = false });
            if (path.StartsWith("/repos/huynhngocsonuit2000github/application-factory-knowledge/git/ref/heads/"))
                return JsonResp(new { @object = new { sha = atlasMainHead } });

            if (path.StartsWith("/repos/huynhngocsonuit2000github/application-factory-knowledge/git/trees/"))
            {
                var entries = ghFiles.Select(kv => new { path = kv.Key, type = "blob", sha = kv.Value.BlobSha, size = kv.Value.Json.Length })
                    .Concat(committedAtlasFiles.Select(kv => new { path = kv.Key, type = "blob", sha = new string('e', 40), size = kv.Value.Length }))
                    .ToArray();
                return JsonResp(new { sha = atlasMainHead, truncated = false, tree = entries });
            }

            if (url.Contains("/repos/huynhngocsonuit2000github/application-factory-knowledge/commits?") && url.Contains("path="))
            {
                var unescapedUrl = Uri.UnescapeDataString(url);
                var matched = ghFiles.FirstOrDefault(kv => url.Contains(Uri.EscapeDataString(kv.Key)) || unescapedUrl.Contains(kv.Key));
                var prNum = matched.Key is not null ? matched.Value.PrNum : 1;
                var cSha = $"mergecommit{prNum:D4}";
                return JsonResp(new[]
                {
                    new
                    {
                        sha = cSha,
                        html_url = $"https://github.com/huynhngocsonuit2000github/application-factory-knowledge/commit/{cSha}",
                        commit = new { author = new { name = "Son Huynh", email = "hidden@users.noreply.github.com", date = "2026-12-13T12:00:00Z" }, verification = new { verified = false, reason = "unsigned" } },
                        author = new { id = 120291698L, login = "huynhngocsonuit2000github" },
                        committer = new { login = "web-flow" }
                    }
                });
            }

            if (url.Contains("/repos/huynhngocsonuit2000github/application-factory-knowledge/commits/"))
            {
                var afterCommits = url.Split("/commits/").Last();
                var commitId = afterCommits.Split('/').First();
                var numStr = new string(commitId.Where(char.IsDigit).ToArray());
                int prNum = int.TryParse(numStr, out var pn) ? pn : 1;
                if (url.EndsWith("/pulls"))
                    return JsonResp(new[] { new { number = prNum, merge_commit_sha = commitId, @base = new { @ref = "main", repo = new { id = 1488766833L } }, head = new { repo = new { id = 1488766833L } }, user = new { id = 120291698L, login = "huynhngocsonuit2000github" }, merged_by = new { id = 120291698L, login = "huynhngocsonuit2000github" } } });
                return JsonResp(new { sha = commitId, parents = new[] { new { sha = "parentsha" } } });
            }

            if (path.Contains("/pulls/") && path.EndsWith("/files"))
            {
                var parts = path.Split('/');
                var prNum = int.Parse(parts[^2]);
                var matched = ghFiles.FirstOrDefault(kv => kv.Value.PrNum == prNum);
                return JsonResp(new[] { new { filename = matched.Key, status = "added", sha = matched.Value.BlobSha } });
            }

            if (path.Contains("/pulls/") && req.Method == HttpMethod.Get)
            {
                var prNum = int.Parse(path.Split('/').Last());
                var cSha = $"mergecommit{prNum:D4}";
                return JsonResp(new
                {
                    number = prNum,
                    merged = true,
                    merge_commit_sha = cSha,
                    @base = new { @ref = "main", repo = new { id = 1488766833L } },
                    head = new { sha = $"head-{prNum}", repo = new { id = 1488766833L } },
                    user = new { id = 120291698L, login = "huynhngocsonuit2000github" },
                    merged_by = new { id = 120291698L, login = "huynhngocsonuit2000github" }
                });
            }

            if (path.StartsWith("/repos/huynhngocsonuit2000github/application-factory-knowledge/contents/") && req.Method == HttpMethod.Get)
            {
                var relPath = path["/repos/huynhngocsonuit2000github/application-factory-knowledge/contents/".Length..];
                if (url.Contains("ref=parentsha"))
                    return new HttpResponseMessage(HttpStatusCode.NotFound);

                if (ghFiles.TryGetValue(relPath, out var ghItem))
                {
                    if (req.Headers.Accept.Any(a => a.MediaType == "application/vnd.github.raw+json"))
                        return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(ghItem.Json, Encoding.UTF8, "application/json") };
                    return JsonResp(new { content = Convert.ToBase64String(Encoding.UTF8.GetBytes(ghItem.Json)), sha = ghItem.BlobSha });
                }

                if (relPath == "docs/knowledge.json" && url.Contains($"ref={new string('a', 40)}", StringComparison.Ordinal))
                    return JsonResp(new { content = Convert.ToBase64String(Encoding.UTF8.GetBytes(initialKnowledgeJson)), sha = new string('e', 40) });

                if (committedAtlasFiles.TryGetValue(relPath, out var atlasTxt))
                    return JsonResp(new { content = Convert.ToBase64String(Encoding.UTF8.GetBytes(atlasTxt)), sha = new string('e', 40) });

                return new HttpResponseMessage(HttpStatusCode.NotFound);
            }

            if (path.StartsWith("/repos/huynhngocsonuit2000github/application-factory-knowledge/contents/") && req.Method == HttpMethod.Put)
            {
                var relPath = path["/repos/huynhngocsonuit2000github/application-factory-knowledge/contents/".Length..];
                using var pdoc = JsonDocument.Parse(body);
                committedAtlasFiles[relPath] = Encoding.UTF8.GetString(Convert.FromBase64String(pdoc.RootElement.GetProperty("content").GetString()!));
                return JsonResp(new { commit = new { sha = atlasMainHead }, content = new { sha = new string('e', 40) } });
            }

            if (path == "/repos/huynhngocsonuit2000github/application-factory-knowledge/git/refs" && req.Method == HttpMethod.Post)
                return JsonResp(new { }, HttpStatusCode.Created);
            if (path.StartsWith("/repos/huynhngocsonuit2000github/application-factory-knowledge/git/commits/") && req.Method == HttpMethod.Get)
                return JsonResp(new { tree = new { sha = new string('t', 40) } });
            if (path == "/repos/huynhngocsonuit2000github/application-factory-knowledge/git/blobs" && req.Method == HttpMethod.Post)
            {
                using var bDoc = JsonDocument.Parse(body);
                var bSha = Guid.NewGuid().ToString("N") + "00000000";
                blobStore[bSha] = Encoding.UTF8.GetString(Convert.FromBase64String(bDoc.RootElement.GetProperty("content").GetString()!));
                return JsonResp(new { sha = bSha }, HttpStatusCode.Created);
            }
            if (path == "/repos/huynhngocsonuit2000github/application-factory-knowledge/git/trees" && req.Method == HttpMethod.Post)
            {
                using var tDoc = JsonDocument.Parse(body);
                foreach (var item in tDoc.RootElement.GetProperty("tree").EnumerateArray())
                {
                    var p = item.GetProperty("path").GetString()!;
                    var bs = item.GetProperty("sha").GetString()!;
                    if (blobStore.TryGetValue(bs, out var decoded))
                        committedAtlasFiles[p] = decoded;
                }
                return JsonResp(new { sha = new string('t', 40) }, HttpStatusCode.Created);
            }
            if (path == "/repos/huynhngocsonuit2000github/application-factory-knowledge/git/commits" && req.Method == HttpMethod.Post)
                return JsonResp(new { sha = new string('c', 32) + Guid.NewGuid().ToString("N")[..8] }, HttpStatusCode.Created);
            if (path.StartsWith("/repos/huynhngocsonuit2000github/application-factory-knowledge/git/refs/heads/") && req.Method == HttpMethod.Patch)
                return JsonResp(new { });
            if (path == "/repos/huynhngocsonuit2000github/application-factory-knowledge/pulls" && req.Method == HttpMethod.Post)
            {
                var pNum = Interlocked.Increment(ref atlasPrSeq);
                return JsonResp(new { number = pNum, html_url = $"https://github.com/huynhngocsonuit2000github/application-factory-knowledge/pull/{pNum}", head = new { sha = new string('c', 40) } }, HttpStatusCode.Created);
            }
            if (path.EndsWith("/check-runs"))
                return JsonResp(new { check_runs = new[] { new { name = "contracts", status = "completed", conclusion = "success" } } });
            if (path.StartsWith("/repos/huynhngocsonuit2000github/application-factory-knowledge/pulls/") && path.EndsWith("/merge") && req.Method == HttpMethod.Put)
            {
                atlasMainHead = Guid.NewGuid().ToString("N") + "abcdef12";
                return JsonResp(new { merged = true, sha = atlasMainHead });
            }
            if (path.StartsWith("/repos/huynhngocsonuit2000github/application-factory-knowledge/pages"))
                return JsonResp(new { status = "built", commit = atlasMainHead, updated_at = "2026-12-13T12:30:00Z" });

            return JsonResp(new { });
        };

        // =========================================================================
        // COMBINATION 1: Auto Sync OFF, Auto Ready OFF -> Manual Workflow Preserved
        // =========================================================================
        var discover1 = await sync.SyncNowAsync(validateOnly: false, CancellationToken.None, discoverOnly: true);
        Assert.Equal(0, discover1.CreatedCount);
        Assert.DoesNotContain(jiraIssues.Keys, k => k != $"{jiraKey}-9001" && k != $"{jiraKey}-9002");

        // Sync without Dry Run blocked
        var blockedSync = await client.PostAsJsonAsync("/api/v2/requirements/sync", new { validateOnly = false, projectId = projSlug, requirementId = reqCombo1.ReqId });
        blockedSync.EnsureSuccessStatusCode();
        var blockedRep = await blockedSync.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(0, blockedRep.GetProperty("createdCount").GetInt32());

        // Manual Dry Run -> Manual Sync creates 2 tickets WITHOUT ready-for-ai
        var dry1 = await client.PostAsJsonAsync("/api/v2/requirements/sync", new { validateOnly = true, projectId = projSlug, requirementId = reqCombo1.ReqId });
        dry1.EnsureSuccessStatusCode();
        var sync1 = await client.PostAsJsonAsync("/api/v2/requirements/sync", new { validateOnly = false, projectId = projSlug, requirementId = reqCombo1.ReqId });
        sync1.EnsureSuccessStatusCode();
        var sync1Rep = await sync1.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(2, sync1Rep.GetProperty("createdCount").GetInt32());
        Assert.DoesNotContain(jiraIssues.Values, v => v.Labels.Contains("ready-for-ai", StringComparer.OrdinalIgnoreCase));

        // =========================================================================
        // COMBINATION 2: Auto Sync ON, Auto Ready OFF -> Auto Jira Creation, Manual Ready Gate
        // =========================================================================
        var putCombo2 = await client.PutAsJsonAsync("/api/v2/settings/general", new { autoSyncApprovedRequirements = true, autoMarkReadyForAi = false });
        putCombo2.EnsureSuccessStatusCode();
        var putCombo2Body = await putCombo2.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("Auto Sync + Manual Ready for AI", putCombo2Body.GetProperty("automationMode").GetString());

        var path2 = $"requirements/approved/{projSlug}/{reqCombo2.ReqId}/v0001.json";
        PublishToMockGitHub(reqCombo2, path2, 6);

        var autoCycle2 = await sync.RunAutomationCycleAsync(CancellationToken.None);
        Assert.True(autoCycle2.CreatedCount >= 2, string.Join(" | ", autoCycle2.Messages));

        // Invalid hash, draft, and unmapped project must NEVER create Jira tickets
        await using (var db = await dbFactory.CreateDbContextAsync())
        {
            var combo2Db = await db.IncomingRequirements.FirstAsync(r => r.RequirementId == reqCombo2.ReqId);
            Assert.Equal(RequirementProcessingState.Completed, combo2Db.ProcessingState);

            var invalidDb = await db.IncomingRequirements.FirstOrDefaultAsync(r => r.GitHubPath == pathInvalid);
            Assert.NotNull(invalidDb);
            Assert.Equal(RequirementProcessingState.Rejected, invalidDb!.ProcessingState);

            var draftDb = await db.IncomingRequirements.FirstOrDefaultAsync(r => r.GitHubPath == pathDraft);
            Assert.Null(draftDb); // drafts folder never ingested

            var unmappedDb = await db.IncomingRequirements.FirstOrDefaultAsync(r => r.RequirementId == reqUnmapped.ReqId);
            Assert.NotNull(unmappedDb);
            Assert.Equal(RequirementProcessingState.Blocked, unmappedDb!.ProcessingState);
            Assert.Empty(await db.RequirementJiraTickets.Where(t => t.RequirementId == reqUnmapped.ReqId).ToListAsync());

            var combo2Tickets = await db.RequirementJiraTickets.Where(t => t.RequirementId == reqCombo2.ReqId).ToListAsync();
            Assert.Equal(2, combo2Tickets.Count);
            foreach (var kt in combo2Tickets)
                Assert.DoesNotContain("ready-for-ai", jiraIssues[kt.JiraIssueKey].Labels, StringComparer.OrdinalIgnoreCase);
        }

        // Duplicate detection: re-running automation creates zero duplicate tickets
        var countBeforeDup = jiraIssues.Count;
        var dupCycle = await sync.RunAutomationCycleAsync(CancellationToken.None, projSlug);
        Assert.Equal(0, dupCycle.CreatedCount);
        Assert.Equal(countBeforeDup, jiraIssues.Count);

        // =========================================================================
        // COMBINATION 3: Auto Sync OFF, Auto Ready ON -> Manual Sync + Auto Ready on newly created
        // =========================================================================
        var putCombo3 = await client.PutAsJsonAsync("/api/v2/settings/general", new { autoSyncApprovedRequirements = false, autoMarkReadyForAi = true });
        putCombo3.EnsureSuccessStatusCode();
        Assert.Equal("Manual Sync + Auto Ready for AI", (await putCombo3.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("automationMode").GetString());

        // Historical ticket 9001 must NOT be relabeled!
        Assert.DoesNotContain("ready-for-ai", jiraIssues[$"{jiraKey}-9001"].Labels, StringComparer.OrdinalIgnoreCase);

        var path3 = $"requirements/approved/{projSlug}/{reqCombo3.ReqId}/v0001.json";
        PublishToMockGitHub(reqCombo3, path3, 7);

        var dry3 = await client.PostAsJsonAsync("/api/v2/requirements/sync", new { validateOnly = true, projectId = projSlug, requirementId = reqCombo3.ReqId });
        dry3.EnsureSuccessStatusCode();
        var sync3 = await client.PostAsJsonAsync("/api/v2/requirements/sync", new { validateOnly = false, projectId = projSlug, requirementId = reqCombo3.ReqId });
        sync3.EnsureSuccessStatusCode();

        await using (var db = await dbFactory.CreateDbContextAsync())
        {
            var combo3Tickets = await db.RequirementJiraTickets.Where(t => t.RequirementId == reqCombo3.ReqId).ToListAsync();
            Assert.Equal(2, combo3Tickets.Count);
            foreach (var kt in combo3Tickets)
            {
                // Auto Ready for AI applied "ready-for-ai" and JiraTaskPollingService immediately picked it up ("ai-queued")
                Assert.Contains(jiraIssues[kt.JiraIssueKey].Labels, l =>
                    string.Equals(l, "ready-for-ai", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(l, "ai-queued", StringComparison.OrdinalIgnoreCase));
            }
            Assert.Contains(await db.RequirementSyncEvents.ToListAsync(),
                e => e.RequirementId == reqCombo3.ReqId && e.EventType == "READY_FOR_AI_APPLIED" && e.State == "Applied");
            // Historical requirement still untouched
            Assert.DoesNotContain("ready-for-ai", jiraIssues[$"{jiraKey}-9001"].Labels, StringComparer.OrdinalIgnoreCase);
            Assert.DoesNotContain("ai-queued", jiraIssues[$"{jiraKey}-9001"].Labels, StringComparer.OrdinalIgnoreCase);
        }

        // =========================================================================
        // COMBINATION 4: Auto Sync ON, Auto Ready ON -> Full End-to-End Flow
        // =========================================================================
        var putCombo4 = await client.PutAsJsonAsync("/api/v2/settings/general", new { autoSyncApprovedRequirements = true, autoMarkReadyForAi = true, dispatchPaused = true });
        putCombo4.EnsureSuccessStatusCode();
        Assert.Equal("Auto Intake (Dispatch Paused)", (await putCombo4.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("automationMode").GetString());

        var path4 = $"requirements/approved/{projSlug}/{reqCombo4.ReqId}/v0001.json";
        PublishToMockGitHub(reqCombo4, path4, 8);

        var autoCycle4 = await sync.RunAutomationCycleAsync(CancellationToken.None, projSlug);
        Assert.True(autoCycle4.CreatedCount >= 2, string.Join(" | ", autoCycle4.Messages));

        string task1IssueKey;
        string task2IssueKey;
        await using (var db = await dbFactory.CreateDbContextAsync())
        {
            var combo4Tickets = await db.RequirementJiraTickets
                .Where(t => t.RequirementId == reqCombo4.ReqId)
                .OrderBy(t => t.TaskId)
                .ToListAsync();
            Assert.Equal(2, combo4Tickets.Count);
            task1IssueKey = combo4Tickets.First(t => t.TaskId == "TASK-001").JiraIssueKey;
            task2IssueKey = combo4Tickets.First(t => t.TaskId == "TASK-002").JiraIssueKey;

            Assert.Contains(jiraIssues[task1IssueKey].Labels, l =>
                string.Equals(l, "ready-for-ai", StringComparison.OrdinalIgnoreCase)
                || string.Equals(l, "ai-queued", StringComparison.OrdinalIgnoreCase));
            Assert.Contains(jiraIssues[task2IssueKey].Labels, l =>
                string.Equals(l, "ready-for-ai", StringComparison.OrdinalIgnoreCase)
                || string.Equals(l, "ai-queued", StringComparison.OrdinalIgnoreCase));

            // Dependency link created in Jira (TASK-001 blocks TASK-002)
            Assert.Contains(jiraLinks, l => l.Inward == task1IssueKey && l.Outward == task2IssueKey && l.Type == "Blocks");

            // Queued executions created with dependency gating enforced
            var exec1 = await db.TaskExecutions.FirstOrDefaultAsync(e => e.IssueKey == task1IssueKey);
            var exec2 = await db.TaskExecutions.FirstOrDefaultAsync(e => e.IssueKey == task2IssueKey);
            Assert.NotNull(exec1);
            Assert.NotNull(exec2);
            Assert.Equal("Eligible", exec1!.DependencyStatus);
            Assert.Equal("Waiting for Dependency", exec2!.DependencyStatus);

            // Duplicate poll / intake never creates duplicate execution
            await poller.PollNowAsync(jiraKey, CancellationToken.None);
            Assert.Equal(1, await db.TaskExecutions.CountAsync(e => e.IssueKey == task1IssueKey));

            // Dependency enforcement: SmartScheduler blocks TASK-002 while TASK-001 is unfinished, and assigns authorized worker to TASK-001
            var decision2Blocked = await scheduler.EvaluateJobAsync(exec2, probeLiveSsh: false, CancellationToken.None);
            Assert.Null(decision2Blocked!.SelectedWorker);

            var decision1Ready = await scheduler.EvaluateJobAsync(exec1, probeLiveSsh: false, CancellationToken.None);
            Assert.NotNull(decision1Ready!.SelectedWorker);
            Assert.Equal(workerId, decision1Ready.SelectedWorker!.WorkerId);

            // Pause Execution Queue Dispatch prevents claiming queued jobs
            Assert.Null(store.ClaimQueuedExecution(workerId, $"worker-auth-{suffix}", exec1.ExecutionId, decision1Ready.SelectedAi!));

            // Resume Execution Queue Dispatch -> Fully Automated mode -> claims TASK-001!
            var putResume = await client.PutAsJsonAsync("/api/v2/settings/general", new { dispatchPaused = false });
            putResume.EnsureSuccessStatusCode();
            Assert.Equal("Fully Automated", (await putResume.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("automationMode").GetString());

            var claimed1 = store.ClaimQueuedExecution(workerId, $"worker-auth-{suffix}", exec1.ExecutionId, decision1Ready.SelectedAi!);
            Assert.NotNull(claimed1);
            Assert.Equal("Preparing", claimed1!.Status);

            // Pausing dispatch while TASK-001 is active MUST NOT interrupt/cancel running job
            var putPauseMidRun = await client.PutAsJsonAsync("/api/v2/settings/general", new { dispatchPaused = true });
            putPauseMidRun.EnsureSuccessStatusCode();
            var stillRunning = store.GetExecution(exec1.ExecutionId);
            Assert.Equal("Preparing", stillRunning!.Status);

            // Complete TASK-001 PR + Merge -> Knowledge Sync & Dependency Unblock for TASK-002
            var task1Row = store.GetTaskByIssueKey(task1IssueKey)!;
            store.SaveTaskDelivery(new TaskDelivery
            {
                TaskId = task1Row.Task.Id,
                IssueKey = task1IssueKey,
                WorkerId = workerId,
                RepositoryId = repoId,
                PreparationCorrelationId = "prep-1",
                AgentRunId = Guid.NewGuid(),
                Branch = $"feature/{task1IssueKey}",
                CommitSha = new string('b', 40),
                RemoteCommitSha = new string('b', 40),
                PrUrl = $"https://github.com/huynhngocsonuit2000github/{projSlug}/pull/1",
                PrNumber = 1,
                CreatedAt = DateTimeOffset.UtcNow.ToString("O")
            });
            task1MergedOnGitHub = true;
            store.MarkDeliveryMerged(task1Row.Task.Id, mergeCommitSha: new string('b', 40));
            store.UpdateExecution(exec1.ExecutionId, status: "Completed", stage: "completed", finished: true);
            store.RefreshQueuedDependencies();

            var refreshedExec2 = store.GetExecution(exec2.ExecutionId)!;
            Assert.Equal("Eligible", refreshedExec2.DependencyStatus);

            await feedback.EnqueueMergeEventAsync(repoId, task1IssueKey, 1, null, new string('b', 40), "auto_merge", exec1.ExecutionId);
            await feedback.RunOnceAsync();

            // Verify Atlas synchronized Jira mappings + knowledge projection + implementation progress
            var jiraSyncKey = $"docs/jira-sync/{projSlug}/{reqCombo4.ReqId}/v0001.json";
            Assert.True(committedAtlasFiles.ContainsKey(jiraSyncKey), "Expected Atlas jira-sync snapshot to be published");
            var jiraSyncJson = committedAtlasFiles[jiraSyncKey];
            Assert.Contains(task1IssueKey, jiraSyncJson);
            Assert.Contains(task2IssueKey, jiraSyncJson);
            Assert.Contains("\"provisioningState\": \"complete\"", jiraSyncJson);
            Assert.True(committedAtlasFiles.ContainsKey($"docs/knowledge-sync/{projSlug}.json"));
        }

        // =========================================================================
        // PARTIAL FAILURE RECOVERY & RESTART RECOVERY
        // =========================================================================
        var pathPartial = $"requirements/approved/{projSlug}/{reqPartial.ReqId}/v0001.json";
        PublishToMockGitHub(reqPartial, pathPartial, 9);
        failCreateOnCount = 2; // Succeed on 1st ticket, fail transiently on 2nd ticket creation (partial failure)
        await sync.RunAutomationCycleAsync(CancellationToken.None, projSlug);

        await using (var db = await dbFactory.CreateDbContextAsync())
        {
            var partDb = await db.IncomingRequirements.FirstAsync(r => r.RequirementId == reqPartial.ReqId);
            Assert.Equal(RequirementProcessingState.RetryPending, partDb.ProcessingState);
            Assert.Equal(1, await db.RequirementJiraTickets.CountAsync(t => t.RequirementId == reqPartial.ReqId));
            partDb.NextRetryAtUtc = null; // allow immediate recovery in test
            await db.SaveChangesAsync();
        }

        var recoveredPartial = await sync.RunAutomationCycleAsync(CancellationToken.None, projSlug);
        Assert.True(recoveredPartial.Success, string.Join(" | ", recoveredPartial.Messages));

        // Simulate Factory Central crash mid-provisioning & mid-Atlas-outbox -> RecoverInterruptedRequirementsAsync
        await using (var db = await dbFactory.CreateDbContextAsync())
        {
            var partDb = await db.IncomingRequirements.FirstAsync(r => r.RequirementId == reqPartial.ReqId);
            Assert.Equal(RequirementProcessingState.Completed, partDb.ProcessingState);
            var ticketsBeforeRestart = await db.RequirementJiraTickets.Where(t => t.RequirementId == reqPartial.ReqId).ToListAsync();
            Assert.Equal(2, ticketsBeforeRestart.Count);

            // Simulate crash during LinkingDependencies & JiraSyncOutbox Publishing
            partDb.ProcessingState = RequirementProcessingState.LinkingDependencies;
            var ob = await db.JiraSyncOutbox.FirstOrDefaultAsync(o => o.RequirementId == reqPartial.ReqId);
            if (ob is not null) ob.State = "Publishing";
            await db.SaveChangesAsync();
        }

        var recoveredCount = await sync.RecoverInterruptedRequirementsAsync();
        Assert.True(recoveredCount >= 1);

        var afterRestartCycle = await sync.RunAutomationCycleAsync(CancellationToken.None, projSlug);
        Assert.True(afterRestartCycle.Success, string.Join(" | ", afterRestartCycle.Messages));

        await using (var db = await dbFactory.CreateDbContextAsync())
        {
            var finalPartial = await db.IncomingRequirements.FirstAsync(r => r.RequirementId == reqPartial.ReqId);
            Assert.Equal(RequirementProcessingState.Completed, finalPartial.ProcessingState);
            Assert.Equal(2, await db.RequirementJiraTickets.CountAsync(t => t.RequirementId == reqPartial.ReqId));
        }

        // Verify diagnostics appear in System Logs and Processing History
        var logsRes = await client.GetFromJsonAsync<JsonElement>("/api/v2/logs?limit=500");
        var intakeMsgs = logsRes.GetProperty("intake").EnumerateArray().Select(x => x.GetProperty("outcome").GetString()).ToArray();
        Assert.Contains("auto_sync_enabled", intakeMsgs);
        Assert.Contains("auto_ready_for_ai", intakeMsgs);
        Assert.Contains("requirement_restart_recovered", intakeMsgs);
    }
}
