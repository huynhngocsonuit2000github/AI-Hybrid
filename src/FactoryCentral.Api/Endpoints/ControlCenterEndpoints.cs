using System.Text.Json;
using FactoryCentral.Api.Auth;
using FactoryCentral.Application.Contracts;
using FactoryCentral.Infrastructure.AiAccounts;
using FactoryCentral.Infrastructure.Connectivity;
using FactoryCentral.Infrastructure.ControlCenter;
using FactoryCentral.Infrastructure.Execution;
using FactoryCentral.Infrastructure.Git;
using FactoryCentral.Infrastructure.GitHub;
using FactoryCentral.Infrastructure.Jira;
using FactoryCentral.Infrastructure.Persistence;
using FactoryCentral.Infrastructure.Security;
using Microsoft.EntityFrameworkCore;

namespace FactoryCentral.Api.Endpoints;

public sealed record ExecuteJobInput(
    string? IssueKey,
    string? TaskId,
    string? Provider,
    string? Verification,
    int? TimeoutSeconds,
    bool? ApproveWithoutChecks,
    bool? DraftPr,
    int? Priority,
    string? JobIdentity,
    DateTimeOffset? ScheduledForUtc);

public sealed record ConfigurePoolWorkerInput(
    bool? SchedulingEnabled,
    bool? IsPaused,
    string? PausedReason,
    bool? IsDraining,
    int? Priority,
    string[]? SupportedModels,
    Guid? AiAccountId,
    Guid[]? ProjectIds);

public sealed record LinkAccountWorkerInput(Guid WorkerId, bool IsPrimary = true);
public sealed record SetAccountCooldownInput(int Minutes, string Reason);
public sealed record ReviewFixInput(string? Provider = null, int? TimeoutSeconds = null, string[]? Comments = null);
public sealed record ConflictResolveInput(string? BaseBranch = null, string? Provider = null, int? TimeoutSeconds = null);
public sealed record JiraSyncClaimInput(string ExecutionId);
public sealed record SetPriorityInput(int Priority);
public sealed record UpdateAiSelectionInput(string Provider, string? Model = null, string? Effort = null);

