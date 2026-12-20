using System.Text;
using System.Text.Json;
using FactoryCentral.Infrastructure.GitHub;
using FactoryCentral.Infrastructure.Knowledge;
using FactoryCentral.Infrastructure.Onboarding;
using FactoryCentral.Infrastructure.Requirements;

namespace FactoryCentral.UnitTests;

public class KnowledgeProjectionAndAnalyzerTests
{
    private const string BaselineKnowledgeJson = """
        {
          "schemaVersion": 1,
          "publication": "public-reviewed-projection",
          "revision": 5,
          "projects": [
            {
              "id": "existing-app",
              "name": "Existing App",
              "icon": "layers",
              "tag": "Core",
              "state": "Active",
              "description": "Unrelated app",
              "stack": ["NET"],
              "diagramIds": ["existing-diag"],
              "features": [["Auth", "Sign in"]],
              "modules": [["Core", "Core logic", "Implemented"]],
              "roadmap": [["M1", "Initial", "Done"]],
              "decisions": [["D-01", "Decision", "Rationale", "Documented"]],
              "projectId": "existing-app",
              "source": {
                "repository": "org/existing-app",
                "branch": "main",
                "commit": "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa",
                "version": "1.0.0",
                "status": "Verified"
              },
              "details": {
                "journeys": [{ "id": "j1", "title": "Login", "summary": "S", "items": ["Step 1"], "refs": [{ "label": "README.md", "url": "https://github.com/org/existing-app/blob/main/README.md" }] }],
                "interfaces": [{ "id": "i1", "title": "API", "summary": "S", "items": ["GET /health"], "refs": [{ "label": "README.md", "url": "https://github.com/org/existing-app/blob/main/README.md" }] }],
                "data": [{ "id": "d1", "title": "DB", "summary": "S", "items": ["Users table"], "refs": [{ "label": "README.md", "url": "https://github.com/org/existing-app/blob/main/README.md" }] }],
                "quality": [{ "id": "q1", "title": "Tests", "summary": "S", "items": ["Unit suite"], "refs": [{ "label": "README.md", "url": "https://github.com/org/existing-app/blob/main/README.md" }] }]
              },
              "moduleRecords": [
                { "id": "core", "name": "Core", "description": "Core", "evidence": "Test", "status": "source-documented", "dependsOn": [], "relationType": "logical", "sources": [] }
              ],
              "featureRecords": [
                { "id": "auth", "name": "Auth", "description": "Sign in", "status": "source-documented", "moduleIds": ["core"], "rules": ["Must auth"], "verification": "Tested" }
              ],
              "questions": [{ "q": "How?", "answer": "JWT", "section": "product" }],
              "contextPath": "knowledge/projects/existing-app/INDEX.json"
            }
          ],
          "diagrams": [
            {
              "id": "existing-diag",
              "title": "Existing Diagram",
              "type": "System",
              "summary": "Unchanged diagram",
              "width": 900,
              "height": 300,
              "nodes": [{ "id": "api", "label": "API", "sub": "Service", "kind": "service", "x": 40, "y": 40 }],
              "edges": []
            }
          ],
          "sections": [{ "id": "overview", "label": "Overview" }],
          "history": [{ "revision": 5, "title": "Rev 5", "description": "Baseline", "source": "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa" }],
          "protocol": []
        }
        """;

    private const string BaselineProjectsJson = """
        {
          "schemaVersion": "1.0",
          "visibility": "public-projection",
          "executionEnabled": false,
          "projects": [
            {
              "id": "existing-app",
              "routeId": "existing-app",
              "source": "org/existing-app",
              "branch": "main",
              "sourceCommit": "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa",
              "knowledgeRevision": 5,
              "projection": "docs/knowledge.json",
              "executionEnabled": false,
              "contextIndex": "knowledge/projects/existing-app/INDEX.json"
            }
          ]
        }
        """;

