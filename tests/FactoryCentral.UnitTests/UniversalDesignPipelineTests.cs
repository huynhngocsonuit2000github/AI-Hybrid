using System.Buffers.Binary;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using FactoryCentral.Application.Contracts;
using FactoryCentral.Domain.ControlCenter;
using FactoryCentral.Domain.Execution;
using FactoryCentral.Domain.Requirements;
using FactoryCentral.Domain.Workers;
using FactoryCentral.Infrastructure.Connectivity;
using FactoryCentral.Infrastructure.ControlCenter;
using FactoryCentral.Infrastructure.Execution;
using FactoryCentral.Infrastructure.Git;
using FactoryCentral.Infrastructure.GitHub;
using FactoryCentral.Infrastructure.Jira;
using FactoryCentral.Infrastructure.Persistence;
using FactoryCentral.Infrastructure.Providers;
using FactoryCentral.Infrastructure.Requirements;
using FactoryCentral.Infrastructure.Security;
using FactoryCentral.Infrastructure.Workers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;

namespace FactoryCentral.UnitTests;

public class UniversalDesignPipelineTests : IDisposable
{
    private readonly string _tempRoot = Path.Combine(Path.GetTempPath(), $"fc-udp-{Guid.NewGuid():N}");
    private readonly string _dbPath;
    private readonly DbContextOptions<FactoryCentralDbContext> _dbOpts;
    private readonly TestDbFactory _dbFactory;
    private readonly IConfiguration _config;
    private readonly FactoryVaultRegistry _vaults;