public static class ControlCenterEndpoints
{
    public static void MapControlCenterEndpoints(this IEndpointRouteBuilder app)
    {
        var compat = app.MapGroup("/api/v1").RequireAuthorization(AuthSchemes.AdminOrRunnerKeyPolicy);
        var v2 = app.MapGroup("/api/v2").RequireAuthorization(AuthSchemes.AdminOnlyPolicy);

        // =====================================================================
        // 1. Jira Intake & Tasks (Runner / n8n compatibility)
        // =====================================================================
        compat.MapPost("/tasks/intake", (JiraIssueDto issue, ControlCenterStore store, HttpContext ctx) =>
        {
            var corrId = ctx.Request.Headers["X-Correlation-Id"].FirstOrDefault() ?? Guid.NewGuid().ToString("N")[..12];
            var validationError = issue.Validate(out var site);
            if (validationError is not null)
            {
                var rej = new IntakeResult("rejected", corrId, null, issue.IssueKey, validationError);
                store.RecordIntakeRejection(rej);
                return Results.BadRequest(rej);
            }
            var res = store.ReceiveJiraTask(issue, site, corrId);
            return Results.Ok(res);
        });

        compat.MapGet("/tasks", (int? limit, int? offset, ControlCenterStore store) =>
        {
            var (items, stats) = store.ListTasks(Math.Clamp(limit ?? 100, 1, 500), Math.Max(0, offset ?? 0));
            return Results.Ok(new { items, stats });
        });

        compat.MapGet("/tasks/{id}", (string id, ControlCenterStore store) =>
        {
            var detail = store.GetTask(id) ?? store.GetTaskByIssueKey(id);
            return detail is null ? Results.NotFound() : Results.Ok(detail);
        });

        compat.MapPost("/tasks/dependencies/sync", (List<TaskDependencySyncItem> items, ControlCenterStore store, ExecutionOrchestratorService orch) =>
        {
            var (synced, refreshed) = store.SyncDependencies(items ?? []);
            if (refreshed > 0) orch.WakeUp();
            return Results.Ok(new { synced, refreshedJobs = refreshed });
        });

        compat.MapGet("/tasks/dependencies", (string? issueKey, ControlCenterStore store) =>
            Results.Ok(store.ListDependencies(issueKey)));

        compat.MapGet("/tasks/{issueKey}/dependencies/evaluate", (string issueKey, ControlCenterStore store) =>
            Results.Ok(store.EvaluateDependencies(issueKey)));

        // =====================================================================
        // 2. Jobs / Execution Queue (Runner & V2 compatibility)
        // =====================================================================
        compat.MapGet("/jobs", (Guid? workerId, int? limit, int? offset, string? status, ControlCenterStore store) =>
        {
            var (items, stats) = store.ListExecutions(Math.Clamp(limit ?? 100, 1, 500), Math.Max(0, offset ?? 0), status);
            if (workerId.HasValue)
                items = items.Where(e => e.WorkerId == workerId.Value).ToList();
            return Results.Ok(new { items, stats, dispatchPaused = store.GetDispatchPaused() });
        });

        compat.MapGet("/jobs/{executionId}", (string executionId, ControlCenterStore store) =>
        {
            var exec = store.GetExecution(executionId);
            return exec is null ? Results.NotFound() : Results.Ok(exec);
        });

        compat.MapGet("/executions/{executionId}", (string executionId, ControlCenterStore store) =>
        {
            var exec = store.GetExecution(executionId);
            return exec is null ? Results.NotFound() : Results.Ok(exec);
        });

        compat.MapPost("/jobs/execute", async (ExecuteJobInput input, ControlCenterStore store, ExecutionOrchestratorService orch, IDbContextFactory<FactoryCentralDbContext> dbFactory, CancellationToken ct) =>
        {
            var task = !string.IsNullOrWhiteSpace(input.TaskId) ? store.GetTask(input.TaskId)
                : !string.IsNullOrWhiteSpace(input.IssueKey) ? store.GetTaskByIssueKey(input.IssueKey)
                : null;
            if (task is null)
                return Results.NotFound(new { error = "Task not found for execution." });

            await using var db = await dbFactory.CreateDbContextAsync(ct);
            var provisioned = await db.RequirementJiraTickets.AsNoTracking()
                .Where(t => t.JiraIssueKey == task.Task.IssueKey)
                .OrderByDescending(t => t.RequirementVersion)
                .FirstOrDefaultAsync(ct);
            if (provisioned is not null)
            {
                var mapping = await db.RequirementJiraMappings.AsNoTracking()
                    .FirstOrDefaultAsync(m => m.ProjectId == provisioned.ProjectId && m.IsActive, ct);
                var readyLabel = mapping?.ReadyForAiLabel ?? "ready-for-ai";
                var jiraRow = await db.JiraTasks.AsNoTracking()
                    .FirstOrDefaultAsync(j => j.IssueKey == task.Task.IssueKey, ct);
                var hasReadyLabel = HasJiraLabel(jiraRow?.PayloadJson, readyLabel);
                var depState = await db.JiraDependencyStates.AsNoTracking()
                    .FirstOrDefaultAsync(d => d.IssueKey == task.Task.IssueKey, ct);
                var depReadyLabel = HasJiraLabel(depState?.LabelsJson, readyLabel);

                if (!hasReadyLabel && !depReadyLabel)
                {
                    return Results.Conflict(new
                    {
                        error = $"Manual review gate active: ticket '{task.Task.IssueKey}' (status='{task.Task.JiraStatus}') lacks required '{readyLabel}' label for AI execution."
                    });
                }
            }

            var projectKey = task.Task.IssueKey.Split('-')[0];
            var repo = store.GetRepositoryForProject(projectKey);
            if (repo is not null && !repo.Config.IsExecutionEnabled)
                return Results.Conflict(new { error = $"Execution is disabled for project '{projectKey}'." });

            var provider = input.Provider ?? repo?.Config.PreferredProvider ?? "agy";
            var timeout = Math.Clamp(input.TimeoutSeconds ?? store.GetDefaultTaskTimeoutSeconds(), 60, 7200);
            var (exec, created, alreadyDelivered, msg) = store.SubmitExecution(
                task.Task.Id,
                task.Task.IssueKey,
                provider,
                input.Verification,
                timeout,
                input.ApproveWithoutChecks ?? false,
                input.DraftPr ?? false,
                repo?.Config.Id,
                repo?.Config.Name,
                input.JobIdentity,
                input.Priority,
                input.ScheduledForUtc);

            if (created) orch.WakeUp();
            if (alreadyDelivered) return Results.Ok(new { created = false, alreadyDelivered = true, execution = exec, message = msg });
            return exec is null ? Results.BadRequest(new { message = msg }) : Results.Ok(new { created, execution = exec, message = msg });
        });

        compat.MapPost("/tasks/{id}/execute", (string id, ExecuteJobInput? input, ControlCenterStore store, ExecutionOrchestratorService orch) =>
        {
            var task = store.GetTask(id) ?? store.GetTaskByIssueKey(id);
            if (task is null) return Results.NotFound(new { error = "Task not found." });

            var projectKey = task.Task.IssueKey.Split('-')[0];
            var repo = store.GetRepositoryForProject(projectKey);
            var provider = input?.Provider ?? repo?.Config.PreferredProvider ?? "agy";
            var timeout = Math.Clamp(input?.TimeoutSeconds ?? store.GetDefaultTaskTimeoutSeconds(), 60, 7200);
            var (exec, created, alreadyDelivered, msg) = store.SubmitExecution(
                task.Task.Id, task.Task.IssueKey, provider, input?.Verification, timeout,
                input?.ApproveWithoutChecks ?? false, input?.DraftPr ?? false,
                repo?.Config.Id, repo?.Config.Name, input?.JobIdentity, input?.Priority, input?.ScheduledForUtc);

            if (created) orch.WakeUp();
            return Results.Ok(new { created, alreadyDelivered, execution = exec, message = msg });
        });

        compat.MapPost("/jobs/{executionId}/cancel", (string executionId, ControlCenterStore store, ExecutionOrchestratorService orch) =>
        {
            var (found, cancelled, needsSignal, exec, msg) = store.CancelExecution(executionId);
            if (!found) return Results.NotFound();
            if (needsSignal) orch.WakeUp();
            return Results.Ok(new { cancelled, execution = exec, message = msg });
        });

        compat.MapPost("/jobs/{executionId}/retry", async (string executionId, ControlCenterStore store, ExecutionOrchestratorService orch, CancellationToken ct) =>
        {
            var existing = store.GetExecution(executionId);
            if (existing is null) return Results.NotFound();
            var isRecovery = existing.Status == "Recovery Required";
            var recovered = !isRecovery || await orch.CanRecoverAsync(existing, ct);
            var (found, retried, exec, msg) = store.RetryExecution(
                executionId,
                recovered: recovered,
                maxAttempts: 10,
                resetAttemptCount: !isRecovery);
            if (!found) return Results.NotFound();
            if (retried) orch.WakeUp();
            return Results.Ok(new { retried, execution = exec, message = msg });
        });

        compat.MapPatch("/jobs/{executionId}/priority", (string executionId, SetPriorityInput input, ControlCenterStore store) =>
            store.SetJobPriority(executionId, input.Priority) ? Results.Ok(new { updated = true }) : Results.NotFound());

        compat.MapPost("/dashboard/dispatch", (bool paused, ControlCenterStore store, ExecutionOrchestratorService orch) =>
        {
            store.SetDispatchPaused(paused);
            if (!paused) orch.WakeUp();
            return Results.Ok(new { dispatchPaused = paused });
        });

        compat.MapGet("/logs", (int? limit, int? offset, ControlCenterStore store) =>
            Results.Ok(store.ListLogs(Math.Clamp(limit ?? 100, 1, 500), Math.Max(0, offset ?? 0))));

        // =====================================================================
        // 3. Deliveries, PR Reviews, Conflicts & Jira Lifecycle Sync
        // =====================================================================
        compat.MapGet("/deliveries/pending-merge", (ControlCenterStore store) =>
            Results.Ok(store.PendingMergeDeliveries()));

        compat.MapGet("/deliveries/{taskIdOrIssueKey}", (string taskIdOrIssueKey, ControlCenterStore store) =>
        {
            var d = store.GetTaskDelivery(taskIdOrIssueKey, taskIdOrIssueKey);
            return d is null ? Results.NotFound() : Results.Ok(d);
        });

        compat.MapPost("/deliveries/{taskId}/merged", async (
            string taskId,
            ControlCenterStore store,
            ExecutionOrchestratorService orch,
            FactoryCentral.Infrastructure.Knowledge.KnowledgeFeedbackService? knowledgeFeedback,
            CancellationToken ct) =>
        {
            if (!store.MarkDeliveryMerged(taskId))
                return Results.NotFound();
            orch.WakeUp();
            var delivery = store.GetTaskDelivery(taskId, taskId);
            store.RecordAuditLog(
                delivery?.PreparationCorrelationId ?? taskId,
                "pr_merged",
                $"PR #{delivery?.PrNumber} ({delivery?.Branch}) marked merged via API.",
                true,
                delivery?.IssueKey);
            if (delivery is not null && knowledgeFeedback is not null)
            {
                await knowledgeFeedback.EnqueueMergeEventAsync(
                    delivery.RepositoryId, delivery.IssueKey, delivery.PrNumber,
                    delivery.PrUrl, delivery.MergeCommitSha ?? delivery.RemoteCommitSha,
                    "api_merge", ct: ct);
            }
            return Results.Ok(new { marked = true });
        });

        compat.MapPost("/deliveries/{taskId}/closed", (string taskId, ControlCenterStore store) =>
        {
            var delivery = store.GetTaskDelivery(taskId, taskId);
            store.MarkDeliveryClosedWithoutMerge(taskId);
            store.RecordAuditLog(
                delivery?.PreparationCorrelationId ?? taskId,
                "pr_closed",
                $"PR #{delivery?.PrNumber} ({delivery?.Branch}) marked closed without merge via API.",
                true,
                delivery?.IssueKey);
            return Results.Ok(new { closed = true });
        });

        compat.MapGet("/deliveries/{taskId}/merge-check", async (
            string taskId, ControlCenterStore store, GitHubClientService github, FactoryVaultRegistry vaults, CancellationToken ct) =>
        {
            var delivery = store.GetTaskDelivery(taskId, taskId);
            if (delivery is null) return Results.NotFound(new { error = "Delivery not found." });
            var repo = delivery.RepositoryId != Guid.Empty ? store.GetRepository(delivery.RepositoryId) : null;
            if (repo is null) return Results.BadRequest(new { error = "Repository configuration not found." });

            var token = ResolveRepoToken(store, vaults, repo) ?? "";
            var info = await github.GetPullRequestConflictInfo(repo.Config.Url, delivery.PrNumber, token, ct);
            return Results.Ok(info);
        });

        compat.MapGet("/reviews", (ControlCenterStore store) => Results.Ok(store.ListPrReviews()));

        compat.MapPost("/reviews/submit", (JsonElement body, ControlCenterStore store, ExecutionOrchestratorService orch) =>
        {
            var taskId = body.TryGetProperty("taskId", out var t) ? t.GetString() : null;
            var issueKey = body.TryGetProperty("issueKey", out var ik) ? ik.GetString() : null;
            var headBranch = body.TryGetProperty("headBranch", out var hb) ? hb.GetString() : null;
            var baseBranch = body.TryGetProperty("baseBranch", out var bb) ? bb.GetString() : null;
            var headSha = body.TryGetProperty("headSha", out var hs) ? hs.GetString() : null;
            var baseSha = body.TryGetProperty("baseSha", out var bs) ? bs.GetString() : null;
            var provider = body.TryGetProperty("provider", out var pr) ? pr.GetString() : null;
            var delivery = (!string.IsNullOrEmpty(taskId) || !string.IsNullOrEmpty(issueKey))
                ? store.GetTaskDelivery(taskId ?? "", issueKey) : null;
            if (delivery is null)
                return Results.BadRequest(new { error = "Matching task delivery is required to submit PR review." });
            var repo = delivery.RepositoryId != Guid.Empty ? store.GetRepository(delivery.RepositoryId)?.Config : null;

            var (review, exec, created, msg) = store.SubmitPrReview(
                delivery,
                string.IsNullOrWhiteSpace(baseBranch) ? (repo?.DefaultBranch ?? "main") : baseBranch,
                string.IsNullOrWhiteSpace(headSha) ? delivery.CommitSha : headSha,
                baseSha,
                delivery.PrUrl,
                provider ?? repo?.PreferredProvider ?? "agy",
                900);
            if (created) orch.WakeUp();
            return Results.Ok(new { created, review, execution = exec, message = msg });
        });

        compat.MapPost("/reviews/{reviewId}/fix", (string reviewId, ReviewFixInput? input, ControlCenterStore store, ExecutionOrchestratorService orch) =>
        {
            var rev = store.ListPrReviews().FirstOrDefault(r => r.Id == reviewId || r.IssueKey == reviewId);
            if (rev is null) return Results.NotFound();
            var delivery = store.GetTaskDelivery(rev.TaskId, rev.IssueKey);
            if (delivery is null) return Results.NotFound(new { error = "Delivery not found." });
            var repo = delivery.RepositoryId != Guid.Empty ? store.GetRepository(delivery.RepositoryId)?.Config : null;
            var approveWithoutChecks = string.IsNullOrWhiteSpace(repo?.BuildCommand) || string.IsNullOrWhiteSpace(repo?.TestCommand);
            var (review, exec, created, msg) = store.SubmitReviewFix(
                rev.IssueKey,
                input?.Provider ?? repo?.PreferredProvider ?? "agy",
                repo?.TestCommand ?? repo?.BuildCommand,
                Math.Clamp(input?.TimeoutSeconds ?? 900, 60, 3600),
                approveWithoutChecks: approveWithoutChecks);
            if (created) orch.WakeUp();
            return Results.Ok(new { created, review, execution = exec, message = msg });
        });

        compat.MapGet("/conflicts", (ControlCenterStore store) => Results.Ok(store.ListConflicts()));

        compat.MapPost("/conflicts/{taskId}/resolve", (string taskId, ConflictResolveInput? input, ControlCenterStore store, ExecutionOrchestratorService orch) =>
        {
            var delivery = store.GetTaskDelivery(taskId, taskId);
            if (delivery is null) return Results.NotFound(new { error = "Delivery not found." });
            var repo = delivery.RepositoryId != Guid.Empty ? store.GetRepository(delivery.RepositoryId)?.Config : null;
            var (exec, created, msg) = store.SubmitConflictResolution(
                delivery.TaskId,
                input?.Provider ?? repo?.PreferredProvider ?? "agy",
                repo?.TestCommand ?? repo?.BuildCommand,
                Math.Clamp(input?.TimeoutSeconds ?? 900, 60, 3600),
                approveWithoutChecks: false);
            if (created) orch.WakeUp();
            return Results.Ok(new { created, execution = exec, message = msg });
        });

        compat.MapGet("/jira/pending-sync", (ControlCenterStore store) => Results.Ok(new
        {
            lifecycle = store.PendingJiraLifecycleSync(),
            claims = store.PendingJiraClaimExecutions(),
            executions = store.PendingJiraSyncExecutions(),
            reviews = store.PendingReviewJiraSync(),
            reviewFixes = store.PendingReviewFixSync(),
            conflicts = store.PendingConflictJiraSync()
        }));

        compat.MapPost("/jira/claim-synced", (JiraSyncClaimInput input, ControlCenterStore store) =>
            store.MarkJiraClaimed(input.ExecutionId) ? Results.Ok() : Results.NotFound());

        compat.MapPost("/jira/execution-synced", (JiraSyncClaimInput input, ControlCenterStore store) =>
            store.MarkJiraSynced(input.ExecutionId) ? Results.Ok() : Results.NotFound());

        compat.MapPost("/jira/lifecycle/{taskId}/synced", (string taskId, int version, string? error, ControlCenterStore store) =>
            store.MarkJiraLifecycleSynced(taskId, version, error) ? Results.Ok() : Results.NotFound());

        compat.MapPost("/jira/reviews/{id}/synced", (string id, ControlCenterStore store) =>
            store.MarkReviewJiraSynced(id) ? Results.Ok() : Results.NotFound());

        compat.MapPost("/jira/conflicts/{taskId}/synced", (string taskId, ControlCenterStore store) =>
            store.MarkConflictJiraSynced(taskId) ? Results.Ok() : Results.NotFound());

        compat.MapGet("/change-summaries/{executionId}", (string executionId, ControlCenterStore store) =>
        {
            var s = store.GetChangeSummaryByExecution(executionId);
            return s is null ? Results.NotFound() : Results.Ok(s);
        });

        // =====================================================================
        // 4. Repositories (Projects) & GitHub Credentials
        // =====================================================================
        compat.MapGet("/credentials", (ControlCenterStore store) =>
            Results.Ok(store.ListCredentials().Select(c => new { c.Id, c.Name, c.Username, c.AuthStatus, c.Detail, c.CheckedAt })));

        compat.MapPost("/credentials", (CredentialInputDto input, ControlCenterStore store, FactoryVaultRegistry vaults) =>
        {
            string name, username;
            string? token;
            try { (name, username, token) = CredentialValidation.Read(input, requireToken: true); }
            catch (ArgumentException ex) { return Results.BadRequest(new { error = ex.Message }); }
            var id = Guid.NewGuid();
            var encrypted = vaults.GitHubCredentials.Protect(id, token!);
            var saved = store.SaveCredential(id, name, username, encrypted, create: true);
            return Results.Created($"/api/v1/credentials/{saved!.Id}", new { saved.Id, saved.Name, saved.Username, saved.AuthStatus });
        });

        compat.MapPost("/credentials/{id:guid}/test", async (Guid id, ControlCenterStore store, GitHubClientService github, FactoryVaultRegistry vaults, CancellationToken ct) =>
        {
            var cred = store.GetCredential(id);
            if (cred is null) return Results.NotFound();
            var token = vaults.GitHubCredentials.UnprotectString(cred.Id, cred.ProtectedToken);
            var (ok, status, detail) = await github.TestCredential(cred.Username, token, ct);
            store.UpdateCredentialStatus(id, status, detail, Guid.NewGuid().ToString("N")[..12], ok, detail);
            return Results.Ok(new { success = ok, authStatus = status, detail });
        });

        compat.MapDelete("/credentials/{id:guid}", (Guid id, ControlCenterStore store) =>
        {
            return store.RemoveCredential(id) ? Results.NoContent() : Results.NotFound();
        });

        compat.MapGet("/repositories", (ControlCenterStore store) => Results.Ok(store.ListRepositories()));

        compat.MapPost("/repositories", (RepositoryInputDto input, ControlCenterStore store, FactoryVaultRegistry vaults) =>
        {
            RepositoryConfigDto dto;
            try { dto = RepositoryValidation.Read(Guid.NewGuid(), input); }
            catch (ArgumentException ex) { return Results.BadRequest(new { error = ex.Message }); }
            try
            {
                string? protectedTok = !string.IsNullOrWhiteSpace(input.Token) ? vaults.RepositoryTokens.Protect(dto.Id, input.Token.Trim()) : null;
                dto = dto with { HasToken = protectedTok is not null || input.CredentialId.HasValue };
                var saved = store.SaveRepository(dto, protectedTok, false, create: true);
                return Results.Created($"/api/v1/repositories/{dto.Id}", saved);
            }
            catch (InvalidOperationException ex) { return Results.Conflict(new { error = ex.Message }); }
        });

        compat.MapPut("/repositories/{id:guid}", (Guid id, RepositoryInputDto input, ControlCenterStore store, FactoryVaultRegistry vaults) =>
        {
            var existing = store.GetRepository(id);
            if (existing is null) return Results.NotFound();
            RepositoryConfigDto dto;
            var requestedMode = string.IsNullOrWhiteSpace(input.AccessMode) ? "public" : input.AccessMode.Trim().ToLowerInvariant();
            var keepExistingAuth = !input.ClearToken &&
                (existing.Config.HasToken || string.Equals(existing.Config.AccessMode, requestedMode, StringComparison.OrdinalIgnoreCase));
            try { dto = RepositoryValidation.Read(id, input, allowUnchangedExistingAuth: keepExistingAuth); }
            catch (ArgumentException ex) { return Results.BadRequest(new { error = ex.Message }); }
            string? protectedTok = !string.IsNullOrWhiteSpace(input.Token) ? vaults.RepositoryTokens.Protect(id, input.Token.Trim()) : null;
            dto = dto with { HasToken = !input.ClearToken && (protectedTok is not null || input.CredentialId.HasValue || existing.Config.HasToken) };
            var saved = store.SaveRepository(dto, protectedTok, input.ClearToken, create: false);
            return saved is null ? Results.NotFound() : Results.Ok(saved);
        });

        compat.MapPost("/repositories/{id:guid}/verify", async (Guid id, ControlCenterStore store, GitHubClientService github, FactoryVaultRegistry vaults, CancellationToken ct) =>
        {
            var repo = store.GetRepository(id);
            if (repo is null) return Results.NotFound();
            var token = ResolveRepoToken(store, vaults, repo);
            var (ok, status, detail) = await github.VerifyRepository(repo.Config.Url, repo.Config.DefaultBranch, repo.Config.AccessMode, token, ct);
            store.UpdateRepositoryPermission(id, status, detail, Guid.NewGuid().ToString("N")[..12], ok, detail);
            return Results.Ok(new { success = ok, permissionStatus = status, detail });
        });

        compat.MapDelete("/repositories/{id:guid}", (Guid id, ControlCenterStore store) =>
            store.RemoveRepository(id) ? Results.NoContent() : Results.NotFound());

        // =====================================================================
        // 5. Runner Pool Worker Compatibility Routes
        // =====================================================================
        compat.MapGet("/pool/workers", (ControlCenterStore store) => Results.Ok(store.ListWorkerPoolEntries()));

        compat.MapPost("/workers/{id:guid}/pause", (Guid id, string? reason, ControlCenterStore store) =>
        {
            store.PauseWorker(id, string.IsNullOrWhiteSpace(reason) ? "Manually paused by administrator." : reason.Trim());
            return Results.Ok(new { paused = true });
        });

        compat.MapPost("/workers/{id:guid}/resume", (Guid id, ControlCenterStore store, ExecutionOrchestratorService orch) =>
        {
            var ok = store.ResumeWorker(id);
            if (!ok) return Results.NotFound();
            orch.WakeUp();
            return Results.Ok(new { resumed = true });
        });

        compat.MapGet("/workers/{id:guid}/ai", (Guid id, ControlCenterStore store) => Results.Ok(store.GetWorkerAi(id)));

        compat.MapPut("/workers/{id:guid}/ai", (Guid id, UpdateAiSelectionInput input, ControlCenterStore store, ExecutionOrchestratorService orch) =>
        {
            var sel = new WorkerAiSelection(input.Provider.Trim().ToLowerInvariant(), input.Model, input.Effort);
            if (!WorkerAiProbeService.Valid(sel))
                return Results.BadRequest(new { error = "Invalid provider or model selection." });
            store.SaveWorkerAi(id, new WorkerAiConfiguration(sel), null);
            orch.RequestWorkerAiRefresh(id);
            return Results.Ok(store.GetWorkerAi(id));
        });

        compat.MapPost("/workers/{id:guid}/ai/refresh", (Guid id, ControlCenterStore store, ExecutionOrchestratorService orch) =>
        {
            if (store.GetWorker(id) is null) return Results.NotFound();
            orch.RequestWorkerAiRefresh(id);
            return Results.Accepted($"/api/v1/workers/{id}/ai", new { requested = true });
        });

        // =====================================================================
        // 6. V2 Control Center: Projects, Pool, Smart Scheduler & Queue
        // =====================================================================
        v2.MapGet("/projects", (ControlCenterStore store) =>
        {
            var projects = store.ListRepositories();
            var assignments = store.GetWorkerProjectAssignments();
            var pool = store.ListWorkerPoolEntries().ToDictionary(w => w.WorkerId);
            return Results.Ok(projects.Select(p => new
            {
                project = p,
                assignedWorkers = assignments
                    .Where(kv => kv.Value.Contains(p.Id) && pool.ContainsKey(kv.Key))
                    .Select(kv => new { workerId = kv.Key, displayName = pool[kv.Key].DisplayName })
                    .ToArray()
            }));
        });

        v2.MapGet("/pool", async (FactoryCentralDbContext db, ControlCenterStore store, SmartScheduler scheduler, IConfiguration config, CancellationToken ct) =>
        {
            var pool = store.ListWorkerPoolEntries();
            var assignments = store.GetWorkerProjectAssignments();
            var managedMap = await db.Workers.AsNoTracking()
                .Where(w => !w.IsDeleted)
                .ToDictionaryAsync(w => w.Id, ct);
            var activeExecs = store.ListExecutions(200, 0).Items
                .Where(e => e.WorkerId.HasValue && e.Status is "Preparing" or "Coding" or "Verifying" or "Delivering")
                .GroupBy(e => e.WorkerId!.Value)
                .ToDictionary(g => g.Key, g => g.First());
            var eligibilityMap = await scheduler.EvaluatePoolEligibilityAsync(ct);
            var dashboard = await scheduler.GetDashboardSummaryAsync(config, ct);

            return Results.Ok(pool.Select(p =>
            {
                var ai = store.GetWorkerAi(p.WorkerId);
                activeExecs.TryGetValue(p.WorkerId, out var activeExec);
                assignments.TryGetValue(p.WorkerId, out var projIds);
                managedMap.TryGetValue(p.WorkerId, out var mw);
                var runtimeState = mw is not null ? mw.RuntimeState.ToString() : "External";
                var authState = mw is not null
                    ? mw.AuthState.ToString()
                    : (ai.Observation?.Authentication ?? "Unknown");
                eligibilityMap.TryGetValue(p.WorkerId, out var eligibility);
                dashboard.WorkerIdleReasons.TryGetValue(p.WorkerId, out var idleDiag);

                return new
                {
                    worker = p,
                    projectIds = projIds ?? [],
                    runtimeState,
                    authState,
                    dispatchReady = eligibility?.DispatchReady ?? false,
                    schedulingState = eligibility?.SchedulingState ?? (!p.SchedulingEnabled ? "Disabled" : p.IsDraining ? "Draining" : p.IsPaused ? "Paused" : "Enabled"),
                    eligibilityState = eligibility?.EligibilityState ?? "Unknown",
                    eligibilityReason = eligibility?.Reason ?? "Pending evaluation",
                    hasCapacity = eligibility?.HasCapacity ?? false,
                    idleCategory = activeExec is not null ? null : (idleDiag?.Category ?? "No eligible task"),
                    idleReason = activeExec is not null ? null : (idleDiag?.Reason ?? "No eligible task"),
                    aiSelection = ai.Selection,
                    aiObservation = ai.Observation,
                    activeExecution = activeExec is null ? null : new { activeExec.ExecutionId, activeExec.IssueKey, activeExec.Status, activeExec.Stage }
                };
            }));
        });

        v2.MapPost("/pool/register-managed/{workerId:guid}", async (
            Guid workerId,
            FactoryCentralDbContext db,
            WorkerConnectionService connSvc,
            ManagedSshKeyService sshKeys,
            FactoryVaultRegistry vaults,
            ControlCenterStore store,
            ExecutionOrchestratorService orch,
            CancellationToken ct) =>
        {
            var w = await db.Workers.AsNoTracking().FirstOrDefaultAsync(x => x.Id == workerId && !x.IsDeleted, ct);
            if (w is null) return Results.NotFound(new { error = "Managed worker not found." });

            var conn = await connSvc.GetConnectionAsync(workerId, ct);
            var plainKey = sshKeys.UnprotectPrivateKey(w.ManagedSshPrivateKeyProtected);
            if (string.IsNullOrWhiteSpace(plainKey))
                return Results.Conflict(new { error = "Managed SSH private key is not available yet. Start or recreate the worker first." });

            var vaultKey = vaults.WorkerSshKeys.Protect(w.Id, plainKey);
            var inContainer = string.Equals(Environment.GetEnvironmentVariable("DOTNET_RUNNING_IN_CONTAINER"), "true", StringComparison.OrdinalIgnoreCase);
            var useHostLoopback = !inContainer && conn.SshHostPort.HasValue;
            var host = useHostLoopback
                ? (string.IsNullOrWhiteSpace(conn.HostBindAddress) || conn.HostBindAddress == "0.0.0.0" ? "127.0.0.1" : conn.HostBindAddress)
                : (!string.IsNullOrWhiteSpace(conn.NetworkAlias) ? conn.NetworkAlias : conn.ContainerName);
            var port = useHostLoopback ? conn.SshHostPort!.Value : conn.SshInternalPort;
            var dto = new WorkerConfigDto(w.Id, w.DisplayName, host, port, conn.NetworkName, conn.SshUsername, w.LogicalWorkspacePath, conn.HostFingerprint ?? "");
            var row = store.SaveWorkerToPool(dto, vaultKey, isManagedWorker: true, resetPauseOnKey: true);
            store.SaveWorkerAi(w.Id, new WorkerAiConfiguration(new WorkerAiSelection(w.Provider)), null);
            orch.RequestWorkerAiRefresh(w.Id);
            orch.WakeUp();
            return Results.Ok(row);
        });

        v2.MapPost("/pool/external", (WorkerConfigDto config, string? privateKey, ControlCenterStore store, FactoryVaultRegistry vaults, ExecutionOrchestratorService orch) =>
        {
            var id = config.Id == Guid.Empty ? Guid.NewGuid() : config.Id;
            var fixedConfig = config with { Id = id };
            var protectedKey = string.IsNullOrWhiteSpace(privateKey) ? null : vaults.WorkerSshKeys.Protect(id, privateKey);
            var saved = store.SaveWorkerToPool(fixedConfig, protectedKey, isManagedWorker: false);
            orch.WakeUp();
            return Results.Created($"/api/v2/pool/{id}", saved);
        });

        v2.MapPatch("/pool/{workerId:guid}", (Guid workerId, ConfigurePoolWorkerInput input, ControlCenterStore store, ExecutionOrchestratorService orch) =>
        {
            var ok = store.ConfigurePoolWorker(workerId, input.SchedulingEnabled, input.IsDraining, input.Priority, input.SupportedModels, input.AiAccountId, input.ProjectIds);
            if (!ok) return Results.NotFound();
            if (input.IsPaused == true) store.PauseWorker(workerId, input.PausedReason ?? "Paused via Control Center");
            else if (input.IsPaused == false) store.ResumeWorker(workerId);
            orch.WakeUp();
            return Results.Ok(store.GetWorkerPoolEntry(workerId));
        });

        v2.MapDelete("/pool/{workerId:guid}", (Guid workerId, ControlCenterStore store) =>
        {
            var removed = store.RemoveWorkerFromPool(workerId);
            return removed ? Results.NoContent() : Results.Conflict(new { error = "Worker not in pool or has active executions." });
        });

        v2.MapGet("/deliveries", (Guid? projectId, string? issueKey, ControlCenterStore store) =>
            Results.Ok(store.ListPrDeliveryLifecycles(projectId, issueKey)));

        v2.MapGet("/queue", async (ControlCenterStore store, SmartScheduler scheduler, IConfiguration config, CancellationToken ct) =>
        {
            var (items, stats) = store.ListExecutions(200, 0);
            var lifecycle = store.GetQueueLifecycleMetadata();
            var dashboard = await scheduler.GetDashboardSummaryAsync(config, ct);
            var diagnostics = new Dictionary<string, object?>();
            foreach (var job in items.Where(e => e.Status == "Queued").Take(50))
            {
                var diag = await scheduler.BuildQueueDiagnosticAsync(job, ct);
                diagnostics[job.ExecutionId] = new
                {
                    state = diag.State,
                    dispatchable = diag.Dispatchable,
                    selectedWorker = diag.SelectedWorker,
                    reason = diag.Reason,
                    rootBlockingIssue = diag.RootBlockingIssue,
                    requirementVersion = diag.RequirementVersion,
                    baselineClassification = diag.BaselineClassification,
                    recoveryActionReason = diag.RecoveryActionReason,
                    candidates = diag.Candidates
                };
            }
            return Results.Ok(new
            {
                items,
                stats,
                dispatchPaused = store.GetDispatchPaused(),
                dashboard = new
                {
                    totalWorkers = dashboard.TotalWorkers,
                    eligibleWorkers = dashboard.EligibleWorkers,
                    busyWorkers = dashboard.BusyWorkers,
                    idleEligibleWorkers = dashboard.IdleEligibleWorkers,
                    unavailableWorkers = dashboard.UnavailableWorkers,
                    runnableTasks = dashboard.RunnableTasks,
                    dependencyBlockedTasks = dashboard.DependencyBlockedTasks,
                    effectiveConcurrencyLimit = dashboard.EffectiveConcurrencyLimit,
                    configuredConcurrencyLimit = dashboard.ConfiguredConcurrencyLimit,
                    concurrencyMode = dashboard.ConcurrencyMode,
                    workerUtilizationPercent = dashboard.WorkerUtilizationPercent
                },
                schedulerDiagnostics = diagnostics,
                reviewVerdicts = lifecycle.ReviewVerdicts,
                deliveryStatuses = lifecycle.DeliveryStatuses
            });
        });

        // =====================================================================
        // 7. V2 AI Accounts & Usage/Quota Telemetry
        // =====================================================================
        v2.MapGet("/ai-accounts", async (AiAccountService svc, CancellationToken ct) =>
            Results.Ok(await svc.ListAccountsAsync(ct)));

        v2.MapGet("/ai-accounts/{id:guid}", async (Guid id, AiAccountService svc, CancellationToken ct) =>
        {
            var detail = await svc.GetAccountAsync(id, ct);
            return detail is null ? Results.NotFound() : Results.Ok(detail);
        });

        v2.MapPost("/ai-accounts", async (AiAccountUpsertInput input, AiAccountService svc, CancellationToken ct) =>
        {
            try
            {
                var created = await svc.UpsertAccountAsync(null, input, ct);
                return Results.Created($"/api/v2/ai-accounts/{created.Id}", created);
            }
            catch (ArgumentException ex) { return Results.BadRequest(new { error = ex.Message }); }
            catch (DbUpdateException) { return Results.Conflict(new { error = "An AI account with this display name already exists." }); }
        });

        v2.MapPut("/ai-accounts/{id:guid}", async (Guid id, AiAccountUpsertInput input, AiAccountService svc, CancellationToken ct) =>
        {
            try { return Results.Ok(await svc.UpsertAccountAsync(id, input, ct)); }
            catch (ArgumentException ex) { return Results.BadRequest(new { error = ex.Message }); }
        });

        v2.MapDelete("/ai-accounts/{id:guid}", async (Guid id, AiAccountService svc, CancellationToken ct) =>
            await svc.DeleteAccountAsync(id, ct) ? Results.NoContent() : Results.NotFound());

        v2.MapPost("/ai-accounts/{id:guid}/workers", async (Guid id, LinkAccountWorkerInput input, AiAccountService svc, CancellationToken ct) =>
        {
            try
            {
                var updated = await svc.LinkWorkerAsync(id, input.WorkerId, input.IsPrimary, ct);
                return updated is null ? Results.NotFound() : Results.Ok(updated);
            }
            catch (InvalidOperationException ex) { return Results.BadRequest(new { error = ex.Message }); }
        });

        v2.MapDelete("/ai-accounts/{id:guid}/workers/{workerId:guid}", async (Guid id, Guid workerId, AiAccountService svc, CancellationToken ct) =>
            await svc.UnlinkWorkerAsync(id, workerId, ct) ? Results.NoContent() : Results.NotFound());

        v2.MapPost("/ai-accounts/{id:guid}/verify", async (Guid id, Guid? workerId, AiAccountService svc, CancellationToken ct) =>
        {
            try
            {
                var res = await svc.VerifyAccountViaWorkerAsync(id, workerId, ct);
                return res is null ? Results.NotFound() : Results.Ok(res);
            }
            catch (InvalidOperationException ex) { return Results.BadRequest(new { error = ex.Message }); }
        });

        v2.MapPost("/ai-accounts/{id:guid}/cooldown/clear", async (Guid id, AiAccountService svc, ExecutionOrchestratorService orch, CancellationToken ct) =>
        {
            var res = await svc.ClearCooldownAsync(id, ct);
            if (res is null) return Results.NotFound();
            orch.WakeUp();
            return Results.Ok(res);
        });

        v2.MapPost("/ai-accounts/{id:guid}/cooldown", async (Guid id, SetAccountCooldownInput input, AiAccountService svc, CancellationToken ct) =>
        {
            var res = await svc.SetCooldownAsync(id, input.Minutes, input.Reason, ct);
            return res is null ? Results.NotFound() : Results.Ok(res);
        });

        v2.MapGet("/quota/overview", async (AiAccountService svc, CancellationToken ct) =>
            Results.Ok(await svc.GetQuotaOverviewAsync(ct)));

        v2.MapPost("/jira/poll", async (string? projectKey, JiraTaskPollingService poller, CancellationToken ct) =>
            Results.Ok(await poller.PollNowAsync(projectKey, ct)));

        v2.MapPost("/pr-automation/run", async (string? issueKey, PrLifecycleAutomationService automation, CancellationToken ct) =>
            Results.Ok(await automation.RunOnceAsync(issueKey, ct)));

        // Quality Gates, Structured Review Findings, Visual QA & Engineering Feedback
        v2.MapGet("/quality-gates/overview", async (FactoryCentralDbContext db, ControlCenterStore store, CancellationToken ct) =>
        {
            var deliveries = store.ListPrDeliveryLifecycles();
            var stageCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase)
            {
                [FactoryCentral.Domain.Execution.PipelineStages.Coding] = 0,
                [FactoryCentral.Domain.Execution.PipelineStages.BuildVerification] = 0,
                [FactoryCentral.Domain.Execution.PipelineStages.FunctionalQa] = 0,
                [FactoryCentral.Domain.Execution.PipelineStages.VisualQa] = 0,
                [FactoryCentral.Domain.Execution.PipelineStages.Fixing] = 0,
                [FactoryCentral.Domain.Execution.PipelineStages.ReadyForMerge] = 0,
                [FactoryCentral.Domain.Execution.PipelineStages.DeployedAndVerified] = 0,
                [FactoryCentral.Domain.Execution.PipelineStages.Blocked] = 0
            };
            foreach (var d in deliveries)
            {
                var st = d.PipelineStage ?? FactoryCentral.Domain.Execution.PipelineStages.BuildVerification;
                stageCounts[st] = stageCounts.TryGetValue(st, out var cur) ? cur + 1 : 1;
            }

            var recentGates = await db.QualityGateRuns.AsNoTracking()
                .OrderByDescending(g => g.CreatedAtUtc)
                .Take(25)
                .ToListAsync(ct);
            var recentVisualQa = await db.VisualQaRuns.AsNoTracking()
                .OrderByDescending(v => v.CreatedAtUtc)
                .Take(20)
                .ToListAsync(ct);
            var feedback = store.ListEngineeringFeedback(limit: 20);
            return Results.Ok(new { stageCounts, recentGates, recentVisualQa, feedback });
        });

