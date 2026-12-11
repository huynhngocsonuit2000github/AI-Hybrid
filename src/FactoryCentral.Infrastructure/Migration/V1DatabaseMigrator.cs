using System.Text.Json;
using FactoryCentral.Domain.ControlCenter;
using FactoryCentral.Domain.Execution;
using FactoryCentral.Domain.System;
using FactoryCentral.Domain.Workers;
using FactoryCentral.Infrastructure.Persistence;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace FactoryCentral.Infrastructure.DataMigration;

public sealed record MigrationOptions(
    string? ManagerDbPath,
    string? RunnerDbPath,
    string TargetDbPath,
    string? SourceKeysDir = null,
    string? TargetKeysDir = null,
    bool DryRun = false);

public sealed record MigrationTableSummary(
    string TableName,
    int SourceCount,
    int InsertedCount,
    int SkippedExistingCount);

public sealed record MigrationReport(
    bool DryRun,
    bool Success,
    string? BackupPath,
    bool DataProtectionKeysPresent,
    List<MigrationTableSummary> Tables,
    int ActiveExecutionsMovedToRecoveryRequired,
    Dictionary<string, string> IdMappings,
    List<string> Warnings,
    List<string> Errors,
    string RollbackInstructions,
    long CompletedAtUtc);

public sealed class V1DatabaseMigrator
{
    public async Task<MigrationReport> MigrateAsync(MigrationOptions options, CancellationToken ct = default)
    {
        var tables = new List<MigrationTableSummary>();
        var idMappings = new Dictionary<string, string>();
        var warnings = new List<string>();
        var errors = new List<string>();
        string? backupPath = null;
        int activeRecovered = 0;

        if (!string.IsNullOrWhiteSpace(options.ManagerDbPath) && !File.Exists(options.ManagerDbPath))
            errors.Add($"Source Manager DB not found: {options.ManagerDbPath}");
        if (!string.IsNullOrWhiteSpace(options.RunnerDbPath) && !File.Exists(options.RunnerDbPath))
            errors.Add($"Source Runner DB not found: {options.RunnerDbPath}");
        if (errors.Count > 0)
        {
            return new MigrationReport(options.DryRun, false, null, false, tables, 0, idMappings, warnings, errors,
                BuildRollbackInstructions(null), DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        }

        // Handle target backup & DataProtection keys verification/copy
        bool keysOk = false;
        if (!string.IsNullOrWhiteSpace(options.TargetKeysDir))
        {
            Directory.CreateDirectory(options.TargetKeysDir);
            if (!string.IsNullOrWhiteSpace(options.SourceKeysDir) && Directory.Exists(options.SourceKeysDir))
            {
                var keyFiles = Directory.GetFiles(options.SourceKeysDir, "key-*.xml");
                if (keyFiles.Length > 0)
                {
                    keysOk = true;
                    if (!options.DryRun)
                    {
                        foreach (var kf in keyFiles)
                        {
                            var dest = Path.Combine(options.TargetKeysDir, Path.GetFileName(kf));
                            if (!File.Exists(dest))
                                File.Copy(kf, dest, overwrite: false);
                        }
                    }
                }
            }
            else
            {
                keysOk = Directory.GetFiles(options.TargetKeysDir, "key-*.xml").Length > 0;
            }
        }
        if (!keysOk && !string.IsNullOrWhiteSpace(options.ManagerDbPath))
        {
            warnings.Add("No ASP.NET DataProtection key-*.xml files found in SourceKeysDir/TargetKeysDir; existing ManagedSshPrivateKeyProtected values may require key rotation if keys were not copied.");
        }

        if (!options.DryRun && File.Exists(options.TargetDbPath))
        {
            backupPath = $"{options.TargetDbPath}.bak-{DateTimeOffset.UtcNow:yyyyMMddHHmmss}";
            File.Copy(options.TargetDbPath, backupPath, overwrite: true);
        }

        var targetDir = Path.GetDirectoryName(Path.GetFullPath(options.TargetDbPath));
        if (!string.IsNullOrEmpty(targetDir)) Directory.CreateDirectory(targetDir);

        var dbOpts = new DbContextOptionsBuilder<FactoryCentralDbContext>()
            .UseSqlite($"Data Source={options.TargetDbPath}")
            .Options;

        await using var targetDb = new FactoryCentralDbContext(dbOpts);
        if (!options.DryRun)
        {
            await targetDb.Database.MigrateAsync(ct);
        }
        else if (!File.Exists(options.TargetDbPath))
        {
            // In dry-run against non-existent target DB, count source rows only
            warnings.Add($"Target DB '{options.TargetDbPath}' does not exist yet; dry-run reports source counts.");
        }

        var existingWorkers = File.Exists(options.TargetDbPath)
            ? await targetDb.Workers.AsNoTracking().Select(w => w.Id).ToHashSetAsync(ct)
            : new HashSet<Guid>();
        var existingTemplates = File.Exists(options.TargetDbPath)
            ? await targetDb.WorkerTemplates.AsNoTracking().Select(t => t.Id).ToHashSetAsync(ct)
            : new HashSet<Guid>();
        var existingAdmins = File.Exists(options.TargetDbPath)
            ? await targetDb.Admins.AsNoTracking().Select(a => a.Username).ToHashSetAsync(ct)
            : new HashSet<string>();

        // 1. Migrate Manager SQLite DB (read-only)
        if (!string.IsNullOrWhiteSpace(options.ManagerDbPath))
        {
            await using var src = new SqliteConnection($"Data Source={options.ManagerDbPath};Mode=ReadOnly");
            await src.OpenAsync(ct);

            await using var tx = !options.DryRun ? await targetDb.Database.BeginTransactionAsync(ct) : null;
            try
            {
                // Templates
                if (await TableExistsAsync(src, "WorkerTemplates", ct))
                {
                    int srcCount = 0, ins = 0, skip = 0;
                    await using var cmd = src.CreateCommand();
                    cmd.CommandText = "SELECT Id, Name, Description, Version, Architecture, Provider, BaseImage, PackagesJson, CpuLimit, MemoryMiB, DiskMiB, LinuxUser, Shell, RestartPolicy, HealthProbeCommand, WorkspacePath, AuthStrategy, CacheStrategy, DefaultEnvJson, SecretRefsJson, SshEnabled, SshUsername, NetworkName, SshInternalPort, BindHostLoopback, SshPublicKeysJson, IsSeed, CreatedAtUtc, UpdatedAtUtc FROM WorkerTemplates";
                    await using var r = await cmd.ExecuteReaderAsync(ct);
                    while (await r.ReadAsync(ct))
                    {
                        srcCount++;
                        var id = Guid.Parse(r.GetString(0));
                        if (existingTemplates.Contains(id)) { skip++; continue; }
                        ins++;
                        if (!options.DryRun)
                        {
                            targetDb.WorkerTemplates.Add(new WorkerTemplate
                            {
                                Id = id,
                                Name = r.GetString(1),
                                Description = r.IsDBNull(2) ? null : r.GetString(2),
                                Version = r.GetInt32(3),
                                Architecture = r.GetString(4),
                                Provider = r.GetString(5),
                                BaseImage = r.GetString(6),
                                PackagesJson = r.GetString(7),
                                CpuLimit = r.GetDouble(8),
                                MemoryMiB = r.GetInt64(9),
                                DiskMiB = r.IsDBNull(10) ? null : r.GetInt64(10),
                                LinuxUser = r.GetString(11),
                                Shell = r.GetString(12),
                                RestartPolicy = r.GetString(13),
                                HealthProbeCommand = r.GetString(14),
                                WorkspacePath = r.GetString(15),
                                AuthStrategy = r.GetString(16),
                                CacheStrategy = r.IsDBNull(17) ? null : r.GetString(17),
                                DefaultEnvJson = r.GetString(18),
                                SecretRefsJson = r.GetString(19),
                                SshEnabled = r.GetInt32(20) != 0,
                                SshUsername = r.GetString(21),
                                NetworkName = r.GetString(22),
                                SshInternalPort = r.GetInt32(23),
                                BindHostLoopback = r.GetInt32(24) != 0,
                                SshPublicKeysJson = r.GetString(25),
                                IsSeed = r.GetInt32(26) != 0,
                                CreatedAtUtc = r.GetInt64(27),
                                UpdatedAtUtc = r.GetInt64(28)
                            });
                            existingTemplates.Add(id);
                        }
                    }
                    tables.Add(new("manager.WorkerTemplates", srcCount, ins, skip));
                }

                // Workers
                if (await TableExistsAsync(src, "Workers", ct))
                {
                    int srcCount = 0, ins = 0, skip = 0;
                    await using var cmd = src.CreateCommand();
                    cmd.CommandText = "SELECT Id, DisplayName, Provider, ContainerId, ConfiguredImage, ObservedImageId, AgyVersion, LogicalWorkspacePath, WorkspaceVolumeName, AuthVolumeName, CpuNanoCpus, MemoryBytes, DesiredRuntime, RuntimeState, AuthState, SafeAccountLabel, CreatedAtUtc, LastHeartbeatUtc, LastExecutionUtc, Revision, IsDeleted, DeletedAtUtc, ErrorDetail, TemplateId, TemplateName, TemplateVersion, ResolvedConfigSnapshotJson, LinuxUser, Shell, RestartPolicy, EnvironmentJson, SecretRefsJson, NetworkMode, NetworkAlias, SshEnabled, SshUsername, SshInternalPort, SshHostPort, SshBindHost, SshHostFingerprint, SshAuthorizedKeysJson, ManagedSshPrivateKeyProtected, LastConnectivityCheckJson FROM Workers WHERE IsDeleted = 0";
                    await using var r = await cmd.ExecuteReaderAsync(ct);
                    while (await r.ReadAsync(ct))
                    {
                        srcCount++;
                        var id = Guid.Parse(r.GetString(0));
                        idMappings[$"worker:{id}"] = id.ToString();
                        if (existingWorkers.Contains(id)) { skip++; continue; }
                        ins++;
                        if (!options.DryRun)
                        {
                            targetDb.Workers.Add(new Worker
                            {
                                Id = id,
                                DisplayName = r.GetString(1),
                                Provider = r.GetString(2),
                                ContainerId = r.IsDBNull(3) ? null : r.GetString(3),
                                ConfiguredImage = r.GetString(4),
                                ObservedImageId = r.IsDBNull(5) ? null : r.GetString(5),
                                AgyVersion = r.IsDBNull(6) ? null : r.GetString(6),
                                LogicalWorkspacePath = r.GetString(7),
                                WorkspaceVolumeName = r.GetString(8),
                                AuthVolumeName = r.GetString(9),
                                CpuNanoCpus = r.GetInt64(10),
                                MemoryBytes = r.GetInt64(11),
                                DesiredRuntime = ParseEnum(r.GetValue(12), DesiredRuntime.Stopped),
                                RuntimeState = ParseEnum(r.GetValue(13), RuntimeState.Stopped),
                                AuthState = ParseEnum(r.GetValue(14), AuthState.Unknown),
                                SafeAccountLabel = r.IsDBNull(15) ? null : r.GetString(15),
                                CreatedAtUtc = r.GetInt64(16),
                                LastHeartbeatUtc = r.IsDBNull(17) ? null : r.GetInt64(17),
                                LastExecutionUtc = r.IsDBNull(18) ? null : r.GetInt64(18),
                                Revision = r.GetInt32(19),
                                IsDeleted = false,
                                DeletedAtUtc = null,
                                ErrorDetail = r.IsDBNull(22) ? null : r.GetString(22),
                                TemplateId = r.IsDBNull(23) ? null : Guid.Parse(r.GetString(23)),
                                TemplateName = r.IsDBNull(24) ? null : r.GetString(24),
                                TemplateVersion = r.IsDBNull(25) ? null : r.GetInt32(25),
                                ResolvedConfigSnapshotJson = r.IsDBNull(26) ? null : r.GetString(26),
                                LinuxUser = r.GetString(27),
                                Shell = r.GetString(28),
                                RestartPolicy = r.GetString(29),
                                EnvironmentJson = r.GetString(30),
                                SecretRefsJson = r.GetString(31),
                                NetworkMode = r.IsDBNull(32) ? null : r.GetString(32),
                                NetworkAlias = r.IsDBNull(33) ? null : r.GetString(33),
                                SshEnabled = r.GetInt32(34) != 0,
                                SshUsername = r.GetString(35),
                                SshInternalPort = r.GetInt32(36),
                                SshHostPort = r.IsDBNull(37) ? null : r.GetInt32(37),
                                SshBindHost = r.IsDBNull(38) ? null : r.GetString(38),
                                SshHostFingerprint = r.IsDBNull(39) ? null : r.GetString(39),
                                SshAuthorizedKeysJson = r.GetString(40),
                                ManagedSshPrivateKeyProtected = r.IsDBNull(41) ? null : r.GetString(41),
                                LastConnectivityCheckJson = r.IsDBNull(42) ? null : r.GetString(42)
                            });
                            existingWorkers.Add(id);
                        }
                    }
                    tables.Add(new("manager.Workers", srcCount, ins, skip));
                }

                // Admins
                if (await TableExistsAsync(src, "Admins", ct))
                {
                    int srcCount = 0, ins = 0, skip = 0;
                    await using var cmd = src.CreateCommand();
                    cmd.CommandText = "SELECT Id, Username, PasswordHash, CreatedAtUtc, LastLoginAtUtc FROM Admins";
                    await using var r = await cmd.ExecuteReaderAsync(ct);
                    while (await r.ReadAsync(ct))
                    {
                        srcCount++;
                        var username = r.GetString(1);
                        if (existingAdmins.Contains(username)) { skip++; continue; }
                        ins++;
                        if (!options.DryRun)
                        {
                            targetDb.Admins.Add(new AdminUser
                            {
                                Id = Guid.Parse(r.GetString(0)),
                                Username = username,
                                PasswordHash = r.GetString(2),
                                CreatedAtUtc = r.GetInt64(3),
                                LastLoginAtUtc = r.IsDBNull(4) ? null : r.GetInt64(4)
                            });
                            existingAdmins.Add(username);
                        }
                    }
                    tables.Add(new("manager.Admins", srcCount, ins, skip));
                }

                if (!options.DryRun)
                {
                    await targetDb.SaveChangesAsync(ct);
                    await tx!.CommitAsync(ct);
                }
            }
            catch (Exception ex)
            {
                if (tx is not null) await tx.RollbackAsync(ct);
                errors.Add($"Manager DB migration failed: {ex.Message}");
            }
        }

        // 2. Migrate Runner SQLite DB (read-only)
        if (!string.IsNullOrWhiteSpace(options.RunnerDbPath) && errors.Count == 0)
        {
            await using var src = new SqliteConnection($"Data Source={options.RunnerDbPath};Mode=ReadOnly");
            await src.OpenAsync(ct);

            await using var tx = !options.DryRun ? await targetDb.Database.BeginTransactionAsync(ct) : null;
            try
            {
                var existingCreds = File.Exists(options.TargetDbPath)
                    ? await targetDb.GitHubCredentials.AsNoTracking().Select(c => c.Id).ToHashSetAsync(ct)
                    : new HashSet<Guid>();
                var existingProjects = File.Exists(options.TargetDbPath)
                    ? await targetDb.Projects.AsNoTracking().Select(p => p.Id).ToHashSetAsync(ct)
                    : new HashSet<Guid>();
                var existingPool = File.Exists(options.TargetDbPath)
                    ? await targetDb.WorkerPool.AsNoTracking().Select(w => w.WorkerId).ToHashSetAsync(ct)
                    : new HashSet<Guid>();
                var existingTasks = File.Exists(options.TargetDbPath)
                    ? await targetDb.JiraTasks.AsNoTracking().Select(t => t.Id).ToHashSetAsync(ct)
                    : new HashSet<string>();
                var existingExecs = File.Exists(options.TargetDbPath)
                    ? await targetDb.TaskExecutions.AsNoTracking().Select(e => e.ExecutionId).ToHashSetAsync(ct)
                    : new HashSet<string>();
                var existingDeliveries = File.Exists(options.TargetDbPath)
                    ? await targetDb.TaskDeliveries.AsNoTracking().Select(d => d.TaskId).ToHashSetAsync(ct)
                    : new HashSet<string>();
                var existingReviews = File.Exists(options.TargetDbPath)
                    ? await targetDb.PrReviews.AsNoTracking().Select(r => r.Id).ToHashSetAsync(ct)
                    : new HashSet<string>();

                var existingConflicts = File.Exists(options.TargetDbPath)
                    ? await targetDb.PrConflicts.AsNoTracking().Select(c => c.Id).ToHashSetAsync(ct)
                    : new HashSet<string>();
                var existingDeps = File.Exists(options.TargetDbPath)
                    ? await targetDb.TaskDependencies.AsNoTracking().Select(d => d.Id).ToHashSetAsync(ct)
                    : new HashSet<string>();
                var existingDepStates = File.Exists(options.TargetDbPath)
                    ? await targetDb.JiraDependencyStates.AsNoTracking().Select(d => d.IssueKey).ToHashSetAsync(ct)
                    : new HashSet<string>();
                var existingSummaries = File.Exists(options.TargetDbPath)
                    ? await targetDb.ExecutionChangeSummaries.AsNoTracking().Select(s => s.Id).ToHashSetAsync(ct)
                    : new HashSet<string>();
                var existingAgentRuns = File.Exists(options.TargetDbPath)
                    ? await targetDb.AgentRuns.AsNoTracking().Select(a => a.RunId).ToHashSetAsync(ct)
                    : new HashSet<Guid>();

                // GitHub Credentials ("credentials" in real V1 or "github_credentials" in test DBs)
                var credTable = await TableExistsAsync(src, "credentials", ct) ? "credentials"
                    : await TableExistsAsync(src, "github_credentials", ct) ? "github_credentials" : null;
                if (credTable is not null)
                {
                    int s = 0, ins = 0, sk = 0;
                    await using var cmd = src.CreateCommand();
                    cmd.CommandText = $"SELECT id, name, username, protected_token, auth_status, detail, checked_at FROM {credTable}";
                    await using var r = await cmd.ExecuteReaderAsync(ct);
                    while (await r.ReadAsync(ct))
                    {
                        s++;
                        var id = Guid.Parse(r.GetString(0));
                        idMappings[$"credential:{id}"] = id.ToString();
                        if (existingCreds.Contains(id)) { sk++; continue; }
                        ins++;
                        if (!options.DryRun)
                        {
                            targetDb.GitHubCredentials.Add(new GitHubCredential
                            {
                                Id = id,
                                Name = r.GetString(1),
                                Username = r.GetString(2),
                                ProtectedToken = r.GetString(3),
                                AuthStatus = r.IsDBNull(4) ? "untested" : r.GetString(4),
                                Detail = r.IsDBNull(5) ? null : r.GetString(5),
                                CheckedAt = r.IsDBNull(6) ? null : r.GetString(6)
                            });
                            existingCreds.Add(id);
                        }
                    }
                    tables.Add(new($"runner.{credTable}", s, ins, sk));
                }

                // Projects / Repositories
                var projectIds = new List<Guid>();
                if (await TableExistsAsync(src, "repositories", ct))
                {
                    int s = 0, ins = 0, sk = 0;
                    var cols = await GetColumnsAsync(src, "repositories", ct);
                    await using var cmd = src.CreateCommand();
                    cmd.CommandText = "SELECT * FROM repositories";
                    await using var r = await cmd.ExecuteReaderAsync(ct);
                    while (await r.ReadAsync(ct))
                    {
                        s++;
                        var id = Guid.Parse(GetStr(r, cols, "id")!);
                        projectIds.Add(id);
                        idMappings[$"project:{id}"] = id.ToString();
                        if (existingProjects.Contains(id)) { sk++; continue; }
                        ins++;
                        if (!options.DryRun)
                        {
                            var credRaw = GetStr(r, cols, "credential_id");
                            targetDb.Projects.Add(new ProjectConfig
                            {
                                Id = id,
                                Name = GetStr(r, cols, "name")!,
                                GitHubUrl = GetStr(r, cols, "url")!,
                                DefaultBranch = GetStr(r, cols, "default_branch") ?? "main",
                                JiraProjectKey = GetStr(r, cols, "project_key")!,
                                ProtectedLegacyToken = GetStr(r, cols, "protected_token"),
                                CredentialId = Guid.TryParse(credRaw, out var cid) ? cid : null,
                                AccessMode = GetStr(r, cols, "access_mode") ?? "public",
                                BuildCommand = GetStr(r, cols, "build_command"),
                                TestCommand = GetStr(r, cols, "test_command"),
                                PermissionStatus = GetStr(r, cols, "permission_status"),
                                PermissionDetail = GetStr(r, cols, "permission_detail"),
                                PermissionCheckedAt = GetStr(r, cols, "permission_checked_at")
                            });
                            existingProjects.Add(id);
                        }
                    }
                    tables.Add(new("runner.repositories->Projects", s, ins, sk));
                }

                // Load worker_ai table if present (real V1 runner stores AI config & observation separately)
                var workerAiMap = new Dictionary<Guid, (string? Selection, string? Observation)>();
                if (await TableExistsAsync(src, "worker_ai", ct))
                {
                    await using var aiCmd = src.CreateCommand();
                    aiCmd.CommandText = "SELECT worker_id, configuration, observation FROM worker_ai";
                    await using var ar = await aiCmd.ExecuteReaderAsync(ct);
                    while (await ar.ReadAsync(ct))
                    {
                        if (Guid.TryParse(ar.GetString(0), out var wid))
                            workerAiMap[wid] = (ar.IsDBNull(1) ? null : ar.GetString(1), ar.IsDBNull(2) ? null : ar.GetString(2));
                    }
                }

                // Runner Workers -> WorkerPool
                if (await TableExistsAsync(src, "workers", ct))
                {
                    int s = 0, ins = 0, sk = 0;
                    var cols = await GetColumnsAsync(src, "workers", ct);
                    await using var cmd = src.CreateCommand();
                    cmd.CommandText = "SELECT * FROM workers";
                    await using var r = await cmd.ExecuteReaderAsync(ct);
                    while (await r.ReadAsync(ct))
                    {
                        s++;
                        var id = Guid.Parse(GetStr(r, cols, "id")!);
                        idMappings[$"pool_worker:{id}"] = id.ToString();
                        if (existingPool.Contains(id)) { sk++; continue; }
                        ins++;
                        if (!options.DryRun)
                        {
                            string name = "", host = "", username = "worker", root = "/workspace", fp = "";
                            string? network = null;
                            int port = 2222;
                            var cfgJson = GetStr(r, cols, "config");
                            if (!string.IsNullOrWhiteSpace(cfgJson))
                            {
                                using var doc = JsonDocument.Parse(cfgJson);
                                var el = doc.RootElement;
                                name = el.TryGetProperty("name", out var pn) ? pn.GetString() ?? "" : "";
                                host = el.TryGetProperty("host", out var ph) ? ph.GetString() ?? "" : "";
                                port = el.TryGetProperty("port", out var pp) && pp.TryGetInt32(out var pv) ? pv : 2222;
                                network = el.TryGetProperty("network", out var pnw) ? pnw.GetString() : null;
                                username = el.TryGetProperty("username", out var pu) ? pu.GetString() ?? "worker" : "worker";
                                root = el.TryGetProperty("workspaceRoot", out var pr) ? pr.GetString() ?? "/workspace" : "/workspace";
                                fp = el.TryGetProperty("hostFingerprint", out var pf) ? pf.GetString() ?? "" : "";
                            }
                            else
                            {
                                name = GetStr(r, cols, "name") ?? id.ToString("N")[..8];
                                host = GetStr(r, cols, "host") ?? name;
                                port = GetInt(r, cols, "port") ?? 2222;
                                network = GetStr(r, cols, "network");
                                username = GetStr(r, cols, "username") ?? "worker";
                                root = GetStr(r, cols, "workspace_root") ?? "/workspace";
                                fp = GetStr(r, cols, "host_fingerprint") ?? "";
                            }

                            workerAiMap.TryGetValue(id, out var aiPair);
                            var aiSel = GetStr(r, cols, "ai_config_json") ?? aiPair.Selection;
                            var aiObs = GetStr(r, cols, "ai_observation_json") ?? aiPair.Observation;
                            var pausedAt = GetStr(r, cols, "paused_at");

                            targetDb.WorkerPool.Add(new WorkerPoolEntry
                            {
                                WorkerId = id,
                                DisplayName = name,
                                IsManagedWorker = existingWorkers.Contains(id),
                                Host = host,
                                Port = port,
                                Network = network,
                                Username = username,
                                WorkspaceRoot = root,
                                HostFingerprint = fp,
                                ProtectedPrivateKey = GetStr(r, cols, "protected_key"),
                                Revision = GetStr(r, cols, "revision") ?? Guid.NewGuid().ToString("N"),
                                SshStatus = GetStr(r, cols, "status") ?? "registered",
                                LastCheckedAt = GetStr(r, cols, "checked_at"),
                                Detail = GetStr(r, cols, "detail"),
                                IsPaused = !string.IsNullOrEmpty(pausedAt),
                                PausedReason = GetStr(r, cols, "paused_reason"),
                                PausedAt = pausedAt,
                                AiSelectionJson = aiSel,
                                AiObservationJson = aiObs
                            });
                            existingPool.Add(id);

                            foreach (var pid in projectIds)
                            {
                                if (!await targetDb.ProjectWorkerAssignments.AnyAsync(a => a.ProjectId == pid && a.WorkerId == id, ct))
                                {
                                    targetDb.ProjectWorkerAssignments.Add(new ProjectWorkerAssignment { ProjectId = pid, WorkerId = id });
                                }
                            }
                        }
                    }
                    tables.Add(new("runner.workers->WorkerPool", s, ins, sk));
                }

                // Tasks ("tasks" in real V1 or "jira_tasks" in test DBs)
                var tasksTable = await TableExistsAsync(src, "tasks", ct) ? "tasks"
                    : await TableExistsAsync(src, "jira_tasks", ct) ? "jira_tasks" : null;
                if (tasksTable is not null)
                {
                    int s = 0, ins = 0, sk = 0;
                    var cols = await GetColumnsAsync(src, tasksTable, ct);
                    await using var cmd = src.CreateCommand();
                    cmd.CommandText = $"SELECT * FROM {tasksTable}";
                    await using var r = await cmd.ExecuteReaderAsync(ct);
                    while (await r.ReadAsync(ct))
                    {
                        s++;
                        var id = GetStr(r, cols, "id")!;
                        if (existingTasks.Contains(id)) { sk++; continue; }
                        ins++;
                        if (!options.DryRun)
                        {
                            targetDb.JiraTasks.Add(new JiraTask
                            {
                                Id = id,
                                JiraSite = GetStr(r, cols, "jira_site")!,
                                IssueId = GetStr(r, cols, "issue_id")!,
                                IssueKey = GetStr(r, cols, "issue_key")!,
                                Summary = GetStr(r, cols, "summary")!,
                                JiraStatus = GetStr(r, cols, "jira_status")!,
                                Priority = GetStr(r, cols, "priority"),
                                ReceivedAt = GetStr(r, cols, "received_at")!,
                                LastReceivedAt = GetStr(r, cols, "last_received_at")!,
                                ProcessingStatus = GetStr(r, cols, "processing_status")!,
                                JiraUpdatedAt = GetStr(r, cols, "jira_updated_at")!,
                                LastUpdatedAt = GetStr(r, cols, "last_updated_at"),
                                PayloadJson = GetStr(r, cols, "payload") ?? GetStr(r, cols, "payload_json") ?? "{}",
                                LifecycleStatus = GetStr(r, cols, "lifecycle_status"),
                                LifecycleLabel = GetStr(r, cols, "lifecycle_label"),
                                LifecycleReason = GetStr(r, cols, "lifecycle_reason"),
                                LifecyclePrUrl = GetStr(r, cols, "lifecycle_pr_url"),
                                LifecycleExecutionId = GetStr(r, cols, "lifecycle_execution_id"),
                                LifecycleWorkerName = GetStr(r, cols, "lifecycle_worker_name"),
                                LifecycleComment = GetStr(r, cols, "lifecycle_comment"),
                                LifecycleVersion = GetLong(r, cols, "lifecycle_version") ?? 0,
                                JiraSyncedVersion = GetLong(r, cols, "jira_synced_version") ?? 0,
                                JiraSyncError = GetStr(r, cols, "jira_sync_error")
                            });
                            existingTasks.Add(id);
                        }
                    }
                    tables.Add(new($"runner.{tasksTable}->JiraTasks", s, ins, sk));
                }

                // Task Executions
                if (await TableExistsAsync(src, "task_executions", ct))
                {
                    int s = 0, ins = 0, sk = 0;
                    var cols = await GetColumnsAsync(src, "task_executions", ct);
                    await using var cmd = src.CreateCommand();
                    cmd.CommandText = "SELECT * FROM task_executions";
                    await using var r = await cmd.ExecuteReaderAsync(ct);
                    while (await r.ReadAsync(ct))
                    {
                        s++;
                        var eid = GetStr(r, cols, "execution_id")!;
                        if (existingExecs.Contains(eid)) { sk++; continue; }
                        ins++;
                        var status = GetStr(r, cols, "status") ?? "Failed";
                        var logs = GetStr(r, cols, "logs") ?? "";
                        var err = GetStr(r, cols, "error_message") ?? GetStr(r, cols, "error");
                        if (status is "Preparing" or "Coding" or "Verifying" or "Delivering")
                        {
                            activeRecovered++;
                            status = "Recovery Required";
                            err = "Migrated from active Runner state to Recovery Required (cutover safety; verify before retry).";
                            logs += $"\n[{DateTimeOffset.UtcNow:O}] {err}";
                        }
                        if (!options.DryRun)
                        {
                            targetDb.TaskExecutions.Add(new TaskExecution
                            {
                                ExecutionId = eid,
                                TaskId = GetStr(r, cols, "task_id")!,
                                IssueKey = GetStr(r, cols, "issue_key")!,
                                RepositoryId = Guid.TryParse(GetStr(r, cols, "repository_id"), out var rid) ? rid : null,
                                RepositoryName = GetStr(r, cols, "repository_name"),
                                Provider = GetStr(r, cols, "provider") ?? "codex",
                                Verification = GetStr(r, cols, "verification"),
                                TimeoutSeconds = GetInt(r, cols, "timeout_seconds") ?? 900,
                                ApproveWithoutChecks = (GetInt(r, cols, "approve_without_checks") ?? 0) != 0,
                                DraftPr = (GetInt(r, cols, "draft_pr") ?? 0) != 0,
                                Status = status,
                                Stage = GetStr(r, cols, "stage") ?? status.ToLowerInvariant(),
                                WorkerId = Guid.TryParse(GetStr(r, cols, "worker_id"), out var wid) ? wid : null,
                                WorkerName = GetStr(r, cols, "worker_name"),
                                CheckoutPath = GetStr(r, cols, "checkout_path"),
                                PreparationCorrelationId = GetStr(r, cols, "preparation_correlation_id"),
                                AgentRunId = Guid.TryParse(GetStr(r, cols, "agent_run_id"), out var arid) ? arid : null,
                                CommitSha = GetStr(r, cols, "commit_sha"),
                                RemoteCommitSha = GetStr(r, cols, "remote_commit_sha"),
                                Branch = GetStr(r, cols, "branch"),
                                PrUrl = GetStr(r, cols, "pr_url"),
                                PrNumber = GetInt(r, cols, "pr_number"),
                                BuildStatus = GetStr(r, cols, "build_status"),
                                TestStatus = GetStr(r, cols, "test_status"),
                                ErrorMessage = err,
                                Logs = logs,
                                JiraClaimedAt = GetStr(r, cols, "jira_claimed_at"),
                                JiraSyncedAt = GetStr(r, cols, "jira_synced_at"),
                                CreatedAt = GetStr(r, cols, "created_at") ?? DateTimeOffset.UtcNow.ToString("O"),
                                StartedAt = GetStr(r, cols, "started_at"),
                                FinishedAt = GetStr(r, cols, "finished_at"),
                                UpdatedAt = GetStr(r, cols, "updated_at") ?? DateTimeOffset.UtcNow.ToString("O"),
                                ExecutionType = GetStr(r, cols, "execution_type") ?? "feature",
                                BaseBranch = GetStr(r, cols, "base_branch"),
                                ExpectedHeadSha = GetStr(r, cols, "expected_head_sha"),
                                BaseSha = GetStr(r, cols, "base_sha"),
                                ConflictingFilesJson = GetStr(r, cols, "conflicting_files") ?? GetStr(r, cols, "conflicting_files_json"),
                                AttemptCount = GetInt(r, cols, "attempt_count") ?? 0,
                                Priority = GetInt(r, cols, "priority"),
                                AiSelectionJson = GetStr(r, cols, "ai_selection") ?? GetStr(r, cols, "ai_config_json"),
                                JobIdentity = GetStr(r, cols, "job_identity"),
                                ProviderFailure = GetStr(r, cols, "provider_failure"),
                                JobPayloadJson = GetStr(r, cols, "job_payload_json") ?? GetStr(r, cols, "job_payload"),
                                JobResultJson = GetStr(r, cols, "job_result_json") ?? GetStr(r, cols, "job_result"),
                                DependencyStatus = GetStr(r, cols, "dependency_status"),
                                BlockingIssueKeysJson = GetStr(r, cols, "blocking_issue_keys") ?? GetStr(r, cols, "blocking_issue_keys_json"),
                                DependencyDetail = GetStr(r, cols, "dependency_detail")
                            });
                            existingExecs.Add(eid);
                        }
                    }
                    tables.Add(new("runner.task_executions", s, ins, sk));
                }

                // Task Deliveries
                if (await TableExistsAsync(src, "task_deliveries", ct))
                {
                    int s = 0, ins = 0, sk = 0;
                    var cols = await GetColumnsAsync(src, "task_deliveries", ct);
                    await using var cmd = src.CreateCommand();
                    cmd.CommandText = "SELECT * FROM task_deliveries";
                    await using var r = await cmd.ExecuteReaderAsync(ct);
                    while (await r.ReadAsync(ct))
                    {
                        s++;
                        var tid = GetStr(r, cols, "task_id")!;
                        if (existingDeliveries.Contains(tid)) { sk++; continue; }
                        ins++;
                        if (!options.DryRun)
                        {
                            targetDb.TaskDeliveries.Add(new TaskDelivery
                            {
                                TaskId = tid,
                                IssueKey = GetStr(r, cols, "issue_key")!,
                                WorkerId = Guid.Parse(GetStr(r, cols, "worker_id")!),
                                RepositoryId = Guid.Parse(GetStr(r, cols, "repository_id")!),
                                PreparationCorrelationId = GetStr(r, cols, "preparation_correlation_id")!,
                                AgentRunId = Guid.Parse(GetStr(r, cols, "agent_run_id")!),
                                Branch = GetStr(r, cols, "branch")!,
                                CommitSha = GetStr(r, cols, "commit_sha")!,
                                RemoteCommitSha = GetStr(r, cols, "remote_commit_sha")!,
                                PrUrl = GetStr(r, cols, "pr_url")!,
                                PrNumber = GetInt(r, cols, "pr_number") ?? 0,
                                CreatedAt = GetStr(r, cols, "created_at")!,
                                MergedAt = GetStr(r, cols, "merged_at"),
                                ClosedWithoutMergeAt = GetStr(r, cols, "closed_without_merge_at")
                            });
                            existingDeliveries.Add(tid);
                        }
                    }
                    tables.Add(new("runner.task_deliveries", s, ins, sk));
                }

                // PR Reviews
                if (await TableExistsAsync(src, "pr_reviews", ct))
                {
                    int s = 0, ins = 0, sk = 0;
                    var cols = await GetColumnsAsync(src, "pr_reviews", ct);
                    await using var cmd = src.CreateCommand();
                    cmd.CommandText = "SELECT * FROM pr_reviews";
                    await using var r = await cmd.ExecuteReaderAsync(ct);
                    while (await r.ReadAsync(ct))
                    {
                        s++;
                        var rid = GetStr(r, cols, "id")!;
                        if (existingReviews.Contains(rid)) { sk++; continue; }
                        ins++;
                        if (!options.DryRun)
                        {
                            targetDb.PrReviews.Add(new PrReview
                            {
                                Id = rid,
                                TaskId = GetStr(r, cols, "task_id")!,
                                IssueKey = GetStr(r, cols, "issue_key")!,
                                RepositoryId = Guid.Parse(GetStr(r, cols, "repository_id")!),
                                PrNumber = GetInt(r, cols, "pr_number") ?? 0,
                                PrUrl = GetStr(r, cols, "pr_url")!,
                                Branch = GetStr(r, cols, "branch")!,
                                BaseBranch = GetStr(r, cols, "base_branch")!,
                                HeadSha = GetStr(r, cols, "head_sha")!,
                                Status = GetStr(r, cols, "status")!,
                                Verdict = GetStr(r, cols, "verdict"),
                                ReviewComment = GetStr(r, cols, "review_comment"),
                                WorkerName = GetStr(r, cols, "worker_name"),
                                ExecutionId = GetStr(r, cols, "execution_id"),
                                GitHubCommentedAt = GetStr(r, cols, "github_commented_at"),
                                JiraSyncedAt = GetStr(r, cols, "jira_synced_at"),
                                CreatedAt = GetStr(r, cols, "created_at")!,
                                UpdatedAt = GetStr(r, cols, "updated_at")!,
                                BaseSha = GetStr(r, cols, "base_sha"),
                                FixExecutionId = GetStr(r, cols, "fix_execution_id"),
                                FixStatus = GetStr(r, cols, "fix_status"),
                                FixSyncedAt = GetStr(r, cols, "fix_synced_at")
                            });
                            existingReviews.Add(rid);
                        }
                    }
                    tables.Add(new("runner.pr_reviews", s, ins, sk));
                }

                // PR Conflicts
                if (await TableExistsAsync(src, "pr_conflicts", ct))
                {
                    int s = 0, ins = 0, sk = 0;
                    var cols = await GetColumnsAsync(src, "pr_conflicts", ct);
                    await using var cmd = src.CreateCommand();
                    cmd.CommandText = "SELECT * FROM pr_conflicts";
                    await using var r = await cmd.ExecuteReaderAsync(ct);
                    while (await r.ReadAsync(ct))
                    {
                        s++;
                        var cid = GetStr(r, cols, "id")!;
                        if (existingConflicts.Contains(cid)) { sk++; continue; }
                        ins++;
                        if (!options.DryRun)
                        {
                            targetDb.PrConflicts.Add(new PrConflict
                            {
                                Id = cid,
                                TaskId = GetStr(r, cols, "task_id")!,
                                IssueKey = GetStr(r, cols, "issue_key")!,
                                RepositoryId = Guid.Parse(GetStr(r, cols, "repository_id")!),
                                PrNumber = GetInt(r, cols, "pr_number") ?? 0,
                                PrUrl = GetStr(r, cols, "pr_url")!,
                                Branch = GetStr(r, cols, "branch")!,
                                BaseBranch = GetStr(r, cols, "base_branch")!,
                                HeadSha = GetStr(r, cols, "head_sha")!,
                                BaseSha = GetStr(r, cols, "base_sha")!,
                                Status = GetStr(r, cols, "status")!,
                                AttemptCount = GetInt(r, cols, "attempt_count") ?? 0,
                                ExecutionId = GetStr(r, cols, "execution_id"),
                                ConflictingFilesJson = GetStr(r, cols, "conflicting_files") ?? "[]",
                                ErrorMessage = GetStr(r, cols, "error_message"),
                                JiraSyncedAt = GetStr(r, cols, "jira_synced_at"),
                                CreatedAt = GetStr(r, cols, "created_at")!,
                                UpdatedAt = GetStr(r, cols, "updated_at")!
                            });
                            existingConflicts.Add(cid);
                        }
                    }
                    tables.Add(new("runner.pr_conflicts", s, ins, sk));
                }

                // Agent Runs
                if (await TableExistsAsync(src, "agent_runs", ct))
                {
                    int s = 0, ins = 0, sk = 0;
                    await using var cmd = src.CreateCommand();
                    cmd.CommandText = "SELECT run_id, task_id, issue_key, preparation_correlation_id, worker_id, repository_id, checkout_path, branch, status, created_at FROM agent_runs";
                    await using var r = await cmd.ExecuteReaderAsync(ct);
                    while (await r.ReadAsync(ct))
                    {
                        s++;
                        var rid = Guid.Parse(r.GetString(0));
                        if (existingAgentRuns.Contains(rid)) { sk++; continue; }
                        ins++;
                        if (!options.DryRun)
                        {
                            targetDb.AgentRuns.Add(new AgentRunRecord
                            {
                                RunId = rid,
                                TaskId = r.GetString(1),
                                IssueKey = r.GetString(2),
                                PreparationCorrelationId = r.GetString(3),
                                WorkerId = Guid.Parse(r.GetString(4)),
                                RepositoryId = Guid.Parse(r.GetString(5)),
                                CheckoutPath = r.GetString(6),
                                Branch = r.GetString(7),
                                Status = r.GetString(8),
                                CreatedAt = r.GetString(9)
                            });
                            existingAgentRuns.Add(rid);
                        }
                    }
                    tables.Add(new("runner.agent_runs", s, ins, sk));
                }

                // Task Dependencies & Jira States
                if (await TableExistsAsync(src, "task_dependencies", ct))
                {
                    int s = 0, ins = 0, sk = 0;
                    await using var cmd = src.CreateCommand();
                    cmd.CommandText = "SELECT id, issue_key, depends_on_issue_key, link_type, source, created_at, updated_at FROM task_dependencies";
                    await using var r = await cmd.ExecuteReaderAsync(ct);
                    while (await r.ReadAsync(ct))
                    {
                        s++;
                        var did = r.GetString(0);
                        if (existingDeps.Contains(did)) { sk++; continue; }
                        ins++;
                        if (!options.DryRun)
                        {
                            targetDb.TaskDependencies.Add(new TaskDependencyEdge
                            {
                                Id = did,
                                IssueKey = r.GetString(1),
                                DependsOnIssueKey = r.GetString(2),
                                LinkType = r.GetString(3),
                                Source = r.GetString(4),
                                CreatedAt = r.GetString(5),
                                UpdatedAt = r.GetString(6)
                            });
                            existingDeps.Add(did);
                        }
                    }
                    tables.Add(new("runner.task_dependencies", s, ins, sk));
                }

                if (await TableExistsAsync(src, "jira_dependency_states", ct))
                {
                    int s = 0, ins = 0, sk = 0;
                    await using var cmd = src.CreateCommand();
                    cmd.CommandText = "SELECT issue_key, jira_status, labels_json, is_code_task, is_accessible, last_error, synced_at FROM jira_dependency_states";
                    await using var r = await cmd.ExecuteReaderAsync(ct);
                    while (await r.ReadAsync(ct))
                    {
                        s++;
                        var ik = r.GetString(0);
                        if (existingDepStates.Contains(ik)) { sk++; continue; }
                        ins++;
                        if (!options.DryRun)
                        {
                            targetDb.JiraDependencyStates.Add(new JiraDependencyState
                            {
                                IssueKey = ik,
                                JiraStatus = r.IsDBNull(1) ? null : r.GetString(1),
                                LabelsJson = r.GetString(2),
                                IsCodeTask = r.IsDBNull(3) ? null : r.GetInt32(3) != 0,
                                IsAccessible = r.GetInt32(4) != 0,
                                LastError = r.IsDBNull(5) ? null : r.GetString(5),
                                SyncedAt = r.GetString(6)
                            });
                            existingDepStates.Add(ik);
                        }
                    }
                    tables.Add(new("runner.jira_dependency_states", s, ins, sk));
                }

                if (await TableExistsAsync(src, "execution_change_summaries", ct))
                {
                    int s = 0, ins = 0, sk = 0;
                    await using var cmd = src.CreateCommand();
                    cmd.CommandText = "SELECT id, execution_id, task_id, issue_key, repository_id, execution_type, pr_number, pr_url, pr_head_sha, commit_sha, jira_issue_key, summary_json, summary_source, created_at, updated_at FROM execution_change_summaries";
                    await using var r = await cmd.ExecuteReaderAsync(ct);
                    while (await r.ReadAsync(ct))
                    {
                        s++;
                        var sid = r.GetString(0);
                        if (existingSummaries.Contains(sid)) { sk++; continue; }
                        ins++;
                        if (!options.DryRun)
                        {
                            targetDb.ExecutionChangeSummaries.Add(new ExecutionChangeSummary
                            {
                                Id = sid,
                                ExecutionId = r.GetString(1),
                                TaskId = r.GetString(2),
                                IssueKey = r.GetString(3),
                                RepositoryId = Guid.Parse(r.GetString(4)),
                                ExecutionType = r.GetString(5),
                                PrNumber = r.IsDBNull(6) ? null : r.GetInt32(6),
                                PrUrl = r.IsDBNull(7) ? null : r.GetString(7),
                                PrHeadSha = r.IsDBNull(8) ? null : r.GetString(8),
                                CommitSha = r.IsDBNull(9) ? null : r.GetString(9),
                                JiraIssueKey = r.GetString(10),
                                SummaryJson = r.GetString(11),
                                SummarySource = r.GetString(12),
                                CreatedAt = r.GetString(13),
                                UpdatedAt = r.GetString(14)
                            });
                            existingSummaries.Add(sid);
                        }
                    }
                    tables.Add(new("runner.execution_change_summaries", s, ins, sk));
                }

                // Intake Logs
                if (await TableExistsAsync(src, "intake_logs", ct))
                {
                    var existingCorrs = File.Exists(options.TargetDbPath)
                        ? await targetDb.IntakeLogs.AsNoTracking().Select(l => l.CorrelationId).ToHashSetAsync(ct)
                        : new HashSet<string>();
                    int s = 0, ins = 0, sk = 0;
                    var cols = await GetColumnsAsync(src, "intake_logs", ct);
                    await using var cmd = src.CreateCommand();
                    cmd.CommandText = "SELECT * FROM intake_logs ORDER BY id DESC LIMIT 500";
                    await using var r = await cmd.ExecuteReaderAsync(ct);
                    while (await r.ReadAsync(ct))
                    {
                        s++;
                        var corr = GetStr(r, cols, "correlation_id")!;
                        if (existingCorrs.Contains(corr)) { sk++; continue; }
                        ins++;
                        if (!options.DryRun)
                        {
                            targetDb.IntakeLogs.Add(new IntakeLog
                            {
                                Timestamp = GetStr(r, cols, "timestamp")!,
                                Level = GetStr(r, cols, "level")!,
                                CorrelationId = corr,
                                IssueKey = GetStr(r, cols, "issue_key"),
                                Outcome = GetStr(r, cols, "outcome")!,
                                Message = GetStr(r, cols, "message")!,
                                Success = (GetInt(r, cols, "success") ?? 0) != 0,
                                Description = GetStr(r, cols, "description"),
                                WorkerEventJson = GetStr(r, cols, "worker_event") ?? GetStr(r, cols, "worker_event_json")
                            });
                            existingCorrs.Add(corr);
                        }
                    }
                    tables.Add(new("runner.intake_logs", s, ins, sk));
                }

                if (!options.DryRun)
                {
                    await targetDb.SaveChangesAsync(ct);
                    await tx!.CommitAsync(ct);
                }
            }
            catch (Exception ex)
            {
                if (tx is not null) await tx.RollbackAsync(ct);
                errors.Add($"Runner DB migration failed: {ex.Message}");
            }
        }

        // Integrity verification on target DB
        if (!options.DryRun && errors.Count == 0)
        {
            await using var conn = targetDb.Database.GetDbConnection();
            await conn.OpenAsync(ct);
            await using var checkCmd = conn.CreateCommand();
            checkCmd.CommandText = "PRAGMA integrity_check;";
            var checkRes = (await checkCmd.ExecuteScalarAsync(ct))?.ToString();
            if (!string.Equals(checkRes, "ok", StringComparison.OrdinalIgnoreCase))
                errors.Add($"SQLite PRAGMA integrity_check failed: {checkRes}");
        }

        return new MigrationReport(
            options.DryRun,
            errors.Count == 0,
            backupPath,
            keysOk,
            tables,
            activeRecovered,
            idMappings,
            warnings,
            errors,
            BuildRollbackInstructions(backupPath),
            DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
    }

    private static async Task<bool> TableExistsAsync(SqliteConnection conn, string tableName, CancellationToken ct)
    {
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name=@name";
        cmd.Parameters.AddWithValue("@name", tableName);
        var count = Convert.ToInt32(await cmd.ExecuteScalarAsync(ct));
        return count > 0;
    }

    private static async Task<Dictionary<string, int>> GetColumnsAsync(SqliteConnection conn, string tableName, CancellationToken ct)
    {
        var map = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = $"PRAGMA table_info({tableName})";
        await using var r = await cmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct))
        {
            var colName = r.GetString(1);
            var cid = r.GetInt32(0);
            map[colName] = cid;
        }
        return map;
    }