    public UniversalDesignPipelineTests()
    {
        Directory.CreateDirectory(_tempRoot);
        _dbPath = Path.Combine(_tempRoot, "test.db");
        _dbOpts = new DbContextOptionsBuilder<FactoryCentralDbContext>().UseSqlite($"Data Source={_dbPath}").Options;
        _dbFactory = new TestDbFactory(_dbOpts);
        using var db = _dbFactory.CreateDbContext();
        db.Database.EnsureCreated();

        _config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Factory:DataDir"] = _tempRoot,
            ["Factory:ApiKey"] = "unit-test-runner-key-0123456789abcdef",
            ["Factory:KnowledgeRepositoryUrl"] = "https://github.com/org/application-factory-knowledge",
            ["Factory:JiraBaseUrl"] = "https://mock-jira.example.com",
            ["Factory:JiraEmail"] = "bot@example.com",
            ["Factory:JiraApiToken"] = "mock-token-not-real"
        }).Build();
        _vaults = new FactoryVaultRegistry(_config);
    }

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        if (Directory.Exists(_tempRoot))
        {
            try { Directory.Delete(_tempRoot, recursive: true); } catch { }
        }
    }

    [Theory]
    [InlineData("../secret.png", DesignArtifactErrorCodes.PathUnsafe)]
    [InlineData("knowledge/../../etc/passwd.png", DesignArtifactErrorCodes.PathUnsafe)]
    [InlineData("knowledge\\targets\\a.png", DesignArtifactErrorCodes.PathUnsafe)]
    [InlineData("/etc/passwd.png", DesignArtifactErrorCodes.PathUnsafe)]
    [InlineData("C:\\evil\\img.png", DesignArtifactErrorCodes.OriginUnauthorized)]
    [InlineData("https://evil.example/evil.png", DesignArtifactErrorCodes.OriginUnauthorized)]
    [InlineData("http://169.254.169.254/latest/meta-data/a.png", DesignArtifactErrorCodes.OriginUnauthorized)]
    [InlineData("file:///etc/passwd.png", DesignArtifactErrorCodes.OriginUnauthorized)]
    [InlineData("scripts/steal.png", DesignArtifactErrorCodes.PathUnsafe)]
    [InlineData(".git/hooks/pre-commit.png", DesignArtifactErrorCodes.PathUnsafe)]
    [InlineData("knowledge/design-targets/app/payload.sh", DesignArtifactErrorCodes.InvalidFormat)]
    [InlineData("knowledge/design-targets/app/evil%2e%2e/a.png", DesignArtifactErrorCodes.PathUnsafe)]
    public void SecurityValidator_RejectsUnsafePathsExternalUrlsAndDisallowedExtensions(string rawPath, string expectedCode)
    {
        var ok = DesignArtifactSecurityValidator.ValidateRelativeRepoPath(rawPath, out _, out var code, out var err);
        Assert.False(ok);
        Assert.Equal(expectedCode, code);
        Assert.False(string.IsNullOrWhiteSpace(err));
    }

    [Fact]
    public void SecurityValidator_RejectsEmptyOversizedAndSpoofedMagicBytes_AcceptsValidPng()
    {
        var fakePng = Encoding.UTF8.GetBytes("<svg onload=alert(1)></svg>");
        var fakeSha = VisualTargetResolver.ComputeSha256Hex(fakePng);
        Assert.False(DesignArtifactSecurityValidator.VerifyAssetBytes(
            fakePng, fakeSha, "knowledge/design-targets/app/home.png",
            out _, out _, out _, out _, out var fmtCode, out _));
        Assert.Equal(DesignArtifactErrorCodes.InvalidFormat, fmtCode);

        var empty = Array.Empty<byte>();
        Assert.False(DesignArtifactSecurityValidator.VerifyAssetBytes(
            empty, VisualTargetResolver.ComputeSha256Hex(empty), "knowledge/design-targets/app/home.png",
            out _, out _, out _, out _, out var emptyCode, out _));
        Assert.Equal(DesignArtifactErrorCodes.AssetEmpty, emptyCode);

        // Oversized > 5 MiB HTML prototype
        var bigHtml = Encoding.UTF8.GetBytes(new string('a', (int)DesignArtifactSecurityValidator.MaxTextAssetBytes + 128));
        Assert.False(DesignArtifactSecurityValidator.VerifyAssetBytes(
            bigHtml, VisualTargetResolver.ComputeSha256Hex(bigHtml), "knowledge/design-targets/app/ref.html",
            out _, out _, out _, out _, out var bigCode, out _));
        Assert.Equal(DesignArtifactErrorCodes.AssetTooLarge, bigCode);

        var validPng = CreateSyntheticPng(640, 480, (24, 90, 210), (245, 247, 250));
        var validSha = VisualTargetResolver.ComputeSha256Hex(validPng);
        Assert.True(DesignArtifactSecurityValidator.VerifyAssetBytes(
            validPng, validSha, "knowledge/design-targets/app/home.png",
            out var actualSha, out var mediaType, out var w, out var h, out _, out _));
        Assert.Equal(validSha, actualSha);
        Assert.Equal("image/png", mediaType);
        Assert.Equal(640, w);
        Assert.Equal(480, h);
    }

    [Fact]
    public async Task ManifestImport_BlocksMissingImage_WrongHash_InvalidPath_Symlink_AndUnknownScreen()
    {
        var fetcher = new DictionaryKnowledgeFetcher();
        var resolver = CreateResolver(fetcher, new ControlCenterStore(_dbFactory));
        var commit = new string('1', 40);

        var validPng = CreateSyntheticPng(1440, 900, (30, 40, 60), (240, 244, 248));
        var pngSha = VisualTargetResolver.ComputeSha256Hex(validPng);

        // 1. Missing image referenced by valid manifest
        var missingImgManifest = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new
        {
            designArtifactId = "DES-MISS-1",
            designVersion = "1.0.0",
            screens = new[]
            {
                new
                {
                    screenId = "dashboard",
                    name = "Dashboard",
                    route = "/dashboard",
                    assets = new[]
                    {
                        new { assetId = "dash-desk", role = "mockup", path = "knowledge/design-targets/demo/screens/dashboard.png", sha256 = pngSha }
                    }
                }
            }
        }));
        var missingMfSha = VisualTargetResolver.ComputeSha256Hex(missingImgManifest);
        fetcher.Files["knowledge/design-targets/demo/manifest-missing.json"] = missingImgManifest;

        var reqMissing = CreateReq("REQ-MISS-1", 1, commit,
            [$"DESIGN_ARTIFACT_MANIFEST path=knowledge/design-targets/demo/manifest-missing.json sha256={missingMfSha}"],
            [("T1", "Dashboard UI", ["DESIGN_SCREENS screens=dashboard"])]);
        var resMissing = await resolver.ValidateAndImportForRequirementAsync(reqMissing);
        Assert.False(resMissing.Success);
        Assert.Equal(DesignArtifactErrorCodes.AssetMissing, resMissing.ErrorCode);

        // 2. Wrong hash on image
        fetcher.Files["knowledge/design-targets/demo/screens/dashboard.png"] = CreateSyntheticPng(1440, 900, (255, 0, 0), (0, 0, 0));
        var resHash = await resolver.ValidateAndImportForRequirementAsync(reqMissing);
        Assert.False(resHash.Success);
        Assert.Equal(DesignArtifactErrorCodes.HashMismatch, resHash.ErrorCode);

        // 3. Symlink asset rejected fail-closed
        fetcher.Files["knowledge/design-targets/demo/screens/dashboard.png"] = validPng;
        fetcher.Symlinks.Add("knowledge/design-targets/demo/screens/dashboard.png");
        var resSymlink = await resolver.ValidateAndImportForRequirementAsync(reqMissing);
        Assert.False(resSymlink.Success);
        Assert.Equal(DesignArtifactErrorCodes.SymlinkForbidden, resSymlink.ErrorCode);
        fetcher.Symlinks.Remove("knowledge/design-targets/demo/screens/dashboard.png");

        // 4. Invalid task screenId rejected fail-closed
        var reqBadScreen = CreateReq("REQ-BADSCR-1", 1, commit,
            [$"DESIGN_ARTIFACT_MANIFEST path=knowledge/design-targets/demo/manifest-missing.json sha256={missingMfSha}"],
            [("T1", "Checkout UI", ["DESIGN_SCREENS screens=nonexistent-screen"])]);
        var resBadScreen = await resolver.ValidateAndImportForRequirementAsync(reqBadScreen);
        Assert.False(resBadScreen.Success);
        Assert.Equal(DesignArtifactErrorCodes.ScreenBindingInvalid, resBadScreen.ErrorCode);

        // 5. Unauthorized external URL in requirement directive rejected
        var reqExt = CreateReq("REQ-EXT-1", 1, commit,
            [$"DESIGN_ARTIFACT_MANIFEST path=https://evil.example/manifest.json sha256={missingMfSha}"],
            [("T1", "UI", [])]);
        var resExt = await resolver.ValidateAndImportForRequirementAsync(reqExt);
        Assert.False(resExt.Success);
        Assert.Equal(DesignArtifactErrorCodes.OriginUnauthorized, resExt.ErrorCode);
    }

    [Fact]
    public async Task JiraProvisioner_BlocksJiraCreationOnBrokenDesignArtifact_AndEmbedsLinksAndScreensWhenValid()
    {
        var store = new ControlCenterStore(_dbFactory);
        var fetcher = new DictionaryKnowledgeFetcher();
        var resolver = CreateResolver(fetcher, store);
        var ssh = new WorkerSshClient(_config, _vaults);
        var gh = new GitHubClientService(ssh);
        var jiraMock = new RecordingHttpHandler();
        var jira = new JiraRestClient(new HttpClient(jiraMock), _config);
        var provisioner = new JiraProvisionerService(_dbFactory, jira, resolver);

        using (var db = _dbFactory.CreateDbContext())
        {
            db.RequirementJiraMappings.Add(new RequirementJiraMapping
            {
                ProjectId = "custom-erp", JiraProjectKey = "ERP", TaskIssueType = "Task",
                EpicIssueType = "Epic", InitialStatus = "To Do", CreateParentEpic = true, IsActive = true
            });
            db.SaveChanges();
        }

        // First test: broken image hash blocks Jira provisioning completely (0 HTTP POSTs to Jira issue creation)
        var brokenReq = CreateReq("REQ-ERP-FAIL", 1, new string('a', 40),
            [$"DESIGN_ARTIFACT_MANIFEST path=knowledge/design-targets/erp/missing.json sha256={new string('b', 64)}"],
            [("T1", "Inventory Screen", ["DESIGN_SCREENS screens=inventory"])],
            projectId: "custom-erp");
        using (var db = _dbFactory.CreateDbContext())
        {
            db.IncomingRequirements.Add(brokenReq);
            db.SaveChanges();
        }

        var blockedProv = await provisioner.ProvisionAsync(brokenReq,
            ParseReqHelper(brokenReq), CancellationToken.None);
        Assert.False(blockedProv.Success);
        Assert.Equal(RequirementProcessingState.Rejected, blockedProv.FinalState);
        Assert.Equal(0, blockedProv.TicketsCreated);
        Assert.Empty(jiraMock.IssuePayloads);

        // Now test valid multi-screen + multi-variant + HTML prototype manifest!
        var homeLightPng = CreateSyntheticPng(1440, 900, (18, 92, 200), (249, 250, 251));
        var homeDarkEmptyPng = CreateSyntheticPng(390, 844, (17, 24, 39), (55, 65, 81));
        var ordersTabletPng = CreateSyntheticPng(768, 1024, (16, 185, 129), (236, 253, 245));
        var protoHtml = Encoding.UTF8.GetBytes("<!doctype html><html><body><header>ERP</header><nav>Nav</nav><main><div class='card'>Inventory</div></main></body></html>");

        var hlSha = VisualTargetResolver.ComputeSha256Hex(homeLightPng);
        var hdeSha = VisualTargetResolver.ComputeSha256Hex(homeDarkEmptyPng);
        var ordSha = VisualTargetResolver.ComputeSha256Hex(ordersTabletPng);
        var protoSha = VisualTargetResolver.ComputeSha256Hex(protoHtml);

        var mfBytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new
        {
            designArtifactId = "DES-ERP-MULTI-v1",
            designVersion = "2.4.0",
            title = "Atlas ERP Console",
            visualRequired = true,
            referenceHtml = new { path = "knowledge/design-targets/erp/reference.html", sha256 = protoSha },
            screens = new object[]
            {
                new
                {
                    screenId = "inventory",
                    name = "Inventory Overview",
                    route = "/inventory",
                    required = true,
                    interactionSpecs = new[] { "Filter toggles update SKU table immediately" },
                    acceptanceCriteria = new[] { "Display stock grid and empty-state CTA" },
                    assets = new object[]
                    {
                        new { assetId = "inv-desktop-light", role = "mockup", path = "knowledge/design-targets/erp/inv-desktop-light.png", sha256 = hlSha, viewport = "desktop", theme = "light", state = "default" },
                        new { assetId = "inv-mobile-dark-empty", role = "state", path = "knowledge/design-targets/erp/inv-mobile-dark-empty.png", sha256 = hdeSha, viewport = "mobile", theme = "dark", state = "empty" }
                    }
                },
                new
                {
                    screenId = "orders",
                    name = "Orders Queue",
                    route = "/orders",
                    required = true,
                    interactionSpecs = new[] { "Status filter supports pending/fulfilled" },
                    acceptanceCriteria = new[] { "Render orders table on tablet layout" },
                    assets = new object[]
                    {
                        new { assetId = "orders-tablet", role = "variant", path = "knowledge/design-targets/erp/orders-tablet.png", sha256 = ordSha, viewport = "tablet", theme = "light", state = "default" }
                    }
                }
            }
        }));
        var mfSha = VisualTargetResolver.ComputeSha256Hex(mfBytes);
        var commit2 = new string('c', 40);

        fetcher.Files["knowledge/design-targets/erp/manifest.json"] = mfBytes;
        fetcher.Files["knowledge/design-targets/erp/reference.html"] = protoHtml;
        fetcher.Files["knowledge/design-targets/erp/inv-desktop-light.png"] = homeLightPng;
        fetcher.Files["knowledge/design-targets/erp/inv-mobile-dark-empty.png"] = homeDarkEmptyPng;
        fetcher.Files["knowledge/design-targets/erp/orders-tablet.png"] = ordersTabletPng;

        var okReq = CreateReq("REQ-ERP-OK", 1, commit2,
            [$"DESIGN_ARTIFACT_MANIFEST path=knowledge/design-targets/erp/manifest.json sha256={mfSha}"],
            [
                ("T1-INV", "Implement Inventory UI", ["DESIGN_SCREENS screens=inventory"]),
                ("T2-DB", "Database Index Migration", ["DESIGN_SCREENS none"])
            ],
            projectId: "custom-erp");
        using (var db = _dbFactory.CreateDbContext())
        {
            db.IncomingRequirements.Add(okReq);
            db.SaveChanges();
        }

        jiraMock.SetupProjectDiscovery("ERP");
        var provRes = await provisioner.ProvisionAsync(okReq, ParseReqHelper(okReq), CancellationToken.None);
        Assert.True(provRes.Success, provRes.Message);
        Assert.Equal(3, provRes.TicketsCreated); // 1 Epic + T1-INV + T2-DB

        // Check created Jira descriptions include design version, immutable blob URLs, and per-task screen scope
        Assert.Contains(jiraMock.IssuePayloads, p =>
            p.Contains("DES-ERP-MULTI-v1", StringComparison.Ordinal) &&
            p.Contains("2.4.0", StringComparison.Ordinal) &&
            p.Contains(hlSha, StringComparison.Ordinal) &&
            p.Contains("inv-desktop-light.png", StringComparison.Ordinal) &&
            !p.Contains("orders-tablet.png", StringComparison.Ordinal)); // T1-INV bound strictly to inventory!

        // Check non-UI task T2-DB does NOT receive UI mockups and resolves to null visual target!
        Assert.Contains(jiraMock.IssuePayloads, p =>
            p.Contains("[T2-DB]", StringComparison.Ordinal) &&
            p.Contains("Non-UI task", StringComparison.Ordinal));

        var resolvedNonUi = await resolver.ResolveForTaskAsync("T2-DB", jiraMock.IssueKeyBySummaryContains("[T2-DB]")!, null, CancellationToken.None);
        Assert.Null(resolvedNonUi);

        // Duplicate sync attempt must be 100% idempotent (0 new Jira tickets, preserves immutable bundle!)
        var dupRes = await provisioner.ProvisionAsync(okReq, ParseReqHelper(okReq), CancellationToken.None);
        Assert.True(dupRes.Success, dupRes.Message);
        Assert.Equal(0, dupRes.TicketsCreated);
        Assert.Equal(3, dupRes.AlreadyProvisionedTickets);

        // Verify immutable image bytes persisted in DesignArtifactBlobStore AND DB DesignArtifactAssets
        var resolvedUi = await resolver.ResolveForTaskAsync("T1-INV", jiraMock.IssueKeyBySummaryContains("[T1-INV]")!, null, CancellationToken.None);
        Assert.NotNull(resolvedUi);
        Assert.True(resolvedUi!.RequireMultimodalInspection);
        Assert.Equal("2.4.0", resolvedUi.DesignVersion);
        Assert.Single(resolvedUi.BoundScreens!);
        Assert.Equal(2, resolvedUi.BoundAssets!.Count);
        Assert.NotNull(DesignArtifactBlobStore.TryReadVerifiedBlob(_config, hlSha, out _));
        Assert.NotNull(DesignArtifactBlobStore.TryReadVerifiedBlob(_config, hdeSha, out _));

        // Simulate restart recovery when local blob cache is deleted -> re-fetches from pinned commit & verifies SHA-256!
        var hlBlobPath = DesignArtifactBlobStore.GetBlobPath(_config, hlSha);
        File.Delete(hlBlobPath);
        Assert.Null(DesignArtifactBlobStore.TryReadVerifiedBlob(_config, hlSha, out _));
        var recovered = await resolver.ResolveForTaskAsync("T1-INV", jiraMock.IssueKeyBySummaryContains("[T1-INV]")!, null, CancellationToken.None);
        Assert.NotNull(recovered);
        Assert.Null(recovered!.ResolutionError);
        Assert.NotNull(DesignArtifactBlobStore.TryReadVerifiedBlob(_config, hlSha, out _));

        // Simulate local blob tampering on disk -> MUST FAIL CLOSED with HASH MISMATCH (never rehydrate over tampered bytes silently)!
        File.WriteAllBytes(hlBlobPath, new byte[] { 1, 2, 3, 4 });
        var tampered = await resolver.ResolveForTaskAsync("T1-INV", jiraMock.IssueKeyBySummaryContains("[T1-INV]")!, null, CancellationToken.None);
        Assert.NotNull(tampered?.ResolutionError);
        Assert.Equal(DesignArtifactErrorCodes.HashMismatch, tampered!.ErrorCode);
    }

    [Fact]
    public async Task ImageOnlyManifest_ValidatesWithoutHtmlPrototype_AndNonMultimodalWorkerIsBlocked()
    {
        var store = new ControlCenterStore(_dbFactory);
        var fetcher = new DictionaryKnowledgeFetcher();
        var resolver = CreateResolver(fetcher, store);
        var commit = new string('d', 40);

        var imgBytes = CreateSyntheticPng(1280, 720, (79, 70, 229), (255, 255, 255));
        var imgSha = VisualTargetResolver.ComputeSha256Hex(imgBytes);
        var mfBytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new
        {
            designArtifactId = "DES-IMG-ONLY-1",
            designVersion = "1.0.0",
            screens = new[]
            {
                new
                {
                    screenId = "home",
                    name = "Home",
                    route = "/",
                    assets = new[] { new { assetId = "hero", role = "screenshot", path = "knowledge/design-targets/imgonly/hero.png", sha256 = imgSha } }
                }
            }
        }));
        var mfSha = VisualTargetResolver.ComputeSha256Hex(mfBytes);
        fetcher.Files["knowledge/design-targets/imgonly/manifest.json"] = mfBytes;
        fetcher.Files["knowledge/design-targets/imgonly/hero.png"] = imgBytes;

        var req = CreateReq("REQ-IMGONLY", 1, commit,
            [$"DESIGN_ARTIFACT_MANIFEST path=knowledge/design-targets/imgonly/manifest.json sha256={mfSha}"],
            [("T1-HOME", "Implement Home Screen", ["DESIGN_SCREENS screens=home"])]);

        var importRes = await resolver.ValidateAndImportForRequirementAsync(req);
        Assert.True(importRes.Success, importRes.ErrorMessage);
        Assert.True(importRes.Artifact!.HasImageAssets);
        Assert.False(importRes.Artifact.HasHtmlPrototype);

        // Evaluate SmartScheduler multimodal enforcement:
        var nonMmWorker = Guid.NewGuid();
        var mmWorker = Guid.NewGuid();
        var issueKey = "IMG-1";
        var taskId = store.ReceiveJiraTask(new JiraIssueDto("7701", issueKey, "Home UI", null, null, "Task", "To Do", "High", null, [], "https://jira.example.com/browse/" + issueKey, DateTimeOffset.UtcNow), "https://jira.example.com", "corr-img").TaskId!;

        using (var db = _dbFactory.CreateDbContext())
        {
            db.RequirementJiraTickets.Add(new RequirementJiraTicket
            {
                RequirementId = req.RequirementId, RequirementVersion = 1, ProjectId = req.ProjectId,
                TaskId = "T1-HOME", JiraIssueId = "7701", JiraIssueKey = issueKey, IssueType = "Task"
            });
            db.Workers.Add(new Worker
            {
                Id = nonMmWorker, DisplayName = "TextOnlyWorker", Provider = "codex",
                RuntimeState = RuntimeState.Running, AuthState = AuthState.Authenticated,
                EnvironmentJson = """{"FC_MULTIMODAL_CAPABLE":"false"}"""
            });
            db.Workers.Add(new Worker
            {
                Id = mmWorker, DisplayName = "VisionWorker", Provider = "agy",
                RuntimeState = RuntimeState.Running, AuthState = AuthState.Authenticated
            });
            db.WorkerPool.Add(new WorkerPoolEntry
            {
                WorkerId = nonMmWorker, DisplayName = "TextOnlyWorker", Host = "127.0.0.1", Port = 2222,
                ProtectedPrivateKey = "dummy", SshStatus = "connected", SchedulingEnabled = true, Priority = 1
            });
            db.WorkerPool.Add(new WorkerPoolEntry
            {
                WorkerId = mmWorker, DisplayName = "VisionWorker", Host = "127.0.0.2", Port = 2222,
                ProtectedPrivateKey = "dummy", SshStatus = "connected", SchedulingEnabled = true, Priority = 10
            });
            db.SaveChanges();
        }

        store.SaveWorkerAi(nonMmWorker, new(new("codex", "o3-mini-text-only")), new("codex", "Authenticated", "0.174", null, null, [], null, DateTimeOffset.UtcNow, null, SupportsMultimodal: false));
        store.SaveWorkerAi(mmWorker, new(new("agy", "gemini-helium-high")), new("agy", "Authenticated", "1.5.25", null, null, [], null, DateTimeOffset.UtcNow, null, SupportsMultimodal: true));

        bool reqMm;
        using (var db = _dbFactory.CreateDbContext())
            reqMm = await SmartScheduler.DoesJobRequireMultimodalAsync(db, new TaskExecution { TaskId = taskId, IssueKey = issueKey, ExecutionType = "feature" }, CancellationToken.None);
        Assert.True(reqMm);

        using (var db = _dbFactory.CreateDbContext())
        {
            var nw = db.Workers.Single(w => w.Id == nonMmWorker);
            var np = db.WorkerPool.Single(p => p.WorkerId == nonMmWorker);
            var vw = db.Workers.Single(w => w.Id == mmWorker);
            var vp = db.WorkerPool.Single(p => p.WorkerId == mmWorker);

            // Non-multimodal worker MUST be rejected for visual tasks, allowed for non-UI tasks
            var nonMmVisual = SmartScheduler.EvaluateWorkerEligibility(np, nw, store.GetWorkerAi(nonMmWorker), null, null, false, false, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), requiresMultimodal: true);
            Assert.False(nonMmVisual.DispatchReady);
            Assert.Contains(DesignArtifactErrorCodes.MultimodalRequired, nonMmVisual.Reason);

            var nonMmPlain = SmartScheduler.EvaluateWorkerEligibility(np, nw, store.GetWorkerAi(nonMmWorker), null, null, false, false, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), requiresMultimodal: false);
            Assert.True(nonMmPlain.DispatchReady);

            // Multimodal worker IS dispatch-ready for visual tasks
            var mmVisual = SmartScheduler.EvaluateWorkerEligibility(vp, vw, store.GetWorkerAi(mmWorker), null, null, false, false, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), requiresMultimodal: true);
            Assert.True(mmVisual.DispatchReady);
        }
    }

    [Fact]
    public async Task WorkerDesignStaging_UploadsImagesVerifiesChecksumsAndCleansUp()
    {
        var store = new ControlCenterStore(_dbFactory);
        var fetcher = new DictionaryKnowledgeFetcher();
        var resolver = CreateResolver(fetcher, store);
        var imgBytes = CreateSyntheticPng(800, 600, (14, 116, 144), (240, 253, 250));
        var imgSha = VisualTargetResolver.ComputeSha256Hex(imgBytes);
        var mfBytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new
        {
            designArtifactId = "DES-STAGE-1",
            designVersion = "1.0.0",
            screens = new[]
            {
                new { screenId = "home", name = "Home", assets = new[] { new { assetId = "shot1", role = "mockup", path = "knowledge/design-targets/stage/shot1.png", sha256 = imgSha } } }
            }
        }));
        var mfSha = VisualTargetResolver.ComputeSha256Hex(mfBytes);
        fetcher.Files["knowledge/design-targets/stage/manifest.json"] = mfBytes;
        fetcher.Files["knowledge/design-targets/stage/shot1.png"] = imgBytes;

        var req = CreateReq("REQ-STAGE-1", 1, new string('e', 40),
            [$"DESIGN_ARTIFACT_MANIFEST path=knowledge/design-targets/stage/manifest.json sha256={mfSha}"],
            [("T1", "UI", ["DESIGN_SCREENS screens=home"])]);
        var issueKey = "STG-1";
        var taskId = store.ReceiveJiraTask(new JiraIssueDto("8801", issueKey, "UI", null, null, "Task", "To Do", "High", null, [], "https://jira.example.com/browse/" + issueKey, DateTimeOffset.UtcNow), "https://jira.example.com", "corr-stg").TaskId!;
        using (var db = _dbFactory.CreateDbContext())
        {
            db.IncomingRequirements.Add(req);
            db.RequirementJiraTickets.Add(new RequirementJiraTicket { RequirementId = req.RequirementId, RequirementVersion = 1, ProjectId = req.ProjectId, TaskId = "T1", JiraIssueId = "8801", JiraIssueKey = issueKey });
            db.SaveChanges();
        }

        var target = await resolver.ResolveForTaskAsync(taskId, issueKey, null, CancellationToken.None);
        Assert.NotNull(target);

        var actualDir = Path.Combine(_tempRoot, "actual-vqa");
        Directory.CreateDirectory(actualDir);
        await File.WriteAllBytesAsync(Path.Combine(actualDir, "actual_home.png"), CreateSyntheticPng(800, 600, (14, 116, 144), (255, 255, 255)));

        var fakeSsh = new RecordingWorkerSshClient(_config, _vaults);
        var stager = new WorkerDesignStagingService(fakeSsh, _config, NullLogger<WorkerDesignStagingService>.Instance);
        var worker = new StoredWorkerRef(new WorkerRowDto(new WorkerConfigDto(Guid.NewGuid(), "W1", "127.0.0.1", 2222, null, "worker", "/workspace", "SHA256:x"), true, "connected", null, null), "key", "rev1");

        var staged = await stager.StageAsync(worker, "exec-123", target!, actualDir, includeActualScreenshots: true, CancellationToken.None);
        Assert.NotNull(staged);
        Assert.Equal("/workspace/.fc-design/exec-123", staged!.RemoteDir);
        Assert.Single(staged.ApprovedImagePaths);
        Assert.Single(staged.ActualScreenshotPaths);
        Assert.True(fakeSsh.PublishedFiles.ContainsKey("/workspace/.fc-design/exec-123/screens/home/shot1.png"));
        Assert.True(fakeSsh.PublishedFiles.ContainsKey("/workspace/.fc-design/exec-123/actual/actual_home.png"));
        Assert.Contains(fakeSsh.Commands, c => c.Contains("sha256sum -c", StringComparison.Ordinal));

        await stager.CleanupAsync(worker, staged.RemoteDir);
        Assert.Contains(fakeSsh.Commands, c => c.Contains("rm -rf", StringComparison.Ordinal));
    }

    [Fact]
    public async Task QualityGate_RejectsMergeWhenImageComparisonZeroOrScreensMissing_EvenIfBuildAndTestsPass()
    {
        var store = new ControlCenterStore(_dbFactory);
        var fetcher = new DictionaryKnowledgeFetcher();
        var resolver = CreateResolver(fetcher, store);
        var img1 = CreateSyntheticPng(1440, 900, (10, 10, 10), (240, 240, 240));
        var img2 = CreateSyntheticPng(768, 1024, (20, 20, 20), (230, 230, 230));
        var s1 = VisualTargetResolver.ComputeSha256Hex(img1);
        var s2 = VisualTargetResolver.ComputeSha256Hex(img2);
        var mfBytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new
        {
            designArtifactId = "DES-QG-IMG",
            designVersion = "1.0.0",
            screens = new[]
            {
                new { screenId = "feed", name = "Feed", required = true, assets = new[] { new { assetId = "f1", role = "mockup", path = "knowledge/design-targets/qg/feed.png", sha256 = s1 } } },
                new { screenId = "profile", name = "Profile", required = true, assets = new[] { new { assetId = "p1", role = "mockup", path = "knowledge/design-targets/qg/profile.png", sha256 = s2 } } }
            }
        }));
        var mfSha = VisualTargetResolver.ComputeSha256Hex(mfBytes);
        fetcher.Files["knowledge/design-targets/qg/manifest.json"] = mfBytes;
        fetcher.Files["knowledge/design-targets/qg/feed.png"] = img1;
        fetcher.Files["knowledge/design-targets/qg/profile.png"] = img2;

        var req = CreateReq("REQ-QG-1", 1, new string('f', 40),
            [$"DESIGN_ARTIFACT_MANIFEST path=knowledge/design-targets/qg/manifest.json sha256={mfSha}"],
            [("T1", "Multi-screen UI", ["DESIGN_SCREENS screens=feed,profile"])]);
        var issueKey = "QG-50";
        var taskId = store.ReceiveJiraTask(new JiraIssueDto("5001", issueKey, "Multi-screen UI", null, null, "Task", "To Do", "High", null, [], "https://jira.example.com/browse/" + issueKey, DateTimeOffset.UtcNow), "https://jira.example.com", "corr-qg").TaskId!;
        var repoId = Guid.NewGuid();
        var devId = Guid.NewGuid();
        var revId = Guid.NewGuid();
        var headSha = new string('a', 40);
        var baseSha = new string('b', 40);

        using (var db = _dbFactory.CreateDbContext())
        {
            db.IncomingRequirements.Add(req);
            db.RequirementJiraTickets.Add(new RequirementJiraTicket { RequirementId = req.RequirementId, RequirementVersion = 1, ProjectId = req.ProjectId, TaskId = "T1", JiraIssueId = "5001", JiraIssueKey = issueKey });
            db.Projects.Add(new ProjectConfig { Id = repoId, Name = "app", GitHubUrl = "https://github.com/org/app", JiraProjectKey = "QG" });
            db.Workers.Add(new Worker { Id = devId, DisplayName = "Dev", Provider = "agy", RuntimeState = RuntimeState.Running, AuthState = AuthState.Authenticated });
            db.Workers.Add(new Worker { Id = revId, DisplayName = "Rev", Provider = "agy", RuntimeState = RuntimeState.Running, AuthState = AuthState.Authenticated });
            db.WorkerPool.Add(new WorkerPoolEntry { WorkerId = devId, DisplayName = "Dev", Host = "127.0.0.1", Port = 2222, ProtectedPrivateKey = "k", SshStatus = "connected", SchedulingEnabled = true });
            db.WorkerPool.Add(new WorkerPoolEntry { WorkerId = revId, DisplayName = "Rev", Host = "127.0.0.2", Port = 2222, ProtectedPrivateKey = "k", SshStatus = "connected", SchedulingEnabled = true });
            db.SaveChanges();
        }

        store.SaveTaskDelivery(new TaskDelivery { TaskId = taskId, IssueKey = issueKey, WorkerId = devId, RepositoryId = repoId, PrNumber = 1, PrUrl = "https://github.com/org/app/pull/1", RemoteCommitSha = headSha, CommitSha = headSha, Branch = "feature/QG-50" });
        store.SaveChangeSummary("e-feat", taskId, issueKey, repoId, "feature", 1, "https://github.com/org/app/pull/1", headSha, headSha,
            JsonSerializer.Serialize(new { jiraIssueKey = issueKey, changedFiles = new[] { "src/app.tsx" }, acceptanceMatrix = new[] { new { criterion = "Multi-screen", implementedIn = new[] { "src/app.tsx" }, verifiedBy = "test", status = "verified" } } }), "ai_parsed");

        var (_, rExec, _, _) = store.SubmitPrReview(store.GetTaskDelivery(taskId, issueKey)!, "main", headSha, baseSha, "https://github.com/org/app/pull/1", "agy", 600);
        store.UpdatePrReviewStatus(rExec!.ExecutionId, "Reviewed", "Rev", "ready-for-merge", "VERDICT: READY_FOR_MERGE", true);
        store.UpdateExecution(rExec.ExecutionId, status: "Reviewed", buildStatus: "Passed", testStatus: "Passed", finished: true);
        using (var db = _dbFactory.CreateDbContext())
        {
            var r = db.PrReviews.Single(x => x.ExecutionId == rExec.ExecutionId);
            r.ReviewerWorkerId = revId.ToString();
            r.DeveloperWorkerId = devId.ToString();
            db.SaveChanges();
        }

        var vqaArtifactDir = Path.Combine(_tempRoot, "vqa-shot-dir");
        Directory.CreateDirectory(vqaArtifactDir);
        await File.WriteAllBytesAsync(Path.Combine(vqaArtifactDir, "a1.png"), new byte[400]);
        await File.WriteAllBytesAsync(Path.Combine(vqaArtifactDir, "a2.png"), new byte[400]);

        var target = await resolver.ResolveForTaskAsync(taskId, issueKey, null, CancellationToken.None);
        Assert.NotNull(target);

        // Save VisualQaRun claiming Passed Cases=2 WITHOUT any image comparison (ImagesCompared = 0) -> MUST BLOCK MERGE!
        var vqa = new VisualQaRun
        {
            Id = "vqa-no-img-cmp", TaskId = taskId, IssueKey = issueKey, RepositoryId = repoId, PrNumber = 1,
            HeadSha = headSha, BaseSha = baseSha, RequirementId = req.RequirementId, RequirementVersion = 1,
            PayloadHash = req.PayloadHash, SpecSha256 = target!.SpecSha256, ReferenceSha256 = target.ReferenceSha256,
            DesignArtifactHash = target.ArtifactBundleSha256, DeveloperWorkerId = devId.ToString(), ReviewerId = revId.ToString(),
            IndependentReview = true, Status = "Passed", TotalCases = 2, PassedCases = 2, FailedCases = 0,
            ScreensExpected = 2, ScreensVerified = 1, ImagesCompared = 0, ArtifactDir = vqaArtifactDir,
            ScreenshotManifestJson = JsonSerializer.Serialize(new[] { new { fileName = "a1.png", passed = true }, new { fileName = "a2.png", passed = true } }),
            CreatedAtUtc = DateTimeOffset.UtcNow.ToString("O"), UpdatedAtUtc = DateTimeOffset.UtcNow.ToString("O")
        };
        store.SaveVisualQaRun(vqa);

        var evaluator = new QualityGateEvaluatorService(_dbFactory, store, resolver);
        var blockedEval = await evaluator.EvaluateTaskAsync(taskId, "pre_merge", CancellationToken.None);
        Assert.False(blockedEval!.MergeEligible);
        Assert.Equal(QualityGateStatuses.Failed, Assert.Single(blockedEval.Gates, g => g.GateName == QualityGateNames.UiUxAcceptance).Status);

        // Now complete full image comparison across both screens -> MUST PASS!
        vqa.ImagesCompared = 2;
        vqa.ScreensVerified = 2;
        store.SaveVisualQaRun(vqa);

        var passEval = await evaluator.EvaluateTaskAsync(taskId, "pre_merge", CancellationToken.None);
        Assert.True(passEval!.MergeEligible, string.Join(" | ", passEval.BlockingReasons));
        Assert.Equal(QualityGateStatuses.Passed, Assert.Single(passEval.Gates, g => g.GateName == QualityGateNames.UiUxAcceptance).Status);

        // Now simulate approved design target update (bundle hash / payload hash changed) -> MUST invalidate stale QA evidence and block merge!
        var staleCount = store.InvalidateStaleEvidenceForRequirementChange(
            req.RequirementId,
            req.PayloadHash,
            new string('9', 64),
            "Approved design bundle hash updated to v2.");
        Assert.True(staleCount >= 2);
        var staleEval = await evaluator.EvaluateTaskAsync(taskId, "pre_merge", CancellationToken.None);
        Assert.False(staleEval!.MergeEligible);
        Assert.Equal(QualityGateStatuses.Stale, Assert.Single(staleEval.Gates, g => g.GateName == QualityGateNames.UiUxAcceptance).Status);
    }

    private VisualTargetResolver CreateResolver(IKnowledgeArtifactFetcher fetcher, ControlCenterStore store) =>
        new(_dbFactory, new GitHubClientService(new WorkerSshClient(_config, _vaults)), _vaults, _config, fetcher, store);

    private static IncomingRequirement CreateReq(
        string reqId,
        int version,
        string commit,
        string[] techReqs,
        (string Id, string Title, string[] TechReqs)[] tasks,
        string projectId = "demo-proj")
    {
        var payloadObj = new
        {
            schemaVersion = "3.0",
            id = reqId,
            version,
            projectId,
            projectName = projectId,
            knowledgeCommit = commit,
            knowledgeRevision = 1,
            title = "Universal Design Test",
            objective = "Verify design artifact pipeline",
            scope = new[] { "UI" },
            outOfScope = new[] { "None" },
            functionalRequirements = new[] { "FR-1" },
            technicalRequirements = techReqs,
            impactedModules = new[] { "web" },
            newModules = Array.Empty<string>(),
            acceptanceCriteria = new[] { "Visual fidelity" },
            testingRequirements = new[] { "Unit + Playwright" },
            tasks = tasks.Select(t => new
            {
                id = t.Id,
                kind = "feature",
                title = t.Title,
                description = t.Title,
                deliverable = t.Title,
                scope = new[] { "UI" },
                technicalRequirements = t.TechReqs,
                moduleIds = new[] { "web" },
                dependsOn = Array.Empty<string>(),
                acceptanceCriteria = new[] { "Matches approved design" },
                tests = new[] { "Playwright visual test" }
            }).ToArray(),
            status = "approved",
            payloadHash = "",
            approval = new { method = "chatgpt-review", approvedAt = "2026-12-19T12:00:00Z", statement = "Approved", approvedPayloadHash = "" }
        };
        var raw = JsonSerializer.Serialize(payloadObj);
        var hash = VisualTargetResolver.ComputeSha256Hex(Encoding.UTF8.GetBytes(raw));
        return new IncomingRequirement
        {
            RequirementId = reqId,
            Version = version,
            ProjectId = projectId,
            SchemaVersion = "3.0",
            Title = "Universal Design Test",
            KnowledgeCommit = commit,
            PayloadJson = raw,
            PayloadHash = hash,
            GitHubBlobUrl = $"https://github.com/org/application-factory-knowledge/blob/{commit}/requirements/{projectId}.json",
            ProvenanceVerified = true
        };
    }

    private static ParsedApprovedRequirement ParseReqHelper(IncomingRequirement req)
    {
        using var doc = JsonDocument.Parse(req.PayloadJson);
        var tasks = doc.RootElement.GetProperty("tasks").EnumerateArray().Select(t => new ParsedApprovedTask(
            t.GetProperty("id").GetString()!,
            "feature",
            t.GetProperty("title").GetString()!,
            t.GetProperty("description").GetString()!,
            t.GetProperty("deliverable").GetString()!,
            ["UI"],
            t.GetProperty("technicalRequirements").EnumerateArray().Select(x => x.GetString()!).ToArray(),
            ["web"], [], ["Matches design"], ["Playwright"]
        )).ToArray();

        return new ParsedApprovedRequirement(
            "3.0", req.RequirementId, req.Version, null, req.ProjectId,
            "https://github.com/org/app", new string('1', 40), req.KnowledgeCommit, 1,
            req.Title, "Verify design pipeline", ["UI"], ["None"], ["FR-1"], [], ["web"], [],
            ["Visual fidelity"], ["Playwright"], tasks, "approved", req.PayloadHash,
            new ParsedApprovalMetadata("chatgpt-review", "2026-12-19T12:00:00Z", "Approved", req.PayloadHash));
    }

    public static byte[] CreateSyntheticPng(int width, int height, (byte R, byte G, byte B) bg, (byte R, byte G, byte B) stripe)
    {
        using var ms = new MemoryStream();
        ms.Write([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]);

        var ihdr = new byte[13];
        BinaryPrimitives.WriteInt32BigEndian(ihdr.AsSpan(0, 4), width);
        BinaryPrimitives.WriteInt32BigEndian(ihdr.AsSpan(4, 4), height);
        ihdr[8] = 8; // bit depth
        ihdr[9] = 2; // RGB
        WriteChunk(ms, "IHDR", ihdr);

        // Build simple compressed RGB scanlines (top stripe + body cards so luminance variance > 4.0)
        using var rawStream = new MemoryStream();
        using (var zlib = new ZLibStream(rawStream, CompressionLevel.Fastest, leaveOpen: true))
        {
            var rowBg = new byte[1 + width * 3];
            var rowStripe = new byte[1 + width * 3];
            for (var x = 0; x < width; x++)
            {
                var p = 1 + x * 3;
                rowBg[p] = bg.R; rowBg[p + 1] = bg.G; rowBg[p + 2] = bg.B;
                rowStripe[p] = stripe.R; rowStripe[p + 1] = stripe.G; rowStripe[p + 2] = stripe.B;
            }
            for (var y = 0; y < height; y++)
            {
                var isBanner = y < Math.Max(1, height / 6) || (y > height / 3 && y < height / 2);
                zlib.Write(isBanner ? rowStripe : rowBg);
            }
        }
        WriteChunk(ms, "IDAT", rawStream.ToArray());
        WriteChunk(ms, "IEND", []);
        return ms.ToArray();
    }

    private static void WriteChunk(Stream output, string type, byte[] data)
    {
        Span<byte> len = stackalloc byte[4];
        BinaryPrimitives.WriteInt32BigEndian(len, data.Length);
        output.Write(len);
        var typeBytes = Encoding.ASCII.GetBytes(type);
        output.Write(typeBytes);
        output.Write(data);
        var crc = ComputeCrc32(typeBytes, data);
        Span<byte> crcBytes = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(crcBytes, crc);
        output.Write(crcBytes);
    }

    private static uint ComputeCrc32(byte[] typeBytes, byte[] data)
    {
        uint crc = 0xFFFFFFFF;
        foreach (var b in typeBytes) crc = UpdateCrc(crc, b);
        foreach (var b in data) crc = UpdateCrc(crc, b);
        return ~crc;
    }

    private static uint UpdateCrc(uint crc, byte b)
    {
        crc ^= b;
        for (var i = 0; i < 8; i++)
            crc = (crc & 1) != 0 ? (crc >> 1) ^ 0xEDB88320u : crc >> 1;
        return crc;
    }

    private sealed class DictionaryKnowledgeFetcher : IKnowledgeArtifactFetcher
    {
        public Dictionary<string, byte[]> Files { get; } = new(StringComparer.OrdinalIgnoreCase);
        public HashSet<string> Symlinks { get; } = new(StringComparer.OrdinalIgnoreCase);

        public Task<(bool IsSymlink, string? Error)> CheckIsSymlinkAsync(
            string owner, string repo, string path, string commitOrBranch, string? token, CancellationToken ct) =>
            Task.FromResult(Symlinks.Contains(path)
                ? (true, $"Symlink forbidden at '{path}'.")
                : (false, (string?)null));

        public Task<(bool Found, byte[]? Bytes, string? Error)> FetchRawBytesAsync(
            string owner, string repo, string path, string commitOrBranch, string? token, CancellationToken ct) =>
            Files.TryGetValue(path, out var bytes)
                ? Task.FromResult<(bool, byte[]?, string?)>((true, bytes, null))
                : Task.FromResult<(bool, byte[]?, string?)>((false, null, $"404 Not Found: {path}"));
    }

    private sealed class RecordingWorkerSshClient(IConfiguration cfg, FactoryVaultRegistry vaults) : WorkerSshClient(cfg, vaults)
    {
        public Dictionary<string, byte[]> PublishedFiles { get; } = new(StringComparer.Ordinal);
        public List<string> Commands { get; } = [];

        public override Task<WorkerResult> Publish(StoredWorkerRef stored, string path, byte[] contents, int timeout, CancellationToken cancelled)
        {
            PublishedFiles[path] = contents;
            return Task.FromResult(new WorkerResult(true, "connected", "", "", 0, 1, "Uploaded"));
        }

        public override Task<WorkerResult> Run(StoredWorkerRef stored, string? command, string? directory, int timeout, CancellationToken cancelled)
        {
            if (command is not null) Commands.Add(command);
            return Task.FromResult(new WorkerResult(true, "connected", "", "", 0, 1, "OK"));
        }
    }

    private sealed class RecordingHttpHandler : HttpMessageHandler
    {
        private int _seq = 100;
        public List<string> IssuePayloads { get; } = [];
        private readonly List<(string Key, string Summary)> _created = [];

        public void SetupProjectDiscovery(string key) { }

        public string? IssueKeyBySummaryContains(string needle) =>
            _created.FirstOrDefault(x => x.Summary.Contains(needle, StringComparison.Ordinal)).Key;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri?.AbsolutePath ?? "";
            var body = request.Content is null ? "" : await request.Content.ReadAsStringAsync(cancellationToken);

            if (request.Method == HttpMethod.Get && path.EndsWith("/statuses", StringComparison.Ordinal))
            {
                return JsonResp("""[{"name":"Task","statuses":[{"name":"To Do"},{"name":"In Progress"}]}]""");
            }
            if (request.Method == HttpMethod.Get && path.EndsWith("/issueLinkType", StringComparison.Ordinal))
            {
                return JsonResp("""{"issueLinkTypes":[{"name":"Blocks","inward":"is blocked by","outward":"blocks"}]}""");
            }
            if (request.Method == HttpMethod.Get && path.Contains("/rest/api/3/project/", StringComparison.Ordinal))
            {
                return JsonResp("""{"id":"100","key":"ERP","name":"ERP","issueTypes":[{"id":"10000","name":"Epic"},{"id":"10001","name":"Task"}]}""");
            }
            if (request.Method == HttpMethod.Get && path.Contains("/rest/api/3/search/jql", StringComparison.Ordinal))
            {
                return JsonResp("""{"issues":[]}""");
            }
            if (request.Method == HttpMethod.Post && path.EndsWith("/rest/api/3/issue", StringComparison.Ordinal))
            {
                _seq++;
                var key = $"ERP-{_seq}";
                IssuePayloads.Add(body);
                using var doc = JsonDocument.Parse(body);
                var summary = doc.RootElement.GetProperty("fields").GetProperty("summary").GetString() ?? "";
                _created.Add((key, summary));
                return JsonResp($$"""{"id":"{{_seq}}","key":"{{key}}"}""", System.Net.HttpStatusCode.Created);
            }
            if (request.Method == HttpMethod.Post && path.EndsWith("/rest/api/3/issueLink", StringComparison.Ordinal))
            {
                return new HttpResponseMessage(System.Net.HttpStatusCode.Created);
            }
            return new HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = new StringContent("{}") };
        }

        private static HttpResponseMessage JsonResp(string json, System.Net.HttpStatusCode code = System.Net.HttpStatusCode.OK) =>
            new(code) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
    }

    private sealed class TestDbFactory(DbContextOptions<FactoryCentralDbContext> opts) : IDbContextFactory<FactoryCentralDbContext>
    {
        public FactoryCentralDbContext CreateDbContext() => new(opts);
        public Task<FactoryCentralDbContext> CreateDbContextAsync(CancellationToken ct = default) =>
            Task.FromResult(new FactoryCentralDbContext(opts));
    }
}
