using System.Security.Claims;
using System.Text.Json;
using FactoryCentral.Api.Auth;
using FactoryCentral.Application.Contracts;
using FactoryCentral.Domain.System;
using FactoryCentral.Domain.Workers;
using FactoryCentral.Infrastructure.AiAccounts;
using FactoryCentral.Infrastructure.ControlCenter;
using FactoryCentral.Infrastructure.Deployment;
using FactoryCentral.Infrastructure.Execution;
using FactoryCentral.Infrastructure.Jira;
using FactoryCentral.Infrastructure.Monitoring;
using FactoryCentral.Infrastructure.Persistence;
using FactoryCentral.Infrastructure.Requirements;
using Microsoft.AspNetCore.Authentication;
using Microsoft.EntityFrameworkCore;

namespace FactoryCentral.Api.Endpoints;

public sealed record LoginInput(string Username, string Password);
public sealed record SetupAdminInput(string Username, string Password);
public sealed record UpdateGeneralSettingsInput(
    bool? DispatchPaused,
    int? MaxConcurrency,
    int? DefaultTaskTimeoutSeconds = null,
    bool? AutoSyncApprovedRequirements = null,
    bool? AutoMarkReadyForAi = null,
    string? ConcurrencyMode = null,
    bool? AutoApproveDeployments = null);
public sealed record SaveJiraIntegrationInput(string BaseUrl, string? CloudId, string Email, string? ApiToken);

