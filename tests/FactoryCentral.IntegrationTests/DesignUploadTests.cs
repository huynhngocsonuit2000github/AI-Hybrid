using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using FactoryCentral.Api.DesignBridge;
using FactoryCentral.Domain.Requirements;
using FactoryCentral.Infrastructure.ControlCenter;
using FactoryCentral.Infrastructure.Persistence;
using FactoryCentral.Infrastructure.Security;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace FactoryCentral.IntegrationTests;

public sealed class DesignUploadTests
{
    [Fact]
    public async Task AdminOnly_Csrf_HashBinding_Idempotency_And_DurableRetry()
    {
        using var factory = new FactoryWebApplicationFactory();
        using var app = factory.WithWebHostBuilder(builder => builder.ConfigureAppConfiguration((_, cfg) =>
            cfg.AddInMemoryCollection(new Dictionary<string, string?> { ["Factory:DesignUpload:EnableWorker"] = "false" })));
        using var anon = app.CreateClient();
        Assert.Equal(HttpStatusCode.Unauthorized, (await anon.GetAsync("/api/v2/design-uploads")).StatusCode);
        anon.DefaultRequestHeaders.Add("X-Runner-Api-Key", factory.ApiKey);
        Assert.Equal(HttpStatusCode.Unauthorized, (await anon.GetAsync("/api/v2/design-uploads")).StatusCode);

        using var admin = app.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = true });
        var session = await admin.GetFromJsonAsync<JsonElement>("/api/v1/session");
        var action = session.GetProperty("setupRequired").GetBoolean() ? "setup" : "login";
        Assert.Equal(HttpStatusCode.OK, (await admin.PostAsJsonAsync("/api/v1/session/" + action,
            new { username = "admin", password = "StrongPassword123!" })).StatusCode);
        var bytes = new byte[] { 1, 2, 3, 4 }; // transport only; official ZIP validation is tested by Python.
        string sha = Convert.ToHexStringLower(SHA256.HashData(bytes));
        string manifest = new('a', 64);
        MultipartFormDataContent Form(byte[] data, string hash, bool authorized = true)
        {
            var f = new MultipartFormDataContent();
            f.Add(new ByteArrayContent(data), "package", "fixture.zip");
            f.Add(new StringContent("factory-bridge-smoke"), "projectId");
            f.Add(new StringContent("synthetic-v1"), "designId");
            f.Add(new StringContent(hash), "zipSha256");
            f.Add(new StringContent(manifest), "manifestSha256");
            f.Add(new StringContent(authorized ? "true" : "false"), "publicSafe");
            return f;
        }
        using (var noCsrf = Form(bytes, sha))
            Assert.Equal(HttpStatusCode.Forbidden, (await admin.PostAsync("/api/v2/design-uploads", noCsrf)).StatusCode);
        var session2 = await admin.GetAsync("/api/v1/session");
        var line = session2.Headers.GetValues("Set-Cookie").First(s => s.StartsWith("XSRF-TOKEN="));
        admin.DefaultRequestHeaders.Add("X-XSRF-TOKEN", Uri.UnescapeDataString(line.Split(';')[0]["XSRF-TOKEN=".Length..]));

        using (var unconsented = Form(bytes, sha, false))
            Assert.Equal(HttpStatusCode.BadRequest, (await admin.PostAsync("/api/v2/design-uploads", unconsented)).StatusCode);
        // Bind precisely to the existing Knowledge source and encrypted credential, no live GitHub calls.
        var credentialId = Guid.NewGuid();
        var vault = app.Services.GetRequiredService<FactoryVaultRegistry>();
        var store = app.Services.GetRequiredService<ControlCenterStore>();
        store.SaveCredential(credentialId, "design-test", "huynhngocsonuit2000github",
            vault.GitHubCredentials.Protect(credentialId, "test-token-not-real"), true);
        var dbFactory = app.Services.GetRequiredService<IDbContextFactory<FactoryCentralDbContext>>();
        await using (var db = await dbFactory.CreateDbContextAsync())
        {
            var cfg = await db.RequirementSources.FirstOrDefaultAsync();
            if (cfg is null) { cfg = new RequirementSourceConfig(); db.RequirementSources.Add(cfg); }
            cfg.CredentialId = credentialId;
            await db.SaveChangesAsync();
        }

        using (var wrong = Form(bytes, new string('0', 64)))
            Assert.Equal(HttpStatusCode.BadRequest, (await admin.PostAsync("/api/v2/design-uploads", wrong)).StatusCode);
        using var correct = Form(bytes, sha);
        var created = await admin.PostAsync("/api/v2/design-uploads", correct);
        Assert.Equal(HttpStatusCode.Accepted, created.StatusCode);
        var j = await created.Content.ReadFromJsonAsync<JsonElement>();
        var id = j.GetProperty("id").GetString()!;
        Assert.Equal("Queued", j.GetProperty("state").GetString());
        Assert.False(j.TryGetProperty("credentialId", out _));
        using var replay = Form(bytes, sha);
        var repeated = await admin.PostAsync("/api/v2/design-uploads", replay);
        Assert.Equal(HttpStatusCode.Accepted, repeated.StatusCode);
        Assert.Equal(id, (await repeated.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetString());
        using var conflict = Form(new byte[] { 42 }, Convert.ToHexStringLower(SHA256.HashData(new byte[] { 42 })));
        Assert.Equal(HttpStatusCode.Conflict, (await admin.PostAsync("/api/v2/design-uploads", conflict)).StatusCode);
        Assert.Single((await admin.GetFromJsonAsync<JsonElement>("/api/v2/design-uploads")).EnumerateArray());
        Assert.Equal(bytes, await File.ReadAllBytesAsync(Path.Combine(factory.TempDir, "design-uploads", id, "package.zip")));
        // A fresh service instance can recover the same durable queue entry.
        var fresh = ActivatorUtilities.CreateInstance<DesignUploadService>(app.Services);
        Assert.NotNull(fresh.Get(id));
        await using var check = await dbFactory.CreateDbContextAsync();
        Assert.Empty(await check.IncomingRequirements.ToListAsync());
        Assert.Empty(await check.RequirementJiraTickets.ToListAsync());
    }
}
