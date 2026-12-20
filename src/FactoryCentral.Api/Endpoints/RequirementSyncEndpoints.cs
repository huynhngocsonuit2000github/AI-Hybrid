using FactoryCentral.Api.Auth;
using FactoryCentral.Infrastructure.Execution;
using FactoryCentral.Infrastructure.Jira;
using FactoryCentral.Infrastructure.Onboarding;
using FactoryCentral.Infrastructure.Persistence;
using FactoryCentral.Infrastructure.Requirements;
using Microsoft.EntityFrameworkCore;

namespace FactoryCentral.Api.Endpoints;

public sealed record SyncTriggerInput(bool ValidateOnly = false, string? ProjectId = null, string? RequirementId = null);
public sealed record MarkReadyForAiInput(string[] IssueKeys);

public static class RequirementSyncEndpoints
{
    public static void MapRequirementSyncEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/v2/requirements").RequireAuthorization(AuthSchemes.AdminOnlyPolicy);

        group.MapGet("/overview", async (bool? testConnections, RequirementSyncService svc, CancellationToken ct) =>
            Results.Ok(await svc.GetOverviewAsync(testConnections ?? false, ct)));

        group.MapPut("/source", async (RequirementSourceConfigInput input, RequirementSyncService svc, CancellationToken ct) =>
            Results.Ok(await svc.UpsertSourceConfigAsync(input, ct)));

        group.MapPost("/sync", async (SyncTriggerInput? input, RequirementSyncService svc, CancellationToken ct) =>
        {
            var validateOnly = input?.ValidateOnly ?? false;
            var report = await svc.SyncNowAsync(validateOnly, ct, input?.ProjectId, input?.RequirementId, requireReviewedFingerprint: true, discoverOnly: false);
            if (!validateOnly)
                report = await svc.FlushConsentedAtlasSyncAsync(report, input?.ProjectId, ct);
            return Results.Ok(report);
        });

        group.MapPost("/incoming/{id:guid}/dry-run", async (Guid id, FactoryCentralDbContext db, RequirementSyncService svc, CancellationToken ct) =>
        {
            var req = await db.IncomingRequirements.AsNoTracking().FirstOrDefaultAsync(r => r.Id == id, ct);
            if (req is null) return Results.NotFound(new { error = "Requirement record not found." });
            return Results.Ok(await svc.SyncNowAsync(validateOnly: true, ct, req.ProjectId, req.RequirementId, requireReviewedFingerprint: true, discoverOnly: false));
        });

        group.MapPost("/incoming/{id:guid}/sync", async (Guid id, FactoryCentralDbContext db, RequirementSyncService svc, CancellationToken ct) =>
        {
            var req = await db.IncomingRequirements.AsNoTracking().FirstOrDefaultAsync(r => r.Id == id, ct);
            if (req is null) return Results.NotFound(new { error = "Requirement record not found." });
            var report = await svc.SyncNowAsync(validateOnly: false, ct, req.ProjectId, req.RequirementId, requireReviewedFingerprint: true, discoverOnly: false);
            report = await svc.FlushConsentedAtlasSyncAsync(report, req.ProjectId, ct);
            return Results.Ok(report);
        });

        group.MapPost("/pause", async (RequirementSyncService svc, CancellationToken ct) =>
            Results.Ok(await svc.SetSyncEnabledAsync(false, ct)));

        group.MapPost("/resume", async (RequirementSyncService svc, CancellationToken ct) =>
            Results.Ok(await svc.SetSyncEnabledAsync(true, ct)));

        group.MapPost("/retry-eligible", async (string? projectId, RequirementSyncService svc, CancellationToken ct) =>
        {
            var report = await svc.RetryEligibleAsync(ct, projectId);
            report = await svc.FlushConsentedAtlasSyncAsync(report, projectId, ct);
            return Results.Ok(report);
        });

        group.MapGet("/incoming", async (string? projectId, RequirementSyncService svc, CancellationToken ct) =>
            Results.Ok(await svc.ListIncomingRequirementsAsync(ct, projectId)));

        group.MapGet("/incoming/{id:guid}", async (Guid id, RequirementSyncService svc, CancellationToken ct) =>
        {
            var detail = await svc.GetRequirementDetailAsync(id, ct);
            return detail is null ? Results.NotFound() : Results.Ok(detail);
        });

        group.MapPost("/backfill-design-artifacts", async (
            FactoryCentralDbContext db, VisualTargetResolver visualTargets, CancellationToken ct) =>
        {
            var reqs = await db.IncomingRequirements.AsNoTracking().OrderBy(r => r.ProjectId).ThenBy(r => r.Version).ToListAsync(ct);
            var created = 0;
            var total = reqs.Count;
            foreach (var r in reqs)
            {
                var before = await db.ApprovedDesignArtifacts.AsNoTracking().AnyAsync(a =>
                    a.RequirementId == r.RequirementId && a.RequirementVersion == r.Version && a.PayloadHash == r.PayloadHash, ct);
                await visualTargets.EnsureDesignArtifactForRequirementAsync(r, ct);
                if (!before) created++;
            }
            var artifacts = await db.ApprovedDesignArtifacts.AsNoTracking()
                .OrderBy(a => a.ProjectId).ThenBy(a => a.RequirementVersion)
                .Select(a => new { a.Id, a.ProjectId, a.RequirementId, a.RequirementVersion, a.BrandName, a.AppArchetype, a.ArtifactSource, a.IsUiProject })
                .ToListAsync(ct);
            return Results.Ok(new { totalRequirements = total, newlyGenerated = created, totalArtifacts = artifacts.Count, artifacts });
        });