public static class SessionAndSystemEndpoints
{
    public static void MapSessionAndSystemEndpoints(this IEndpointRouteBuilder app)
    {
        // Health checks (public)
        app.MapGet("/health/live", () => Results.Ok(new { status = "live", service = "factory-central", utc = DateTimeOffset.UtcNow }));

        app.MapGet("/health/ready", async (FactoryCentralDbContext db, CancellationToken ct) =>
        {
            var canConnect = await db.Database.CanConnectAsync(ct);
            return canConnect
                ? Results.Ok(new { status = "ready", database = "connected", utc = DateTimeOffset.UtcNow })
                : Results.StatusCode(503);
        });

        app.MapGet("/api/v1/health", async (ControlCenterStore store, CancellationToken ct) =>
        {
            var ok = await store.CheckHealthAsync(ct);
            return Results.Ok(new { ok, status = ok ? "ready" : "degraded" });
        });

        // Session endpoints
        app.MapGet("/api/v1/session", async (HttpContext ctx, FactoryCentralDbContext db, CancellationToken ct) =>
        {
            var adminConfigured = await db.Admins.AnyAsync(ct);
            var authenticated = ctx.User.Identity?.IsAuthenticated == true;
            if (authenticated)
                CsrfHelper.IssueXsrfCookie(ctx);

            return Results.Ok(new
            {
                authenticated,
                setupRequired = !adminConfigured,
                username = authenticated ? ctx.User.Identity?.Name : null
            });
        });

        app.MapPost("/api/v1/session/setup", async (
            SetupAdminInput input,
            HttpContext ctx,
            FactoryCentralDbContext db,
            AdminAccountManager mgr,
            CancellationToken ct) =>
        {
            if (await db.Admins.AnyAsync(ct))
                return Results.Conflict(new { error = "Admin account already exists. Use login." });

            if (string.IsNullOrWhiteSpace(input.Username) || string.IsNullOrWhiteSpace(input.Password) || input.Password.Length < 8)
                return Results.BadRequest(new { error = "Username and password (>= 8 chars) are required." });

            var admin = new AdminUser { Username = input.Username.Trim() };
            admin.PasswordHash = mgr.HashPassword(admin, input.Password);
            db.Admins.Add(admin);
            db.Activity.Add(new ActivityLog { Kind = "admin_setup", Message = $"Initialized admin '{admin.Username}'." });
            await db.SaveChangesAsync(ct);

            await SignInAdminAsync(ctx, admin.Username);
            return Results.Ok(new { authenticated = true, username = admin.Username });
        });

        app.MapPost("/api/v1/session/login", async (
            LoginInput input,
            HttpContext ctx,
            FactoryCentralDbContext db,
            AdminAccountManager mgr,
            CancellationToken ct) =>
        {
            var username = (input?.Username ?? string.Empty).Trim();
            var password = input?.Password ?? string.Empty;
            if (string.IsNullOrEmpty(username) || string.IsNullOrEmpty(password))
                return Results.BadRequest(new { error = "Username and password are required." });

            var admin = await db.Admins.OrderBy(a => a.Id).FirstOrDefaultAsync(a => a.Username == username, ct);
            if (admin is null || !mgr.VerifyPassword(admin, password))
                return Results.Unauthorized();

            await SignInAdminAsync(ctx, admin.Username);
            return Results.Ok(new { authenticated = true, username = admin.Username });
        });

        app.MapPost("/api/v1/session/logout", async (HttpContext ctx) =>
        {
            await ctx.SignOutAsync(AuthSchemes.AdminCookie);
            ctx.Response.Cookies.Delete("XSRF-TOKEN");
            return Results.Ok(new { authenticated = false });
        }).RequireAuthorization(AuthSchemes.AdminOnlyPolicy);

        // Metrics
        app.MapGet("/api/v1/metrics/host", (StatsCollector stats) =>
        {
            var sample = stats.GetHostMetrics();
            return sample is null
                ? Results.Ok(new { available = false, scope = "unknown", cpuPercent = 0.0, memoryUsedBytes = 0L, memoryTotalBytes = 0L, isStale = true })
                : Results.Ok(new
                {
                    available = true,
                    sample.Scope,
                    sample.CpuPercent,
                    sample.MemoryUsedBytes,
                    sample.MemoryTotalBytes,
                    sample.TimestampUtc,
                    sample.IsStale
                });
        }).RequireAuthorization(AuthSchemes.AdminOnlyPolicy);

        // V2 Global Overview & System Health
        app.MapGet("/api/v2/overview", async (
            FactoryCentralDbContext db,
            ControlCenterStore store,
            SmartScheduler scheduler,
            ExecutionPool executionPool,
            AiAccountService aiAccounts,
            RequirementSyncService reqSync,
            StatsCollector stats,
            IConfiguration config,
            CancellationToken ct) =>
        {
            var workers = await db.Workers.AsNoTracking().Where(w => !w.IsDeleted).ToListAsync(ct);
            var pool = store.ListWorkerPoolEntries();
            var projects = await db.Projects.AsNoTracking().ToListAsync(ct);
            var executions = await db.TaskExecutions.AsNoTracking().ToListAsync(ct);
            var accounts = await aiAccounts.ListAccountsAsync(ct);
            var reqOverview = await reqSync.GetOverviewAsync(testConnections: false, ct);
            var hostMetrics = stats.GetHostMetrics();
            var dispatchPaused = store.GetDispatchPaused();
            var recentLogs = store.ListLogs(25, 0);
            var dashboard = await scheduler.GetDashboardSummaryAsync(config, ct);
            var activeByWorker = executions
                .Where(e => e.WorkerId.HasValue && e.Status is "Preparing" or "Coding" or "Verifying" or "Delivering" or "preparing" or "running" or "agent_coding" or "delivering" or "ai_reviewing")
                .GroupBy(e => e.WorkerId!.Value)
                .ToDictionary(g => g.Key, g => g.First());

            var workerStatuses = pool.Select(p =>
            {
                activeByWorker.TryGetValue(p.WorkerId, out var activeExec);
                var isPoolBusy = executionPool.IsWorkerBusy(p.WorkerId);
                var isBusy = activeExec is not null || isPoolBusy;
                dashboard.WorkerIdleReasons.TryGetValue(p.WorkerId, out var idleDiag);
                var status = isBusy ? "Busy"
                    : (idleDiag?.Category is "Authentication required" or "Quota cooldown" or "Interactive terminal active" or "Account concurrency limit" or "Paused" or "Draining" or "Disabled" or "SSH Offline" or "SSH Key Missing" || (idleDiag?.Category?.StartsWith("Runtime ") ?? false))
                        ? "Unavailable"
                        : "Idle";
                return new
                {
                    workerId = p.WorkerId,
                    displayName = p.DisplayName,
                    status,
                    activeIssueKey = activeExec?.IssueKey,
                    activeExecutionType = activeExec?.ExecutionType,
                    idleCategory = isBusy ? null : (idleDiag?.Category ?? "No eligible task"),
                    idleReason = isBusy ? null : (idleDiag?.Reason ?? "No eligible task")
                };
            }).ToArray();

            return Results.Ok(new
            {
                workers = new
                {
                    totalManaged = workers.Count,
                    total = dashboard.TotalWorkers,
                    running = workers.Count(w => w.RuntimeState == RuntimeState.Running),
                    stopped = workers.Count(w => w.RuntimeState == RuntimeState.Stopped),
                    error = workers.Count(w => w.RuntimeState == RuntimeState.Error),
                    authenticated = workers.Count(w => w.AuthState == AuthState.Authenticated),
                    authUnknown = workers.Count(w => w.AuthState != AuthState.Authenticated),
                    inPool = pool.Count,
                    eligible = dashboard.EligibleWorkers,
                    busy = dashboard.BusyWorkers,
                    free = dashboard.IdleEligibleWorkers,
                    idleEligible = dashboard.IdleEligibleWorkers,
                    unavailable = dashboard.UnavailableWorkers,
                    utilizationPercent = dashboard.WorkerUtilizationPercent,
                    pausedInPool = pool.Count(p => p.IsPaused || !p.SchedulingEnabled),
                    draining = pool.Count(p => p.IsDraining)
                },
                projects = new
                {
                    total = projects.Count,
                    enabled = projects.Count(p => p.IsExecutionEnabled)
                },
                queue = new
                {
                    dispatchPaused,
                    queued = executions.Count(e => e.Status.Equals("Queued", StringComparison.OrdinalIgnoreCase)),
                    runnable = dashboard.RunnableTasks,
                    dependencyBlocked = dashboard.DependencyBlockedTasks,
                    effectiveConcurrencyLimit = dashboard.EffectiveConcurrencyLimit,
                    configuredConcurrencyLimit = dashboard.ConfiguredConcurrencyLimit,
                    concurrencyMode = dashboard.ConcurrencyMode,
                    active = executions.Count(e => e.Status is "Preparing" or "Coding" or "Verifying" or "Delivering" or "preparing" or "running" or "agent_coding" or "delivering" or "ai_reviewing"),
                    completed = executions.Count(e => e.Status is "PR Created" or "PR Updated" or "Reviewed" or "Completed" or "completed" or "succeeded"),
                    failed = executions.Count(e => e.Status.Equals("Failed", StringComparison.OrdinalIgnoreCase)),
                    recoveryRequired = executions.Count(e => e.Status is "Recovery Required" or "recovery_required")
                },
                executionDashboard = new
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
                    workerUtilizationPercent = dashboard.WorkerUtilizationPercent,
                    workerStatuses
                },
                aiAccounts = new
                {
                    total = accounts.Count,
                    enabled = accounts.Count(a => a.IsEnabled),
                    authenticated = accounts.Count(a => a.AuthStatus == "Authenticated"),
                    inCooldown = accounts.Count(a => a.CooldownUntilUtc.HasValue && a.CooldownUntilUtc > DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()),
                    healthy = accounts.Count(a => a.IsEnabled) > 0 &&
                              accounts.Count(a => a.CooldownUntilUtc.HasValue && a.CooldownUntilUtc > DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()) == 0
                },
                requirementSync = reqOverview,
                hostMetrics,
                systemHealth = new
                {
                    database = "connected",
                    agyEnabled = config.GetValue("Factory:Agents:AgyEnabled", config.GetValue("Runner:Agents:AgyEnabled", false)),
                    codexEnabled = config.GetValue("Factory:Agents:CodexEnabled", config.GetValue("Runner:Agents:CodexEnabled", false)),
                    jiraConfigured = reqOverview.JiraConfigured,
                    runnerApiKeyConfigured = !string.IsNullOrWhiteSpace(config["Factory:ApiKey"] ?? config["Runner:ApiKey"])
                },
                recentLogs
            });
        }).RequireAuthorization(AuthSchemes.AdminOnlyPolicy);

