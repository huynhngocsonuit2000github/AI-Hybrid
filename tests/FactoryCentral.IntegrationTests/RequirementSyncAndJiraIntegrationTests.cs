using System.Net;
using System.Text;
using System.Text.Json;
using FactoryCentral.Domain.Requirements;
using FactoryCentral.Infrastructure.GitHub;
using FactoryCentral.Infrastructure.Persistence;
using FactoryCentral.Infrastructure.Requirements;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace FactoryCentral.IntegrationTests;

public class RequirementSyncAndJiraIntegrationTests : IClassFixture<FactoryWebApplicationFactory>
{
    private static readonly byte[] RealEntertainmentBytes = File.ReadAllBytes(Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "tests", "Fixtures", "entertainment-req-v1.json")));
    private static readonly string RealEntertainmentJson = Encoding.UTF8.GetString(RealEntertainmentBytes);
    private readonly FactoryWebApplicationFactory _factory;

    public RequirementSyncAndJiraIntegrationTests(FactoryWebApplicationFactory factory)
    {
        _factory = factory;
    }

    private static GitHubCommitProvenance CreateValidPrProvenance(int prNumber = 2) => new(
        Found: true,
        Sha: "66cdeb83ccd7cbc2fa450662f26afb66aeb2d7eb",
        AuthorLogin: "huynhngocsonuit2000github",
        CommitterLogin: "web-flow",
        CommitAuthorName: "Son Huynh",
        CommitAuthorEmail: "hidden@users.noreply.github.com",
        SignatureVerified: false,
        SignatureReason: "unsigned",
        HtmlUrl: null,
        CommittedAt: "2026-12-11T15:50:00Z",
        RepositoryId: 1488766833,
        AuthorId: 120291698,
        PullRequestNumber: prNumber,
        PullRequestMerged: true,
        PullRequestBaseRef: "main",
        PullRequestBaseRepoId: 1488766833,
        PullRequestHeadRepoId: 1488766833,
        PullRequestUserId: 120291698,
        PullRequestUserLogin: "huynhngocsonuit2000github",
        MergedById: 120291698,
        MergedByLogin: "huynhngocsonuit2000github",
        MergeCommitSha: "66cdeb83ccd7cbc2fa450662f26afb66aeb2d7eb",
        MergeCommitParentCount: 1,
        FileBlobSha: "blob0001",
        PullRequestChangedFileCount: 1,
        PullRequestFileStatus: "added",
        FileAbsentInMergeParent: true,
        PullRequestHeadFileBlobSha: "blob0001");

    [Fact]
    public async Task RealEntertainmentRequirement_DryRunAndProvisioning_CreatesExactThreeFeatureTicketsAndBlocksLinks_WithManualGate()
    {
        var dbFactory = _factory.Services.GetRequiredService<IDbContextFactory<FactoryCentralDbContext>>();
        var sync = _factory.Services.GetRequiredService<RequirementSyncService>();
        var projId = "entertainment";

        await sync.UpsertJiraMappingAsync(null, new JiraMappingUpsertInput(
            ProjectId: projId,
            JiraProjectKey: "ENT",
            EpicIssueType: "Epic",
            TaskIssueType: "Task",
            InitialStatus: "To Do",
            DependencyLinkType: "Blocks",
            ReadyForAiStatus: "To Do",
            ReadyForAiLabel: "ready-for-ai",
            CreateParentEpic: false,
            IsActive: true));

        int issueSeq = 100;
        var createdPayloads = new List<string>();
        var createdLinks = new List<(string Inward, string Outward, string Type)>();
        var storedEnt101Links = new List<object>();

        _factory.JiraMock.RecordedRequests.Clear();
        _factory.JiraMock.CustomResponder = async (req, ct) =>
        {
            var path = req.RequestUri!.AbsolutePath;
            var body = req.Content is null ? "" : await req.Content.ReadAsStringAsync(ct);

            if (path.EndsWith("/rest/api/3/project/ENT"))
                return JsonResp(new { key = "ENT", name = "Entertainment", issueTypes = new[] { new { name = "Task" }, new { name = "Story" } } });
            if (path.EndsWith("/rest/api/3/project/ENT/statuses"))
                return JsonResp(new[] { new { statuses = new[] { new { name = "To Do" }, new { name = "In Progress" } } } });
            if (path.EndsWith("/rest/api/3/issueLinkType"))
                return JsonResp(new { issueLinkTypes = new[] { new { name = "Blocks" } } });
            if (path.EndsWith("/rest/api/3/search/jql"))
                return JsonResp(new { issues = Array.Empty<object>() });
            if (path == "/rest/api/3/issue" && req.Method == HttpMethod.Post)
            {
                createdPayloads.Add(body);
                var key = $"ENT-{++issueSeq}";
                return JsonResp(new { id = $"{issueSeq}", key }, HttpStatusCode.Created);
            }
            if (path.StartsWith("/rest/api/3/issue/ENT-") && req.Method == HttpMethod.Get)
            {
                var k = path.Split('/').Last();
                return JsonResp(new
                {
                    id = "1",
                    key = k,
                    fields = new
                    {
                        summary = "Feature",
                        status = new { name = "To Do" },
                        issuetype = new { name = "Task" },
                        labels = new[] { "factory-requirement" },
                        issuelinks = k == "ENT-101" ? storedEnt101Links.ToArray() : Array.Empty<object>()
                    }
                });
            }
            if (path == "/rest/api/3/issueLink" && req.Method == HttpMethod.Post)
            {
                using var ldoc = JsonDocument.Parse(body);
                var outward = ldoc.RootElement.GetProperty("outwardIssue").GetProperty("key").GetString()!;
                var inward = ldoc.RootElement.GetProperty("inwardIssue").GetProperty("key").GetString()!;
                var type = ldoc.RootElement.GetProperty("type").GetProperty("name").GetString()!;
                createdLinks.Add((inward, outward, type));
                if (inward == "ENT-101")
                    storedEnt101Links.Add(new { id = $"lnk-{storedEnt101Links.Count + 1}", type = new { name = type }, outwardIssue = new { key = outward } });
                return new HttpResponseMessage(HttpStatusCode.Created);
            }

            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{}") };
        };

        var cfg = new RequirementSourceConfig
        {
            RepoOwner = "huynhngocsonuit2000github",
            RepoName = "application-factory-knowledge",
            ExpectedRepositoryId = 1488766833,
            Branch = "main",
            AuthorizedPublishersJson = "[\"huynhngocsonuit2000github\"]",
            AuthorizedActorIdsJson = "[120291698]",
            RequireMergedPrProvenance = true,
            RequireCommitSignature = false
        };
        var provenance = CreateValidPrProvenance(2);
        var gitHubPath = "requirements/approved/entertainment/REQ-8cc6f4a5-ab6e-430e-9535-22a4aef712fb/v0001.json";

        // Dry run validates canonical bytes, PR provenance, DAG without touching Jira!
        var dry = await sync.ProcessApprovedFileAsync(cfg, gitHubPath, RealEntertainmentJson, provenance, validateOnly: true, rawBytes: RealEntertainmentBytes);
        Assert.True(dry.Validated, dry.Message);
        Assert.False(dry.Provisioned);
        Assert.Empty(createdPayloads);

        // Live sync creates EXACTLY 3 feature tickets (TASK-001, TASK-002, TASK-003) and 2 Blocks links (ENT-101 blocks ENT-102 and ENT-103)
        var live = await sync.ProcessApprovedFileAsync(cfg, gitHubPath, RealEntertainmentJson, provenance, validateOnly: false, rawBytes: RealEntertainmentBytes);
        Assert.True(live.Provisioned, live.Message);
        Assert.Equal(RequirementProcessingState.Completed, live.State);
        Assert.Equal(3, createdPayloads.Count);
        using var firstDoc = JsonDocument.Parse(createdPayloads[0]);
        var firstFields = firstDoc.RootElement.GetProperty("fields");
        Assert.Equal("[TASK-001] Google Login & Authentication", firstFields.GetProperty("summary").GetString());
        var firstDesc = JsonSerializer.Serialize(firstFields.GetProperty("description"));
        Assert.Contains("Deliverable:", firstDesc);
        Assert.Contains("Technical Requirements:", firstDesc);
        Assert.Contains("Acceptance Criteria:", firstDesc);
        Assert.Contains("Testing Instructions:", firstDesc);
        Assert.All(createdPayloads, p => Assert.DoesNotContain("ready-for-ai", p, StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(_factory.JiraMock.RecordedRequests, r => r.Path.Contains("/transitions"));

        Assert.Equal(2, createdLinks.Count);
        Assert.Contains(createdLinks, l => l.Inward == "ENT-101" && l.Outward == "ENT-102" && l.Type == "Blocks");
        Assert.Contains(createdLinks, l => l.Inward == "ENT-101" && l.Outward == "ENT-103" && l.Type == "Blocks");

        // Re-running duplicate requirement creates ZERO additional Jira tickets!
        createdPayloads.Clear();
        createdLinks.Clear();
        var dup = await sync.ProcessApprovedFileAsync(cfg, gitHubPath, RealEntertainmentJson, provenance, validateOnly: false, rawBytes: RealEntertainmentBytes);
        Assert.Equal(RequirementProcessingState.Completed, dup.State);
        Assert.Empty(createdPayloads);
        Assert.Empty(createdLinks);
    }

    [Fact]
    public async Task AmbiguousLostHttpResponse_ReconcilesExistingTicketViaJqlWithoutDuplication()
    {
        var sync = _factory.Services.GetRequiredService<RequirementSyncService>();
        var dbFactory = _factory.Services.GetRequiredService<IDbContextFactory<FactoryCentralDbContext>>();
        var projId = $"amb-{Guid.NewGuid():N}"[..12];

        await sync.UpsertJiraMappingAsync(null, new JiraMappingUpsertInput(
            ProjectId: projId, JiraProjectKey: "AMB", CreateParentEpic: false, IsActive: true));

        var rawDict = JsonSerializer.Deserialize<Dictionary<string, object?>>(RealEntertainmentJson)!;
        var reqId = $"REQ-{Guid.NewGuid():D}";
        rawDict["id"] = reqId;
        rawDict["projectId"] = projId;
        var withoutHash = JsonSerializer.Serialize(rawDict);
        var hash = CanonicalJsonHasher.ComputePayloadHash(withoutHash);
        rawDict["payloadHash"] = hash;
        rawDict["approval"] = new Dictionary<string, object?>
        {
            ["method"] = "chatgpt-explicit",
            ["approvedAt"] = "2026-12-11T15:48:06Z",
            ["statement"] = CanonicalJsonHasher.BuildApprovalStatement(reqId, 1, hash),
            ["approvedPayloadHash"] = hash
        };
        var rawJson = JsonSerializer.Serialize(rawDict);

        var expectedCorrTask1 = CanonicalJsonHasher.ComputeCorrelationKey(projId, reqId, 1, "TASK-001");
        int searchCallsForTask1 = 0;
        int createCalls = 0;
        int seq = 201;

        _factory.JiraMock.CustomResponder = async (req, ct) =>
        {
            var path = req.RequestUri!.AbsolutePath;
            var body = req.Content is null ? "" : await req.Content.ReadAsStringAsync(ct);

            if (path.EndsWith("/rest/api/3/project/AMB"))
                return JsonResp(new { key = "AMB", name = "Ambiguous Test", issueTypes = new[] { new { name = "Task" } } });
            if (path.EndsWith("/rest/api/3/project/AMB/statuses"))
                return JsonResp(new[] { new { statuses = new[] { new { name = "To Do" } } } });
            if (path.EndsWith("/rest/api/3/issueLinkType"))
                return JsonResp(new { issueLinkTypes = new[] { new { name = "Blocks" } } });

            if (path.EndsWith("/rest/api/3/search/jql"))
            {
                if (body.Contains(expectedCorrTask1))
                {
                    searchCallsForTask1++;
                    if (searchCallsForTask1 == 1)
                        return JsonResp(new { issues = Array.Empty<object>() });
                    return JsonResp(new
                    {
                        issues = new[]
                        {
                            new
                            {
                                id = "201",
                                key = "AMB-201",
                                fields = new { summary = "[TASK-001]", status = new { name = "To Do" }, issuetype = new { name = "Task" }, labels = new[] { $"fc-ref-{expectedCorrTask1}" } }
                            }
                        }
                    });
                }
                return JsonResp(new { issues = Array.Empty<object>() });
            }

            if (path == "/rest/api/3/issue" && req.Method == HttpMethod.Post)
            {
                createCalls++;
                if (createCalls == 1)
                    throw new HttpRequestException("Simulated socket reset after Jira created AMB-201");
                var key = $"AMB-{++seq}";
                return JsonResp(new { id = $"{seq}", key }, HttpStatusCode.Created);
            }

            if (path.StartsWith("/rest/api/3/issue/"))
            {
                var k = path.Split('/').Last();
                return JsonResp(new { id = "2", key = k, fields = new { summary = "Task", status = new { name = "To Do" }, issuetype = new { name = "Task" }, labels = Array.Empty<string>() } });
            }
            if (path == "/rest/api/3/issueLink")
                return new HttpResponseMessage(HttpStatusCode.Created);

            return JsonResp(new { });
        };

        var cfg = new RequirementSourceConfig
        {
            RepoOwner = "huynhngocsonuit2000github",
            RepoName = "application-factory-knowledge",
            ExpectedRepositoryId = 1488766833,
            Branch = "main",
            AuthorizedPublishersJson = "[\"huynhngocsonuit2000github\"]",
            AuthorizedActorIdsJson = "[120291698]",
            RequireMergedPrProvenance = true
        };
        var provenance = CreateValidPrProvenance(2);

        var res = await sync.ProcessApprovedFileAsync(cfg, $"requirements/approved/{projId}/{reqId}/v0001.json", rawJson, provenance, validateOnly: false);
        Assert.True(res.Provisioned, res.Message);
        Assert.Equal(RequirementProcessingState.Completed, res.State);
        Assert.Equal(3, createCalls); // 1 timed out for TASK-001 + 2 created for TASK-002 & TASK-003 (zero duplicate create for TASK-001)

        await using var db = await dbFactory.CreateDbContextAsync();
        var tickets = await db.RequirementJiraTickets.Where(t => t.RequirementId == reqId).ToListAsync();
        Assert.Equal(3, tickets.Count);
        Assert.Contains(tickets, t => t.TaskId == "TASK-001" && t.JiraIssueKey == "AMB-201");
        Assert.Contains(tickets, t => t.TaskId == "TASK-002" && t.JiraIssueKey == "AMB-202");
        Assert.Contains(tickets, t => t.TaskId == "TASK-003" && t.JiraIssueKey == "AMB-203");
    }

    [Fact]
    public async Task InvalidJiraMapping_HaltsIntoManualInterventionWithoutCreatingTickets()
    {
        var sync = _factory.Services.GetRequiredService<RequirementSyncService>();
        var projId = $"bad-{Guid.NewGuid():N}"[..12];

        await sync.UpsertJiraMappingAsync(null, new JiraMappingUpsertInput(
            ProjectId: projId, JiraProjectKey: "BAD", TaskIssueType: "NonExistentType", IsActive: true));

        _factory.JiraMock.CustomResponder = (req, _) =>
        {
            var path = req.RequestUri!.AbsolutePath;
            if (path.EndsWith("/rest/api/3/project/BAD"))
                return Task.FromResult(JsonResp(new { key = "BAD", name = "Bad Project", issueTypes = new[] { new { name = "Task" } } }));
            if (path.EndsWith("/rest/api/3/project/BAD/statuses"))
                return Task.FromResult(JsonResp(new[] { new { statuses = new[] { new { name = "To Do" } } } }));
            if (path.EndsWith("/rest/api/3/issueLinkType"))
                return Task.FromResult(JsonResp(new { issueLinkTypes = new[] { new { name = "Blocks" } } }));
            return Task.FromResult(JsonResp(new { }));
        };

        var rawDict = JsonSerializer.Deserialize<Dictionary<string, object?>>(RealEntertainmentJson)!;
        var reqId = $"REQ-{Guid.NewGuid():D}";
        rawDict["id"] = reqId;
        rawDict["projectId"] = projId;
        var hash = CanonicalJsonHasher.ComputePayloadHash(JsonSerializer.Serialize(rawDict));
        rawDict["payloadHash"] = hash;
        rawDict["approval"] = new Dictionary<string, object?>
        {
            ["method"] = "chatgpt-explicit",
            ["approvedAt"] = "2026-12-11T15:48:06Z",
            ["statement"] = CanonicalJsonHasher.BuildApprovalStatement(reqId, 1, hash),
            ["approvedPayloadHash"] = hash
        };

        var cfg = new RequirementSourceConfig
        {
            RepoOwner = "huynhngocsonuit2000github",
            RepoName = "application-factory-knowledge",
            ExpectedRepositoryId = 1488766833,
            Branch = "main",
            AuthorizedPublishersJson = "[\"huynhngocsonuit2000github\"]",
            AuthorizedActorIdsJson = "[120291698]",
            RequireMergedPrProvenance = true
        };
        var provenance = CreateValidPrProvenance(2);

        var res = await sync.ProcessApprovedFileAsync(cfg, $"requirements/approved/{projId}/{reqId}/v0001.json",
            JsonSerializer.Serialize(rawDict), provenance, validateOnly: false);

        Assert.False(res.Provisioned);
        Assert.Equal(RequirementProcessingState.ManualInterventionRequired, res.State);
        Assert.Contains("Invalid Jira mapping", res.Message);
    }

    private static HttpResponseMessage JsonResp(object obj, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status)
        {
            Content = new StringContent(JsonSerializer.Serialize(obj), Encoding.UTF8, "application/json")
        };
}
