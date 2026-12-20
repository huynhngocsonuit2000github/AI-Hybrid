using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using FactoryCentral.Domain.ControlCenter;
using FactoryCentral.Domain.Execution;
using FactoryCentral.Domain.Requirements;
using FactoryCentral.Infrastructure.Onboarding;
using FactoryCentral.Infrastructure.Persistence;
using FactoryCentral.Infrastructure.Requirements;
using FactoryCentral.Infrastructure.Security;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace FactoryCentral.IntegrationTests;

public class Phase3OnboardingTests : IClassFixture<FactoryWebApplicationFactory>
{
    private readonly FactoryWebApplicationFactory _factory;
    private static readonly byte[] TodoGreenfieldBytes = File.ReadAllBytes(Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "tests", "Fixtures", "todo-app-greenfield-v1.json")));
    private static readonly string TodoGreenfieldJson = Encoding.UTF8.GetString(TodoGreenfieldBytes);
    private static readonly byte[] ExpenseBytes = File.ReadAllBytes(Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "tests", "Fixtures", "personal-expense-tracker-v1.json")));
    private static readonly string ExpenseJson = Encoding.UTF8.GetString(ExpenseBytes);

    public Phase3OnboardingTests(FactoryWebApplicationFactory factory) => _factory = factory;

    [Fact]
    public void GreenfieldValidator_TodoAppFixture_Has20Tasks36Links8WavesAndStrictContract()
    {
        var outcome = GreenfieldRequirementValidator.ValidatePayloadBytes(TodoGreenfieldBytes);
        Assert.True(outcome.IsValid, string.Join("; ", outcome.Errors));
        var p = outcome.Parsed!;
        Assert.Equal("greenfield-1.0", p.SchemaVersion);
        Assert.Equal("todo-app", p.ProjectId);
        Assert.Equal("Todo App", p.ProjectName);
        Assert.Equal("REQ-5fdb4ab2-fc22-4181-aa15-013a3595fd23", p.RequirementId);
        Assert.False(p.ExecutionEligible);
        Assert.Equal(20, p.Tasks.Length);
        Assert.Equal(36, p.DependencyLinkCount);
        Assert.Equal(8, p.WaveCount);

        // Tampering executionEligible or adding sourceRepository must fail closed
        var tamperedExec = TodoGreenfieldJson.Replace("\"executionEligible\":false", "\"executionEligible\":true");
        Assert.False(GreenfieldRequirementValidator.ValidatePayload(tamperedExec).IsValid);
    }

    [Fact]
    public void ProjectMetadataValidator_RedactionAndNoOpValidation_FollowContract()
    {
        // Declined public disclosure -> null (no file created)
        var declined = ProjectMetadataValidator.BuildFromConsent(
            "todo-app", 1, DateTimeOffset.UtcNow,
            allowPublicStatus: false, allowPublicSourceUrl: true,
            canonicalGitHubUrl: "https://github.com/org/todo-app", defaultBranch: "main", gitHubVerified: true, isPrivateRepo: false,
            allowPublicJiraUrl: true, jiraBaseUrl: "https://tenant.atlassian.net", jiraProjectKey: "TODO", jiraVerified: true);
        Assert.Null(declined);

        // Private GitHub repo -> source redacted cleanly via null even if box was checked; Jira allowed
        var privateRedacted = ProjectMetadataValidator.BuildFromConsent(
            "todo-app", 1, DateTimeOffset.UtcNow,
            allowPublicStatus: true, allowPublicSourceUrl: true,
            canonicalGitHubUrl: "https://github.com/org/todo-app", defaultBranch: "main", gitHubVerified: true, isPrivateRepo: true,
            allowPublicJiraUrl: true, jiraBaseUrl: "https://tenant.atlassian.net", jiraProjectKey: "TODO", jiraVerified: true)!;
        Assert.Equal("onboarded", privateRedacted.Status);
        Assert.False(privateRedacted.ExecutionEligible);
        Assert.Null(privateRedacted.Source);
        Assert.NotNull(privateRedacted.Jira);
        Assert.Equal("https://tenant.atlassian.net/browse/TODO", privateRedacted.Jira!.Url);

        // Self-hosted/non-atlassian.net Jira -> redacted to null
        var nonCloud = ProjectMetadataValidator.BuildFromConsent(
            "todo-app", 1, DateTimeOffset.UtcNow,
            allowPublicStatus: true, allowPublicSourceUrl: false,
            canonicalGitHubUrl: null, defaultBranch: null, gitHubVerified: false, isPrivateRepo: false,
            allowPublicJiraUrl: true, jiraBaseUrl: "https://jira.internal.local", jiraProjectKey: "TODO", jiraVerified: true)!;
        Assert.Null(nonCloud.Jira);

        // Non-atlassian.net Jira literal inside validated JSON rejected
        var invalidJson = """{"schemaVersion":"1.0","projectId":"todo-app","revision":1,"status":"onboarded","updatedAt":"2026-12-12T00:00:00Z","source":null,"jira":{"url":"https://jira.internal/browse/TODO"},"executionEligible":false}""";
        Assert.False(ProjectMetadataValidator.ValidateJson(invalidJson, "todo-app").Valid);
    }

    [Fact]
    public async Task EndToEnd_OnboardingWizard_Recovery_MetadataSync_And_TodoGreenfieldDryRun()
    {
        var dbFactory = _factory.Services.GetRequiredService<IDbContextFactory<FactoryCentralDbContext>>();
        var vaults = _factory.Services.GetRequiredService<FactoryVaultRegistry>();
        var onboarding = _factory.Services.GetRequiredService<ProjectOnboardingService>();
        var sync = _factory.Services.GetRequiredService<RequirementSyncService>();

        // 1. Seed GitHub Credential + Existing Entertainment project preservation + Jira settings
        Guid credId = Guid.NewGuid();
        await using (var db = await dbFactory.CreateDbContextAsync())
        {
            if (!await db.Projects.AnyAsync(p => p.Name == "entertainment"))
            {
                db.Projects.Add(new ProjectConfig
                {
                    Name = "entertainment",
                    GitHubUrl = "https://github.com/huynhngocsonuit2000github/entertainment.git",
                    JiraProjectKey = "ET",
                    IsExecutionEnabled = true
                });
            }

            db.GitHubCredentials.Add(new GitHubCredential
            {
                Id = credId,
                Name = "onboard-pat",
                Username = "huynhngocsonuit2000github",
                ProtectedToken = vaults.GitHubCredentials.Protect(credId, "ghp_test_token_12345"),
                AuthStatus = "authenticated"
            });

            var src = await db.RequirementSources.FirstOrDefaultAsync();
            if (src is null)
            {
                src = new FactoryCentral.Domain.Requirements.RequirementSourceConfig();
                db.RequirementSources.Add(src);
            }
            src.CredentialId = credId;
            await db.SaveChangesAsync();
        }

        // Mock GitHub API (Discovery of Todo Greenfield, ambiguous create + reconcile, single-file PR + CI + squash merge + read-back)
        var mainHeadSha = "aaaa1111bbbb2222cccc3333dddd4444eeee5555";
        var todoHeadSha = "1111222233334444555566667777888899990000";
        var todoRepoCreatedRemotely = false;
        var todoCreateCalls = 0;
        var metadataPrFiles = new Dictionary<string, string>();
        var metadataPrBranches = new List<string>();
        string? publishedMainMetadataJson = null;
        string? publishedMainBlobSha = null;
        string? publishedJiraSyncJson = null;
        string? publishedJiraSyncBlobSha = null;
        string? lastMergeTarget = null;
        int metadataPrSeq = 0;

        _factory.GitHubMock.CustomResponder = async (req, ct) =>
        {
            var url = req.RequestUri!.ToString();
            var body = req.Content is null ? "" : await req.Content.ReadAsStringAsync(ct);

            if (url.EndsWith("/user") && req.Method == HttpMethod.Get)
                return JsonResp(new { login = "huynhngocsonuit2000github" });

            if (url.Contains("/repos/huynhngocsonuit2000github/application-factory-knowledge/git/trees/main"))
            {
                var treeList = new List<object>
                {
                    new { path = "PROJECTS.json", type = "blob", sha = "pjsha" },
                    new { path = "requirements/greenfield/todo-app/REQ-5fdb4ab2-fc22-4181-aa15-013a3595fd23/v0001.json", type = "blob", sha = "todoblob1" }
                };
                if (publishedMainBlobSha is not null)
                    treeList.Add(new { path = "docs/project-links/todo-app.json", type = "blob", sha = publishedMainBlobSha });
                if (publishedJiraSyncBlobSha is not null)
                    treeList.Add(new { path = "docs/jira-sync/todo-app/REQ-5fdb4ab2-fc22-4181-aa15-013a3595fd23/v0001.json", type = "blob", sha = publishedJiraSyncBlobSha });
                return JsonResp(new { sha = mainHeadSha, tree = treeList });
            }

            if (url.Contains("/repos/huynhngocsonuit2000github/application-factory-knowledge/git/ref/heads/"))
            {
                var refHead = url.Split('/').Last() == "main" ? mainHeadSha : "prhead123456";
                return JsonResp(new { @object = new { sha = refHead } });
            }

            if (url.Contains("/contents/PROJECTS.json"))
                return JsonResp(new { content = Convert.ToBase64String(Encoding.UTF8.GetBytes("""{"projects":[{"id":"entertainment","source":"huynhngocsonuit2000github/entertainment","branch":"main"}]}""")), sha = "pjsha" });

            if (url.Contains("/repos/huynhngocsonuit2000github/application-factory-knowledge/commits?") && url.Contains("path="))
                return JsonResp(new[] { new { sha = "gfmerge123", html_url = "https://github.com/huynhngocsonuit2000github/application-factory-knowledge/commit/gfmerge123", commit = new { author = new { name = "Son Huynh", email = "hidden@users.noreply.github.com", date = "2026-12-12T00:00:00Z" }, verification = new { verified = false, reason = "unsigned" } }, author = new { id = 120291698L, login = "huynhngocsonuit2000github" }, committer = new { login = "web-flow" } } });

            if (url.Contains("requirements/greenfield/todo-app/REQ-5fdb4ab2-fc22-4181-aa15-013a3595fd23/v0001.json"))
            {
                if (url.Contains("ref=parentsha"))
                    return new HttpResponseMessage(HttpStatusCode.NotFound);
                if (req.Headers.Accept.Any(a => a.MediaType == "application/vnd.github.raw+json"))
                    return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(TodoGreenfieldJson, Encoding.UTF8, "application/json") };
                return JsonResp(new { content = Convert.ToBase64String(TodoGreenfieldBytes), sha = "todoblob1" });
            }

            if (url.Contains("/repos/huynhngocsonuit2000github/application-factory-knowledge/git/blobs/todoblob1"))
                return JsonResp(new { content = Convert.ToBase64String(TodoGreenfieldBytes), sha = "todoblob1" });

            if (url.Contains("/repos/huynhngocsonuit2000github/application-factory-knowledge/pulls/7/files"))
                return JsonResp(new[] { new { filename = "requirements/greenfield/todo-app/REQ-5fdb4ab2-fc22-4181-aa15-013a3595fd23/v0001.json", status = "added", sha = "todoblob1" } });

            if (url.Contains("/repos/huynhngocsonuit2000github/application-factory-knowledge/pulls/7") && req.Method == HttpMethod.Get)
                return JsonResp(new { number = 7, merged = true, merge_commit_sha = "gfmerge123", @base = new { @ref = "main", repo = new { id = 1488766833L } }, head = new { sha = "prhead", repo = new { id = 1488766833L } }, user = new { id = 120291698L, login = "huynhngocsonuit2000github" }, merged_by = new { id = 120291698L, login = "huynhngocsonuit2000github" } });

            if (url.Contains("/commits/"))
            {
                if (url.EndsWith("/check-runs"))
                    return JsonResp(new { check_runs = new[] { new { name = "project-links-ci", status = "completed", conclusion = "success" } } });
                if (url.EndsWith("/pulls"))
                    return JsonResp(new[] { new { number = 7, merge_commit_sha = "gfmerge123", @base = new { @ref = "main", repo = new { id = 1488766833L } }, head = new { repo = new { id = 1488766833L } }, user = new { id = 120291698L, login = "huynhngocsonuit2000github" }, merged_by = new { id = 120291698L, login = "huynhngocsonuit2000github" }, changed_files = 1 } });
                return JsonResp(new { sha = "gfmerge123", parents = new[] { new { sha = "parentsha" } } });
            }

            if (url.Contains("/repos/huynhngocsonuit2000github/application-factory-knowledge/contents/docs/project-links/todo-app.json"))
            {
                if (req.Method == HttpMethod.Get)
                {
                    if (publishedMainMetadataJson is null) return new HttpResponseMessage(HttpStatusCode.NotFound);
                    return JsonResp(new { content = Convert.ToBase64String(Encoding.UTF8.GetBytes(publishedMainMetadataJson)), sha = publishedMainBlobSha });
                }
                if (req.Method == HttpMethod.Put)
                {
                    using var doc = JsonDocument.Parse(body);
                    var b64 = doc.RootElement.GetProperty("content").GetString()!;
                    var json = Encoding.UTF8.GetString(Convert.FromBase64String(b64));
                    metadataPrFiles["docs/project-links/todo-app.json"] = json;
                    lastMergeTarget = "docs/project-links/todo-app.json";
                    return JsonResp(new { commit = new { sha = "prhead123456" }, content = new { sha = "metablob1" } });
                }
            }

            if (url.Contains("/repos/huynhngocsonuit2000github/application-factory-knowledge/contents/docs/jira-sync/todo-app/REQ-5fdb4ab2-fc22-4181-aa15-013a3595fd23/v0001.json"))
            {
                if (req.Method == HttpMethod.Get)
                {
                    if (publishedJiraSyncJson is null) return new HttpResponseMessage(HttpStatusCode.NotFound);
                    return JsonResp(new { content = Convert.ToBase64String(Encoding.UTF8.GetBytes(publishedJiraSyncJson)), sha = publishedJiraSyncBlobSha });
                }
                if (req.Method == HttpMethod.Put)
                {
                    using var doc = JsonDocument.Parse(body);
                    var b64 = doc.RootElement.GetProperty("content").GetString()!;
                    var json = Encoding.UTF8.GetString(Convert.FromBase64String(b64));
                    metadataPrFiles["jira-sync"] = json;
                    lastMergeTarget = "jira-sync";
                    return JsonResp(new { commit = new { sha = "prhead123456" }, content = new { sha = "jirasyncblob1" } });
                }
            }

            if (url.EndsWith("/repos/huynhngocsonuit2000github/application-factory-knowledge") && req.Method == HttpMethod.Get)
                return JsonResp(new { id = 1488766833L, html_url = "https://github.com/huynhngocsonuit2000github/application-factory-knowledge", default_branch = "main", @private = false });

            if (url.EndsWith("/repos/huynhngocsonuit2000github/application-factory-knowledge/git/refs") && req.Method == HttpMethod.Post)
            {
                metadataPrBranches.Add(body);
                return JsonResp(new { @ref = "refs/heads/meta" }, HttpStatusCode.Created);
            }

            if (url.Contains("/repos/huynhngocsonuit2000github/application-factory-knowledge/pulls"))
            {
                if (req.Method == HttpMethod.Get) return JsonResp(Array.Empty<object>());
                if (req.Method == HttpMethod.Post)
                {
                    metadataPrSeq++;
                    return JsonResp(new { html_url = $"https://github.com/huynhngocsonuit2000github/application-factory-knowledge/pull/{metadataPrSeq}", number = metadataPrSeq }, HttpStatusCode.Created);
                }
                if (req.Method == HttpMethod.Put && url.EndsWith("/merge"))
                {
                    if (lastMergeTarget == "jira-sync")
                    {
                        publishedJiraSyncJson = metadataPrFiles["jira-sync"];
                        publishedJiraSyncBlobSha = "jirasyncblob1";
                    }
                    else
                    {
                        publishedMainMetadataJson = metadataPrFiles["docs/project-links/todo-app.json"];
                        publishedMainBlobSha = "metablob1";
                    }
                    return JsonResp(new { merged = true, sha = "squashmerge777" });
                }
            }

            // Target Todo App repo create (ambiguous timeout on first call, remote succeeds silently!) + lookup reconcile
            if (url.EndsWith("/repos/huynhngocsonuit2000github/todo-app") && req.Method == HttpMethod.Get)
            {
                if (!todoRepoCreatedRemotely) return new HttpResponseMessage(HttpStatusCode.NotFound);
                return JsonResp(new { id = 99887766L, html_url = "https://github.com/huynhngocsonuit2000github/todo-app", default_branch = "main", @private = true });
            }

            if (url.Contains("/repos/huynhngocsonuit2000github/todo-app/git/ref/heads/main"))
                return JsonResp(new { @object = new { sha = todoHeadSha } });

            if (url.EndsWith("/user/repos") && req.Method == HttpMethod.Post)
            {
                todoCreateCalls++;
                todoRepoCreatedRemotely = true;
                throw new HttpRequestException("Simulated socket timeout after GitHub created repo");
            }

            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{}") };
        };

        var jiraMockProjectCreated = false;
        var createdTodoIssues = new List<string>();
        var createdTodoLinks = new List<string>();
        var todoLiveLinks = new Dictionary<string, List<object>>();
        int todoIssueSeq = 0;
        _factory.JiraMock.CustomResponder = async (req, ct) =>
        {
            var path = req.RequestUri!.AbsolutePath;
            var reqBody = req.Content is null ? "" : await req.Content.ReadAsStringAsync(ct);
            if (path.EndsWith("/rest/api/3/myself"))
                return JsonResp(new { accountId = "acct-son-123", displayName = "Son Huynh" });
            if (path.EndsWith("/rest/api/3/project/TODO") && req.Method == HttpMethod.Get)
            {
                if (!jiraMockProjectCreated) return new HttpResponseMessage(HttpStatusCode.NotFound);
                return JsonResp(new { id = "10500", key = "TODO", name = "Todo App", issueTypes = new[] { new { name = "Task" }, new { name = "Epic" } } });
            }
            if (path.EndsWith("/rest/api/3/project") && req.Method == HttpMethod.Post)
            {
                jiraMockProjectCreated = true;
                return JsonResp(new { id = "10500", key = "TODO" }, HttpStatusCode.Created);
            }
            if (path.EndsWith("/statuses"))
                return JsonResp(new[] { new { statuses = new[] { new { name = "To Do" } } } });
            if (path.EndsWith("/issueLinkType"))
                return JsonResp(new { issueLinkTypes = new[] { new { name = "Blocks" } } });
            if (path.EndsWith("/rest/api/3/search/jql"))
                return JsonResp(new { issues = Array.Empty<object>() });
            if (path == "/rest/api/3/issue" && req.Method == HttpMethod.Post)
            {
                createdTodoIssues.Add(reqBody);
                var k = $"TODO-{++todoIssueSeq}";
                todoLiveLinks[k] = [];
                return JsonResp(new { id = $"{1000 + todoIssueSeq}", key = k }, HttpStatusCode.Created);
            }
            if (path.StartsWith("/rest/api/3/issue/"))
            {
                var k = path.Split('/').Last();
                todoLiveLinks.TryGetValue(k, out var links);
                return JsonResp(new { id = "1001", key = k, fields = new { summary = "Task", status = new { name = "To Do" }, issuetype = new { name = "Task" }, labels = Array.Empty<string>(), issuelinks = links ?? [] } });
            }
            if (path == "/rest/api/3/issueLink" && req.Method == HttpMethod.Post)
            {
                createdTodoLinks.Add(reqBody);
                using var doc = JsonDocument.Parse(reqBody);
                var inward = doc.RootElement.GetProperty("inwardIssue").GetProperty("key").GetString()!;
                var outward = doc.RootElement.GetProperty("outwardIssue").GetProperty("key").GetString()!;
                if (!todoLiveLinks.ContainsKey(inward)) todoLiveLinks[inward] = [];
                todoLiveLinks[inward].Add(new { id = $"lnk-{createdTodoLinks.Count}", type = new { name = "Blocks" }, outwardIssue = new { key = outward } });
                return new HttpResponseMessage(HttpStatusCode.Created);
            }
            return JsonResp(new { });
        };

        // 2. Step 1 Discovery: ingests todo-app into unified IncomingRequirements (20 tasks, 36 links, 8 waves) as Awaiting Onboarding
        var disc = await onboarding.DiscoverAsync(forceRefresh: true);
        Assert.Contains(disc.Projects, p => p.ProjectId == "todo-app" && p.TotalTasks == 20 && p.TotalDependencyLinks == 36 && p.MaxWaves == 8);
        await using (var db = await dbFactory.CreateDbContextAsync())
        {
            var todoReq = await db.IncomingRequirements.FirstAsync(r => r.RequirementId == "REQ-5fdb4ab2-fc22-4181-aa15-013a3595fd23");
            Assert.Equal("Awaiting Onboarding", todoReq.UnifiedStatus);
        }

        // Un-onboarded / unreviewed requirements MUST NOT provision Jira tickets
        var syncBeforeOnboard = await sync.SyncNowAsync(validateOnly: false);
        Assert.Equal(0, syncBeforeOnboard.CreatedCount);
        Assert.Empty(createdTodoIssues);

        // 3. Step 2 GitHub Create hits ambiguous response -> Reconciliation succeeds WITHOUT creating a second repo!
        var ghAttempt1 = await onboarding.VerifyOrCreateGitHubAsync(new OnboardingGitHubRequest(
            ProjectId: "todo-app", Mode: "create", RepoUrl: null,
            Owner: "huynhngocsonuit2000github", Repo: "todo-app", Visibility: "private",
            Branch: "main", CredentialId: credId, InitializeReadme: true));
        Assert.False(ghAttempt1.Verified);
        Assert.True(ghAttempt1.Ambiguous);
        Assert.Equal("GitHubAmbiguous", ghAttempt1.Checkpoint.State);

        var ghReconcile = await onboarding.VerifyOrCreateGitHubAsync(new OnboardingGitHubRequest(
            ProjectId: "todo-app", Mode: "create", RepoUrl: null,
            Owner: "huynhngocsonuit2000github", Repo: "todo-app", Visibility: "private",
            Branch: "main", CredentialId: credId, InitializeReadme: true));
        Assert.True(ghReconcile.Verified, ghReconcile.Detail);
        Assert.Equal(1, todoCreateCalls); // Never re-invoked POST /user/repos!
        Assert.Equal(99887766L, ghReconcile.NumericId);

        // 4. Step 3 Jira Create & Verify
        var jiraCreate = await onboarding.VerifyOrCreateJiraAsync(new OnboardingJiraRequest(
            ProjectId: "todo-app", Mode: "create", JiraUrlOrKey: null,
            ProjectName: "Todo App", ProjectKey: "TODO"));
        Assert.True(jiraCreate.Verified, jiraCreate.Detail);
        Assert.Equal("10500", jiraCreate.ProjectId);

        // 5. Step 4 Complete Onboarding (Execution disabled by default, public status allowed, private repo auto-redacted)
        var done = await onboarding.CompleteOnboardingAsync(new CompleteOnboardingRequest(
            ProjectId: "todo-app",
            KnowledgeSourceId: disc.Source.Id,
            IsExecutionEnabled: false,
            AllowPublicStatusDisclosure: true,
            AllowPublicSourceUrl: true,
            AllowPublicJiraUrl: true));
        Assert.True(done.Success);
        Assert.False(done.Project.IsExecutionEnabled);
        Assert.Equal("todo-app", done.Project.KnowledgeProjectId);

        // Duplicate onboarding blocked
        await Assert.ThrowsAsync<ArgumentException>(() => onboarding.CompleteOnboardingAsync(new CompleteOnboardingRequest(
            ProjectId: "todo-app", KnowledgeSourceId: disc.Source.Id)));

        // Todo requirement transitions directly to Ready for Review (no second ChatGPT approval, no promotion needed)
        Guid todoIncomingId;
        await using (var db = await dbFactory.CreateDbContextAsync())
        {
            var todoReq = await db.IncomingRequirements.FirstAsync(r => r.RequirementId == "REQ-5fdb4ab2-fc22-4181-aa15-013a3595fd23");
            todoIncomingId = todoReq.Id;
            Assert.Equal("Ready for Review", todoReq.UnifiedStatus);
            Assert.Equal("huynhngocsonuit2000github/todo-app", todoReq.ResolvedSourceRepository);
            Assert.Equal(todoHeadSha, todoReq.ResolvedSourceCommit);
        }

        // Gated Sync MUST still refuse to provision until user performs Dry Run review!
        var syncBeforeDryRun = await sync.SyncNowAsync(validateOnly: false, ct: CancellationToken.None, projectId: "todo-app");
        Assert.Equal(0, syncBeforeDryRun.CreatedCount);
        Assert.Empty(createdTodoIssues);

        // 6. Unified Dry Run Preview for Todo App: 20 planned tickets, 36 links, 8 waves, review fingerprint persisted -> Ready to Sync
        var todoDry = await sync.SyncNowAsync(validateOnly: true, ct: CancellationToken.None, projectId: "todo-app", requirementId: "REQ-5fdb4ab2-fc22-4181-aa15-013a3595fd23");
        Assert.True(todoDry.Success);
        Assert.Equal(20, todoDry.PlannedJiraTicketsCount);
        Assert.Single(todoDry.Previews!);
        var todoPreview = todoDry.Previews![0];
        Assert.True(todoPreview.WillProvision);
        Assert.True(todoPreview.ReviewValid);
        Assert.Equal("Ready to Sync", todoPreview.UnifiedStatus);
        Assert.Equal(20, todoPreview.PlannedTickets.Length);
        Assert.Equal(36, todoPreview.DependencyLinkCount);
        Assert.Equal(8, todoPreview.WaveCount);
        Assert.Empty(createdTodoIssues); // Zero writes on Dry Run!

        // Explicit Sync after Dry Run creates 20 Jira issues (To Do) and 36 Blocks links even with IsExecutionEnabled = false
        var syncAfterDryRun = await sync.SyncNowAsync(validateOnly: false, ct: CancellationToken.None, projectId: "todo-app", requirementId: "REQ-5fdb4ab2-fc22-4181-aa15-013a3595fd23");
        Assert.True(syncAfterDryRun.Success, string.Join("; ", syncAfterDryRun.Messages));
        Assert.Equal(20, syncAfterDryRun.CreatedCount);
        Assert.Equal(20, createdTodoIssues.Count);
        Assert.Equal(36, createdTodoLinks.Count);
        Assert.All(createdTodoIssues, b => Assert.DoesNotContain("ready-for-ai", b, StringComparison.OrdinalIgnoreCase));

        // Repeat Sync is idempotent (zero duplicates)
        createdTodoIssues.Clear();
        createdTodoLinks.Clear();
        var syncRepeat = await sync.SyncNowAsync(validateOnly: false, ct: CancellationToken.None, projectId: "todo-app");
        Assert.True(syncRepeat.Success);
        Assert.Equal(0, syncRepeat.CreatedCount);
        Assert.Empty(createdTodoIssues);

        // 7. Public Metadata Sync: single-file PR, CI pass, squash merge, read-back verified, and repeat no-op
        var meta1 = await onboarding.SyncMetadataOutboxAsync("todo-app");
        Assert.True(meta1.Success, meta1.Detail);
        Assert.False(meta1.SkippedNoOp);
        Assert.Equal("Published", meta1.State);
        Assert.Equal(1, meta1.Revision);
        Assert.NotNull(publishedMainMetadataJson);
        Assert.Contains("\"source\": null", publishedMainMetadataJson); // Private repo redacted!
        Assert.Contains("\"executionEligible\": false", publishedMainMetadataJson);

        var metaRepeat = await onboarding.SyncMetadataOutboxAsync("todo-app");
        Assert.True(metaRepeat.Success);
        Assert.True(metaRepeat.SkippedNoOp);
        Assert.Equal(1, metaRepeat.Revision);

        // 8. Jira Sync-Back v1.1: read-only Jira observation publishes docs/jira-sync/todo-app/<req>/v0001.json (20 tasks, 36 directed links, complete)
        await using (var db = await dbFactory.CreateDbContextAsync())
        {
            var cp = await db.ProjectOnboardingCheckpoints.FirstAsync(c => c.ProjectId == "todo-app");
            cp.JiraBaseUrl = "https://demo-tenant.atlassian.net";
            await db.SaveChangesAsync();
        }
        var jiraSyncBack = _factory.Services.GetRequiredService<JiraSyncBackService>();
        var jsRes1 = await jiraSyncBack.SyncProjectJiraSnapshotsAsync("todo-app");
        Assert.Single(jsRes1);
        Assert.True(jsRes1[0].Success, jsRes1[0].Detail);
        Assert.False(jsRes1[0].SkippedNoOp);
        Assert.Equal("Published", jsRes1[0].State);
        Assert.Equal("complete", jsRes1[0].ProvisioningState);
        Assert.Equal(1, jsRes1[0].Revision);
        Assert.NotNull(publishedJiraSyncJson);
        Assert.Contains("\"schemaVersion\": \"1.1\"", publishedJiraSyncJson);
        Assert.Contains("\"provisioningState\": \"complete\"", publishedJiraSyncJson);
        Assert.Contains("\"TODO-1\"", publishedJiraSyncJson);

        var jsRepeat = await jiraSyncBack.SyncProjectJiraSnapshotsAsync("todo-app");
        Assert.Single(jsRepeat);
        Assert.True(jsRepeat[0].Success);
        Assert.True(jsRepeat[0].SkippedNoOp);
    }

    [Fact]
    public async Task UnifiedWorkflow_PersonalExpenseTracker_V3_StaleDryRun_InvalidProvenance_And_PartialFailureRecovery()
    {
        var dbFactory = _factory.Services.GetRequiredService<IDbContextFactory<FactoryCentralDbContext>>();
        var vaults = _factory.Services.GetRequiredService<FactoryVaultRegistry>();
        var onboarding = _factory.Services.GetRequiredService<ProjectOnboardingService>();
        var sync = _factory.Services.GetRequiredService<RequirementSyncService>();

        Guid credId = Guid.NewGuid();
        var v3ReqId = "REQ-99999999-1111-4222-8333-444444444444";
        var v3Dict = JsonSerializer.Deserialize<Dictionary<string, object?>>(ExpenseJson)!;
        v3Dict["schemaVersion"] = "3.0";
        v3Dict["id"] = v3ReqId;
        v3Dict["title"] = "Personal Expense Tracker V3 Increment";
        v3Dict.Remove("sourceRepository");
        v3Dict.Remove("sourceCommit");
        v3Dict.Remove("executionEligible");
        var v3Tasks = JsonSerializer.Deserialize<List<Dictionary<string, object?>>>(((JsonElement)v3Dict["tasks"]!).GetRawText())!;
        var v3Mods = new[] { "frontend-shell", "backend-core", "database-core", "deployment" };
        v3Dict["impactedModules"] = v3Mods;
        v3Dict["newModules"] = v3Mods;
        v3Dict["tasks"] = new[] { new Dictionary<string, object?>(v3Tasks[0]) { ["id"] = "TASK-101", ["dependsOn"] = Array.Empty<string>(), ["moduleIds"] = v3Mods } };
        var v3Hash = CanonicalJsonHasher.ComputePayloadHash(JsonSerializer.Serialize(v3Dict));
        v3Dict["payloadHash"] = v3Hash;
        v3Dict["approval"] = new Dictionary<string, object?>
        {
            ["method"] = "chatgpt-explicit",
            ["approvedAt"] = "2026-12-12T10:00:00Z",
            ["approvedPayloadHash"] = v3Hash,
            ["statement"] = CanonicalJsonHasher.BuildApprovalStatement(v3ReqId, 1, v3Hash)
        };
        var v3Json = CanonicalJsonHasher.CanonicalizeFull(JsonSerializer.Serialize(v3Dict)) + "\n";
        var v3Bytes = Encoding.UTF8.GetBytes(v3Json);

        await using (var db = await dbFactory.CreateDbContextAsync())
        {
            db.GitHubCredentials.Add(new GitHubCredential
            {
                Id = credId,
                Name = "pet-pat",
                Username = "huynhngocsonuit2000github",
                ProtectedToken = vaults.GitHubCredentials.Protect(credId, "ghp_pet_token"),
                AuthStatus = "authenticated"
            });
            var src = await db.RequirementSources.FirstOrDefaultAsync();
            if (src is null)
            {
                src = new RequirementSourceConfig();
                db.RequirementSources.Add(src);
            }
            src.CredentialId = credId;
            await db.SaveChangesAsync();
        }

        var petHeadSha = "aaaa2222bbbb3333cccc4444dddd5555eeee6666";
        var v3UntrustedId = "REQ-77777777-1111-4222-8333-555555555555";
        var untrustedDict = JsonSerializer.Deserialize<Dictionary<string, object?>>(v3Json)!;
        untrustedDict["id"] = v3UntrustedId;
        var untrustedHash = CanonicalJsonHasher.ComputePayloadHash(JsonSerializer.Serialize(untrustedDict));
        untrustedDict["payloadHash"] = untrustedHash;
        untrustedDict["approval"] = new Dictionary<string, object?>
        {
            ["method"] = "chatgpt-explicit",
            ["approvedAt"] = "2026-12-12T10:00:00Z",
            ["approvedPayloadHash"] = untrustedHash,
            ["statement"] = CanonicalJsonHasher.BuildApprovalStatement(v3UntrustedId, 1, untrustedHash)
        };
        var v3UntrustedJson = CanonicalJsonHasher.CanonicalizeFull(JsonSerializer.Serialize(untrustedDict)) + "\n";

        _factory.GitHubMock.CustomResponder = async (req, ct) =>
        {
            var url = req.RequestUri!.ToString();
            if (url.EndsWith("/user") && req.Method == HttpMethod.Get)
                return JsonResp(new { login = "huynhngocsonuit2000github" });
            if (url.EndsWith("/repos/huynhngocsonuit2000github/application-factory-knowledge") && req.Method == HttpMethod.Get)
                return JsonResp(new { id = 1488766833L, html_url = "https://github.com/huynhngocsonuit2000github/application-factory-knowledge", default_branch = "main", @private = false });
            if (url.Contains("/repos/huynhngocsonuit2000github/application-factory-knowledge/git/trees/main"))
            {
                return JsonResp(new
                {
                    sha = "mainsha999",
                    tree = new[]
                    {
                        new { path = "requirements/greenfield/personal-expense-tracker/REQ-2e6527c7-d070-4312-957c-92e150e61439/v0001.json", type = "blob", sha = "petsha" },
                        new { path = $"requirements/approved/personal-expense-tracker/{v3ReqId}/v0001.json", type = "blob", sha = "v3sha" },
                        new { path = $"requirements/approved/personal-expense-tracker/{v3UntrustedId}/v0001.json", type = "blob", sha = "badsha" }
                    }
                });
            }
            if (url.Contains("/repos/huynhngocsonuit2000github/application-factory-knowledge/commits?") && url.Contains("path="))
            {
                var isBad = url.Contains(v3UntrustedId);
                var isV3 = url.Contains(v3ReqId);
                var cSha = isBad ? "badmerge999" : (isV3 ? "v3merge888" : "petmerge777");
                return JsonResp(new[]
                {
                    new
                    {
                        sha = cSha,
                        html_url = $"https://github.com/huynhngocsonuit2000github/application-factory-knowledge/commit/{cSha}",
                        commit = new { author = new { name = "Son Huynh", email = "hidden@users.noreply.github.com", date = "2026-12-12T00:00:00Z" }, verification = new { verified = false, reason = "unsigned" } },
                        author = new { id = isBad ? 999L : 120291698L, login = isBad ? "forker" : "huynhngocsonuit2000github" },
                        committer = new { login = "web-flow" }
                    }
                });
            }
            if (url.Contains("/contents/PROJECTS.json"))
                return JsonResp(new { content = Convert.ToBase64String(Encoding.UTF8.GetBytes("""{"projects":[]}""")), sha = "pjsha" });
            if (url.Contains("REQ-2e6527c7-d070-4312-957c-92e150e61439/v0001.json"))
            {
                if (url.Contains("ref=parentsha")) return new HttpResponseMessage(HttpStatusCode.NotFound);
                if (req.Headers.Accept.Any(a => a.MediaType == "application/vnd.github.raw+json"))
                    return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(ExpenseJson, Encoding.UTF8, "application/json") };
                return JsonResp(new { content = Convert.ToBase64String(ExpenseBytes), sha = "petsha" });
            }
            if (url.Contains($"{v3ReqId}/v0001.json"))
            {
                if (url.Contains("ref=parentsha")) return new HttpResponseMessage(HttpStatusCode.NotFound);
                if (req.Headers.Accept.Any(a => a.MediaType == "application/vnd.github.raw+json"))
                    return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(v3Json, Encoding.UTF8, "application/json") };
                return JsonResp(new { content = Convert.ToBase64String(v3Bytes), sha = "v3sha" });
            }
            if (url.Contains($"{v3UntrustedId}/v0001.json"))
            {
                if (url.Contains("ref=parentsha")) return new HttpResponseMessage(HttpStatusCode.NotFound);
                if (req.Headers.Accept.Any(a => a.MediaType == "application/vnd.github.raw+json"))
                    return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(v3UntrustedJson, Encoding.UTF8, "application/json") };
                return JsonResp(new { content = Convert.ToBase64String(Encoding.UTF8.GetBytes(v3UntrustedJson)), sha = "badsha" });
            }
            if (url.Contains("/git/blobs/petsha")) return JsonResp(new { content = Convert.ToBase64String(ExpenseBytes), sha = "petsha" });
            if (url.Contains("/git/blobs/v3sha")) return JsonResp(new { content = Convert.ToBase64String(v3Bytes), sha = "v3sha" });
            if (url.Contains("/git/blobs/badsha")) return JsonResp(new { content = Convert.ToBase64String(Encoding.UTF8.GetBytes(v3UntrustedJson)), sha = "badsha" });

            if (url.Contains("/pulls/11/files"))
                return JsonResp(new[] { new { filename = "requirements/greenfield/personal-expense-tracker/REQ-2e6527c7-d070-4312-957c-92e150e61439/v0001.json", status = "added", sha = "petsha" } });
            if (url.Contains("/pulls/12/files"))
                return JsonResp(new[] { new { filename = $"requirements/approved/personal-expense-tracker/{v3ReqId}/v0001.json", status = "added", sha = "v3sha" } });
            if (url.Contains("/pulls/99/files"))
                return JsonResp(new[] { new { filename = $"requirements/approved/personal-expense-tracker/{v3UntrustedId}/v0001.json", status = "added", sha = "badsha" } });
            if (url.Contains("/pulls/11") && req.Method == HttpMethod.Get)
                return JsonResp(new { number = 11, merged = true, merge_commit_sha = "petmerge777", @base = new { @ref = "main", repo = new { id = 1488766833L } }, head = new { sha = "peth", repo = new { id = 1488766833L } }, user = new { id = 120291698L, login = "huynhngocsonuit2000github" }, merged_by = new { id = 120291698L, login = "huynhngocsonuit2000github" } });
            if (url.Contains("/pulls/12") && req.Method == HttpMethod.Get)
                return JsonResp(new { number = 12, merged = true, merge_commit_sha = "v3merge888", @base = new { @ref = "main", repo = new { id = 1488766833L } }, head = new { sha = "v3h", repo = new { id = 1488766833L } }, user = new { id = 120291698L, login = "huynhngocsonuit2000github" }, merged_by = new { id = 120291698L, login = "huynhngocsonuit2000github" } });
            if (url.Contains("/pulls/99") && req.Method == HttpMethod.Get)
                return JsonResp(new { number = 99, merged = true, merge_commit_sha = "badmerge999", @base = new { @ref = "main", repo = new { id = 1488766833L } }, head = new { sha = "badh", repo = new { id = 999999L } }, user = new { id = 999L, login = "forker" }, merged_by = new { id = 999L, login = "forker" } });

            if (url.Contains("/commits/"))
            {
                var afterCommits = url.Split("/commits/").Last();
                var commitId = afterCommits.Split('/').First();
                var isBad = commitId.Contains("bad");
                var isV3 = commitId.Contains("v3");
                var prNum = isBad ? 99 : (isV3 ? 12 : 11);
                if (url.EndsWith("/pulls"))
                    return JsonResp(new[] { new { number = prNum, merge_commit_sha = commitId, @base = new { @ref = "main", repo = new { id = 1488766833L } }, head = new { repo = new { id = isBad ? 999999L : 1488766833L } }, user = new { id = isBad ? 999L : 120291698L, login = isBad ? "forker" : "huynhngocsonuit2000github" }, merged_by = new { id = isBad ? 999L : 120291698L, login = isBad ? "forker" : "huynhngocsonuit2000github" } } });
                return JsonResp(new { sha = commitId, parents = new[] { new { sha = "parentsha" } } });
            }
            if (url.EndsWith("/repos/huynhngocsonuit2000github/personal-expense-tracker") && req.Method == HttpMethod.Get)
                return JsonResp(new { id = 1493575215L, html_url = "https://github.com/huynhngocsonuit2000github/personal-expense-tracker", default_branch = "main", @private = false });
            if (url.Contains("/repos/huynhngocsonuit2000github/personal-expense-tracker/git/ref/heads/main"))
                return JsonResp(new { @object = new { sha = petHeadSha } });
            if (url.EndsWith("/repos/huynhngocsonuit2000github/application-factory-knowledge/git/refs") && req.Method == HttpMethod.Post)
                return new HttpResponseMessage(HttpStatusCode.InternalServerError) { Content = new StringContent("""{"message":"Simulated metadata PR transient error"}""") };
            return JsonResp(new { });
        };

        var jiraIssuesCreated = new List<(string Key, string Json)>();
        var jiraLinksCreated = new List<(string Inward, string Outward)>();
        var liveIssueLinks = new Dictionary<string, List<object>>();
        int issueSeq = 0;
        var failSecondCreateOnce = true;

        _factory.JiraMock.CustomResponder = async (req, ct) =>
        {
            var path = req.RequestUri!.AbsolutePath;
            var body = req.Content is null ? "" : await req.Content.ReadAsStringAsync(ct);
            if (path.EndsWith("/rest/api/3/myself"))
                return JsonResp(new { accountId = "acct-son-123", displayName = "Son Huynh" });
            if (path.EndsWith("/rest/api/3/project/PERSONAL"))
                return JsonResp(new { id = "10036", key = "PERSONAL", name = "Personal Expense Tracker", issueTypes = new[] { new { name = "Task" }, new { name = "Epic" } } });
            if (path.EndsWith("/statuses"))
                return JsonResp(new[] { new { statuses = new[] { new { name = "To Do" } } } });
            if (path.EndsWith("/issueLinkType"))
                return JsonResp(new { issueLinkTypes = new[] { new { name = "Blocks" } } });
            if (path.EndsWith("/rest/api/3/search/jql"))
            {
                foreach (var item in jiraIssuesCreated)
                {
                    if (body.Contains($"fc-ref-"))
                    {
                        using var doc = JsonDocument.Parse(item.Json);
                        var labels = doc.RootElement.GetProperty("fields").GetProperty("labels").EnumerateArray().Select(e => e.GetString()!).ToArray();
                        if (labels.Any(l => l.StartsWith("fc-ref-") && body.Contains(l)))
                        {
                            return JsonResp(new { issues = new[] { new { id = item.Key, key = item.Key, fields = new { summary = doc.RootElement.GetProperty("fields").GetProperty("summary").GetString(), status = new { name = "To Do" }, issuetype = new { name = "Task" }, labels } } } });
                        }
                    }
                }
                return JsonResp(new { issues = Array.Empty<object>() });
            }
            if (path == "/rest/api/3/issue" && req.Method == HttpMethod.Post)
            {
                if (jiraIssuesCreated.Count == 1 && failSecondCreateOnce)
                {
                    failSecondCreateOnce = false;
                    return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable) { Content = new StringContent("""{"errorMessages":["Transient Jira 503"]}""") };
                }
                var key = $"PERSONAL-{++issueSeq}";
                jiraIssuesCreated.Add((key, body));
                liveIssueLinks[key] = [];
                return JsonResp(new { id = $"{2000 + issueSeq}", key }, HttpStatusCode.Created);
            }
            if (path.StartsWith("/rest/api/3/issue/"))
            {
                var k = path.Split('/').Last();
                liveIssueLinks.TryGetValue(k, out var links);
                return JsonResp(new { id = "2001", key = k, fields = new { summary = "Task", status = new { name = "To Do" }, issuetype = new { name = "Task" }, labels = Array.Empty<string>(), issuelinks = links ?? [] } });
            }
            if (path == "/rest/api/3/issueLink" && req.Method == HttpMethod.Post)
            {
                using var doc = JsonDocument.Parse(body);
                var inward = doc.RootElement.GetProperty("inwardIssue").GetProperty("key").GetString()!;
                var outward = doc.RootElement.GetProperty("outwardIssue").GetProperty("key").GetString()!;
                jiraLinksCreated.Add((inward, outward));
                return new HttpResponseMessage(HttpStatusCode.Created);
            }
            return JsonResp(new { });
        };

        // 1. Discover & verify onboard personal-expense-tracker
        var disc = await onboarding.DiscoverAsync(forceRefresh: true);
        await onboarding.VerifyOrCreateGitHubAsync(new OnboardingGitHubRequest(
            "personal-expense-tracker", "link", "https://github.com/huynhngocsonuit2000github/personal-expense-tracker",
            null, null, "public", "main", credId));
        await onboarding.VerifyOrCreateJiraAsync(new OnboardingJiraRequest(
            "personal-expense-tracker", "link", "PERSONAL", "Personal Expense Tracker", "PERSONAL"));
        var onboarded = await onboarding.CompleteOnboardingAsync(new CompleteOnboardingRequest(
            ProjectId: "personal-expense-tracker",
            KnowledgeSourceId: disc.Source.Id,
            IsExecutionEnabled: false,
            AllowPublicStatusDisclosure: true));
        Assert.True(onboarded.Success);

        // Simulated metadata outbox failure stays visible without blocking local Jira workflow
        var metaFail = await onboarding.SyncMetadataOutboxAsync("personal-expense-tracker");
        Assert.False(metaFail.Success);

        // Background polling cycle (`discoverOnly: true`) only discovers; zero Jira writes!
        var v3Check = ApprovedRequirementValidator.ValidatePayload(v3Json);
        Assert.True(v3Check.IsValid, "v3Json invalid: " + string.Join("; ", v3Check.Errors));
        var pollRes = await sync.SyncNowAsync(validateOnly: false, ct: CancellationToken.None, discoverOnly: true);
        Assert.Empty(jiraIssuesCreated);

        await using (var db = await dbFactory.CreateDbContextAsync())
        {
            var allReqs = await db.IncomingRequirements.Select(r => $"{r.RequirementId}:{r.UnifiedStatus}:{r.LastError}").ToListAsync();
            var diag = string.Join(" || ", allReqs) + " :: MSGS=" + string.Join(" | ", pollRes.Messages);

            var petReq = await db.IncomingRequirements.FirstOrDefaultAsync(r => r.RequirementId == "REQ-2e6527c7-d070-4312-957c-92e150e61439");
            Assert.True(petReq is not null, diag);
            Assert.Equal("Ready for Review", petReq!.UnifiedStatus);
            Assert.Equal("a8a6a997671e9a4fe579677a79ca25f4e057cf9f7fd670a7658bde696c4b1536", petReq.PayloadHash);

            var v3Req = await db.IncomingRequirements.FirstOrDefaultAsync(r => r.RequirementId == v3ReqId);
            Assert.True(v3Req is not null, diag);
            Assert.Equal("Ready for Review", v3Req!.UnifiedStatus);
            Assert.Equal("3.0", v3Req.SchemaVersion);

            var badReq = await db.IncomingRequirements.FirstOrDefaultAsync(r => r.RequirementId == v3UntrustedId);
            Assert.True(badReq is not null, diag);
            Assert.False(badReq!.ProvenanceVerified);
            Assert.Equal("Failed", badReq.UnifiedStatus);
        }

        // 2. Dry Run Personal Expense Tracker -> 13 issues, 22 links, 6 waves, persisted fingerprint
        var petDry1 = await sync.SyncNowAsync(validateOnly: true, ct: CancellationToken.None, projectId: "personal-expense-tracker", requirementId: "REQ-2e6527c7-d070-4312-957c-92e150e61439");
        Assert.True(petDry1.Success);
        Assert.Equal(13, petDry1.PlannedJiraTicketsCount);
        Assert.Equal(22, petDry1.Previews![0].DependencyLinkCount);
        Assert.Equal(6, petDry1.Previews[0].WaveCount);
        Assert.Equal(petHeadSha, petDry1.Previews[0].SourceCommit);

        // 3. Stale Dry Run invalidation: simulate remote HEAD moving forward before Sync -> Sync blocks until re-reviewed!
        petHeadSha = "ffff2222bbbb3333cccc4444dddd5555eeee7777";
        var staleSync = await sync.SyncNowAsync(validateOnly: false, ct: CancellationToken.None, projectId: "personal-expense-tracker", requirementId: "REQ-2e6527c7-d070-4312-957c-92e150e61439");
        Assert.Equal(0, staleSync.CreatedCount);
        Assert.Empty(jiraIssuesCreated);

        // Re-review refreshes fingerprint with new commit
        var petDry2 = await sync.SyncNowAsync(validateOnly: true, ct: CancellationToken.None, projectId: "personal-expense-tracker", requirementId: "REQ-2e6527c7-d070-4312-957c-92e150e61439");
        Assert.True(petDry2.Success);
        Assert.NotEqual(petDry1.Previews[0].ReviewedFingerprint, petDry2.Previews![0].ReviewedFingerprint);

        // 4. Partial Failure + Recovery: first Sync fails on issue #2 (503), keeps issue #1 recorded, Retry recovers exact 13 issues & 22 links without duplicate #1!
        var partialSync = await sync.SyncNowAsync(validateOnly: false, ct: CancellationToken.None, projectId: "personal-expense-tracker", requirementId: "REQ-2e6527c7-d070-4312-957c-92e150e61439");
        Assert.False(partialSync.Success);
        Assert.Equal(1, partialSync.FailedCount);
        Assert.Single(jiraIssuesCreated); // PERSONAL-1 created before transient 503

        var recovered = await sync.RetryEligibleAsync(CancellationToken.None, "personal-expense-tracker");
        Assert.True(recovered.Success, string.Join("; ", recovered.Messages));
        Assert.Equal(13, jiraIssuesCreated.Count); // Exact 13 total issues!
        Assert.Equal(22, jiraLinksCreated.Count); // Exact 22 Blocks links (blocker -> blocked)!

        // 5. New V3 requirement resolves repo/commit & creates 1 ticket cleanly via HTTP Sync endpoint, auto-flushing consented Pending metadata outbox
        var v3Dry = await sync.SyncNowAsync(validateOnly: true, ct: CancellationToken.None, projectId: "personal-expense-tracker", requirementId: v3ReqId);
        Assert.True(v3Dry.Success);
        Assert.Equal("Ready to Sync", v3Dry.Previews![0].UnifiedStatus);

        Guid v3DbId;
        await using (var db = await dbFactory.CreateDbContextAsync())
        {
            v3DbId = (await db.IncomingRequirements.FirstAsync(r => r.RequirementId == v3ReqId)).Id;
        }
        using var httpClient = _factory.CreateClient(new Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactoryClientOptions { HandleCookies = true });
        var sess0 = await httpClient.GetFromJsonAsync<JsonElement>("/api/v1/session");
        if (sess0.GetProperty("setupRequired").GetBoolean())
            await httpClient.PostAsJsonAsync("/api/v1/session/setup", new { username = "admin", password = "StrongPassword123!" });
        else if (!sess0.TryGetProperty("authenticated", out var authEl) || !authEl.GetBoolean())
            await httpClient.PostAsJsonAsync("/api/v1/session/login", new { username = "admin", password = "StrongPassword123!" });
        var sess1 = await httpClient.GetAsync("/api/v1/session");
        var xsrfLine = sess1.Headers.GetValues("Set-Cookie").First(s => s.StartsWith("XSRF-TOKEN="));
        httpClient.DefaultRequestHeaders.Add("X-XSRF-TOKEN", Uri.UnescapeDataString(xsrfLine.Split(';')[0].Substring("XSRF-TOKEN=".Length)));

        var v3SyncResp = await httpClient.PostAsJsonAsync($"/api/v2/requirements/incoming/{v3DbId}/sync", new { });
        Assert.Equal(HttpStatusCode.OK, v3SyncResp.StatusCode);
        var v3Sync = (await v3SyncResp.Content.ReadFromJsonAsync<SyncRunReportDto>())!;
        Assert.True(v3Sync.Success);
        Assert.Equal(1, v3Sync.CreatedCount);
        Assert.Contains(v3Sync.Messages, m => m.StartsWith("Metadata sync (personal-expense-tracker)", StringComparison.Ordinal));
    }

    private static HttpResponseMessage JsonResp(object body, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status) { Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json") };
}
