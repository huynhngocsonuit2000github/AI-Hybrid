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

    private SmartScheduler CreateScheduler(ExecutionPool pool, ActiveTerminalTracker terminals, ControlCenterStore? store = null)
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Factory:ApiKey"] = "unit-test-secret-key-0123456789abcdef",
            ["Factory:Agents:AgyEnabled"] = "true",
            ["Factory:Agents:CodexEnabled"] = "true"
        }).Build();
        var vaults = new FactoryVaultRegistry(config);
        var ssh = new WorkerSshClient(config, vaults);
        store ??= new ControlCenterStore(_factory);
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

    [Fact]
    public async Task SmartScheduler_PrefersPinnedWorker_AndFallsBackToSharedWorker_ExcludingOtherPinned()
    {
        var pool = new ExecutionPool();
        var terminals = new ActiveTerminalTracker();
        var scheduler = CreateScheduler(pool, terminals);

        var projTodo = Guid.NewGuid();
        var projOther = Guid.NewGuid();
        var wPinnedTodo = Guid.NewGuid();
        var wShared = Guid.NewGuid();
        var wPinnedOther = Guid.NewGuid();

        await using (var db = _factory.CreateDbContext())
        {
            db.Projects.AddRange(
                new ProjectConfig { Id = projTodo, Name = "todo-app", GitHubUrl = "https://github.com/org/todo", JiraProjectKey = "TODO", IsExecutionEnabled = true, MaxConcurrency = 2 },
                new ProjectConfig { Id = projOther, Name = "other", GitHubUrl = "https://github.com/org/other", JiraProjectKey = "OTH", IsExecutionEnabled = true, MaxConcurrency = 2 });

            foreach (var (id, name) in new[] { (wPinnedTodo, "Worker-2k"), (wShared, "Worker-2k3"), (wPinnedOther, "Worker-2k1") })
            {
                db.WorkerPool.Add(new WorkerPoolEntry
                {
                    WorkerId = id,
                    DisplayName = name,
                    Host = name,
                    Port = 2222,
                    Username = "worker",
                    WorkspaceRoot = "/workspace",
                    HostFingerprint = "SHA256:test",
                    SchedulingEnabled = true,
                    Priority = 100,
                    SshStatus = "connected",
                    ProtectedPrivateKey = "dummy-key",
                    AiSelectionJson = "{\"selection\":{\"provider\":\"codex\"}}"
                });
            }

            db.ProjectWorkerAssignments.AddRange(
                new ProjectWorkerAssignment { ProjectId = projTodo, WorkerId = wPinnedTodo },
                new ProjectWorkerAssignment { ProjectId = projOther, WorkerId = wPinnedOther });
            await db.SaveChangesAsync();
        }

        var job = new TaskExecution
        {
            ExecutionId = Guid.NewGuid().ToString("N"),
            TaskId = "t-shared",
            IssueKey = "TODO-3",
            RepositoryId = projTodo,
            Provider = "codex",
            Status = "Queued",
            CreatedAt = DateTimeOffset.UtcNow.ToString("O")
        };

        // 1. Both pinned (Worker-2k) and shared (Worker-2k3) idle -> prefers pinned Worker-2k
        var d1 = await scheduler.EvaluateJobAsync(job, probeLiveSsh: false, CancellationToken.None);
        Assert.Equal(wPinnedTodo, d1!.SelectedWorker?.WorkerId);
        Assert.Contains(d1.CandidateDiagnostics, c => c.WorkerId == wShared && c.Eligible);
        Assert.Contains(d1.CandidateDiagnostics, c => c.WorkerId == wPinnedOther && !c.Eligible && c.Reason!.Contains("Not assigned"));

        // 2. When pinned Worker-2k holds a lease -> falls back to Shared (All Projects) Worker-2k3
        Assert.True(pool.TryAcquire("exec-t2", "TODO-2", null, wPinnedTodo, out _, out var leaseId));
        var d2 = await scheduler.EvaluateJobAsync(job, probeLiveSsh: false, CancellationToken.None);
        Assert.Equal(wShared, d2!.SelectedWorker?.WorkerId);
        pool.Release(leaseId);
    }

    [Fact]
    public async Task QuotaCooldown_AutoResumesExpiredWorker_AndRequeuesUnpinnedForFailover()
    {
        var store = new ControlCenterStore(_factory);
        var w1 = Guid.NewGuid();
        var w2 = Guid.NewGuid();
        var repoId = Guid.NewGuid();

        await using (var db = _factory.CreateDbContext())
        {
            db.Projects.Add(new ProjectConfig
            {
                Id = repoId, Name = "todo-app", JiraProjectKey = "TODO", IsExecutionEnabled = true, MaxConcurrency = 2
            });
            db.WorkerPool.AddRange(
                new WorkerPoolEntry
                {
                    WorkerId = w1, DisplayName = "Worker-2k", Host = "w1", Port = 2222,
                    IsPaused = true, PausedReason = $"[CooldownUntil={DateTimeOffset.UtcNow.AddMinutes(-1):O}] Quota (agy): reset expired",
                    SchedulingEnabled = true, SshStatus = "connected", ProtectedPrivateKey = "k1"
                },
                new WorkerPoolEntry
                {
                    WorkerId = w2, DisplayName = "Worker-2k1", Host = "w2", Port = 2222,
                    IsPaused = true, PausedReason = $"[CooldownUntil={DateTimeOffset.UtcNow.AddMinutes(10):O}] Quota (agy): still cooling",
                    SchedulingEnabled = true, SshStatus = "connected", ProtectedPrivateKey = "k2"
                });
            db.TaskExecutions.Add(new TaskExecution
            {
                ExecutionId = "exec-q1", TaskId = "task-q1", IssueKey = "TODO-10",
                RepositoryId = repoId, WorkerId = w1, WorkerName = "Worker-2k",
                Status = "Coding", Stage = "coding", Provider = "agy",
                CreatedAt = DateTimeOffset.UtcNow.ToString("O"), UpdatedAt = DateTimeOffset.UtcNow.ToString("O")
            });
            await db.SaveChangesAsync();
        }

        // 1. Expired cooldown worker auto-resumes; active cooldown stays paused
        var resumed = store.ResumeExpiredCooldownWorkers();
        Assert.Equal(1, resumed);
        Assert.False(store.GetWorkerPoolEntry(w1)!.IsPaused);
        Assert.True(store.GetWorkerPoolEntry(w2)!.IsPaused);

        // 2. RequeueAfterProviderQuota clears failed worker so another worker can pick it up
        Assert.True(store.RequeueAfterProviderQuota("exec-q1", "Worker-2k", "429 quota"));
        var reloaded = store.GetExecution("exec-q1");
        Assert.Equal("Queued", reloaded!.Status);
        Assert.Null(reloaded.WorkerId);
        Assert.Equal(1, reloaded.AttemptCount);
    }

    [Fact]
    public async Task SmartScheduler_ExcludesAuthenticationFailedAndQuotaExhaustedWorkers_AndReevaluatesOnRecovery()
    {
        var pool = new ExecutionPool();
        var terminals = new ActiveTerminalTracker();
        var store = new ControlCenterStore(_factory);
        var scheduler = CreateScheduler(pool, terminals, store);

        var poolChangedCount = 0;
        store.PoolChanged += () => poolChangedCount++;

        var repoId = Guid.NewGuid();
        var acctHealthy = Guid.NewGuid();
        var acctExhausted = Guid.NewGuid();
        var wAuthFailed = Guid.NewGuid();
        var wAuthPending = Guid.NewGuid();
        var wExhausted = Guid.NewGuid();
        var wHealthy = Guid.NewGuid();

        await using (var db = _factory.CreateDbContext())
        {
            db.Projects.Add(new ProjectConfig
            {
                Id = repoId, Name = "social-media", JiraProjectKey = "SOCIALMEAI", IsExecutionEnabled = true, MaxConcurrency = 3
            });

            db.AiAccounts.AddRange(
                new AiAccount { Id = acctHealthy, DisplayName = "acct-ok", Provider = "agy", IsEnabled = true, MaxConcurrentExecutions = 2 },
                new AiAccount { Id = acctExhausted, DisplayName = "acct-empty", Provider = "agy", IsEnabled = true, MaxConcurrentExecutions = 2 });
            db.AiQuotaSnapshots.Add(new AiQuotaSnapshot
            {
                Id = Guid.NewGuid(),
                AccountId = acctExhausted,
                Provider = "agy",
                DataSource = TelemetrySource.ProviderReported,
                RateLimitStatus = QuotaRateLimitStatus.Exhausted,
                CapturedAtUtc = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
            });

            db.Workers.AddRange(
                new Worker { Id = wAuthFailed, DisplayName = "Worker-2k1", Provider = "agy", RuntimeState = RuntimeState.Running, AuthState = AuthState.Authenticated },
                new Worker { Id = wAuthPending, DisplayName = "Worker-2k2", Provider = "agy", RuntimeState = RuntimeState.Running, AuthState = AuthState.LoginRequired },
                new Worker { Id = wExhausted, DisplayName = "Worker-2k3", Provider = "agy", RuntimeState = RuntimeState.Running, AuthState = AuthState.Authenticated },
                new Worker { Id = wHealthy, DisplayName = "Worker-2k", Provider = "agy", RuntimeState = RuntimeState.Running, AuthState = AuthState.Authenticated });

            db.WorkerPool.AddRange(
                new WorkerPoolEntry
                {
                    WorkerId = wAuthFailed, DisplayName = "Worker-2k1", IsManagedWorker = true, Host = "w1", Port = 2222,
                    ProtectedPrivateKey = "k1", SshStatus = "authentication_failed", Detail = "Worker rejected the SSH key.",
                    SchedulingEnabled = true, Priority = 10, AiSelectionJson = "{\"selection\":{\"provider\":\"agy\"}}"
                },
                new WorkerPoolEntry
                {
                    WorkerId = wAuthPending, DisplayName = "Worker-2k2", IsManagedWorker = true, Host = "w2", Port = 2222,
                    ProtectedPrivateKey = "k2", SshStatus = "connected",
                    SchedulingEnabled = true, Priority = 20, AiSelectionJson = "{\"selection\":{\"provider\":\"agy\"}}"
                },
                new WorkerPoolEntry
                {
                    WorkerId = wExhausted, DisplayName = "Worker-2k3", IsManagedWorker = true, Host = "w3", Port = 2222,
                    ProtectedPrivateKey = "k3", SshStatus = "connected", AiAccountId = acctExhausted,
                    SchedulingEnabled = true, Priority = 30, AiSelectionJson = "{\"selection\":{\"provider\":\"agy\"}}"
                },
                new WorkerPoolEntry
                {
                    WorkerId = wHealthy, DisplayName = "Worker-2k", IsManagedWorker = true, Host = "w4", Port = 2222,
                    ProtectedPrivateKey = "k4", SshStatus = "connected", AiAccountId = acctHealthy,
                    SchedulingEnabled = true, Priority = 100, AiSelectionJson = "{\"selection\":{\"provider\":\"agy\"}}"
                });

            await db.SaveChangesAsync();
        }

        // Pool eligibility clearly separates admin scheduling (Enabled) from dispatch eligibility (SSH Auth Failed / Auth LoginRequired / Quota Exhausted)
        var eligibility = await scheduler.EvaluatePoolEligibilityAsync();
        Assert.False(eligibility[wAuthFailed].DispatchReady);
        Assert.Equal("Enabled", eligibility[wAuthFailed].SchedulingState);
        Assert.Equal("SSH Auth Failed", eligibility[wAuthFailed].EligibilityState);
        Assert.False(eligibility[wAuthPending].DispatchReady);
        Assert.Equal("Auth LoginRequired", eligibility[wAuthPending].EligibilityState);
        Assert.False(eligibility[wExhausted].DispatchReady);
        Assert.Equal("Quota Exhausted", eligibility[wExhausted].EligibilityState);
        Assert.True(eligibility[wHealthy].DispatchReady);
        Assert.Equal("Dispatch Ready", eligibility[wHealthy].EligibilityState);

        var job = new TaskExecution
        {
            ExecutionId = Guid.NewGuid().ToString("N"),
            TaskId = "t-soc-1",
            IssueKey = "SOCIALMEAI-1",
            RepositoryId = repoId,
            Provider = "agy",
            Status = "Queued",
            CreatedAt = DateTimeOffset.UtcNow.ToString("O")
        };

        // Despite lower priority numbers, Worker-2k1/2/3 are excluded and Worker-2k (priority 100) is chosen
        var decision = await scheduler.EvaluateJobAsync(job, probeLiveSsh: false, CancellationToken.None);
        Assert.Equal(wHealthy, decision!.SelectedWorker!.WorkerId);
        Assert.Contains(decision.CandidateDiagnostics, c => c.WorkerId == wAuthFailed && !c.Eligible && c.Reason!.Contains("authentication_failed"));

        // When SSH recovers on Worker-2k1 via RecordWorkerEvent, PoolChanged fires and Worker-2k1 becomes highest-priority Dispatch Ready
        var workerRef = store.GetWorker(wAuthFailed)!;
        store.RecordWorkerEvent(workerRef, "ssh-recover", null, new(
            wAuthFailed, "Worker-2k1", null, null, null,
            new WorkerResult(true, "connected", "", "", 0, 12, "SSH handshake succeeded.")));
        Assert.True(poolChangedCount >= 1);

        var afterRecovery = await scheduler.EvaluatePoolEligibilityAsync();
        Assert.True(afterRecovery[wAuthFailed].DispatchReady);
        Assert.Equal("Dispatch Ready", afterRecovery[wAuthFailed].EligibilityState);

        var decisionAfterRecovery = await scheduler.EvaluateJobAsync(job, probeLiveSsh: false, CancellationToken.None);
        Assert.Equal(wAuthFailed, decisionAfterRecovery!.SelectedWorker!.WorkerId);
    }

    [Fact]
    public async Task QueueDiagnostics_DistinguishStates_AndAutoReevaluateDependenciesAfterPrMerge()
    {
        var pool = new ExecutionPool();
        var terminals = new ActiveTerminalTracker();
        var store = new ControlCenterStore(_factory);
        var scheduler = CreateScheduler(pool, terminals, store);

        var repoId = Guid.NewGuid();
        var wId = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow.ToString("O");

        await using (var db = _factory.CreateDbContext())
        {
            db.Projects.Add(new ProjectConfig
            {
                Id = repoId, Name = "social-media", KnowledgeProjectId = "social-media", JiraProjectKey = "SOCIALMEAI", IsExecutionEnabled = true, MaxConcurrency = 2
            });
            db.WorkerPool.Add(new WorkerPoolEntry
            {
                WorkerId = wId, DisplayName = "Worker-2k", IsManagedWorker = false, Host = "w", Port = 2222,
                ProtectedPrivateKey = "k", SshStatus = "connected", SchedulingEnabled = true, Priority = 10,
                AiSelectionJson = "{\"selection\":{\"provider\":\"agy\"}}"
            });
            db.JiraTasks.AddRange(
                new JiraTask { Id = "t-1", JiraSite = "local", IssueId = "101", IssueKey = "SOCIALMEAI-1", Summary = "Foundation", JiraStatus = "In Progress", ReceivedAt = now, LastReceivedAt = now, ProcessingStatus = "Coding", PayloadJson = "{}" },
                new JiraTask { Id = "t-2", JiraSite = "local", IssueId = "102", IssueKey = "SOCIALMEAI-2", Summary = "Auth", JiraStatus = "To Do", ReceivedAt = now, LastReceivedAt = now, ProcessingStatus = "Queued", PayloadJson = "{\"labels\":[\"ready-for-ai\"]}" });
            db.TaskDependencies.Add(new TaskDependencyEdge
            {
                Id = "edge-1", IssueKey = "SOCIALMEAI-2", DependsOnIssueKey = "SOCIALMEAI-1", LinkType = "is_blocked_by", Source = "jira", CreatedAt = now, UpdatedAt = now
            });
            db.TaskExecutions.AddRange(
                new TaskExecution { ExecutionId = "ex-1", TaskId = "t-1", IssueKey = "SOCIALMEAI-1", RepositoryId = repoId, RepositoryName = "social-media", WorkerId = wId, Status = "PR Created", Stage = "pr_created", Provider = "agy", ExecutionType = "feature", JobIdentity = "rev:REQ-1:v2:TASK-001", CreatedAt = now, UpdatedAt = now },
                new TaskExecution { ExecutionId = "ex-2", TaskId = "t-2", IssueKey = "SOCIALMEAI-2", RepositoryId = repoId, RepositoryName = "social-media", Status = "Queued", Stage = "waiting_for_dependency", Provider = "agy", ExecutionType = "feature", JobIdentity = "rev:REQ-1:v2:TASK-002", CreatedAt = now, UpdatedAt = now });
            db.TaskDeliveries.Add(new TaskDelivery
            {
                TaskId = "t-1", IssueKey = "SOCIALMEAI-1", WorkerId = wId, RepositoryId = repoId, PreparationCorrelationId = "p1", AgentRunId = Guid.NewGuid(),
                Branch = "feature/SOCIALMEAI-1", CommitSha = "abc", RemoteCommitSha = "abc", PrUrl = "https://github.com/o/r/pull/1", PrNumber = 1, CreatedAt = now
            });
            await db.SaveChangesAsync();
        }

        // 1. Prerequisite open PR -> Waiting for Dependency
        store.RefreshQueuedDependencies();
        var ex2Waiting = store.GetExecution("ex-2")!;
        var diagWaiting = await scheduler.BuildQueueDiagnosticAsync(ex2Waiting);
        Assert.Equal("Waiting for Dependency", diagWaiting.State);
        Assert.Equal("SOCIALMEAI-1", diagWaiting.RootBlockingIssue);
        Assert.Equal(2, diagWaiting.RequirementVersion);

        // 2. While project is reconciling -> Awaiting Requirement Reconciliation
        using (store.BeginProjectReconciliation("social-media"))
        {
            var diagRecon = await scheduler.BuildQueueDiagnosticAsync(ex2Waiting);
            Assert.Equal("Awaiting Requirement Reconciliation", diagRecon.State);
            Assert.False(diagRecon.Dispatchable);
        }

        // 3. After SOCIALMEAI-1 PR merges -> dependency re-evaluates to Ready for Dispatch
        store.MarkDeliveryMerged("t-1", mergeCommitSha: "deadbeef");
        store.SyncDependencies([new TaskDependencySyncItem("SOCIALMEAI-1", "Done", ["ai-done"], IsCodeTask: true, IsAccessible: true)]);
        store.RefreshQueuedDependencies();

        var ex2Ready = store.GetExecution("ex-2")!;
        Assert.Equal("Eligible", ex2Ready.DependencyStatus);
        var diagReady = await scheduler.BuildQueueDiagnosticAsync(ex2Ready);
        Assert.Equal("Ready for Dispatch", diagReady.State);
        Assert.True(diagReady.Dispatchable);
        Assert.Equal("Worker-2k", diagReady.SelectedWorker);
    }

    private async Task<(ControlCenterStore Store, SmartScheduler Scheduler, ExecutionPool Pool, ActiveTerminalTracker Terminals, List<Guid> Workers)>
        SetupFiveWorkersAsync(string provider = "agy")
    {
        var pool = new ExecutionPool();
        var terminals = new ActiveTerminalTracker();
        var store = new ControlCenterStore(_factory);
        var scheduler = CreateScheduler(pool, terminals, store);
        var workerIds = new List<Guid>();

        await using var db = _factory.CreateDbContext();
        for (var i = 1; i <= 5; i++)
        {
            var wid = Guid.NewGuid();
            workerIds.Add(wid);
            db.Workers.Add(new Worker
            {
                Id = wid,
                DisplayName = $"Worker-{i}",
                Provider = provider,
                RuntimeState = RuntimeState.Running,
                AuthState = AuthState.Authenticated
            });
            db.WorkerPool.Add(new WorkerPoolEntry
            {
                WorkerId = wid,
                DisplayName = $"Worker-{i}",
                IsManagedWorker = true,
                Host = $"worker-{i}",
                Port = 2220 + i,
                Username = "worker",
                WorkspaceRoot = "/workspace",
                HostFingerprint = "SHA256:test",
                ProtectedPrivateKey = "dummy-key",
                SshStatus = "connected",
                SchedulingEnabled = true,
                Priority = 100 + i,
                AiSelectionJson = $"{{\"selection\":{{\"provider\":\"{provider}\"}}}}"
            });
        }
        await db.SaveChangesAsync();
        return (store, scheduler, pool, terminals, workerIds);
    }

    [Fact]
    public async Task WorkConservingScheduler_5EligibleWorkers_10RunnableTasksAcrossProjects_Dispatches5FairlyInAutoMode_AndRespectsManualLimit()
    {
        var (store, scheduler, pool, _, _) = await SetupFiveWorkersAsync();
        var projA = Guid.NewGuid();
        var projB = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;

        await using (var db = _factory.CreateDbContext())
        {
            db.Projects.AddRange(
                new ProjectConfig { Id = projA, Name = "social-media", JiraProjectKey = "SOCIALMEAI", MaxConcurrency = 0, IsExecutionEnabled = true },
                new ProjectConfig { Id = projB, Name = "todo-app", JiraProjectKey = "TODOAPP", MaxConcurrency = 0, IsExecutionEnabled = true });

            for (var i = 1; i <= 5; i++)
            {
                db.TaskExecutions.Add(new TaskExecution
                {
                    ExecutionId = $"exec-a-{i}", TaskId = $"ta-{i}", IssueKey = $"SOCIALMEAI-{i}",
                    RepositoryId = projA, RepositoryName = "social-media", Provider = "agy",
                    Status = "Queued", Stage = "queued", Branch = $"feature/SOCIALMEAI-{i}",
                    DependencyStatus = "Eligible", ExecutionType = "feature",
                    CreatedAt = now.AddSeconds(i).ToString("O"), UpdatedAt = now.ToString("O")
                });
                db.TaskExecutions.Add(new TaskExecution
                {
                    ExecutionId = $"exec-b-{i}", TaskId = $"tb-{i}", IssueKey = $"TODOAPP-{i}",
                    RepositoryId = projB, RepositoryName = "todo-app", Provider = "agy",
                    Status = "Queued", Stage = "queued", Branch = $"feature/TODOAPP-{i}",
                    DependencyStatus = "Eligible", ExecutionType = "feature",
                    CreatedAt = now.AddSeconds(10 + i).ToString("O"), UpdatedAt = now.ToString("O")
                });
            }
            await db.SaveChangesAsync();
        }

        // Manual limit = 2 caps dispatch to 2 even with 5 eligible workers
        var manualConfig = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Factory:ConcurrencyMode"] = "Manual",
            ["Factory:MaxConcurrentExecutions"] = "2"
        }).Build();
        var manualPlan = await scheduler.PlanWorkConservingDispatchesAsync(manualConfig, probeLiveSsh: false, inMemoryRunningCount: 0, CancellationToken.None);
        Assert.Equal(2, manualPlan.EffectiveConcurrencyLimit);
        Assert.Equal(2, manualPlan.Decisions.Count);

        // Auto mode dispatches across all 5 eligible workers fairly across projects
        var autoConfig = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Factory:ConcurrencyMode"] = "Auto"
        }).Build();
        var autoPlan = await scheduler.PlanWorkConservingDispatchesAsync(autoConfig, probeLiveSsh: false, inMemoryRunningCount: 0, CancellationToken.None);
        Assert.Equal(5, autoPlan.EffectiveConcurrencyLimit);
        Assert.Equal(5, autoPlan.Decisions.Count);
        Assert.Equal(5, autoPlan.Decisions.Select(d => d.SelectedWorker!.WorkerId).Distinct().Count());
        var countA = autoPlan.Decisions.Count(d => d.Job.RepositoryId == projA);
        var countB = autoPlan.Decisions.Count(d => d.Job.RepositoryId == projB);
        Assert.True(countA >= 2 && countB >= 2, $"Expected fair round-robin split across projects, got A={countA}, B={countB}");

        // Claim all 5 and verify concurrent claim attempt cannot duplicate
        var claimedIds = new List<string>();
        foreach (var d in autoPlan.Decisions)
        {
            Assert.True(pool.TryAcquire("queued", d.Job.TaskId, d.Job.IssueKey, d.SelectedWorker!.WorkerId, out _, out _));
            var claimed = store.ClaimQueuedExecution(d.SelectedWorker.WorkerId, d.SelectedWorker.DisplayName, d.Job.ExecutionId, d.SelectedAi!, d.SelectedAccountId);
            Assert.NotNull(claimed);
            claimedIds.Add(claimed!.ExecutionId);
            // Second concurrent claim for same execution must return null
            Assert.Null(store.ClaimQueuedExecution(d.SelectedWorker.WorkerId, d.SelectedWorker.DisplayName, d.Job.ExecutionId, d.SelectedAi!, d.SelectedAccountId));
        }
        Assert.Equal(5, claimedIds.Distinct().Count());
    }

    [Fact]
    public async Task WorkConservingScheduler_5EligibleWorkers_5IndependentTasksInOneProject_DispatchesAll5()
    {
        var (_, scheduler, _, _, _) = await SetupFiveWorkersAsync();
        var projId = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;

        await using (var db = _factory.CreateDbContext())
        {
            db.Projects.Add(new ProjectConfig
            {
                Id = projId, Name = "social-media", JiraProjectKey = "SOCIALMEAI",
                MaxConcurrency = 0, // Auto: use all eligible worker capacity
                IsExecutionEnabled = true
            });
            for (var i = 1; i <= 5; i++)
            {
                db.TaskExecutions.Add(new TaskExecution
                {
                    ExecutionId = $"exec-one-{i}", TaskId = $"to-{i}", IssueKey = $"SOCIALMEAI-{i}",
                    RepositoryId = projId, RepositoryName = "social-media", Provider = "agy",
                    Status = "Queued", Stage = "queued", Branch = $"feature/SOCIALMEAI-{i}",
                    DependencyStatus = "Eligible", ExecutionType = "feature",
                    CreatedAt = now.AddSeconds(i).ToString("O"), UpdatedAt = now.ToString("O")
                });
            }
            await db.SaveChangesAsync();
        }

        var autoConfig = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Factory:ConcurrencyMode"] = "Auto"
        }).Build();
        var plan = await scheduler.PlanWorkConservingDispatchesAsync(autoConfig, probeLiveSsh: false, inMemoryRunningCount: 0, CancellationToken.None);
        Assert.Equal(5, plan.Decisions.Count);
        Assert.Equal(5, plan.Decisions.Select(d => d.SelectedWorker!.WorkerId).Distinct().Count());
    }

    [Fact]
    public async Task WorkConservingScheduler_FirstQueuedAndProjectABlocked_SkipsBlockedAndDispatchesEligibleAndProjectB()
    {
        var (store, scheduler, pool, _, workers) = await SetupFiveWorkersAsync();
        var projA = Guid.NewGuid();
        var projB = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;

        await using (var db = _factory.CreateDbContext())
        {
            db.Projects.AddRange(
                new ProjectConfig { Id = projA, Name = "proj-a", JiraProjectKey = "PROJA", MaxConcurrency = 0, IsExecutionEnabled = true },
                new ProjectConfig { Id = projB, Name = "proj-b", JiraProjectKey = "PROJB", MaxConcurrency = 0, IsExecutionEnabled = true });

            // First queued task in Project A is blocked by failed prerequisite; second in Project A is also blocked;
            // third in Project B is blocked by dependency; fourth & fifth in Project B are eligible!
            db.TaskExecutions.AddRange(
                new TaskExecution
                {
                    ExecutionId = "a-blocked-1", TaskId = "ta1", IssueKey = "PROJA-1", RepositoryId = projA, Provider = "agy",
                    Status = "Queued", Stage = "waiting_for_dependency", DependencyStatus = "Blocked - Failed Prerequisite",
                    DependencyDetail = "PROJA-0 failed", ExecutionType = "feature", Branch = "feature/PROJA-1",
                    CreatedAt = now.AddSeconds(1).ToString("O"), UpdatedAt = now.ToString("O")
                },
                new TaskExecution
                {
                    ExecutionId = "a-blocked-2", TaskId = "ta2", IssueKey = "PROJA-2", RepositoryId = projA, Provider = "agy",
                    Status = "Queued", Stage = "waiting_for_dependency", DependencyStatus = "Waiting for Dependency",
                    DependencyDetail = "Waiting on PROJA-1", ExecutionType = "feature", Branch = "feature/PROJA-2",
                    CreatedAt = now.AddSeconds(2).ToString("O"), UpdatedAt = now.ToString("O")
                },
                new TaskExecution
                {
                    ExecutionId = "b-blocked-1", TaskId = "tb1", IssueKey = "PROJB-1", RepositoryId = projB, Provider = "agy",
                    Status = "Queued", Stage = "waiting_for_dependency", DependencyStatus = "Waiting for Dependency",
                    DependencyDetail = "Waiting on PROJB-0", ExecutionType = "feature", Branch = "feature/PROJB-1",
                    CreatedAt = now.AddSeconds(3).ToString("O"), UpdatedAt = now.ToString("O")
                },
                new TaskExecution
                {
                    ExecutionId = "b-ok-1", TaskId = "tb2", IssueKey = "PROJB-2", RepositoryId = projB, Provider = "agy",
                    Status = "Queued", Stage = "queued", DependencyStatus = "Eligible",
                    ExecutionType = "feature", Branch = "feature/PROJB-2",
                    CreatedAt = now.AddSeconds(4).ToString("O"), UpdatedAt = now.ToString("O")
                },
                new TaskExecution
                {
                    ExecutionId = "b-ok-2", TaskId = "tb3", IssueKey = "PROJB-3", RepositoryId = projB, Provider = "agy",
                    Status = "Queued", Stage = "queued", DependencyStatus = "Eligible",
                    ExecutionType = "feature", Branch = "feature/PROJB-3",
                    CreatedAt = now.AddSeconds(5).ToString("O"), UpdatedAt = now.ToString("O")
                });
            await db.SaveChangesAsync();
        }

        var autoConfig = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Factory:ConcurrencyMode"] = "Auto"
        }).Build();
        var plan = await scheduler.PlanWorkConservingDispatchesAsync(autoConfig, probeLiveSsh: false, inMemoryRunningCount: 0, CancellationToken.None);

        Assert.Equal(2, plan.Decisions.Count);
        Assert.Contains(plan.Decisions, d => d.Job.ExecutionId == "b-ok-1");
        Assert.Contains(plan.Decisions, d => d.Job.ExecutionId == "b-ok-2");

        // Complete b-ok-1 and mark auth failure on worker[3], quota cooldown on worker[4] -> verify dashboard metrics & idle reasons
        var d1 = plan.Decisions[0];
        var lease1 = Guid.Empty;
        Assert.True(pool.TryAcquire("queued", d1.Job.TaskId, d1.Job.IssueKey, d1.SelectedWorker!.WorkerId, out _, out lease1));
        store.ClaimQueuedExecution(d1.SelectedWorker.WorkerId, d1.SelectedWorker.DisplayName, d1.Job.ExecutionId, d1.SelectedAi!);
        store.MarkWorkerAuthFailed(workers[3], AuthState.LoginRequired, "Authentication required: token expired");
        store.PauseWorker(workers[4], $"[CooldownUntil={DateTimeOffset.UtcNow.AddMinutes(10):O}] Quota (agy): rate limit");

        var dash = await scheduler.GetDashboardSummaryAsync(autoConfig, CancellationToken.None);
        Assert.Equal(5, dash.TotalWorkers);
        Assert.Equal(3, dash.EligibleWorkers);
        Assert.Equal(1, dash.BusyWorkers);
        Assert.Equal(2, dash.IdleEligibleWorkers);
        Assert.Equal(2, dash.UnavailableWorkers);
        Assert.Equal(1, dash.RunnableTasks); // b-ok-2
        Assert.Equal(3, dash.DependencyBlockedTasks);
        Assert.Equal(3, dash.EffectiveConcurrencyLimit);
        Assert.Equal(33.3, dash.WorkerUtilizationPercent);
        Assert.Equal("Authentication required", dash.WorkerIdleReasons[workers[3]].Category);
        Assert.Equal("Quota cooldown", dash.WorkerIdleReasons[workers[4]].Category);

        // Release lease & finish d1 -> remaining idle workers pick up b-ok-2 immediately on next plan
        pool.Release(lease1);
        store.UpdateExecution(d1.Job.ExecutionId, status: "PR Created", stage: "pr_created", finished: true);
        var planAfter = await scheduler.PlanWorkConservingDispatchesAsync(autoConfig, probeLiveSsh: false, inMemoryRunningCount: 0, CancellationToken.None);
        Assert.Single(planAfter.Decisions);
        Assert.Equal("b-ok-2", planAfter.Decisions[0].Job.ExecutionId);
        Assert.NotEqual(workers[3], planAfter.Decisions[0].SelectedWorker!.WorkerId);
        Assert.NotEqual(workers[4], planAfter.Decisions[0].SelectedWorker!.WorkerId);

        // Failover test: RequeueAfterWorkerFailure clears worker and re-queues cleanly
        var failExecId = planAfter.Decisions[0].Job.ExecutionId;
        var failedWorker = planAfter.Decisions[0].SelectedWorker!;
        store.ClaimQueuedExecution(failedWorker.WorkerId, failedWorker.DisplayName, failExecId, planAfter.Decisions[0].SelectedAi!);
        Assert.True(store.RequeueAfterWorkerFailure(failExecId, failedWorker.DisplayName, "Authentication", "401 Unauthorized"));
        var requeued = store.GetExecution(failExecId)!;
        Assert.Equal("Queued", requeued.Status);
        Assert.Null(requeued.WorkerId);
        Assert.Equal(1, requeued.AttemptCount);
    }

    [Fact]
    public async Task SmartScheduler_ExcludesObservationQuotaExhaustedWorkers_PrefersHigherRemainingQuota_AndPreservesResetCooldown()
    {
        var pool = new ExecutionPool();
        var terminals = new ActiveTerminalTracker();
        var store = new ControlCenterStore(_factory);
        var scheduler = CreateScheduler(pool, terminals, store);

        var repoId = Guid.NewGuid();
        var wExhausted = Guid.NewGuid();
        var wLowQuota = Guid.NewGuid();
        var wHighQuota = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;
        var resetFuture = now.AddHours(18).ToUnixTimeSeconds();
        var resetSoon = now.AddHours(2).ToUnixTimeSeconds();

        string ObsJson(int primaryUsed, long? primaryReset, int secondaryUsed, long? secondaryReset) =>
            System.Text.Json.JsonSerializer.Serialize(new
            {
                provider = "agy",
                authentication = "Authenticated",
                quota = new
                {
                    primary = new { usedPercent = primaryUsed, resetsAt = primaryReset },
                    secondary = new { usedPercent = secondaryUsed, resetsAt = secondaryReset },
                    credits = new { balance = 0 }
                },
                refreshedAt = now
            });

        await using (var db = _factory.CreateDbContext())
        {
            db.Projects.Add(new ProjectConfig
            {
                Id = repoId, Name = "todo-app", JiraProjectKey = "TODOAPP", IsExecutionEnabled = true, MaxConcurrency = 4
            });
            db.WorkerPool.AddRange(
                new WorkerPoolEntry
                {
                    WorkerId = wExhausted, DisplayName = "Worker-2k", Host = "w0", Port = 2221,
                    ProtectedPrivateKey = "k0", SshStatus = "connected", SchedulingEnabled = true, Priority = 100,
                    IsPaused = true, PausedReason = $"[CooldownUntil={now.AddMinutes(-1):O}] Quota (agy): stale 2h cap",
                    AiSelectionJson = "{\"selection\":{\"provider\":\"agy\"}}",
                    AiObservationJson = ObsJson(0, null, 100, resetFuture)
                },
                new WorkerPoolEntry
                {
                    WorkerId = wLowQuota, DisplayName = "Worker-2k1", Host = "w1", Port = 2222,
                    ProtectedPrivateKey = "k1", SshStatus = "connected", SchedulingEnabled = true, Priority = 100,
                    AiSelectionJson = "{\"selection\":{\"provider\":\"agy\"}}",
                    AiObservationJson = ObsJson(40, resetSoon, 65, resetFuture)
                },
                new WorkerPoolEntry
                {
                    WorkerId = wHighQuota, DisplayName = "Worker-2k3", Host = "w3", Port = 2224,
                    ProtectedPrivateKey = "k3", SshStatus = "connected", SchedulingEnabled = true, Priority = 100,
                    AiSelectionJson = "{\"selection\":{\"provider\":\"agy\"}}",
                    AiObservationJson = ObsJson(15, resetSoon, 20, resetFuture)
                });
            db.TaskExecutions.Add(new TaskExecution
            {
                ExecutionId = "exec-failed-prior", TaskId = "t-35", IssueKey = "TODOAPP-35",
                RepositoryId = repoId, RepositoryName = "todo-app", Provider = "agy",
                Status = "Failed", Stage = "failed", AttemptCount = 3, ErrorMessage = "Agent exited with an error.",
                CreatedAt = now.AddHours(-1).ToString("O"), UpdatedAt = now.AddHours(-1).ToString("O")
            });
            await db.SaveChangesAsync();
        }

        // 1. Expired 2h cooldown on Worker-2k does NOT unpause while weekly quota is still 0% until resetFuture
        Assert.Equal(0, store.ResumeExpiredCooldownWorkers());
        var w0 = store.GetWorkerPoolEntry(wExhausted)!;
        Assert.True(w0.IsPaused);
        Assert.Contains("[CooldownUntil=", w0.PausedReason);

        // 2. Even if unpaused manually, SmartScheduler still excludes Worker-2k (0% weekly quota) and picks Worker-2k3 (highest remaining quota) over Worker-2k1
        store.ResumeWorker(wExhausted);
        var elig = await scheduler.EvaluatePoolEligibilityAsync();
        Assert.False(elig[wExhausted].DispatchReady);
        Assert.Equal("Quota Exhausted", elig[wExhausted].EligibilityState);

        var (found, retried, retriedExec, _) = store.RetryExecution("exec-failed-prior", recovered: true, maxAttempts: 10, resetAttemptCount: true);
        Assert.True(found && retried && retriedExec is not null);
        Assert.Equal(0, retriedExec!.AttemptCount);

        var decision = await scheduler.EvaluateJobAsync(retriedExec, probeLiveSsh: false, CancellationToken.None);
        Assert.NotNull(decision!.SelectedWorker);
        Assert.Equal(wHighQuota, decision.SelectedWorker!.WorkerId);
        Assert.Contains(decision.CandidateDiagnostics, c => c.WorkerId == wExhausted && !c.Eligible && c.Reason!.Contains("0% remaining"));

        // 3. RequeueAfterProviderQuota still succeeds on the retried execution (fresh attempt budget)
        Assert.True(store.RequeueAfterProviderQuota(retriedExec.ExecutionId, "Worker-2k3", "429 quota", maxAttempts: 3));
        Assert.Equal(1, store.GetExecution(retriedExec.ExecutionId)!.AttemptCount);
    }

    private sealed class TestDbFactory(DbContextOptions<FactoryCentralDbContext> opts) : IDbContextFactory<FactoryCentralDbContext>
    {
        public FactoryCentralDbContext CreateDbContext() => new(opts);
    }
}
