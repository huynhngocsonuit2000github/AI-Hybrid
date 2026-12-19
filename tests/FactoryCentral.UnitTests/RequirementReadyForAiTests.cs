using System.Net;
using System.Text;
using System.Text.Json;
using FactoryCentral.Application.Contracts;
using FactoryCentral.Domain.Execution;
using FactoryCentral.Domain.Requirements;
using FactoryCentral.Infrastructure.Connectivity;
using FactoryCentral.Infrastructure.GitHub;
using FactoryCentral.Infrastructure.Jira;
using FactoryCentral.Infrastructure.Persistence;
using FactoryCentral.Infrastructure.Requirements;
using FactoryCentral.Infrastructure.Security;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;

namespace FactoryCentral.UnitTests;

public sealed class RequirementReadyForAiTests : IDisposable
{
    private readonly string _dbPath = Path.Combine(Path.GetTempPath(), $"fc-readyai-{Guid.NewGuid():N}.db");
    private readonly TestDbFactory _factory;
    private readonly IConfiguration _config;
    private readonly FactoryVaultRegistry _vaults;

    public RequirementReadyForAiTests()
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
    public async Task MarkReadyForAi_OnlyAppliesToUntouchedTodoTickets_AndPreservesLabels()
    {
        var reqDbId = Guid.NewGuid();
        await using (var db = _factory.CreateDbContext())
        {
            db.RequirementJiraMappings.Add(new RequirementJiraMapping
            {
                Id = Guid.NewGuid(),
                ProjectId = "todo-app",
                JiraProjectKey = "TODOAPP",
                InitialStatus = "To Do",
                ReadyForAiLabel = "ready-for-ai",
                IsActive = true
            });
            db.IncomingRequirements.Add(new IncomingRequirement
            {
                Id = reqDbId,
                RequirementId = "REQ-100",
                Version = 1,
                ProjectId = "todo-app",
                Title = "Todo App MVP",
                ProcessingState = RequirementProcessingState.Completed,
                UnifiedStatus = "Synced"
            });
            db.RequirementJiraTickets.AddRange(
                new RequirementJiraTicket
                {
                    RequirementId = "REQ-100", RequirementVersion = 1, ProjectId = "todo-app",
                    TaskId = "TASK-001", CorrelationKey = "corr-1", JiraIssueId = "101", JiraIssueKey = "TODOAPP-1",
                    IssueType = "Task", InitialStatus = "To Do", JiraBrowseUrl = "https://example.atlassian.net/browse/TODOAPP-1"
                },
                new RequirementJiraTicket
                {
                    RequirementId = "REQ-100", RequirementVersion = 1, ProjectId = "todo-app",
                    TaskId = "TASK-002", CorrelationKey = "corr-2", JiraIssueId = "102", JiraIssueKey = "TODOAPP-2",
                    IssueType = "Task", InitialStatus = "To Do", JiraBrowseUrl = "https://example.atlassian.net/browse/TODOAPP-2"
                },
                new RequirementJiraTicket
                {
                    RequirementId = "REQ-100", RequirementVersion = 1, ProjectId = "todo-app",
                    TaskId = "TASK-003", CorrelationKey = "corr-3", JiraIssueId = "103", JiraIssueKey = "TODOAPP-3",
                    IssueType = "Task", InitialStatus = "To Do", JiraBrowseUrl = "https://example.atlassian.net/browse/TODOAPP-3"
                },
                new RequirementJiraTicket
                {
                    RequirementId = "REQ-100", RequirementVersion = 1, ProjectId = "todo-app",
                    TaskId = "TASK-004", CorrelationKey = "corr-4", JiraIssueId = "104", JiraIssueKey = "TODOAPP-4",
                    IssueType = "Task", InitialStatus = "To Do", JiraBrowseUrl = "https://example.atlassian.net/browse/TODOAPP-4"
                }
            );
            // AI already ran on TODOAPP-4 even though Jira might still show To Do
            db.TaskExecutions.Add(new TaskExecution
            {
                ExecutionId = "exec-4",
                TaskId = "task-4",
                IssueKey = "TODOAPP-4",
                Status = "Coding",
                Stage = "coding",
                CreatedAt = DateTimeOffset.UtcNow.ToString("O"),
                UpdatedAt = DateTimeOffset.UtcNow.ToString("O")
            });
            await db.SaveChangesAsync();
        }

        var jiraHandler = new StubJiraHandler();
        var jiraHttp = new HttpClient(jiraHandler);
        var jiraClient = new JiraRestClient(jiraHttp, _config, _factory, _vaults);
        var ghClient = new GitHubClientService(new WorkerSshClient(_config, _vaults), new StubJiraHandler());
        var provisioner = new JiraProvisionerService(_factory, jiraClient);
        var svc = new RequirementSyncService(_factory, ghClient, jiraClient, provisioner, _vaults, new NoopRealtime(), NullLogger<RequirementSyncService>.Instance);

        var detail = await svc.GetRequirementDetailAsync(reqDbId, CancellationToken.None);
        Assert.NotNull(detail);
        Assert.True(detail!.JiraLiveChecked);
        Assert.Equal(4, detail.TicketStates!.Length);

        // TODOAPP-1 = To Do, no AI, no ready-for-ai -> eligible
        Assert.True(detail.TicketStates.Single(x => x.JiraIssueKey == "TODOAPP-1").EligibleForReadyForAi);
        // TODOAPP-2 = Done -> ineligible
        Assert.False(detail.TicketStates.Single(x => x.JiraIssueKey == "TODOAPP-2").EligibleForReadyForAi);
        // TODOAPP-3 = already has ready-for-ai -> ineligible
        Assert.False(detail.TicketStates.Single(x => x.JiraIssueKey == "TODOAPP-3").EligibleForReadyForAi);
        // TODOAPP-4 = local AI execution active -> ineligible
        Assert.False(detail.TicketStates.Single(x => x.JiraIssueKey == "TODOAPP-4").EligibleForReadyForAi);

        var res = await svc.MarkRequirementTicketsReadyForAiAsync(
            reqDbId,
            ["TODOAPP-1", "TODOAPP-2", "TODOAPP-3", "TODOAPP-4"],
            CancellationToken.None);

        Assert.NotNull(res);
        Assert.True(res!.Success);
        Assert.Equal(["TODOAPP-1"], res.AppliedKeys);
        Assert.Equal(3, res.Skipped.Length);
        Assert.Empty(res.Failed);

        // Existing labels preserved + ready-for-ai added
        Assert.True(jiraHandler.UpdatedLabels.TryGetValue("TODOAPP-1", out var appliedLabels));
        Assert.Contains("factory-requirement", appliedLabels!);
        Assert.Contains("fc-ref-1", appliedLabels!);
        Assert.Contains("ready-for-ai", appliedLabels!);
        Assert.False(jiraHandler.UpdatedLabels.ContainsKey("TODOAPP-2"));
        Assert.False(jiraHandler.UpdatedLabels.ContainsKey("TODOAPP-4"));

        // After applying, TODOAPP-1 now shows ReadyForAiAlreadyApplied = true and EligibleForReadyForAi = false
        var updated1 = res.Detail.TicketStates!.Single(x => x.JiraIssueKey == "TODOAPP-1");
        Assert.True(updated1.ReadyForAiAlreadyApplied);
        Assert.False(updated1.EligibleForReadyForAi);
    }

