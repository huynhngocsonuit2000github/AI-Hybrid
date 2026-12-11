using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using WorkerManager.Worker.Workspace;

namespace WorkerManager.Worker.Supervisor;

public class ManifestFileEntry
{
    [JsonPropertyName("path")]
    public string Path { get; set; } = string.Empty;

    [JsonPropertyName("sizeBytes")]
    public long SizeBytes { get; set; }

    [JsonPropertyName("hash")]
    public string Hash { get; set; } = string.Empty;
}

public class ManifestDiff
{
    [JsonPropertyName("added")]
    public List<string> Added { get; set; } = new();

    [JsonPropertyName("modified")]
    public List<string> Modified { get; set; } = new();

    [JsonPropertyName("deleted")]
    public List<string> Deleted { get; set; } = new();
}

public static class FileManifestCollector
{
    private const int MaxManifestEntries = 2000;

    public static Dictionary<string, ManifestFileEntry> CaptureSnapshot(string rootPath)
    {
        var result = new Dictionary<string, ManifestFileEntry>(StringComparer.Ordinal);
        if (!Directory.Exists(rootPath)) return result;

        var fullRoot = Path.GetFullPath(rootPath).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var pendingDirs = new Queue<DirectoryInfo>();
        pendingDirs.Enqueue(new DirectoryInfo(fullRoot));

        while (pendingDirs.Count > 0 && result.Count < MaxManifestEntries)
        {
            var dir = pendingDirs.Dequeue();

            DirectoryInfo[] subDirs;
            try
            {
                subDirs = dir.GetDirectories();
            }
            catch
            {
                continue;
            }

            foreach (var sub in subDirs)
            {
                if (sub.Name == ".git" || sub.Name == "node_modules" || sub.Name == "bin" || sub.Name == "obj" ||
                    sub.Name.StartsWith(".tmp.", StringComparison.Ordinal))
                {
                    continue;
                }

                // Skip symlinks pointing outside workspace root
                if (sub.LinkTarget != null)
                {
                    var target = sub.ResolveLinkTarget(returnFinalTarget: true)?.FullName;
                    if (string.IsNullOrWhiteSpace(target) || !IsWithinRoot(Path.GetFullPath(target), fullRoot))
                    {
                        continue;
                    }
                    continue; // Avoid symlink directory loops
                }

                pendingDirs.Enqueue(sub);
            }

            FileInfo[] files;
            try
            {
                files = dir.GetFiles();
            }
            catch
            {
                continue;
            }

            foreach (var fi in files)
            {
                if (result.Count >= MaxManifestEntries) break;

                if (fi.Name.StartsWith(".tmp.", StringComparison.Ordinal) || fi.Name.EndsWith(".tmp", StringComparison.Ordinal))
                {
                    continue;
                }

                if (fi.LinkTarget != null)
                {
                    var target = fi.ResolveLinkTarget(returnFinalTarget: true)?.FullName;
                    if (string.IsNullOrWhiteSpace(target) || !IsWithinRoot(Path.GetFullPath(target), fullRoot))
                    {
                        continue;
                    }
                }

                var rel = Path.GetRelativePath(fullRoot, fi.FullName).Replace('\\', '/');
                if (IsSensitiveArtifactName(fi.Name))
                {
                    continue;
                }

                string hash = string.Empty;
                try
                {
                    if (fi.Length <= 10 * 1024 * 1024)
                    {
                        using var fs = fi.OpenRead();
                        using var sha = SHA256.Create();
                        hash = Convert.ToHexStringLower(sha.ComputeHash(fs));
                    }
                }
                catch { }

                result[rel] = new ManifestFileEntry
                {
                    Path = rel,
                    SizeBytes = fi.Length,
                    Hash = hash
                };
            }
        }

        return result;
    }

    public static int PrintSnapshot(string? relativeSubpath)
    {
        try
        {
            var root = WorkspaceCommands.GetRoot();
            var target = WorkspaceCommands.ResolveSafePath(root, relativeSubpath ?? string.Empty);
            var snapshot = CaptureSnapshot(target);
            Console.WriteLine(JsonSerializer.Serialize(snapshot.Values.OrderBy(x => x.Path, StringComparer.Ordinal)));
            return 0;
        }
        catch (ArgumentException ex)
        {
            Console.Error.WriteLine(ex.Message);
            return 400;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine(ex.Message);
            return 500;
        }
    }

    public static string ComputeDiffJson(Dictionary<string, ManifestFileEntry> before, Dictionary<string, ManifestFileEntry> after)
    {
        var diff = new ManifestDiff();

        foreach (var kvp in after)
        {
            if (!before.TryGetValue(kvp.Key, out var bEntry))
            {
                diff.Added.Add(kvp.Key);
            }
            else if (bEntry.SizeBytes != kvp.Value.SizeBytes || bEntry.Hash != kvp.Value.Hash)
            {
                diff.Modified.Add(kvp.Key);
            }
        }

        foreach (var kvp in before)
        {
            if (!after.ContainsKey(kvp.Key))
            {
                diff.Deleted.Add(kvp.Key);
            }
        }

        return JsonSerializer.Serialize(diff);
    }

    private static bool IsWithinRoot(string fullPath, string fullRoot)
    {
        var norm = fullPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        return string.Equals(norm, fullRoot, StringComparison.Ordinal) ||
               norm.StartsWith(fullRoot + Path.DirectorySeparatorChar, StringComparison.Ordinal);
    }

    private static bool IsSensitiveArtifactName(string fileName)
    {
        var lower = fileName.ToLowerInvariant();
        if (lower == ".env" || (lower.StartsWith(".env.", StringComparison.Ordinal) && lower != ".env.example" && lower != ".env.sample"))
        {
            return true;
        }
        return lower is "id_rsa" or "id_ed25519" or "id_ecdsa" or "id_dsa" or "credentials.json" or "service-account.json" or ".netrc" or ".npmrc" or ".pypirc"
               || lower.EndsWith(".pem", StringComparison.Ordinal)
               || lower.EndsWith(".key", StringComparison.Ordinal)
               || lower.EndsWith(".p12", StringComparison.Ordinal)
               || lower.EndsWith(".pfx", StringComparison.Ordinal);
    }
}
