using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using FactoryCentral.Api.Auth;
using FactoryCentral.Domain.Workers;
using FactoryCentral.Infrastructure.Connectivity;
using FactoryCentral.Infrastructure.ControlCenter;
using FactoryCentral.Infrastructure.Docker;
using FactoryCentral.Infrastructure.Execution;
using FactoryCentral.Infrastructure.Monitoring;
using FactoryCentral.Infrastructure.Persistence;
using FactoryCentral.Infrastructure.Providers;
using FactoryCentral.Infrastructure.Templates;
using FactoryCentral.Infrastructure.Workers;
using FactoryCentral.Infrastructure.Workspace;
using Microsoft.EntityFrameworkCore;

namespace FactoryCentral.Api.Endpoints;

public static class WorkerManagerEndpoints
{
    public static void MapWorkerManagerEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/v1").RequireAuthorization(AuthSchemes.AdminOnlyPolicy);

        // ---------------------------------------------------------------------
        // Managed Worker Instances
        // ---------------------------------------------------------------------
        group.MapGet("/workers", async (
            FactoryCentralDbContext db,
            StatsCollector stats,
            ControlCenterStore store,
            SmartScheduler scheduler,
            IConfiguration cfg,
            CancellationToken ct) =>
        {
            var defaultImage = cfg["Manager:WorkerImage"] ?? "local/awm-worker:v1";
            var workers = await db.Workers.AsNoTracking()
                .Where(w => !w.IsDeleted)
                .OrderBy(w => w.DisplayName)
                .ToListAsync(ct);

            var poolMap = store.ListWorkerPoolEntries().ToDictionary(p => p.WorkerId);
            var eligibilityMap = await scheduler.EvaluatePoolEligibilityAsync(ct);
            var claimMap = await db.WorkerClaims.AsNoTracking().ToDictionaryAsync(c => c.WorkerId, ct);
            var templateMap = await db.WorkerTemplates.AsNoTracking().ToDictionaryAsync(t => t.Id, ct);
            var activeExecMap = (await db.TaskExecutions.AsNoTracking()
                .Where(e => e.WorkerId != null && (e.Status == "Preparing" || e.Status == "Coding" || e.Status == "Verifying" || e.Status == "Delivering"))
                .ToListAsync(ct))
                .GroupBy(e => e.WorkerId!.Value)
                .ToDictionary(g => g.Key, g => g.First());

            var result = workers.Select(w =>
            {
                var metrics = stats.GetWorkerMetrics(w.Id);
                var pool = poolMap.TryGetValue(w.Id, out var p) ? p : null;
                var ai = store.GetWorkerAi(w.Id);
                eligibilityMap.TryGetValue(w.Id, out var eligibility);
                claimMap.TryGetValue(w.Id, out var claim);
                activeExecMap.TryGetValue(w.Id, out var activeExec);
                var tpl = w.TemplateId.HasValue && templateMap.TryGetValue(w.TemplateId.Value, out var t) ? t : null;
                var packages = WorkerPackageCatalog.ParseInstalledPackages(w.ConfiguredImage, defaultImage);

                return new
                {
                    id = w.Id,
                    displayName = w.DisplayName,
                    provider = w.Provider,
                    runtimeState = w.RuntimeState.ToString(),
                    desiredRuntime = w.DesiredRuntime.ToString(),
                    authState = w.AuthState.ToString(),
                    safeAccountLabel = w.SafeAccountLabel,
                    configuredImage = w.ConfiguredImage,
                    observedImageId = w.ObservedImageId,
                    containerId = w.ContainerId,
                    cpuLimit = Math.Round(w.CpuNanoCpus / 1_000_000_000.0, 2),
                    memoryMiB = w.MemoryBytes / (1024L * 1024L),
                    workspaceVolumeName = w.WorkspaceVolumeName,
                    authVolumeName = w.AuthVolumeName,
                    sshEnabled = w.SshEnabled,
                    sshUsername = w.SshUsername,
                    sshInternalPort = w.SshInternalPort,
                    sshHostPort = w.SshHostPort,
                    networkName = w.NetworkMode,
                    networkAlias = w.NetworkAlias,
                    hostBindAddress = w.SshBindHost,
                    templateId = w.TemplateId,
                    templateName = tpl?.Name ?? w.TemplateName,
                    templateVersion = w.TemplateVersion,
                    revision = w.Revision,
                    packages,
                    lastError = w.ErrorDetail,
                    createdAtUtc = w.CreatedAtUtc,
                    updatedAtUtc = w.LastHeartbeatUtc ?? w.CreatedAtUtc,
                    inPool = pool is not null,
                    sshStatus = pool?.SshStatus,
                    sshDetail = pool?.Detail,
                    schedulingEnabled = pool?.SchedulingEnabled ?? false,
                    isPaused = pool?.IsPaused ?? false,
                    pausedReason = pool?.PausedReason,
                    isDraining = pool?.IsDraining ?? false,
                    dispatchReady = eligibility?.DispatchReady ?? false,
                    schedulingState = eligibility?.SchedulingState ?? "Not In Pool",
                    eligibilityState = eligibility?.EligibilityState ?? "Not In Pool",
                    eligibilityReason = eligibility?.Reason ?? "Worker not registered in pool.",
                    aiSelection = ai.Selection,
                    aiObservation = ai.Observation,
                    activeClaim = claim is null ? null : new { claim.OwnerKind, claim.OwnerId, claim.AcquiredAtUtc },
                    activeExecution = activeExec is null ? null : new
                    {
                        executionId = activeExec.ExecutionId,
                        issueKey = activeExec.IssueKey,
                        executionType = activeExec.ExecutionType,
                        status = activeExec.Status,
                        stage = activeExec.Stage
                    },
                    metrics = metrics is null ? null : new
                    {
                        metrics.CpuPercent,
                        metrics.MemoryUsageBytes,
                        metrics.MemoryLimitBytes,
                        metrics.IsStale
                    }
                };
            }).ToList();

            return Results.Ok(result);
        });