        v2.MapGet("/quality-gates/tasks/{issueKey}", (string issueKey, ControlCenterStore store) =>
        {
            var key = issueKey.Trim().ToUpperInvariant();
            var deliveries = store.ListPrDeliveryLifecycles(issueKey: key);
            var delivery = deliveries.FirstOrDefault();
            var task = store.GetTaskByIssueKey(key);
            var taskId = delivery?.TaskId ?? task?.Task.Id ?? "";
            var gates = store.ListQualityGateRuns(taskId: string.IsNullOrWhiteSpace(taskId) ? null : taskId, issueKey: key, limit: 25);
            var findings = store.ListReviewFindings(taskId: string.IsNullOrWhiteSpace(taskId) ? null : taskId, issueKey: key);
            var visualQaRuns = store.ListVisualQaRuns(taskId: string.IsNullOrWhiteSpace(taskId) ? null : taskId, issueKey: key, limit: 15);
            var feedback = store.ListEngineeringFeedback(delivery?.RepositoryId, key, limit: 15);
            var design = store.GetApprovedDesignArtifactByIssueKey(key);
            return Results.Ok(new
            {
                issueKey = key,
                taskId,
                pipelineStage = delivery?.PipelineStage ?? task?.Task.ProcessingStatus ?? "Coding",
                retryCount = delivery?.RetryCount ?? 0,
                maxRetryLimit = delivery?.MaxRetryLimit ?? 4,
                blockedReason = delivery?.BlockedReason,
                latestGateRun = gates.FirstOrDefault(),
                gateHistory = gates,
                reviewFindings = findings,
                latestVisualQa = visualQaRuns.FirstOrDefault(),
                visualQaHistory = visualQaRuns,
                engineeringFeedback = feedback,
                designArtifact = design is null ? null : new
                {
                    design.Id,
                    design.RequirementId,
                    design.RequirementVersion,
                    design.PayloadHash,
                    design.ProjectId,
                    design.TargetId,
                    design.ArtifactSource,
                    design.IsUiProject,
                    design.UiFrameworkHint,
                    design.AppArchetype,
                    design.BrandName,
                    design.DesignVersion,
                    design.ManifestPath,
                    design.ManifestSha256,
                    design.ArtifactBundleSha256,
                    design.AssetCount,
                    design.TotalAssetBytes,
                    design.HasImageAssets,
                    design.HasHtmlPrototype,
                    design.DesignSpecSha256,
                    design.ReferenceHtmlSha256,
                    design.DesignIntentJson,
                    design.ComponentSpecsJson,
                    design.AcceptanceCriteriaJson,
                    design.RoutesJson,
                    design.ManifestJson,
                    assets = store.ListDesignArtifactAssets(design.Id).Select(a => new
                    {
                        a.Id,
                        a.ScreenId,
                        a.AssetId,
                        a.Role,
                        a.RepoPath,
                        a.MediaType,
                        a.SizeBytes,
                        a.Viewport,
                        a.Width,
                        a.Height,
                        a.Theme,
                        a.State,
                        a.Sha256,
                        a.ImmutableBlobUrl,
                        url = $"/api/v2/quality-gates/design-artifacts/{Uri.EscapeDataString(design.Id)}/assets/{Uri.EscapeDataString(a.AssetId)}"
                    }),
                    design.CreatedAtUtc,
                    previewUrl = $"/api/v2/quality-gates/design-artifacts/{Uri.EscapeDataString(design.Id)}/reference"
                }
            });
        });