    [Fact]
    public void ApplyIncrementalUpdate_BootstrapsNewProject_PreservesExistingAndValidatesPacks()
    {
        var patch = new KnowledgePatchDto(
            SummaryNote: "Added Todo creation endpoint",
            ChangedSections: ["Product Features", "API Documentation", "Version History", "Context Packs"],
            ProductFeatures: [new KnowledgeFeaturePatch("create-todo", "Create Todo", "POST /api/todos creates persistent todo item", "source-documented", ["backend-api"], ["Title required"])],
            Modules: [new KnowledgeModulePatch("backend-api", "Todo API", "Controllers and validation", "Merged PR #1", "source-documented", [], ["Controllers/TodosController.cs"])],
            Details: [new KnowledgeDetailPatch("interfaces", "create-todo-api", "Create Todo Endpoint", "REST API", ["POST /api/todos returns 201"], ["Controllers/TodosController.cs"])]);

        var sha1 = "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";
        var (kJson, pJson, packs) = KnowledgeProjectionEngine.ApplyIncrementalUpdate(
            BaselineKnowledgeJson, BaselineProjectsJson,
            "todo-app", "Todo App", "org/todo-app", "main", sha1, true,
            "TODOAPP-1", 1, null, patch, ["Todo App Phase 1"]);

        var (valid, errors) = KnowledgeProjectionEngine.ValidateKnowledgeModelAndRegistry(kJson, pJson, packs);
        Assert.True(valid, string.Join("; ", errors));

        // Both projects present, existing-app untouched & diagram preserved
        using var kDoc = JsonDocument.Parse(kJson);
        Assert.Equal(6, kDoc.RootElement.GetProperty("revision").GetInt32());
        Assert.Equal(6, kDoc.RootElement.GetProperty("history")[0].GetProperty("revision").GetInt32());
        var projects = kDoc.RootElement.GetProperty("projects").EnumerateArray().ToList();
        Assert.Equal(2, projects.Count);
        Assert.Equal("aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa", projects[0].GetProperty("source").GetProperty("commit").GetString());
        Assert.Equal(sha1, projects[1].GetProperty("source").GetProperty("commit").GetString());

        // Generated context packs exist for both projects
        Assert.True(packs.ContainsKey("knowledge/projects/todo-app/INDEX.json"));
        Assert.True(packs.ContainsKey("knowledge/projects/todo-app/product.json"));
        Assert.True(packs.ContainsKey("knowledge/projects/todo-app/technical.json"));
        Assert.Contains("Create Todo", packs["knowledge/projects/todo-app/product.json"]);

        // Re-applying same feature ID updates cleanly without duplicate featureRecords
        var sha2 = "cccccccccccccccccccccccccccccccccccccccc";
        var patch2 = patch with { SummaryNote = "Refined Todo creation validation" };
        var (kJson2, pJson2, packs2) = KnowledgeProjectionEngine.ApplyIncrementalUpdate(
            kJson, pJson, "todo-app", "Todo App", "org/todo-app", "main", sha2, true,
            "TODOAPP-2", 2, null, patch2, ["Todo App Phase 1"]);
        Assert.True(KnowledgeProjectionEngine.ValidateKnowledgeModelAndRegistry(kJson2, pJson2, packs2).Valid);

        using var kDoc2 = JsonDocument.Parse(kJson2);
        var todoProj = kDoc2.RootElement.GetProperty("projects")[1];
        Assert.Single(todoProj.GetProperty("featureRecords").EnumerateArray());
    }

    [Fact]
    public void ScanSensitiveContent_BlocksTokensPasswordsAndPrivateKeys()
    {
        var tokenFindings = KnowledgeProjectionEngine.ScanSensitiveContent("config token=ghp_1234567890abcdefghij123456");
        Assert.NotEmpty(tokenFindings);

        var jiraFindings = KnowledgeProjectionEngine.ScanSensitiveContent("ATATT3xFfGF0123456789abcdefABCDEF");
        Assert.NotEmpty(jiraFindings);

        var pemFindings = KnowledgeProjectionEngine.ScanSensitiveContent("-----BEGIN RSA PRIVATE KEY-----\nabc");
        Assert.NotEmpty(pemFindings);

        var passFindings = KnowledgeProjectionEngine.ScanSensitiveContent("Password=SuperSecret123!;Data Source=db");
        Assert.NotEmpty(passFindings);

        var bearerJwt = KnowledgeProjectionEngine.ScanSensitiveContent("Authorization: Bearer eyJhbGciOiJIUzI1NiIsInR5cCI6IkpXVCJ9.eyJzdWIiOiIxMjMifQ.sig123");
        Assert.Contains("Bearer token detected", bearerJwt);

        var bearerHex = KnowledgeProjectionEngine.ScanSensitiveContent("Authorization: Bearer abc123def4567890");
        Assert.Contains("Bearer token detected", bearerHex);

        Assert.Empty(KnowledgeProjectionEngine.ScanSensitiveContent(
            "Public feature summary: Users can filter todos by completion status via GET /api/todos with Bearer authentication or Bearer token headers (Bearer token detected)."));
    }

