using FactoryCentral.Api.Auth;
using FactoryCentral.Infrastructure.Persistence;
using FactoryCentral.Infrastructure.Requirements;
using Microsoft.EntityFrameworkCore;

namespace FactoryCentral.Api.Endpoints;

public sealed record SyncTriggerInput(bool ValidateOnly = false);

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
            Results.Ok(await svc.SyncNowAsync(input?.ValidateOnly ?? false, ct)));

        group.MapPost("/pause", async (RequirementSyncService svc, CancellationToken ct) =>
            Results.Ok(await svc.SetSyncEnabledAsync(false, ct)));

        group.MapPost("/resume", async (RequirementSyncService svc, CancellationToken ct) =>
            Results.Ok(await svc.SetSyncEnabledAsync(true, ct)));

        group.MapPost("/retry-eligible", async (RequirementSyncService svc, CancellationToken ct) =>
            Results.Ok(await svc.RetryEligibleAsync(ct)));

        group.MapGet("/incoming", async (RequirementSyncService svc, CancellationToken ct) =>
            Results.Ok(await svc.ListIncomingRequirementsAsync(ct)));

        group.MapGet("/incoming/{id:guid}", async (Guid id, RequirementSyncService svc, CancellationToken ct) =>
        {
            var detail = await svc.GetRequirementDetailAsync(id, ct);
            return detail is null ? Results.NotFound() : Results.Ok(detail);
        });

        group.MapGet("/events", async (int? limit, RequirementSyncService svc, CancellationToken ct) =>
            Results.Ok(await svc.ListSyncEventsAsync(limit ?? 100, ct)));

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