        v2.MapGet("/quality-gates/design-artifacts/{artifactId}", async (string artifactId, FactoryCentralDbContext db, CancellationToken ct) =>
        {
            var art = await db.ApprovedDesignArtifacts.AsNoTracking().FirstOrDefaultAsync(a => a.Id == artifactId, ct);
            if (art is null) return Results.NotFound();
            var assets = await db.DesignArtifactAssets.AsNoTracking()
                .Where(a => a.ArtifactId == artifactId)
                .OrderBy(a => a.ScreenId)
                .ThenBy(a => a.AssetId)
                .ToListAsync(ct);
            return Results.Ok(new { artifact = art, assets });
        });

        v2.MapGet("/quality-gates/design-artifacts/{artifactId}/reference", async (string artifactId, FactoryCentralDbContext db, CancellationToken ct) =>
        {
            var art = await db.ApprovedDesignArtifacts.AsNoTracking().FirstOrDefaultAsync(a => a.Id == artifactId, ct);
            if (art is null || string.IsNullOrWhiteSpace(art.ReferenceHtml))
                return Results.NotFound();
            return Results.Content(art.ReferenceHtml, "text/html; charset=utf-8");
        });

        v2.MapGet("/quality-gates/design-artifacts/{artifactId}/assets/{assetId}", async (
            string artifactId, string assetId, FactoryCentralDbContext db, IConfiguration config, CancellationToken ct) =>
        {
            var asset = await db.DesignArtifactAssets.AsNoTracking()
                .FirstOrDefaultAsync(a => a.ArtifactId == artifactId && a.AssetId == assetId, ct);
            if (asset is null) return Results.NotFound();
            var bytes = FactoryCentral.Infrastructure.Execution.DesignArtifactBlobStore.TryReadVerifiedBlob(config, asset.Sha256, out var err);
            if (err is not null)
                return Results.UnprocessableEntity(new { errorCode = FactoryCentral.Infrastructure.Execution.DesignArtifactErrorCodes.HashMismatch, error = err });
            if (bytes is null)
                return Results.NotFound(new { error = "Asset blob not present on host." });
            return Results.File(bytes, asset.MediaType, enableRangeProcessing: false);
        });

