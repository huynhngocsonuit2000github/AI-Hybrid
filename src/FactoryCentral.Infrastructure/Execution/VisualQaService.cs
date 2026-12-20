using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using FactoryCentral.Application.Contracts;
using FactoryCentral.Domain.Execution;
using FactoryCentral.Infrastructure.ControlCenter;
using FactoryCentral.Infrastructure.Deployment;
using FactoryCentral.Infrastructure.GitHub;
using FactoryCentral.Infrastructure.Persistence;
using FactoryCentral.Infrastructure.Security;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace FactoryCentral.Infrastructure.Execution;

public sealed class VisualQaService
{
    private readonly IDbContextFactory<FactoryCentralDbContext> _dbFactory;
    private readonly ControlCenterStore _store;
    private readonly GitHubClientService _github;
    private readonly FactoryVaultRegistry _vaults;
    private readonly VisualTargetResolver _targetResolver;
    private readonly IConfiguration _config;
    private readonly ILogger<VisualQaService> _logger;

    public VisualQaService(
        IDbContextFactory<FactoryCentralDbContext> dbFactory,
        ControlCenterStore store,
        GitHubClientService github,
        FactoryVaultRegistry vaults,
        VisualTargetResolver targetResolver,
        IConfiguration config,
        ILogger<VisualQaService> logger)
    {
        _dbFactory = dbFactory;
        _store = store;
        _github = github;
        _vaults = vaults;
        _targetResolver = targetResolver;
        _config = config;
        _logger = logger;
    }

    public string ArtifactsRoot => Path.GetFullPath(Path.Combine(
        _config["Factory:DataDir"] ?? _config["Manager:DataDir"] ?? Path.Combine(AppContext.BaseDirectory, "data"),
        "visual-qa-artifacts"));