    private static string? GetStr(SqliteDataReader r, Dictionary<string, int> cols, string name) =>
        cols.TryGetValue(name, out var idx) && !r.IsDBNull(idx) ? r.GetString(idx) : null;

    private static int? GetInt(SqliteDataReader r, Dictionary<string, int> cols, string name) =>
        cols.TryGetValue(name, out var idx) && !r.IsDBNull(idx) ? r.GetInt32(idx) : null;

    private static long? GetLong(SqliteDataReader r, Dictionary<string, int> cols, string name) =>
        cols.TryGetValue(name, out var idx) && !r.IsDBNull(idx) ? r.GetInt64(idx) : null;

    private static T ParseEnum<T>(object value, T fallback) where T : struct, Enum
    {
        if (value is long l && Enum.IsDefined(typeof(T), (int)l)) return (T)(object)(int)l;
        if (value is int i && Enum.IsDefined(typeof(T), i)) return (T)(object)i;
        if (value is string s && Enum.TryParse<T>(s, true, out var parsed)) return parsed;
        return fallback;
    }

    private static string BuildRollbackInstructions(string? backupPath) =>
        backupPath is null
            ? "1. Stop Factory Central. 2. Restore original D:\\Workers and D:\\N8n-Workers containers/volumes (untouched by read-only migration). 3. Delete target factory-central.db."
            : $"1. Stop Factory Central. 2. Restore target DB from backup: Copy-Item -Force '{backupPath}' '<target-db-path>'. 3. Re-enable original V1 Runner/Manager containers (which remained unmodified).";
}
