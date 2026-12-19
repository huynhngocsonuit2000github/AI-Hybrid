using FactoryCentral.Domain.Deployment;
using FactoryCentral.Infrastructure.DataMigration;
using FactoryCentral.Infrastructure.Persistence;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace FactoryCentral.IntegrationTests;

public class DatabaseMigrationTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), $"fc-mig-{Guid.NewGuid():N}");

    public DatabaseMigrationTests()
    {
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(_tempDir))
        {
            try { Directory.Delete(_tempDir, recursive: true); } catch { }
        }
    }

    [Theory]
    [InlineData(false, 3)]
    [InlineData(true, 1)]
    public async Task DeploymentUpgradeRepairsAlreadyAppliedMigrationWithoutLosingRows(bool keepReviewColumns, int expectedRepairs)
    {
        var options = new DbContextOptionsBuilder<FactoryCentralDbContext>()
            .UseSqlite($"Data Source={Path.Combine(_tempDir, "deployment-upgrade.db")}")
            .Options;
        await using var db = new FactoryCentralDbContext(options);
        await db.Database.MigrateAsync();
        var target = new DeploymentConfiguration { ProjectId = Guid.NewGuid(), Mode = DeploymentModes.Pages, InitializingPagesSite = true };
        var job = new DeploymentJob
        {
            DeploymentId = target.Id, ProjectId = target.ProjectId, Mode = target.Mode, Status = "WaitingForMerge",
            ReviewedHeadSha = new string('a', 40), ReviewSummary = "Reviewed", Logs = "Build log"
        };
        var secret = new DeploymentSecret { DeploymentId = target.Id, Name = "example", ProtectedValue = "encrypted-fixture" };
        db.AddRange(target, job, secret);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        await db.Database.ExecuteSqlRawAsync("ALTER TABLE DeploymentConfigurations DROP COLUMN InitializingPagesSite;");
        if (!keepReviewColumns)
        {
            await db.Database.ExecuteSqlRawAsync("ALTER TABLE DeploymentJobs DROP COLUMN ReviewedHeadSha;");
            await db.Database.ExecuteSqlRawAsync("ALTER TABLE DeploymentJobs DROP COLUMN ReviewSummary;");
        }
        Assert.Contains("20261213083618_AiDeploymentManager", await db.Database.GetAppliedMigrationsAsync());

        Assert.Equal(expectedRepairs, await FactoryCentralDatabaseUpgrade.ApplyAsync(db));
        Assert.Equal(0, await FactoryCentralDatabaseUpgrade.ApplyAsync(db));

        Assert.False((await db.DeploymentConfigurations.SingleAsync(row => row.Id == target.Id)).InitializingPagesSite);
        var upgraded = await db.DeploymentJobs.SingleAsync(row => row.Id == job.Id);
        Assert.Equal(job.Status, upgraded.Status);
        Assert.Equal(job.Logs, upgraded.Logs);
        Assert.Equal(keepReviewColumns ? job.ReviewedHeadSha : null, upgraded.ReviewedHeadSha);
        Assert.Equal(keepReviewColumns ? job.ReviewSummary : null, upgraded.ReviewSummary);
        Assert.Equal(secret.ProtectedValue, (await db.DeploymentSecrets.SingleAsync(row => row.Id == secret.Id)).ProtectedValue);
    }

    [Fact]
    public async Task V1Migration_DryRunAndLive_PreserveEntitiesAndMarkActiveExecutionsForSafeRecovery()
    {
        var managerDb = Path.Combine(_tempDir, "manager.db");
        var runnerDb = Path.Combine(_tempDir, "runner.sqlite");
        var targetDb = Path.Combine(_tempDir, "factory-central.db");
        var srcKeys = Path.Combine(_tempDir, "src-keys");
        var tgtKeys = Path.Combine(_tempDir, "tgt-keys");
        Directory.CreateDirectory(srcKeys);
        await File.WriteAllTextAsync(Path.Combine(srcKeys, "key-test.xml"), "<key id='test'/>");

        // Build synthetic V1 manager.db
        await using (var m = new SqliteConnection($"Data Source={managerDb}"))
        {
            await m.OpenAsync();
            await ExecAsync(m, @"
                CREATE TABLE WorkerTemplates (Id TEXT PRIMARY KEY, Name TEXT, Description TEXT, Version INTEGER, Architecture TEXT, Provider TEXT, BaseImage TEXT, PackagesJson TEXT, CpuLimit REAL, MemoryMiB INTEGER, DiskMiB INTEGER, LinuxUser TEXT, Shell TEXT, RestartPolicy TEXT, HealthProbeCommand TEXT, WorkspacePath TEXT, AuthStrategy TEXT, CacheStrategy TEXT, DefaultEnvJson TEXT, SecretRefsJson TEXT, SshEnabled INTEGER, SshUsername TEXT, NetworkName TEXT, SshInternalPort INTEGER, BindHostLoopback INTEGER, SshPublicKeysJson TEXT, IsSeed INTEGER, CreatedAtUtc INTEGER, UpdatedAtUtc INTEGER);
                CREATE TABLE Workers (Id TEXT PRIMARY KEY, DisplayName TEXT, Provider TEXT, ContainerId TEXT, ConfiguredImage TEXT, ObservedImageId TEXT, AgyVersion TEXT, LogicalWorkspacePath TEXT, WorkspaceVolumeName TEXT, AuthVolumeName TEXT, CpuNanoCpus INTEGER, MemoryBytes INTEGER, DesiredRuntime INTEGER, RuntimeState INTEGER, AuthState INTEGER, SafeAccountLabel TEXT, CreatedAtUtc INTEGER, LastHeartbeatUtc INTEGER, LastExecutionUtc INTEGER, Revision INTEGER, IsDeleted INTEGER, DeletedAtUtc INTEGER, ErrorDetail TEXT, TemplateId TEXT, TemplateName TEXT, TemplateVersion INTEGER, ResolvedConfigSnapshotJson TEXT, LinuxUser TEXT, Shell TEXT, RestartPolicy TEXT, EnvironmentJson TEXT, SecretRefsJson TEXT, NetworkMode TEXT, NetworkAlias TEXT, SshEnabled INTEGER, SshUsername TEXT, SshInternalPort INTEGER, SshHostPort INTEGER, SshBindHost TEXT, SshHostFingerprint TEXT, SshAuthorizedKeysJson TEXT, ManagedSshPrivateKeyProtected TEXT, LastConnectivityCheckJson TEXT);
                INSERT INTO Workers (Id, DisplayName, Provider, ContainerId, ConfiguredImage, LogicalWorkspacePath, WorkspaceVolumeName, AuthVolumeName, CpuNanoCpus, MemoryBytes, DesiredRuntime, RuntimeState, AuthState, CreatedAtUtc, Revision, IsDeleted, LinuxUser, Shell, RestartPolicy, EnvironmentJson, SecretRefsJson, SshEnabled, SshUsername, SshInternalPort, SshAuthorizedKeysJson)
                VALUES ('11111111-1111-1111-1111-111111111111', 'Worker-01', 'codex', 'cid-1', 'local/awm-worker:v1', '/workspace', 'vol-ws-1', 'vol-auth-1', 2000000000, 4294967296, 1, 2, 3, 1700000000000, 1, 0, 'worker', '/bin/bash', 'unless-stopped', '{}', '[]', 1, 'worker', 2222, '[]');
            ");
        }

        // Build synthetic V1 runner.sqlite with 1 completed and 1 in-flight Coding execution
        await using (var r = new SqliteConnection($"Data Source={runnerDb}"))
        {
            await r.OpenAsync();
            await ExecAsync(r, @"
                CREATE TABLE repositories (id TEXT PRIMARY KEY, name TEXT, url TEXT, default_branch TEXT, project_key TEXT, protected_token TEXT, credential_id TEXT, access_mode TEXT, build_command TEXT, test_command TEXT, permission_status TEXT, permission_detail TEXT, permission_checked_at TEXT);
                CREATE TABLE workers (id TEXT PRIMARY KEY, name TEXT, host TEXT, port INTEGER, network TEXT, username TEXT, workspace_root TEXT, host_fingerprint TEXT, protected_key TEXT, revision TEXT, status TEXT, checked_at TEXT, detail TEXT, paused_reason TEXT, paused_at TEXT, ai_config_json TEXT, ai_observation_json TEXT);
                CREATE TABLE task_executions (execution_id TEXT PRIMARY KEY, task_id TEXT, issue_key TEXT, repository_id TEXT, repository_name TEXT, provider TEXT, verification TEXT, timeout_seconds INTEGER, approve_without_checks INTEGER, draft_pr INTEGER, status TEXT, stage TEXT, worker_id TEXT, worker_name TEXT, preparation_correlation_id TEXT, agent_run_id TEXT, branch TEXT, pr_url TEXT, pr_number INTEGER, error TEXT, logs TEXT, summary TEXT, jira_claimed_at TEXT, jira_synced_at TEXT, created_at TEXT, started_at TEXT, finished_at TEXT, updated_at TEXT, execution_type TEXT, base_branch TEXT, expected_head_sha TEXT, base_sha TEXT, conflicting_files_json TEXT, attempt_count INTEGER, priority INTEGER, ai_config_json TEXT, job_identity TEXT, provider_failure TEXT, job_payload_json TEXT, job_result_json TEXT, dependency_status TEXT, blocking_issue_keys_json TEXT, dependency_detail TEXT);
                INSERT INTO repositories (id, name, url, default_branch, project_key, access_mode) VALUES ('22222222-2222-2222-2222-222222222222', 'hello-ai', 'https://github.com/org/hello-ai.git', 'main', 'HWT', 'public');
                INSERT INTO workers (id, name, host, port, network, username, workspace_root, host_fingerprint, revision, status) VALUES ('11111111-1111-1111-1111-111111111111', 'Worker-01', 'worker-01', 2222, 'ai-workers', 'worker', '/workspace', 'SHA256:abc', 'r1', 'connected');
                INSERT INTO task_executions (execution_id, task_id, issue_key, repository_id, provider, timeout_seconds, approve_without_checks, draft_pr, status, stage, logs, created_at, updated_at, execution_type, attempt_count)
                VALUES ('exec-done', 't1', 'HWT-1', '22222222-2222-2222-2222-222222222222', 'codex', 900, 0, 0, 'PR Created', 'completed', 'done', '2026-01-01T00:00:00Z', '2026-01-01T00:01:00Z', 'feature', 1);
                INSERT INTO task_executions (execution_id, task_id, issue_key, repository_id, provider, timeout_seconds, approve_without_checks, draft_pr, status, stage, logs, created_at, updated_at, execution_type, attempt_count)
                VALUES ('exec-active', 't2', 'HWT-2', '22222222-2222-2222-2222-222222222222', 'codex', 900, 0, 0, 'Coding', 'coding', 'in flight', '2026-01-01T00:02:00Z', '2026-01-01T00:03:00Z', 'feature', 1);
            ");
        }

        var migrator = new V1DatabaseMigrator();

        // Dry run creates neither DB nor keys
        var dryReport = await migrator.MigrateAsync(new MigrationOptions(managerDb, runnerDb, targetDb, srcKeys, tgtKeys, DryRun: true));
        Assert.True(dryReport.Success);
        Assert.True(dryReport.DataProtectionKeysPresent);
        Assert.Equal(1, dryReport.ActiveExecutionsMovedToRecoveryRequired);
        Assert.False(File.Exists(targetDb));

        // Live migration
        var liveReport = await migrator.MigrateAsync(new MigrationOptions(managerDb, runnerDb, targetDb, srcKeys, tgtKeys, DryRun: false));
        Assert.True(liveReport.Success, string.Join("; ", liveReport.Errors));
        Assert.True(File.Exists(Path.Combine(tgtKeys, "key-test.xml")));

        var dbOpts = new DbContextOptionsBuilder<FactoryCentralDbContext>().UseSqlite($"Data Source={targetDb}").Options;
        await using var db = new FactoryCentralDbContext(dbOpts);
        Assert.Equal(1, await db.Workers.CountAsync());
        Assert.Equal(1, await db.Projects.CountAsync());
        Assert.Equal(1, await db.WorkerPool.CountAsync());
        Assert.True((await db.WorkerPool.FirstAsync()).IsManagedWorker);

        var active = await db.TaskExecutions.FirstAsync(e => e.ExecutionId == "exec-active");
        Assert.Equal("Recovery Required", active.Status);
    }

    private static async Task ExecAsync(SqliteConnection conn, string sql)
    {
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        await cmd.ExecuteNonQueryAsync();
    }
}