    public async Task<VisualQaRun> RunForDeliveryAsync(
        string taskId,
        string headSha,
        string baseSha,
        CancellationToken ct = default)
    {
        var now = DateTimeOffset.UtcNow.ToString("O");
        await using var db = await _dbFactory.CreateDbContextAsync(ct);

        var delivery = await db.TaskDeliveries.AsNoTracking().FirstOrDefaultAsync(d => d.TaskId == taskId, ct)
            ?? throw new InvalidOperationException($"Delivery record for task '{taskId}' not found.");
        var project = await db.Projects.AsNoTracking().FirstOrDefaultAsync(p => p.Id == delivery.RepositoryId, ct)
            ?? throw new InvalidOperationException($"Project '{delivery.RepositoryId}' not found.");

        var summary = await db.ExecutionChangeSummaries.AsNoTracking()
            .Where(s => s.TaskId == taskId)
            .OrderByDescending(s => s.CreatedAt)
            .FirstOrDefaultAsync(ct);
        var changedFiles = ExtractChangedFiles(summary?.SummaryJson);

        var target = await _targetResolver.ResolveForTaskAsync(taskId, delivery.IssueKey, changedFiles, ct);
        if (target is null)
            throw new InvalidOperationException($"Task {delivery.IssueKey} does not have a visual target or UI changes.");

        if (target.ResolutionError is not null)
        {
            var blockedRun = CreateBaseRun(delivery, target, headSha, baseSha, "", "visual-qa-agent-independent", now);
            blockedRun.Status = "Blocked";
            blockedRun.Summary = target.ResolutionError;
            blockedRun.FailureReasonsJson = JsonSerializer.Serialize(new[] { target.ResolutionError }, FactoryJson.Options);
            blockedRun.CompletedAtUtc = now;
            _store.SaveVisualQaRun(blockedRun);
            return blockedRun;
        }

        // Strict independent reviewer identity: MUST differ from developerWorkerId
        var developerWorkerId = (_store.GetDeveloperWorkerIdForTask(taskId)?.ToString()
            ?? (delivery.WorkerId != Guid.Empty ? delivery.WorkerId.ToString() : "unknown-dev"));

        var otherWorker = await db.WorkerPool.AsNoTracking()
            .Where(w => w.SchedulingEnabled && !w.IsPaused && !w.IsDraining &&
                        w.WorkerId.ToString().ToLower() != developerWorkerId.ToLower())
            .Select(w => w.WorkerId.ToString())
            .FirstOrDefaultAsync(ct);

        var reviewerId = !string.IsNullOrWhiteSpace(otherWorker)
            ? $"qa-reviewer-{otherWorker}"
            : $"visual-qa-independent-{Guid.NewGuid():N}"[..30];

        if (string.Equals(reviewerId, developerWorkerId, StringComparison.OrdinalIgnoreCase))
            reviewerId = $"visual-qa-independent-{Guid.NewGuid():N}"[..30];

        var run = CreateBaseRun(delivery, target, headSha, baseSha, developerWorkerId, reviewerId, now);
        run.TotalCases = Math.Max(1, target.ExpectedCaseCount);
        var artifactDir = Path.Combine(ArtifactsRoot, SanitizePathSegment(delivery.IssueKey), run.Id);
        Directory.CreateDirectory(artifactDir);
        run.ArtifactDir = artifactDir;
        _store.SaveVisualQaRun(run);
        _store.UpdateDeliveryPipelineStage(taskId, PipelineStages.VisualQa);

        var workRoot = Path.Combine(Path.GetTempPath(), "fc-vqa", run.Id);
        Directory.CreateDirectory(workRoot);

        string? token = null;
        if (project.CredentialId is { } credId)
        {
            var cred = await db.GitHubCredentials.AsNoTracking().FirstOrDefaultAsync(c => c.Id == credId, ct);
            if (cred is not null && !string.IsNullOrWhiteSpace(cred.ProtectedToken))
            {
                try { token = _vaults.GitHubCredentials.UnprotectString(cred.Id, cred.ProtectedToken); } catch { token = null; }
            }
        }

        string? composeProject = null;
        string? composeConfigPath = null;
        string? composeEnvPath = null;
        string? checkoutDir = null;
        string? singleContainerName = null;
        string? singleImageTag = null;
        Process? localPreviewProc = null;

        try
        {
            // 1. Download & extract exact PR commit SHA into isolated workspace
            var zipPath = Path.Combine(workRoot, "pr-source.zip");
            checkoutDir = Path.Combine(workRoot, "checkout");
            Directory.CreateDirectory(checkoutDir);

            await _github.DownloadDeploymentArchiveAsync(project.GitHubUrl, headSha, token, zipPath, ct);
            await DeploymentWorkspace.ExtractAsync(zipPath, checkoutDir, ct);

            // 2. Start isolated test application runtime: Compose -> Standalone Dockerfile -> Node/Static SPA
            var probeHost = Environment.GetEnvironmentVariable("DOTNET_RUNNING_IN_CONTAINER") == "true"
                ? "host.docker.internal"
                : "127.0.0.1";
            string appUrl;

            var composeFile = FindComposeFile(checkoutDir, null);
            if (composeFile is not null)
            {
                var composeSource = DeploymentWorkspace.ReadText(checkoutDir, composeFile)
                    ?? throw new InvalidOperationException($"Unable to read compose file '{composeFile}'.");
                composeProject = $"fcqa-{run.Id[..12]}";
                var managed = ComposeDeploymentPolicy.Prepare(composeSource, file => DeploymentWorkspace.ReadText(checkoutDir, file),
                    composeProject, headSha, hostPort: 0);

                composeConfigPath = Path.Combine(workRoot, "managed-compose.json");
                composeEnvPath = Path.Combine(workRoot, "qa.env");
                await File.WriteAllTextAsync(composeConfigPath, managed.Model.ToJsonString(DeploymentPolicy.Json), ct);
                await File.WriteAllTextAsync(composeEnvPath, "", ct);

                var envVars = BuildIsolatedTestEnvironment(managed);
                var baseComposeArgs = new[]
                {
                    "compose", "--ansi", "never", "--progress", "plain",
                    "--project-name", composeProject, "--project-directory", checkoutDir,
                    "--env-file", composeEnvPath, "-f", composeConfigPath
                };

                var (upCode, upOut) = await RunProcessAsync("docker", workRoot,
                    [.. baseComposeArgs, "up", "-d", "--build", "--remove-orphans", "--wait", "--wait-timeout", "180"],
                    envVars, TimeSpan.FromMinutes(8), ct);
                if (upCode != 0)
                {
                    throw new InvalidOperationException(
                        $"Isolated Docker test environment startup failed (exit {upCode}): {upOut[^Math.Min(upOut.Length, 1500)..]}");
                }

                var (portCode, portOut) = await RunProcessAsync("docker", workRoot,
                    [.. baseComposeArgs, "port", managed.Service, managed.ContainerPort.ToString(System.Globalization.CultureInfo.InvariantCulture)],
                    envVars, TimeSpan.FromSeconds(15), ct);
                var portLine = portOut.Trim();
                if (portCode != 0 || !portLine.Contains(':') || !int.TryParse(portLine.Split(':')[^1], out var hostPort))
                {
                    throw new InvalidOperationException($"Docker did not report a bound host port for isolated service '{managed.Service}': {portLine}");
                }

                appUrl = $"http://{probeHost}:{hostPort}";
            }
            else if (FindDockerfile(checkoutDir) is { } dockerfileRel)
            {
                var dfContent = await File.ReadAllTextAsync(Path.Combine(checkoutDir, dockerfileRel), ct);
                var exposedPort = ParseExposedPort(dfContent);
                singleImageTag = $"fcqa-img-{run.Id[..12]}";
                singleContainerName = $"fcqa-ctr-{run.Id[..12]}";

                var (bCode, bOut) = await RunProcessAsync("docker", checkoutDir,
                    ["build", "-t", singleImageTag, "-f", dockerfileRel, "."], null, TimeSpan.FromMinutes(6), ct);
                if (bCode != 0)
                    throw new InvalidOperationException($"Isolated Dockerfile build failed (exit {bCode}): {bOut[^Math.Min(bOut.Length, 1200)..]}");

                var (rCode, rOut) = await RunProcessAsync("docker", checkoutDir,
                    ["run", "-d", "--name", singleContainerName, "-p", $"127.0.0.1::{exposedPort}", singleImageTag],
                    null, TimeSpan.FromSeconds(30), ct);
                if (rCode != 0)
                    throw new InvalidOperationException($"Isolated container start failed (exit {rCode}): {rOut[^Math.Min(rOut.Length, 800)..]}");

                var (pCode, pOut) = await RunProcessAsync("docker", checkoutDir,
                    ["port", singleContainerName, exposedPort.ToString(System.Globalization.CultureInfo.InvariantCulture)],
                    null, TimeSpan.FromSeconds(15), ct);
                var pLine = pOut.Trim();
                if (pCode != 0 || !pLine.Contains(':') || !int.TryParse(pLine.Split(':')[^1], out var hostPort))
                    throw new InvalidOperationException($"Unable to inspect bound port for isolated container '{singleContainerName}': {pLine}");

                appUrl = $"http://{probeHost}:{hostPort}";
            }
            else
            {
                var (proc, startedUrl) = await StartIsolatedWebAppProcessAsync(checkoutDir, workRoot, ct);
                localPreviewProc = proc;
                appUrl = startedUrl;
            }

            await WaitForHttpReadyAsync(appUrl, ct);

            // 3. Execute Playwright verification against the isolated running application
            await ExecutePlaywrightVerificationAsync(run, target, appUrl, workRoot, artifactDir, ct, composeProject);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Visual QA run {RunId} failed for {IssueKey}@{HeadSha}", run.Id, delivery.IssueKey, headSha);
            run.Status = "Failed";
            run.FailedCases = Math.Max(1, run.TotalCases - run.PassedCases);
            run.Summary = ex.Message;
            run.FailureReasonsJson = JsonSerializer.Serialize(new[] { ex.Message }, FactoryJson.Options);
            run.CompletedAtUtc = DateTimeOffset.UtcNow.ToString("O");
            run.UpdatedAtUtc = run.CompletedAtUtc;
        }
        finally
        {
            if (localPreviewProc is not null)
            {
                try { if (!localPreviewProc.HasExited) localPreviewProc.Kill(entireProcessTree: true); } catch { }
                localPreviewProc.Dispose();
            }

            if (!string.IsNullOrWhiteSpace(singleContainerName))
            {
                try { await RunProcessAsync("docker", workRoot, ["rm", "-f", singleContainerName], null, TimeSpan.FromSeconds(20), CancellationToken.None); } catch { }
            }
            if (!string.IsNullOrWhiteSpace(singleImageTag))
            {
                try { await RunProcessAsync("docker", workRoot, ["rmi", "-f", singleImageTag], null, TimeSpan.FromSeconds(20), CancellationToken.None); } catch { }
            }

            // Tear down isolated Docker compose environment & volumes unconditionally
            if (!string.IsNullOrWhiteSpace(composeProject) && !string.IsNullOrWhiteSpace(composeConfigPath) &&
                !string.IsNullOrWhiteSpace(composeEnvPath) && !string.IsNullOrWhiteSpace(checkoutDir))
            {
                try
                {
                    await RunProcessAsync("docker", workRoot,
                        ["compose", "--project-name", composeProject, "--project-directory", checkoutDir,
                         "--env-file", composeEnvPath, "-f", composeConfigPath,
                         "down", "-v", "--remove-orphans", "--timeout", "15"],
                        null, TimeSpan.FromSeconds(45), CancellationToken.None);
                }
                catch (Exception cleanupEx)
                {
                    _logger.LogDebug(cleanupEx, "Best-effort Docker cleanup failed for {Project}", composeProject);
                }
            }

            try
            {
                if (Directory.Exists(workRoot))
                    Directory.Delete(workRoot, recursive: true);
            }
            catch { }

            _store.SaveVisualQaRun(run);
        }

        return run;
    }

