using FactoryCentral.Api.Auth;
using FactoryCentral.Infrastructure.Deployment;
using YamlDotNet.Core;

namespace FactoryCentral.Api.Endpoints;

public static class DeploymentEndpoints
{
    public sealed record SecretInput(string Value);

    public static void MapDeploymentEndpoints(this IEndpointRouteBuilder app)
    {
        var routes = app.MapGroup("/api/v2/deployments").RequireAuthorization(AuthSchemes.AdminOnlyPolicy);
        routes.MapGet("/", async (DeploymentManager manager, CancellationToken ct) => Results.Ok(await manager.ListAsync(ct)));
        routes.MapPut("/projects/{projectId:guid}", (Guid projectId, DeploymentOptions input, DeploymentManager manager, CancellationToken ct) =>
            Request(async () => Results.Ok(await manager.SaveAsync(projectId, input, ct))));
        routes.MapPut("/{id:guid}/secrets/{name}", (Guid id, string name, SecretInput input, DeploymentManager manager, CancellationToken ct) =>
            Request(async () =>
            {
                await manager.SaveSecretAsync(id, name, input.Value, ct);
                return Results.NoContent();
            }));
        routes.MapGet("/{id:guid}/jobs", async (Guid id, int? take, int? skip, DeploymentManager manager, CancellationToken ct) =>
            Results.Ok(await manager.HistoryAsync(id, take ?? 20, skip ?? 0, ct)));
        routes.MapGet("/{id:guid}/runtime", (Guid id, DeploymentManager manager, CancellationToken ct) =>
            Request(async () => Results.Ok(await manager.RuntimeAsync(id, ct))));
        routes.MapPost("/{id:guid}/jobs", (Guid id, DeploymentCommand input, DeploymentManager manager, CancellationToken ct) =>
            Request(async () =>
            {
                var job = await manager.EnqueueAsync(id, input, ct);
                return Results.Accepted($"/api/v2/deployments/jobs/{job.Id}", job);
            }));
        routes.MapGet("/jobs/{id:guid}", async (Guid id, DeploymentManager manager, CancellationToken ct) =>
            await manager.JobAsync(id, ct) is { } job ? Results.Ok(job) : Results.NotFound());
        routes.MapPost("/jobs/{id:guid}/approval", (Guid id, DeploymentApproval input, DeploymentManager manager, CancellationToken ct) =>
            Request(async () => Results.Ok(await manager.ApproveAsync(id, input, ct))));
        routes.MapPost("/jobs/{id:guid}/cancel", (Guid id, DeploymentManager manager, CancellationToken ct) =>
            Request(async () =>
            {
                await manager.CancelAsync(id, ct);
                return Results.Accepted();
            }));
    }

    private static async Task<IResult> Request(Func<Task<IResult>> call)
    {
        try { return await call(); }
        catch (Exception e) when (e is InvalidOperationException or ArgumentException or YamlException)
        {
            return Results.BadRequest(new { error = e.Message });
        }
    }
}
