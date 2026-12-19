using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using FactoryCentral.Domain.Execution;
using FactoryCentral.Infrastructure.ControlCenter;
using FactoryCentral.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace FactoryCentral.IntegrationTests;

public class ApiCompatibilityAndLifecycleTests : IClassFixture<FactoryWebApplicationFactory>
{
    private readonly FactoryWebApplicationFactory _factory;

    public ApiCompatibilityAndLifecycleTests(FactoryWebApplicationFactory factory)
    {
        _factory = factory;
    }

    [Fact]
    public async Task RunnerCompat_Intake_Queue_Dependencies_And_Recovery_WorkEndToEnd()
    {
        using var unauthClient = _factory.CreateClient();
        var unauthRes = await unauthClient.GetAsync("/api/v1/tasks");
        Assert.Equal(HttpStatusCode.Unauthorized, unauthRes.StatusCode);

        using var apiClient = _factory.CreateClient();
        apiClient.DefaultRequestHeaders.Add("X-Runner-Api-Key", _factory.ApiKey);

        // 1. Health endpoints
        var health = await unauthClient.GetAsync("/health/ready");
        Assert.Equal(HttpStatusCode.OK, health.StatusCode);

        // 2. Project registration via compat /api/v1/repositories
        var repoRes = await apiClient.PostAsJsonAsync("/api/v1/repositories", new
        {
            name = "sample-proj",
            url = "https://github.com/org/sample-proj",
            defaultBranch = "main",
            projectKey = "SMP",
            accessMode = "public",
            maxConcurrency = 2,
            isExecutionEnabled = true
        });
        Assert.Equal(HttpStatusCode.Created, repoRes.StatusCode);

        // 3. Task Intake + Duplicate detection
        var issuePayload = new
        {
            issueId = "10001",
            issueKey = "SMP-101",
            summary = "Implement feature X",
            issueType = "Task",
            status = "To Do",
            priority = "Medium",
            labels = new[] { "ready-for-ai" },
            jiraUrl = "https://jira.example.com/browse/SMP-101",
            updatedAt = DateTimeOffset.UtcNow
        };
        var intake1 = await apiClient.PostAsJsonAsync("/api/v1/tasks/intake", issuePayload);
        Assert.Equal(HttpStatusCode.OK, intake1.StatusCode);
        var intakeJson1 = await intake1.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("created", intakeJson1.GetProperty("outcome").GetString());
        var taskId = intakeJson1.GetProperty("taskId").GetString()!;

        var intake2 = await apiClient.PostAsJsonAsync("/api/v1/tasks/intake", issuePayload);
        var intakeJson2 = await intake2.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("duplicate", intakeJson2.GetProperty("outcome").GetString());

        // 4. Sync unresolved dependency before queuing -> job gets Queued with Blocked status
        await apiClient.PostAsJsonAsync("/api/v1/tasks/dependencies/sync", new object[]
        {
            new
            {
                issueKey = "SMP-101",
                jiraStatus = "To Do",
                dependsOn = new[] { new { issueKey = "SMP-100", linkType = "is_blocked_by" } }
            },
            new
            {
                issueKey = "SMP-100",
                jiraStatus = "In Progress",
                dependsOn = Array.Empty<object>()
            }
        });

        var execRes = await apiClient.PostAsJsonAsync("/api/v1/jobs/execute", new
        {
            taskId,
            issueKey = "SMP-101",
            provider = "codex"
        });
        Assert.Equal(HttpStatusCode.OK, execRes.StatusCode);
        var execJson = await execRes.Content.ReadFromJsonAsync<JsonElement>();
        Assert.True(execJson.GetProperty("created").GetBoolean());
        var executionId = execJson.GetProperty("execution").GetProperty("executionId").GetString()!;
        Assert.Equal("Waiting for Dependency", execJson.GetProperty("execution").GetProperty("dependencyStatus").GetString());

        // Resolve dependency -> dependency evaluation updates queued job to Eligible
        await apiClient.PostAsJsonAsync("/api/v1/tasks/dependencies/sync", new[]
        {
            new
            {
                issueKey = "SMP-100",
                jiraStatus = "Done",
                dependsOn = Array.Empty<object>()
            }
        });
        var refreshedJob = await apiClient.GetFromJsonAsync<JsonElement>($"/api/v1/jobs/{executionId}");
        Assert.Equal("Eligible", refreshedJob.GetProperty("dependencyStatus").GetString());

        // Cancel & Retry compatibility
        var cancelRes = await apiClient.PostAsync($"/api/v1/jobs/{executionId}/cancel", null);
        Assert.Equal(HttpStatusCode.OK, cancelRes.StatusCode);
        var retryRes = await apiClient.PostAsync($"/api/v1/jobs/{executionId}/retry", null);
        Assert.Equal(HttpStatusCode.OK, retryRes.StatusCode);

        // 5. Simulate interrupted active execution restart recovery
        var dbFactory = _factory.Services.GetRequiredService<IDbContextFactory<FactoryCentralDbContext>>();
        var store = _factory.Services.GetRequiredService<ControlCenterStore>();
        await using (var db = await dbFactory.CreateDbContextAsync())
        {
            db.TaskExecutions.Add(new TaskExecution
            {
                ExecutionId = "interrupted-exec-1",
                TaskId = "task-interrupted-999",
                IssueKey = "SMP-999",
                Status = "Coding",
                Stage = "coding",
                CreatedAt = DateTimeOffset.UtcNow.ToString("O"),
                UpdatedAt = DateTimeOffset.UtcNow.ToString("O")
            });
            await db.SaveChangesAsync();
        }

        var recovered = store.RecoverInterruptedExecutions();
        Assert.True(recovered >= 1);
        var recJob = store.GetExecution("interrupted-exec-1");
        Assert.Equal("Recovery Required", recJob!.Status);
    }

