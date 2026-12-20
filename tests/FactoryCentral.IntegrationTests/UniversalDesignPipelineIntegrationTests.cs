using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using FactoryCentral.Application.Contracts;
using FactoryCentral.Domain.ControlCenter;
using FactoryCentral.Domain.Deployment;
using FactoryCentral.Domain.Execution;
using FactoryCentral.Domain.Requirements;
using FactoryCentral.Domain.Workers;
using FactoryCentral.Infrastructure.ControlCenter;
using FactoryCentral.Infrastructure.Execution;
using FactoryCentral.Infrastructure.GitHub;
using FactoryCentral.Infrastructure.Persistence;
using FactoryCentral.Infrastructure.Requirements;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace FactoryCentral.IntegrationTests;

public class UniversalDesignPipelineIntegrationTests : IClassFixture<FactoryWebApplicationFactory>, IDisposable
{
    private readonly FactoryWebApplicationFactory _factory;
    private readonly string _localTemp = Path.Combine(Path.GetTempPath(), $"fc-udp-int-{Guid.NewGuid():N}");

    public UniversalDesignPipelineIntegrationTests(FactoryWebApplicationFactory factory)
    {
        _factory = factory;
        Directory.CreateDirectory(_localTemp);
        ConfigureDefaultMocks();
    }

    public void Dispose()
    {
        if (Directory.Exists(_localTemp))
        {
            try { Directory.Delete(_localTemp, recursive: true); } catch { }
        }
    }

    private void ConfigureDefaultMocks()
    {
        _factory.JiraMock.RecordedRequests.Clear();
        _factory.GitHubMock.RecordedRequests.Clear();
    }

    [Fact]
    public async Task EndToEnd_SyncAndProvision_BlocksMissingAndBadHash_AllowsMultiScreenValidAndDeduplicates()
    {
        var dbFactory = _factory.Services.GetRequiredService<IDbContextFactory<FactoryCentralDbContext>>();
        var store = _factory.Services.GetRequiredService<ControlCenterStore>();
        var resolver = _factory.Services.GetRequiredService<VisualTargetResolver>();
        var provisioner = _factory.Services.GetRequiredService<JiraProvisionerService>();

        var projId = $"pilot-{Guid.NewGuid():N}"[..12];
        var jiraProjKey = "PILOT";
        var knowledgeCommit = new string('9', 40);
        var gitHubBlobs = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);

        var desktopPng = CreateTestPng(1440, 900, (17, 24, 39), (59, 130, 246));
        var mobilePng = CreateTestPng(390, 844, (248, 250, 252), (16, 185, 129));
        var desktopSha = VisualTargetResolver.ComputeSha256Hex(desktopPng);
        var mobileSha = VisualTargetResolver.ComputeSha256Hex(mobilePng);

