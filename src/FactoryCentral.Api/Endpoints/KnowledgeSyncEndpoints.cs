using FactoryCentral.Api.Auth;
using FactoryCentral.Infrastructure.Knowledge;

namespace FactoryCentral.Api.Endpoints;

public static class KnowledgeSyncEndpoints
{
    public sealed record ReconcileRequest(string? ProjectId, string[]? MergeCommitShas, bool ConfirmBackfill = false);

    public static void MapKnowledgeSyncEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/v2/knowledge-sync").RequireAuthorization(AuthSchemes.AdminOnlyPolicy);

        group.MapGet("/overview", async (string? projectId, int? limit, KnowledgeFeedbackService service, CancellationToken ct) =>
        {
            var dto = await service.GetOverviewAsync(projectId, limit ?? 100, ct);
            return Results.Ok(dto);
        });

        group.MapGet("/jobs", async (string? projectId, int? limit, KnowledgeFeedbackService service, CancellationToken ct) =>
        {
            var dto = await service.GetOverviewAsync(projectId, limit ?? 100, ct);
            return Results.Ok(dto.Jobs);
        });

        group.MapPost("/jobs/{jobId:guid}/retry", async (Guid jobId, KnowledgeFeedbackService service, CancellationToken ct) =>
        {
            var job = await service.RetryJobAsync(jobId, ct);
            return job is null ? Results.NotFound(new { error = "Knowledge sync job not found." }) : Results.Ok(job);
        });

        group.MapPost("/jobs/{jobId:guid}/verify-pages", async (Guid jobId, KnowledgeFeedbackService service, CancellationToken ct) =>
        {
            var job = await service.VerifyPagesDeploymentAsync(jobId, ct);
            return job is null ? Results.NotFound(new { error = "Knowledge sync job not found." }) : Results.Ok(job);
        });

        group.MapGet("/reconcile/preview", async (string? projectId, KnowledgeFeedbackService service, CancellationToken ct) =>
        {
            var preview = await service.PreviewReconciliationAsync(projectId, ct);
            return Results.Ok(preview);
        });

        group.MapPost("/reconcile", async (ReconcileRequest? req, KnowledgeFeedbackService service, CancellationToken ct) =>
        {
            if (req is null || !req.ConfirmBackfill)
                return Results.BadRequest(new { error = "Explicit confirmation (confirmBackfill=true) is required before reconciling historical merged tickets." });
            var jobs = await service.ExecuteReconciliationAsync(req.ProjectId, req.MergeCommitShas, ct);
            return Results.Ok(new { queued = jobs.Count, jobs });
        });

        group.MapPost("/run-once", async (KnowledgeFeedbackService service, CancellationToken ct) =>
        {
            var processed = await service.RunOnceAsync(ct);
            return Results.Ok(new { processed });
        });
    }
}
