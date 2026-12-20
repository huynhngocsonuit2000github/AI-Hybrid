using FactoryCentral.Api.Auth;
using FactoryCentral.Api.DesignBridge;
using Microsoft.AspNetCore.Http.Features;

namespace FactoryCentral.Api.Endpoints;

public static class DesignUploadEndpoints
{
    public static void MapDesignUploadEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/v2/design-uploads").RequireAuthorization(AuthSchemes.AdminOnlyPolicy);
        group.MapGet("", (DesignUploadService svc) => Results.Ok(svc.List()));
        group.MapGet("/{id}", (string id, DesignUploadService svc) => svc.Get(id) is { } item ? Results.Ok(item) : Results.NotFound());
        group.MapPost("", async (HttpContext ctx, DesignUploadService svc, CancellationToken ct) =>
        {
            // Admin cookie mutations must use the normal CSRF check, not the runner-key bypass.
            if (ctx.Request.Headers.ContainsKey("X-Runner-Api-Key")) return Results.Forbid();
            if (!ctx.Request.HasFormContentType) return Results.BadRequest(new { error = "Multipart ZIP upload required." });
            const long bodyLimit = DesignUploadService.MaxZipBytes + 1024 * 1024;
            if (ctx.Request.ContentLength > bodyLimit) return Results.StatusCode(413);
            var limit = ctx.Features.Get<IHttpMaxRequestBodySizeFeature>();
            if (limit is { IsReadOnly: false }) limit.MaxRequestBodySize = bodyLimit;
            try
            {
                var form = await ctx.Request.ReadFormAsync(ct);
                if (form.Files.Count != 1 || form.Files.GetFile("package") is not { } file)
                    return Results.BadRequest(new { error = "Exactly one package ZIP is required." });
                await using var stream = file.OpenReadStream();
                var job = await svc.SubmitAsync(form["projectId"].ToString(), form["designId"].ToString(),
                    form["zipSha256"].ToString(), form["manifestSha256"].ToString(), stream, file.Length,
                    form["publicSafe"].ToString() == "true", ct);
                return Results.Accepted("/api/v2/design-uploads", job);
            }
            catch (ArgumentException ex) { return Results.BadRequest(new { error = ex.Message }); }
            catch (InvalidDataException) { return Results.BadRequest(new { error = "Invalid or oversized multipart body." }); }
            catch (BadHttpRequestException ex) { return Results.StatusCode(ex.StatusCode); }
            catch (InvalidOperationException ex) { return Results.Conflict(new { error = ex.Message }); }
            catch (System.Security.Cryptography.CryptographicException) { return Results.Conflict(new { error = "Knowledge credential is unavailable." }); }
        });
        group.MapPost("/{id}/retry", async (string id, HttpContext ctx, DesignUploadService svc, CancellationToken ct) =>
        {
            if (ctx.Request.Headers.ContainsKey("X-Runner-Api-Key")) return Results.Forbid();
            var job = await svc.RetryAsync(id, ct);
            return job is null ? Results.NotFound() : Results.Accepted("/api/v2/design-uploads/" + id, job);
        });
    }
}