        v2.MapGet("/quality-gates/visual-qa/{runId}/screenshot/{fileName}", async (
            string runId, string fileName, FactoryCentralDbContext db, CancellationToken ct) =>
        {
            var run = await db.VisualQaRuns.AsNoTracking().FirstOrDefaultAsync(v => v.Id == runId, ct);
            if (run is null || string.IsNullOrWhiteSpace(run.ArtifactDir)) return Results.NotFound();
            if (!FactoryCentral.Infrastructure.Execution.DesignArtifactSecurityValidator.ValidateStagingContainment(run.ArtifactDir, fileName, out var fullPath))
                return Results.BadRequest(new { error = "Unsafe screenshot filename." });
            if (!File.Exists(fullPath)) return Results.NotFound();
            var info = new FileInfo(fullPath);
            if (info.LinkTarget is not null) return Results.BadRequest(new { error = "Symlink forbidden." });
            return Results.File(await File.ReadAllBytesAsync(fullPath, ct), "image/png");
        });

        v2.MapPost("/quality-gates/tasks/{issueKey}/evaluate", async (string issueKey, string? phase,
            ControlCenterStore store, ExecutionOrchestratorService? _, QualityGateEvaluatorService gates, CancellationToken ct) =>
        {
            var key = issueKey.Trim().ToUpperInvariant();
            var del = store.ListPrDeliveryLifecycles(issueKey: key).FirstOrDefault();
            var taskId = del?.TaskId ?? store.GetTaskByIssueKey(key)?.Task.Id;
            if (string.IsNullOrWhiteSpace(taskId))
                return Results.NotFound(new { error = $"Task {key} not found." });
            var res = await gates.EvaluateTaskAsync(taskId, phase ?? "pre_merge", ct);
            return res is null ? Results.NotFound(new { error = $"No delivery record found for {key}." }) : Results.Ok(res);
        });

