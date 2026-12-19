using System.Collections.Concurrent;
using System.Text.Json;
using FactoryCentral.Application.Contracts;
using FactoryCentral.Domain.ControlCenter;
using FactoryCentral.Domain.Deployment;
using FactoryCentral.Infrastructure.ControlCenter;
using FactoryCentral.Infrastructure.Execution;
using FactoryCentral.Infrastructure.GitHub;
using FactoryCentral.Infrastructure.Persistence;
using FactoryCentral.Infrastructure.Security;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using static FactoryCentral.Infrastructure.Deployment.DeploymentPolicy;

namespace FactoryCentral.Infrastructure.Deployment;

public sealed record DeploymentTargetDto(DeploymentConfiguration Configuration, string ProjectName, string[] Secrets, DeploymentJob? Latest);
public sealed record DeploymentCommand(string Operation, string? Sha = null, Guid? HistoryJobId = null, string? IdempotencyKey = null);
public sealed record DeploymentApproval(string Decision, string TargetCommitSha);

public sealed partial class DeploymentManager(
    IDbContextFactory<FactoryCentralDbContext> database, IRealtimeNotifier realtime, FactoryVaultRegistry vaults,
    GitHubClientService github, IDeploymentAgent devops, DeploymentWorkspace workspace, DockerDeploymentEngine docker,
    PagesDeploymentEngine pages, DeploymentKnowledgePublisher knowledge, IConfiguration configuration,
    ILogger<DeploymentManager> logger,
    ControlCenterStore? controlCenter = null, QualityGateEvaluatorService? qualityGates = null) : BackgroundService
{
    private static readonly string[] Dispatchable = ["Pending", "WaitingForWorker", "WaitingForGitHub", "WaitingForMerge"];
    private static readonly string[] Processing = ["Analyzing", "PreparingConfiguration", "Building", "Deploying", "Verifying", "RollingBack"];
    private static readonly string[] Terminal = ["Running", "Failed", "Stopped", "Rejected", "Cancelled", "Skipped", "Superseded"];
    private readonly SemaphoreSlim _signal = new(0, 1);
    private readonly SemaphoreSlim _mutations = new(1, 1);
    private readonly ConcurrentDictionary<Guid, CancellationTokenSource> _running = new();
    private readonly ConcurrentDictionary<Guid, Task> _projectRuns = new();
    private long _nextObservation;

    public async Task<DeploymentTargetDto[]> ListAsync(CancellationToken ct)
    {
        await using var db = await database.CreateDbContextAsync(ct);
        var targets = await db.DeploymentConfigurations.AsNoTracking().OrderBy(c => c.ProjectId).ThenBy(c => c.Mode).ToListAsync(ct);
        var projects = await db.Projects.AsNoTracking().ToDictionaryAsync(p => p.Id, p => p.Name, ct);
        List<DeploymentTargetDto> results = [];
        foreach (var target in targets)
        {
            var secrets = await db.DeploymentSecrets.AsNoTracking().Where(s => s.DeploymentId == target.Id)
                .OrderBy(s => s.Name).Select(s => s.Name).ToArrayAsync(ct);
            var last = await db.DeploymentJobs.AsNoTracking().Where(j => j.DeploymentId == target.Id)
                .OrderByDescending(j => j.CreatedAt).FirstOrDefaultAsync(ct);
            if (last is not null)
            {
                last.Logs = "";
                last.PlanJson = null;
            }
            results.Add(new(target, projects.GetValueOrDefault(target.ProjectId, "Removed project"), secrets, last));
        }
        return [.. results];
    }

    public async Task<DeploymentJob[]> HistoryAsync(Guid id, int take, int skip, CancellationToken ct)
    {
        await using var db = await database.CreateDbContextAsync(ct);
        return await db.DeploymentJobs.AsNoTracking().Where(j => j.DeploymentId == id).OrderByDescending(j => j.CreatedAt)
            .ThenByDescending(j => j.Id).Skip(Math.Max(0, skip)).Take(Math.Clamp(take, 1, 50)).ToArrayAsync(ct);
    }

    public async Task<DeploymentJob?> JobAsync(Guid id, CancellationToken ct)
    {
        await using var db = await database.CreateDbContextAsync(ct);
        return await db.DeploymentJobs.AsNoTracking().FirstOrDefaultAsync(j => j.Id == id, ct);
    }

    public async Task<DeploymentRuntimeStatus> RuntimeAsync(Guid id, CancellationToken ct)
    {
        await using var db = await database.CreateDbContextAsync(ct);
        Require(await db.DeploymentConfigurations.AnyAsync(d => d.Id == id && d.Mode == DeploymentModes.Compose, ct),
            "Live service status is available for Docker Compose targets.");
        return await docker.MonitorAsync(id, ct);
    }

    public async Task<DeploymentConfiguration> SaveAsync(Guid projectId, DeploymentOptions input, CancellationToken ct)
    {
        await _mutations.WaitAsync(ct);
        try
        {
            await using var db = await database.CreateDbContextAsync(ct);
            var project = await db.Projects.FindAsync([projectId], ct) ?? throw new InvalidOperationException("The selected project is no longer registered.");
            var row = await db.DeploymentConfigurations.FirstOrDefaultAsync(c => c.ProjectId == projectId && c.Mode == input.Mode, ct);
            if (row is not null)
            {
                Require(!_projectRuns.ContainsKey(projectId), "Wait for the project deployment operation to finish before editing its settings.");
                Require(!await db.DeploymentJobs.AnyAsync(j => j.DeploymentId == row.Id && j.DispatchRequested && !Terminal.Contains(j.Status), ct),
                    "Wait for the dispatched GitHub Actions run to finish.");
            }
            row = Apply(project, input, row);
            if (row.Mode == DeploymentModes.Pages)
                Require(!await db.DeploymentConfigurations.AnyAsync(t => t.Id != row.Id && t.Mode == DeploymentModes.Pages &&
                    t.RepositoryUrl.ToLower() == row.RepositoryUrl.ToLower(), ct), "This repository already has a GitHub Pages target.");
            if (db.Entry(row).State == EntityState.Detached)
                db.DeploymentConfigurations.Add(row);
            await db.SaveChangesAsync(ct);
            if (row.AutoApprove && row.TargetAuthorized)
            {
                var awaiting = await db.DeploymentJobs
                    .Where(j => j.DeploymentId == row.Id && j.Status == "AwaitingApproval")
                    .ToListAsync(ct);
                if (awaiting.Count > 0)
                {
                    foreach (var stale in awaiting)
                    {
                        stale.Status = "Superseded";
                        stale.CompletedAt = Now;
                    }
                    var hasActive = await db.DeploymentJobs.AnyAsync(j => j.DeploymentId == row.Id &&
                        !Terminal.Contains(j.Status) && j.Status != "AwaitingApproval", ct);
                    if (!hasActive)
                    {
                        var next = NewJob(row, "Deploy", "AutoApprove", null, null);
                        db.DeploymentJobs.Add(next);
                        await db.SaveChangesAsync(ct);
                        await Broadcast(next);
                    }
                    else
                    {
                        await db.SaveChangesAsync(ct);
                    }
                }
            }
            Wake();
            return row;
        }
        finally { _mutations.Release(); }
    }

    public async Task SaveSecretAsync(Guid id, string name, string value, CancellationToken ct)
    {
        Require(name is not null && IsSecretName(name) && value is { Length: >= 6 and <= 4096 } &&
            !value.Any(char.IsControl), "Use a named secret with at least six characters and no control characters.");
        Require(HasEncryptionKey(), "Configure a Factory Central encryption key before storing deployment secrets.");
        await _mutations.WaitAsync(ct);
        try
        {
            await using var db = await database.CreateDbContextAsync(ct);
            var target = await db.DeploymentConfigurations.FindAsync([id], ct);
            Require(target?.Mode == DeploymentModes.Compose, "Deployment secrets are available for local Docker Compose targets.");
            Require(!_projectRuns.ContainsKey(target!.ProjectId), "Wait for the project deployment operation to finish before rotating a secret.");
            var secret = await db.DeploymentSecrets.FirstOrDefaultAsync(s => s.DeploymentId == id && s.Name == name, ct);
            if (secret is null)
            {
                secret = new DeploymentSecret { DeploymentId = id, Name = name! };
                db.DeploymentSecrets.Add(secret);
            }
            secret.ProtectedValue = vaults.SystemSecrets.Protect(secret.Id, value);
            await db.SaveChangesAsync(ct);
        }
        finally { _mutations.Release(); }
    }

    public async Task<DeploymentJob> EnqueueAsync(Guid id, DeploymentCommand command, CancellationToken ct)
    {
        await _mutations.WaitAsync(ct);
        try
        {
            await using var db = await database.CreateDbContextAsync(ct);
            var target = await db.DeploymentConfigurations.FindAsync([id], ct) ?? throw new InvalidOperationException("Deployment configuration not found.");
            var requested = command.Operation;
            Require(requested is "Analyze" or "Deploy" or "Redeploy" or "Start" or "Stop" or "Restart" or "Rollback" or "Retry"
                or "Regenerate", "Unsupported deployment operation.");
            Require(target.Mode == DeploymentModes.Compose || requested is not ("Start" or "Stop" or "Restart"), "This action requires Docker Compose.");
            Require(requested is "Analyze" or "Regenerate" || target.TargetAuthorized, "Authorize this deployment target in its configuration first.");
            Require(command.Sha is null || (requested is "Analyze" or "Deploy" && IsSha(command.Sha)), "Supply a full commit SHA for analysis or deployment.");
            Require(command.IdempotencyKey is null || Guid.TryParse(command.IdempotencyKey, out _), "The idempotency key must be a GUID.");
            var eventKey = command.IdempotencyKey is null ? null : $"manual:{Guid.Parse(command.IdempotencyKey):N}";
            if (eventKey is not null && await db.DeploymentJobs.FirstOrDefaultAsync(j => j.DeploymentId == id && j.EventKey == eventKey, ct) is { } duplicate)
                return duplicate;
            var job = NewJob(target, requested, "Manual", command.Sha?.ToLowerInvariant(), eventKey);
            if (requested is "Start" or "Stop" or "Restart" or "Redeploy")
            {
                Require(target.CurrentJobId.HasValue && target.CurrentCommitSha is not null, "A verified deployment is required for this action.");
                job.RestoreFrom = target.CurrentJobId;
                job.TargetCommitSha = target.CurrentCommitSha;
            }
            if (requested is "Rollback" or "Retry" or "Regenerate")
            {
                var previous = command.HistoryJobId.HasValue
                    ? await db.DeploymentJobs.FindAsync([command.HistoryJobId.Value], ct) : null;
                Require(previous?.DeploymentId == id, "Select a deployment job from this target's history.");
                if (requested == "Rollback")
                {
                    Require(previous!.VerificationStatus == "Healthy" && IsSha(previous.TargetCommitSha), "Rollback requires a previously verified deployment.");
                    job.RestoreFrom = previous.Id;
                }
                else if (requested == "Retry")
                {
                    Require(previous!.Status == "Failed" || (previous.Status == "Cancelled" && previous.DispatchRequested &&
                        previous.DeploymentStatus == "Pending"), "Only failed jobs or interrupted Actions runs can be retried.");
                    var canResumePreparation = previous.Status == "Failed" && previous.PlanApproved && !previous.SnapshotBound &&
                        previous.PlanJson is not null;
                    if (canResumePreparation || (previous.DispatchRequested && previous.DeploymentStatus == "Pending"))
                    {
                        Require(previous.ConfigurationRevision == target.Revision, "The deployment settings must match the original job before it can resume.");
                        previous.Status = "Pending";
                        previous.CancelRequested = false;
                        previous.CompletedAt = null;
                        previous.ErrorMessage = null;
                        previous.RunAfter = 0;
                        await db.SaveChangesAsync(ct);
                        Wake();
                        return previous;
                    }
                    job.Operation = previous.Operation == "Analyze" ? "Analyze" : "Deploy";
                    job.RecoveryOf = previous.Id;
                    job.RetryCount = previous.RetryCount;
                    if (previous.SnapshotBound && previous.ConfigurationRevision == target.Revision)
                    {
                        job.SnapshotBound = true;
                        job.RuntimeHash = previous.RuntimeHash;
                    }
                }
                else
                {
                    Require(previous!.Status == "AwaitingApproval", "Only a plan awaiting approval can be regenerated.");
                    previous.Status = "Rejected";
                    previous.CompletedAt = Now;
                    job.Operation = "Analyze";
                }
                job.TargetCommitSha = previous!.TargetCommitSha;
            }
            var deployBranchHead = requested == "Deploy" && command.Sha is null;
            if (requested != "Regenerate" && await db.DeploymentJobs.FirstOrDefaultAsync(j => j.DeploymentId == id &&
                j.Operation == job.Operation && (j.TargetCommitSha == job.TargetCommitSha || deployBranchHead) &&
                !Terminal.Contains(j.Status), ct) is { } active)
                return active;
            if (target.Mode == DeploymentModes.Pages && job.Operation != "Analyze")
                Require(!await db.DeploymentJobs.AnyAsync(j => j.DeploymentId == id && j.DispatchRequested && j.DeploymentStatus == "Pending" &&
                    Terminal.Contains(j.Status), ct), "Resume monitoring the previous GitHub Actions job before dispatching another version.");
            db.DeploymentJobs.Add(job);
            await db.SaveChangesAsync(ct);
            Wake();
            return job;
        }
        finally { _mutations.Release(); }
    }

    public async Task<DeploymentJob> ApproveAsync(Guid jobId, DeploymentApproval approval, CancellationToken ct)
    {
        await _mutations.WaitAsync(ct);
        try
        {
            await using var db = await database.CreateDbContextAsync(ct);
            var job = await db.DeploymentJobs.FindAsync([jobId], ct) ?? throw new InvalidOperationException("Deployment job not found.");
            Require(job.Status == "AwaitingApproval" && job.TargetCommitSha == approval.TargetCommitSha && job.PlanJson is not null,
                "The deployment plan or pinned commit has changed.");
            Require(approval.Decision is "Approve" or "Reject", "Select Approve or Reject.");
            if (approval.Decision == "Approve")
            {
                var target = await db.DeploymentConfigurations.FindAsync([job.DeploymentId], ct);
                Require(target is { TargetAuthorized: true } && target.Revision == job.ConfigurationRevision, "The target must be authorized and its settings must match the reviewed plan.");
                job.PlanApproved = true;
                job.Operation = "Deploy";
                job.Status = "Pending";
                job.RunAfter = 0;
            }
            else
            {
                job.Status = "Rejected";
                job.CompletedAt = Now;
            }
            await db.SaveChangesAsync(ct);
            await Broadcast(job);
            Wake();
            return job;
        }
        finally { _mutations.Release(); }
    }

    public async Task<int> AutoApprovePendingAsync(CancellationToken ct)
    {
        await _mutations.WaitAsync(ct);
        try
        {
            await using var db = await database.CreateDbContextAsync(ct);
            var pending = await db.DeploymentJobs
                .Where(j => j.Status == "AwaitingApproval" && j.PlanJson != null)
                .ToListAsync(ct);
            if (pending.Count == 0)
                return 0;
            var targetIds = pending.Select(j => j.DeploymentId).Distinct().ToArray();
            var targets = await db.DeploymentConfigurations
                .Where(t => targetIds.Contains(t.Id))
                .ToDictionaryAsync(t => t.Id, ct);
            var approved = new List<DeploymentJob>();
            foreach (var job in pending)
            {
                if (!targets.TryGetValue(job.DeploymentId, out var target) ||
                    !target.TargetAuthorized ||
                    target.Revision != job.ConfigurationRevision)
                    continue;
                job.PlanApproved = true;
                job.Operation = "Deploy";
                job.Status = "Pending";
                job.RunAfter = 0;
                approved.Add(job);
            }
            if (approved.Count == 0)
                return 0;
            await db.SaveChangesAsync(ct);
            foreach (var job in approved)
                await Broadcast(job);
            Wake();
            return approved.Count;
        }
        finally { _mutations.Release(); }
    }

    public async Task CancelAsync(Guid id, CancellationToken ct)
    {
        await _mutations.WaitAsync(ct);
        try
        {
            await using var db = await database.CreateDbContextAsync(ct);
            var job = await db.DeploymentJobs.FindAsync([id], ct) ?? throw new InvalidOperationException("Deployment job not found.");
            Require(!Terminal.Contains(job.Status), "The deployment job has already finished.");
            job.CancelRequested = true;
            if (_running.TryGetValue(id, out var cancellation))
                await cancellation.CancelAsync();
            else
            {
                job.Status = "Cancelled";
                job.CompletedAt = Now;
            }
            await db.SaveChangesAsync(ct);
            await Broadcast(job);
            Wake();
        }
        finally { _mutations.Release(); }
    }

    private static long Now => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

    private static DeploymentJob NewJob(DeploymentConfiguration target, string operation, string trigger, string? sha, string? key) => new()
    {
        DeploymentId = target.Id, ProjectId = target.ProjectId, Mode = target.Mode, Operation = operation,
        TargetCommitSha = sha, PreviousCommitSha = target.CurrentCommitSha, Trigger = trigger, EventKey = key,
        ConfigurationRevision = target.Revision
    };

    private async Task<string?> TokenAsync(FactoryCentralDbContext db, ProjectConfig project, CancellationToken ct)
    {
        if (project.CredentialId is { } id && await db.GitHubCredentials.FindAsync([id], ct) is { } credential &&
            !string.IsNullOrWhiteSpace(credential.ProtectedToken))
            return vaults.GitHubCredentials.UnprotectString(id, credential.ProtectedToken);
        return string.IsNullOrWhiteSpace(project.ProtectedLegacyToken) ? null :
            vaults.RepositoryTokens.UnprotectString(project.Id, project.ProtectedLegacyToken);
    }

    private async Task<Dictionary<string, string>> VariablesAsync(FactoryCentralDbContext db, DeploymentConfiguration target, CancellationToken ct)
    {
        var values = JsonSerializer.Deserialize<Dictionary<string, string>>(target.EnvironmentJson, Json) ?? [];
        var refs = JsonSerializer.Deserialize<Dictionary<string, string>>(target.SecretReferencesJson, Json) ?? [];
        foreach (var (variable, name) in refs)
        {
            var secret = await db.DeploymentSecrets.AsNoTracking().FirstOrDefaultAsync(s => s.DeploymentId == target.Id && s.Name == name, ct);
            Require(secret is not null, $"The deployment secret reference '{name}' has no stored value.");
            values[variable] = vaults.SystemSecrets.UnprotectString(secret!.Id, secret.ProtectedValue);
        }
        return values;
    }

    private bool HasEncryptionKey() => new[] { "Factory:SystemEncryptionKey", "Factory:CredentialEncryptionKey",
        "Runner:CredentialEncryptionKey", "Factory:WorkerEncryptionKey", "Runner:WorkerEncryptionKey", "Factory:ApiKey", "Runner:ApiKey" }
        .Select(k => configuration[k]).Any(value => value is { Length: >= 24 } && !value.Contains("placeholder", StringComparison.OrdinalIgnoreCase));

    private void Wake()
    {
        if (_signal.CurrentCount == 0)
            try { _signal.Release(); }
            catch (SemaphoreFullException) { }
    }

    private async Task Broadcast(DeploymentJob job, string? log = null)
    {
        try
        {
            await realtime.BroadcastAsync("deployment.changed", new { job.Id, job.DeploymentId, job.Status, log });
        }
        catch (Exception)
        {
            logger.LogDebug("Deployment update could not be broadcast.");
        }
    }
}
