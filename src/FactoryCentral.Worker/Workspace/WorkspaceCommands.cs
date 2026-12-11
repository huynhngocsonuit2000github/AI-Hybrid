using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using FactoryCentral.Domain.Workspace;

namespace WorkerManager.Worker.Workspace;

public static class WorkspaceCommands
{
    public static string GetRoot()
    {
        var env = Environment.GetEnvironmentVariable("AWM_WORKSPACE_ROOT");
        if (!string.IsNullOrEmpty(env))
        {
            return Path.GetFullPath(env);
        }
        return Path.GetFullPath("/workspace");
    }

    public static string ResolveSafePath(string root, string relativePath)
    {
        var fullRoot = Path.GetFullPath(root);
        EnsureNotSymlinkEscapingRoot(fullRoot, fullRoot);

        if (string.IsNullOrWhiteSpace(relativePath) || relativePath == "." || relativePath == "/")
        {
            return fullRoot;
        }

        // Reject null bytes and path traversal patterns
        if (relativePath.IndexOf('\0') >= 0 || relativePath.Contains(".."))
        {
            throw new ArgumentException("Invalid path: path traversal is forbidden.");
        }

        var normalized = relativePath.Replace('\\', '/').TrimStart('/');
        var segments = normalized.Split('/', StringSplitOptions.RemoveEmptyEntries);
        var current = fullRoot;

        foreach (var seg in segments)
        {
            if (seg == ".." || seg == ".")
            {
                throw new ArgumentException("Invalid path component.");
            }
            current = Path.Combine(current, seg);
            var fullCurrent = Path.GetFullPath(current);
            if (!IsWithinRoot(fullCurrent, fullRoot))
            {
                throw new ArgumentException("Resolved path is outside the workspace root.");
            }
            EnsureNotSymlinkEscapingRoot(fullCurrent, fullRoot);
        }

        return Path.GetFullPath(current);
    }

    private static bool IsWithinRoot(string fullPath, string fullRoot)
    {
        var normalizedRoot = fullRoot.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var normalizedPath = fullPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        if (string.Equals(normalizedPath, normalizedRoot, StringComparison.Ordinal))
        {
            return true;
        }
        return normalizedPath.StartsWith(normalizedRoot + Path.DirectorySeparatorChar, StringComparison.Ordinal);
    }

    private static void EnsureNotSymlinkEscapingRoot(string candidatePath, string fullRoot)
    {
        if (File.Exists(candidatePath))
        {
            var info = new FileInfo(candidatePath);
            if (info.LinkTarget != null)
            {
                var resolved = info.ResolveLinkTarget(returnFinalTarget: true)?.FullName;
                if (string.IsNullOrWhiteSpace(resolved) || !IsWithinRoot(Path.GetFullPath(resolved), fullRoot))
                {
                    throw new ArgumentException("Symbolic link resolves outside the workspace root.");
                }
            }
        }
        else if (Directory.Exists(candidatePath))
        {
            var info = new DirectoryInfo(candidatePath);
            if (info.LinkTarget != null)
            {
                var resolved = info.ResolveLinkTarget(returnFinalTarget: true)?.FullName;
                if (string.IsNullOrWhiteSpace(resolved) || !IsWithinRoot(Path.GetFullPath(resolved), fullRoot))
                {
                    throw new ArgumentException("Symbolic link directory resolves outside the workspace root.");
                }
            }
        }
    }

    public static string ComputeVersion(string filePath)
    {
        using var stream = File.OpenRead(filePath);
        using var sha = SHA256.Create();
        var hash = sha.ComputeHash(stream);
        return Convert.ToHexStringLower(hash);
    }