        group.MapGet("/workers/{id:guid}", async (
            Guid id,
            FactoryCentralDbContext db,
            StatsCollector stats,
            ControlCenterStore store,
            IConfiguration cfg,
            CancellationToken ct) =>
        {
            var defaultImage = cfg["Manager:WorkerImage"] ?? "local/awm-worker:v1";
            var w = await db.Workers.AsNoTracking().FirstOrDefaultAsync(x => x.Id == id && !x.IsDeleted, ct);
            if (w is null) return Results.NotFound(new { error = "Worker not found." });
            var pool = store.GetWorkerPoolEntry(id);
            var metrics = stats.GetWorkerMetrics(id);
            var claim = await db.WorkerClaims.AsNoTracking().FirstOrDefaultAsync(c => c.WorkerId == id, ct);

            return Results.Ok(new
            {
                w.Id,
                w.DisplayName,
                w.Provider,
                RuntimeState = w.RuntimeState.ToString(),
                DesiredRuntime = w.DesiredRuntime.ToString(),
                AuthState = w.AuthState.ToString(),
                w.SafeAccountLabel,
                w.ConfiguredImage,
                w.ContainerId,
                CpuLimit = Math.Round(w.CpuNanoCpus / 1_000_000_000.0, 2),
                MemoryMiB = w.MemoryBytes / (1024L * 1024L),
                w.WorkspaceVolumeName,
                w.AuthVolumeName,
                w.LogicalWorkspacePath,
                w.LinuxUser,
                w.Shell,
                w.RestartPolicy,
                w.SshEnabled,
                w.SshUsername,
                w.SshInternalPort,
                w.SshHostPort,
                NetworkName = w.NetworkMode,
                w.NetworkAlias,
                HostBindAddress = w.SshBindHost,
                w.TemplateId,
                w.TemplateName,
                w.TemplateVersion,
                w.Revision,
                Packages = WorkerPackageCatalog.ParseInstalledPackages(w.ConfiguredImage, defaultImage),
                SecretRefs = ParseJsonArray(w.SecretRefsJson),
                LastError = w.ErrorDetail,
                w.CreatedAtUtc,
                UpdatedAtUtc = w.LastHeartbeatUtc ?? w.CreatedAtUtc,
                Pool = pool,
                Metrics = metrics,
                ActiveClaim = claim
            });
        });