        // Settings & Audit Logs
        app.MapGet("/api/v2/settings", async (ControlCenterStore store, SmartScheduler scheduler, JiraRestClient jira, IConfiguration config, CancellationToken ct) =>
        {
            var jiraOpts = jira.ResolveOptions();
            var hasApiKey = !string.IsNullOrWhiteSpace(config["Factory:ApiKey"] ?? config["Runner:ApiKey"]);
            var policy = store.GetAutomationPolicyState();
            var concurrency = store.GetConcurrencyPolicy(config);
            var dashboard = await scheduler.GetDashboardSummaryAsync(config, ct);

            return Results.Ok(new
            {
                general = new
                {
                    dispatchPaused = policy.DispatchPaused,
                    autoSyncApprovedRequirements = policy.AutoSyncApprovedRequirements,
                    autoMarkReadyForAi = policy.AutoMarkReadyForAi,
                    autoApproveDeployments = policy.AutoApproveDeployments,
                    automationMode = policy.AutomationMode,
                    automationModeDetail = policy.AutomationModeDetail,
                    defaultTaskTimeoutSeconds = store.GetDefaultTaskTimeoutSeconds(),
                    concurrencyMode = concurrency.Mode,
                    maxConcurrency = dashboard.EffectiveConcurrencyLimit,
                    configuredMaxConcurrency = concurrency.ConfiguredLimit,
                    effectiveConcurrencyLimit = dashboard.EffectiveConcurrencyLimit,
                    eligibleWorkers = dashboard.EligibleWorkers,
                    workerImage = config["Manager:WorkerImage"] ?? "local/awm-worker:v1",
                    agyEnabled = config.GetValue("Factory:Agents:AgyEnabled", config.GetValue("Runner:Agents:AgyEnabled", false)),
                    codexEnabled = config.GetValue("Factory:Agents:CodexEnabled", config.GetValue("Runner:Agents:CodexEnabled", false))
                },
                integrations = new
                {
                    jiraBaseUrl = jiraOpts.BaseUrl,
                    jiraCloudId = jiraOpts.CloudId ?? "",
                    jiraEmail = jiraOpts.Email,
                    jiraTokenConfigured = !string.IsNullOrWhiteSpace(jiraOpts.ApiToken),
                    jiraConfigured = JiraRestClient.IsConfigured(jiraOpts),
                    runnerApiKeyConfigured = hasApiKey
                }
            });
        }).RequireAuthorization(AuthSchemes.AdminOnlyPolicy);