    public static int List(string? relativeDir)
    {
        try
        {
            var root = GetRoot();
            if (!Directory.Exists(root))
            {
                Directory.CreateDirectory(root);
            }

            var targetDir = ResolveSafePath(root, relativeDir ?? string.Empty);
            if (!Directory.Exists(targetDir))
            {
                WriteError(404, $"Directory '{relativeDir}' not found.");
                return 404;
            }

            var entries = new List<WorkspaceEntryDto>();
            var dirInfo = new DirectoryInfo(targetDir);

            foreach (var d in dirInfo.GetDirectories().OrderBy(x => x.Name))
            {
                if (d.Name.StartsWith(".tmp.", StringComparison.Ordinal)) continue;
                if (d.LinkTarget != null)
                {
                    var resolved = d.ResolveLinkTarget(returnFinalTarget: true)?.FullName;
                    if (string.IsNullOrWhiteSpace(resolved) || !IsWithinRoot(Path.GetFullPath(resolved), root))
                    {
                        continue; // Never expose escaping symlinks
                    }
                }
                entries.Add(new WorkspaceEntryDto
                {
                    Name = d.Name,
                    Type = "directory",
                    SizeBytes = 0,
                    ModifiedAtUtc = new DateTimeOffset(d.LastWriteTimeUtc).ToUnixTimeMilliseconds(),
                    Version = null
                });
            }

            foreach (var f in dirInfo.GetFiles().OrderBy(x => x.Name))
            {
                if (f.Name.StartsWith(".tmp.", StringComparison.Ordinal) || f.Name.EndsWith(".tmp", StringComparison.Ordinal)) continue;
                if (f.LinkTarget != null)
                {
                    var resolved = f.ResolveLinkTarget(returnFinalTarget: true)?.FullName;
                    if (string.IsNullOrWhiteSpace(resolved) || !IsWithinRoot(Path.GetFullPath(resolved), root))
                    {
                        continue;
                    }
                }
                string? ver = null;
                try
                {
                    ver = ComputeVersion(f.FullName);
                }
                catch { }

                entries.Add(new WorkspaceEntryDto
                {
                    Name = f.Name,
                    Type = "file",
                    SizeBytes = f.Length,
                    ModifiedAtUtc = new DateTimeOffset(f.LastWriteTimeUtc).ToUnixTimeMilliseconds(),
                    Version = ver
                });
            }

            Console.WriteLine(JsonSerializer.Serialize(entries, new JsonSerializerOptions { WriteIndented = false }));
            return 0;
        }
        catch (ArgumentException ex)
        {
            WriteError(400, ex.Message);
            return 400;
        }
        catch (Exception ex)
        {
            WriteError(500, ex.Message);
            return 500;
        }
    }

    public static int Preview(string relativeFile, int maxBytes = 65536)
    {
        try
        {
            var root = GetRoot();
            var targetFile = ResolveSafePath(root, relativeFile);

            if (!File.Exists(targetFile))
            {
                WriteError(404, $"File '{relativeFile}' not found.");
                return 404;
            }

            var fi = new FileInfo(targetFile);
            var ver = ComputeVersion(targetFile);
            var isText = true;
            var truncated = false;
            var content = string.Empty;

            using (var fs = File.OpenRead(targetFile))
            {
                var buffer = new byte[Math.Min(fs.Length, maxBytes)];
                var read = fs.Read(buffer, 0, buffer.Length);
                if (fs.Length > maxBytes)
                {
                    truncated = true;
                }

                for (int i = 0; i < Math.Min(read, 1024); i++)
                {
                    if (buffer[i] == 0)
                    {
                        isText = false;
                        break;
                    }
                }

                if (isText)
                {
                    content = Encoding.UTF8.GetString(buffer, 0, read);
                }
                else
                {
                    content = $"[Binary content: {fi.Length} bytes]";
                }
            }

            var preview = new WorkspacePreviewDto
            {
                Name = fi.Name,
                SizeBytes = fi.Length,
                ModifiedAtUtc = new DateTimeOffset(fi.LastWriteTimeUtc).ToUnixTimeMilliseconds(),
                Version = ver,
                IsText = isText,
                Content = content,
                Truncated = truncated
            };

            Console.WriteLine(JsonSerializer.Serialize(preview));
            return 0;
        }
        catch (ArgumentException ex)
        {
            WriteError(400, ex.Message);
            return 400;
        }
        catch (Exception ex)
        {
            WriteError(500, ex.Message);
            return 500;
        }
    }

    public static async Task<int> DownloadAsync(string relativeFile, Stream? destinationStream = null)
    {
        try
        {
            var root = GetRoot();
            var targetFile = ResolveSafePath(root, relativeFile);

            if (!File.Exists(targetFile))
            {
                WriteError(404, $"File '{relativeFile}' not found.");
                return 404;
            }

            var fi = new FileInfo(targetFile);
            var ver = ComputeVersion(targetFile);

            var meta = new
            {
                name = fi.Name,
                sizeBytes = fi.Length,
                version = ver
            };
            var metaBytes = JsonSerializer.SerializeToUtf8Bytes(meta);
            var lengthPrefix = BitConverter.GetBytes((uint)metaBytes.Length);
            if (BitConverter.IsLittleEndian)
            {
                Array.Reverse(lengthPrefix);
            }

            var stdout = destinationStream ?? Console.OpenStandardOutput();
            await stdout.WriteAsync(lengthPrefix, 0, lengthPrefix.Length);
            await stdout.WriteAsync(metaBytes, 0, metaBytes.Length);

            using (var fileStream = File.OpenRead(targetFile))
            {
                await fileStream.CopyToAsync(stdout);
            }
            await stdout.FlushAsync();
            return 0;
        }
        catch (ArgumentException ex)
        {
            WriteError(400, ex.Message);
            return 400;
        }
        catch (Exception ex)
        {
            WriteError(500, ex.Message);
            return 500;
        }
    }

