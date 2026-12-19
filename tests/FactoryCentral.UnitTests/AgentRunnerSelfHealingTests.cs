using System.Text.Json;
using FactoryCentral.Application.Contracts;
using FactoryCentral.Domain.ControlCenter;
using FactoryCentral.Domain.Workers;
using FactoryCentral.Infrastructure.Connectivity;
using FactoryCentral.Infrastructure.ControlCenter;
using FactoryCentral.Infrastructure.Execution;
using FactoryCentral.Infrastructure.Git;
using FactoryCentral.Infrastructure.GitHub;
using FactoryCentral.Infrastructure.Persistence;
using FactoryCentral.Infrastructure.Providers;
using FactoryCentral.Infrastructure.Security;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;

namespace FactoryCentral.UnitTests;

public sealed class AgentRunnerSelfHealingTests : IDisposable
{
    private sealed class TestDbFactory(DbContextOptions<FactoryCentralDbContext> options) : IDbContextFactory<FactoryCentralDbContext>
    {
        public FactoryCentralDbContext CreateDbContext() => new(options);
    }

    private readonly string _dbPath = Path.Combine(Path.GetTempPath(), $"fc-selfheal-{Guid.NewGuid():N}.db");
    private readonly TestDbFactory _factory;

    public AgentRunnerSelfHealingTests()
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

    private sealed class StubWorkerSshClient(
        IConfiguration config,
        FactoryVaultRegistry vaults,
        Func<string, string, WorkerResult> onRunAgent,
        Func<string, WorkerResult>? onRun = null,
        Func<string, WorkerResult>? onRunGit = null)
        : WorkerSshClient(config, vaults)
    {
        private int _inspectCount;

        public override Task<WorkerResult> Run(StoredWorkerRef stored, string? command, string? directory, int timeout, CancellationToken cancelled)
        {
            var cmd = command ?? string.Empty;
            if (onRun is not null)
                return Task.FromResult(onRun(cmd));

            if (cmd.Contains("RUNNER_DIFF", StringComparison.Ordinal))
            {
                _inspectCount++;
                if (_inspectCount == 1)
                {
                    return Task.FromResult(new WorkerResult(
                        true, "ok",
                        "feature/TODOAPP-29\nabc123\n\nRUNNER_DIFF\n",
                        "", 0, 5, "Inspect before ok."));
                }

                return Task.FromResult(new WorkerResult(
                    true, "ok",
                    "feature/TODOAPP-29\nabc123\n M src/Program.cs\nRUNNER_DIFF\ndiff --git a/src/Program.cs b/src/Program.cs\n",
                    "", 0, 5, "Inspect after ok."));
            }

            if (cmd.Contains("ls-files --cached --others", StringComparison.Ordinal))
                return Task.FromResult(new WorkerResult(true, "ok", "src/Program.cs\n", "", 0, 5, "Files ok."));

            return Task.FromResult(new WorkerResult(true, "ok", "", "", 0, 5, "ok"));
        }

        public override Task<WorkerResult> RunAgent(StoredWorkerRef worker, string command, string input, int timeout, CancellationToken cancelled)
            => Task.FromResult(onRunAgent(command, input));

        public override Task<WorkerResult> RunGit(StoredWorkerRef worker, string command, string input, string? token, int timeout, CancellationToken cancelled)
            => Task.FromResult(onRunGit is not null ? onRunGit(command) : new WorkerResult(true, "ok", "RUNNER_BRANCH:feature/TODOAPP-29\n", "", 0, 5, "ok"));
    }