        v2.MapPost("/quality-gates/tasks/{issueKey}/visual-qa", async (string issueKey,
            ControlCenterStore store, GitHubClientService github, FactoryVaultRegistry vaults, VisualQaService visualQa, CancellationToken ct) =>
        {
            var key = issueKey.Trim().ToUpperInvariant();
            var del = store.ListPrDeliveryLifecycles(issueKey: key).FirstOrDefault();
            if (del is null)
                return Results.NotFound(new { error = $"Open/merged PR delivery for {key} not found." });
            var repo = store.GetRepository(del.RepositoryId);
            var token = repo is null ? null : ResolveRepoToken(store, vaults, repo);
            var prInfo = repo is null || string.IsNullOrWhiteSpace(token)
                ? null
                : await github.GetPullRequestConflictInfo(repo.Config.Url, del.PrNumber, token, ct);
            var run = await visualQa.RunForDeliveryAsync(
                del.TaskId,
                prInfo?.HeadSha ?? del.RemoteCommitSha,
                prInfo?.BaseSha ?? "",
                ct);
            return Results.Ok(run);
        });

        v2.MapPost("/quality-gates/tasks/{issueKey}/reopen", (string issueKey, ReopenTaskInput input,
            ControlCenterStore store, ExecutionOrchestratorService orchestrator) =>
        {
            var reason = string.IsNullOrWhiteSpace(input.Reason) ? "Reopened for quality/visual remediation." : input.Reason.Trim();
            var res = store.ReopenExistingTaskForCorrectiveWork(issueKey, reason);
            if (!res.Found) return Results.NotFound(new { error = res.Message });
            if (res.Reopened) orchestrator.WakeUp();
            return Results.Ok(new { res.Reopened, res.Message, execution = res.Execution });
        });