        group.MapPost("/workers/preview", async (CreateWorkerRequest req, WorkerLifecycleService lifecycle, CancellationToken ct) =>
        {
            try
            {
                return Results.Ok(await lifecycle.PreviewCreateWorkerAsync(req, ct));
            }
            catch (Exception ex) when (ex is ArgumentException or KeyNotFoundException or InvalidOperationException)
            {
                return Results.BadRequest(new { error = ex.Message });
            }
        });

        group.MapPost("/workers", async (CreateWorkerRequest req, HttpContext ctx, WorkerLifecycleService lifecycle, CancellationToken ct) =>
        {
            try
            {
                var idemp = ctx.Request.Headers["Idempotency-Key"].FirstOrDefault() ?? Guid.NewGuid().ToString("N");
                var result = await lifecycle.CreateWorkerAsync(req, idemp, ct);
                return Results.Accepted($"/api/v1/workers/{result.WorkerId}", result);
            }
            catch (Exception ex) when (ex is ArgumentException or KeyNotFoundException or InvalidOperationException)
            {
                return Results.BadRequest(new { error = ex.Message });
            }
        });

        group.MapPatch("/workers/{id:guid}", async (Guid id, PatchWorkerRequest req, HttpContext ctx, WorkerLifecycleService lifecycle, CancellationToken ct) =>
        {
            try
            {
                int? expectedRev = int.TryParse(ctx.Request.Query["expectedRevision"].FirstOrDefault(), out var rev) ? rev : null;
                var updated = await lifecycle.PatchWorkerAsync(id, req, expectedRev, ct);
                return Results.Ok(new { updated.Id, updated.DisplayName, updated.Revision });
            }
            catch (KeyNotFoundException) { return Results.NotFound(); }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException) { return Results.BadRequest(new { error = ex.Message }); }
        });

        group.MapPost("/workers/{id:guid}/start", async (Guid id, HttpContext ctx, WorkerLifecycleService lifecycle, CancellationToken ct) =>
        {
            try
            {
                var idemp = ctx.Request.Headers["Idempotency-Key"].FirstOrDefault() ?? Guid.NewGuid().ToString("N");
                return Results.Accepted($"/api/v1/workers/{id}", await lifecycle.StartWorkerAsync(id, idemp, ct));
            }
            catch (KeyNotFoundException) { return Results.NotFound(); }
            catch (Exception ex) when (ex is InvalidOperationException) { return Results.Conflict(new { error = ex.Message }); }
        });

        group.MapPost("/workers/{id:guid}/stop", async (Guid id, HttpContext ctx, WorkerLifecycleService lifecycle, CancellationToken ct) =>
        {
            try
            {
                var idemp = ctx.Request.Headers["Idempotency-Key"].FirstOrDefault() ?? Guid.NewGuid().ToString("N");
                return Results.Accepted($"/api/v1/workers/{id}", await lifecycle.StopWorkerAsync(id, idemp, ct));
            }
            catch (KeyNotFoundException) { return Results.NotFound(); }
            catch (Exception ex) when (ex is InvalidOperationException) { return Results.Conflict(new { error = ex.Message }); }
        });

        group.MapPost("/workers/{id:guid}/restart", async (Guid id, HttpContext ctx, WorkerLifecycleService lifecycle, CancellationToken ct) =>
        {
            try
            {
                var idemp = ctx.Request.Headers["Idempotency-Key"].FirstOrDefault() ?? Guid.NewGuid().ToString("N");
                return Results.Accepted($"/api/v1/workers/{id}", await lifecycle.RestartWorkerAsync(id, idemp, ct));
            }
            catch (KeyNotFoundException) { return Results.NotFound(); }
            catch (Exception ex) when (ex is InvalidOperationException) { return Results.Conflict(new { error = ex.Message }); }
        });

        group.MapDelete("/workers/{id:guid}", async (
            Guid id,
            bool? deleteVolumes,
            WorkerLifecycleService lifecycle,
            ControlCenterStore store,
            CancellationToken ct) =>
        {
            try
            {
                var activeExec = store.ListExecutions(200, 0).Items
                    .Any(e => e.WorkerId == id && e.Status is "Preparing" or "Coding" or "Verifying" or "Delivering");
                if (activeExec)
                    return Results.Conflict(new { error = "Cannot delete worker while an execution is actively running on it." });

                var disposition = deleteVolumes == true ? "delete_volumes" : "preserve_volumes";
                await lifecycle.DeleteWorkerAsync(id, id.ToString(), disposition, expectedRevision: null, ct);
                store.RemoveWorkerFromPool(id);
                return Results.NoContent();
            }
            catch (KeyNotFoundException) { return Results.NotFound(); }
            catch (Exception ex) when (ex is InvalidOperationException or ArgumentException) { return Results.Conflict(new { error = ex.Message }); }
        });

        group.MapPost("/workers/{id:guid}/recreate/preview", async (Guid id, RecreateWorkerRequest req, WorkerLifecycleService lifecycle, CancellationToken ct) =>
        {
            try { return Results.Ok(await lifecycle.PreviewRecreateWorkerAsync(id, req, ct)); }
            catch (KeyNotFoundException) { return Results.NotFound(); }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException) { return Results.BadRequest(new { error = ex.Message }); }
        });

        group.MapPost("/workers/{id:guid}/recreate", async (Guid id, RecreateWorkerRequest req, HttpContext ctx, WorkerLifecycleService lifecycle, CancellationToken ct) =>
        {
            try
            {
                var idemp = ctx.Request.Headers["Idempotency-Key"].FirstOrDefault() ?? Guid.NewGuid().ToString("N");
                return Results.Accepted($"/api/v1/workers/{id}", await lifecycle.RecreateWorkerAsync(id, req, idemp, ct));
            }
            catch (KeyNotFoundException) { return Results.NotFound(); }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException) { return Results.BadRequest(new { error = ex.Message }); }
        });

        group.MapGet("/workers/packages/catalog", () => Results.Ok(WorkerPackageCatalog.All));

        group.MapPost("/workers/{id:guid}/packages/install", async (Guid id, InstallPackagesRequest req, HttpContext ctx, WorkerLifecycleService lifecycle, CancellationToken ct) =>
        {
            try
            {
                var idemp = ctx.Request.Headers["Idempotency-Key"].FirstOrDefault() ?? Guid.NewGuid().ToString("N");
                return Results.Accepted($"/api/v1/workers/{id}", await lifecycle.InstallPackagesAsync(id, req.Packages, idemp, ct));
            }
            catch (KeyNotFoundException) { return Results.NotFound(); }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException) { return Results.BadRequest(new { error = ex.Message }); }
        });

        group.MapGet("/workers/{id:guid}/operations", async (Guid id, FactoryCentralDbContext db, CancellationToken ct) =>
        {
            var ops = await db.WorkerOperations.AsNoTracking()
                .Where(o => o.WorkerId == id)
                .OrderByDescending(o => o.CreatedAtUtc)
                .Take(30)
                .ToListAsync(ct);
            return Results.Ok(ops);
        });

        group.MapGet("/workers/{id:guid}/logs", async (Guid id, FactoryCentralDbContext db, EngineClient docker, CancellationToken ct) =>
        {
            var w = await db.Workers.AsNoTracking().FirstOrDefaultAsync(x => x.Id == id && !x.IsDeleted, ct);
            if (w is null || string.IsNullOrEmpty(w.ContainerId))
                return Results.Ok(new { stdout = "", stderr = "No container created for this worker yet." });
            try
            {
                var (stdout, stderr) = await docker.GetContainerLogsAsync(w.ContainerId, ct);
                return Results.Ok(new { stdout, stderr });
            }
            catch (Exception ex)
            {
                return Results.Ok(new { stdout = "", stderr = $"Failed reading container logs: {ex.Message}" });
            }
        });

        group.MapGet("/workers/{id:guid}/metrics", (Guid id, StatsCollector stats) =>
        {
            var sample = stats.GetWorkerMetrics(id);
            return sample is null
                ? Results.Ok(new { available = false, isStale = true })
                : Results.Ok(new { available = true, sample.CpuPercent, sample.MemoryUsageBytes, sample.MemoryLimitBytes, sample.IsStale, sample.TimestampUtc });
        });

        group.MapGet("/workers/{id:guid}/auth", async (
            Guid id,
            FactoryCentralDbContext db,
            ProviderRegistry providers,
            ControlCenterStore store,
            ExecutionOrchestratorService orch,
            CancellationToken ct) =>
        {
            var w = await db.Workers.FirstOrDefaultAsync(x => x.Id == id && !x.IsDeleted, ct);
            if (w is null) return Results.NotFound();
            if (!providers.TryGetProvider(w.Provider, out var prov) || prov is null)
                return Results.Ok(new { provider = w.Provider, state = w.AuthState.ToString(), detail = "Provider not registered" });

            var wctx = new WorkerContext(w.Id, w.DisplayName, w.Provider, w.WorkspaceVolumeName, w.AuthVolumeName, w.ContainerId, w.CpuNanoCpus, w.MemoryBytes);
            var caps = prov.GetCapabilities(wctx);
            var probe = await prov.ProbeAsync(wctx, ct);
            if (Enum.TryParse<AuthState>(probe.State, true, out var parsedState))
            {
                var changed = w.AuthState != parsedState;
                w.AuthState = parsedState;
                if (!string.IsNullOrWhiteSpace(probe.AccountLabel))
                    w.SafeAccountLabel = probe.AccountLabel;
                await db.SaveChangesAsync(ct);
                if (changed || parsedState == AuthState.Authenticated)
                {
                    store.NotifyPoolChanged();
                    orch.WakeUp();
                }
            }
            return Results.Ok(new { provider = w.Provider, state = probe.State, accountLabel = probe.AccountLabel, detail = probe.Diagnostic, capabilities = caps });
        });

        // ---------------------------------------------------------------------
        // Environment & Connectivity
        // ---------------------------------------------------------------------
        group.MapGet("/workers/{id:guid}/environment", async (Guid id, WorkerConnectionService conn, CancellationToken ct) =>
        {
            try { return Results.Ok(await conn.GetEnvironmentAsync(id, ct)); }
            catch (KeyNotFoundException) { return Results.NotFound(); }
        });

        group.MapGet("/workers/{id:guid}/connection", async (Guid id, WorkerConnectionService conn, CancellationToken ct) =>
        {
            try { return Results.Ok(await conn.GetConnectionAsync(id, ct)); }
            catch (KeyNotFoundException) { return Results.NotFound(); }
        });

        group.MapPost("/workers/{id:guid}/connection/export", async (Guid id, WorkerConnectionService conn, CancellationToken ct) =>
        {
            try { return Results.Ok(await conn.ExportConnectionAsync(id, ct)); }
            catch (KeyNotFoundException) { return Results.NotFound(); }
        });

        group.MapPost("/workers/{id:guid}/connection/export-bundle", async (Guid id, WorkerConnectionService conn, CancellationToken ct) =>
        {
            try { return Results.Ok(await conn.ExportConnectionBundleAsync(id, ct)); }
            catch (KeyNotFoundException) { return Results.NotFound(); }
        });

        group.MapPost("/workers/{id:guid}/connection/rotate-key", async (Guid id, WorkerConnectionService conn, ControlCenterStore store, ExecutionOrchestratorService orch, CancellationToken ct) =>
        {
            try
            {
                var res = await conn.RotateManagedSshKeyAsync(id, ct);
                store.NotifyPoolChanged();
                orch.WakeUp();
                return Results.Ok(res);
            }
            catch (KeyNotFoundException) { return Results.NotFound(); }
            catch (Exception ex) when (ex is InvalidOperationException) { return Results.Conflict(new { error = ex.Message }); }
        });

        group.MapPut("/workers/{id:guid}/connection/authorized-keys", async (Guid id, UpdateWorkerSshRequest req, WorkerConnectionService conn, CancellationToken ct) =>
        {
            try { return Results.Ok(await conn.UpdateAuthorizedKeysAsync(id, req, ct)); }
            catch (KeyNotFoundException) { return Results.NotFound(); }
            catch (Exception ex) when (ex is ArgumentException) { return Results.BadRequest(new { error = ex.Message }); }
        });

        group.MapPost("/workers/{id:guid}/connection/test", async (Guid id, ConnectivityTestRequest? req, WorkerConnectionService conn, ControlCenterStore store, ExecutionOrchestratorService orch, CancellationToken ct) =>
        {
            try
            {
                var res = await conn.TestConnectivityAsync(id, req ?? new ConnectivityTestRequest(), ct);
                store.NotifyPoolChanged();
                orch.WakeUp();
                return Results.Ok(res);
            }
            catch (KeyNotFoundException) { return Results.NotFound(); }
        });

        // ---------------------------------------------------------------------
        // Live PTY WebSocket Terminal (/api/v1/workers/{id}/terminal/ws)
        // ---------------------------------------------------------------------
        app.Map("/api/v1/workers/{id:guid}/terminal/ws", async (
            Guid id,
            HttpContext ctx,
            FactoryCentralDbContext db,
            EngineClient docker,
            ActiveTerminalTracker tracker,
            CancellationToken ct) =>
        {
            if (!ctx.WebSockets.IsWebSocketRequest)
            {
                ctx.Response.StatusCode = 400;
                return;
            }

            var worker = await db.Workers.AsNoTracking().FirstOrDefaultAsync(w => w.Id == id && !w.IsDeleted, ct);
            if (worker is null || string.IsNullOrEmpty(worker.ContainerId) || worker.RuntimeState != RuntimeState.Running)
            {
                ctx.Response.StatusCode = 409;
                await ctx.Response.WriteAsync("Worker is not running.", ct);
                return;
            }

            using var ws = await ctx.WebSockets.AcceptWebSocketAsync();
            using var sessionHandle = tracker.EnterSession(id);
            string execId;
            try
            {
                execId = await docker.CreateExecAsync(
                    worker.ContainerId,
                    new[] { string.IsNullOrWhiteSpace(worker.Shell) ? "/bin/bash" : worker.Shell },
                    worker.LogicalWorkspacePath,
                    worker.LinuxUser,
                    new[] { "TERM=xterm-256color", "COLORTERM=truecolor" },
                    tty: true,
                    ct);
            }
            catch (Exception ex)
            {
                var err = Encoding.UTF8.GetBytes($"\r\n[Terminal error: {ex.Message}]\r\n");
                await ws.SendAsync(err, WebSocketMessageType.Text, true, ct);
                await ws.CloseAsync(WebSocketCloseStatus.InternalServerError, "Exec create failed", ct);
                return;
            }

            using var execSession = await docker.StartExecTtyAsync(execId, ct);
            using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct);

            var readFromDocker = Task.Run(async () =>
            {
                var buf = new byte[4096];
                try
                {
                    while (!linkedCts.IsCancellationRequested && ws.State == WebSocketState.Open)
                    {
                        var read = await execSession.Stream.ReadAsync(buf, linkedCts.Token);
                        if (read <= 0) break;
                        await ws.SendAsync(buf.AsMemory(0, read), WebSocketMessageType.Binary, true, linkedCts.Token);
                    }
                }
                catch { }
                finally { linkedCts.Cancel(); }
            }, linkedCts.Token);

            var readFromWs = Task.Run(async () =>
            {
                var buf = new byte[4096];
                try
                {
                    while (!linkedCts.IsCancellationRequested && ws.State == WebSocketState.Open)
                    {
                        var res = await ws.ReceiveAsync(buf, linkedCts.Token);
                        if (res.MessageType == WebSocketMessageType.Close) break;
                        var text = Encoding.UTF8.GetString(buf, 0, res.Count);
                        if (text.StartsWith("{\"type\":\"resize\"", StringComparison.Ordinal))
                        {
                            try
                            {
                                using var j = JsonDocument.Parse(text);
                                var cols = j.RootElement.TryGetProperty("cols", out var c) && c.TryGetInt32(out var cv) ? cv : 120;
                                var rows = j.RootElement.TryGetProperty("rows", out var r) && r.TryGetInt32(out var rv) ? rv : 32;
                                await docker.ResizeExecAsync(execId, rows, cols, linkedCts.Token);
                                continue;
                            }
                            catch { }
                        }
                        await execSession.Stream.WriteAsync(buf.AsMemory(0, res.Count), linkedCts.Token);
                        await execSession.Stream.FlushAsync(linkedCts.Token);
                    }
                }
                catch { }
                finally { linkedCts.Cancel(); }
            }, linkedCts.Token);

            await Task.WhenAny(readFromDocker, readFromWs);
            if (ws.State == WebSocketState.Open)
                await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "Terminal closed", CancellationToken.None);
        }).RequireAuthorization(AuthSchemes.AdminOnlyPolicy);

        // ---------------------------------------------------------------------
        // Workspace Files
        // ---------------------------------------------------------------------
        group.MapGet("/workers/{id:guid}/workspace", async (Guid id, string? path, WorkspaceService ws, CancellationToken ct) =>
        {
            try { return Results.Ok(await ws.ListEntriesAsync(id, path ?? "/", ct)); }
            catch (KeyNotFoundException) { return Results.NotFound(); }
            catch (Exception ex) when (ex is ArgumentException or UnauthorizedAccessException) { return Results.BadRequest(new { error = ex.Message }); }
        });

        group.MapGet("/workers/{id:guid}/workspace/preview", async (Guid id, string path, WorkspaceService ws, CancellationToken ct) =>
        {
            try { return Results.Ok(await ws.PreviewFileAsync(id, path, maxBytes: 65536, ct)); }
            catch (KeyNotFoundException) { return Results.NotFound(); }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException) { return Results.BadRequest(new { error = ex.Message }); }
        });

        group.MapPost("/workers/{id:guid}/workspace/mkdir", async (Guid id, string path, WorkspaceService ws, CancellationToken ct) =>
        {
            try { return Results.Ok(new { created = await ws.CreateDirectoryAsync(id, path, ct) }); }
            catch (KeyNotFoundException) { return Results.NotFound(); }
            catch (Exception ex) { return Results.BadRequest(new { error = ex.Message }); }
        });

        group.MapGet("/workers/{id:guid}/workspace/download", async (Guid id, string path, WorkspaceService ws, CancellationToken ct) =>
        {
            try
            {
                var res = await ws.DownloadFileAsync(id, path, ct);
                return Results.File(res.ContentStream, res.ContentType, res.FileName);
            }
            catch (KeyNotFoundException) { return Results.NotFound(); }
            catch (Exception ex) { return Results.BadRequest(new { error = ex.Message }); }
        });

        group.MapDelete("/workers/{id:guid}/workspace", async (Guid id, string path, bool? confirm, WorkspaceService ws, CancellationToken ct) =>
        {
            try { return Results.Ok(new { deleted = await ws.DeleteEntryAsync(id, path, expectedVersion: null, confirm: confirm ?? true, ct) }); }
            catch (KeyNotFoundException) { return Results.NotFound(); }
            catch (Exception ex) { return Results.BadRequest(new { error = ex.Message }); }
        });

        // ---------------------------------------------------------------------
        // Worker Templates (Create, Edit, Clone, Validate, Archive/Unarchive, Delete)
        // ---------------------------------------------------------------------
        group.MapGet("/templates", async (bool? includeArchived, WorkerTemplateService svc, FactoryCentralDbContext db, IConfiguration cfg, CancellationToken ct) =>
        {
            var defaultImage = cfg["Manager:WorkerImage"] ?? "local/awm-worker:v1";
            var include = includeArchived ?? false;
            var list = await svc.ListTemplatesAsync(defaultImage, ct, includeArchived: include);
            var archivedIds = await db.WorkerTemplates.AsNoTracking().Where(t => t.IsArchived).Select(t => t.Id).ToListAsync(ct);
            var archivedSet = archivedIds.ToHashSet();
            var filtered = list.Select(t => new { template = t, isArchived = archivedSet.Contains(t.Id) });
            return Results.Ok(filtered);
        });

        group.MapPost("/templates", async (CreateTemplateRequest req, WorkerTemplateService svc, IConfiguration cfg, CancellationToken ct) =>
        {
            try
            {
                var defaultImage = cfg["Manager:WorkerImage"] ?? "local/awm-worker:v1";
                var created = await svc.CreateTemplateAsync(req, defaultImage, ct);
                return Results.Created($"/api/v1/templates/{created.Id}", created);
            }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException) { return Results.BadRequest(new { error = ex.Message }); }
        });

        group.MapPut("/templates/{id:guid}", async (Guid id, UpdateTemplateRequest req, WorkerTemplateService svc, IConfiguration cfg, CancellationToken ct) =>
        {
            try
            {
                var defaultImage = cfg["Manager:WorkerImage"] ?? "local/awm-worker:v1";
                return Results.Ok(await svc.UpdateTemplateAsync(id, req, defaultImage, ct));
            }
            catch (KeyNotFoundException) { return Results.NotFound(); }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException) { return Results.BadRequest(new { error = ex.Message }); }
        });

        group.MapPost("/templates/{id:guid}/duplicate", async (Guid id, string? name, WorkerTemplateService svc, IConfiguration cfg, CancellationToken ct) =>
        {
            try
            {
                var defaultImage = cfg["Manager:WorkerImage"] ?? "local/awm-worker:v1";
                var cloned = await svc.DuplicateTemplateAsync(id, name, defaultImage, ct);
                return Results.Created($"/api/v1/templates/{cloned.Id}", cloned);
            }
            catch (KeyNotFoundException) { return Results.NotFound(); }
            catch (Exception ex) { return Results.BadRequest(new { error = ex.Message }); }
        });

        group.MapPost("/templates/{id:guid}/validate", async (Guid id, WorkerTemplateService svc, IConfiguration cfg, EngineClient docker, CancellationToken ct) =>
        {
            var defaultImage = cfg["Manager:WorkerImage"] ?? "local/awm-worker:v1";
            var tpl = await svc.GetTemplateAsync(id, defaultImage, ct);
            if (tpl is null) return Results.NotFound();
            var imageId = await docker.InspectImageAsync(tpl.ResolvedImage, ct);
            var valid = !string.IsNullOrEmpty(imageId) && tpl.CpuLimit is >= 0.5 and <= 16 && tpl.MemoryMiB >= 256;
            return Results.Ok(new
            {
                valid,
                imageAvailable = !string.IsNullOrEmpty(imageId),
                resolvedImage = tpl.ResolvedImage,
                version = tpl.Version,
                issues = string.IsNullOrEmpty(imageId) ? new[] { $"Docker image '{tpl.ResolvedImage}' not present locally." } : Array.Empty<string>()
            });
        });

        group.MapPost("/templates/{id:guid}/archive", async (Guid id, bool? archived, FactoryCentralDbContext db, CancellationToken ct) =>
        {
            var tpl = await db.WorkerTemplates.FirstOrDefaultAsync(t => t.Id == id, ct);
            if (tpl is null) return Results.NotFound();
            tpl.IsArchived = archived ?? true;
            tpl.UpdatedAtUtc = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            await db.SaveChangesAsync(ct);
            return Results.Ok(new { tpl.Id, tpl.IsArchived });
        });

        group.MapDelete("/templates/{id:guid}", async (Guid id, WorkerTemplateService svc, CancellationToken ct) =>
        {
            try
            {
                await svc.DeleteTemplateAsync(id, ct);
                return Results.NoContent();
            }
            catch (KeyNotFoundException) { return Results.NotFound(); }
            catch (Exception ex) when (ex is InvalidOperationException) { return Results.Conflict(new { error = ex.Message }); }
        });
    }

    private static string[] ParseJsonArray(string json)
    {
        try { return JsonSerializer.Deserialize<string[]>(json) ?? []; }
        catch { return []; }
    }
}