        var manifestBytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new
        {
            designArtifactId = $"DES-{projId}-v1",
            designVersion = "1.5.0",
            title = "Universal Pilot Workbench",
            screens = new object[]
            {
                new
                {
                    screenId = "workspace",
                    name = "Main Workbench",
                    route = "/",
                    required = true,
                    acceptanceCriteria = new[] { "Header, sidebar nav, and primary workspace cards" },
                    assets = new object[]
                    {
                        new { assetId = "wb-desktop-dark", role = "mockup", path = "knowledge/design-targets/pilot/wb-desktop.png", sha256 = desktopSha, viewport = "desktop", theme = "dark", state = "default" },
                        new { assetId = "wb-mobile-light", role = "variant", path = "knowledge/design-targets/pilot/wb-mobile.png", sha256 = mobileSha, viewport = "mobile", theme = "light", state = "default" }
                    }
                }
            }
        }));
        var mfSha = VisualTargetResolver.ComputeSha256Hex(manifestBytes);
        gitHubBlobs["knowledge/design-targets/pilot/manifest.json"] = manifestBytes;
        gitHubBlobs["knowledge/design-targets/pilot/wb-desktop.png"] = desktopPng;

        WireMocks(gitHubBlobs, jiraProjKey);

        using (var db = dbFactory.CreateDbContext())
        {
            db.RequirementSources.Add(new RequirementSourceConfig
            {
                RepoOwner = "org", RepoName = "application-factory-knowledge", Branch = "main",
                IsEnabled = true
            });
            db.RequirementJiraMappings.Add(new RequirementJiraMapping
            {
                ProjectId = projId, JiraProjectKey = jiraProjKey, CreateParentEpic = true,
                InitialStatus = "To Do", EpicIssueType = "Epic", TaskIssueType = "Task", IsActive = true
            });
            db.SaveChanges();
        }

        var reqMissingImg = new IncomingRequirement
        {
            RequirementId = $"REQ-{projId}-01",
            Version = 1,
            ProjectId = projId,
            SchemaVersion = "3.0",
            Title = "Pilot UI",
            KnowledgeCommit = knowledgeCommit,
            GitHubCommitSha = knowledgeCommit,
            GitHubBlobUrl = $"https://github.com/org/application-factory-knowledge/blob/{knowledgeCommit}/requirements/{projId}.json",
            PayloadJson = JsonSerializer.Serialize(new
            {
                schemaVersion = "3.0",
                id = $"REQ-{projId}-01",
                version = 1,
                projectId = projId,
                knowledgeCommit,
                technicalRequirements = new[] { $"DESIGN_ARTIFACT_MANIFEST path=knowledge/design-targets/pilot/manifest.json sha256={mfSha}" },
                tasks = new[]
                {
                    new { id = "T1-UI", title = "Workbench UI", technicalRequirements = new[] { "DESIGN_SCREENS screens=workspace" } },
                    new { id = "T2-BACKEND", title = "API Worker", technicalRequirements = new[] { "DESIGN_SCREENS none" } }
                }
            }),
            PayloadHash = new string('a', 64),
            ProvenanceVerified = true
        };
        using (var db = dbFactory.CreateDbContext())
        {
            db.IncomingRequirements.Add(reqMissingImg);
            db.SaveChanges();
        }

        var parsedReq = BuildParsed(reqMissingImg, knowledgeCommit,
            [$"DESIGN_ARTIFACT_MANIFEST path=knowledge/design-targets/pilot/manifest.json sha256={mfSha}"],
            [("T1-UI", "Workbench UI", ["DESIGN_SCREENS screens=workspace"]), ("T2-BACKEND", "API Worker", ["DESIGN_SCREENS none"])]);

        // 1. Missing mobile image MUST FAIL provisioning with 0 Jira tickets created
        var failRes = await provisioner.ProvisionAsync(reqMissingImg, parsedReq, CancellationToken.None);
        Assert.False(failRes.Success);
        Assert.Equal(RequirementProcessingState.Rejected, failRes.FinalState);
        Assert.DoesNotContain(_factory.JiraMock.RecordedRequests, r => r.Method == HttpMethod.Post && r.Path.EndsWith("/rest/api/3/issue"));

        // 2. Now publish wrong bytes -> wrong SHA-256 MUST FAIL provisioning too
        gitHubBlobs["knowledge/design-targets/pilot/wb-mobile.png"] = CreateTestPng(390, 844, (1, 1, 1), (2, 2, 2));
        var wrongHashRes = await provisioner.ProvisionAsync(reqMissingImg, parsedReq, CancellationToken.None);
        Assert.False(wrongHashRes.Success);
        Assert.Equal(RequirementProcessingState.Rejected, wrongHashRes.FinalState);

        // 3. Publish exact verified bytes -> succeeds, creates Epic + 2 Tasks, stores binary assets, exposes via HTTP API!
        gitHubBlobs["knowledge/design-targets/pilot/wb-mobile.png"] = mobilePng;
        var okRes = await provisioner.ProvisionAsync(reqMissingImg, parsedReq, CancellationToken.None);
        Assert.True(okRes.Success, okRes.Message);
        Assert.Equal(3, okRes.TicketsCreated);

        // 4. Duplicate sync attempt MUST remain 100% idempotent
        var dupRes = await provisioner.ProvisionAsync(reqMissingImg, parsedReq, CancellationToken.None);
        Assert.True(dupRes.Success, dupRes.Message);
        Assert.Equal(0, dupRes.TicketsCreated);
        Assert.Equal(3, dupRes.AlreadyProvisionedTickets);

        // Verify authenticated Admin API endpoint serves the verified manifest & binary PNG bytes!
        using var client = _factory.CreateClient(new Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactoryClientOptions { HandleCookies = true });
        var sess0 = await client.GetFromJsonAsync<JsonElement>("/api/v1/session");
        if (sess0.GetProperty("setupRequired").GetBoolean())
            await client.PostAsJsonAsync("/api/v1/session/setup", new { username = "admin", password = "StrongPassword123!" });
        else if (!sess0.TryGetProperty("authenticated", out var authEl) || !authEl.GetBoolean())
            await client.PostAsJsonAsync("/api/v1/session/login", new { username = "admin", password = "StrongPassword123!" });
        var sess1 = await client.GetAsync("/api/v1/session");
        var xsrfLine = sess1.Headers.GetValues("Set-Cookie").First(s => s.StartsWith("XSRF-TOKEN="));
        client.DefaultRequestHeaders.Add("X-XSRF-TOKEN", Uri.UnescapeDataString(xsrfLine.Split(';')[0]["XSRF-TOKEN=".Length..]));

        var designResp = await client.GetAsync($"/api/v2/requirements/incoming/{reqMissingImg.Id}/design-artifact");
        Assert.Equal(HttpStatusCode.OK, designResp.StatusCode);
        var designJson = await designResp.Content.ReadFromJsonAsync<JsonElement>();
        var artifactId = designJson.GetProperty("id").GetString()!;
        Assert.Equal("1.5.0", designJson.GetProperty("designVersion").GetString());
        Assert.True(designJson.GetProperty("hasImageAssets").GetBoolean());

        var imgResp = await client.GetAsync($"/api/v2/quality-gates/design-artifacts/{Uri.EscapeDataString(artifactId)}/assets/wb-desktop-dark");
        Assert.Equal(HttpStatusCode.OK, imgResp.StatusCode);
        Assert.Equal("image/png", imgResp.Content.Headers.ContentType?.MediaType);
        var servedBytes = await imgResp.Content.ReadAsByteArrayAsync();
        Assert.Equal(desktopSha, VisualTargetResolver.ComputeSha256Hex(servedBytes));

        // Ensure resolved target attaches image bytes cleanly for T1-UI and returns null for T2-BACKEND
        var t1Target = await resolver.ResolveForTaskAsync("T1-UI", jiraIssueKey("T1-UI"), null, CancellationToken.None);
        var t2Target = await resolver.ResolveForTaskAsync("T2-BACKEND", jiraIssueKey("T2-BACKEND"), null, CancellationToken.None);
        Assert.NotNull(t1Target);
        Assert.Equal(2, t1Target!.BoundAssets!.Count);
        Assert.Null(t2Target);

        string jiraIssueKey(string tid)
        {
            using var db = dbFactory.CreateDbContext();
            return db.RequirementJiraTickets.Single(t => t.RequirementId == reqMissingImg.RequirementId && t.TaskId == tid).JiraIssueKey;
        }
    }

    [Fact]
    public async Task PlaywrightVisualRunner_ComparesScreenshotsAgainstApprovedPngs_RejectsBlankUiAndPassesRealUi()
    {
        var runnerPath = Path.Combine(AppContext.BaseDirectory, "Execution", "Scripts", "visual-qa-runner.mjs");
        Assert.True(File.Exists(runnerPath), $"Runner missing at {runnerPath}");

        var refPng = CreateTestPng(1280, 720, (15, 23, 42), (37, 99, 235));
        var refPath = Path.Combine(_localTemp, "ref-dashboard.png");
        await File.WriteAllBytesAsync(refPath, refPng);

        // Start a lightweight embedded HTTP static SPA server representing two PR builds:
        //  1) visually incomplete/blank screen (fails even if build passes!)
        //  2) complete layout matching approved dark surface + header/nav/main/card geometry
        var serveMode = "blank";
        using var listener = new HttpListener();
        var port = GetFreePort();
        var appUrl = $"http://127.0.0.1:{port}";
        listener.Prefixes.Add($"{appUrl}/");
        listener.Start();

        using var cts = new CancellationTokenSource();
        var serverTask = Task.Run(async () =>
        {
            while (!cts.Token.IsCancellationRequested)
            {
                try
                {
                    var ctx = await listener.GetContextAsync();
                    var html = serveMode == "blank"
                        ? "<!doctype html><html><body style='background:#ffffff;margin:0'></body></html>"
                        : """
                          <!doctype html>
                          <html>
                          <body style="margin:0;background:#0f172a;color:#e2e8f0;font-family:sans-serif">
                            <header style="height:120px;background:#2563eb;display:flex;align-items:center;padding:0 24px">
                              <h1>Analytics Workbench</h1>
                            </header>
                            <div style="display:flex;min-height:600px">
                              <nav style="width:220px;background:#1e293b;padding:16px">Dashboard / Orders / Settings</nav>
                              <main style="flex:1;padding:24px">
                                <div class="card" style="background:#2563eb;padding:32px;border-radius:8px;min-height:140px">
                                  Approved Live Telemetry Card Grid — All Screen Variants Active
                                </div>
                              </main>
                            </div>
                          </body>
                          </html>
                          """;
                    var buf = Encoding.UTF8.GetBytes(html);
                    ctx.Response.ContentType = "text/html; charset=utf-8";
                    ctx.Response.ContentLength64 = buf.Length;
                    await ctx.Response.OutputStream.WriteAsync(buf, cts.Token);
                    ctx.Response.Close();
                }
                catch { break; }
            }
        });

        try
        {
            // 1. Run Visual QA on visually incomplete/blank UI -> MUST FAIL!
            var badArtDir = Path.Combine(_localTemp, "vqa-bad");
            var badCfgPath = Path.Combine(_localTemp, "bad-cfg.json");
            await File.WriteAllTextAsync(badCfgPath, JsonSerializer.Serialize(new
            {
                appUrl,
                targetId = "pilot-dash",
                artifactDir = badArtDir,
                taskId = "T1",
                issueKey = "PLT-1",
                headSha = new string('a', 40),
                baseSha = new string('b', 40),
                payloadHash = new string('c', 64),
                specSha256 = new string('d', 64),
                referenceSha256 = VisualTargetResolver.ComputeSha256Hex(refPng),
                requirementId = "REQ-PLT-1",
                captureRunId = "run-bad",
                workerId = "dev-worker",
                reviewerId = "qa-worker",
                independentReview = true,
                boundScreens = new[] { new { screenId = "dashboard", name = "Dashboard", route = "/", required = true } },
                referenceImages = new[]
                {
                    new
                    {
                        screenId = "dashboard", route = "/", assetId = "dash-dark", role = "mockup",
                        viewport = "desktop", width = 1280, height = 720, theme = "dark", state = "default",
                        mediaType = "image/png", required = true, localPath = refPath,
                        archiveRelativePath = "references/dashboard/dash-dark.png"
                    }
                },
                thresholds = new { maxMeanPixelDiffRatio = 0.65, minLuminanceVariance = 4.0, minStructuralSimilarity = 0.35 }
            }));

            var (badExit, badOut) = await RunNodeAsync(runnerPath, badCfgPath);
            Assert.NotEqual(0, badExit);
            var badJson = ExtractLastJsonObject(badOut);
            Assert.Equal("NEED_FIX", badJson.GetProperty("verdict").GetString());
            Assert.Equal(0, badJson.GetProperty("passedCases").GetInt32());

            // 2. Switch server to complete UI matching approved PNG colors/regions -> MUST PASS + create comparison PNG!
            serveMode = "complete";
            var goodArtDir = Path.Combine(_localTemp, "vqa-good");
            var goodCfgPath = Path.Combine(_localTemp, "good-cfg.json");
            await File.WriteAllTextAsync(goodCfgPath, JsonSerializer.Serialize(new
            {
                appUrl,
                targetId = "pilot-dash",
                artifactDir = goodArtDir,
                taskId = "T1",
                issueKey = "PLT-1",
                headSha = new string('a', 40),
                baseSha = new string('b', 40),
                payloadHash = new string('c', 64),
                specSha256 = new string('d', 64),
                referenceSha256 = VisualTargetResolver.ComputeSha256Hex(refPng),
                requirementId = "REQ-PLT-1",
                captureRunId = "run-good",
                workerId = "dev-worker",
                reviewerId = "qa-worker",
                independentReview = true,
                boundScreens = new[] { new { screenId = "dashboard", name = "Dashboard", route = "/", required = true } },
                referenceImages = new[]
                {
                    new
                    {
                        screenId = "dashboard", route = "/", assetId = "dash-dark", role = "mockup",
                        viewport = "desktop", width = 1280, height = 720, theme = "dark", state = "default",
                        mediaType = "image/png", required = true, localPath = refPath,
                        archiveRelativePath = "references/dashboard/dash-dark.png"
                    }
                },
                thresholds = new { maxMeanPixelDiffRatio = 0.65, minLuminanceVariance = 4.0, minStructuralSimilarity = 0.35 }
            }));

            var (goodExit, goodOut) = await RunNodeAsync(runnerPath, goodCfgPath);
            Assert.Equal(0, goodExit);
            var goodJson = ExtractLastJsonObject(goodOut);
            Assert.Equal("PASS", goodJson.GetProperty("verdict").GetString());
            Assert.Equal(1, goodJson.GetProperty("imagesCompared").GetInt32());
            Assert.Equal(1, goodJson.GetProperty("screensExpected").GetInt32());
            Assert.Equal(1, goodJson.GetProperty("screensVerified").GetInt32());
            Assert.True(Directory.GetFiles(goodArtDir, "compare_*.png").Length > 0);
        }
        finally
        {
            cts.Cancel();
            listener.Stop();
            await Task.WhenAny(serverTask, Task.Delay(1000));
        }
    }

    private void WireMocks(Dictionary<string, byte[]> gitHubBlobs, string jiraKey)
    {
        var issueSeq = 1;
        _factory.JiraMock.CustomResponder = async (req, ct) =>
        {
            var path = req.RequestUri?.AbsolutePath ?? "";
            var body = req.Content is null ? "" : await req.Content.ReadAsStringAsync(ct);
            if (path.EndsWith("/statuses", StringComparison.Ordinal))
                return Json("""[{"name":"Task","statuses":[{"name":"To Do"},{"name":"In Progress"}]}]""");
            if (path.EndsWith("/issueLinkType", StringComparison.Ordinal))
                return Json("""{"issueLinkTypes":[{"name":"Blocks","inward":"is blocked by","outward":"blocks"}]}""");
            if (path.Contains("/rest/api/3/project/", StringComparison.Ordinal))
                return Json($$"""{"id":"101","key":"{{jiraKey}}","name":"{{jiraKey}}","issueTypes":[{"id":"1","name":"Epic"},{"id":"2","name":"Task"}]}""");
            if (path.Contains("/search/jql", StringComparison.Ordinal))
                return Json("""{"issues":[]}""");
            if (req.Method == HttpMethod.Post && path.EndsWith("/rest/api/3/issue", StringComparison.Ordinal))
            {
                var k = $"{jiraKey}-{issueSeq++}";
                return Json($$"""{"id":"{{issueSeq}}","key":"{{k}}"}""", HttpStatusCode.Created);
            }
            if (req.Method == HttpMethod.Post && path.EndsWith("/issueLink", StringComparison.Ordinal))
                return new HttpResponseMessage(HttpStatusCode.Created);
            return Json("{}");
        };

        _factory.GitHubMock.CustomResponder = (req, _) =>
        {
            var path = req.RequestUri?.AbsolutePath ?? "";
            if (path.Contains("/git/trees/", StringComparison.Ordinal))
                return Task.FromResult(Json("""{"tree":[]}"""));

            var marker = "/contents/";
            var idx = path.IndexOf(marker, StringComparison.Ordinal);
            if (idx >= 0)
            {
                var rawRel = Uri.UnescapeDataString(path[(idx + marker.Length)..]);
                if (gitHubBlobs.TryGetValue(rawRel, out var bytes))
                {
                    var b64 = Convert.ToBase64String(bytes);
                    var payload = JsonSerializer.Serialize(new
                    {
                        type = "file",
                        encoding = "base64",
                        size = bytes.Length,
                        sha = VisualTargetResolver.ComputeSha256Hex(bytes)[..40],
                        content = b64
                    });
                    return Task.FromResult(Json(payload));
                }
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
            }
            return Task.FromResult(Json("{}"));
        };
    }

    private static HttpResponseMessage Json(string raw, HttpStatusCode code = HttpStatusCode.OK) =>
        new(code) { Content = new StringContent(raw, Encoding.UTF8, "application/json") };

    private static int GetFreePort()
    {
        var l = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        l.Start();
        var port = ((IPEndPoint)l.LocalEndpoint).Port;
        l.Stop();
        return port;
    }

    private static async Task<(int ExitCode, string Output)> RunNodeAsync(string scriptPath, string cfgPath)
    {
        var psi = new System.Diagnostics.ProcessStartInfo
        {
            FileName = "node",
            Arguments = $"\"{scriptPath}\" \"{cfgPath}\"",
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false
        };
        using var proc = System.Diagnostics.Process.Start(psi)!;
        var stdout = await proc.StandardOutput.ReadToEndAsync();
        var stderr = await proc.StandardError.ReadToEndAsync();
        await proc.WaitForExitAsync();
        return (proc.ExitCode, stdout + "\n" + stderr);
    }

    private static JsonElement ExtractLastJsonObject(string text)
    {
        var start = text.IndexOf('{');
        var end = text.LastIndexOf('}');
        Assert.True(start >= 0 && end > start, $"Expected JSON output, got:\n{text}");
        using var doc = JsonDocument.Parse(text[start..(end + 1)]);
        return doc.RootElement.Clone();
    }

    private static ParsedApprovedRequirement BuildParsed(
        IncomingRequirement req, string commit, string[] techReqs, (string Id, string Title, string[] TechReqs)[] tasks)
    {
        return new ParsedApprovedRequirement(
            "3.0", req.RequirementId, req.Version, null, req.ProjectId,
            "https://github.com/org/app", new string('1', 40), commit, 1,
            req.Title, "Verify pipeline", ["UI"], ["None"], ["FR-1"], techReqs, ["web"], [],
            ["Visual match"], ["Playwright"],
            tasks.Select(t => new ParsedApprovedTask(t.Id, "feature", t.Title, t.Title, t.Title, ["UI"], t.TechReqs, ["web"], [], ["Matches design"], ["Playwright"])).ToArray(),
            "approved", req.PayloadHash,
            new ParsedApprovalMetadata("chatgpt-review", "2026-12-19T12:00:00Z", "Approved", req.PayloadHash));
    }

    private static byte[] CreateTestPng(int width, int height, (byte R, byte G, byte B) bg, (byte R, byte G, byte B) accent)
    {
        using var ms = new MemoryStream();
        ms.Write([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]);
        Span<byte> ihdr = stackalloc byte[13];
        System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(ihdr[..4], width);
        System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(ihdr[4..8], height);
        ihdr[8] = 8; ihdr[9] = 2;
        WriteChunk(ms, "IHDR", ihdr.ToArray());

        using var raw = new MemoryStream();
        using (var zlib = new System.IO.Compression.ZLibStream(raw, System.IO.Compression.CompressionLevel.Fastest, leaveOpen: true))
        {
            var r1 = new byte[1 + width * 3];
            var r2 = new byte[1 + width * 3];
            for (var x = 0; x < width; x++)
            {
                var p = 1 + x * 3;
                r1[p] = bg.R; r1[p + 1] = bg.G; r1[p + 2] = bg.B;
                r2[p] = accent.R; r2[p + 1] = accent.G; r2[p + 2] = accent.B;
            }
            for (var y = 0; y < height; y++)
                zlib.Write((y < height / 6 || (y > height / 3 && y < height / 2)) ? r2 : r1);
        }
        WriteChunk(ms, "IDAT", raw.ToArray());
        WriteChunk(ms, "IEND", []);
        return ms.ToArray();
    }

    private static void WriteChunk(Stream s, string t, byte[] d)
    {
        Span<byte> len = stackalloc byte[4];
        System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(len, d.Length);
        s.Write(len);
        var tb = Encoding.ASCII.GetBytes(t);
        s.Write(tb);
        s.Write(d);
        uint crc = 0xFFFFFFFF;
        foreach (var b in tb) { crc ^= b; for (var i = 0; i < 8; i++) crc = (crc & 1) != 0 ? (crc >> 1) ^ 0xEDB88320u : crc >> 1; }
        foreach (var b in d) { crc ^= b; for (var i = 0; i < 8; i++) crc = (crc & 1) != 0 ? (crc >> 1) ^ 0xEDB88320u : crc >> 1; }
        Span<byte> cb = stackalloc byte[4];
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(cb, ~crc);
        s.Write(cb);
    }
}