        v2.MapGet("/quality-gates/artifacts/{runId}/{fileName}", (string runId, string fileName, ControlCenterStore store) =>
        {
            if (string.IsNullOrWhiteSpace(runId) || string.IsNullOrWhiteSpace(fileName) ||
                !System.Text.RegularExpressions.Regex.IsMatch(fileName, @"^[a-zA-Z0-9_.-]+\.(png|json)$"))
                return Results.BadRequest(new { error = "Invalid artifact name." });

            var run = store.ListVisualQaRuns(limit: 200).FirstOrDefault(r => r.Id == runId);
            if (run is null || string.IsNullOrWhiteSpace(run.ArtifactDir) || !Directory.Exists(run.ArtifactDir))
                return Results.NotFound();

            var root = Path.GetFullPath(run.ArtifactDir) + Path.DirectorySeparatorChar;
            var fullPath = Path.GetFullPath(Path.Combine(run.ArtifactDir, fileName));
            if (!fullPath.StartsWith(root, StringComparison.OrdinalIgnoreCase) || !File.Exists(fullPath))
                return Results.NotFound();

            var contentType = fileName.EndsWith(".png", StringComparison.OrdinalIgnoreCase)
                ? "image/png"
                : "application/json";
            return Results.File(fullPath, contentType);
        });

