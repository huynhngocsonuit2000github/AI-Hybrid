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
    private static readonly string ValidExampleJson = File.ReadAllText(@"D:\AI-Hybrid\contracts\requirement.approved.example.json");
    private readonly FactoryWebApplicationFactory _factory;

    public RequirementSyncAndJiraIntegrationTests(FactoryWebApplicationFactory factory)
    {
        _factory = factory;
    }

    private static string BuildUniqueRequirement(string reqId, int version, int? supersedesVersion, out string payloadHash)
    {
        var dict = JsonSerializer.Deserialize<Dictionary<string, object?>>(ValidExampleJson)!;
        dict["id"] = reqId;
        dict["version"] = version;
        dict["supersedesVersion"] = supersedesVersion;
        var withoutHash = JsonSerializer.Serialize(dict);
        payloadHash = CanonicalJsonHasher.ComputePayloadHash(withoutHash);
        dict["payloadHash"] = payloadHash;
        return JsonSerializer.Serialize(dict);
    }

    [Fact]
    public async Task Provisioning_CreatesEpicTasksLinks_PreservesManualReviewGate_AndPreventsDuplicates()
    {
        var dbFactory = _factory.Services.GetRequiredService<IDbContextFactory<FactoryCentralDbContext>>();
        var sync = _factory.Services.GetRequiredService<RequirementSyncService>();
        var projId = $"proj-{Guid.NewGuid():N}"[..12];

        // Configure Jira mapping with manual review gate
        await sync.UpsertJiraMappingAsync(null, new JiraMappingUpsertInput(
            ProjectId: projId,
            JiraProjectKey: "HWT",
            EpicIssueType: "Epic",
            TaskIssueType: "Task",
            InitialStatus: "To Do",
            DependencyLinkType: "Blocks",
            ReadyForAiStatus: "To Do",
            ReadyForAiLabel: "ready-for-ai",
            CreateParentEpic: true,
            IsActive: true));

        int issueSeq = 100;
        var createdPayloads = new List<string>();

        _factory.JiraMock.RecordedRequests.Clear();
        _factory.JiraMock.CustomResponder = async (req, ct) =>
        {
            var path = req.RequestUri!.AbsolutePath;
            var body = req.Content is null ? "" : await req.Content.ReadAsStringAsync(ct);

            if (path.EndsWith("/rest/api/3/project/HWT"))
                return JsonResp(new { key = "HWT", name = "Hybrid Test", issueTypes = new[] { new { name = "Epic" }, new { name = "Task" } } });
            if (path.EndsWith("/rest/api/3/project/HWT/statuses"))
                return JsonResp(new[] { new { statuses = new[] { new { name = "To Do" }, new { name = "In Progress" } } } });
            if (path.EndsWith("/rest/api/3/issueLinkType"))
                return JsonResp(new { issueLinkTypes = new[] { new { name = "Blocks" } } });
            if (path.EndsWith("/rest/api/3/search/jql"))
                return JsonResp(new { issues = Array.Empty<object>() });
            if (path == "/rest/api/3/issue" && req.Method == HttpMethod.Post)
            {
                createdPayloads.Add(body);
                var key = $"HWT-{++issueSeq}";
                return JsonResp(new { id = $"{issueSeq}", key }, HttpStatusCode.Created);
            }
            if (path.StartsWith("/rest/api/3/issue/HWT-") && req.Method == HttpMethod.Get)
            {
                var k = path.Split('/').Last();
                return JsonResp(new
                {
                    id = "1",
                    key = k,
                    fields = new { summary = "Task", status = new { name = "To Do" }, issuetype = new { name = "Task" }, labels = new[] { "factory-requirement" } }
                });
            }
            if (path == "/rest/api/3/issueLink" && req.Method == HttpMethod.Post)
                return new HttpResponseMessage(HttpStatusCode.Created);

            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{}") };
        };

        // Build requirement matching projId
        var rawDict = JsonSerializer.Deserialize<Dictionary<string, object?>>(ValidExampleJson)!;
        var reqId = $"REQ-{Guid.NewGuid():D}";
        rawDict["id"] = reqId;
        rawDict["projectId"] = projId;
        rawDict["payloadHash"] = CanonicalJsonHasher.ComputePayloadHash(JsonSerializer.Serialize(rawDict));
        var rawJson = JsonSerializer.Serialize(rawDict);

        var cfg = new RequirementSourceConfig
        {
            RepoOwner = "huynhngocsonuit2000github",
            RepoName = "application-factory-knowledge",
            Branch = "main",
            AuthorizedPublishersJson = "[\"huynhngocsonuit2000github\"]",
            RequireCommitSignature = false
        };
        var provenance = new GitHubCommitProvenance(true, new string('c', 40), "huynhngocsonuit2000github", "web-flow",
            "Author", "a@example.com", false, null, null, null);
        var gitHubPath = $"requirements/approved/{projId}/{reqId}/v0001.json";

        // Dry run validates without touching Jira!
        var dry = await sync.ProcessApprovedFileAsync(cfg, gitHubPath, rawJson, provenance, validateOnly: true);
        Assert.True(dry.Validated);
        Assert.False(dry.Provisioned);
        Assert.Empty(createdPayloads);

        // Live sync creates Epic + 2 Tasks (3 POST /issue calls) + 1 dependency link, and NEVER sends ready-for-ai or transitions!
        var live = await sync.ProcessApprovedFileAsync(cfg, gitHubPath, rawJson, provenance, validateOnly: false);
        Assert.True(live.Provisioned);
        Assert.Equal(RequirementProcessingState.Completed, live.State);
        Assert.Equal(3, createdPayloads.Count);
        Assert.All(createdPayloads, p => Assert.DoesNotContain("ready-for-ai", p, StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(_factory.JiraMock.RecordedRequests, r => r.Path.Contains("/transitions"));
        Assert.Contains(_factory.JiraMock.RecordedRequests, r => r.Path == "/rest/api/3/issueLink");

        // Re-running duplicate requirement creates ZERO additional Jira tickets!
        createdPayloads.Clear();
        var dup = await sync.ProcessApprovedFileAsync(cfg, gitHubPath, rawJson, provenance, validateOnly: false);
        Assert.Equal(RequirementProcessingState.Completed, dup.State);
        Assert.Empty(createdPayloads);
    }

    [Fact]
    public async Task AmbiguousLostHttpResponse_ReconcilesExistingTicketViaJqlWithoutDuplication()
    {
        var sync = _factory.Services.GetRequiredService<RequirementSyncService>();
        var dbFactory = _factory.Services.GetRequiredService<IDbContextFactory<FactoryCentralDbContext>>();
        var projId = $"amb-{Guid.NewGuid():N}"[..12];

        await sync.UpsertJiraMappingAsync(null, new JiraMappingUpsertInput(
            ProjectId: projId, JiraProjectKey: "AMB", CreateParentEpic: false, IsActive: true));

        var rawDict = JsonSerializer.Deserialize<Dictionary<string, object?>>(ValidExampleJson)!;
        var reqId = $"REQ-{Guid.NewGuid():D}";
        rawDict["id"] = reqId;
        rawDict["projectId"] = projId;
        rawDict["payloadHash"] = CanonicalJsonHasher.ComputePayloadHash(JsonSerializer.Serialize(rawDict));
        var rawJson = JsonSerializer.Serialize(rawDict);

        var expectedCorrTask1 = CanonicalJsonHasher.ComputeCorrelationKey(projId, reqId, 1, "TASK-001");
        int searchCallsForTask1 = 0;
        int createCalls = 0;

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
                    // Second search after lost HTTP response finds that Jira actually created AMB-201!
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
                return JsonResp(new { id = "202", key = "AMB-202" }, HttpStatusCode.Created);
            }

            if (path.StartsWith("/rest/api/3/issue/"))
                return JsonResp(new { id = "202", key = "AMB-202", fields = new { summary = "[TASK-002]", status = new { name = "To Do" }, issuetype = new { name = "Task" }, labels = Array.Empty<string>() } });
            if (path == "/rest/api/3/issueLink")
                return new HttpResponseMessage(HttpStatusCode.Created);

            return JsonResp(new { });
        };

        var cfg = new RequirementSourceConfig
        {
            RepoOwner = "huynhngocsonuit2000github",
            RepoName = "application-factory-knowledge",
            Branch = "main",
            AuthorizedPublishersJson = "[\"huynhngocsonuit2000github\"]"
        };
        var provenance = new GitHubCommitProvenance(true, new string('d', 40), "huynhngocsonuit2000github", "web-flow",
            "Author", "a@example.com", false, null, null, null);

        var res = await sync.ProcessApprovedFileAsync(cfg, $"requirements/approved/{projId}/{reqId}/v0001.json", rawJson, provenance, validateOnly: false);
        Assert.True(res.Provisioned);
        Assert.Equal(RequirementProcessingState.Completed, res.State);
        Assert.Equal(2, createCalls); // Exactly 1 for TASK-001 (which timed out) + 1 for TASK-002 (never retried TASK-001 create!)

        await using var db = await dbFactory.CreateDbContextAsync();
        var tickets = await db.RequirementJiraTickets.Where(t => t.RequirementId == reqId).ToListAsync();
        Assert.Equal(2, tickets.Count);
        Assert.Contains(tickets, t => t.TaskId == "TASK-001" && t.JiraIssueKey == "AMB-201");
        Assert.Contains(tickets, t => t.TaskId == "TASK-002" && t.JiraIssueKey == "AMB-202");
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

        var rawDict = JsonSerializer.Deserialize<Dictionary<string, object?>>(ValidExampleJson)!;
        var reqId = $"REQ-{Guid.NewGuid():D}";
        rawDict["id"] = reqId;
        rawDict["projectId"] = projId;
        rawDict["payloadHash"] = CanonicalJsonHasher.ComputePayloadHash(JsonSerializer.Serialize(rawDict));

        var cfg = new RequirementSourceConfig
        {
            RepoOwner = "huynhngocsonuit2000github",
            RepoName = "application-factory-knowledge",
            Branch = "main",
            AuthorizedPublishersJson = "[\"huynhngocsonuit2000github\"]"
        };
        var provenance = new GitHubCommitProvenance(true, new string('e', 40), "huynhngocsonuit2000github", "web-flow",
            "Author", "a@example.com", false, null, null, null);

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