    public async Task ExecutePlaywrightVerificationAsync(
        VisualQaRun run,
        ResolvedVisualTarget target,
        string appUrl,
        string workRoot,
        string artifactDir,
        CancellationToken ct,
        string? composeProjectName = null)
    {
        var pinnedDir = Path.Combine(workRoot, "pinned");
        Directory.CreateDirectory(pinnedDir);
        Directory.CreateDirectory(artifactDir);

        var hasSpec = target.SpecBytes.Length > 0;
        var hasHtmlRef = target.ReferenceBytes.Length > 0 &&
                         (target.Manifest?.ReferenceHtml is not null ||
                          target.ReferencePath.EndsWith(".html", StringComparison.OrdinalIgnoreCase));
        var hasRasterRefOnTarget = target.ReferenceBytes.Length > 0 &&
                                   !hasHtmlRef &&
                                   (target.ReferencePath.EndsWith(".png", StringComparison.OrdinalIgnoreCase) ||
                                    target.ReferencePath.EndsWith(".jpg", StringComparison.OrdinalIgnoreCase) ||
                                    target.ReferencePath.EndsWith(".jpeg", StringComparison.OrdinalIgnoreCase) ||
                                    target.ReferencePath.EndsWith(".webp", StringComparison.OrdinalIgnoreCase));
        var hasDesignArtifacts = hasSpec || hasHtmlRef || hasRasterRefOnTarget || (target.BoundAssets?.Count > 0);
        var hasExternalVerifier = hasSpec && hasHtmlRef && target.VerifierScriptBytes is { Length: > 0 };
        var manifestPath = Path.Combine(pinnedDir, "manifest.json");
        var specPath = Path.Combine(pinnedDir, "spec.json");
        var refPath = Path.Combine(pinnedDir, "reference.html");
        var verifierPath = Path.Combine(pinnedDir, "visual-qa.cjs");

        if (target.Manifest is not null)
        {
            await File.WriteAllTextAsync(manifestPath, JsonSerializer.Serialize(target.Manifest, FactoryJson.Options), ct);
        }
        if (hasSpec)
        {
            await File.WriteAllBytesAsync(specPath, target.SpecBytes, ct);
        }
        if (hasHtmlRef)
        {
            await File.WriteAllBytesAsync(refPath, target.ReferenceBytes, ct);
        }
        if (hasExternalVerifier)
        {
            await File.WriteAllBytesAsync(verifierPath, target.VerifierScriptBytes!, ct);
        }

        // Stage approved reference images for deterministic screenshot comparison + archival
        var refImagesConfig = new List<object>();
        var refArchiveDir = Path.Combine(artifactDir, "references");
        var refPinnedDir = Path.Combine(pinnedDir, "references");
        var assetList = target.BoundAssets?.Where(a => a.IsRasterImage).ToList() ?? [];
        var boundScreens = target.BoundScreens ?? [];
        var routeByScreenId = boundScreens.ToDictionary(s => s.ScreenId, s => s.Route ?? "/", StringComparer.OrdinalIgnoreCase);
        var screenByAssetPath = boundScreens
            .SelectMany(s => s.SafeAssets.Select(a => (Screen: s, Asset: a)))
            .ToDictionary(x => $"{x.Asset.AssetId}|{x.Asset.Sha256}", x => x.Screen, StringComparer.OrdinalIgnoreCase);

        foreach (var asset in assetList)
        {
            var imgBytes = DesignArtifactBlobStore.TryReadVerifiedBlob(_config, asset.Sha256, out var blobErr);
            if (imgBytes is null && blobErr is null &&
                target.ReferenceBytes.Length > 0 &&
                string.Equals(asset.Sha256, target.ReferenceSha256, StringComparison.OrdinalIgnoreCase))
            {
                imgBytes = target.ReferenceBytes;
            }
            if (imgBytes is null)
            {
                throw new DesignArtifactValidationException(
                    blobErr is not null ? DesignArtifactErrorCodes.HashMismatch : DesignArtifactErrorCodes.AssetMissing,
                    blobErr ?? $"Missing verified reference image blob for '{asset.Path}' (sha256={asset.Sha256}).");
            }

            screenByAssetPath.TryGetValue($"{asset.AssetId}|{asset.Sha256}", out var scrDef);
            var screenId = scrDef?.ScreenId ?? "primary";
            var ext = Path.GetExtension(asset.Path).ToLowerInvariant();
            if (string.IsNullOrWhiteSpace(ext)) ext = ".png";

            var safeScreen = SanitizePathSegment(screenId);
            var safeAsset = SanitizePathSegment(asset.AssetId);
            var pinnedImgDir = Path.Combine(refPinnedDir, safeScreen);
            var archiveImgDir = Path.Combine(refArchiveDir, safeScreen);
            Directory.CreateDirectory(pinnedImgDir);
            Directory.CreateDirectory(archiveImgDir);

            var pinnedImgPath = Path.Combine(pinnedImgDir, safeAsset + ext);
            var archiveImgPath = Path.Combine(archiveImgDir, safeAsset + ext);
            await File.WriteAllBytesAsync(pinnedImgPath, imgBytes, ct);
            await File.WriteAllBytesAsync(archiveImgPath, imgBytes, ct);

            refImagesConfig.Add(new
            {
                screenId,
                route = scrDef?.Route ?? routeByScreenId.GetValueOrDefault(screenId, "/"),
                assetId = asset.AssetId,
                role = asset.Role,
                viewport = asset.Viewport,
                width = asset.Width ?? 1440,
                height = asset.Height ?? 900,
                theme = asset.Theme,
                state = asset.State,
                sha256 = asset.Sha256,
                mediaType = asset.MediaType,
                required = scrDef?.Required ?? true,
                localPath = pinnedImgPath,
                archiveRelativePath = $"references/{safeScreen}/{safeAsset}{ext}"
            });
        }

        if (refImagesConfig.Count == 0 && hasRasterRefOnTarget)
        {
            var ext = Path.GetExtension(target.ReferencePath).ToLowerInvariant();
            var pinnedImgDir = Path.Combine(refPinnedDir, "primary");
            var archiveImgDir = Path.Combine(refArchiveDir, "primary");
            Directory.CreateDirectory(pinnedImgDir);
            Directory.CreateDirectory(archiveImgDir);
            var pinnedImgPath = Path.Combine(pinnedImgDir, "reference" + ext);
            var archiveImgPath = Path.Combine(archiveImgDir, "reference" + ext);
            await File.WriteAllBytesAsync(pinnedImgPath, target.ReferenceBytes, ct);
            await File.WriteAllBytesAsync(archiveImgPath, target.ReferenceBytes, ct);
            refImagesConfig.Add(new
            {
                screenId = "primary",
                route = "/",
                assetId = "primary-reference",
                role = "mockup",
                viewport = "desktop",
                width = 1440,
                height = 900,
                theme = "light",
                state = "default",
                sha256 = target.ReferenceSha256,
                mediaType = ext == ".png" ? "image/png" : "image/jpeg",
                required = true,
                localPath = pinnedImgPath,
                archiveRelativePath = $"references/primary/reference{ext}"
            });
        }

        var runnerScriptPath = Path.Combine(AppContext.BaseDirectory, "Execution", "Scripts", "visual-qa-runner.mjs");
        if (!File.Exists(runnerScriptPath))
            throw new FileNotFoundException($"Visual QA Playwright runner script not found at '{runnerScriptPath}'.");

        var cfgPath = Path.Combine(workRoot, "visual-qa-config.json");
        var runnerConfig = new
        {
            appUrl = appUrl.TrimEnd('/'),
            targetId = target.TargetId,
            designArtifactId = target.DesignArtifactId,
            designVersion = target.DesignVersion,
            artifactSource = target.ArtifactSource,
            artifactBundleSha256 = target.ArtifactBundleSha256,
            manifestPath = target.Manifest is not null ? manifestPath : null,
            specPath = hasSpec ? specPath : null,
            referencePath = hasHtmlRef ? refPath : null,
            verifierScriptPath = hasExternalVerifier ? verifierPath : null,
            referenceImages = refImagesConfig,
            boundScreens = boundScreens.Select(s => new
            {
                s.ScreenId,
                s.Name,
                route = s.Route ?? "/",
                s.Required
            }),
            thresholds = target.Manifest?.Thresholds ?? new DesignQualityThresholds(),
            artifactDir,
            taskId = run.TaskId,
            issueKey = run.IssueKey,
            headSha = run.HeadSha,
            baseSha = run.BaseSha,
            payloadHash = run.PayloadHash,
            specSha256 = target.SpecSha256,
            referenceSha256 = target.ReferenceSha256,
            requirementId = run.RequirementId,
            captureRunId = run.Id,
            workerId = run.DeveloperWorkerId,
            reviewerId = run.ReviewerId,
            independentReview = true,
            composeProject = composeProjectName,
            playwrightPath = _config["Factory:VisualQa:PlaywrightPath"],
            browserExecutablePath = _config["Factory:VisualQa:BrowserExecutablePath"]
        };
        await File.WriteAllTextAsync(cfgPath, JsonSerializer.Serialize(runnerConfig, FactoryJson.Options), ct);

        var (exitCode, output) = await RunProcessAsync("node", workRoot, [runnerScriptPath, cfgPath], null, TimeSpan.FromMinutes(6), ct);
        var doneAt = DateTimeOffset.UtcNow.ToString("O");
        run.CompletedAtUtc = doneAt;
        run.UpdatedAtUtc = doneAt;

        // Parse JSON output emitted by visual-qa-runner.mjs
        var jsonStart = output.IndexOf('{');
        var jsonEnd = output.LastIndexOf('}');
        if (jsonStart >= 0 && jsonEnd > jsonStart)
        {
            var jsonSlice = output[jsonStart..(jsonEnd + 1)];
            using var doc = JsonDocument.Parse(jsonSlice);
            var root = doc.RootElement;
            var total = root.TryGetProperty("totalCases", out var totEl) && totEl.TryGetInt32(out var tv) ? tv : run.TotalCases;
            var passed = root.TryGetProperty("passedCases", out var passEl) && passEl.TryGetInt32(out var pv) ? pv : 0;
            var failed = root.TryGetProperty("failedCases", out var failEl) && failEl.TryGetInt32(out var fv) ? fv : (total - passed);
            var verdict = root.TryGetProperty("verdict", out var vEl) ? vEl.GetString() : null;

            run.TotalCases = total;
            run.PassedCases = passed;
            run.FailedCases = failed;

            if (root.TryGetProperty("manifest", out var manEl))
                run.ScreenshotManifestJson = manEl.GetRawText();
            if (root.TryGetProperty("issues", out var issEl))
                run.FailureReasonsJson = issEl.GetRawText();
            if (root.TryGetProperty("consoleErrors", out var conEl))
                run.ConsoleErrorsJson = conEl.GetRawText();
            if (root.TryGetProperty("apiFailures", out var apiEl))
                run.ApiFailuresJson = apiEl.GetRawText();
            if (root.TryGetProperty("visualChecks", out var vcEl))
                run.VisualChecksJson = vcEl.GetRawText();
            if (root.TryGetProperty("deviations", out var devEl))
                run.DeviationsJson = devEl.GetRawText();
            if (root.TryGetProperty("screenResults", out var srEl))
                run.ScreenResultsJson = srEl.GetRawText();
            if (root.TryGetProperty("multimodalComparison", out var mcEl))
                run.MultimodalComparisonJson = mcEl.GetRawText();
            if (root.TryGetProperty("screensExpected", out var seEl) && seEl.TryGetInt32(out var se))
                run.ScreensExpected = se;
            if (root.TryGetProperty("screensVerified", out var svEl) && svEl.TryGetInt32(out var sv))
                run.ScreensVerified = sv;
            if (root.TryGetProperty("imagesCompared", out var icEl) && icEl.TryGetInt32(out var ic))
                run.ImagesCompared = ic;

            var verifierErr = root.TryGetProperty("verifierError", out var veEl) ? veEl.GetString() : null;
            if (exitCode == 0 && string.Equals(verdict, "PASS", StringComparison.OrdinalIgnoreCase) && failed == 0 && string.IsNullOrWhiteSpace(verifierErr))
            {
                run.Status = "Passed";
                run.Summary = $"Independent Visual QA passed all {passed}/{total} cases (target={target.TargetId}, source={target.ArtifactSource}).";
                return;
            }

            run.Status = "Failed";
            run.Summary = !string.IsNullOrWhiteSpace(verifierErr)
                ? $"Visual QA failed verification: {verifierErr}"
                : $"Visual QA failed {failed}/{total} case(s) for target={target.TargetId}.";
            return;
        }

        run.Status = "Failed";
        run.FailedCases = Math.Max(1, run.TotalCases);
        run.Summary = $"Playwright Visual QA runner exited with code {exitCode}: {output[^Math.Min(output.Length, 1000)..]}";
        run.FailureReasonsJson = JsonSerializer.Serialize(new[] { run.Summary }, FactoryJson.Options);
    }

