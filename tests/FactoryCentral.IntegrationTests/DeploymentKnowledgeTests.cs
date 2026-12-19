using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using FactoryCentral.Domain.ControlCenter;
using FactoryCentral.Domain.Deployment;
using FactoryCentral.Domain.Execution;
using FactoryCentral.Domain.Requirements;
using FactoryCentral.Infrastructure.Deployment;
using FactoryCentral.Infrastructure.Persistence;
using FactoryCentral.Infrastructure.Security;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace FactoryCentral.IntegrationTests;

public sealed class DeploymentKnowledgeTests
{
    [Fact]
    public async Task PublishesVerifiedCommitAndOnlyIncludedFeaturesWhileWithholdingLocalUrl()
    {
        using var factory = new FactoryWebApplicationFactory();
        using var app = factory.WithWebHostBuilder(host => host.ConfigureAppConfiguration((_, config) =>
            config.AddInMemoryCollection(new Dictionary<string, string?> { ["Factory:Deployments:Enabled"] = "false" })));
        var implementation = new string('a', 40);
        var newer = new string('b', 40);
        var deployed = new string('c', 40);
        var atlasBase = new string('d', 40);
        var atlasPrHead = new string('e', 40);
        var atlasMerged = new string('f', 40);
        var project = new ProjectConfig { Name = "privacy-test", KnowledgeProjectId = "privacy-test", GitHubUrl = "https://github.com/fixture/application" };
        var target = new DeploymentConfiguration
        {
            ProjectId = project.Id, Mode = DeploymentModes.Compose, RepositoryUrl = project.GitHubUrl,
            PublishKnowledge = true, PublishUrl = false, ApplicationUrl = "http://127.0.0.1:49152/"
        };
        var job = new DeploymentJob
        {
            ProjectId = project.Id, DeploymentId = target.Id, Mode = target.Mode, TargetCommitSha = deployed, ApplicationUrl = target.ApplicationUrl,
            Status = "Running", VerificationStatus = "Healthy", KnowledgeStatus = "Pending", Logs = "private-network internal-database"
        };
        var branch = $"knowledge-deployment/{job.Id:N}";
        var path = $"docs/deployments/privacy-test/docker-compose/{job.CreatedAt}-{job.Id:N}.json";
        string? branchHead = null;
        string? published = null;
        var merged = false;
        factory.GitHubMock.CustomResponder = async (request, ct) =>
        {
            var route = Uri.UnescapeDataString(request.RequestUri!.AbsolutePath);
            var method = request.Method.Method;
            if (route.Contains("/application/compare/", StringComparison.Ordinal))
                return Body(new { status = route.Contains(implementation, StringComparison.Ordinal) ? "ahead" : "behind" });
            route = route["/repos/fixture/atlas".Length..];
            if (route == "")
                return Body(new { id = 42, default_branch = "main" });
            if (route == "/git/ref/heads/main")
                return Body(new { @object = new { sha = merged ? atlasMerged : atlasBase } });
            if (route == $"/git/ref/heads/{branch}")
                return branchHead is null ? new HttpResponseMessage(HttpStatusCode.NotFound) : Body(new { @object = new { sha = branchHead } });
            if (route == "/git/refs" && method == "POST")
            {
                branchHead = atlasBase;
                return Body(new { });
            }
            if (route == $"/git/commits/{atlasBase}")
                return Body(new { tree = new { sha = atlasBase } });
            if (route == "/git/blobs")
            {
                var body = await request.Content!.ReadFromJsonAsync<JsonElement>(ct);
                published = Encoding.UTF8.GetString(Convert.FromBase64String(body.GetProperty("content").GetString()!));
                return Body(new { sha = atlasPrHead });
            }
            if (route == "/git/trees" || route == "/git/commits")
                return Body(new { sha = atlasPrHead });
            if (route == $"/git/refs/heads/{branch}" && method == "PATCH")
            {
                branchHead = atlasPrHead;
                return Body(new { });
            }
            if (route == "/pulls" && method == "GET")
                return Body(Array.Empty<object>());
            if (route is "/pulls" or "/pulls/12")
                return Body(new { number = 12, html_url = "https://github.com/fixture/atlas/pull/12", state = "open", mergeable = true,
                    mergeable_state = "clean", head = new { sha = atlasPrHead, @ref = branch }, @base = new { @ref = "main" } });
            if (route == "/pulls/12/files")
                return Body(new[] { new { filename = path, status = "added" } });
            if (route == $"/contents/{path}")
                return Body(new { encoding = "base64", content = Convert.ToBase64String(Encoding.UTF8.GetBytes(published!)) });
            if (route == $"/commits/{atlasPrHead}/check-runs")
                return Body(new { check_runs = new[] { new { name = "Atlas checks", status = "completed", conclusion = "success" } } });
            if (route == "/pulls/12/merge")
            {
                merged = true;
                return Body(new { merged, sha = atlasMerged });
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        };
        var database = app.Services.GetRequiredService<IDbContextFactory<FactoryCentralDbContext>>();
        await using (var db = await database.CreateDbContextAsync())
        {
            var vaults = app.Services.GetRequiredService<FactoryVaultRegistry>();
            var credential = new GitHubCredential { Name = "fixture-atlas" };
            credential.ProtectedToken = vaults.GitHubCredentials.Protect(credential.Id, "fixture-credential-not-real");
            db.GitHubCredentials.Add(credential);
            db.RequirementSources.Add(new RequirementSourceConfig
            {
                RepoOwner = "fixture", RepoName = "atlas", ExpectedRepositoryId = 42, CredentialId = credential.Id
            });
            db.Projects.Add(project);
            db.DeploymentConfigurations.Add(target);
            db.DeploymentJobs.Add(job);
            db.KnowledgeSyncJobs.AddRange(
                new KnowledgeSyncJob { ProjectId = "privacy-test", RepositoryId = project.Id, Repository = project.GitHubUrl,
                    MergeCommitSha = implementation, JiraTicketId = "FIX-1", Status = KnowledgeSyncStates.Completed },
                new KnowledgeSyncJob { ProjectId = "privacy-test", RepositoryId = project.Id, Repository = project.GitHubUrl,
                    MergeCommitSha = newer, JiraTicketId = "FIX-2", Status = KnowledgeSyncStates.Completed });
            await db.SaveChangesAsync();
        }
        await app.Services.GetRequiredService<DeploymentKnowledgePublisher>().ProcessAsync(CancellationToken.None);
        await using var read = await database.CreateDbContextAsync();
        var synced = await read.DeploymentJobs.SingleAsync(j => j.Id == job.Id);
        Assert.True(synced.KnowledgeStatus == "Published", synced.KnowledgeError);
        Assert.True(merged);
        Assert.NotNull(published);
        Assert.DoesNotContain("internal-database", published);
        Assert.DoesNotContain("127.0.0.1", published);
        using var evidence = JsonDocument.Parse(published);
        Assert.Equal(deployed, evidence.RootElement.GetProperty("deployedCommitSha").GetString());
        var features = evidence.RootElement.GetProperty("features").EnumerateArray().ToDictionary(f => f.GetProperty("issueKey").GetString()!);
        Assert.True(features["FIX-1"].GetProperty("deployed").GetBoolean());
        Assert.False(features["FIX-2"].GetProperty("deployed").GetBoolean());
    }

    [Fact]
    public async Task ReconcilesExistingDeploymentRecordIntoContextPacksAndLatestSnapshotsIdempotently()
    {
        using var factory = new FactoryWebApplicationFactory();
        using var app = factory.WithWebHostBuilder(host => host.ConfigureAppConfiguration((_, config) =>
            config.AddInMemoryCollection(new Dictionary<string, string?> { ["Factory:Deployments:Enabled"] = "false" })));

        var deployedSha = new string('c', 40);
        var featureSha = new string('a', 40);
        var pendingFeatureSha = new string('b', 40);
        var atlasBase = new string('1', 40);
        var atlasPrHead = new string('2', 40);
        var atlasMerged = new string('3', 40);

        var project = new ProjectConfig { Name = "todo-app", KnowledgeProjectId = "todo-app", GitHubUrl = "https://github.com/fixture/todo-app" };
        var target = new DeploymentConfiguration
        {
            ProjectId = project.Id, Mode = DeploymentModes.Compose, Environment = "production", RepositoryUrl = project.GitHubUrl,
            PublishKnowledge = true, PublishUrl = false, ApplicationUrl = "http://127.0.0.1:49152/"
        };
        var job = new DeploymentJob
        {
            ProjectId = project.Id, DeploymentId = target.Id, Mode = target.Mode, TargetCommitSha = deployedSha,
            ApplicationUrl = target.ApplicationUrl, Status = "Running", VerificationStatus = "Healthy",
            KnowledgeStatus = "Published", KnowledgePullRequestNumber = 69,
            ServicesJson = JsonSerializer.Serialize(new
            {
                containers = new[] { new { name = "backend", state = "running", health = "healthy" } },
                resources = "internal-container-metrics"
            }),
            CompletedAt = 1797159521890
        };
        var histPath = $"docs/deployments/todo-app/docker-compose/{job.CreatedAt}-{job.Id:N}.json";
        var histPayload = JsonSerializer.Serialize(new
        {
            schemaVersion = "1.0",
            projectId = "todo-app",
            mode = "docker-compose",
            architecture = "Docker Compose application",
            infrastructure = "Local Docker host",
            status = "Feature Deployed",
            version = job.Id.ToString("N"),
            deployedCommitSha = deployedSha,
            timestamp = "2026-12-13T10:58:41Z",
            applicationUrl = (string?)null,
            features = new[] { new { issueKey = "TODOAPP-1", implementationCommit = featureSha, state = "Feature Available", deployed = true } }
        }) + "\n";

        var repoFiles = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["docs/knowledge.json"] = $$"""
                {
                  "schemaVersion": 1,
                  "publication": "public-reviewed-projection",
                  "revision": 26,
                  "projects": [
                    {
                      "id": "todo-app",
                      "name": "Todo App",
                      "icon": "layers",
                      "tag": "Application",
                      "state": "Active",
                      "description": "Todo app",
                      "stack": ["NET"],
                      "diagramIds": ["d1"],
                      "features": [["Todos", "Manage todos"]],
                      "modules": [["API", "REST API", "Implemented"]],
                      "roadmap": [["M1", "Phase 1", "Done"]],
                      "decisions": [["D-01", "Decision", "Rationale", "Documented"]],
                      "projectId": "todo-app",
                      "source": {
                        "repository": "fixture/todo-app",
                        "branch": "main",
                        "commit": "{{featureSha}}",
                        "version": "1.0.0",
                        "status": "Verified"
                      },
                      "details": {
                        "journeys": [{ "id": "j1", "title": "J", "summary": "S", "items": ["Step"], "refs": [{ "label": "README.md", "url": "https://github.com/fixture/todo-app/blob/main/README.md" }] }],
                        "interfaces": [{ "id": "i1", "title": "I", "summary": "S", "items": ["GET /todos"], "refs": [{ "label": "README.md", "url": "https://github.com/fixture/todo-app/blob/main/README.md" }] }],
                        "data": [{ "id": "d1", "title": "D", "summary": "S", "items": ["Todos"], "refs": [{ "label": "README.md", "url": "https://github.com/fixture/todo-app/blob/main/README.md" }] }],
                        "quality": [{ "id": "q1", "title": "Q", "summary": "S", "items": ["Tests"], "refs": [{ "label": "README.md", "url": "https://github.com/fixture/todo-app/blob/main/README.md" }] }]
                      },
                      "moduleRecords": [{ "id": "api", "name": "API", "description": "API", "evidence": "Tests", "status": "source-documented", "dependsOn": [], "relationType": "logical", "sources": [] }],
                      "featureRecords": [{ "id": "todos", "name": "Todos", "description": "Manage todos", "status": "source-documented", "moduleIds": ["api"], "rules": ["Title required"], "verification": "Tested" }],
                      "questions": [{ "q": "What is it?", "answer": "Todo app", "section": "product" }],
                      "contextPath": "knowledge/projects/todo-app/INDEX.json"
                    }
                  ],
                  "diagrams": [{ "id": "d1", "title": "Arch", "type": "System", "summary": "Arch", "width": 800, "height": 300, "nodes": [{ "id": "api", "label": "API", "sub": "Svc", "kind": "service", "x": 40, "y": 40 }], "edges": [] }],
                  "sections": [{ "id": "overview", "label": "Overview" }],
                  "history": [{ "revision": 26, "title": "Rev 26", "description": "Baseline", "source": "{{featureSha}}" }],
                  "protocol": []
                }
                """,
            ["PROJECTS.json"] = $$"""
                {
                  "schemaVersion": "1.0",
                  "visibility": "public-projection",
                  "executionEnabled": false,
                  "projects": [
                    {
                      "id": "todo-app",
                      "routeId": "todo-app",
                      "source": "fixture/todo-app",
                      "branch": "main",
                      "sourceCommit": "{{featureSha}}",
                      "knowledgeRevision": 26,
                      "projection": "docs/knowledge.json",
                      "executionEnabled": false,
                      "contextIndex": "knowledge/projects/todo-app/INDEX.json"
                    }
                  ]
                }
                """,
            [histPath] = histPayload
        };

        var pendingBlobs = new Dictionary<string, string>();
        var pendingCommitFiles = new Dictionary<string, string>();
        var prCount = 0;
        var merged = false;
        factory.GitHubMock.CustomResponder = async (request, ct) =>
        {
            var route = Uri.UnescapeDataString(request.RequestUri!.AbsolutePath);
            var method = request.Method.Method;
            if (route.Contains("/todo-app/compare/", StringComparison.Ordinal))
                return Body(new { status = "ahead" });
            route = route["/repos/fixture/atlas".Length..];
            if (route == "")
                return Body(new { id = 42, default_branch = "main" });
            if (route == "/git/ref/heads/main")
                return Body(new { @object = new { sha = merged ? atlasMerged : atlasBase } });
            if (route.StartsWith("/git/ref/heads/knowledge-production/", StringComparison.Ordinal))
                return Body(new { @object = new { sha = atlasPrHead } });
            if (route == "/pulls" && method == "GET")
                return Body(Array.Empty<object>());
            if (route.StartsWith("/git/trees/", StringComparison.Ordinal) && method == "GET")
                return Body(new { tree = repoFiles.Keys.Select(p => new { path = p, type = "blob", sha = atlasBase, size = 100 }).ToArray() });
            if (route == "/git/refs" && method == "POST")
                return Body(new { });
            if (route == $"/git/commits/{atlasBase}")
                return Body(new { tree = new { sha = atlasBase } });
            if (route == "/git/blobs" && method == "POST")
            {
                var body = await request.Content!.ReadFromJsonAsync<JsonElement>(ct);
                var blobSha = "blob_" + pendingBlobs.Count;
                pendingBlobs[blobSha] = Encoding.UTF8.GetString(Convert.FromBase64String(body.GetProperty("content").GetString()!));
                return Body(new { sha = blobSha });
            }
            if (route == "/git/trees" && method == "POST")
            {
                var body = await request.Content!.ReadFromJsonAsync<JsonElement>(ct);
                foreach (var entry in body.GetProperty("tree").EnumerateArray())
                    pendingCommitFiles[entry.GetProperty("path").GetString()!] = pendingBlobs[entry.GetProperty("sha").GetString()!];
                return Body(new { sha = atlasPrHead });
            }
            if (route == "/git/commits" && method == "POST")
                return Body(new { sha = atlasPrHead });
            if (route.StartsWith("/git/refs/heads/", StringComparison.Ordinal) && method == "PATCH")
                return Body(new { });
            if (route == "/pulls" && method == "POST")
            {
                prCount++;
                return Body(new { number = 70, html_url = "https://github.com/fixture/atlas/pull/70", state = "open", head = new { sha = atlasPrHead } });
            }
            if (route == $"/commits/{atlasPrHead}/check-runs")
                return Body(new { check_runs = new[] { new { name = "Requirement contracts", status = "completed", conclusion = "success" } } });
            if (route == "/pulls/70/merge")
            {
                merged = true;
                foreach (var kv in pendingCommitFiles)
                    repoFiles[kv.Key] = kv.Value;
                return Body(new { merged = true, sha = atlasMerged });
            }
            if (route.StartsWith("/contents/", StringComparison.Ordinal))
            {
                var p = route["/contents/".Length..];
                if (repoFiles.TryGetValue(p, out var content))
                    return Body(new { encoding = "base64", content = Convert.ToBase64String(Encoding.UTF8.GetBytes(content)) });
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        };

        var database = app.Services.GetRequiredService<IDbContextFactory<FactoryCentralDbContext>>();
        await using (var db = await database.CreateDbContextAsync())
        {
            var vaults = app.Services.GetRequiredService<FactoryVaultRegistry>();
            var credential = new GitHubCredential { Name = "fixture-atlas" };
            credential.ProtectedToken = vaults.GitHubCredentials.Protect(credential.Id, "fixture-credential-not-real");
            db.GitHubCredentials.Add(credential);
            db.RequirementSources.Add(new RequirementSourceConfig { RepoOwner = "fixture", RepoName = "atlas", ExpectedRepositoryId = 42, CredentialId = credential.Id });
            db.Projects.Add(project);
            db.DeploymentConfigurations.Add(target);
            db.DeploymentJobs.Add(job);
            db.KnowledgeSyncJobs.AddRange(
                new KnowledgeSyncJob { ProjectId = "todo-app", RepositoryId = project.Id, Repository = project.GitHubUrl,
                    MergeCommitSha = featureSha, JiraTicketId = "TODOAPP-1", Status = KnowledgeSyncStates.Completed },
                new KnowledgeSyncJob { ProjectId = "todo-app", RepositoryId = project.Id, Repository = project.GitHubUrl,
                    MergeCommitSha = pendingFeatureSha, JiraTicketId = "TODOAPP-2", Status = KnowledgeSyncStates.Completed });
            await db.SaveChangesAsync();
        }

        var publisher = app.Services.GetRequiredService<DeploymentKnowledgePublisher>();
        await publisher.ProcessAsync(CancellationToken.None);

        Assert.Equal(1, prCount);
        Assert.True(merged);
        Assert.True(repoFiles.ContainsKey("docs/deployments/todo-app/latest.json"));
        Assert.True(repoFiles.ContainsKey("docs/deployments/todo-app/environments/production.json"));
        Assert.True(repoFiles.ContainsKey("knowledge/projects/todo-app/production.json"));

        using var prodPack = JsonDocument.Parse(repoFiles["knowledge/projects/todo-app/production.json"]);
        Assert.Equal(deployedSha, prodPack.RootElement.GetProperty("deployedVersion").GetProperty("deployedCommitSha").GetString());
        Assert.True(prodPack.RootElement.GetProperty("includesLatestMergedSource").GetBoolean());
        Assert.False(prodPack.RootElement.GetProperty("observedRuntimeHealth").GetProperty("isLiveCheck").GetBoolean());
        Assert.Equal("Healthy", prodPack.RootElement.GetProperty("observedRuntimeHealth").GetProperty("status").GetString());
        Assert.Contains("TODOAPP-1", prodPack.RootElement.GetProperty("deployedTickets").GetProperty("tickets").EnumerateArray().Select(x => x.GetString()));
        Assert.Contains("TODOAPP-2", prodPack.RootElement.GetProperty("implementedPendingDeployTickets").EnumerateArray().Select(x => x.GetString()));
        Assert.DoesNotContain("127.0.0.1", repoFiles["knowledge/projects/todo-app/production.json"]);
        Assert.DoesNotContain("internal-container-metrics", repoFiles["knowledge/projects/todo-app/production.json"]);

        using var indexDoc = JsonDocument.Parse(repoFiles["knowledge/projects/todo-app/INDEX.json"]);
        Assert.Contains(indexDoc.RootElement.GetProperty("topics").EnumerateArray(), t => t.GetProperty("id").GetString() == "production");

        // Second sweep is idempotent (opens no duplicate PR)
        await publisher.ReconcileAllProjectsAsync(forceSweep: true, CancellationToken.None);
        Assert.Equal(1, prCount);
    }

    private static HttpResponseMessage Body(object value) => new(HttpStatusCode.OK) { Content = JsonContent.Create(value) };
}
