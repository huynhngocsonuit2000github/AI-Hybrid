using FactoryCentral.Application.Contracts;
using FactoryCentral.Domain.AiAccounts;
using FactoryCentral.Domain.ControlCenter;
using FactoryCentral.Domain.Execution;
using FactoryCentral.Domain.Workers;
using FactoryCentral.Infrastructure.Connectivity;
using FactoryCentral.Infrastructure.ControlCenter;
using FactoryCentral.Infrastructure.Execution;
using FactoryCentral.Infrastructure.Persistence;
using FactoryCentral.Infrastructure.Providers;
using FactoryCentral.Infrastructure.Security;
using FactoryCentral.Infrastructure.Workers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;

namespace FactoryCentral.UnitTests;

public class SmartSchedulerAndPoolTests : IDisposable
{
    private readonly string _dbPath = Path.Combine(Path.GetTempPath(), $"fc-sched-{Guid.NewGuid():N}.db");
    private readonly TestDbFactory _factory;

    public SmartSchedulerAndPoolTests()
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

    private SmartScheduler CreateScheduler(ExecutionPool pool, ActiveTerminalTracker terminals)
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Factory:ApiKey"] = "unit-test-secret-key-0123456789abcdef",
            ["Factory:Agents:CodexEnabled"] = "true"
        }).Build();
        var vaults = new FactoryVaultRegistry(config);
        var ssh = new WorkerSshClient(config, vaults);
        var store = new ControlCenterStore(_factory);
        var policy = new AgentPolicyService(config, new ProviderRegistry(Array.Empty<IWorkerProvider>()), _factory);
        return new SmartScheduler(_factory, store, pool, terminals, policy, ssh);
    }

    [Fact]
    public async Task SmartScheduler_EnforcesProjectAssignment_QuotaCooldown_AndExclusiveLease()
    {
        var pool = new ExecutionPool();
        var terminals = new ActiveTerminalTracker();
        var scheduler = CreateScheduler(pool, terminals);

        var projA = Guid.NewGuid();
        var projB = Guid.NewGuid();
        var acctId = Guid.NewGuid();
        var w1 = Guid.NewGuid();
        var w2 = Guid.NewGuid();

        await using (var db = _factory.CreateDbContext())
        {
            db.AiAccounts.Add(new AiAccount
            {
                Id = acctId,
                DisplayName = "codex-acct-1",
                Provider = "codex",
                MaxConcurrentExecutions = 1,
                IsEnabled = true,
                CooldownUntilUtc = DateTimeOffset.UtcNow.AddMinutes(10).ToUnixTimeMilliseconds(),
                CooldownReason = "Rate limit exceeded"
            });

            db.Projects.Add(new ProjectConfig { Id = projA, Name = "proj-a", JiraProjectKey = "PROJA", MaxConcurrency = 2, IsExecutionEnabled = true });
            db.Projects.Add(new ProjectConfig { Id = projB, Name = "proj-b", JiraProjectKey = "PROJB", MaxConcurrency = 2, IsExecutionEnabled = true });

            db.WorkerPool.AddRange(
                new WorkerPoolEntry
                {
                    WorkerId = w1,
                    DisplayName = "worker-01",
                    Host = "worker-01",
                    Port = 2222,
                    Username = "worker",
                    WorkspaceRoot = "/workspace",
                    HostFingerprint = "SHA256:test",
                    ProtectedPrivateKey = "dummy",
                    SshStatus = "connected",
                    SchedulingEnabled = true,
                    Priority = 10,
                    AiAccountId = acctId,
                    AiSelectionJson = "{\"selection\":{\"provider\":\"codex\"}}"
                },
                new WorkerPoolEntry
                {
                    WorkerId = w2,
                    DisplayName = "worker-02",
                    Host = "worker-02",
                    Port = 2222,
                    Username = "worker",
                    WorkspaceRoot = "/workspace",
                    HostFingerprint = "SHA256:test",
                    ProtectedPrivateKey = "dummy",
                    SshStatus = "connected",
                    SchedulingEnabled = true,
                    Priority = 20,
                    AiSelectionJson = "{\"selection\":{\"provider\":\"codex\"}}"
                });

            db.ProjectWorkerAssignments.Add(new ProjectWorkerAssignment { ProjectId = projB, WorkerId = w1 });
            db.ProjectWorkerAssignments.Add(new ProjectWorkerAssignment { ProjectId = projA, WorkerId = w2 });
            await db.SaveChangesAsync();
        }

        var jobA = new TaskExecution
        {
            ExecutionId = Guid.NewGuid().ToString("N"),
            TaskId = "t1",
            IssueKey = "PROJA-1",
            RepositoryId = projA,
            Provider = "codex",
            Status = "Queued",
            CreatedAt = DateTimeOffset.UtcNow.ToString("O")
        };

        // 1. Dispatches to worker-02 (worker-01 excluded both by project assignment and cooldown)
        var d1 = await scheduler.EvaluateJobAsync(jobA, probeLiveSsh: false, CancellationToken.None);
        Assert.NotNull(d1!.SelectedWorker);
        Assert.Equal(w2, d1.SelectedWorker!.WorkerId);
        Assert.Contains(d1.CandidateDiagnostics, c => c.WorkerId == w1 && !c.Eligible && c.Reason!.Contains("Not assigned"));

        // 2. Active lease prevents concurrent dispatch on worker-02
        Assert.True(pool.TryAcquire("exec-1", "PROJA-1", null, w2, out _, out var leaseId1));
        Assert.False(pool.TryAcquire("exec-2", "PROJA-2", null, w2, out _, out _));

        var d2 = await scheduler.EvaluateJobAsync(jobA, probeLiveSsh: false, CancellationToken.None);
        Assert.Null(d2!.SelectedWorker);
        Assert.Contains("worker-01: Not assigned", d2.BlockedReason);
        Assert.Contains(d2.CandidateDiagnostics, c => c.WorkerId == w2 && !c.Eligible);
        pool.Release(leaseId1);

        // 3. Active interactive terminal session blocks dispatch safely
        using (terminals.EnterSession(w2))
        {
            var d3 = await scheduler.EvaluateJobAsync(jobA, probeLiveSsh: false, CancellationToken.None);
            Assert.Null(d3!.SelectedWorker);
            Assert.Contains(d3.CandidateDiagnostics, c => c.WorkerId == w2 && c.Reason!.Contains("terminal"));
        }

        // 4. Worker-01 cooldown check for Project B
        var jobB = new TaskExecution
        {
            ExecutionId = Guid.NewGuid().ToString("N"),
            TaskId = "t2",
            IssueKey = "PROJB-1",
            RepositoryId = projB,
            Provider = "codex",
            Status = "Queued",
            CreatedAt = DateTimeOffset.UtcNow.ToString("O")
        };
        var dCooldown = await scheduler.EvaluateJobAsync(jobB, probeLiveSsh: false, CancellationToken.None);
        Assert.Null(dCooldown!.SelectedWorker);
        Assert.Contains(dCooldown.CandidateDiagnostics, c => c.WorkerId == w1 && c.Reason!.Contains("cooldown", StringComparison.OrdinalIgnoreCase));
    }

    private sealed class TestDbFactory(DbContextOptions<FactoryCentralDbContext> opts) : IDbContextFactory<FactoryCentralDbContext>
    {
        public FactoryCentralDbContext CreateDbContext() => new(opts);
    }
}
