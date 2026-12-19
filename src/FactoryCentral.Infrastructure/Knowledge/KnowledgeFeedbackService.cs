using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using FactoryCentral.Application.Contracts;
using FactoryCentral.Domain.ControlCenter;
using FactoryCentral.Domain.Execution;
using FactoryCentral.Domain.Requirements;
using FactoryCentral.Infrastructure.ControlCenter;
using FactoryCentral.Infrastructure.GitHub;
using FactoryCentral.Infrastructure.Jira;
using FactoryCentral.Infrastructure.Onboarding;
using FactoryCentral.Infrastructure.Persistence;
using FactoryCentral.Infrastructure.Requirements;
using FactoryCentral.Infrastructure.Security;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace FactoryCentral.Infrastructure.Knowledge;

public sealed record KnowledgeSyncJobDto(
    Guid Id,
    string ProjectId,
    Guid RepositoryId,
    string? ProposalId,
    int? RequirementVersion,
    string JiraTicketId,
    string? TaskId,
    string? ExecutionId,
    string Repository,
    int PullRequestNumber,
    string? PullRequestUrl,
    string MergeCommitSha,
    string? KnowledgeCommitSha,
    int? KnowledgePullRequestNumber,
    string? KnowledgePullRequestUrl,
    string Status,
    string JiraSyncStatus,
    string? JiraSyncError,
    string TriggerSource,
    string[] ChangedSections,
    string? SummaryNote,
    bool PagesVerified,
    string? PagesStatus,
    int RetryCount,
    long? NextRetryAtUtc,
    string? LastError,
    string CreatedAt,
    string? CompletedAt);

public sealed record KnowledgeSyncOverviewDto(
    int PendingCount,
    int ProcessingCount,
    int CompletedCount,
    int FailedCount,
    int RetryScheduledCount,
    int SkippedCount,
    int UnsyncedMergedCount,
    int JiraSnapshotsPendingCount,
    int JiraSnapshotsFailedCount,
    long? LastJiraSnapshotAt,
    KnowledgeSyncJobDto? LastSuccessfulSync,
    string? KnowledgeRepositoryUrl,
    KnowledgeSyncJobDto[] Jobs);

public sealed record ReconciliationPreviewItemDto(
    string ProjectId,
    Guid RepositoryId,
    string JiraTicketId,
    int PullRequestNumber,
    string? PullRequestUrl,
    string MergeCommitSha,
    string MergedAt,
    string[] TargetFiles,
    string[] AffectedSections,
    bool HasChangeSummary,
    bool PublicDisclosureAllowed,
    bool PublicSourceAllowed,
    string Note);

public sealed record ReconciliationPreviewDto(
    string? ProjectId,
    int TotalCandidateCount,
    ReconciliationPreviewItemDto[] Items,
    string[] TargetFilesSummary,
    string[] AffectedSectionsSummary);

public sealed class KnowledgeFeedbackService : BackgroundService
{
    private readonly IDbContextFactory<FactoryCentralDbContext> _dbFactory;
    private readonly ControlCenterStore _store;
    private readonly GitHubClientService _github;
    private readonly JiraRestClient _jira;
    private readonly JiraSyncBackService _jiraSyncBack;
    private readonly IKnowledgeAnalyzer _analyzer;
    private readonly FactoryVaultRegistry _vaults;
    private readonly IRealtimeNotifier _realtime;
    private readonly ILogger<KnowledgeFeedbackService> _logger;

    private readonly SemaphoreSlim _wakeSignal = new(0, int.MaxValue);
    private readonly SemaphoreSlim _loopLock = new(1, 1);
    private static readonly SemaphoreSlim _globalPublishLock = new(1, 1);
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _projectLocks = new(StringComparer.OrdinalIgnoreCase);

    public KnowledgeFeedbackService(
        IDbContextFactory<FactoryCentralDbContext> dbFactory,
        ControlCenterStore store,
        GitHubClientService github,
        JiraRestClient jira,
        JiraSyncBackService jiraSyncBack,
        IKnowledgeAnalyzer analyzer,
        FactoryVaultRegistry vaults,
        IRealtimeNotifier realtime,
        ILogger<KnowledgeFeedbackService> logger)
    {
        _dbFactory = dbFactory;
        _store = store;
        _github = github;
        _jira = jira;
        _jiraSyncBack = jiraSyncBack;
        _analyzer = analyzer;
        _vaults = vaults;
        _realtime = realtime;
        _logger = logger;
    }

    public void WakeUp()
    {
        try { _wakeSignal.Release(); }
        catch (SemaphoreFullException) { }
    }

    public async Task<KnowledgeSyncJob> EnqueueMergeEventAsync(
        Guid repositoryId,
        string jiraTicketId,
        int pullRequestNumber,
        string? pullRequestUrl,
        string? mergeCommitSha,
        string triggerSource,
        string? executionId = null,
        bool forceRetry = false,
        CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var repo = await db.Projects.AsNoTracking().FirstOrDefaultAsync(p => p.Id == repositoryId, ct)
            ?? throw new InvalidOperationException($"Repository {repositoryId} not found.");

        var ticketLink = await db.RequirementJiraTickets.AsNoTracking()
            .Where(t => t.JiraIssueKey == jiraTicketId)
            .OrderByDescending(t => t.RequirementVersion)
            .FirstOrDefaultAsync(ct);

        var projectId = ResolveKnowledgeProjectId(db, repo, ticketLink?.ProjectId);
        var normalizedRepo = NormalizeOwnerRepo(repo.GitHubUrl);

        var delivery = await db.TaskDeliveries.AsNoTracking()
            .FirstOrDefaultAsync(d => d.RepositoryId == repositoryId && d.IssueKey == jiraTicketId && d.PrNumber == pullRequestNumber, ct);

        var effectiveSha = !string.IsNullOrWhiteSpace(mergeCommitSha) ? mergeCommitSha.Trim().ToLowerInvariant()
            : !string.IsNullOrWhiteSpace(delivery?.MergeCommitSha) ? delivery.MergeCommitSha!.Trim().ToLowerInvariant()
            : !string.IsNullOrWhiteSpace(delivery?.RemoteCommitSha) ? delivery.RemoteCommitSha.Trim().ToLowerInvariant()
            : !string.IsNullOrWhiteSpace(delivery?.CommitSha) ? delivery.CommitSha.Trim().ToLowerInvariant()
            : $"pr-{pullRequestNumber}";

        var effectiveExecId = executionId;
        if (string.IsNullOrWhiteSpace(effectiveExecId))
        {
            var latestSummary = await db.ExecutionChangeSummaries.AsNoTracking()
                .Where(s => s.RepositoryId == repositoryId && s.JiraIssueKey == jiraTicketId)
                .OrderByDescending(s => s.CreatedAt)
                .FirstOrDefaultAsync(ct);
            effectiveExecId = latestSummary?.ExecutionId;
        }

        // Strict idempotency key: (ProjectId, Repository, MergeCommitSha)
        var existing = await db.KnowledgeSyncJobs.FirstOrDefaultAsync(j =>
            j.ProjectId == projectId &&
            j.Repository == normalizedRepo &&
            j.MergeCommitSha == effectiveSha, ct);

        if (existing is not null)
        {
            if (forceRetry && existing.Status is KnowledgeSyncStates.Failed or KnowledgeSyncStates.Skipped or KnowledgeSyncStates.RetryScheduled)
            {
                existing.Status = KnowledgeSyncStates.Pending;
                existing.NextRetryAtUtc = null;
                existing.LastError = null;
                existing.TriggerSource = triggerSource;
                existing.UpdatedAtUtc = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                await db.SaveChangesAsync(ct);
                WakeUp();
                await BroadcastUpdatedAsync(existing.ProjectId);
            }
            return existing;
        }

        var job = new KnowledgeSyncJob
        {
            Id = Guid.NewGuid(),
            ProjectId = projectId,
            RepositoryId = repositoryId,
            ProposalId = ticketLink?.RequirementId,
            RequirementVersion = ticketLink?.RequirementVersion,
            JiraTicketId = jiraTicketId,
            TaskId = ticketLink?.TaskId,
            ExecutionId = effectiveExecId,
            Repository = normalizedRepo,
            PullRequestNumber = pullRequestNumber,
            PullRequestUrl = pullRequestUrl ?? delivery?.PrUrl,
            MergeCommitSha = effectiveSha,
            Status = KnowledgeSyncStates.Pending,
            JiraSyncStatus = ticketLink is not null ? "Pending" : "Skipped",
            TriggerSource = triggerSource,
            PagesStatus = "not_checked",
            CreatedAt = DateTimeOffset.UtcNow.ToString("O"),
            UpdatedAtUtc = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
        };

        db.KnowledgeSyncJobs.Add(job);
        await db.SaveChangesAsync(ct);

        _store.RecordAuditLog(delivery?.TaskId ?? jiraTicketId, "knowledge_sync_queued",
            $"Queued knowledge feedback sync for {jiraTicketId} PR #{pullRequestNumber} ({effectiveSha[..Math.Min(8, effectiveSha.Length)]}).",
            true, jiraTicketId);

        WakeUp();
        await BroadcastUpdatedAsync(projectId);
        return job;
    }

