using System.Net;
using System.Text;
using System.Text.Json;
using FactoryCentral.Application.Contracts;
using FactoryCentral.Domain.ControlCenter;
using FactoryCentral.Domain.Requirements;
using FactoryCentral.Infrastructure.Connectivity;
using FactoryCentral.Infrastructure.ControlCenter;
using FactoryCentral.Infrastructure.GitHub;
using FactoryCentral.Infrastructure.Jira;
using FactoryCentral.Infrastructure.Persistence;
using FactoryCentral.Infrastructure.Requirements;
using FactoryCentral.Infrastructure.Security;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;

namespace FactoryCentral.UnitTests;

public sealed class RequirementAutomationPolicyTests : IDisposable
{
    private readonly string _dbPath = Path.Combine(Path.GetTempPath(), $"fc-autopol-{Guid.NewGuid():N}.db");
    private readonly TestDbFactory _factory;
    private readonly IConfiguration _config;
    private readonly FactoryVaultRegistry _vaults;

    public RequirementAutomationPolicyTests()
    {
        var opts = new DbContextOptionsBuilder<FactoryCentralDbContext>().UseSqlite($"Data Source={_dbPath}").Options;
        _factory = new TestDbFactory(opts);
        using var db = _factory.CreateDbContext();
        db.Database.EnsureCreated();

        _config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Factory:ApiKey"] = "unit-test-secret-key-0123456789abcdef",
            ["Factory:JiraBaseUrl"] = "https://example.atlassian.net",
            ["Factory:JiraEmail"] = "bot@example.com",
            ["Factory:JiraApiToken"] = "jira-token"
        }).Build();
        _vaults = new FactoryVaultRegistry(_config);
    }

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        if (File.Exists(_dbPath)) File.Delete(_dbPath);
    }

    [Fact]
    public void AutomationSettings_DefaultDisabled_AndPersistAllCombinationsAcrossStoreInstances()
    {
        var store1 = new ControlCenterStore(_factory);
        var initial = store1.GetAutomationPolicyState();
        Assert.False(initial.AutoSyncApprovedRequirements);
        Assert.False(initial.AutoMarkReadyForAi);
        Assert.False(initial.AutoApproveDeployments);
        Assert.False(initial.DispatchPaused);
        Assert.Equal("Manual Workflow", initial.AutomationMode);

        // Combination 2: Auto Sync ON, Auto Ready OFF
        store1.SetAutoSyncApprovedRequirements(true);
        var store2 = new ControlCenterStore(_factory);
        var state2 = store2.GetAutomationPolicyState();
        Assert.True(state2.AutoSyncApprovedRequirements);
        Assert.False(state2.AutoMarkReadyForAi);
        Assert.Equal("Auto Sync + Manual Ready for AI", state2.AutomationMode);

        // Combination 3: Auto Sync OFF, Auto Ready ON
        store2.SetAutoSyncApprovedRequirements(false);
        store2.SetAutoMarkReadyForAi(true);
        var state3 = new ControlCenterStore(_factory).GetAutomationPolicyState();
        Assert.False(state3.AutoSyncApprovedRequirements);
        Assert.True(state3.AutoMarkReadyForAi);
        Assert.Equal("Manual Sync + Auto Ready for AI", state3.AutomationMode);

        // Combination 4: Auto Sync ON, Auto Ready ON (Dispatch Active vs Paused)
        store2.SetAutoSyncApprovedRequirements(true);
        var state4 = new ControlCenterStore(_factory).GetAutomationPolicyState();
        Assert.Equal("Fully Automated", state4.AutomationMode);

        store2.SetDispatchPaused(true);
        store2.SetAutoApproveDeployments(true);
        var state4Paused = new ControlCenterStore(_factory).GetAutomationPolicyState();
        Assert.True(state4Paused.DispatchPaused);
        Assert.True(state4Paused.AutoApproveDeployments);
        Assert.Equal("Auto Intake (Dispatch Paused)", state4Paused.AutomationMode);
    }

    [Fact]
    public async Task AutoApplyReadyForAi_RespectsProjectExecutionPolicy_AndSkipsRejectedCancelledCompletedTickets()
    {
        var reqDisabledId = Guid.NewGuid();
        var reqEnabledId = Guid.NewGuid();
        var store = new ControlCenterStore(_factory);
        store.SetAutoMarkReadyForAi(true);

        await using (var db = _factory.CreateDbContext())
        {
            db.Projects.AddRange(
                new ProjectConfig
                {
                    Id = Guid.NewGuid(),
                    Name = "proj-disabled",
                    KnowledgeProjectId = "proj-disabled",
                    JiraProjectKey = "DIS",
                    IsExecutionEnabled = false
                },
                new ProjectConfig
                {
                    Id = Guid.NewGuid(),
                    Name = "proj-enabled",
                    KnowledgeProjectId = "proj-enabled",
                    JiraProjectKey = "ENB",
                    IsExecutionEnabled = true
                });

            db.RequirementJiraMappings.AddRange(
                new RequirementJiraMapping { ProjectId = "proj-disabled", JiraProjectKey = "DIS", IsActive = true },
                new RequirementJiraMapping { ProjectId = "proj-enabled", JiraProjectKey = "ENB", IsActive = true });

            db.IncomingRequirements.AddRange(
                new IncomingRequirement
                {
                    Id = reqDisabledId,
                    RequirementId = "REQ-DIS-1",
                    Version = 1,
                    ProjectId = "proj-disabled",
                    Title = "Disabled Proj Req",
                    ProcessingState = RequirementProcessingState.Completed,
                    UnifiedStatus = "Synced"
                },
                new IncomingRequirement
                {
                    Id = reqEnabledId,
                    RequirementId = "REQ-ENB-1",
                    Version = 1,
                    ProjectId = "proj-enabled",
                    Title = "Enabled Proj Req",
                    ProcessingState = RequirementProcessingState.Completed,
                    UnifiedStatus = "Synced"
                });

            db.RequirementJiraTickets.AddRange(
                new RequirementJiraTicket { RequirementId = "REQ-DIS-1", RequirementVersion = 1, ProjectId = "proj-disabled", TaskId = "TASK-001", CorrelationKey = "d1", JiraIssueId = "1", JiraIssueKey = "DIS-1", IssueType = "Task", InitialStatus = "To Do" },
                new RequirementJiraTicket { RequirementId = "REQ-ENB-1", RequirementVersion = 1, ProjectId = "proj-enabled", TaskId = "__EPIC__", CorrelationKey = "e0", JiraIssueId = "10", JiraIssueKey = "ENB-10", IssueType = "Epic", InitialStatus = "To Do" },
                new RequirementJiraTicket { RequirementId = "REQ-ENB-1", RequirementVersion = 1, ProjectId = "proj-enabled", TaskId = "TASK-001", CorrelationKey = "e1", JiraIssueId = "11", JiraIssueKey = "ENB-11", IssueType = "Task", InitialStatus = "To Do" },
                new RequirementJiraTicket { RequirementId = "REQ-ENB-1", RequirementVersion = 1, ProjectId = "proj-enabled", TaskId = "TASK-002", CorrelationKey = "e2", JiraIssueId = "12", JiraIssueKey = "ENB-12", IssueType = "Task", InitialStatus = "To Do" },
                new RequirementJiraTicket { RequirementId = "REQ-ENB-1", RequirementVersion = 1, ProjectId = "proj-enabled", TaskId = "TASK-003", CorrelationKey = "e3", JiraIssueId = "13", JiraIssueKey = "ENB-13", IssueType = "Task", InitialStatus = "To Do" },
                new RequirementJiraTicket { RequirementId = "REQ-ENB-1", RequirementVersion = 1, ProjectId = "proj-enabled", TaskId = "TASK-004", CorrelationKey = "e4", JiraIssueId = "14", JiraIssueKey = "ENB-14", IssueType = "Task", InitialStatus = "To Do" }
            );
            await db.SaveChangesAsync();
        }

        var jiraHandler = new StubJiraHandler();
        var jiraClient = new JiraRestClient(new HttpClient(jiraHandler), _config, _factory, _vaults);
        var ghClient = new GitHubClientService(new WorkerSshClient(_config, _vaults), new StubJiraHandler());
        var provisioner = new JiraProvisionerService(_factory, jiraClient);
        var svc = new RequirementSyncService(_factory, ghClient, jiraClient, provisioner, _vaults, new NoopRealtime(), NullLogger<RequirementSyncService>.Instance, store);

        // 1. Disabled project must skip Ready for AI labeling completely
        var disRes = await svc.AutoApplyReadyForAiForRequirementAsync(reqDisabledId, CancellationToken.None);
        Assert.Null(disRes);
        Assert.False(jiraHandler.UpdatedLabels.ContainsKey("DIS-1"));

        // 2. Enabled project labels only eligible To Do Task (ENB-11), skipping Epic (ENB-10), Rejected (ENB-12), Cancelled (ENB-13), Done (ENB-14)
        var enbRes = await svc.AutoApplyReadyForAiForRequirementAsync(reqEnabledId, CancellationToken.None);
        Assert.NotNull(enbRes);
        Assert.Equal(["ENB-11"], enbRes!.AppliedKeys);
        Assert.True(jiraHandler.UpdatedLabels.ContainsKey("ENB-11"));
        Assert.Contains("ready-for-ai", jiraHandler.UpdatedLabels["ENB-11"]);
        Assert.False(jiraHandler.UpdatedLabels.ContainsKey("ENB-10"));
        Assert.False(jiraHandler.UpdatedLabels.ContainsKey("ENB-12"));
        Assert.False(jiraHandler.UpdatedLabels.ContainsKey("ENB-13"));
        Assert.False(jiraHandler.UpdatedLabels.ContainsKey("ENB-14"));
    }

    private sealed class StubJiraHandler : HttpMessageHandler
    {
        public Dictionary<string, string[]> UpdatedLabels { get; } = new(StringComparer.OrdinalIgnoreCase);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri?.AbsolutePath ?? "";
            if (request.Method == HttpMethod.Post && path.EndsWith("/rest/api/3/search/jql", StringComparison.Ordinal))
            {
                var payload = JsonSerializer.Serialize(new
                {
                    issues = new[]
                    {
                        new { id = "10", key = "ENB-10", fields = new { summary = "Epic", status = new { name = "To Do" }, issuetype = new { name = "Epic" }, labels = new[] { "factory-requirement" } } },
                        new { id = "11", key = "ENB-11", fields = new { summary = "New Task", status = new { name = "To Do" }, issuetype = new { name = "Task" }, labels = new[] { "factory-requirement" } } },
                        new { id = "12", key = "ENB-12", fields = new { summary = "Rejected Task", status = new { name = "Rejected" }, issuetype = new { name = "Task" }, labels = new[] { "factory-requirement" } } },
                        new { id = "13", key = "ENB-13", fields = new { summary = "Cancelled Task", status = new { name = "Cancelled" }, issuetype = new { name = "Task" }, labels = new[] { "factory-requirement" } } },
                        new { id = "14", key = "ENB-14", fields = new { summary = "Done Task", status = new { name = "Done" }, issuetype = new { name = "Task" }, labels = new[] { "factory-requirement" } } }
                    }
                });
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(payload, Encoding.UTF8, "application/json") };
            }

            if (request.Method == HttpMethod.Put && path.StartsWith("/rest/api/3/issue/", StringComparison.Ordinal))
            {
                var key = path.Split('/').Last();
                var body = await request.Content!.ReadAsStringAsync(cancellationToken);
                using var doc = JsonDocument.Parse(body);
                var labels = doc.RootElement.GetProperty("fields").GetProperty("labels")
                    .EnumerateArray().Select(x => x.GetString()!).ToArray();
                UpdatedLabels[key] = labels;
                return new HttpResponseMessage(HttpStatusCode.NoContent);
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        }
    }

    private sealed class NoopRealtime : IRealtimeNotifier
    {
        public Task BroadcastAsync(string eventName, object payload, CancellationToken ct = default) => Task.CompletedTask;
        public Task SendToWorkerAsync(Guid workerId, string eventName, object payload, CancellationToken ct = default) => Task.CompletedTask;
    }

    private sealed class TestDbFactory(DbContextOptions<FactoryCentralDbContext> opts) : IDbContextFactory<FactoryCentralDbContext>
    {
        public FactoryCentralDbContext CreateDbContext() => new(opts);
    }
}
