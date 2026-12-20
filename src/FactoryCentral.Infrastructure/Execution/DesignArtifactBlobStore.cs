using System;
using System.IO;
using System.Security.Cryptography;
using Microsoft.Extensions.Configuration;

namespace FactoryCentral.Infrastructure.Execution;

/// <summary>
/// Content-addressed immutable storage for approved design artifact images, prototypes, and manifests.
/// </summary>
public static class DesignArtifactBlobStore
{
    public static string GetDesignArtifactsRoot(IConfiguration? config)
    {
        var dataDir = config?["Factory:DataDir"]
            ?? config?["Manager:DataDir"]
            ?? Path.Combine(AppContext.BaseDirectory, "data");
        return Path.GetFullPath(Path.Combine(dataDir, "design-artifacts"));
    }

    public static string GetBlobPath(IConfiguration? config, string sha256)
    {
        if (!DesignArtifactSecurityValidator.IsValidSha256Hex(sha256, out var norm))
            throw new ArgumentException($"Invalid SHA-256 '{sha256}'.", nameof(sha256));

        var root = Path.Combine(GetDesignArtifactsRoot(config), "blobs", norm[..2]);
        return Path.GetFullPath(Path.Combine(root, norm));
    }

    public static string SaveImmutableBlob(IConfiguration? config, byte[] bytes, string expectedSha256)
    {
        if (!DesignArtifactSecurityValidator.IsValidSha256Hex(expectedSha256, out var norm))
            throw new DesignArtifactValidationException(DesignArtifactErrorCodes.HashInvalid, $"Invalid SHA-256 '{expectedSha256}'.");

        var actual = Convert.ToHexStringLower(SHA256.HashData(bytes));
        if (!string.Equals(actual, norm, StringComparison.Ordinal))
            throw new DesignArtifactValidationException(
                DesignArtifactErrorCodes.HashMismatch,
                $"Cannot persist design blob: expected SHA-256 '{norm}', actual '{actual}'.");

        var destPath = GetBlobPath(config, norm);
        var dir = Path.GetDirectoryName(destPath)!;
        Directory.CreateDirectory(dir);

        if (File.Exists(destPath))
        {
            var info = new FileInfo(destPath);
            if (info.LinkTarget is not null)
                throw new DesignArtifactValidationException(DesignArtifactErrorCodes.SymlinkForbidden, $"Stored blob path '{destPath}' is a symlink.");

            var existingBytes = File.ReadAllBytes(destPath);
            var existingHash = Convert.ToHexStringLower(SHA256.HashData(existingBytes));
            if (string.Equals(existingHash, norm, StringComparison.Ordinal))
                return destPath;

            throw new DesignArtifactValidationException(
                DesignArtifactErrorCodes.HashMismatch,
                $"Stored immutable blob '{destPath}' is corrupted (hash '{existingHash}' != '{norm}').");
        }

        var tempPath = Path.Combine(dir, $"{norm}.{Guid.NewGuid():N}.tmp");
        try
        {
            File.WriteAllBytes(tempPath, bytes);
            File.Move(tempPath, destPath, overwrite: false);
        }
        catch (IOException) when (File.Exists(destPath))
        {
            // Concurrent writer finished first; verify existing matches norm
            var existingHash = Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(destPath)));
            if (!string.Equals(existingHash, norm, StringComparison.Ordinal))
                throw new DesignArtifactValidationException(
                    DesignArtifactErrorCodes.HashMismatch,
                    $"Concurrent stored immutable blob '{destPath}' hash mismatch ('{existingHash}' != '{norm}').");
        }
        finally
        {
            if (File.Exists(tempPath))
            {
                try { File.Delete(tempPath); } catch { }
            }
        }

        return destPath;
    }

    public static byte[]? TryReadVerifiedBlob(IConfiguration? config, string expectedSha256, out string? error)
    {
        error = null;
        if (!DesignArtifactSecurityValidator.IsValidSha256Hex(expectedSha256, out var norm))
        {
            error = $"Invalid SHA-256 '{expectedSha256}'.";
            return null;
        }

        var path = GetBlobPath(config, norm);
        if (!File.Exists(path))
            return null;

        var info = new FileInfo(path);
        if (info.LinkTarget is not null)
        {
            error = $"Stored design blob '{path}' is a symlink.";
            return null;
        }

        var bytes = File.ReadAllBytes(path);
        var actual = Convert.ToHexStringLower(SHA256.HashData(bytes));
        if (!string.Equals(actual, norm, StringComparison.Ordinal))
        {
            error = $"Stored design blob '{norm}' failed integrity verification (actual '{actual}').";
            return null;
        }

        return bytes;
    }
}

public sealed class DesignArtifactValidationException(string errorCode, string message) : Exception($"[{errorCode}] {message}")
{
    public string ErrorCode { get; } = errorCode;
    public string DetailMessage { get; } = message;
}