    public async Task<KnowledgeSyncOverviewDto> GetOverviewAsync(string? projectId = null, int limit = 100, CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var q = db.KnowledgeSyncJobs.AsNoTracking();
        var snapshots = db.JiraSyncOutbox.AsNoTracking();
        if (!string.IsNullOrWhiteSpace(projectId))
        {
            var pid = projectId.Trim().ToLowerInvariant();
            q = q.Where(j => j.ProjectId == pid);
            snapshots = snapshots.Where(j => j.ProjectId == pid);
        }

        var snapshotStates = await snapshots.Select(j => new { j.State, j.LastSyncedAtUtc }).ToListAsync(ct);
        var allFiltered = await q.OrderByDescending(j => j.CreatedAt).Take(Math.Clamp(limit, 1, 500)).ToListAsync(ct);
        var counts = await (string.IsNullOrWhiteSpace(projectId)
            ? db.KnowledgeSyncJobs.AsNoTracking()
            : db.KnowledgeSyncJobs.AsNoTracking().Where(j => j.ProjectId == projectId.Trim().ToLowerInvariant()))
            .GroupBy(j => j.Status)
            .Select(g => new { Status = g.Key, Count = g.Count() })
            .ToListAsync(ct);

        int CountFor(params string[] statuses) => counts
            .Where(c => statuses.Contains(c.Status, StringComparer.OrdinalIgnoreCase))
            .Sum(c => c.Count);

        var lastCompleted = await (string.IsNullOrWhiteSpace(projectId)
            ? db.KnowledgeSyncJobs.AsNoTracking()
            : db.KnowledgeSyncJobs.AsNoTracking().Where(j => j.ProjectId == projectId.Trim().ToLowerInvariant()))
            .Where(j => j.Status == KnowledgeSyncStates.Completed)
            .OrderByDescending(j => j.CompletedAt ?? j.CreatedAt)
            .FirstOrDefaultAsync(ct);

        var src = await db.RequirementSources.AsNoTracking().FirstOrDefaultAsync(ct);
        var knowledgeUrl = src is not null ? $"https://github.com/{src.RepoOwner}/{src.RepoName}" : null;

        var preview = await PreviewReconciliationAsync(projectId, ct);

        return new KnowledgeSyncOverviewDto(
            PendingCount: CountFor(KnowledgeSyncStates.Pending),
            ProcessingCount: CountFor(KnowledgeSyncStates.Processing, KnowledgeSyncStates.Validating, KnowledgeSyncStates.Publishing),
            CompletedCount: CountFor(KnowledgeSyncStates.Completed),
            FailedCount: CountFor(KnowledgeSyncStates.Failed),
            RetryScheduledCount: CountFor(KnowledgeSyncStates.RetryScheduled),
            SkippedCount: CountFor(KnowledgeSyncStates.Skipped),
            UnsyncedMergedCount: preview.TotalCandidateCount,
            JiraSnapshotsPendingCount: snapshotStates.Count(j => j.State is "Pending" or "Publishing" or "RetryPending"),
            JiraSnapshotsFailedCount: snapshotStates.Count(j => j.State is "ManualInterventionRequired" or "Conflict" or "Failed"),
            LastJiraSnapshotAt: snapshotStates.Select(j => j.LastSyncedAtUtc).DefaultIfEmpty().Max(),
            LastSuccessfulSync: lastCompleted is null ? null : ToDto(lastCompleted),
            KnowledgeRepositoryUrl: knowledgeUrl,
            Jobs: allFiltered.Select(ToDto).ToArray());
    }

    public async Task<KnowledgeSyncJobDto?> RetryJobAsync(Guid jobId, CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var job = await db.KnowledgeSyncJobs.FirstOrDefaultAsync(j => j.Id == jobId, ct);
        if (job is null) return null;

        job.Status = KnowledgeSyncStates.Pending;
        job.NextRetryAtUtc = null;
        job.LastError = null;
        job.TriggerSource = "retry";
        job.UpdatedAtUtc = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        await db.SaveChangesAsync(ct);

        WakeUp();
        await BroadcastUpdatedAsync(job.ProjectId);
        return ToDto(job);
    }