        app.MapPut("/api/v2/settings/integrations/jira", async (
            SaveJiraIntegrationInput input,
            JiraRestClient jira,
            ControlCenterStore store,
            CancellationToken ct) =>
        {
            if (string.IsNullOrWhiteSpace(input.BaseUrl) || string.IsNullOrWhiteSpace(input.Email))
                return Results.BadRequest(new { error = "Jira Base URL and Service Email are required." });
            if (!Uri.TryCreate(input.BaseUrl.Trim(), UriKind.Absolute, out var uri) || uri.Scheme is not ("https" or "http"))
                return Results.BadRequest(new { error = "Jira Base URL must be a valid HTTP/HTTPS URL." });

            await jira.SaveConnectionSettingsAsync(input.BaseUrl, input.CloudId, input.Email, input.ApiToken, ct);
            store.RecordAuditLog("ui", "jira_integration_saved", $"Updated Jira connection settings for {input.BaseUrl.Trim()} ({input.Email.Trim()}).", true);
            var resolved = jira.ResolveOptions();
            return Results.Ok(new
            {
                jiraBaseUrl = resolved.BaseUrl,
                jiraCloudId = resolved.CloudId ?? "",
                jiraEmail = resolved.Email,
                jiraTokenConfigured = !string.IsNullOrWhiteSpace(resolved.ApiToken),
                jiraConfigured = JiraRestClient.IsConfigured(resolved)
            });
        }).RequireAuthorization(AuthSchemes.AdminOnlyPolicy);