    [Fact]
    public void SynthesizePatchFromDiff_GroundsInMergedFilesWhenSummaryMissing()
    {
        var diff = new GitHubClientService.GitCompareResult(
            true, "commit", 1, 0, "dddddddddddddddddddddddddddddddddddddddd",
            [],
            [
                new GitHubClientService.GitChangedFileSummary("backend/Controllers/TodosController.cs", "modified", 20, 2, "+[HttpPatch]"),
                new GitHubClientService.GitChangedFileSummary("backend/Tests/TodoTests.cs", "added", 30, 0, "+[Fact]")
            ],
            null);

        var input = new KnowledgeAnalysisInput(
            "todo-app", "Todo App", "TODOAPP-8", "TASK-004",
            "[TASK-004] Implement Todo Completion API", "Toggle todo completion",
            ["Completion updates IsCompleted flag"], "org/todo-app", 8,
            "dddddddddddddddddddddddddddddddddddddddd", null, diff, "{}", true);

        var patch = WorkerKnowledgeAnalyzer.SynthesizePatchFromDiff(input);
        Assert.Contains("Product Features", patch.ChangedSections);
        Assert.Contains("API Documentation", patch.ChangedSections);
        Assert.Contains("Business Rules", patch.ChangedSections);
        Assert.Contains("TodosController.cs", patch.ProductFeatures![0].Description);
    }

    [Fact]
    public void WorkerKnowledgeAnalyzer_ExtractsTaggedJsonFromWorkerResponse()
    {
        var raw = """
            Thinking complete.
            <KNOWLEDGE_PATCH_JSON>
            {
              "summaryNote": "Added dark mode toggle",
              "changedSections": ["Product Features", "Version History", "Context Packs"],
              "productFeatures": [
                {
                  "id": "dark-mode",
                  "name": "Dark Mode",
                  "description": "Switches theme and persists choice",
                  "status": "source-documented",
                  "moduleIds": ["frontend-ui"],
                  "rules": ["Theme persists across reloads"],
                  "verification": "Verified in PR #9"
                }
              ]
            }
            </KNOWLEDGE_PATCH_JSON>
            """;

        Assert.True(WorkerKnowledgeAnalyzer.TryExtractPatch(raw, out var patch));
        Assert.NotNull(patch);
        Assert.Equal("Added dark mode toggle", patch!.SummaryNote);
        Assert.Single(patch.ProductFeatures!);
        Assert.Equal("dark-mode", patch.ProductFeatures![0].Id);
    }

