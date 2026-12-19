using FactoryCentral.Api.Auth;
using FactoryCentral.Infrastructure.Onboarding;

namespace FactoryCentral.Api.Endpoints;

public static class OnboardingEndpoints
{
    public static void MapOnboardingEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/v2/onboarding").RequireAuthorization(AuthSchemes.AdminOnlyPolicy);

        group.MapGet("/discover", async (Guid? sourceId, bool? refresh, ProjectOnboardingService svc, CancellationToken ct) =>
            Results.Ok(await svc.DiscoverAsync(sourceId, ct, refresh ?? false)));

        group.MapPost("/github/verify-or-create", async (OnboardingGitHubRequest input, ProjectOnboardingService svc, CancellationToken ct) =>
        {
            try { return Results.Ok(await svc.VerifyOrCreateGitHubAsync(input, ct)); }
            catch (ArgumentException ex) { return Results.BadRequest(new { error = ex.Message }); }
        });

        group.MapPost("/jira/verify-or-create", async (OnboardingJiraRequest input, ProjectOnboardingService svc, CancellationToken ct) =>
        {
            try { return Results.Ok(await svc.VerifyOrCreateJiraAsync(input, ct)); }
            catch (ArgumentException ex) { return Results.BadRequest(new { error = ex.Message }); }
        });

        group.MapPost("/complete", async (CompleteOnboardingRequest input, ProjectOnboardingService svc, CancellationToken ct) =>
        {
            try
            {
                var res = await svc.CompleteOnboardingAsync(input, ct);
                if (res.Success && res.Outbox is not null && input.AllowPublicStatusDisclosure)
                {
                    try
                    {
                        var metaRes = await svc.SyncMetadataOutboxAsync(res.Project.KnowledgeProjectId ?? res.Project.Name, ct);
                        res = res with
                        {
                            Outbox = metaRes.Outbox ?? res.Outbox,
                            Detail = $"{res.Detail} · Metadata: {metaRes.State} ({metaRes.Detail})"
                        };
                    }
                    catch
                    {
                        // Metadata failures remain retryable without rolling back onboarding
                    }
                }
                return Results.Ok(res);
            }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException) { return Results.BadRequest(new { error = ex.Message }); }
        });

        group.MapPost("/metadata/{projectId}/sync", async (string projectId, ProjectOnboardingService svc, JiraSyncBackService jiraSyncBack, CancellationToken ct) =>
        {
            try
            {
                var metaRes = await svc.SyncMetadataOutboxAsync(projectId, ct);
                var jiraSnaps = await jiraSyncBack.SyncProjectJiraSnapshotsAsync(projectId, ct);
                var snapSummary = jiraSnaps.Count == 0
                    ? null
                    : string.Join(" | ", jiraSnaps.Select(s => s.Detail));
                var combinedSuccess = metaRes.Success && jiraSnaps.All(s => s.Success);
                var combinedDetail = snapSummary is null
                    ? metaRes.Detail
                    : $"{metaRes.Detail} · Jira sync-back: {snapSummary}";
                return Results.Ok(new
                {
                    success = combinedSuccess,
                    skippedNoOp = metaRes.SkippedNoOp && jiraSnaps.All(s => s.SkippedNoOp),
                    state = metaRes.State,
                    revision = metaRes.Revision,
                    pullRequestUrl = metaRes.PullRequestUrl,
                    pullRequestNumber = metaRes.PullRequestNumber,
                    mergeCommitSha = metaRes.MergeCommitSha,
                    detail = combinedDetail,
                    outbox = metaRes.Outbox,
                    jiraSyncSnapshots = jiraSnaps
                });
            }
            catch (ArgumentException ex) { return Results.BadRequest(new { error = ex.Message }); }
        });

        group.MapPost("/greenfield/{requirementId}/dry-run", async (string requirementId, ProjectOnboardingService svc, CancellationToken ct) =>
        {
            try { return Results.Ok(await svc.PreviewGreenfieldDryRunAsync(requirementId, ct)); }
            catch (ArgumentException ex) { return Results.NotFound(new { error = ex.Message }); }
        });
    }
}