    [Fact]
    public async Task AdminSession_Setup_Login_CsrfProtection_And_V2Endpoints_Work()
    {
        using var c = _factory.CreateClient(new Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactoryClientOptions { HandleCookies = true });

        var sess0 = await c.GetFromJsonAsync<JsonElement>("/api/v1/session");
        if (sess0.GetProperty("setupRequired").GetBoolean())
        {
            var setupRes = await c.PostAsJsonAsync("/api/v1/session/setup", new { username = "admin", password = "StrongPassword123!" });
            Assert.Equal(HttpStatusCode.OK, setupRes.StatusCode);
        }
        else
        {
            var loginRes = await c.PostAsJsonAsync("/api/v1/session/login", new { username = "admin", password = "StrongPassword123!" });
            Assert.Equal(HttpStatusCode.OK, loginRes.StatusCode);
        }

        // Mutating admin POST without X-XSRF-TOKEN header must fail with 403 Forbidden!
        var noCsrf = await c.PostAsJsonAsync("/api/v2/ai-accounts", new { displayName = "acct1", provider = "codex" });
        Assert.Equal(HttpStatusCode.Forbidden, noCsrf.StatusCode);

        // Extract XSRF-TOKEN cookie after GET /api/v1/session and attach header
        var sess1 = await c.GetAsync("/api/v1/session");
        var setCookies = sess1.Headers.GetValues("Set-Cookie");
        var xsrfLine = setCookies.First(s => s.StartsWith("XSRF-TOKEN="));
        var xsrfValue = Uri.UnescapeDataString(xsrfLine.Split(';')[0].Substring("XSRF-TOKEN=".Length));
        c.DefaultRequestHeaders.Add("X-XSRF-TOKEN", xsrfValue);

        // Create AI Account + Verify Quota Overview + Templates Clone
        var acctRes = await c.PostAsJsonAsync("/api/v2/ai-accounts", new
        {
            displayName = "codex-team",
            provider = "codex",
            subscriptionType = "team",
            maxConcurrentExecutions = 2
        });
        Assert.Equal(HttpStatusCode.Created, acctRes.StatusCode);

        var quotaRes = await c.GetFromJsonAsync<JsonElement>("/api/v2/quota/overview");
        Assert.True(quotaRes.GetProperty("accounts").GetArrayLength() >= 1);

        var templates = await c.GetFromJsonAsync<JsonElement>("/api/v1/templates");
        Assert.True(templates.GetArrayLength() >= 1);

        // 7. Manual Review Gate: Provisioned "To Do" ticket without ready-for-ai label cannot trigger AI execution
        var gateDbFactory = _factory.Services.GetRequiredService<IDbContextFactory<FactoryCentralDbContext>>();
        await using (var gateDb = await gateDbFactory.CreateDbContextAsync())
        {
            gateDb.RequirementJiraTickets.Add(new FactoryCentral.Domain.Requirements.RequirementJiraTicket
            {
                RequirementId = "REQ-8cc6f4a5-ab6e-430e-9535-22a4aef712fb",
                RequirementVersion = 1,
                ProjectId = "entertainment",
                TaskId = "TASK-001",
                CorrelationKey = "corr-et-900",
                JiraIssueId = "900900",
                JiraIssueKey = "ET-900",
                IssueType = "Task",
                InitialStatus = "To Do"
            });
            await gateDb.SaveChangesAsync();
        }

        var todoIntake = await c.PostAsJsonAsync("/api/v1/tasks/intake", new
        {
            issueId = "900900",
            issueKey = "ET-900",
            summary = "[TASK-001] Google Login & Authentication",
            issueType = "Task",
            status = "To Do",
            priority = "Medium",
            labels = Array.Empty<string>(),
            jiraUrl = "https://jira.example.com/browse/ET-900",
            updatedAt = DateTimeOffset.UtcNow
        });
        Assert.Equal(HttpStatusCode.OK, todoIntake.StatusCode);
        var todoTaskId = (await todoIntake.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("taskId").GetString()!;

        var blockedExec = await c.PostAsJsonAsync("/api/v1/jobs/execute", new
        {
            taskId = todoTaskId,
            issueKey = "ET-900",
            provider = "agy"
        });
        Assert.Equal(HttpStatusCode.Conflict, blockedExec.StatusCode);

        // 8. Quality Gate & Visual QA endpoints expose stage metrics & task quality bundle cleanly
        var qgOverview = await c.GetFromJsonAsync<JsonElement>("/api/v2/quality-gates/overview");
        Assert.True(qgOverview.TryGetProperty("stageCounts", out var sc));
        Assert.True(sc.TryGetProperty("Blocked", out _));
        var taskBundle = await c.GetFromJsonAsync<JsonElement>("/api/v2/quality-gates/tasks/ET-900");
        Assert.Equal("ET-900", taskBundle.GetProperty("issueKey").GetString());
        Assert.Equal(0, taskBundle.GetProperty("retryCount").GetInt32());
    }
}