    [Fact]
    public void JiraSyncSnapshotValidator_ValidatesSchema12PrLinksAndProgress()
    {
        var raw = File.ReadAllBytes(Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "tests", "Fixtures", "personal-expense-tracker-v1.json")));
        var approved = ApprovedRequirementValidator.ValidatePayloadBytes(raw).Parsed!;
        var tasks = approved.Tasks.Select((t, i) => new JiraSyncTaskEntry(
            t.Id, $"PERSONAL-{i + 1}", i == 0 ? "Done" : "To Do",
            i == 0 ? "https://github.com/org/expense/pull/1" : null,
            i == 0 ? new string('e', 40) : null)).ToArray();
        var links = approved.Tasks.SelectMany(t => t.DependsOn.Select(d => new JiraSyncLinkEntry(d, t.Id))).ToArray();

        var snap = new PublicJiraSyncSnapshot(
            "1.2", approved.ProjectId, approved.RequirementId, approved.Version, approved.PayloadHash,
            2, "2026-12-13T09:00:00Z", "https://example.atlassian.net/browse/PERSONAL",
            tasks, links, "complete", new JiraImplementationProgress(13, 1, 0, 12, 8));

        var json = JiraSyncSnapshotValidator.Serialize(snap);
        var (ok, _, errs) = JiraSyncSnapshotValidator.ValidateJson(json, approved.ProjectId, approved);
        Assert.True(ok, string.Join("; ", errs));

        // Bad PR URL must fail validation
        var bad = snap with
        {
            Tasks = [tasks[0] with { PrUrl = "https://not-github.local/pull/1" }, .. tasks[1..]]
        };
        Assert.False(JiraSyncSnapshotValidator.ValidateJson(JiraSyncSnapshotValidator.Serialize(bad), approved.ProjectId, approved).Valid);
    }

    [Fact]
    public void ApplyProductionProjection_AndIncrementalUpdate_MaintainProductionPacksAndDrift()
    {
        var prodPayload = System.Text.Json.Nodes.JsonNode.Parse("""
            {
              "updatedAt": "2026-12-13T11:00:00Z",
              "deployedVersion": {
                "mode": "docker-compose",
                "environment": "production",
                "version": "job1",
                "deployedCommitSha": "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa",
                "deployedAt": "2026-12-13T11:00:00Z",
                "applicationUrl": null,
                "sourceCommitMatchesDeployed": true,
                "includesLatestMergedSource": true
              },
              "lastDeploymentOutcome": {
                "status": "Running",
                "mode": "docker-compose",
                "environment": "production",
                "version": "job1",
                "deployedCommitSha": "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa",
                "timestamp": "2026-12-13T11:00:00Z"
              },
              "observedRuntimeHealth": {
                "status": "Healthy",
                "lastObservedAt": "2026-12-13T11:00:00Z",
                "isLiveCheck": false,
                "services": [{ "name": "api", "state": "running", "health": "healthy" }]
              },
              "features": {
                "implementedTickets": ["EXIST-1"],
                "deployedTickets": ["EXIST-1"],
                "implementedPendingDeployTickets": []
              },
              "environments": {},
              "recentRecords": [],
              "snapshotPath": "docs/deployments/existing-app/latest.json"
            }
            """)!.AsObject();

        var (found, kJson, pJson, packs, nextRev) = KnowledgeProjectionEngine.ApplyProductionProjection(
            BaselineKnowledgeJson, BaselineProjectsJson, "existing-app", prodPayload,
            "Existing App: Production docker-compose Running",
            "Reconciled production deployment state.",
            "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa");

        Assert.True(found);
        Assert.Equal(6, nextRev);
        var (valid, errors) = KnowledgeProjectionEngine.ValidateKnowledgeModelAndRegistry(kJson, pJson, packs);
        Assert.True(valid, string.Join("; ", errors));

        using var idxDoc = JsonDocument.Parse(packs["knowledge/projects/existing-app/INDEX.json"]);
        Assert.Contains(idxDoc.RootElement.GetProperty("topics").EnumerateArray(), t => t.GetProperty("id").GetString() == "production");
        Assert.True(idxDoc.RootElement.GetProperty("productionSummary").GetProperty("sourceCommitMatchesDeployed").GetBoolean());
        Assert.False(idxDoc.RootElement.GetProperty("productionSummary").GetProperty("isLiveCheck").GetBoolean());

        using var prodDoc = JsonDocument.Parse(packs["knowledge/projects/existing-app/production.json"]);
        Assert.False(prodDoc.RootElement.GetProperty("observedRuntimeHealth").GetProperty("isLiveCheck").GetBoolean());
        Assert.Equal("Healthy", prodDoc.RootElement.GetProperty("observedRuntimeHealth").GetProperty("status").GetString());

        using var opsDoc = JsonDocument.Parse(packs["knowledge/projects/existing-app/operations.json"]);
        Assert.Equal("knowledge/projects/existing-app/production.json", opsDoc.RootElement.GetProperty("production").GetProperty("productionPack").GetString());

        // Subsequent feature merge marks deployed build behind latest source and adds pending ticket
        var shaNew = new string('d', 40);
        var patch = new KnowledgePatchDto(
            SummaryNote: "Added export feature",
            ChangedSections: ["Product Features", "Version History", "Context Packs"],
            ProductFeatures: [new KnowledgeFeaturePatch("export", "Export", "CSV export", "source-documented", ["core"], ["Valid CSV"])]);

        var (kJson2, pJson2, packs2) = KnowledgeProjectionEngine.ApplyIncrementalUpdate(
            kJson, pJson, "existing-app", "Existing App", "org/existing-app", "main", shaNew, true,
            "EXIST-2", 99, null, patch, []);
        Assert.True(KnowledgeProjectionEngine.ValidateKnowledgeModelAndRegistry(kJson2, pJson2, packs2).Valid);

        using var prodDoc2 = JsonDocument.Parse(packs2["knowledge/projects/existing-app/production.json"]);
        Assert.False(prodDoc2.RootElement.GetProperty("sourceCommitMatchesDeployed").GetBoolean());
        Assert.False(prodDoc2.RootElement.GetProperty("includesLatestMergedSource").GetBoolean());
        Assert.Contains("EXIST-2", prodDoc2.RootElement.GetProperty("implementedPendingDeployTickets").EnumerateArray().Select(e => e.GetString()));
    }
}
