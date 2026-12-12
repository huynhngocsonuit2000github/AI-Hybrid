using System.Globalization;
using System.Text.Json;
using FactoryCentral.Application.Contracts;
using FactoryCentral.Domain.AiAccounts;
using FactoryCentral.Domain.ControlCenter;
using FactoryCentral.Domain.Execution;
using FactoryCentral.Domain.System;
using FactoryCentral.Domain.Workers;
using FactoryCentral.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace FactoryCentral.Infrastructure.ControlCenter;

public sealed partial class ControlCenterStore
{
    private readonly IDbContextFactory<FactoryCentralDbContext> _dbFactory;
    private readonly Lock _writeLock = new();

    public ControlCenterStore(IDbContextFactory<FactoryCentralDbContext> dbFactory)
    {
        _dbFactory = dbFactory;
    }

    public event Action<string>? LifecycleChanged;
    public event Action? QueueChanged;

    internal static string Timestamp(DateTimeOffset value) =>
        value.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture);

    public async Task<bool> CheckHealthAsync(CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        return await db.Database.CanConnectAsync(ct);
    }

    // =========================================================================
    // Dispatch Control
    // =========================================================================

    public bool GetDispatchPaused()
    {
        using var db = _dbFactory.CreateDbContext();
        var s = db.Settings.AsNoTracking().FirstOrDefault(x => x.Key == "DispatchPaused");
        return s != null && string.Equals(s.Value, "true", StringComparison.OrdinalIgnoreCase);
    }

    public void SetDispatchPaused(bool paused)
    {
        _writeLock.Enter();
        try
        {
            using var db = _dbFactory.CreateDbContext();
            var s = db.Settings.FirstOrDefault(x => x.Key == "DispatchPaused");
            var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            if (s is null)
                db.Settings.Add(new AppSetting { Key = "DispatchPaused", Value = paused ? "true" : "false", UpdatedAtUtc = now });
            else
            {
                s.Value = paused ? "true" : "false";
                s.UpdatedAtUtc = now;
            }
            db.SaveChanges();
        }
        finally { _writeLock.Exit(); }
    }

    // =========================================================================
    // GitHub Credentials
    // =========================================================================

    public List<GitHubCredential> ListCredentials()
    {
        using var db = _dbFactory.CreateDbContext();
        return db.GitHubCredentials.AsNoTracking().OrderBy(c => c.Name).ToList();
    }

    public GitHubCredential? GetCredential(Guid id)
    {
        using var db = _dbFactory.CreateDbContext();
        return db.GitHubCredentials.AsNoTracking().FirstOrDefault(c => c.Id == id);
    }

    public GitHubCredential? SaveCredential(Guid id, string name, string username, string? protectedToken, bool create)
    {
        _writeLock.Enter();
        try
        {
            using var db = _dbFactory.CreateDbContext();
            if (create)
            {
                if (db.GitHubCredentials.Any(c => c.Name.ToLower() == name.ToLower()))
                    throw new InvalidOperationException("Credential names must be unique.");
                var entity = new GitHubCredential
                {
                    Id = id,
                    Name = name,
                    Username = username,
                    ProtectedToken = protectedToken ?? "",
                    AuthStatus = "untested"
                };
                db.GitHubCredentials.Add(entity);
                db.SaveChanges();
                return entity;
            }
            else
            {
                var entity = db.GitHubCredentials.FirstOrDefault(c => c.Id == id);
                if (entity is null) return null;
                if (db.GitHubCredentials.Any(c => c.Id != id && c.Name.ToLower() == name.ToLower()))
                    throw new InvalidOperationException("Credential names must be unique.");
                entity.Name = name;
                entity.Username = username;
                if (!string.IsNullOrEmpty(protectedToken))
                {
                    entity.ProtectedToken = protectedToken;
                    entity.AuthStatus = "untested";
                    entity.CheckedAt = null;
                    entity.Detail = null;
                }
                db.SaveChanges();
                return entity;
            }
        }
        finally { _writeLock.Exit(); }
    }

    public bool RemoveCredential(Guid id)
    {
        _writeLock.Enter();
        try
        {
            using var db = _dbFactory.CreateDbContext();
            var entity = db.GitHubCredentials.FirstOrDefault(c => c.Id == id);
            if (entity is null) return false;
            var projects = db.Projects.Where(p => p.CredentialId == id).ToList();
            foreach (var p in projects) p.CredentialId = null;
            db.GitHubCredentials.Remove(entity);
            db.SaveChanges();
            return true;
        }
        finally { _writeLock.Exit(); }
    }

    public GitHubCredential? UpdateCredentialStatus(Guid id, string status, string detail, string correlationId, bool success, string? auditMessage = null)
    {
        _writeLock.Enter();
        try
        {
            using var db = _dbFactory.CreateDbContext();
            var entity = db.GitHubCredentials.FirstOrDefault(c => c.Id == id);
            if (entity is null) return null;
            entity.AuthStatus = status;
            entity.Detail = detail;
            entity.CheckedAt = Timestamp(DateTimeOffset.UtcNow);
            if (!string.IsNullOrWhiteSpace(auditMessage))
            {
                db.IntakeLogs.Add(new IntakeLog
                {
                    Timestamp = Timestamp(DateTimeOffset.UtcNow),
                    Level = success ? "Info" : "Warning",
                    CorrelationId = correlationId,
                    Outcome = "credential_test",
                    Message = auditMessage,
                    Success = success
                });
            }
            db.SaveChanges();
            return entity;
        }
        finally { _writeLock.Exit(); }
    }

    // =========================================================================
    // Projects (Repositories)
    // =========================================================================

    public List<RepositoryConfigDto> ListRepositories()
    {
        using var db = _dbFactory.CreateDbContext();
        var creds = db.GitHubCredentials.AsNoTracking().ToDictionary(c => c.Id, c => c.Name);
        return db.Projects.AsNoTracking().OrderBy(p => p.Name).ToList()
            .Select(p => ToRepoDto(p, creds)).ToList();
    }

    public StoredRepositoryRef? GetRepository(Guid id)
    {
        using var db = _dbFactory.CreateDbContext();
        var p = db.Projects.AsNoTracking().FirstOrDefault(x => x.Id == id);
        if (p is null) return null;
        var creds = db.GitHubCredentials.AsNoTracking().ToDictionary(c => c.Id, c => c.Name);
        return new StoredRepositoryRef(ToRepoDto(p, creds), p.ProtectedLegacyToken);
    }

    public StoredRepositoryRef? GetRepositoryForProject(string projectKey)
    {
        using var db = _dbFactory.CreateDbContext();
        var key = projectKey.Trim().ToUpperInvariant();
        var p = db.Projects.AsNoTracking().FirstOrDefault(x => x.JiraProjectKey == key);
        if (p is null) return null;
        var creds = db.GitHubCredentials.AsNoTracking().ToDictionary(c => c.Id, c => c.Name);
        return new StoredRepositoryRef(ToRepoDto(p, creds), p.ProtectedLegacyToken);
    }

    public RepositoryConfigDto? SaveRepository(RepositoryConfigDto config, string? protectedToken, bool clearToken, bool create)
    {
        _writeLock.Enter();
        try
        {
            using var db = _dbFactory.CreateDbContext();
            var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            ProjectConfig? entity;
            if (create)
            {
                if (db.Projects.Any(p => p.Name.ToLower() == config.Name.ToLower()))
                    throw new InvalidOperationException("Repository names must be unique.");
                if (db.Projects.Any(p => p.JiraProjectKey == config.ProjectKey))
                    throw new InvalidOperationException("Each Jira project key can map to only one repository.");

                entity = new ProjectConfig
                {
                    Id = config.Id,
                    Name = config.Name,
                    GitHubUrl = config.Url,
                    DefaultBranch = config.DefaultBranch,
                    JiraProjectKey = config.ProjectKey,
                    CredentialId = config.CredentialId,
                    AccessMode = config.AccessMode,
                    WorkspaceStrategy = config.WorkspaceStrategy,
                    PreferredProvider = config.PreferredProvider,
                    PreferredModel = config.PreferredModel,
                    BuildCommand = config.BuildCommand,
                    TestCommand = config.TestCommand,
                    MaxConcurrency = Math.Clamp(config.MaxConcurrency, 1, 16),
                    IsExecutionEnabled = config.IsExecutionEnabled,
                    ProtectedLegacyToken = clearToken ? null : protectedToken,
                    CreatedAtUtc = now,
                    UpdatedAtUtc = now
                };
                db.Projects.Add(entity);
            }
            else
            {
                entity = db.Projects.FirstOrDefault(p => p.Id == config.Id);
                if (entity is null) return null;
                if (db.Projects.Any(p => p.Id != config.Id && p.Name.ToLower() == config.Name.ToLower()))
                    throw new InvalidOperationException("Repository names must be unique.");
                if (db.Projects.Any(p => p.Id != config.Id && p.JiraProjectKey == config.ProjectKey))
                    throw new InvalidOperationException("Each Jira project key can map to only one repository.");

                entity.Name = config.Name;
                entity.GitHubUrl = config.Url;
                entity.DefaultBranch = config.DefaultBranch;
                entity.JiraProjectKey = config.ProjectKey;
                entity.CredentialId = config.CredentialId;
                entity.AccessMode = config.AccessMode;
                entity.WorkspaceStrategy = config.WorkspaceStrategy;
                entity.PreferredProvider = config.PreferredProvider;
                entity.PreferredModel = config.PreferredModel;
                entity.BuildCommand = config.BuildCommand;
                entity.TestCommand = config.TestCommand;
                entity.MaxConcurrency = Math.Clamp(config.MaxConcurrency, 1, 16);
                entity.IsExecutionEnabled = config.IsExecutionEnabled;
                if (clearToken) entity.ProtectedLegacyToken = null;
                else if (!string.IsNullOrEmpty(protectedToken)) entity.ProtectedLegacyToken = protectedToken;
                entity.UpdatedAtUtc = now;
            }
            db.SaveChanges();
            var creds = db.GitHubCredentials.AsNoTracking().ToDictionary(c => c.Id, c => c.Name);
            return ToRepoDto(entity, creds);
        }
        finally { _writeLock.Exit(); }
    }

    public bool RemoveRepository(Guid id)
    {
        _writeLock.Enter();
        try
        {
            using var db = _dbFactory.CreateDbContext();
            var entity = db.Projects.FirstOrDefault(p => p.Id == id);
            if (entity is null) return false;

            var slug = (entity.Name ?? string.Empty).Trim().ToLowerInvariant();
            var jiraKey = (entity.JiraProjectKey ?? string.Empty).Trim().ToUpperInvariant();
            var jiraPrefix = string.IsNullOrEmpty(jiraKey) ? string.Empty : jiraKey + "-";

            db.ProjectWorkerAssignments.RemoveRange(db.ProjectWorkerAssignments.Where(a => a.ProjectId == id));
            db.AgentRuns.RemoveRange(db.AgentRuns.Where(r => r.RepositoryId == id));
            db.TaskDeliveries.RemoveRange(db.TaskDeliveries.Where(d => d.RepositoryId == id));
            db.PrReviews.RemoveRange(db.PrReviews.Where(r => r.RepositoryId == id));
            db.PrConflicts.RemoveRange(db.PrConflicts.Where(c => c.RepositoryId == id));
            db.ExecutionChangeSummaries.RemoveRange(db.ExecutionChangeSummaries.Where(s => s.RepositoryId == id));

            var execs = db.TaskExecutions
                .Where(t => t.RepositoryId == id || (!string.IsNullOrEmpty(entity.Name) && t.RepositoryName == entity.Name))
                .ToList();
            var execIds = execs.Select(e => e.ExecutionId).ToHashSet();
            db.TaskExecutions.RemoveRange(execs);

            if (execIds.Count > 0 || !string.IsNullOrEmpty(jiraPrefix))
            {
                var jiraTasks = db.JiraTasks.ToList().Where(j =>
                    (!string.IsNullOrEmpty(j.LifecycleExecutionId) && execIds.Contains(j.LifecycleExecutionId)) ||
                    (!string.IsNullOrEmpty(jiraPrefix) && j.IssueKey.StartsWith(jiraPrefix, StringComparison.OrdinalIgnoreCase)));
                db.JiraTasks.RemoveRange(jiraTasks);
            }

            if (!string.IsNullOrEmpty(slug) || !string.IsNullOrEmpty(jiraKey))
            {
                var mappings = db.RequirementJiraMappings.Where(m =>
                    (!string.IsNullOrEmpty(slug) && m.ProjectId.ToLower() == slug) ||
                    (!string.IsNullOrEmpty(jiraKey) && m.JiraProjectKey.ToUpper() == jiraKey));
                db.RequirementJiraMappings.RemoveRange(mappings);
            }

            if (!string.IsNullOrEmpty(slug))
            {
                db.RequirementJiraTickets.RemoveRange(db.RequirementJiraTickets.Where(t => t.ProjectId.ToLower() == slug));
                var incoming = db.IncomingRequirements.Where(r => r.ProjectId.ToLower() == slug).ToList();
                var reqIds = incoming.Select(r => r.RequirementId).Distinct().ToList();
                if (reqIds.Count > 0)
                {
                    db.RequirementSyncEvents.RemoveRange(db.RequirementSyncEvents.Where(ev => reqIds.Contains(ev.RequirementId)));
                }
                db.IncomingRequirements.RemoveRange(incoming);
            }

            db.Projects.Remove(entity);
            db.SaveChanges();
            return true;
        }
        finally { _writeLock.Exit(); }
    }

    public RepositoryConfigDto? UpdateRepositoryPermission(Guid id, string status, string detail, string correlationId, bool success, string? auditMessage = null)
    {
        _writeLock.Enter();
        try
        {
            using var db = _dbFactory.CreateDbContext();
            var entity = db.Projects.FirstOrDefault(p => p.Id == id);
            if (entity is null) return null;
            entity.PermissionStatus = status;
            entity.PermissionDetail = detail;
            entity.PermissionCheckedAt = Timestamp(DateTimeOffset.UtcNow);
            if (!string.IsNullOrWhiteSpace(auditMessage))
            {
                db.IntakeLogs.Add(new IntakeLog
                {
                    Timestamp = Timestamp(DateTimeOffset.UtcNow),
                    Level = success ? "Info" : "Warning",
                    CorrelationId = correlationId,
                    Outcome = "repository_verify",
                    Message = auditMessage,
                    Success = success
                });
            }
            db.SaveChanges();
            var creds = db.GitHubCredentials.AsNoTracking().ToDictionary(c => c.Id, c => c.Name);
            return ToRepoDto(entity, creds);
        }
        finally { _writeLock.Exit(); }
    }

    private static RepositoryConfigDto ToRepoDto(ProjectConfig p, Dictionary<Guid, string> creds) => new(
        p.Id,
        p.Name,
        p.GitHubUrl,
        p.DefaultBranch,
        p.JiraProjectKey,
        p.CredentialId.HasValue || !string.IsNullOrEmpty(p.ProtectedLegacyToken),
        p.CredentialId,
        p.CredentialId.HasValue && creds.TryGetValue(p.CredentialId.Value, out var cname) ? cname : null,
        p.AccessMode,
        p.BuildCommand,
        p.TestCommand,
        p.PermissionStatus,
        p.PermissionDetail,
        p.PermissionCheckedAt,
        p.WorkspaceStrategy,
        p.PreferredProvider,
        p.PreferredModel,
        p.MaxConcurrency,
        p.IsExecutionEnabled);

    // =========================================================================
    // Worker Pool & Project Assignments
    // =========================================================================

    public List<WorkerRowDto> ListWorkers() => ListStoredWorkers().Select(w => w.Public).ToList();

    public List<StoredWorkerRef> ListStoredWorkers()
    {
        using var db = _dbFactory.CreateDbContext();
        return db.WorkerPool.AsNoTracking()
            .OrderBy(p => p.Priority)
            .ThenBy(p => p.DisplayName)
            .ToList()
            .Select(ToStoredWorker)
            .ToList();
    }

    public StoredWorkerRef? GetWorker(Guid id)
    {
        using var db = _dbFactory.CreateDbContext();
        var entry = db.WorkerPool.AsNoTracking().FirstOrDefault(p => p.WorkerId == id);
        return entry is null ? null : ToStoredWorker(entry);
    }

    public WorkerPoolEntry? GetWorkerPoolEntry(Guid id)
    {
        using var db = _dbFactory.CreateDbContext();
        return db.WorkerPool.AsNoTracking().FirstOrDefault(p => p.WorkerId == id);
    }

    public List<WorkerPoolEntry> ListWorkerPoolEntries()
    {
        using var db = _dbFactory.CreateDbContext();
        return db.WorkerPool.AsNoTracking().OrderBy(p => p.Priority).ThenBy(p => p.DisplayName).ToList();
    }

    public WorkerRowDto SaveWorkerToPool(WorkerConfigDto config, string? protectedKey, bool isManagedWorker = false, bool resetPauseOnKey = true)
    {
        _writeLock.Enter();
        try
        {
            using var db = _dbFactory.CreateDbContext();
            var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            var existing = db.WorkerPool.FirstOrDefault(p => p.WorkerId == config.Id);
            if (existing is null)
            {
                existing = new WorkerPoolEntry
                {
                    WorkerId = config.Id,
                    DisplayName = config.Name,
                    IsManagedWorker = isManagedWorker,
                    Host = config.Host,
                    Port = config.Port,
                    Network = config.Network,
                    Username = config.Username,
                    WorkspaceRoot = config.WorkspaceRoot,
                    HostFingerprint = config.HostFingerprint,
                    ProtectedPrivateKey = protectedKey,
                    Revision = Guid.NewGuid().ToString("N"),
                    SshStatus = protectedKey is null ? "needs_key" : "connected",
                    SchedulingEnabled = true,
                    Priority = 100,
                    MaxConcurrentExecutions = 1,
                    RegisteredAtUtc = now,
                    UpdatedAtUtc = now
                };
                db.WorkerPool.Add(existing);
            }
            else
            {
                existing.DisplayName = config.Name;
                existing.IsManagedWorker = isManagedWorker || existing.IsManagedWorker;
                existing.Host = config.Host;
                existing.Port = config.Port;
                existing.Network = config.Network;
                existing.Username = config.Username;
                existing.WorkspaceRoot = config.WorkspaceRoot;
                existing.HostFingerprint = config.HostFingerprint;
                if (protectedKey is not null)
                    existing.ProtectedPrivateKey = protectedKey;
                existing.SshStatus = existing.ProtectedPrivateKey is null ? "needs_key" : "connected";
                existing.Revision = Guid.NewGuid().ToString("N");
                if (resetPauseOnKey && protectedKey is not null)
                {
                    existing.IsPaused = false;
                    existing.PausedReason = null;
                    existing.PausedAt = null;
                }
                existing.UpdatedAtUtc = now;
            }
            db.SaveChanges();
            return ToStoredWorker(existing).Public;
        }
        finally { _writeLock.Exit(); }
    }

    public bool UpdateWorkerInPool(Guid id, WorkerConfigDto config, string? protectedKey)
    {
        _writeLock.Enter();
        try
        {
            using var db = _dbFactory.CreateDbContext();
            var entry = db.WorkerPool.FirstOrDefault(p => p.WorkerId == id);
            if (entry is null) return false;
            entry.DisplayName = config.Name;
            entry.Host = config.Host;
            entry.Port = config.Port;
            entry.Network = config.Network;
            entry.Username = config.Username;
            entry.WorkspaceRoot = config.WorkspaceRoot;
            entry.HostFingerprint = config.HostFingerprint;
            if (protectedKey is not null) entry.ProtectedPrivateKey = protectedKey;
            entry.SshStatus = entry.ProtectedPrivateKey is null ? "needs_key" : "connected";
            entry.Revision = Guid.NewGuid().ToString("N");
            entry.UpdatedAtUtc = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            db.SaveChanges();
            return true;
        }
        finally { _writeLock.Exit(); }
    }

    public bool ConfigurePoolWorker(
        Guid workerId,
        bool? schedulingEnabled = null,
        bool? isDraining = null,
        int? priority = null,
        string[]? supportedModels = null,
        Guid? aiAccountId = null,
        Guid[]? projectIds = null)
    {
        _writeLock.Enter();
        try
        {
            using var db = _dbFactory.CreateDbContext();
            var entry = db.WorkerPool.FirstOrDefault(p => p.WorkerId == workerId);
            if (entry is null) return false;

            if (schedulingEnabled.HasValue) entry.SchedulingEnabled = schedulingEnabled.Value;
            if (isDraining.HasValue) entry.IsDraining = isDraining.Value;
            if (priority.HasValue) entry.Priority = Math.Clamp(priority.Value, 1, 1000);
            if (supportedModels is not null) entry.SupportedModelsJson = JsonSerializer.Serialize(supportedModels, FactoryJson.Options);
            if (aiAccountId.HasValue) entry.AiAccountId = aiAccountId.Value == Guid.Empty ? null : aiAccountId.Value;

            if (projectIds is not null)
            {
                var existing = db.ProjectWorkerAssignments.Where(a => a.WorkerId == workerId).ToList();
                db.ProjectWorkerAssignments.RemoveRange(existing);
                var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                foreach (var pid in projectIds.Distinct())
                {
                    db.ProjectWorkerAssignments.Add(new ProjectWorkerAssignment
                    {
                        ProjectId = pid,
                        WorkerId = workerId,
                        AssignedAtUtc = now
                    });
                }
            }
            entry.UpdatedAtUtc = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            db.SaveChanges();
            return true;
        }
        finally { _writeLock.Exit(); }
    }

    public Dictionary<Guid, List<Guid>> GetWorkerProjectAssignments()
    {
        using var db = _dbFactory.CreateDbContext();
        return db.ProjectWorkerAssignments.AsNoTracking()
            .ToList()
            .GroupBy(a => a.WorkerId)
            .ToDictionary(g => g.Key, g => g.Select(x => x.ProjectId).ToList());
    }

    public void PauseWorker(Guid workerId, string reason)
    {
        _writeLock.Enter();
        try
        {
            using var db = _dbFactory.CreateDbContext();
            var entry = db.WorkerPool.FirstOrDefault(p => p.WorkerId == workerId);
            if (entry is null) return;
            entry.IsPaused = true;
            entry.PausedReason = reason;
            entry.PausedAt = Timestamp(DateTimeOffset.UtcNow);
            entry.UpdatedAtUtc = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            db.SaveChanges();
        }
        finally { _writeLock.Exit(); }
    }

    public bool ResumeWorker(Guid workerId)
    {
        _writeLock.Enter();
        try
        {
            using var db = _dbFactory.CreateDbContext();
            var entry = db.WorkerPool.FirstOrDefault(p => p.WorkerId == workerId);
            if (entry is null) return false;
            entry.IsPaused = false;
            entry.PausedReason = null;
            entry.PausedAt = null;
            entry.IsDraining = false;
            entry.UpdatedAtUtc = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            db.SaveChanges();
            return true;
        }
        finally { _writeLock.Exit(); }
    }

    public bool RemoveWorkerFromPool(Guid workerId)
    {
        _writeLock.Enter();
        try
        {
            using var db = _dbFactory.CreateDbContext();
            var entry = db.WorkerPool.FirstOrDefault(p => p.WorkerId == workerId);
            if (entry is null) return false;
            var hasActive = db.TaskExecutions.Any(e => e.WorkerId == workerId &&
                (e.Status == "Preparing" || e.Status == "Coding" || e.Status == "Verifying" ||
                 e.Status == "Delivering" || e.Status == "Recovery Required"));
            if (hasActive) return false;
            var assigns = db.ProjectWorkerAssignments.Where(a => a.WorkerId == workerId);
            db.ProjectWorkerAssignments.RemoveRange(assigns);
            db.WorkerPool.Remove(entry);
            db.SaveChanges();
            return true;
        }
        finally { _writeLock.Exit(); }
    }

    public WorkerAiState GetWorkerAi(Guid workerId)
    {
        using var db = _dbFactory.CreateDbContext();
        var entry = db.WorkerPool.AsNoTracking().FirstOrDefault(p => p.WorkerId == workerId);
        if (entry is not null && !string.IsNullOrWhiteSpace(entry.AiSelectionJson))
        {
            var cfg = JsonSerializer.Deserialize<WorkerAiConfiguration>(entry.AiSelectionJson, FactoryJson.Options);
            var obs = string.IsNullOrWhiteSpace(entry.AiObservationJson) ? null
                : JsonSerializer.Deserialize<WorkerAiObservation>(entry.AiObservationJson, FactoryJson.Options);
            if (cfg?.Selection is not null)
                return new WorkerAiState(cfg.Selection, cfg, obs);
        }
        var worker = db.Workers.AsNoTracking().FirstOrDefault(w => w.Id == workerId && !w.IsDeleted);
        if (worker is not null)
            return new WorkerAiState(new WorkerAiSelection(worker.Provider), null, null);
        return new WorkerAiState(null, null, null);
    }

    public void SaveWorkerAi(Guid workerId, WorkerAiConfiguration configuration, WorkerAiObservation? observation)
    {
        _writeLock.Enter();
        try
        {
            using var db = _dbFactory.CreateDbContext();
            var entry = db.WorkerPool.FirstOrDefault(p => p.WorkerId == workerId);
            if (entry is null) return;
            entry.AiSelectionJson = JsonSerializer.Serialize(configuration, FactoryJson.Options);
            if (observation is not null)
                entry.AiObservationJson = JsonSerializer.Serialize(observation, FactoryJson.Options);
            entry.UpdatedAtUtc = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            db.SaveChanges();
        }
        finally { _writeLock.Exit(); }
    }

    public void SaveWorkerAiObservation(Guid workerId, WorkerAiObservation observation)
    {
        _writeLock.Enter();
        try
        {
            using var db = _dbFactory.CreateDbContext();
            var entry = db.WorkerPool.FirstOrDefault(p => p.WorkerId == workerId);
            if (entry is null) return;
            entry.AiObservationJson = JsonSerializer.Serialize(observation, FactoryJson.Options);
            if (string.IsNullOrWhiteSpace(entry.AiSelectionJson))
                entry.AiSelectionJson = JsonSerializer.Serialize(new WorkerAiConfiguration(new WorkerAiSelection(observation.Provider)), FactoryJson.Options);
            entry.UpdatedAtUtc = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            db.SaveChanges();
        }
        finally { _writeLock.Exit(); }
    }

    public string? LastWorkerAiError(Guid workerId)
    {
        using var db = _dbFactory.CreateDbContext();
        var logs = db.IntakeLogs.AsNoTracking()
            .Where(l => l.Outcome == "agent_execution" && l.WorkerEventJson != null)
            .OrderByDescending(l => l.Id)
            .Take(50)
            .ToList();
        foreach (var l in logs)
        {
            try
            {
                var evt = JsonSerializer.Deserialize<WorkerEventDto>(l.WorkerEventJson!, FactoryJson.Options);
                if (evt?.WorkerId == workerId && evt.Agent?.Status is "Failed" or "Blocked")
                    return evt.Agent.Message;
            }
            catch { }
        }
        return null;
    }

    private static StoredWorkerRef ToStoredWorker(WorkerPoolEntry p)
    {
        var cfg = new WorkerConfigDto(p.WorkerId, p.DisplayName, p.Host, p.Port, p.Network, p.Username, p.WorkspaceRoot, p.HostFingerprint);
        var row = new WorkerRowDto(cfg, p.ProtectedPrivateKey is not null, p.SshStatus, p.LastCheckedAt, p.Detail, p.PausedReason, p.PausedAt);
        return new StoredWorkerRef(row, p.ProtectedPrivateKey, p.Revision);
    }

    // =========================================================================
    // Tasks & Intake Logs
    // =========================================================================

    public IntakeResult ReceiveJiraTask(JiraIssueDto issue, string site, string correlationId)
    {
        var now = Timestamp(DateTimeOffset.UtcNow);
        var updated = Timestamp(issue.UpdatedAt);
        var payload = JsonSerializer.Serialize(issue with { UpdatedAt = issue.UpdatedAt.ToUniversalTime() }, FactoryJson.Options);

        _writeLock.Enter();
        try
        {
            using var db = _dbFactory.CreateDbContext();
            var existing = db.JiraTasks.FirstOrDefault(t => t.JiraSite == site && t.IssueId == issue.IssueId);
            string id;
            string outcome;

            if (existing is null)
            {
                id = Guid.NewGuid().ToString("N");
                outcome = "created";
                db.JiraTasks.Add(new JiraTask
                {
                    Id = id,
                    JiraSite = site,
                    IssueId = issue.IssueId,
                    IssueKey = issue.IssueKey,
                    Summary = issue.Summary,
                    JiraStatus = issue.Status,
                    Priority = issue.Priority,
                    ReceivedAt = now,
                    LastReceivedAt = now,
                    ProcessingStatus = "received",
                    JiraUpdatedAt = updated,
                    PayloadJson = payload
                });
            }
            else
            {
                id = existing.Id;
                outcome = string.CompareOrdinal(updated, existing.JiraUpdatedAt) >= 0 && payload != existing.PayloadJson
                    ? "updated" : "duplicate";

                if (outcome == "updated")
                {
                    existing.IssueKey = issue.IssueKey;
                    existing.Summary = issue.Summary;
                    existing.JiraStatus = issue.Status;
                    existing.Priority = issue.Priority;
                    existing.LastReceivedAt = now;
                    existing.LastUpdatedAt = now;
                    existing.JiraUpdatedAt = updated;
                    existing.PayloadJson = payload;
                }
                else
                {
                    existing.LastReceivedAt = now;
                }
            }

            if (issue.Dependencies is not null)
            {
                UpsertJiraDependencyStateInDb(db, issue.IssueKey, issue.Status, issue.Labels, true, true, null, issue.Dependencies, now);
            }

            var message = outcome switch
            {
                "created" => $"Stored Jira issue {issue.IssueKey}.",
                "updated" => $"Updated Jira issue {issue.IssueKey}.",
                _ => $"Acknowledged duplicate delivery for {issue.IssueKey}."
            };

            db.IntakeLogs.Add(new IntakeLog
            {
                Timestamp = now,
                Level = "Info",
                CorrelationId = correlationId,
                IssueKey = issue.IssueKey,
                Outcome = outcome,
                Message = message,
                Success = true,
                Description = issue.Description?.Text
            });

            db.SaveChanges();
            return new IntakeResult(outcome, correlationId, id, issue.IssueKey, message);
        }
        finally { _writeLock.Exit(); }
    }

    public void RecordIntakeRejection(IntakeResult result, string level = "Warning")
    {
        _writeLock.Enter();
        try
        {
            using var db = _dbFactory.CreateDbContext();
            db.IntakeLogs.Add(new IntakeLog
            {
                Timestamp = Timestamp(DateTimeOffset.UtcNow),
                Level = level,
                CorrelationId = result.CorrelationId,
                IssueKey = result.IssueKey,
                Outcome = result.Outcome,
                Message = result.Message ?? "Request rejected.",
                Success = false
            });
            db.SaveChanges();
        }
        finally { _writeLock.Exit(); }
    }

    public (List<TaskRowDto> Items, IntakeStatsDto Stats) ListTasks(int limit, int offset)
    {
        using var db = _dbFactory.CreateDbContext();
        var items = db.JiraTasks.AsNoTracking()
            .OrderByDescending(t => t.ReceivedAt)
            .ThenByDescending(t => t.Id)
            .Skip(offset).Take(limit)
            .ToList()
            .Select(ToTaskRowDto)
            .ToList();
        var totalTasks = db.JiraTasks.LongCount();
        var okReqs = db.IntakeLogs.LongCount(l => l.Success && (l.Outcome == "created" || l.Outcome == "updated" || l.Outcome == "duplicate"));
        var failReqs = db.IntakeLogs.LongCount(l => !l.Success);
        return (items, new IntakeStatsDto(totalTasks, okReqs, failReqs));
    }

    public TaskDetailsDto? GetTask(string id)
    {
        using var db = _dbFactory.CreateDbContext();
        var t = db.JiraTasks.AsNoTracking().FirstOrDefault(x => x.Id == id);
        if (t is null) return null;
        using var doc = JsonDocument.Parse(t.PayloadJson);
        return new TaskDetailsDto(ToTaskRowDto(t), t.JiraUpdatedAt, t.LastUpdatedAt, doc.RootElement.Clone());
    }

    public TaskDetailsDto? GetTaskByIssueKey(string? issueKey)
    {
        if (string.IsNullOrWhiteSpace(issueKey)) return null;
        using var db = _dbFactory.CreateDbContext();
        var t = db.JiraTasks.AsNoTracking().FirstOrDefault(x => x.IssueKey == issueKey);
        if (t is null) return null;
        using var doc = JsonDocument.Parse(t.PayloadJson);
        return new TaskDetailsDto(ToTaskRowDto(t), t.JiraUpdatedAt, t.LastUpdatedAt, doc.RootElement.Clone());
    }

    private static TaskRowDto ToTaskRowDto(JiraTask t) => new(
        t.Id, t.IssueKey, t.Summary, t.JiraStatus, t.Priority,
        t.ReceivedAt, t.LastReceivedAt, t.ProcessingStatus,
        t.LifecycleStatus, t.LifecycleLabel, t.LifecycleReason,
        t.LifecycleVersion > t.JiraSyncedVersion, t.JiraSyncError);

    public List<LogRowDto> ListLogs(int limit, int offset)
    {
        using var db = _dbFactory.CreateDbContext();
        return db.IntakeLogs.AsNoTracking()
            .OrderByDescending(l => l.Id)
            .Skip(offset).Take(limit)
            .ToList()
            .Select(l => new LogRowDto(
                l.Timestamp,
                l.Level,
                l.CorrelationId,
                l.IssueKey,
                l.Outcome,
                l.Message,
                l.Description,
                string.IsNullOrWhiteSpace(l.WorkerEventJson) ? null
                    : JsonSerializer.Deserialize<WorkerEventDto>(l.WorkerEventJson, FactoryJson.Options)))
            .ToList();
    }

    public void RecordAuditLog(string correlationId, string outcome, string message, bool success, string? issueKey = null)
    {
        _writeLock.Enter();
        try
        {
            using var db = _dbFactory.CreateDbContext();
            db.IntakeLogs.Add(new IntakeLog
            {
                Timestamp = Timestamp(DateTimeOffset.UtcNow),
                Level = success ? "Info" : "Warning",
                CorrelationId = correlationId,
                IssueKey = issueKey,
                Outcome = outcome,
                Message = message,
                Success = success
            });
            db.SaveChanges();
        }
        finally { _writeLock.Exit(); }
    }

    public void RecordWorkerEvent(StoredWorkerRef? worker, string correlationId, string? issueKey, WorkerEventDto evt)
    {
        _writeLock.Enter();
        try
        {
            using var db = _dbFactory.CreateDbContext();
            var now = Timestamp(DateTimeOffset.UtcNow);
            if (worker is not null)
            {
                var poolEntry = db.WorkerPool.FirstOrDefault(p => p.WorkerId == evt.WorkerId);
                if (poolEntry is not null)
                {
                    poolEntry.SshStatus = evt.Result.SshStatus;
                    poolEntry.LastCheckedAt = now;
                    poolEntry.Detail = evt.Result.Message;
                }
            }
            var outcome = evt.Agent is not null ? "agent_execution"
                : evt.GitOperation is not null ? $"git_{evt.GitOperation}"
                : evt.FilePath is not null ? "publish_ticket"
                : evt.Command is null ? "worker_test" : "worker_execute";
            db.IntakeLogs.Add(new IntakeLog
            {
                Timestamp = now,
                Level = evt.Result.Success ? "Info" : "Warning",
                CorrelationId = correlationId,
                IssueKey = issueKey,
                Outcome = outcome,
                Message = $"{evt.WorkerName}: {evt.Result.Message}",
                Success = evt.Result.Success,
                WorkerEventJson = JsonSerializer.Serialize(evt, FactoryJson.Options)
            });
            db.SaveChanges();
        }
        finally { _writeLock.Exit(); }
    }

    // =========================================================================
    // Jira Lifecycle Sync
    // =========================================================================

    public void SetTaskLifecycle(
        string taskId,
        string jiraStatus,
        string label,
        string? reason = null,
        string? prUrl = null,
        string? executionId = null,
        string? workerName = null,
        string? commentBody = null)
    {
        _writeLock.Enter();
        try
        {
            using var db = _dbFactory.CreateDbContext();
            var t = db.JiraTasks.FirstOrDefault(x => x.Id == taskId);
            if (t is null) return;
            t.LifecycleStatus = jiraStatus;
            t.LifecycleLabel = label;
            t.LifecycleReason = reason;
            if (prUrl is not null) t.LifecyclePrUrl = prUrl;
            if (executionId is not null) t.LifecycleExecutionId = executionId;
            if (workerName is not null) t.LifecycleWorkerName = workerName;
            t.LifecycleComment = commentBody;
            t.LifecycleVersion += 1;
            t.JiraSyncError = null;
            db.SaveChanges();
        }
        finally { _writeLock.Exit(); }
        LifecycleChanged?.Invoke(taskId);
    }

    public List<JiraLifecycleSyncItem> PendingJiraLifecycleSync(int limit = 50)
    {
        using var db = _dbFactory.CreateDbContext();
        return db.JiraTasks.AsNoTracking()
            .Where(t => t.LifecycleStatus != null && t.LifecycleLabel != null && t.LifecycleVersion > t.JiraSyncedVersion)
            .OrderByDescending(t => t.LastReceivedAt)
            .Take(limit)
            .ToList()
            .Select(t => new JiraLifecycleSyncItem(
                t.Id, t.IssueKey, t.LifecycleStatus!, t.LifecycleLabel!,
                t.LifecycleReason, t.LifecyclePrUrl, t.LifecycleExecutionId,
                t.LifecycleWorkerName, t.LifecycleComment,
                t.LifecycleVersion, t.JiraSyncedVersion, t.JiraSyncError))
            .ToList();
    }

    public bool MarkJiraLifecycleSynced(string taskId, long version, string? error = null)
    {
        _writeLock.Enter();
        try
        {
            using var db = _dbFactory.CreateDbContext();
            var t = db.JiraTasks.FirstOrDefault(x => x.Id == taskId);
            if (t is null) return false;
            if (string.IsNullOrWhiteSpace(error))
            {
                if (t.LifecycleVersion < version) return false;
                t.JiraSyncedVersion = Math.Max(t.JiraSyncedVersion, version);
                t.JiraSyncError = null;
            }
            else
            {
                if (t.LifecycleVersion != version) return false;
                t.JiraSyncError = error;
            }
            db.SaveChanges();
            return true;
        }
        finally { _writeLock.Exit(); }
    }
}