    private sealed class StubJiraHandler : HttpMessageHandler
    {
        private readonly Dictionary<string, string[]> _labels = new(StringComparer.OrdinalIgnoreCase)
        {
            ["TODOAPP-1"] = ["factory-requirement", "fc-ref-1"],
            ["TODOAPP-2"] = ["factory-requirement", "ai-done"],
            ["TODOAPP-3"] = ["factory-requirement", "ready-for-ai"],
            ["TODOAPP-4"] = ["factory-requirement"]
        };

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
                        new { id = "101", key = "TODOAPP-1", fields = new { summary = "Init API", status = new { name = "To Do" }, issuetype = new { name = "Task" }, priority = new { name = "Medium" }, labels = _labels["TODOAPP-1"] } },
                        new { id = "102", key = "TODOAPP-2", fields = new { summary = "Setup DB", status = new { name = "Done" }, issuetype = new { name = "Task" }, priority = new { name = "Medium" }, labels = _labels["TODOAPP-2"] } },
                        new { id = "103", key = "TODOAPP-3", fields = new { summary = "Define Models", status = new { name = "To Do" }, issuetype = new { name = "Task" }, priority = new { name = "Medium" }, labels = _labels["TODOAPP-3"] } },
                        new { id = "104", key = "TODOAPP-4", fields = new { summary = "Build Routes", status = new { name = "To Do" }, issuetype = new { name = "Task" }, priority = new { name = "Medium" }, labels = _labels["TODOAPP-4"] } }
                    }
                });
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(payload, Encoding.UTF8, "application/json")
                };
            }

            if (request.Method == HttpMethod.Put && path.StartsWith("/rest/api/3/issue/", StringComparison.Ordinal))
            {
                var key = path.Split('/').Last();
                var body = await request.Content!.ReadAsStringAsync(cancellationToken);
                using var doc = JsonDocument.Parse(body);
                var labels = doc.RootElement.GetProperty("fields").GetProperty("labels")
                    .EnumerateArray().Select(x => x.GetString()!).ToArray();
                _labels[key] = labels;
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