        v2.MapGet("/engineering-feedback", (Guid? repositoryId, string? issueKey, int? limit, ControlCenterStore store) =>
            Results.Ok(store.ListEngineeringFeedback(repositoryId, issueKey, Math.Clamp(limit ?? 30, 1, 100))));
    }

    public sealed record ReopenTaskInput(string? Reason = null);

    private static string? ResolveRepoToken(ControlCenterStore store, FactoryVaultRegistry vaults, StoredRepositoryRef repo)
    {
        if (repo.Config.CredentialId.HasValue)
        {
            var cred = store.GetCredential(repo.Config.CredentialId.Value);
            if (cred is not null && !string.IsNullOrWhiteSpace(cred.ProtectedToken))
                return vaults.GitHubCredentials.UnprotectString(cred.Id, cred.ProtectedToken);
        }
        if (!string.IsNullOrWhiteSpace(repo.ProtectedToken))
            return vaults.RepositoryTokens.UnprotectString(repo.Config.Id, repo.ProtectedToken);
        return null;
    }

    private static bool HasJiraLabel(string? json, string targetLabel)
    {
        if (string.IsNullOrWhiteSpace(json)) return false;
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind == JsonValueKind.Array)
            {
                return doc.RootElement.EnumerateArray()
                    .Any(e => string.Equals(e.GetString(), targetLabel, StringComparison.OrdinalIgnoreCase));
            }
            if (doc.RootElement.ValueKind == JsonValueKind.Object &&
                doc.RootElement.TryGetProperty("labels", out var lbl) &&
                lbl.ValueKind == JsonValueKind.Array)
            {
                return lbl.EnumerateArray()
                    .Any(e => string.Equals(e.GetString(), targetLabel, StringComparison.OrdinalIgnoreCase));
            }
        }
        catch { }
        return false;
    }
}