    private static VisualQaRun CreateBaseRun(
        TaskDelivery delivery,
        ResolvedVisualTarget target,
        string headSha,
        string baseSha,
        string developerWorkerId,
        string reviewerId,
        string now) => new()
    {
        Id = Guid.NewGuid().ToString("N"),
        TaskId = delivery.TaskId,
        IssueKey = delivery.IssueKey,
        RepositoryId = delivery.RepositoryId,
        ExecutionId = null,
        PrNumber = delivery.PrNumber,
        HeadSha = headSha,
        BaseSha = baseSha,
        RequirementId = target.RequirementId,
        RequirementVersion = target.RequirementVersion,
        PayloadHash = target.PayloadHash,
        TargetName = target.TargetId,
        KnowledgeCommit = target.KnowledgeCommit,
        SpecSha256 = target.SpecSha256,
        ReferenceSha256 = target.ReferenceSha256,
        VerifierScriptSha256 = target.VerifierScriptSha256,
        DesignArtifactId = target.DesignArtifactId,
        DesignArtifactSource = target.ArtifactSource,
        DesignArtifactHash = target.ArtifactBundleSha256 ?? target.ReferenceSha256,
        DeveloperWorkerId = developerWorkerId,
        ReviewerId = reviewerId,
        IndependentReview = !string.Equals(developerWorkerId, reviewerId, StringComparison.OrdinalIgnoreCase),
        Status = "Running",
        TotalCases = Math.Max(1, target.ExpectedCaseCount),
        CreatedAtUtc = now,
        UpdatedAtUtc = now
    };