        group.MapGet("/incoming/{id:guid}/design-artifact", async (
            Guid id, FactoryCentralDbContext db, VisualTargetResolver visualTargets, CancellationToken ct) =>
        {
            var req = await db.IncomingRequirements.AsNoTracking().FirstOrDefaultAsync(r => r.Id == id, ct);
            if (req is null) return Results.NotFound(new { error = "Requirement record not found." });
            try
            {
                var artifact = await visualTargets.EnsureDesignArtifactForRequirementAsync(req, ct);
                var assets = await db.DesignArtifactAssets.AsNoTracking()
                    .Where(a => a.ArtifactId == artifact.Id)
                    .OrderBy(a => a.ScreenId)
                    .ThenBy(a => a.AssetId)
                    .ToListAsync(ct);
                return Results.Ok(new
                {
                    artifact.Id,
                    artifact.RequirementId,
                    artifact.RequirementVersion,
                    artifact.PayloadHash,
                    artifact.ProjectId,
                    artifact.TargetId,
                    artifact.ArtifactSource,
                    artifact.IsUiProject,
                    artifact.UiFrameworkHint,
                    artifact.AppArchetype,
                    artifact.BrandName,
                    artifact.DesignVersion,
                    artifact.ManifestPath,
                    artifact.ManifestSha256,
                    artifact.ArtifactBundleSha256,
                    artifact.AssetCount,
                    artifact.TotalAssetBytes,
                    artifact.HasImageAssets,
                    artifact.HasHtmlPrototype,
                    artifact.DesignSpecSha256,
                    artifact.ReferenceHtmlSha256,
                    artifact.DesignIntentJson,
                    artifact.ComponentSpecsJson,
                    artifact.AcceptanceCriteriaJson,
                    artifact.RoutesJson,
                    artifact.DesignSpecJson,
                    artifact.ManifestJson,
                    assets,
                    previewUrl = $"/api/v2/quality-gates/design-artifacts/{Uri.EscapeDataString(artifact.Id)}/reference"
                });
            }
            catch (DesignArtifactValidationException ex)
            {
                return Results.UnprocessableEntity(new { errorCode = ex.ErrorCode, error = ex.DetailMessage });
            }
        });

        group.MapPost("/incoming/{id:guid}/ready-for-ai", async (
            Guid id,
            MarkReadyForAiInput input,
            RequirementSyncService svc,
            JiraTaskPollingService poller,
            JiraSyncBackService jiraSyncBack,
            CancellationToken ct) =>
        {
            var result = await svc.MarkRequirementTicketsReadyForAiAsync(id, input.IssueKeys ?? [], ct);
            if (result is null) return Results.NotFound(new { error = "Requirement record not found." });

            if (result.AppliedKeys.Length > 0)
            {
                try
                {
                    await poller.PollNowAsync(result.JiraProjectKey ?? result.ProjectId, ct);
                }
                catch
                {
                    // Background poller will still pick up the newly labeled issues cleanly on next tick
                }

                try
                {
                    await jiraSyncBack.SyncRequirementAsync(
                        result.ProjectId,
                        result.Detail.Requirement.RequirementId,
                        result.Detail.Requirement.Version,
                        ct);
                }
                catch
                {
                    // Atlas sync-back remains best-effort and retryable
                }
            }

            return Results.Ok(result);
        });

        group.MapGet("/events", async (int? limit, string? projectId, RequirementSyncService svc, CancellationToken ct) =>
            Results.Ok(await svc.ListSyncEventsAsync(limit ?? 100, ct, projectId)));

        // Jira Project Mappings for Requirement Sync
        var mappings = app.MapGroup("/api/v2/requirement-mappings").RequireAuthorization(AuthSchemes.AdminOnlyPolicy);

        mappings.MapGet("", async (RequirementSyncService svc, CancellationToken ct) =>
            Results.Ok(await svc.ListMappingsAsync(ct)));

        mappings.MapPost("", async (JiraMappingUpsertInput input, RequirementSyncService svc, CancellationToken ct) =>
        {
            try { return Results.Ok(await svc.UpsertJiraMappingAsync(null, input, ct)); }
            catch (ArgumentException ex) { return Results.BadRequest(new { error = ex.Message }); }
        });

        mappings.MapPut("/{id:guid}", async (Guid id, JiraMappingUpsertInput input, RequirementSyncService svc, CancellationToken ct) =>
        {
            try { return Results.Ok(await svc.UpsertJiraMappingAsync(id, input, ct)); }
            catch (ArgumentException ex) { return Results.BadRequest(new { error = ex.Message }); }
        });

        mappings.MapPost("/{id:guid}/validate", async (Guid id, RequirementSyncService svc, CancellationToken ct) =>
        {
            var (valid, metadata, detail) = await svc.ValidateJiraMappingAsync(id, ct);
            return Results.Ok(new { valid, metadata, detail });
        });

        mappings.MapDelete("/{id:guid}", async (Guid id, FactoryCentralDbContext db, CancellationToken ct) =>
        {
            var entity = await db.RequirementJiraMappings.FirstOrDefaultAsync(m => m.Id == id, ct);
            if (entity is null) return Results.NotFound();
            db.RequirementJiraMappings.Remove(entity);
            await db.SaveChangesAsync(ct);
            return Results.NoContent();
        });
    }
}