    public static int MakeDirectory(string relativeDir)
    {
        try
        {
            var root = GetRoot();
            var targetDir = ResolveSafePath(root, relativeDir);

            if (Directory.Exists(targetDir))
            {
                Console.WriteLine(JsonSerializer.Serialize(new { path = relativeDir, created = false, message = "Already exists" }));
                return 0;
            }

            Directory.CreateDirectory(targetDir);
            Console.WriteLine(JsonSerializer.Serialize(new { path = relativeDir, created = true }));
            return 0;
        }
        catch (ArgumentException ex)
        {
            WriteError(400, ex.Message);
            return 400;
        }
        catch (Exception ex)
        {
            WriteError(500, ex.Message);
            return 500;
        }
    }

    public static int Delete(string relativePath, string? expectedVersion = null)
    {
        try
        {
            var root = GetRoot();
            var target = ResolveSafePath(root, relativePath);

            if (File.Exists(target))
            {
                if (!string.IsNullOrEmpty(expectedVersion))
                {
                    var curVer = ComputeVersion(target);
                    if (!string.Equals(curVer, expectedVersion, StringComparison.OrdinalIgnoreCase))
                    {
                        WriteError(412, $"Version mismatch. Current: {curVer}, Expected: {expectedVersion}");
                        return 412;
                    }
                }

                File.Delete(target);
                Console.WriteLine(JsonSerializer.Serialize(new { success = true, deleted = "file" }));
                return 0;
            }

            if (Directory.Exists(target))
            {
                var di = new DirectoryInfo(target);
                if (di.GetFileSystemInfos().Length > 0)
                {
                    WriteError(400, "Directory is not empty.");
                    return 400;
                }

                Directory.Delete(target);
                Console.WriteLine(JsonSerializer.Serialize(new { success = true, deleted = "directory" }));
                return 0;
            }

            WriteError(404, $"Path '{relativePath}' not found.");
            return 404;
        }
        catch (ArgumentException ex)
        {
            WriteError(400, ex.Message);
            return 400;
        }
        catch (Exception ex)
        {
            WriteError(500, ex.Message);
            return 500;
        }
    }

    public static async Task<int> UploadAsync(string parentDir, string fileName, string? expectedVersion = null, long maxBytes = 104_857_600L, Stream? sourceStream = null)
    {
        try
        {
            var root = GetRoot();
            var targetDir = ResolveSafePath(root, parentDir);
            if (!Directory.Exists(targetDir))
            {
                Directory.CreateDirectory(targetDir);
            }

            var targetFile = ResolveSafePath(targetDir, fileName);
            if (File.Exists(targetFile) && !string.IsNullOrEmpty(expectedVersion))
            {
                var curVer = ComputeVersion(targetFile);
                if (!string.Equals(curVer, expectedVersion, StringComparison.OrdinalIgnoreCase))
                {
                    WriteError(412, $"Version mismatch: current {curVer} does not match expected {expectedVersion}");
                    return 412;
                }
            }

            var tmpFile = Path.Combine(targetDir, $".tmp.{Guid.NewGuid():N}.upload");
            long totalBytes = 0;

            var stdin = sourceStream ?? Console.OpenStandardInput();
            using (var fs = new FileStream(tmpFile, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                var buffer = new byte[81920];
                int read;
                while ((read = await stdin.ReadAsync(buffer, 0, buffer.Length)) > 0)
                {
                    totalBytes += read;
                    if (totalBytes > maxBytes)
                    {
                        fs.Dispose();
                        File.Delete(tmpFile);
                        WriteError(413, $"Payload exceeds limit of {maxBytes} bytes.");
                        return 413;
                    }
                    await fs.WriteAsync(buffer, 0, read);
                }
            }

            if (File.Exists(targetFile))
            {
                File.Move(tmpFile, targetFile, overwrite: true);
            }
            else
            {
                File.Move(tmpFile, targetFile, overwrite: false);
            }

            var fi = new FileInfo(targetFile);
            var newVer = ComputeVersion(targetFile);

            var result = new WorkspaceEntryDto
            {
                Name = fi.Name,
                Type = "file",
                SizeBytes = fi.Length,
                ModifiedAtUtc = new DateTimeOffset(fi.LastWriteTimeUtc).ToUnixTimeMilliseconds(),
                Version = newVer
            };

            Console.WriteLine(JsonSerializer.Serialize(result));
            return 0;
        }
        catch (ArgumentException ex)
        {
            WriteError(400, ex.Message);
            return 400;
        }
        catch (Exception ex)
        {
            WriteError(500, ex.Message);
            return 500;
        }
    }

    private static void WriteError(int code, string message)
    {
        var err = new WorkspaceErrorDto { Code = code, Error = message };
        Console.Error.WriteLine(JsonSerializer.Serialize(err));
    }
}
