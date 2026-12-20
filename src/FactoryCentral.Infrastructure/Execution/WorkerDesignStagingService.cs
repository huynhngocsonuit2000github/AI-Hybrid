using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using FactoryCentral.Application.Contracts;
using FactoryCentral.Domain.Execution;
using FactoryCentral.Infrastructure.Connectivity;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace FactoryCentral.Infrastructure.Execution;

public sealed record StagedWorkerDesignContext(
    string RemoteDir,
    string ManifestPath,
    string? PrototypePath,
    string[] ApprovedImagePaths,
    string[] ActualScreenshotPaths,
    string MultimodalGuidanceBlock);

/// <summary>
/// Stages cryptographically verified approved design artifacts (images, prototypes, manifest) and
/// actual Visual QA screenshots into an isolated read-only-mounted worker workspace staging directory.
/// </summary>
public sealed class WorkerDesignStagingService(
    WorkerSshClient ssh,
    IConfiguration config,
    ILogger<WorkerDesignStagingService> logger)
{
    public async Task<StagedWorkerDesignContext?> StageAsync(
        StoredWorkerRef worker,
        string executionId,
        ResolvedVisualTarget target,
        string? actualScreenshotDir,
        bool includeActualScreenshots,
        CancellationToken ct)
    {
        if (!string.IsNullOrWhiteSpace(target.ResolutionError))
            throw new DesignArtifactValidationException(
                target.ErrorCode ?? DesignArtifactErrorCodes.ManifestInvalid,
                target.ResolutionError);

        var safeExecId = SanitizeSegment(executionId);
        var wsRoot = (worker.Public.Connection.WorkspaceRoot ?? "/workspace").TrimEnd('/');
        if (!wsRoot.StartsWith('/'))
            wsRoot = "/workspace";

        var remoteDir = $"{wsRoot}/.fc-design/{safeExecId}";
        var uploadItems = new List<(string RelativePath, byte[] Bytes, string ExpectedSha256, string Kind, string Description)>();

        // 1. Stage canonical manifest.json
        var manifestJson = target.Manifest is not null
            ? JsonSerializer.Serialize(target.Manifest, FactoryJson.Options)
            : JsonSerializer.Serialize(new
            {
                target.DesignArtifactId,
                target.DesignVersion,
                target.TargetId,
                target.RequirementId,
                target.RequirementVersion,
                target.PayloadHash,
                target.KnowledgeCommit,
                target.ArtifactBundleSha256
            }, FactoryJson.Options);
        var manifestBytes = Encoding.UTF8.GetBytes(manifestJson);
        uploadItems.Add(("manifest.json", manifestBytes, Convert.ToHexStringLower(SHA256.HashData(manifestBytes)), "manifest", "Design manifest"));

        // 2. Stage spec.json if available
        if (target.SpecBytes.Length > 0)
        {
            var specSha = Convert.ToHexStringLower(SHA256.HashData(target.SpecBytes));
            uploadItems.Add(("spec.json", target.SpecBytes, specSha, "spec", "Design spec"));
        }

        // 3. Stage executable HTML prototype if present
        string? stagedProtoPath = null;
        if (target.ReferenceBytes.Length > 0 &&
            (target.Manifest?.ReferenceHtml is not null ||
             target.ReferencePath.EndsWith(".html", StringComparison.OrdinalIgnoreCase)))
        {
            var protoSha = Convert.ToHexStringLower(SHA256.HashData(target.ReferenceBytes));
            if (!string.IsNullOrWhiteSpace(target.ReferenceSha256) &&
                !string.Equals(protoSha, target.ReferenceSha256, StringComparison.OrdinalIgnoreCase))
            {
                throw new DesignArtifactValidationException(
                    DesignArtifactErrorCodes.HashMismatch,
                    $"HTML prototype SHA-256 mismatch before staging: expected '{target.ReferenceSha256}', actual '{protoSha}'.");
            }
            uploadItems.Add(("reference.html", target.ReferenceBytes, protoSha, "prototype", "Executable HTML prototype"));
            stagedProtoPath = $"{remoteDir}/reference.html";
        }

        // 4. Stage ALL bound approved screen images/assets with strict local blob SHA-256 re-verification
        var approvedImagePaths = new List<string>();
        var seenRelPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "manifest.json", "spec.json", "reference.html" };

        var boundAssets = target.BoundAssets ?? [];
        foreach (var asset in boundAssets)
        {
            var bytes = DesignArtifactBlobStore.TryReadVerifiedBlob(config, asset.Sha256, out var err);
            if (bytes is null)
            {
                // Single raster asset passed directly via ResolvedVisualTarget.ReferenceBytes without Manifest blob fallback check
                if (string.IsNullOrWhiteSpace(err) &&
                    target.ReferenceBytes.Length > 0 &&
                    string.Equals(asset.Sha256, target.ReferenceSha256, StringComparison.OrdinalIgnoreCase))
                {
                    var actualRefSha = Convert.ToHexStringLower(SHA256.HashData(target.ReferenceBytes));
                    if (string.Equals(actualRefSha, asset.Sha256, StringComparison.OrdinalIgnoreCase))
                        bytes = target.ReferenceBytes;
                }
            }

            if (bytes is null)
            {
                throw new DesignArtifactValidationException(
                    err is not null ? DesignArtifactErrorCodes.HashMismatch : DesignArtifactErrorCodes.AssetMissing,
                    err ?? $"Verified design asset '{asset.Path}' (sha256={asset.Sha256}) could not be loaded from Central immutable store.");
            }

            var rel = asset.LocalRelativePath;
            if (string.IsNullOrWhiteSpace(rel) ||
                rel.Contains("..", StringComparison.Ordinal) ||
                rel.Contains('\\') ||
                rel.StartsWith('/'))
            {
                var ext = Path.GetExtension(asset.Path).ToLowerInvariant();
                if (string.IsNullOrWhiteSpace(ext)) ext = ".png";
                rel = $"screens/{SanitizeSegment(asset.AssetId)}{ext}";
            }

            if (!seenRelPaths.Add(rel))
                continue;

            var remoteAssetPath = $"{remoteDir}/{rel}";
            uploadItems.Add((rel, bytes, asset.Sha256.ToLowerInvariant(), asset.IsRasterImage ? "approved-image" : "asset",
                $"[APPROVED {asset.Role}/{asset.Viewport}/{asset.Theme}/{asset.State}] {asset.Path} (sha256={asset.Sha256})"));

            if (asset.IsRasterImage)
                approvedImagePaths.Add(remoteAssetPath);
        }

        // Legacy image reference directly on target when BoundAssets is empty
        if (approvedImagePaths.Count == 0 &&
            target.ReferenceBytes.Length > 0 &&
            IsImagePath(target.ReferencePath))
        {
            var actualRefSha = Convert.ToHexStringLower(SHA256.HashData(target.ReferenceBytes));
            if (!string.IsNullOrWhiteSpace(target.ReferenceSha256) &&
                !string.Equals(actualRefSha, target.ReferenceSha256, StringComparison.OrdinalIgnoreCase))
            {
                throw new DesignArtifactValidationException(
                    DesignArtifactErrorCodes.HashMismatch,
                    $"Reference image SHA-256 mismatch before staging: expected '{target.ReferenceSha256}', actual '{actualRefSha}'.");
            }
            var ext = Path.GetExtension(target.ReferencePath).ToLowerInvariant();
            var rel = $"screens/primary/reference{ext}";
            uploadItems.Add((rel, target.ReferenceBytes, actualRefSha, "approved-image",
                $"[APPROVED reference] {target.ReferencePath} (sha256={actualRefSha})"));
            approvedImagePaths.Add($"{remoteDir}/{rel}");
        }

        // 5. Stage actual captured application screenshots for independent PR review / review_fix comparison
        var actualImagePaths = new List<string>();
        if (includeActualScreenshots && !string.IsNullOrWhiteSpace(actualScreenshotDir) && Directory.Exists(actualScreenshotDir))
        {
            var fullDir = Path.GetFullPath(actualScreenshotDir);
            var files = Directory.GetFiles(fullDir, "*.*", SearchOption.TopDirectoryOnly)
                .Where(IsImagePath)
                .OrderBy(f => f, StringComparer.OrdinalIgnoreCase)
                .Take(12);

            foreach (var file in files)
            {
                var info = new FileInfo(file);
                if (info.LinkTarget is not null || info.Length == 0 || info.Length > DesignArtifactSecurityValidator.MaxImageAssetBytes)
                    continue;
                var fileBytes = await File.ReadAllBytesAsync(file, ct);
                var safeName = SanitizeFileName(Path.GetFileName(file));
                var rel = $"actual/{safeName}";
                if (!seenRelPaths.Add(rel))
                    continue;
                var sha = Convert.ToHexStringLower(SHA256.HashData(fileBytes));
                uploadItems.Add((rel, fileBytes, sha, "actual-screenshot",
                    $"[ACTUAL APP SCREENSHOT] {safeName} (sha256={sha})"));
                actualImagePaths.Add($"{remoteDir}/{rel}");
            }
        }

        if (uploadItems.Count <= 1 && approvedImagePaths.Count == 0 && stagedProtoPath is null)
            return null;

        // Ensure remote directories exist cleanly without symlink risks
        var subDirs = uploadItems
            .Select(x => Path.GetDirectoryName(x.RelativePath)?.Replace('\\', '/'))
            .Where(d => !string.IsNullOrWhiteSpace(d))
            .Distinct(StringComparer.Ordinal)
            .Select(d => $"{remoteDir}/{d}")
            .Prepend(remoteDir)
            .ToArray();

        var mkdirCmd = "set -eu; mkdir -p " + string.Join(" ", subDirs.Select(Quote)) +
                       $"; chmod 755 {Quote(remoteDir)}";
        var prepRes = await ssh.Run(worker, mkdirCmd, "/", 15, ct);
        if (!prepRes.Success)
            throw new DesignArtifactValidationException(
                DesignArtifactErrorCodes.AssetMissing,
                $"Could not create worker design staging directory '{remoteDir}': {prepRes.Message}");

        try
        {
            var checksumLines = new List<string>();
            foreach (var item in uploadItems)
            {
                var dest = $"{remoteDir}/{item.RelativePath}";
                var up = await ssh.Publish(worker, dest, item.Bytes, 30, ct);
                if (!up.Success)
                {
                    throw new DesignArtifactValidationException(
                        DesignArtifactErrorCodes.AssetMissing,
                        $"Failed uploading verified design file '{item.RelativePath}' to worker: {up.Message}");
                }
                checksumLines.Add($"{item.ExpectedSha256}  {dest}");
            }

            // Write attachment image path list (for codex -i / agy read_file) and checksum manifest
            var allAttachedImages = approvedImagePaths.Concat(actualImagePaths).Take(24).ToArray();
            var attachListBytes = Encoding.UTF8.GetBytes(string.Join("\n", allAttachedImages) + (allAttachedImages.Length > 0 ? "\n" : ""));
            var upAttach = await ssh.Publish(worker, $"{remoteDir}/.fc-attach-images.txt", attachListBytes, 15, ct);
            if (!upAttach.Success)
                throw new DesignArtifactValidationException(DesignArtifactErrorCodes.AssetMissing, "Failed uploading image attachment index to worker.");

            var checksumBytes = Encoding.UTF8.GetBytes(string.Join("\n", checksumLines) + "\n");
            var upCk = await ssh.Publish(worker, $"{remoteDir}/.fc-checksums.sha256", checksumBytes, 15, ct);
            if (!upCk.Success)
                throw new DesignArtifactValidationException(DesignArtifactErrorCodes.AssetMissing, "Failed uploading design checksum index to worker.");

            // Cryptographically verify every staged file INSIDE the worker container before launching AI agent
            var verifyCmd = $"set -eu; [ ! -L {Quote(remoteDir)} ]; sha256sum -c {Quote(remoteDir + "/.fc-checksums.sha256")} >/dev/null; chmod -R a-w {Quote(remoteDir)} || true";
            var verifyRes = await ssh.Run(worker, verifyCmd, "/", 15, ct);
            if (!verifyRes.Success)
            {
                throw new DesignArtifactValidationException(
                    DesignArtifactErrorCodes.HashMismatch,
                    $"Worker SHA-256 verification failed after staging '{remoteDir}': {verifyRes.Stderr} {verifyRes.Message}");
            }

            var guide = new StringBuilder();
            guide.AppendLine($"STAGED READ-ONLY DESIGN WORKSPACE: {remoteDir}");
            guide.AppendLine($"- Manifest: {remoteDir}/manifest.json");
            if (stagedProtoPath is not null)
                guide.AppendLine($"- Executable HTML Prototype: {stagedProtoPath}");
            foreach (var item in uploadItems.Where(x => x.Kind is "approved-image" or "actual-screenshot"))
                guide.AppendLine($"- {remoteDir}/{item.RelativePath} -> {item.Description}");
            guide.AppendLine("MANDATORY MULTIMODAL INSTRUCTION: Inspect EVERY staged approved design image (and actual screenshot when present) using your vision/image capabilities (`read_file` in AGY or attached `-i` images in Codex) before implementing or rendering a verdict.");

            logger.LogInformation("Staged {Count} verified design files ({ImageCount} approved images, {ActualCount} actual screenshots) into {RemoteDir} on worker {Worker}.",
                uploadItems.Count, approvedImagePaths.Count, actualImagePaths.Count, remoteDir, worker.Public.Connection.Name);

            return new StagedWorkerDesignContext(
                RemoteDir: remoteDir,
                ManifestPath: $"{remoteDir}/manifest.json",
                PrototypePath: stagedProtoPath,
                ApprovedImagePaths: approvedImagePaths.ToArray(),
                ActualScreenshotPaths: actualImagePaths.ToArray(),
                MultimodalGuidanceBlock: guide.ToString());
        }
        catch
        {
            await CleanupAsync(worker, remoteDir);
            throw;
        }
    }

    public async Task CleanupAsync(StoredWorkerRef worker, string? remoteDir)
    {
        if (string.IsNullOrWhiteSpace(remoteDir) || !remoteDir.Contains("/.fc-design/", StringComparison.Ordinal))
            return;

        try
        {
            await ssh.Run(worker, $"chmod -R u+rwX {Quote(remoteDir)} 2>/dev/null || true; rm -rf -- {Quote(remoteDir)}", "/", 12, CancellationToken.None);
        }
        catch { }
    }

    private static bool IsImagePath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;
        var ext = Path.GetExtension(path).ToLowerInvariant();
        return ext is ".png" or ".jpg" or ".jpeg" or ".webp";
    }

    private static string SanitizeSegment(string value)
    {
        var chars = (value ?? "exec").Trim().Select(c => char.IsLetterOrDigit(c) || c is '-' or '_' ? c : '-').ToArray();
        return chars.Length > 0 ? new string(chars) : "exec";
    }

    private static string SanitizeFileName(string name)
    {
        var ext = Path.GetExtension(name).ToLowerInvariant();
        var stem = Path.GetFileNameWithoutExtension(name);
        return $"{SanitizeSegment(stem)}{ext}";
    }

    private static string Quote(string arg) => "'" + arg.Replace("'", "'\"'\"'") + "'";
}