    private static Dictionary<string, string> BuildIsolatedTestEnvironment(ManagedCompose managed)
    {
        var env = new Dictionary<string, string>(StringComparer.Ordinal);
        const string testPassword = "QaIsolatedSecret0123456789abcdef";

        // Discover postgres DB service definitions from compose model for isolated connection strings
        var dbServices = new List<(string Service, string Db, string User)>();
        if (managed.Model["services"] is JsonObject services)
        {
            foreach (var (svcName, svcVal) in services)
            {
                if (svcVal is not JsonObject svcObj) continue;
                var image = svcObj["image"]?.GetValue<string>() ?? "";
                if (!image.Contains("postgres", StringComparison.OrdinalIgnoreCase)) continue;
                string db = "app_db", user = "postgres";
                if (svcObj["environment"] is JsonObject envObj)
                {
                    foreach (var (k, v) in envObj)
                    {
                        var raw = v?.GetValue<string>() ?? "";
                        var aliasKey = raw.StartsWith("${", StringComparison.Ordinal)
                            ? raw[2..].Split(':', '?')[0].TrimEnd('}')
                            : "";
                        var resolved = !string.IsNullOrEmpty(aliasKey) &&
                                       managed.OptionalDefaults is not null &&
                                       managed.OptionalDefaults.TryGetValue(aliasKey, out var optVal)
                            ? optVal
                            : (!raw.StartsWith('$') ? raw : "");
                        if (k.Equals("POSTGRES_DB", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(resolved))
                            db = resolved;
                        if (k.Equals("POSTGRES_USER", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(resolved))
                            user = resolved;
                    }
                }
                dbServices.Add((svcName, db, user));
            }
        }

        foreach (var (alias, varName) in managed.Interpolation)
        {
            if (managed.OptionalDefaults is not null && managed.OptionalDefaults.TryGetValue(alias, out var def))
            {
                env[alias] = def;
            }
            else if (varName.Contains("CONNECTION", StringComparison.OrdinalIgnoreCase))
            {
                var matched = dbServices.FirstOrDefault(d =>
                    varName.Split('_', '-').Any(tok => tok.Length > 2 && d.Service.Contains(tok, StringComparison.OrdinalIgnoreCase)));
                if (string.IsNullOrEmpty(matched.Service))
                    matched = dbServices.FirstOrDefault();
                if (!string.IsNullOrEmpty(matched.Service))
                    env[alias] = $"Host={matched.Service};Port=5432;Database={matched.Db};Username={matched.User};Password={testPassword}";
                else
                    env[alias] = "Host=localhost;Port=5432;Database=app_db;Username=postgres;Password=" + testPassword;
            }
            else if (varName.Contains("PASSWORD", StringComparison.OrdinalIgnoreCase) ||
                     varName.Contains("SECRET", StringComparison.OrdinalIgnoreCase) ||
                     varName.Contains("KEY", StringComparison.OrdinalIgnoreCase))
            {
                env[alias] = testPassword;
            }
            else
            {
                env[alias] = "qa_isolated_value";
            }
        }
        return env;
    }

    private static string? FindComposeFile(string checkoutDir, string? preferred)
    {
        if (!string.IsNullOrWhiteSpace(preferred) && DeploymentWorkspace.ReadText(checkoutDir, preferred) is not null)
            return preferred;
        foreach (var candidate in new[] { "docker-compose.yml", "docker-compose.yaml", "compose.yml", "compose.yaml" })
        {
            if (DeploymentWorkspace.ReadText(checkoutDir, candidate) is not null)
                return candidate;
        }
        return null;
    }

    private static string? FindDockerfile(string checkoutDir)
    {
        foreach (var candidate in new[] { "Dockerfile", "dockerfile", "docker/Dockerfile" })
        {
            if (File.Exists(Path.Combine(checkoutDir, candidate)))
                return candidate;
        }
        return null;
    }

    private static int ParseExposedPort(string dockerfileContent)
    {
        var m = System.Text.RegularExpressions.Regex.Match(
            dockerfileContent ?? "", @"^\s*EXPOSE\s+(\d{2,5})", System.Text.RegularExpressions.RegexOptions.Multiline | System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        return m.Success && int.TryParse(m.Groups[1].Value, out var p) && p is >= 1 and <= 65535 ? p : 80;
    }

    private static int AllocateLoopbackPort()
    {
        using var l = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        l.Start();
        return ((System.Net.IPEndPoint)l.LocalEndpoint).Port;
    }

    private static async Task<(Process Proc, string AppUrl)> StartIsolatedWebAppProcessAsync(
        string checkoutDir, string workRoot, CancellationToken ct)
    {
        // Build frontend if package.json exists without built dist/build assets
        var pkgPath = Path.Combine(checkoutDir, "package.json");
        var npmCmd = OperatingSystem.IsWindows() ? "npm.cmd" : "npm";
        if (File.Exists(pkgPath) &&
            !Directory.Exists(Path.Combine(checkoutDir, "dist")) &&
            !Directory.Exists(Path.Combine(checkoutDir, "build")))
        {
            var pkgText = await File.ReadAllTextAsync(pkgPath, ct);
            if (!File.Exists(Path.Combine(checkoutDir, "index.html")) && pkgText.Contains("\"build\"", StringComparison.OrdinalIgnoreCase))
            {
                await RunProcessAsync(npmCmd, checkoutDir, ["ci", "--no-audit", "--no-fund"], null, TimeSpan.FromMinutes(4), ct);
                await RunProcessAsync(npmCmd, checkoutDir, ["run", "build"], null, TimeSpan.FromMinutes(4), ct);
            }
        }

        // Locate serve root: dist (or nested browser), build, public, wwwroot, or checkoutDir with index.html
        var candidates = new[]
        {
            Path.Combine(checkoutDir, "dist", "browser"),
            Path.Combine(checkoutDir, "dist"),
            Path.Combine(checkoutDir, "build"),
            Path.Combine(checkoutDir, "public"),
            Path.Combine(checkoutDir, "wwwroot"),
            checkoutDir
        };
        var serveDir = candidates.FirstOrDefault(d => Directory.Exists(d) && File.Exists(Path.Combine(d, "index.html")));
        if (serveDir is null && Directory.Exists(Path.Combine(checkoutDir, "dist")))
        {
            serveDir = Directory.GetDirectories(Path.Combine(checkoutDir, "dist"), "browser", SearchOption.AllDirectories)
                .FirstOrDefault(d => File.Exists(Path.Combine(d, "index.html")));
        }

        if (serveDir is null)
        {
            throw new InvalidOperationException(
                "No compose manifest, Dockerfile, or static/built index.html root found for isolated Visual QA startup.");
        }

        var port = AllocateLoopbackPort();
        var serverJs = Path.Combine(workRoot, "spa-qa-server.mjs");
        await File.WriteAllTextAsync(serverJs, """
            import http from 'node:http';
            import fs from 'node:fs';
            import path from 'node:path';
            const [,, rootDir, portStr] = process.argv;
            const mime = {
              '.html': 'text/html; charset=utf-8', '.js': 'application/javascript; charset=utf-8',
              '.mjs': 'application/javascript; charset=utf-8', '.css': 'text/css; charset=utf-8',
              '.json': 'application/json', '.svg': 'image/svg+xml', '.png': 'image/png', '.jpg': 'image/jpeg'
            };
            const server = http.createServer((req, res) => {
              const reqPath = decodeURIComponent((req.url || '/').split('?')[0]);
              let target = path.join(rootDir, reqPath === '/' ? 'index.html' : reqPath);
              if (!target.startsWith(rootDir) || !fs.existsSync(target) || fs.statSync(target).isDirectory()) {
                target = path.join(rootDir, 'index.html');
              }
              const ext = path.extname(target).toLowerCase();
              res.writeHead(200, { 'Content-Type': mime[ext] || 'application/octet-stream' });
              fs.createReadStream(target).pipe(res);
            });
            server.listen(Number(portStr), '127.0.0.1');
            """, ct);

        var psi = new ProcessStartInfo("node")
        {
            WorkingDirectory = serveDir,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        psi.ArgumentList.Add(serverJs);
        psi.ArgumentList.Add(serveDir);
        psi.ArgumentList.Add(port.ToString(System.Globalization.CultureInfo.InvariantCulture));
        var proc = Process.Start(psi) ?? throw new InvalidOperationException("Failed to start isolated static SPA server.");
        return (proc, $"http://127.0.0.1:{port}");
    }

    private static async Task WaitForHttpReadyAsync(string appUrl, CancellationToken ct)
    {
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(5) };
        var deadline = DateTimeOffset.UtcNow.AddSeconds(60);
        while (DateTimeOffset.UtcNow < deadline && !ct.IsCancellationRequested)
        {
            try
            {
                using var resp = await http.GetAsync(appUrl, ct);
                if ((int)resp.StatusCode < 500)
                    return;
            }
            catch { }
            await Task.Delay(1000, ct);
        }
        throw new TimeoutException($"Isolated Docker test application did not become ready at {appUrl} within 60s.");
    }

    private static async Task<(int ExitCode, string Output)> RunProcessAsync(
        string fileName,
        string workingDirectory,
        IEnumerable<string> args,
        IReadOnlyDictionary<string, string>? extraEnv,
        TimeSpan timeout,
        CancellationToken ct)
    {
        var psi = new ProcessStartInfo(fileName)
        {
            WorkingDirectory = workingDirectory,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        foreach (var a in args) psi.ArgumentList.Add(a);
        if (extraEnv is not null)
        {
            foreach (var (k, v) in extraEnv)
                psi.Environment[k] = v;
        }

        using var proc = new Process { StartInfo = psi };
        var output = new StringBuilder();
        var sync = new object();
        proc.OutputDataReceived += (_, e) => { if (e.Data is not null) lock (sync) output.AppendLine(e.Data); };
        proc.ErrorDataReceived += (_, e) => { if (e.Data is not null) lock (sync) output.AppendLine(e.Data); };

        if (!proc.Start())
            return (-1, $"Failed to start '{fileName}'.");
        proc.BeginOutputReadLine();
        proc.BeginErrorReadLine();

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(timeout);
        try
        {
            await proc.WaitForExitAsync(cts.Token);
        }
        catch (OperationCanceledException)
        {
            try { proc.Kill(entireProcessTree: true); } catch { }
            return (-1, $"Process '{fileName}' timed out after {timeout.TotalSeconds:F0}s.\n{output}");
        }
        return (proc.ExitCode, output.ToString());
    }

    private static string[] ExtractChangedFiles(string? summaryJson)
    {
        if (string.IsNullOrWhiteSpace(summaryJson)) return [];
        try
        {
            using var doc = JsonDocument.Parse(summaryJson);
            if (doc.RootElement.TryGetProperty("changedFiles", out var arr) && arr.ValueKind == JsonValueKind.Array)
                return arr.EnumerateArray().Select(x => x.GetString() ?? "").Where(x => x.Length > 0).ToArray();
        }
        catch (JsonException) { }
        return [];
    }

    private static string SanitizePathSegment(string value) =>
        new((value ?? "unknown").Select(c => char.IsLetterOrDigit(c) || c is '-' or '_' ? c : '_').ToArray());
}