    private (AgentRunnerService Runner, StoredWorkerRef Worker, StoredRepositoryRef Repo, ControlCenterStore Store) CreateHarness(
        Func<string, string, WorkerResult> onRunAgent,
        Func<string, WorkerResult>? onRun = null,
        Func<string, WorkerResult>? onRunGit = null)
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Factory:ApiKey"] = "unit-test-secret-key-0123456789abcdef",
            ["Factory:Agents:AgyEnabled"] = "true",
            ["Factory:Agents:CodexEnabled"] = "true"
        }).Build();
        var vaults = new FactoryVaultRegistry(config);
        var ssh = new StubWorkerSshClient(config, vaults, onRunAgent, onRun, onRunGit);
        var store = new ControlCenterStore(_factory);
        var policy = new AgentPolicyService(config, new ProviderRegistry([]), _factory);
        var github = new GitHubClientService(ssh);
        var git = new RepositoryGitService(ssh, store, vaults, github, config);
        var runner = new AgentRunnerService(store, git, ssh, policy);

        var workerConfig = new WorkerConfigDto(
            Guid.NewGuid(), "Worker-Test", "127.0.0.1", 2222, null, "worker", "/workspace", "test-fp");
        var worker = new StoredWorkerRef(new WorkerRowDto(workerConfig, true, "connected", null, "Connected"), null, "rev-1");
        var repoConfig = new RepositoryConfigDto(
            Guid.NewGuid(), "todo-app", "https://github.com/example/todo-app.git", "main", "TODOAPP",
            true, AccessMode: "authenticated_read_write", BuildCommand: "dotnet build", TestCommand: "dotnet test");
        var repo = new StoredRepositoryRef(repoConfig, null);
        return (runner, worker, repo, store);
    }

    private static string AgentOkStdout(string response = "Applied fixes.\nSTATUS: Completed") =>
        JsonSerializer.Serialize(new { @event = "result", result = new { response } }, FactoryJson.Options);

    [Fact]
    public async Task AgentRunner_SelfHealsBeyondThreeAttemptsUntilVerificationPasses()
    {
        var agentCalls = 0;
        var verifyCalls = 0;
        var stages = new List<string>();
        var (runner, worker, repo, _) = CreateHarness(
            onRunAgent: (_, input) =>
            {
                agentCalls++;
                if (agentCalls > 1)
                {
                    using var envelope = JsonDocument.Parse(input);
                    var content = envelope.RootElement.GetProperty("message").GetProperty("content").GetString() ?? "";
                    Assert.Contains("table \"Projects\" already exists", content, StringComparison.Ordinal);
                }
                return new WorkerResult(true, "ok", AgentOkStdout(), "", 0, 10, "ok");
            });

        var result = await runner.Run(
            Guid.NewGuid(), "agy", worker, repo, "feature/TODOAPP-29", "{\"issueKey\":\"TODOAPP-29\"}",
            seconds: 600, CancellationToken.None, path: "/workspace/repos/todo-app", issueKey: "TODOAPP-29",
            onStage: s => stages.Add(s),
            verifyBuildAndTest: (_, _, _) =>
            {
                verifyCalls++;
                if (verifyCalls < 5)
                    return Task.FromResult(new WorkerResult(false, "failed",
                        $"Failed Test_{verifyCalls} [10 ms]\nError Message:\nMicrosoft.Data.Sqlite.SqliteException : SQLite Error 1: 'table \"Projects\" already exists'.",
                        "", 1, 10, $"Test verification failed (attempt {verifyCalls})"));
                return Task.FromResult(new WorkerResult(true, "ok", "Passed!", "", 0, 10, "Verification checks passed."));
            });

        Assert.NotNull(result);
        Assert.Equal("Completed", result!.Status);
        Assert.Equal(5, agentCalls);
        Assert.Equal(5, verifyCalls);
        Assert.Equal(5, result.Attempts);
        Assert.Contains("Coding", stages);
        Assert.Contains("Verifying", stages);
        Assert.Equal(4, stages.Count(s => s == "Coding"));
        Assert.Equal(5, stages.Count(s => s == "Verifying"));
    }

    [Fact]
    public async Task AgentRunner_AcceptsDirtyCheckoutAndInitialCorrectionForCommitSelfHeal()
    {
        string? capturedPrompt = null;
        var (runner, worker, repo, _) = CreateHarness(
            onRunAgent: (_, input) =>
            {
                capturedPrompt = input;
                return new WorkerResult(true, "ok", AgentOkStdout(), "", 0, 10, "ok");
            });

        var result = await runner.Run(
            Guid.NewGuid(), "agy", worker, repo, "feature/TODOAPP-29", "{\"issueKey\":\"SOCIALMEAI-1\"}",
            seconds: 300, CancellationToken.None, path: "/workspace/repos/social-media", issueKey: "SOCIALMEAI-1",
            verifyBuildAndTest: (_, _, _) => Task.FromResult(new WorkerResult(true, "ok", "Clean", "", 0, 5, "ok")),
            initialCorrection: "Pre-commit check failed: Sensitive file or secret detected: web-client/.npmrc (sensitive filename).",
            allowDirtyCheckout: true);

        Assert.NotNull(result);
        Assert.Equal("Completed", result!.Status);
        Assert.NotNull(capturedPrompt);
        Assert.Contains("web-client/.npmrc (sensitive filename)", capturedPrompt!, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AgentRunner_RetriesTransientCliCrash_ButStopsImmediatelyOnQuotaOrAuth()
    {
        var cliAttempt = 0;
        var (runner, worker, repo, _) = CreateHarness(
            onRunAgent: (_, _) =>
            {
                cliAttempt++;
                return cliAttempt == 1
                    ? new WorkerResult(false, "ok", "", "temporary parser glitch", 2, 10, "Exit 2")
                    : new WorkerResult(true, "ok", AgentOkStdout(), "", 0, 10, "ok");
            });

        var recovered = await runner.Run(
            Guid.NewGuid(), "agy", worker, repo, "feature/TODOAPP-29", "{}",
            seconds: 300, CancellationToken.None, path: "/workspace/repos/todo-app", issueKey: "TODOAPP-29",
            verifyBuildAndTest: (_, _, _) => Task.FromResult(new WorkerResult(true, "ok", "ok", "", 0, 5, "ok")));

        Assert.NotNull(recovered);
        Assert.Equal("Completed", recovered!.Status);
        Assert.Equal(2, cliAttempt);

        var quotaCalls = 0;
        var (quotaRunner, worker2, repo2, _) = CreateHarness(
            onRunAgent: (_, _) =>
            {
                quotaCalls++;
                return new WorkerResult(false, "ok", "", "HTTP 429 quota exceeded resets in 10m", 3, 10, "Quota exceeded");
            });

        var stopped = await quotaRunner.Run(
            Guid.NewGuid(), "agy", worker2, repo2, "feature/TODOAPP-29", "{}",
            seconds: 300, CancellationToken.None, path: "/workspace/repos/todo-app", issueKey: "TODOAPP-29");

        Assert.NotNull(stopped);
        Assert.Equal("Failed", stopped!.Status);
        Assert.Equal(1, quotaCalls);
        Assert.Contains("quota exceeded", stopped.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("resets in 10m", stopped.Message, StringComparison.OrdinalIgnoreCase);

        var stdoutQuotaCalls = 0;
        var agyStdout = string.Join("\n",
            "AGY_ERROR: {\"short_error\":\"RESOURCE_EXHAUSTED (code 429): Individual quota reached. Resets in 18h39m33s.\"}",
            JsonSerializer.Serialize(new
            {
                @event = "result",
                result = new { status = "ERROR", error = "Individual quota reached. Resets in 18h39m33s." }
            }, FactoryJson.Options));
        var (agyRunner, worker3, repo3, _) = CreateHarness(
            onRunAgent: (_, _) =>
            {
                stdoutQuotaCalls++;
                return new WorkerResult(false, "ok", agyStdout, "", 3, 10, "Worker command exited with code 3.");
            });

        var agyStopped = await agyRunner.Run(
            Guid.NewGuid(), "agy", worker3, repo3, "feature/TODOAPP-29", "{}",
            seconds: 300, CancellationToken.None, path: "/workspace/repos/todo-app", issueKey: "TODOAPP-29");

        Assert.NotNull(agyStopped);
        Assert.Equal("Failed", agyStopped!.Status);
        Assert.Equal(1, stdoutQuotaCalls);
        Assert.Contains("Individual quota reached", agyStopped.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("18h39m33s", agyStopped.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task RepositoryGitService_VerifyPreCommit_PreservesSensitiveFilenameDetails()
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Factory:ApiKey"] = "unit-test-secret-key-0123456789abcdef"
        }).Build();
        var vaults = new FactoryVaultRegistry(config);
        var (_, worker, repo, store) = CreateHarness(
            onRunAgent: (_, _) => new WorkerResult(true, "ok", AgentOkStdout(), "", 0, 5, "ok"));

        var ssh = new StubWorkerSshClient(
            config, vaults,
            (_, _) => new WorkerResult(true, "ok", "", "", 0, 5, "ok"),
            onRunGit: _ => new WorkerResult(
                false, "ok", "/workspace/repos/social-media\n",
                "Sensitive file or secret detected: web-client/.npmrc (sensitive filename). Remove or unstage before committing.",
                1, 10, "Worker command exited with code 1."));
        var git = new RepositoryGitService(ssh, store, vaults, new GitHubClientService(ssh), config);

        var preCheck = await git.VerifyPreCommitAsync(repo, worker, "/workspace/repos/social-media", "feature/SOCIALMEAI-1", CancellationToken.None);
        Assert.False(preCheck.Success);
        Assert.Contains("web-client/.npmrc (sensitive filename)", preCheck.Message, StringComparison.Ordinal);

        var commitDetails = await git.Execute(repo, worker, "commit", "feature/SOCIALMEAI-1", "SOCIALMEAI-1: fix",
            null, null, null, CancellationToken.None, explicitCheckoutPath: "/workspace/repos/social-media");
        Assert.False(commitDetails.Result.Success);
        Assert.Contains("web-client/.npmrc (sensitive filename)", commitDetails.Result.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AgentRunner_AllowNoChangesIfVerified_FeedsVerificationFailureOrCompletesWhenClean()
    {
        var calls = 0;
        var verifyCount = 0;
        var (runner, worker, repo, _) = CreateHarness(
            onRunAgent: (_, _) =>
            {
                calls++;
                return new WorkerResult(true, "ok", AgentOkStdout("No edits required.\nSTATUS: Completed"), "", 0, 5, "ok");
            },
            onRun: cmd =>
            {
                if (cmd.Contains("RUNNER_DIFF", StringComparison.Ordinal))
                    return new WorkerResult(true, "ok", "feature/SOCIALMEAI-1\nabc123\n\nRUNNER_DIFF\n", "", 0, 5, "Inspect clean ok.");
                if (cmd.Contains("ls-files --cached --others", StringComparison.Ordinal))
                    return new WorkerResult(true, "ok", "src/Program.cs\n", "", 0, 5, "Files ok.");
                return new WorkerResult(true, "ok", "", "", 0, 5, "ok");
            });

        var result = await runner.Run(
            Guid.NewGuid(), "agy", worker, repo, "feature/SOCIALMEAI-1", "{\"issueKey\":\"SOCIALMEAI-1\"}",
            seconds: 300, CancellationToken.None, path: "/workspace/repos/social-media", issueKey: "SOCIALMEAI-1",
            verifyBuildAndTest: (_, _, _) =>
            {
                verifyCount++;
                return Task.FromResult(verifyCount == 1
                    ? new WorkerResult(false, "failed", "TS2304: Cannot find name 'Foo'.", "", 1, 5, "Build verification failed")
                    : new WorkerResult(true, "ok", "Passed!", "", 0, 5, "Verification checks passed."));
            },
            allowNoChangesIfVerified: true);

        Assert.NotNull(result);
        Assert.Equal("Completed", result!.Status);
        Assert.Equal(2, calls);
        Assert.Equal(2, verifyCount);
    }

    [Fact]
    public async Task AgentRunner_RefreshesOver200FilesEachAttempt_AndRecoversFromToolingBlocker()
    {
        var listCalls = 0;
        var agentCalls = 0;
        var verifyCalls = 0;
        var initial250Files = string.Join("\n", Enumerable.Range(1, 250).Select(i => $"src/File{i:D3}.cs"));
        var withNewMigration = initial250Files + "\nbackend/Persistence/Migrations/20261217143600_AddProjectsAndMembers.Designer.cs";

        var (runner, worker, repo, _) = CreateHarness(
            onRunAgent: (_, input) =>
            {
                agentCalls++;
                using var env = JsonDocument.Parse(input);
                var content = env.RootElement.GetProperty("message").GetProperty("content").GetString() ?? "";
                if (agentCalls == 1)
                {
                    Assert.Contains("src/File250.cs", content, StringComparison.Ordinal);
                    return new WorkerResult(true, "ok", AgentOkStdout("Added migration.\nSTATUS: Completed"), "", 0, 5, "ok");
                }
                if (agentCalls == 2)
                {
                    Assert.Contains("20261217143600_AddProjectsAndMembers.Designer.cs", content, StringComparison.Ordinal);
                    return new WorkerResult(true, "ok", AgentOkStdout("Cannot inspect because list_dir and find_by_name are unavailable and not listed in the prompt's file list.\nSTATUS: Blocked"), "", 0, 5, "ok");
                }
                Assert.Contains("20261217143600_AddProjectsAndMembers.Designer.cs", content, StringComparison.Ordinal);
                Assert.Contains("Do NOT report STATUS: Blocked", content, StringComparison.Ordinal);
                return new WorkerResult(true, "ok", AgentOkStdout("Fixed Designer BuildTargetModel.\nSTATUS: Completed"), "", 0, 5, "ok");
            },
            onRun: cmd =>
            {
                if (cmd.Contains("ls-files --cached --others", StringComparison.Ordinal))
                {
                    listCalls++;
                    return new WorkerResult(true, "ok", listCalls == 1 ? initial250Files : withNewMigration, "", 0, 5, "Files ok.");
                }
                if (cmd.Contains("RUNNER_DIFF", StringComparison.Ordinal))
                {
                    var isBefore = agentCalls == 0;
                    return new WorkerResult(true, "ok",
                        isBefore
                            ? "feature/TODOAPP-29\nabc123\n\nRUNNER_DIFF\n"
                            : "feature/TODOAPP-29\nabc123\n?? backend/Persistence/Migrations/20261217143600_AddProjectsAndMembers.Designer.cs\nRUNNER_DIFF\n",
                        "", 0, 5, "Inspect ok.");
                }
                return new WorkerResult(true, "ok", "", "", 0, 5, "ok");
            });

        var result = await runner.Run(
            Guid.NewGuid(), "agy", worker, repo, "feature/TODOAPP-29", "{\"issueKey\":\"TODOAPP-29\"}",
            seconds: 600, CancellationToken.None, path: "/workspace/repos/todo-app", issueKey: "TODOAPP-29",
            verifyBuildAndTest: (_, _, _) =>
            {
                verifyCalls++;
                return Task.FromResult(verifyCalls <= 2
                    ? new WorkerResult(false, "failed", "LatestMigrationTargetModel_MatchesModelSnapshot [FAIL]", "", 1, 5, "Test verification failed")
                    : new WorkerResult(true, "ok", "Passed!", "", 0, 5, "Verification checks passed."));
            });

        Assert.NotNull(result);
        Assert.Equal("Completed", result!.Status);
        Assert.Equal(3, agentCalls);
        Assert.True(listCalls >= 3);
    }
}
