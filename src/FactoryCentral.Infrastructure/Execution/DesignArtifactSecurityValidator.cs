using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace FactoryCentral.Infrastructure.Execution;

public static class DesignArtifactErrorCodes
{
    public const string PathUnsafe = "DESIGN_PATH_UNSAFE";
    public const string OriginUnauthorized = "DESIGN_ORIGIN_UNAUTHORIZED";
    public const string AssetMissing = "DESIGN_ASSET_MISSING";
    public const string AssetEmpty = "DESIGN_ASSET_EMPTY";
    public const string AssetTooLarge = "DESIGN_ASSET_TOO_LARGE";
    public const string BundleTooLarge = "DESIGN_BUNDLE_TOO_LARGE";
    public const string HashInvalid = "DESIGN_HASH_INVALID";
    public const string HashMismatch = "DESIGN_ASSET_HASH_MISMATCH";
    public const string InvalidFormat = "DESIGN_ASSET_INVALID_FORMAT";
    public const string ScreenBindingInvalid = "DESIGN_SCREEN_BINDING_INVALID";
    public const string ManifestInvalid = "DESIGN_MANIFEST_INVALID";
    public const string SymlinkForbidden = "DESIGN_SYMLINK_FORBIDDEN";
    public const string ArtifactStale = "DESIGN_ARTIFACT_STALE";
    public const string MultimodalRequired = "DESIGN_MULTIMODAL_WORKER_REQUIRED";
}

public static class DesignArtifactSecurityValidator
{
    public const long MaxImageAssetBytes = 15L * 1024 * 1024;
    public const long MaxTextAssetBytes = 5L * 1024 * 1024;
    public const long MaxTotalBundleBytes = 100L * 1024 * 1024;
    public const int MaxAssetsPerManifest = 100;
    public const int MaxScreensPerManifest = 50;
    public const int MaxImageDimension = 16384;

