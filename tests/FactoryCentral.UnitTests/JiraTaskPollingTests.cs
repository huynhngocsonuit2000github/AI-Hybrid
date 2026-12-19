using System.Net;
using System.Text;
using System.Text.Json;
using FactoryCentral.Application.Contracts;
using FactoryCentral.Domain.ControlCenter;
using FactoryCentral.Domain.Requirements;
using FactoryCentral.Infrastructure.ControlCenter;
using FactoryCentral.Infrastructure.Jira;
using FactoryCentral.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;

namespace FactoryCentral.UnitTests;

public class JiraTaskPollingTests : IDisposable
{
    private readonly string _dbPath = Path.Combine(Path.GetTempPath(), $"fc-jirapoll-{Guid.NewGuid():N}.db");
    private readonly TestDbFactory _factory;

    public JiraTaskPollingTests()
    {
        var opts = new DbContextOptionsBuilder<FactoryCentralDbContext>().UseSqlite($"Data Source={_dbPath}").Options;
        _factory = new TestDbFactory(opts);
        using var db = _factory.CreateDbContext();
        db.Database.EnsureCreated();
    }

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        if (File.Exists(_dbPath)) File.Delete(_dbPath);
    }

    [Fact]
    public void ExtractAdfText_ReadsNestedParagraphsAndLineBreaks()
    {
        using var doc = JsonDocument.Parse("""
        {
          "type": "doc",
          "version": 1,
          "content": [
            {
              "type": "paragraph",
              "content": [
                { "type": "text", "text": "Line 1" },
                { "type": "hardBreak" },
                { "type": "text", "text": "Line 2" }
              ]
            },
            {
              "type": "paragraph",
              "content": [
                { "type": "text", "text": "Second paragraph" }
              ]
            }
          ]
        }
        """);

        var text = JiraRestClient.ExtractAdfText(doc.RootElement);
        Assert.Equal("Line 1\nLine 2\nSecond paragraph", text);
    }

    [Fact]
    public async Task PollNowAsync_EnforcesReadyGate_QueuesEligibleAndBlockedTasks_WithoutDuplicates()
    {
        await using (var db = _factory.CreateDbContext())
        {
            db.Projects.Add(new ProjectConfig
            {
                Id = Guid.NewGuid(),
                Name = "todo-app",
                GitHubUrl = "https://github.com/org/todo-app.git",
                DefaultBranch = "main",
                JiraProjectKey = "TODOAPP",
                KnowledgeProjectId = "todo-app",
                PreferredProvider = "agy",
                IsExecutionEnabled = true
            });
            db.RequirementJiraMappings.Add(new RequirementJiraMapping
            {
                Id = Guid.NewGuid(),
                ProjectId = "todo-app",
                JiraProjectKey = "TODOAPP",
                EpicIssueType = "Epic",
                TaskIssueType = "Task",
                InitialStatus = "To Do",
                ReadyForAiLabel = "ready-for-ai",
                DependencyLinkType = "Blocks",
                IsActive = true
            });
            await db.SaveChangesAsync();
        }

        var handler = new StubJiraHandler();
        var http = new HttpClient(handler);
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Factory:JiraBaseUrl"] = "https://example.atlassian.net",
            ["Factory:JiraEmail"] = "bot@example.com",
            ["Factory:JiraApiToken"] = "test-token"
        }).Build();

        var jira = new JiraRestClient(http, config, _factory);
        var store = new ControlCenterStore(_factory);
        var poller = new JiraTaskPollingService(_factory, jira, store, null, config, NullLogger<JiraTaskPollingService>.Instance);

        var first = await poller.PollNowAsync(null, CancellationToken.None);

        Assert.False(first.Skipped);
        Assert.Equal(1, first.ProjectsScanned);
        Assert.Equal(2, first.TasksQueued);

        await using (var db = _factory.CreateDbContext())
        {
            var execs = await db.TaskExecutions.OrderBy(e => e.IssueKey).ToListAsync();
            Assert.Equal(2, execs.Count);

            var t1 = execs.Single(e => e.IssueKey == "TODOAPP-1");
            Assert.Equal("Queued", t1.Status);
            Assert.Equal("agy", t1.Provider);
            Assert.Equal("Eligible", t1.DependencyStatus);
            Assert.True(t1.ApproveWithoutChecks);

            var t2 = execs.Single(e => e.IssueKey == "TODOAPP-2");
            Assert.Equal("Queued", t2.Status);
            Assert.Equal("Waiting for Dependency", t2.DependencyStatus);

            // Epic and unlabelled ticket must not be queued
            Assert.DoesNotContain(execs, e => e.IssueKey is "TODOAPP-99" or "TODOAPP-3");

            var task1 = await db.JiraTasks.SingleAsync(t => t.IssueKey == "TODOAPP-1");
            Assert.Contains("Initialize ASP.NET Core project", task1.PayloadJson);
        }

        var second = await poller.PollNowAsync(null, CancellationToken.None);
        Assert.Equal(0, second.TasksQueued);
    }

    [Fact]
    public void LifecycleHelpers_ComputeLabels_Transitions_AndDeduplicatedComments()
    {
        var next = JiraTaskPollingService.ComputeNextLifecycleLabels(
            ["factory-requirement", "fc-ref-123", "ready-for-ai", "ai-coding"],
            "ai-pr-created");
        Assert.Equal(["factory-requirement", "fc-ref-123", "ai-pr-created"], next);

        var neverReady = JiraTaskPollingService.ComputeNextLifecycleLabels(["factory-requirement"], "ready-for-ai");
        Assert.Equal(["factory-requirement"], neverReady);

        var transitions = new List<JiraTransitionDto>
        {
            new("11", "In Progress", "In Progress"),
            new("21", "Done", "Done")
        };
        Assert.Equal("11", JiraTaskPollingService.PickLifecycleTransitionId("To Do", "AI Pull Request", transitions));
        Assert.Null(JiraTaskPollingService.PickLifecycleTransitionId("In Progress", "AI Pull Request", transitions));

        var item = new JiraLifecycleSyncItem(
            "t1", "TODOAPP-1", "AI Pull Request", "ai-pr-created",
            null, "https://github.com/org/repo/pull/1", "da9958047bda44a9", "Worker-2k",
            "Pull Request created: https://github.com/org/repo/pull/1", 7, 0, null);
        var comment = JiraTaskPollingService.BuildDeduplicatedLifecycleComment(item, []);
        Assert.Equal("Pull Request created: https://github.com/org/repo/pull/1 [da995804:ai-pr-created]", comment);
        Assert.Null(JiraTaskPollingService.BuildDeduplicatedLifecycleComment(item, [comment!]));
    }

    [Fact]
    public async Task SyncPendingLifecyclesAsync_UpdatesLabels_TransitionsStatus_PostsComment_AndMarksSynced()
    {
        var handler = new StubJiraHandler();
        var http = new HttpClient(handler);
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Factory:JiraBaseUrl"] = "https://example.atlassian.net",
            ["Factory:JiraEmail"] = "bot@example.com",
            ["Factory:JiraApiToken"] = "test-token"
        }).Build();

        var jira = new JiraRestClient(http, config, _factory);
        var store = new ControlCenterStore(_factory);
        var intake = store.ReceiveJiraTask(new JiraIssueDto(
            "10001", "TODOAPP-1", "Init API", null, null, "Task", "To Do", "Medium",
            null, ["factory-requirement", "ready-for-ai"],
            "https://example.atlassian.net/browse/TODOAPP-1", DateTimeOffset.UtcNow),
            "https://example.atlassian.net", "corr-1");
        store.SetTaskLifecycle(intake.TaskId!, "AI Pull Request", "ai-pr-created",
            prUrl: "https://github.com/org/todo-app/pull/1",
            executionId: "da9958047bda44a9",
            workerName: "Worker-2k",
            commentBody: "Pull Request created by Factory Central (Worker-2k): https://github.com/org/todo-app/pull/1");

        var poller = new JiraTaskPollingService(_factory, jira, store, null, config, NullLogger<JiraTaskPollingService>.Instance);
        var synced = await poller.SyncPendingLifecyclesAsync(CancellationToken.None);

        Assert.Equal(1, synced);
        Assert.Empty(store.PendingJiraLifecycleSync());
        Assert.Contains(handler.Calls, c => c.StartsWith("PUT /rest/api/3/issue/TODOAPP-1", StringComparison.Ordinal));
        Assert.Contains(handler.Calls, c => c.StartsWith("POST /rest/api/3/issue/TODOAPP-1/transitions", StringComparison.Ordinal));
        Assert.Contains(handler.Calls, c => c.StartsWith("POST /rest/api/3/issue/TODOAPP-1/comment", StringComparison.Ordinal));
    }

    private sealed class StubJiraHandler : HttpMessageHandler
    {
        public List<string> Calls { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri?.AbsolutePath ?? "";
            Calls.Add($"{request.Method.Method} {path}");
            string json;
            if (request.Method == HttpMethod.Put && path.StartsWith("/rest/api/3/issue/", StringComparison.Ordinal))
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NoContent));
            }
            if (request.Method == HttpMethod.Get && path.EndsWith("/transitions", StringComparison.Ordinal))
            {
                json = """{ "transitions": [ { "id": "21", "name": "In Progress", "to": { "name": "In Progress" } } ] }""";
            }
            else if (request.Method == HttpMethod.Post && path.EndsWith("/transitions", StringComparison.Ordinal))
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NoContent));
            }
            else if (request.Method == HttpMethod.Post && path.EndsWith("/comment", StringComparison.Ordinal))
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Created));
            }
            else if (path.EndsWith("/rest/api/3/search/jql", StringComparison.Ordinal))
            {
                json = """
                {
                  "issues": [
                    {
                      "id": "10001",
                      "key": "TODOAPP-1",
                      "fields": {
                        "summary": "Init API",
                        "status": { "name": "To Do" },
                        "issuetype": { "name": "Task" },
                        "priority": { "name": "Medium" },
                        "labels": ["factory-requirement", "ready-for-ai"]
                      }
                    },
                    {
                      "id": "10002",
                      "key": "TODOAPP-2",
                      "fields": {
                        "summary": "Configure DB",
                        "status": { "name": "To Do" },
                        "issuetype": { "name": "Task" },
                        "priority": { "name": "Medium" },
                        "labels": ["ready-for-ai"]
                      }
                    },
                    {
                      "id": "10003",
                      "key": "TODOAPP-3",
                      "fields": {
                        "summary": "Not approved yet",
                        "status": { "name": "To Do" },
                        "issuetype": { "name": "Task" },
                        "priority": { "name": "Medium" },
                        "labels": ["factory-requirement"]
                      }
                    },
                    {
                      "id": "10099",
                      "key": "TODOAPP-99",
                      "fields": {
                        "summary": "Parent Epic",
                        "status": { "name": "To Do" },
                        "issuetype": { "name": "Epic" },
                        "labels": ["ready-for-ai"]
                      }
                    }
                  ]
                }
                """;
            }
            else if (path.EndsWith("/rest/api/3/issue/TODOAPP-1", StringComparison.Ordinal))
            {
                json = """
                {
                  "id": "10001",
                  "key": "TODOAPP-1",
                  "fields": {
                    "summary": "Init API",
                    "description": {
                      "type": "doc",
                      "version": 1,
                      "content": [
                        { "type": "paragraph", "content": [ { "type": "text", "text": "Initialize ASP.NET Core project" } ] }
                      ]
                    },
                    "issuetype": { "name": "Task" },
                    "status": { "name": "To Do" },
                    "priority": { "name": "Medium" },
                    "labels": ["factory-requirement", "ready-for-ai"],
                    "updated": "2026-12-13T04:00:00.000+0000",
                    "issuelinks": []
                  }
                }
                """;
            }
            else if (path.EndsWith("/rest/api/3/issue/TODOAPP-2", StringComparison.Ordinal))
            {
                json = """
                {
                  "id": "10002",
                  "key": "TODOAPP-2",
                  "fields": {
                    "summary": "Configure DB",
                    "description": {
                      "type": "doc",
                      "version": 1,
                      "content": [
                        { "type": "paragraph", "content": [ { "type": "text", "text": "Configure SQLite EF Core" } ] }
                      ]
                    },
                    "issuetype": { "name": "Task" },
                    "status": { "name": "To Do" },
                    "priority": { "name": "Medium" },
                    "labels": ["ready-for-ai"],
                    "updated": "2026-12-13T04:00:00.000+0000",
                    "issuelinks": [
                      {
                        "id": "2001",
                        "type": { "name": "Blocks", "inward": "is blocked by", "outward": "blocks" },
                        "inwardIssue": { "key": "TODOAPP-1" }
                      }
                    ]
                  }
                }
                """;
            }
            else
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json")
            });
        }
    }

    private sealed class TestDbFactory(DbContextOptions<FactoryCentralDbContext> opts) : IDbContextFactory<FactoryCentralDbContext>
    {
        public FactoryCentralDbContext CreateDbContext() => new(opts);
    }
}