        app.MapPost("/api/v2/settings/integrations/jira/test", async (
            SaveJiraIntegrationInput? input,
            JiraRestClient jira,
            CancellationToken ct) =>
        {
            JiraConnectionOptions? overrideOpts = null;
            if (input is not null && !string.IsNullOrWhiteSpace(input.BaseUrl))
            {
                var current = jira.ResolveOptions();
                overrideOpts = new JiraConnectionOptions
                {
                    BaseUrl = input.BaseUrl,
                    CloudId = input.CloudId,
                    Email = input.Email,
                    ApiToken = string.IsNullOrWhiteSpace(input.ApiToken) ? current.ApiToken : input.ApiToken
                };
            }
            var (connected, displayName, error) = await jira.TestConnectionAsync(overrideOpts, ct);
            return Results.Ok(new { connected, displayName, error });
        }).RequireAuthorization(AuthSchemes.AdminOnlyPolicy);

        app.MapPut("/api/v2/settings/general", async (
            UpdateGeneralSettingsInput input,
            ControlCenterStore store,
            SmartScheduler scheduler,
            ExecutionOrchestratorService orch,
            RequirementSyncService reqSync,
            DeploymentManager deploymentManager,
            IConfiguration config,
            IRealtimeNotifier realtime,
            CancellationToken ct) =>
        {
            var requirementPolicyChanged = false;
            if (input.DispatchPaused.HasValue)
            {
                store.SetDispatchPaused(input.DispatchPaused.Value);
                store.RecordAuditLog("ui", input.DispatchPaused.Value ? "dispatch_paused" : "dispatch_resumed",
                    input.DispatchPaused.Value ? "Execution dispatch paused by administrator." : "Execution dispatch resumed by administrator.", true);
                if (!input.DispatchPaused.Value)
                    orch.WakeUp();
            }
            if (input.AutoSyncApprovedRequirements.HasValue)
            {
                store.SetAutoSyncApprovedRequirements(input.AutoSyncApprovedRequirements.Value);
                store.RecordAuditLog("ui", input.AutoSyncApprovedRequirements.Value ? "auto_sync_enabled" : "auto_sync_disabled",
                    input.AutoSyncApprovedRequirements.Value
                        ? "Auto Sync Approved Requirements enabled by administrator (standing authorization active)."
                        : "Auto Sync Approved Requirements disabled by administrator (manual review workflow restored).",
                    true);
                requirementPolicyChanged = true;
                if (input.AutoSyncApprovedRequirements.Value)
                    reqSync.WakeUp();
            }
            if (input.AutoMarkReadyForAi.HasValue)
            {
                store.SetAutoMarkReadyForAi(input.AutoMarkReadyForAi.Value);
                store.RecordAuditLog("ui", input.AutoMarkReadyForAi.Value ? "auto_ready_for_ai_enabled" : "auto_ready_for_ai_disabled",
                    input.AutoMarkReadyForAi.Value
                        ? "Auto Mark Ready for AI enabled by administrator."
                        : "Auto Mark Ready for AI disabled by administrator (manual Ready for AI gate restored).",
                    true);
                requirementPolicyChanged = true;
            }
            if (input.AutoApproveDeployments.HasValue)
            {
                store.SetAutoApproveDeployments(input.AutoApproveDeployments.Value);
                store.RecordAuditLog("ui", input.AutoApproveDeployments.Value ? "auto_approve_deployments_enabled" : "auto_approve_deployments_disabled",
                    input.AutoApproveDeployments.Value
                        ? "Auto Approve Deployments enabled by administrator (plans deploy without manual approval)."
                        : "Auto Approve Deployments disabled by administrator (manual deployment plan approval restored).",
                    true);
                if (input.AutoApproveDeployments.Value)
                    await deploymentManager.AutoApprovePendingAsync(ct);
            }
            if (input.DefaultTaskTimeoutSeconds.HasValue)
            {
                store.SetDefaultTaskTimeoutSeconds(input.DefaultTaskTimeoutSeconds.Value);
                store.RecordAuditLog("ui", "default_task_timeout_updated",
                    $"Default worker task timeout updated to {store.GetDefaultTaskTimeoutSeconds()}s.", true);
            }
            if (!string.IsNullOrWhiteSpace(input.ConcurrencyMode) || input.MaxConcurrency.HasValue)
            {
                var updatedConc = store.SetConcurrencyPolicy(input.ConcurrencyMode, input.MaxConcurrency);
                store.RecordAuditLog("ui", "concurrency_policy_updated",
                    updatedConc.IsAuto
                        ? "Execution concurrency set to Auto (dynamically uses all eligible worker capacity)."
                        : $"Execution concurrency set to Manual (max {updatedConc.ConfiguredLimit} concurrent executions).",
                    true);
                orch.WakeUp();
            }

            var policy = store.GetAutomationPolicyState();
            var concurrency = store.GetConcurrencyPolicy(config);
            var dashboard = await scheduler.GetDashboardSummaryAsync(config, ct);
            await realtime.BroadcastAsync("settings.updated", new
            {
                policy.DispatchPaused,
                policy.AutoSyncApprovedRequirements,
                policy.AutoMarkReadyForAi,
                policy.AutoApproveDeployments,
                policy.AutomationMode,
                concurrencyMode = concurrency.Mode,
                configuredMaxConcurrency = concurrency.ConfiguredLimit,
                effectiveConcurrencyLimit = dashboard.EffectiveConcurrencyLimit
            }, ct);
            if (requirementPolicyChanged)
                await realtime.BroadcastAsync("requirements.changed", new { automationPolicyUpdated = true }, ct);

            return Results.Ok(new
            {
                dispatchPaused = policy.DispatchPaused,
                autoSyncApprovedRequirements = policy.AutoSyncApprovedRequirements,
                autoMarkReadyForAi = policy.AutoMarkReadyForAi,
                autoApproveDeployments = policy.AutoApproveDeployments,
                automationMode = policy.AutomationMode,
                automationModeDetail = policy.AutomationModeDetail,
                defaultTaskTimeoutSeconds = store.GetDefaultTaskTimeoutSeconds(),
                concurrencyMode = concurrency.Mode,
                maxConcurrency = dashboard.EffectiveConcurrencyLimit,
                configuredMaxConcurrency = concurrency.ConfiguredLimit,
                effectiveConcurrencyLimit = dashboard.EffectiveConcurrencyLimit
            });
        }).RequireAuthorization(AuthSchemes.AdminOnlyPolicy);

        app.MapGet("/api/v2/logs", async (int? limit, FactoryCentralDbContext db, ControlCenterStore store, CancellationToken ct) =>
        {
            var take = Math.Clamp(limit ?? 100, 1, 500);
            var activity = await db.Activity.AsNoTracking().OrderByDescending(a => a.TimestampUtc).Take(take).ToListAsync(ct);
            var intake = store.ListLogs(take, 0);
            return Results.Ok(new { activity, intake });
        }).RequireAuthorization(AuthSchemes.AdminOnlyPolicy);
    }

    private static async Task SignInAdminAsync(HttpContext ctx, string username)
    {
        var claims = new[]
        {
            new Claim(ClaimTypes.Name, username),
            new Claim(ClaimTypes.Role, "Administrator")
        };
        var identity = new ClaimsIdentity(claims, AuthSchemes.AdminCookie);
        await ctx.SignInAsync(AuthSchemes.AdminCookie, new ClaimsPrincipal(identity),
            new AuthenticationProperties { IsPersistent = true, ExpiresUtc = DateTimeOffset.UtcNow.AddDays(7) });
        CsrfHelper.IssueXsrfCookie(ctx);
    }
}