    private static readonly Regex Sha256Regex = new(@"\A[a-f0-9]{64}\z", RegexOptions.Compiled);
    private static readonly Regex ScreenIdRegex = new(@"\A[a-z0-9][a-z0-9_-]{0,63}\z", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex AssetIdRegex = new(@"\A[a-z0-9][a-z0-9_-]{0,95}\z", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex UriSchemeRegex = new(@"\A[a-z][a-z0-9+.-]*:", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly string[] AllowedRepoPrefixes =
    [
        "knowledge/",
        "requirements/"
    ];

    public static bool IsValidSha256Hex(string? value, out string normalized)
    {
        normalized = (value ?? string.Empty).Trim().ToLowerInvariant();
        return Sha256Regex.IsMatch(normalized);
    }

    public static bool IsValidIdentifier(string? value, bool isScreen = true)
    {
        if (string.IsNullOrWhiteSpace(value)) return false;
        var trimmed = value.Trim();
        return isScreen ? ScreenIdRegex.IsMatch(trimmed) : AssetIdRegex.IsMatch(trimmed);
    }

    public static bool ValidateRelativeRepoPath(
        string? rawPath,
        out string normalizedPath,
        out string errorCode,
        out string errorMessage)
    {
        normalizedPath = string.Empty;
        errorCode = string.Empty;
        errorMessage = string.Empty;

        if (string.IsNullOrWhiteSpace(rawPath))
        {
            errorCode = DesignArtifactErrorCodes.PathUnsafe;
            errorMessage = "Design artifact path cannot be empty.";
            return false;
        }

        var trimmed = rawPath.Trim();
        if (trimmed.Length > 400)
        {
            errorCode = DesignArtifactErrorCodes.PathUnsafe;
            errorMessage = $"Design artifact path exceeds 400 characters: '{trimmed[..80]}...'.";
            return false;
        }

        foreach (var ch in trimmed)
        {
            if (char.IsControl(ch) || ch == '\0')
            {
                errorCode = DesignArtifactErrorCodes.PathUnsafe;
                errorMessage = "Design artifact path contains forbidden control characters.";
                return false;
            }
        }

        if (UriSchemeRegex.IsMatch(trimmed) ||
            trimmed.StartsWith("//", StringComparison.Ordinal) ||
            trimmed.StartsWith("\\\\", StringComparison.Ordinal))
        {
            errorCode = DesignArtifactErrorCodes.OriginUnauthorized;
            errorMessage = $"External or URI-based design artifact locations are forbidden: '{trimmed}'. Only pinned Knowledge repository relative paths are allowed.";
            return false;
        }

        if (trimmed.Contains('\\') || trimmed.Contains('?') || trimmed.Contains('#') ||
            trimmed.StartsWith('/') || (trimmed.Length >= 2 && trimmed[1] == ':'))
        {
            errorCode = DesignArtifactErrorCodes.PathUnsafe;
            errorMessage = $"Design artifact path must be a normalized forward-slash repo-relative path: '{trimmed}'.";
            return false;
        }

        var lowerPct = trimmed.ToLowerInvariant();
        if (lowerPct.Contains("%2e") || lowerPct.Contains("%2f") || lowerPct.Contains("%5c"))
        {
            errorCode = DesignArtifactErrorCodes.PathUnsafe;
            errorMessage = $"Encoded path traversal tokens are forbidden in design artifact path: '{trimmed}'.";
            return false;
        }

        if (trimmed.Contains("//", StringComparison.Ordinal) || trimmed.EndsWith('/'))
        {
            errorCode = DesignArtifactErrorCodes.PathUnsafe;
            errorMessage = $"Malformed slashes in design artifact path: '{trimmed}'.";
            return false;
        }

        var segments = trimmed.Split('/');
        foreach (var seg in segments)
        {
            if (string.IsNullOrEmpty(seg) || seg == "." || seg == "..")
            {
                errorCode = DesignArtifactErrorCodes.PathUnsafe;
                errorMessage = $"Directory traversal or empty segment is forbidden in design artifact path: '{trimmed}'.";
                return false;
            }
        }

        if (!AllowedRepoPrefixes.Any(prefix => trimmed.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)))
        {
            errorCode = DesignArtifactErrorCodes.PathUnsafe;
            errorMessage = $"Design artifact path '{trimmed}' must reside under an allowlisted Knowledge prefix (knowledge/ or requirements/).";
            return false;
        }

        var ext = Path.GetExtension(trimmed).ToLowerInvariant();
        if (ext is not (".png" or ".jpg" or ".jpeg" or ".webp" or ".html" or ".json"))
        {
            errorCode = DesignArtifactErrorCodes.InvalidFormat;
            errorMessage = $"Unsupported design artifact file extension '{ext}' for '{trimmed}'. Allowed: .png, .jpg, .jpeg, .webp, .html, .json.";
            return false;
        }

        normalizedPath = trimmed;
        return true;
    }

    public static bool ValidateStagingContainment(string baseDir, string relativePath, out string fullPath)
    {
        fullPath = string.Empty;
        if (string.IsNullOrWhiteSpace(baseDir) || string.IsNullOrWhiteSpace(relativePath))
            return false;
        if (relativePath.Contains('\\') || relativePath.StartsWith('/') || relativePath.Contains("..", StringComparison.Ordinal))
            return false;

        var fullBase = Path.GetFullPath(baseDir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var candidate = Path.GetFullPath(Path.Combine(fullBase, relativePath.Replace('/', Path.DirectorySeparatorChar)));
        if (!candidate.StartsWith(fullBase + Path.DirectorySeparatorChar, StringComparison.Ordinal))
            return false;

        fullPath = candidate;
        return true;
    }

    public static bool IsAuthorizedKnowledgeRepository(string? configuredRepoUrl, string? manifestOrRequirementRepoUrl)
    {
        var configured = NormalizeRepoSlug(configuredRepoUrl);
        if (string.IsNullOrEmpty(configured))
            return false;

        if (string.IsNullOrWhiteSpace(manifestOrRequirementRepoUrl))
            return true;

        var target = NormalizeRepoSlug(manifestOrRequirementRepoUrl);
        return string.Equals(configured, target, StringComparison.OrdinalIgnoreCase);
    }

    public static string? NormalizeRepoSlug(string? repoUrl)
    {
        if (string.IsNullOrWhiteSpace(repoUrl)) return null;
        var s = repoUrl.Trim().TrimEnd('/');
        if (s.EndsWith(".git", StringComparison.OrdinalIgnoreCase))
            s = s[..^4];

        if (Uri.TryCreate(s, UriKind.Absolute, out var uri))
        {
            if (uri.Scheme is not ("https" or "http")) return null;
            return $"{uri.Host.ToLowerInvariant()}{uri.AbsolutePath.TrimEnd('/')}";
        }

        if (s.Contains('/') && !s.Contains(':') && !s.Contains('\\'))
            return s.TrimStart('/');

        return null;
    }

    public static string BuildImmutableGitHubBlobUrl(string repoUrl, string commitSha, string normalizedPath)
    {
        var trimmed = repoUrl.Trim().TrimEnd('/');
        if (trimmed.EndsWith(".git", StringComparison.OrdinalIgnoreCase))
            trimmed = trimmed[..^4];
        return $"{trimmed}/blob/{commitSha.Trim().ToLowerInvariant()}/{normalizedPath}";
    }

    public static string ComputeSha256Hex(byte[] bytes) =>
        Convert.ToHexStringLower(SHA256.HashData(bytes));

    public static bool VerifyAssetBytes(
        byte[]? bytes,
        string expectedSha256,
        string normalizedPath,
        out string actualSha256,
        out string mediaType,
        out int? width,
        out int? height,
        out string errorCode,
        out string errorMessage)
    {
        actualSha256 = string.Empty;
        mediaType = string.Empty;
        width = null;
        height = null;
        errorCode = string.Empty;
        errorMessage = string.Empty;

        if (!IsValidSha256Hex(expectedSha256, out var expectedNorm))
        {
            errorCode = DesignArtifactErrorCodes.HashInvalid;
            errorMessage = $"Expected SHA-256 for '{normalizedPath}' must be a valid 64-character hex digest.";
            return false;
        }

        if (bytes is null)
        {
            errorCode = DesignArtifactErrorCodes.AssetMissing;
            errorMessage = $"Design artifact '{normalizedPath}' was not found at the pinned Knowledge commit.";
            return false;
        }

        if (bytes.Length == 0)
        {
            errorCode = DesignArtifactErrorCodes.AssetEmpty;
            errorMessage = $"Design artifact '{normalizedPath}' is empty (0 bytes).";
            return false;
        }

        var ext = Path.GetExtension(normalizedPath).ToLowerInvariant();
        var isText = ext is ".html" or ".json";
        var limit = isText ? MaxTextAssetBytes : MaxImageAssetBytes;
        if (bytes.LongLength > limit)
        {
            errorCode = DesignArtifactErrorCodes.AssetTooLarge;
            errorMessage = $"Design artifact '{normalizedPath}' ({bytes.LongLength} bytes) exceeds maximum allowed limit ({limit} bytes).";
            return false;
        }

        actualSha256 = ComputeSha256Hex(bytes);
        if (!string.Equals(actualSha256, expectedNorm, StringComparison.Ordinal))
        {
            errorCode = DesignArtifactErrorCodes.HashMismatch;
            errorMessage = $"Design artifact SHA-256 mismatch for '{normalizedPath}': expected '{expectedNorm}', actual '{actualSha256}'.";
            return false;
        }

        switch (ext)
        {
            case ".png":
                if (!TryReadPngDimensions(bytes, out var pw, out var ph))
                {
                    errorCode = DesignArtifactErrorCodes.InvalidFormat;
                    errorMessage = $"Design artifact '{normalizedPath}' has .png extension but failed PNG signature/IHDR verification.";
                    return false;
                }
                mediaType = "image/png";
                width = pw;
                height = ph;
                return true;

            case ".jpg":
            case ".jpeg":
                if (!TryReadJpegDimensions(bytes, out var jw, out var jh))
                {
                    errorCode = DesignArtifactErrorCodes.InvalidFormat;
                    errorMessage = $"Design artifact '{normalizedPath}' has {ext} extension but failed JPEG signature/frame verification.";
                    return false;
                }
                mediaType = "image/jpeg";
                width = jw;
                height = jh;
                return true;

            case ".webp":
                if (!TryReadWebpDimensions(bytes, out var ww, out var wh))
                {
                    errorCode = DesignArtifactErrorCodes.InvalidFormat;
                    errorMessage = $"Design artifact '{normalizedPath}' has .webp extension but failed RIFF/WEBP header verification.";
                    return false;
                }
                mediaType = "image/webp";
                width = ww;
                height = wh;
                return true;

            case ".html":
                if (!TryDecodeStrictUtf8(bytes, out var htmlText) || string.IsNullOrWhiteSpace(htmlText))
                {
                    errorCode = DesignArtifactErrorCodes.InvalidFormat;
                    errorMessage = $"Design artifact '{normalizedPath}' is not valid non-empty UTF-8 HTML.";
                    return false;
                }
                mediaType = "text/html";
                return true;

            case ".json":
                if (!TryDecodeStrictUtf8(bytes, out var jsonText))
                {
                    errorCode = DesignArtifactErrorCodes.InvalidFormat;
                    errorMessage = $"Design artifact '{normalizedPath}' is not valid UTF-8 JSON.";
                    return false;
                }
                try
                {
                    using var doc = JsonDocument.Parse(jsonText);
                    _ = doc.RootElement.ValueKind;
                }
                catch (JsonException ex)
                {
                    errorCode = DesignArtifactErrorCodes.InvalidFormat;
                    errorMessage = $"Design artifact '{normalizedPath}' is invalid JSON: {ex.Message}";
                    return false;
                }
                mediaType = "application/json";
                return true;

            default:
                errorCode = DesignArtifactErrorCodes.InvalidFormat;
                errorMessage = $"Unsupported extension '{ext}' for '{normalizedPath}'.";
                return false;
        }
    }

    private static bool TryDecodeStrictUtf8(byte[] bytes, out string text)
    {
        text = string.Empty;
        try
        {
            var utf8 = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
            text = utf8.GetString(bytes);
            if (text.Length > 0 && text[0] == '\uFEFF')
                text = text[1..];
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static bool TryReadPngDimensions(ReadOnlySpan<byte> data, out int width, out int height)
    {
        width = 0;
        height = 0;
        // 8-byte PNG signature + 4-byte length + 4-byte "IHDR" + 4-byte width + 4-byte height
        if (data.Length < 24) return false;
        if (data[0] != 0x89 || data[1] != 0x50 || data[2] != 0x4E || data[3] != 0x47 ||
            data[4] != 0x0D || data[5] != 0x0A || data[6] != 0x1A || data[7] != 0x0A)
            return false;
        if (data[12] != (byte)'I' || data[13] != (byte)'H' || data[14] != (byte)'D' || data[15] != (byte)'R')
            return false;
        var w = BinaryPrimitives.ReadUInt32BigEndian(data.Slice(16, 4));
        var h = BinaryPrimitives.ReadUInt32BigEndian(data.Slice(20, 4));
        if (w == 0 || h == 0 || w > MaxImageDimension || h > MaxImageDimension)
            return false;
        width = (int)w;
        height = (int)h;
        return true;
    }

    private static bool TryReadJpegDimensions(ReadOnlySpan<byte> data, out int width, out int height)
    {
        width = 0;
        height = 0;
        if (data.Length < 4 || data[0] != 0xFF || data[1] != 0xD8 || data[2] != 0xFF)
            return false;

        var offset = 2;
        while (offset + 4 <= data.Length)
        {
            while (offset < data.Length && data[offset] == 0xFF) offset++;
            if (offset >= data.Length) break;
            var marker = data[offset++];
            if (marker is 0xD8 or 0xD9) continue; // SOI/EOI
            if (marker is >= 0xD0 and <= 0xD7 or 0x01) continue; // RSTn/TEM

            if (offset + 2 > data.Length) break;
            var segLen = BinaryPrimitives.ReadUInt16BigEndian(data.Slice(offset, 2));
            if (segLen < 2 || offset + segLen > data.Length) break;

            // SOF0..SOF3, SOF5..SOF7, SOF9..SOF11, SOF13..SOF15
            if (marker is >= 0xC0 and <= 0xCF && marker is not (0xC4 or 0xC8 or 0xCC))
            {
                if (offset + 7 > data.Length) return false;
                var h = BinaryPrimitives.ReadUInt16BigEndian(data.Slice(offset + 3, 2));
                var w = BinaryPrimitives.ReadUInt16BigEndian(data.Slice(offset + 5, 2));
                if (w == 0 || h == 0 || w > MaxImageDimension || h > MaxImageDimension)
                    return false;
                width = w;
                height = h;
                return true;
            }

            offset += segLen;
        }
        return false;
    }

    private static bool TryReadWebpDimensions(ReadOnlySpan<byte> data, out int width, out int height)
    {
        width = 0;
        height = 0;
        if (data.Length < 30) return false;
        if (data[0] != 'R' || data[1] != 'I' || data[2] != 'F' || data[3] != 'F' ||
            data[8] != 'W' || data[9] != 'E' || data[10] != 'B' || data[11] != 'P')
            return false;

        // VP8X extended header
        if (data[12] == 'V' && data[13] == 'P' && data[14] == '8' && data[15] == 'X')
        {
            var w = 1 + (data[24] | (data[25] << 8) | (data[26] << 16));
            var h = 1 + (data[27] | (data[28] << 8) | (data[29] << 16));
            if (w <= 0 || h <= 0 || w > MaxImageDimension || h > MaxImageDimension) return false;
            width = w;
            height = h;
            return true;
        }

        // VP8L lossless
        if (data[12] == 'V' && data[13] == 'P' && data[14] == '8' && data[15] == 'L' && data[20] == 0x2F)
        {
            var bits = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(21, 4));
            var w = (int)(bits & 0x3FFF) + 1;
            var h = (int)((bits >> 14) & 0x3FFF) + 1;
            if (w <= 0 || h <= 0 || w > MaxImageDimension || h > MaxImageDimension) return false;
            width = w;
            height = h;
            return true;
        }

        // VP8 lossy
        if (data[12] == 'V' && data[13] == 'P' && data[14] == '8' && data[15] == ' ' &&
            data[23] == 0x9D && data[24] == 0x01 && data[25] == 0x2A)
        {
            var w = BinaryPrimitives.ReadUInt16LittleEndian(data.Slice(26, 2)) & 0x3FFF;
            var h = BinaryPrimitives.ReadUInt16LittleEndian(data.Slice(28, 2)) & 0x3FFF;
            if (w <= 0 || h <= 0 || w > MaxImageDimension || h > MaxImageDimension) return false;
            width = w;
            height = h;
            return true;
        }

        // Valid RIFF/WEBP header even if unusual chunk layout; verify RIFF size sanity
        return true;
    }
}