    public async Task<ReconciliationPreviewDto> PreviewReconciliationAsync(string? projectId = null, CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var projects = await db.Projects.AsNoTracking().ToDictionaryAsync(p => p.Id, ct);
        var mappings = await db.RequirementJiraMappings.AsNoTracking().ToListAsync(ct);
        var checkpoints = await db.ProjectOnboardingCheckpoints.AsNoTracking().ToDictionaryAsync(c => c.ProjectId, StringComparer.OrdinalIgnoreCase, ct);
        var summaries = await db.ExecutionChangeSummaries.AsNoTracking().ToListAsync(ct);
        var completedOrActiveJobs = await db.KnowledgeSyncJobs.AsNoTracking()
            .Where(j => j.Status == KnowledgeSyncStates.Completed ||
                        j.Status == KnowledgeSyncStates.Pending ||
                        j.Status == KnowledgeSyncStates.Processing ||
                        j.Status == KnowledgeSyncStates.Validating ||
                        j.Status == KnowledgeSyncStates.Publishing ||
                        j.Status == KnowledgeSyncStates.RetryScheduled)
            .ToListAsync(ct);

        var syncedIssueKeys = completedOrActiveJobs
            .Select(j => $"{j.RepositoryId:N}|{j.JiraTicketId}|{j.PullRequestNumber}".ToUpperInvariant())
            .ToHashSet(StringComparer.Ordinal);
        var syncedShas = completedOrActiveJobs
            .Select(j => $"{j.ProjectId}|{j.MergeCommitSha}".ToLowerInvariant())
            .ToHashSet(StringComparer.Ordinal);

        var mergedDeliveries = await db.TaskDeliveries.AsNoTracking()
            .Where(d => d.MergedAt != null)
            .OrderBy(d => d.MergedAt)
            .ThenBy(d => d.PrNumber)
            .ToListAsync(ct);

        var items = new List<ReconciliationPreviewItemDto>();
        foreach (var deliv in mergedDeliveries)
        {
            if (!projects.TryGetValue(deliv.RepositoryId, out var repo)) continue;
            var mappedProj = mappings.FirstOrDefault(m => string.Equals(m.JiraProjectKey, repo.JiraProjectKey, StringComparison.OrdinalIgnoreCase))?.ProjectId;
            var pid = ResolveKnowledgeProjectId(db, repo, mappedProj);
            if (!string.IsNullOrWhiteSpace(projectId) &&
                !string.Equals(pid, projectId.Trim(), StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            checkpoints.TryGetValue(pid, out var cp);
            // Respect project onboarding & public disclosure boundaries; skip unmapped/non-consented projects
            bool hasApprovedDisclosure = (cp is not null && cp.AllowPublicStatusDisclosure) ||
                                         (cp is null && !string.IsNullOrWhiteSpace(repo.KnowledgeProjectId));
            if (!hasApprovedDisclosure) continue;

            var sha = !string.IsNullOrWhiteSpace(deliv.MergeCommitSha) ? deliv.MergeCommitSha!.Trim().ToLowerInvariant()
                : !string.IsNullOrWhiteSpace(deliv.RemoteCommitSha) ? deliv.RemoteCommitSha.Trim().ToLowerInvariant()
                : deliv.CommitSha.Trim().ToLowerInvariant();

            var prKey = $"{deliv.RepositoryId:N}|{deliv.IssueKey}|{deliv.PrNumber}".ToUpperInvariant();
            var shaKey = $"{pid}|{sha}".ToLowerInvariant();
            if (syncedIssueKeys.Contains(prKey) || syncedShas.Contains(shaKey)) continue;

            var disclosureAllowed = cp?.AllowPublicStatusDisclosure ?? true;
            var publicSourceAllowed = (cp?.AllowPublicSourceUrl ?? !repo.GitHubUrl.Contains("personal", StringComparison.OrdinalIgnoreCase)) &&
                                      !string.Equals(cp?.GitHubVisibility, "private", StringComparison.OrdinalIgnoreCase);

            var hasSummary = summaries.Any(s => s.RepositoryId == deliv.RepositoryId &&
                string.Equals(s.JiraIssueKey, deliv.IssueKey, StringComparison.OrdinalIgnoreCase));

            var targetFiles = new List<string> { $"docs/knowledge-sync/{pid}.json" };
            var sections = new List<string> { "Proposal Progress", "Upcoming Features" };
            if (publicSourceAllowed)
            {
                targetFiles.Add("docs/knowledge.json");
                targetFiles.Add("PROJECTS.json");
                targetFiles.Add($"knowledge/projects/{pid}/INDEX.json");
                targetFiles.Add($"knowledge/projects/{pid}/product.json");
                targetFiles.Add($"knowledge/projects/{pid}/technical.json");
                targetFiles.Add($"knowledge/projects/{pid}/operations.json");
                targetFiles.Add($"knowledge/projects/{pid}/production.json");
                sections.AddRange(["Product Features", "Technical Features", "Components and Modules", "Version History", "Context Packs"]);
            }

            items.Add(new ReconciliationPreviewItemDto(
                ProjectId: pid,
                RepositoryId: deliv.RepositoryId,
                JiraTicketId: deliv.IssueKey,
                PullRequestNumber: deliv.PrNumber,
                PullRequestUrl: deliv.PrUrl,
                MergeCommitSha: sha,
                MergedAt: deliv.MergedAt ?? deliv.CreatedAt,
                TargetFiles: [.. targetFiles],
                AffectedSections: [.. sections],
                HasChangeSummary: hasSummary,
                PublicDisclosureAllowed: disclosureAllowed,
                PublicSourceAllowed: publicSourceAllowed,
                Note: publicSourceAllowed
                    ? $"Will analyze PR #{deliv.PrNumber} diff + change summary and update project knowledge & context packs."
                    : "Private/redacted source: will update public proposal progress only without exposing source paths."));
        }

        return new ReconciliationPreviewDto(
            ProjectId: projectId,
            TotalCandidateCount: items.Count,
            Items: [.. items],
            TargetFilesSummary: [.. items.SelectMany(i => i.TargetFiles).Distinct(StringComparer.Ordinal)],
            AffectedSectionsSummary: [.. items.SelectMany(i => i.AffectedSections).Distinct(StringComparer.Ordinal)]);
    }

    public async Task<IReadOnlyList<KnowledgeSyncJobDto>> ExecuteReconciliationAsync(
        string? projectId = null,
        string[]? mergeCommitShas = null,
        CancellationToken ct = default)
    {
        var preview = await PreviewReconciliationAsync(projectId, ct);
        var filterSet = mergeCommitShas is { Length: > 0 }
            ? mergeCommitShas.Select(s => s.Trim().ToLowerInvariant()).ToHashSet(StringComparer.Ordinal)
            : null;

        var created = new List<KnowledgeSyncJobDto>();
        foreach (var item in preview.Items)
        {
            if (filterSet is not null && !filterSet.Contains(item.MergeCommitSha.ToLowerInvariant()))
                continue;

            var job = await EnqueueMergeEventAsync(
                item.RepositoryId,
                item.JiraTicketId,
                item.PullRequestNumber,
                item.PullRequestUrl,
                item.MergeCommitSha,
                triggerSource: "manual_reconcile",
                forceRetry: true,
                ct: ct);
            created.Add(ToDto(job));
        }
        return created;
    }

    public async Task<KnowledgeSyncJobDto?> VerifyPagesDeploymentAsync(Guid jobId, CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var job = await db.KnowledgeSyncJobs.FirstOrDefaultAsync(j => j.Id == jobId, ct);
        if (job is null) return null;

        var src = await db.RequirementSources.AsNoTracking().FirstOrDefaultAsync(ct);
        if (src is null) return ToDto(job);
        var token = await ResolveGitHubTokenAsync(db, src.CredentialId, ct);

        var (enabled, status, builtSha, _, detail) = await _github.GetPagesDeploymentStatusAsync(
            src.RepoOwner, src.RepoName, job.KnowledgeCommitSha, token, ct);
        job.PagesStatus = status;
        job.PagesVerified = enabled && string.Equals(status, "verified", StringComparison.OrdinalIgnoreCase);
        job.UpdatedAtUtc = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        await db.SaveChangesAsync(ct);
        await BroadcastUpdatedAsync(job.ProjectId);
        return ToDto(job);
    }

    public async Task<(bool Success, int? PrNumber, string? PrUrl, string? MergeSha, string Message)> PublishRepositoryFilesPrAsync(
        string repoRootDir,
        string[] relativePaths,
        string prTitle,
        CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var src = await db.RequirementSources.AsNoTracking().FirstOrDefaultAsync(ct);
        if (src is null) return (false, null, null, null, "No RequirementSource configured in database.");
        var token = await ResolveGitHubTokenAsync(db, src.CredentialId, ct);
        if (string.IsNullOrWhiteSpace(token)) return (false, null, null, null, "No valid GitHub token configured for RequirementSource.");

        var entries = new List<GitHubClientService.CommitFileEntry>();
        foreach (var rel in relativePaths)
        {
            var norm = rel.Replace('\\', '/').TrimStart('/');
            var full = Path.Combine(repoRootDir, norm);
            if (!File.Exists(full)) return (false, null, null, null, $"File not found: {norm}");
            var text = await File.ReadAllTextAsync(full, Encoding.UTF8, ct);
            entries.Add(new(norm, Encoding.UTF8.GetBytes(text.Replace("\r\n", "\n"))));
        }

        var repoUrl = $"https://github.com/{src.RepoOwner}/{src.RepoName}";
        var (brOk, mainHead, brErr) = await _github.VerifyRemoteBranch(repoUrl, src.Branch, token, ct);
        if (!brOk || string.IsNullOrWhiteSpace(mainHead))
            return (false, null, null, null, brErr ?? "Could not resolve main HEAD.");

        var prBranch = $"feat/atlas-feedback-ui-{DateTimeOffset.UtcNow.ToUnixTimeSeconds()}";
        var (cbOk, _, cbErr) = await _github.CreateBranchRefAsync(src.RepoOwner, src.RepoName, prBranch, mainHead, token, ct);
        if (!cbOk) return (false, null, null, null, cbErr ?? "Failed creating branch.");

        var (cmOk, headSha, cmErr) = await _github.CommitFilesToBranchAsync(src.RepoOwner, src.RepoName, prBranch, mainHead, entries, prTitle, token, ct);
        if (!cmOk || string.IsNullOrWhiteSpace(headSha))
            return (false, null, null, null, cmErr ?? "Failed committing files.");

        var prRes = await _github.CreateDraftPullRequest(repoUrl, prTitle, prBranch, src.Branch,
            "Automated Atlas UI & v1.2 Jira sync schema upgrade for Knowledge Feedback Loop.", token, ct, draft: false);
        if (!prRes.Success || !prRes.PrNumber.HasValue)
            return (false, null, null, null, prRes.Message);

        var (ciPassed, _, ciSummary) = await WaitForPrChecksAsync(src.RepoOwner, src.RepoName, prRes.HeadSha ?? headSha, token, ct);
        if (!ciPassed)
            return (false, prRes.PrNumber, prRes.PrUrl, null, $"CI checks failed or timed out: {ciSummary}");

        var mergeRes = await _github.MergePullRequest(repoUrl, prRes.PrNumber.Value, prRes.HeadSha ?? headSha, prTitle, token, ct);
        return (mergeRes.Merged, prRes.PrNumber, prRes.PrUrl, mergeRes.MergeSha, mergeRes.Message);
    }

    private DateTimeOffset _lastReconcileSweepUtc = DateTimeOffset.MinValue;

    public async Task<int> AutoReconcileUnsyncedMergesAsync(CancellationToken ct = default)
    {
        int discovered = 0;
        // 1. Detect any missed merged PRs whose local delivery MergedAt hasn't been stamped yet
        await using (var db = await _dbFactory.CreateDbContextAsync(ct))
        {
            var openDeliveries = await db.TaskDeliveries.AsNoTracking()
                .Where(d => d.MergedAt == null && d.ClosedWithoutMergeAt == null && d.PrNumber > 0)
                .ToListAsync(ct);
            if (openDeliveries.Count > 0)
            {
                var repos = await db.Projects.AsNoTracking().ToDictionaryAsync(p => p.Id, ct);
                foreach (var deliv in openDeliveries)
                {
                    if (!repos.TryGetValue(deliv.RepositoryId, out var repo) || !repo.IsExecutionEnabled) continue;
                    var token = await ResolveGitHubTokenAsync(db, repo.CredentialId, ct);
                    if (string.IsNullOrWhiteSpace(token)) continue;
                    var prStatus = await _github.GetPullRequestStatus(repo.GitHubUrl, deliv.PrNumber, token, ct);
                    if (prStatus.Found && prStatus.Merged)
                    {
                        _store.MarkDeliveryMerged(deliv.TaskId, mergeCommitSha: prStatus.MergeCommitSha);
                        _store.SetTaskLifecycle(deliv.TaskId, "Done", "ai-done", prUrl: prStatus.PrUrl ?? deliv.PrUrl,
                            commentBody: $"PR #{deliv.PrNumber} merge recovered by background reconciliation ({prStatus.MergeCommitSha ?? deliv.PrUrl}).");
                        _store.RecordAuditLog(deliv.TaskId, "pr_merged",
                            $"PR #{deliv.PrNumber} missed merge recovered for knowledge feedback sync.", true, deliv.IssueKey);
                    }
                }
            }
        }

        // 2. Automatically enqueue all unsynced merged tickets in chronological merge order (oldest first)
        var preview = await PreviewReconciliationAsync(null, ct);
        foreach (var item in preview.Items.OrderBy(i => i.MergedAt).ThenBy(i => i.PullRequestNumber))
        {
            if (!item.PublicDisclosureAllowed) continue;
            await EnqueueMergeEventAsync(
                item.RepositoryId,
                item.JiraTicketId,
                item.PullRequestNumber,
                item.PullRequestUrl,
                item.MergeCommitSha,
                triggerSource: "auto_reconcile",
                forceRetry: false,
                ct: ct);
            discovered++;
        }

        if (discovered > 0)
            _logger.LogInformation("Auto-reconciled {Count} unsynchronized merged ticket(s) in merge order.", discovered);
        return discovered;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // Recover interrupted jobs from crashes/restarts cleanly without losing events
        try
        {
            await RecoverInterruptedJobsAsync(stoppingToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Error recovering interrupted KnowledgeSyncJobs on startup.");
        }

        while (!stoppingToken.IsCancellationRequested)
        {
            int processed = 0;
            try
            {
                if (DateTimeOffset.UtcNow - _lastReconcileSweepUtc >= TimeSpan.FromSeconds(60))
                {
                    _lastReconcileSweepUtc = DateTimeOffset.UtcNow;
                    await AutoReconcileUnsyncedMergesAsync(stoppingToken);
                }
                processed = await RunOnceAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Unhandled error inside KnowledgeFeedbackService loop.");
            }

            if (processed > 0) continue;

            try
            {
                await _wakeSignal.WaitAsync(TimeSpan.FromSeconds(15), stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
        }
    }

    public async Task RecoverInterruptedJobsAsync(CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var interrupted = await db.KnowledgeSyncJobs
            .Where(j => j.Status == KnowledgeSyncStates.Processing ||
                        j.Status == KnowledgeSyncStates.Validating ||
                        j.Status == KnowledgeSyncStates.Publishing)
            .ToListAsync(ct);
        if (interrupted.Count == 0) return;

        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        foreach (var j in interrupted)
        {
            j.Status = KnowledgeSyncStates.Pending;
            j.LastError = "Recovered after Runner restart; queued to resume.";
            j.UpdatedAtUtc = now;
        }
        await db.SaveChangesAsync(ct);
        _logger.LogInformation("Recovered {Count} interrupted KnowledgeSyncJob(s) on startup.", interrupted.Count);
    }

    public async Task<int> RunOnceAsync(CancellationToken ct = default)
    {
        await _loopLock.WaitAsync(ct);
        try
        {
            var nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            List<KnowledgeSyncJob> dueJobs;
            await using (var db = await _dbFactory.CreateDbContextAsync(ct))
            {
                dueJobs = await db.KnowledgeSyncJobs.AsNoTracking()
                    .Where(j => j.Status == KnowledgeSyncStates.Pending ||
                                (j.Status == KnowledgeSyncStates.RetryScheduled && (j.NextRetryAtUtc == null || j.NextRetryAtUtc <= nowMs)))
                    .OrderBy(j => j.CreatedAt)
                    .ThenBy(j => j.PullRequestNumber)
                    .Take(25)
                    .ToListAsync(ct);
            }

            if (dueJobs.Count == 0) return 0;

            int processed = 0;
            foreach (var group in dueJobs.GroupBy(j => j.ProjectId, StringComparer.OrdinalIgnoreCase))
            {
                var projectLock = _projectLocks.GetOrAdd(group.Key, _ => new SemaphoreSlim(1, 1));
                await projectLock.WaitAsync(ct);
                try
                {
                    foreach (var jobSnapshot in group)
                    {
                        await ProcessJobAsync(jobSnapshot.Id, ct);
                        processed++;
                    }
                }
                finally
                {
                    projectLock.Release();
                }
            }

            return processed;
        }
        finally
        {
            _loopLock.Release();
        }
    }

    private async Task ProcessJobAsync(Guid jobId, CancellationToken ct)
    {
        KnowledgeSyncJob job;
        ProjectConfig? repo;
        ProjectOnboardingCheckpoint? checkpoint;
        IncomingRequirement? reqRecord = null;
        ParsedApprovedRequirement? approved = null;
        RequirementJiraMapping? jiraMapping = null;
        RequirementSourceConfig sourceCfg;
        string? repoToken;
        string? knowledgeToken;
        string? changeSummaryJson = null;

        await using (var db = await _dbFactory.CreateDbContextAsync(ct))
        {
            var loaded = await db.KnowledgeSyncJobs.FirstOrDefaultAsync(j => j.Id == jobId, ct);
            if (loaded is null || loaded.Status == KnowledgeSyncStates.Completed) return;
            job = loaded;

            job.Status = KnowledgeSyncStates.Processing;
            job.UpdatedAtUtc = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            await db.SaveChangesAsync(ct);
        }
        await BroadcastUpdatedAsync(job.ProjectId);

        try
        {
            await using (var db = await _dbFactory.CreateDbContextAsync(ct))
            {
                repo = await db.Projects.AsNoTracking().FirstOrDefaultAsync(p => p.Id == job.RepositoryId, ct);
                checkpoint = await db.ProjectOnboardingCheckpoints.AsNoTracking()
                    .FirstOrDefaultAsync(c => c.ProjectId.ToLower() == job.ProjectId.ToLower(), ct);

                bool hasApprovedDisclosure = (checkpoint is not null && checkpoint.AllowPublicStatusDisclosure) ||
                                             (checkpoint is null && repo is not null && !string.IsNullOrWhiteSpace(repo.KnowledgeProjectId));
                if (!hasApprovedDisclosure)
                {
                    await MarkSkippedAsync(job.Id, "Public status disclosure is disabled or unconfigured for this project.", ct);
                    return;
                }

                if (!string.IsNullOrWhiteSpace(job.ProposalId) && job.RequirementVersion.HasValue)
                {
                    reqRecord = await db.IncomingRequirements.AsNoTracking().FirstOrDefaultAsync(r =>
                        r.RequirementId == job.ProposalId && r.Version == job.RequirementVersion.Value, ct);
                    if (reqRecord is not null)
                    {
                        var val = ApprovedRequirementValidator.ValidatePayload(reqRecord.PayloadJson);
                        if (val.IsValid) approved = val.Parsed;
                    }
                }
                else
                {
                    var ticketRow = await db.RequirementJiraTickets.AsNoTracking()
                        .Where(t => t.JiraIssueKey == job.JiraTicketId)
                        .OrderByDescending(t => t.RequirementVersion)
                        .FirstOrDefaultAsync(ct);
                    if (ticketRow is not null)
                    {
                        reqRecord = await db.IncomingRequirements.AsNoTracking().FirstOrDefaultAsync(r =>
                            r.RequirementId == ticketRow.RequirementId && r.Version == ticketRow.RequirementVersion, ct);
                        if (reqRecord is not null)
                        {
                            var val = ApprovedRequirementValidator.ValidatePayload(reqRecord.PayloadJson);
                            if (val.IsValid) approved = val.Parsed;
                        }
                    }
                }

                jiraMapping = await db.RequirementJiraMappings.AsNoTracking()
                    .FirstOrDefaultAsync(m => m.ProjectId.ToLower() == job.ProjectId.ToLower() && m.IsActive, ct);

                var summaryRow = !string.IsNullOrWhiteSpace(job.ExecutionId)
                    ? await db.ExecutionChangeSummaries.AsNoTracking().FirstOrDefaultAsync(s => s.ExecutionId == job.ExecutionId, ct)
                    : await db.ExecutionChangeSummaries.AsNoTracking()
                        .Where(s => s.RepositoryId == job.RepositoryId && s.JiraIssueKey == job.JiraTicketId)
                        .OrderByDescending(s => s.CreatedAt)
                        .FirstOrDefaultAsync(ct);
                changeSummaryJson = summaryRow?.SummaryJson;

                sourceCfg = await db.RequirementSources.AsNoTracking().FirstOrDefaultAsync(ct) ?? new RequirementSourceConfig();
                repoToken = repo is null ? null : await ResolveGitHubTokenAsync(db, repo.CredentialId, ct);
                knowledgeToken = await ResolveGitHubTokenAsync(db, sourceCfg.CredentialId, ct);
            }

            if (repo is null)
            {
                await MarkFailedOrRetryAsync(job.Id, "Associated project repository configuration no longer exists.", transient: false, ct);
                return;
            }
            if (string.IsNullOrWhiteSpace(knowledgeToken))
            {
                await MarkFailedOrRetryAsync(job.Id, "Centralized knowledge repository GitHub credential is missing or invalid.", transient: false, ct);
                return;
            }

            // Verify actual merged state & resolve exact MergeCommitSha on GitHub if needed
            var effectiveMergeSha = job.MergeCommitSha;
            if (!string.IsNullOrWhiteSpace(repoToken) && job.PullRequestNumber > 0)
            {
                var prStatus = await _github.GetPullRequestStatus(repo.GitHubUrl, job.PullRequestNumber, repoToken, ct);
                if (prStatus.Found && !prStatus.Merged)
                {
                    await MarkSkippedAsync(job.Id, $"PR #{job.PullRequestNumber} is not merged on GitHub; knowledge unchanged.", ct);
                    return;
                }
                if (prStatus.Found && prStatus.Merged && !string.IsNullOrWhiteSpace(prStatus.MergeCommitSha))
                {
                    effectiveMergeSha = prStatus.MergeCommitSha.Trim().ToLowerInvariant();
                    _store.MarkDeliveryMerged(job.TaskId ?? job.JiraTicketId, mergeCommitSha: effectiveMergeSha);
                    await UpdateJobFieldAsync(job.Id, j =>
                    {
                        j.MergeCommitSha = effectiveMergeSha;
                        if (!string.IsNullOrWhiteSpace(prStatus.PrUrl)) j.PullRequestUrl = prStatus.PrUrl;
                    }, ct);
                }
            }

            // Retrieve real merged diff from GitHub commit
            var diffResult = !string.IsNullOrWhiteSpace(repoToken) && RegexSha40(effectiveMergeSha)
                ? await _github.GetCommitDiffAsync(repo.GitHubUrl, effectiveMergeSha, repoToken, ct)
                : new GitHubClientService.GitCompareResult(false, "unavailable", 0, 0, effectiveMergeSha, [], [], "Diff skipped");

            // Retrieve Jira task & acceptance criteria details
            var taskSpec = approved?.Tasks.FirstOrDefault(t => string.Equals(t.Id, job.TaskId, StringComparison.OrdinalIgnoreCase));
            var jiraTaskLocal = _store.GetTask(job.JiraTicketId)?.Task;

            var ticketTitle = taskSpec?.Title ?? jiraTaskLocal?.Summary ?? $"PR #{job.PullRequestNumber} ({job.JiraTicketId})";
            var ticketDesc = taskSpec?.Description ?? $"Merged PR #{job.PullRequestNumber} for {job.JiraTicketId}";
            var acceptanceCriteria = taskSpec?.AcceptanceCriteria ?? (approved?.AcceptanceCriteria ?? []);

            // Step 5: Independently synchronize Jira Snapshot to Atlas (JiraSyncBackService)
            string jiraSyncStatus = "Skipped";
            string? jiraSyncError = null;
            if (approved is not null && checkpoint is not null && checkpoint.AllowPublicJiraUrl)
            {
                try
                {
                    var jsRes = await _jiraSyncBack.SyncRequirementAsync(job.ProjectId, approved.RequirementId, approved.Version, ct);
                    jiraSyncStatus = jsRes.Success ? "Synced" : "Failed";
                    jiraSyncError = jsRes.Success ? null : jsRes.Detail;
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    jiraSyncStatus = "Failed";
                    jiraSyncError = ex.Message;
                    _logger.LogWarning(ex, "Independent JiraSyncBack failed for {Project} {Req}; continuing knowledge publication.",
                        job.ProjectId, approved.RequirementId);
                }
            }
            await UpdateJobFieldAsync(job.Id, j => { j.JiraSyncStatus = jiraSyncStatus; j.JiraSyncError = jiraSyncError; }, ct);

            // Step 6-9: Analyze, Validate, Publish Knowledge Update with Conflict Retry Loop
            var allowPublicSourceUrls = (checkpoint?.AllowPublicSourceUrl ?? !repo.GitHubUrl.Contains("personal", StringComparison.OrdinalIgnoreCase)) &&
                                        !string.Equals(checkpoint?.GitHubVisibility, "private", StringComparison.OrdinalIgnoreCase);

            var knowledgeRepoUrl = $"https://github.com/{sourceCfg.RepoOwner}/{sourceCfg.RepoName}";
            string? publishedCommitSha = null;
            int? publishedPrNumber = null;
            string? publishedPrUrl = null;
            string[] changedSections = [];
            string? summaryNote = null;

            const int maxConflictAttempts = 3;
            for (int attempt = 1; attempt <= maxConflictAttempts; attempt++)
            {
                var (branchOk, mainHeadSha, branchErr) = await _github.VerifyRemoteBranch(
                    knowledgeRepoUrl, sourceCfg.Branch, knowledgeToken, ct);
                if (!branchOk || string.IsNullOrWhiteSpace(mainHeadSha))
                    throw new TransientSyncException(branchErr ?? "Could not resolve Knowledge repository main HEAD SHA.");

                // Read latest centralized knowledge directly from main HEAD
                var (kjOk, currentKnowledgeJson, kjErr) = await _github.GetFileContentAsync(
                    sourceCfg.RepoOwner, sourceCfg.RepoName, "docs/knowledge.json", sourceCfg.Branch, knowledgeToken, ct);
                var (pjOk, currentProjectsJson, pjErr) = await _github.GetFileContentAsync(
                    sourceCfg.RepoOwner, sourceCfg.RepoName, "PROJECTS.json", sourceCfg.Branch, knowledgeToken, ct);
                if (!kjOk || string.IsNullOrWhiteSpace(currentKnowledgeJson) || !pjOk || string.IsNullOrWhiteSpace(currentProjectsJson))
                    throw new TransientSyncException($"Could not read latest docs/knowledge.json or PROJECTS.json ({kjErr ?? pjErr}).");

                var (proposalStates, upcomingFeatures) = await ComputeProposalProgressAsync(
                    job.ProjectId, job.RepositoryId, job.Id, ct);

                var filesToCommit = new List<GitHubClientService.CommitFileEntry>();
                int? nextKnowledgeRevision = null;

                if (allowPublicSourceUrls)
                {
                    var currentProjExcerpt = ExtractProjectKnowledgeSection(currentKnowledgeJson, job.ProjectId);
                    var analysisInput = new KnowledgeAnalysisInput(
                        ProjectId: job.ProjectId,
                        ProjectName: checkpoint?.JiraProjectName ?? repo.Name,
                        JiraTicketId: job.JiraTicketId,
                        TaskId: job.TaskId,
                        TicketTitle: ticketTitle,
                        TicketDescription: ticketDesc,
                        AcceptanceCriteria: acceptanceCriteria,
                        RepositoryOwnerRepo: job.Repository,
                        PullRequestNumber: job.PullRequestNumber,
                        MergeCommitSha: effectiveMergeSha,
                        ExecutionChangeSummaryJson: changeSummaryJson,
                        MergedDiff: diffResult,
                        CurrentProjectKnowledgeJson: currentProjExcerpt,
                        AllowPublicSourceUrls: allowPublicSourceUrls);

                    var analysis = await _analyzer.AnalyzeAsync(analysisInput, ct);
                    changedSections = analysis.Patch.ChangedSections;
                    summaryNote = analysis.Patch.SummaryNote;

                    await UpdateJobFieldAsync(job.Id, j => { j.Status = KnowledgeSyncStates.Validating; }, ct);
                    await BroadcastUpdatedAsync(job.ProjectId);

                    var (updatedKnowledgeJson, updatedProjectsJson, contextPacks) = KnowledgeProjectionEngine.ApplyIncrementalUpdate(
                        currentKnowledgeJson,
                        currentProjectsJson,
                        job.ProjectId,
                        checkpoint?.JiraProjectName ?? repo.Name,
                        job.Repository,
                        repo.DefaultBranch,
                        effectiveMergeSha,
                        allowPublicSourceUrls,
                        job.JiraTicketId,
                        job.PullRequestNumber,
                        approved,
                        analysis.Patch,
                        upcomingFeatures);

                    var (validModel, valErrors) = KnowledgeProjectionEngine.ValidateKnowledgeModelAndRegistry(
                        updatedKnowledgeJson, updatedProjectsJson, contextPacks);
                    if (!validModel)
                    {
                        throw new InvalidOperationException(
                            "Knowledge projection failed schema/safety validation: " + string.Join("; ", valErrors));
                    }

                    using (var kDoc = JsonDocument.Parse(updatedKnowledgeJson))
                    {
                        nextKnowledgeRevision = kDoc.RootElement.GetProperty("revision").GetInt32();
                    }

                    filesToCommit.Add(new("docs/knowledge.json", Encoding.UTF8.GetBytes(updatedKnowledgeJson)));
                    filesToCommit.Add(new("PROJECTS.json", Encoding.UTF8.GetBytes(updatedProjectsJson)));
                    foreach (var (packPath, packContent) in contextPacks)
                    {
                        var secFindings = KnowledgeProjectionEngine.ScanSensitiveContent(packContent);
                        if (secFindings.Count > 0)
                            throw new InvalidOperationException($"Sensitive content detected in {packPath}: {string.Join(", ", secFindings)}");
                        filesToCommit.Add(new(packPath, Encoding.UTF8.GetBytes(packContent)));
                    }

                    var (tdFound, tdContent, _) = await _github.GetFileContentAsync(
                        sourceCfg.RepoOwner, sourceCfg.RepoName, "templates/requirement.draft.json", mainHeadSha, knowledgeToken, ct);
                    var updatedDraft = tdFound
                        ? KnowledgeProjectionEngine.UpdateTemplateDraftRevisionIfPresent(tdContent, nextKnowledgeRevision!.Value)
                        : null;
                    if (!string.IsNullOrWhiteSpace(updatedDraft))
                        filesToCommit.Add(new("templates/requirement.draft.json", Encoding.UTF8.GetBytes(updatedDraft)));
                }
                else
                {
                    changedSections = ["Proposal Progress", "Upcoming Features"];
                    summaryNote = $"Updated proposal status & upcoming features for {job.JiraTicketId} (source links omitted per privacy policy).";
                }

                // Always publish docs/knowledge-sync/{projectId}.json for Atlas Management view
                var ksSnapshot = new ProjectKnowledgeSyncSnapshot(
                    SchemaVersion: "1.0",
                    ProjectId: job.ProjectId,
                    Revision: nextKnowledgeRevision ?? 1,
                    UpdatedAt: DateTimeOffset.UtcNow.ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ssZ"),
                    LastKnowledgeSyncAt: DateTimeOffset.UtcNow.ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ssZ"),
                    KnowledgeCommitSha: null, // Self-commit SHA cannot precede commit creation; Atlas compares branch HEAD/PR commit
                    KnowledgeRevision: nextKnowledgeRevision,
                    PagesStatus: "repo_published_pending_pages",
                    PagesVerifiedAt: null,
                    PublicSourcePublished: allowPublicSourceUrls,
                    Proposals: proposalStates,
                    UpcomingFeatures: upcomingFeatures);
                var ksJson = KnowledgeProjectionEngine.SerializeKnowledgeSyncSnapshot(ksSnapshot);
                var ksSecrets = KnowledgeProjectionEngine.ScanSensitiveContent(ksJson);
                if (ksSecrets.Count > 0)
                    throw new InvalidOperationException($"Sensitive content detected in knowledge-sync snapshot: {string.Join(", ", ksSecrets)}");
                filesToCommit.Add(new($"docs/knowledge-sync/{job.ProjectId}.json", Encoding.UTF8.GetBytes(ksJson)));

                await UpdateJobFieldAsync(job.Id, j => { j.Status = KnowledgeSyncStates.Publishing; }, ct);
                await BroadcastUpdatedAsync(job.ProjectId);

                await _globalPublishLock.WaitAsync(ct);
                try
                {
                    var shortTicket = job.JiraTicketId.ToLowerInvariant();
                    var shortSha = effectiveMergeSha[..Math.Min(7, effectiveMergeSha.Length)];
                    var prBranch = $"knowledge-sync/{job.ProjectId}-{shortTicket}-{shortSha}-{DateTimeOffset.UtcNow.ToUnixTimeSeconds()}-a{attempt}";

                    var (brOk, _, brErr) = await _github.CreateBranchRefAsync(
                        sourceCfg.RepoOwner, sourceCfg.RepoName, prBranch, mainHeadSha, knowledgeToken, ct);
                    if (!brOk)
                        throw new TransientSyncException(brErr ?? "Failed creating knowledge sync branch.");

                    var commitMsg = $"docs(knowledge): {job.ProjectId} {job.JiraTicketId} PR #{job.PullRequestNumber}";
                    var (commitOk, headCommitSha, commitErr) = await _github.CommitFilesToBranchAsync(
                        sourceCfg.RepoOwner, sourceCfg.RepoName, prBranch, mainHeadSha, filesToCommit, commitMsg, knowledgeToken, ct);
                    if (!commitOk || string.IsNullOrWhiteSpace(headCommitSha))
                        throw new TransientSyncException(commitErr ?? "Failed committing knowledge updates to branch.");

                    var prBody = $"""
                        Automated Knowledge Feedback update after confirmed PR merge.

                        - **Project**: `{job.ProjectId}`
                        - **Jira Ticket**: `{job.JiraTicketId}`
                        - **Source PR**: #{job.PullRequestNumber} (`{effectiveMergeSha}`)
                        - **Sections Updated**: {string.Join(", ", changedSections)}
                        - **Summary**: {summaryNote}
                        - **Public Source Knowledge**: {(allowPublicSourceUrls ? "Updated" : "Redacted per project disclosure policy")}
                        """;

                    var prRes = await _github.CreateDraftPullRequest(
                        knowledgeRepoUrl,
                        $"docs(knowledge-sync): {job.ProjectId} {job.JiraTicketId} (#{job.PullRequestNumber})",
                        prBranch,
                        sourceCfg.Branch,
                        prBody,
                        knowledgeToken,
                        ct,
                        draft: false);
                    if (!prRes.Success || !prRes.PrNumber.HasValue)
                        throw new TransientSyncException(prRes.Message);

                    publishedPrNumber = prRes.PrNumber;
                    publishedPrUrl = prRes.PrUrl;
                    var prHeadSha = prRes.HeadSha ?? headCommitSha;

                    // Wait briefly for GitHub Actions CI checks (`Requirement contracts`) if pending
                    var (ciPassed, ciPending, ciSummary) = await WaitForPrChecksAsync(
                        sourceCfg.RepoOwner, sourceCfg.RepoName, prHeadSha, knowledgeToken, ct);
                    if (!ciPassed)
                    {
                        if (ciPending)
                            throw new TransientSyncException($"Knowledge PR #{prRes.PrNumber} checks still pending: {ciSummary}");
                        throw new InvalidOperationException($"Knowledge PR #{prRes.PrNumber} failed CI validation: {ciSummary}");
                    }

                    var mergeRes = await _github.MergePullRequest(
                        knowledgeRepoUrl, prRes.PrNumber.Value, prHeadSha, commitMsg, knowledgeToken, ct);
                    if (!mergeRes.Merged)
                    {
                        if (attempt < maxConflictAttempts)
                        {
                            _logger.LogWarning("Knowledge PR #{Pr} hit concurrent main change ({Msg}); retrying fresh merge ({Attempt}/{Max}).",
                                prRes.PrNumber.Value, mergeRes.Message, attempt, maxConflictAttempts);
                            continue;
                        }
                        throw new TransientSyncException($"Knowledge PR #{prRes.PrNumber} merge conflict: {mergeRes.Message}");
                    }

                    publishedCommitSha = mergeRes.MergeSha ?? prHeadSha;

                    // Read-back verify landed file on main
                    var verifyPath = allowPublicSourceUrls ? $"knowledge/projects/{job.ProjectId}/INDEX.json" : $"docs/knowledge-sync/{job.ProjectId}.json";
                    var (rbOk, rbContent, rbErr) = await _github.GetFileContentAsync(
                        sourceCfg.RepoOwner, sourceCfg.RepoName, verifyPath, sourceCfg.Branch, knowledgeToken, ct);
                    if (!rbOk || string.IsNullOrWhiteSpace(rbContent))
                        throw new TransientSyncException($"Knowledge PR merged ({publishedCommitSha}) but read-back failed: {rbErr}");

                    break;
                }
                finally
                {
                    _globalPublishLock.Release();
                }
            }

            // Distinguish GitHub Repo commit published vs GitHub Pages deployment status
            var (pagesEnabled, pagesState, _, _, _) = await _github.GetPagesDeploymentStatusAsync(
                sourceCfg.RepoOwner, sourceCfg.RepoName, publishedCommitSha, knowledgeToken, ct);
            var pagesVerified = pagesEnabled && string.Equals(pagesState, "verified", StringComparison.OrdinalIgnoreCase);

            await UpdateJobFieldAsync(job.Id, j =>
            {
                j.Status = KnowledgeSyncStates.Completed;
                j.KnowledgeCommitSha = publishedCommitSha;
                j.KnowledgePullRequestNumber = publishedPrNumber;
                j.KnowledgePullRequestUrl = publishedPrUrl;
                j.ChangedSectionsJson = JsonSerializer.Serialize(changedSections);
                j.SummaryNote = summaryNote;
                j.PagesVerified = pagesVerified;
                j.PagesStatus = pagesEnabled ? pagesState : "repo_only";
                j.CompletedAt = DateTimeOffset.UtcNow.ToString("O");
                j.LastError = null;
            }, ct);

            _store.RecordAuditLog(job.TaskId ?? job.JiraTicketId, "knowledge_synced",
                $"Published knowledge sync for {job.JiraTicketId} -> {publishedCommitSha?[..Math.Min(8, publishedCommitSha.Length)]} ({string.Join(", ", changedSections)}).",
                true, job.JiraTicketId);

            await BroadcastUpdatedAsync(job.ProjectId);
        }
        catch (TransientSyncException tex)
        {
            await MarkFailedOrRetryAsync(job.Id, tex.Message, transient: true, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            var isTransient = ex is HttpRequestException or TaskCanceledException or IOException;
            await MarkFailedOrRetryAsync(job.Id, ex.Message, transient: isTransient, ct);
        }
    }

    internal static Task AcquirePublishLockAsync(CancellationToken ct) => _globalPublishLock.WaitAsync(ct);
    internal static void ReleasePublishLock() => _globalPublishLock.Release();

    private async Task<(bool Passed, bool Pending, string Summary)> WaitForPrChecksAsync(
        string owner, string repo, string headSha, string token, CancellationToken ct)
    {
        for (int i = 0; i < 24; i++)
        {
            var res = await _github.GetPullRequestChecksAsync(owner, repo, headSha, token, ct);
            if (res.AllPassed || !res.AnyPending) return res;
            if (i < 23) await Task.Delay(TimeSpan.FromSeconds(5), ct);
        }
        return await _github.GetPullRequestChecksAsync(owner, repo, headSha, token, ct);
    }

    public async Task<(ProposalSyncStateDto[] Proposals, string[] UpcomingFeatures)> ComputeProposalProgressAsync(
        string projectId,
        Guid repositoryId,
        Guid? includingCompletedJobId,
        CancellationToken ct)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var pid = projectId.Trim().ToLowerInvariant();
        var reqs = await db.IncomingRequirements.AsNoTracking()
            .Where(r => r.ProjectId.ToLower() == pid && r.ProvenanceVerified && r.ValidationStatus == RequirementValidationStatus.Valid)
            .OrderByDescending(r => r.DiscoveredAtUtc)
            .ThenByDescending(r => r.Version)
            .ToListAsync(ct);

        // Keep latest version per RequirementId
        var latestByReq = new Dictionary<string, IncomingRequirement>(StringComparer.Ordinal);
        foreach (var r in reqs)
        {
            if (!latestByReq.TryGetValue(r.RequirementId, out var cur) || cur.Version < r.Version)
                latestByReq[r.RequirementId] = r;
        }

        var tickets = await db.RequirementJiraTickets.AsNoTracking()
            .Where(t => t.ProjectId.ToLower() == pid)
            .ToListAsync(ct);
        var mappedKeys = tickets.Select(t => t.JiraIssueKey).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var jiraTasks = await db.JiraTasks.AsNoTracking()
            .Where(t => mappedKeys.Contains(t.IssueKey))
            .ToListAsync(ct);
        var deliveries = await db.TaskDeliveries.AsNoTracking()
            .Where(d => d.RepositoryId == repositoryId && d.MergedAt != null)
            .ToListAsync(ct);
        var syncJobs = await db.KnowledgeSyncJobs.AsNoTracking()
            .Where(j => j.ProjectId.ToLower() == pid)
            .ToListAsync(ct);

        var proposals = new List<ProposalSyncStateDto>();
        var upcoming = new List<string>();

        foreach (var req in latestByReq.Values.OrderByDescending(r => r.Version).ThenBy(r => r.Title))
        {
            var val = ApprovedRequirementValidator.ValidatePayload(req.PayloadJson);
            var totalTasks = val.IsValid && val.Parsed is not null ? val.Parsed.Tasks.Length : req.TaskCount;
            var mappedTickets = tickets.Where(t => t.RequirementId == req.RequirementId && t.RequirementVersion == req.Version).ToList();
            var jiraCreated = mappedTickets.Count;

            int doneCount = 0;
            int knowledgeSyncedCount = 0;
            bool anyFailed = false;
            string? lastSyncedAt = null;
            string? lastCommitSha = null;
            string? lastErr = null;

            foreach (var mt in mappedTickets)
            {
                var jt = jiraTasks.FirstOrDefault(x => string.Equals(x.IssueKey, mt.JiraIssueKey, StringComparison.OrdinalIgnoreCase));
                var deliv = deliveries.FirstOrDefault(d => string.Equals(d.IssueKey, mt.JiraIssueKey, StringComparison.OrdinalIgnoreCase));
                bool isDone = string.Equals(jt?.JiraStatus, "Done", StringComparison.OrdinalIgnoreCase) ||
                              string.Equals(jt?.LifecycleStatus, "Done", StringComparison.OrdinalIgnoreCase) ||
                              deliv is not null;
                if (isDone) doneCount++;

                var jobForTicket = syncJobs
                    .Where(j => string.Equals(j.JiraTicketId, mt.JiraIssueKey, StringComparison.OrdinalIgnoreCase) ||
                                (includingCompletedJobId.HasValue && j.Id == includingCompletedJobId.Value && string.Equals(j.JiraTicketId, mt.JiraIssueKey, StringComparison.OrdinalIgnoreCase)))
                    .OrderByDescending(j => j.CompletedAt ?? j.CreatedAt)
                    .FirstOrDefault();

                if (jobForTicket is not null &&
                    (jobForTicket.Status == KnowledgeSyncStates.Completed || (includingCompletedJobId.HasValue && jobForTicket.Id == includingCompletedJobId.Value)))
                {
                    knowledgeSyncedCount++;
                    if (lastSyncedAt is null || string.CompareOrdinal(jobForTicket.CompletedAt, lastSyncedAt) > 0)
                    {
                        lastSyncedAt = jobForTicket.CompletedAt ?? DateTimeOffset.UtcNow.ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ssZ");
                        lastCommitSha = jobForTicket.KnowledgeCommitSha;
                    }
                }
                else if (jobForTicket?.Status == KnowledgeSyncStates.Failed)
                {
                    anyFailed = true;
                    lastErr ??= jobForTicket.LastError;
                }
            }

            // Include jobs that matched ProposalId even if RequirementJiraTickets wasn't linked directly
            if (includingCompletedJobId.HasValue)
            {
                var currentJob = syncJobs.FirstOrDefault(j => j.Id == includingCompletedJobId.Value);
                if (currentJob is not null && !mappedTickets.Any(m => string.Equals(m.JiraIssueKey, currentJob.JiraTicketId, StringComparison.OrdinalIgnoreCase)))
                {
                    knowledgeSyncedCount = Math.Max(knowledgeSyncedCount, 1);
                    doneCount = Math.Max(doneCount, 1);
                }
            }

            var implStatus = totalTasks == 0 || doneCount == 0
                ? "Pending Implementation"
                : doneCount < totalTasks
                    ? "In Progress"
                    : "Implemented";

            var knowStatus = anyFailed
                ? "Failed"
                : knowledgeSyncedCount == 0
                    ? "Pending"
                    : knowledgeSyncedCount >= totalTasks && doneCount >= totalTasks
                        ? "Synced"
                        : "Partial";

            var overallStatus = doneCount == 0
                ? "Pending Implementation"
                : doneCount < totalTasks
                    ? "In Progress"
                    : knowStatus == "Synced"
                        ? "Completed"
                        : "Implemented — Knowledge Sync Pending";

            if (overallStatus != "Completed")
                upcoming.Add(req.Title);

            proposals.Add(new ProposalSyncStateDto(
                RequirementId: req.RequirementId,
                Version: req.Version,
                Title: req.Title,
                ApprovedAt: req.UnifiedStatus,
                ApprovalStatus: $"Approved v{req.Version}",
                JiraCreated: jiraCreated,
                JiraTotal: totalTasks,
                ImplementedCount: doneCount,
                KnowledgeSyncedCount: knowledgeSyncedCount,
                ImplementationStatus: implStatus,
                KnowledgeSyncStatus: knowStatus,
                OverallStatus: overallStatus,
                LastSyncedAt: lastSyncedAt,
                LastCommitSha: lastCommitSha,
                LastError: lastErr));
        }

        return (proposals.ToArray(), upcoming.ToArray());
    }

    private async Task MarkSkippedAsync(Guid jobId, string reason, CancellationToken ct)
    {
        await UpdateJobFieldAsync(jobId, j =>
        {
            j.Status = KnowledgeSyncStates.Skipped;
            j.LastError = reason;
            j.CompletedAt = DateTimeOffset.UtcNow.ToString("O");
        }, ct);
        var pid = await GetJobProjectIdAsync(jobId, ct);
        if (pid is not null) await BroadcastUpdatedAsync(pid);
    }

    private async Task MarkFailedOrRetryAsync(Guid jobId, string error, bool transient, CancellationToken ct)
    {
        const int maxRetries = 5;
        string? pid = null;
        await using (var db = await _dbFactory.CreateDbContextAsync(ct))
        {
            var j = await db.KnowledgeSyncJobs.FirstOrDefaultAsync(x => x.Id == jobId, ct);
            if (j is null) return;
            pid = j.ProjectId;
            j.LastError = error;
            j.UpdatedAtUtc = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

            if (transient && j.RetryCount < maxRetries)
            {
                j.RetryCount++;
                var backoffSeconds = Math.Min(1800, 30 * (1 << (j.RetryCount - 1)));
                j.Status = KnowledgeSyncStates.RetryScheduled;
                j.NextRetryAtUtc = DateTimeOffset.UtcNow.AddSeconds(backoffSeconds).ToUnixTimeMilliseconds();
            }
            else
            {
                j.Status = KnowledgeSyncStates.Failed;
                j.NextRetryAtUtc = null;
            }
            await db.SaveChangesAsync(ct);

            _logger.LogWarning("KnowledgeSyncJob {JobId} ({Ticket}) -> {Status} (retry {Retry}): {Error}",
                j.Id, j.JiraTicketId, j.Status, j.RetryCount, error);
        }

        if (pid is not null) await BroadcastUpdatedAsync(pid);
    }

    private async Task UpdateJobFieldAsync(Guid jobId, Action<KnowledgeSyncJob> mutate, CancellationToken ct)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var j = await db.KnowledgeSyncJobs.FirstOrDefaultAsync(x => x.Id == jobId, ct);
        if (j is null) return;
        mutate(j);
        j.UpdatedAtUtc = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        await db.SaveChangesAsync(ct);
    }

    private async Task<string?> GetJobProjectIdAsync(Guid jobId, CancellationToken ct)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        return await db.KnowledgeSyncJobs.AsNoTracking()
            .Where(j => j.Id == jobId)
            .Select(j => j.ProjectId)
            .FirstOrDefaultAsync(ct);
    }

    private Task BroadcastUpdatedAsync(string projectId) =>
        _realtime.BroadcastAsync("knowledgeSync.updated", new
        {
            projectId,
            timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
        });

    private static string ResolveKnowledgeProjectId(FactoryCentralDbContext db, ProjectConfig repo, string? mappedProjectId)
    {
        if (!string.IsNullOrWhiteSpace(repo.KnowledgeProjectId)) return repo.KnowledgeProjectId.Trim().ToLowerInvariant();
        if (!string.IsNullOrWhiteSpace(mappedProjectId)) return mappedProjectId.Trim().ToLowerInvariant();
        return repo.Name.Trim().ToLowerInvariant().Replace(' ', '-');
    }

    private static string NormalizeOwnerRepo(string repoUrl) =>
        GitHubClientService.TryParseOwnerRepo(repoUrl, out var o, out var r)
            ? $"{o}/{r}"
            : repoUrl.Trim();

    private static string ExtractProjectKnowledgeSection(string knowledgeJson, string projectId)
    {
        try
        {
            using var doc = JsonDocument.Parse(knowledgeJson);
            if (doc.RootElement.TryGetProperty("projects", out var projects) && projects.ValueKind == JsonValueKind.Array)
            {
                foreach (var p in projects.EnumerateArray())
                {
                    if (p.TryGetProperty("projectId", out var pid) &&
                        string.Equals(pid.GetString(), projectId, StringComparison.OrdinalIgnoreCase))
                    {
                        return p.GetRawText();
                    }
                }
            }
        }
        catch (JsonException) { }
        return "{}";
    }

    private async Task<string?> ResolveGitHubTokenAsync(FactoryCentralDbContext db, Guid? credentialId, CancellationToken ct)
    {
        if (!credentialId.HasValue) return null;
        var cred = await db.GitHubCredentials.AsNoTracking().FirstOrDefaultAsync(c => c.Id == credentialId.Value, ct);
        if (cred is null || string.IsNullOrWhiteSpace(cred.ProtectedToken)) return null;
        try { return _vaults.GitHubCredentials.UnprotectString(cred.Id, cred.ProtectedToken); }
        catch { return null; }
    }

    private static bool RegexSha40(string s) =>
        s.Length == 40 && s.All(c => c is (>= '0' and <= '9') or (>= 'a' and <= 'f') or (>= 'A' and <= 'F'));

    public static KnowledgeSyncJobDto ToDto(KnowledgeSyncJob j)
    {
        string[] sections = [];
        if (!string.IsNullOrWhiteSpace(j.ChangedSectionsJson))
        {
            try { sections = JsonSerializer.Deserialize<string[]>(j.ChangedSectionsJson) ?? []; }
            catch (JsonException) { }
        }
        return new KnowledgeSyncJobDto(
            j.Id, j.ProjectId, j.RepositoryId, j.ProposalId, j.RequirementVersion,
            j.JiraTicketId, j.TaskId, j.ExecutionId, j.Repository, j.PullRequestNumber,
            j.PullRequestUrl, j.MergeCommitSha, j.KnowledgeCommitSha, j.KnowledgePullRequestNumber,
            j.KnowledgePullRequestUrl, j.Status, j.JiraSyncStatus, j.JiraSyncError, j.TriggerSource,
            sections, j.SummaryNote, j.PagesVerified, j.PagesStatus, j.RetryCount, j.NextRetryAtUtc,
            j.LastError, j.CreatedAt, j.CompletedAt);
    }

    private sealed class TransientSyncException(string message) : Exception(message);
}
