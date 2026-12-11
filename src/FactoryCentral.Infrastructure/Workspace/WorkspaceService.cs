using System;
using System.Collections.Generic;
using System.Formats.Tar;
using System.IO;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using FactoryCentral.Infrastructure.Persistence;
using FactoryCentral.Infrastructure.Workers;
using FactoryCentral.Infrastructure.Docker;
using FactoryCentral.Domain.Workers;
using FactoryCentral.Domain.Workspace;
using WorkerEntity = FactoryCentral.Domain.Workers.Worker;

namespace FactoryCentral.Infrastructure.Workspace;

public class WorkspaceFileDownloadResult
{
    public string FileName { get; set; } = string.Empty;
    public long SizeBytes { get; set; }
    public string ContentType { get; set; } = "application/octet-stream";
    public Stream ContentStream { get; set; } = Stream.Null;
    public string Version { get; set; } = string.Empty;
}

public class WorkspaceService
{
    private readonly FactoryCentralDbContext _dbContext;
    private readonly EngineClient _dockerClient;
    private readonly WorkerClaimStore _claimStore;
    private readonly IConfiguration _configuration;
    private readonly ILogger<WorkspaceService> _logger;

    public WorkspaceService(
        FactoryCentralDbContext dbContext,
        EngineClient dockerClient,
        WorkerClaimStore claimStore,
        IConfiguration configuration,
        ILogger<WorkspaceService> logger)
    {
        _dbContext = dbContext;
        _dockerClient = dockerClient;
        _claimStore = claimStore;
        _configuration = configuration;
        _logger = logger;
    }

    private string GetWorkerImage() =>
        _configuration["Manager:WorkerImage"] ?? "local/awm-worker:v1";

    private async Task<WorkerEntity> GetWorkerAsync(Guid workerId, CancellationToken ct)
    {
        var worker = await _dbContext.Workers.FindAsync(new object[] { workerId }, ct);
        if (worker == null || worker.IsDeleted)
        {
            throw new KeyNotFoundException($"Worker {workerId} not found.");
        }
        return worker;
    }

    private static string NormalizeRelativeInput(string? relativePath)
    {
        if (string.IsNullOrWhiteSpace(relativePath))
        {
            return string.Empty;
        }

        if (relativePath.Contains('\0'))
        {
            throw new ArgumentException("Path contains invalid null character.");
        }

        var clean = relativePath.Replace('\\', '/').Trim('/');
        if (string.IsNullOrEmpty(clean) || clean == ".")
        {
            return string.Empty;
        }

        var segments = clean.Split('/', StringSplitOptions.RemoveEmptyEntries);
        foreach (var seg in segments)
        {
            if (seg == ".." || seg == ".")
            {
                throw new ArgumentException($"Path traversal segment '{seg}' is not allowed.");
            }
        }

        return string.Join('/', segments);
    }

    private async Task<(WorkerEntity Worker, string ScopedPath)> ResolveScopedPathAsync(
        Guid workerId,
        Guid? workspaceId,
        string? relativePath,
        CancellationToken ct)
    {
        var worker = await GetWorkerAsync(workerId, ct);
        var cleanSubPath = NormalizeRelativeInput(relativePath);
        if (!workspaceId.HasValue)
        {
            return (worker, cleanSubPath);
        }

        throw new KeyNotFoundException($"Workspace {workspaceId.Value} not found for worker {workerId}.");
    }

    private Dictionary<string, string> BuildHelperLabels(WorkerEntity worker)
    {
        return new Dictionary<string, string>
        {
            ["awm.managed"] = "true",
            ["awm.role"] = "helper",
            ["awm.worker.id"] = worker.Id.ToString(),
            ["awm.installation.id"] = _configuration["Manager:InstallationId"] ?? "awm-inst-v1"
        };
    }

    public async Task<List<WorkspaceEntryDto>> ListEntriesAsync(
        Guid workerId,
        string? relativeDir,
        CancellationToken ct = default,
        Guid? workspaceId = null)
    {
        var (worker, dirParam) = await ResolveScopedPathAsync(workerId, workspaceId, relativeDir, ct);

        var helperId = await _dockerClient.CreateHelperContainerAsync(
            image: GetWorkerImage(),
            cmd: new[] { "fs", "list", dirParam },
            workspaceVolume: worker.WorkspaceVolumeName,
            readOnly: true,
            labels: BuildHelperLabels(worker),
            ct: ct);

        try
        {
            await _dockerClient.StartContainerAsync(helperId, ct);
            var exitCode = await _dockerClient.WaitContainerAsync(helperId, ct);
            var (stdout, stderr) = await _dockerClient.GetContainerLogsAsync(helperId, ct);

            if (exitCode != 0)
            {
                if (exitCode == 404) throw new DirectoryNotFoundException($"Directory '{relativeDir}' not found.");
                if (exitCode == 400) throw new ArgumentException(stderr);
                throw new InvalidOperationException($"Helper failed with exit code {exitCode}: {stderr}");
            }

            var entries = JsonSerializer.Deserialize<List<WorkspaceEntryDto>>(stdout.Trim());
            return entries ?? new List<WorkspaceEntryDto>();
        }
        finally
        {
            try { await _dockerClient.DeleteContainerAsync(helperId, ct: CancellationToken.None); } catch { }
        }
    }

    public async Task<WorkspacePreviewDto> PreviewFileAsync(
        Guid workerId,
        string relativeFile,
        int maxBytes = 65536,
        CancellationToken ct = default,
        Guid? workspaceId = null)
    {
        var (worker, fileParam) = await ResolveScopedPathAsync(workerId, workspaceId, relativeFile, ct);
        return await PreviewFileCoreAsync(worker, fileParam, relativeFile, maxBytes, ct);
    }

    private async Task<WorkspacePreviewDto> PreviewFileCoreAsync(
        WorkerEntity worker,
        string fileParam,
        string displayRelativePath,
        int maxBytes,
        CancellationToken ct)
    {
        var helperId = await _dockerClient.CreateHelperContainerAsync(
            image: GetWorkerImage(),
            cmd: new[] { "fs", "preview", fileParam, maxBytes.ToString() },
            workspaceVolume: worker.WorkspaceVolumeName,
            readOnly: true,
            labels: BuildHelperLabels(worker),
            ct: ct);

        try
        {
            await _dockerClient.StartContainerAsync(helperId, ct);
            var exitCode = await _dockerClient.WaitContainerAsync(helperId, ct);
            var (stdout, stderr) = await _dockerClient.GetContainerLogsAsync(helperId, ct);

            if (exitCode != 0)
            {
                if (exitCode == 404) throw new FileNotFoundException($"File '{displayRelativePath}' not found.");
                if (exitCode == 400) throw new ArgumentException(stderr);
                throw new InvalidOperationException($"Helper failed with exit code {exitCode}: {stderr}");
            }

            var preview = JsonSerializer.Deserialize<WorkspacePreviewDto>(stdout.Trim());
            if (preview != null && string.IsNullOrEmpty(preview.Path))
            {
                preview.Path = fileParam;
            }
            return preview ?? throw new InvalidOperationException("Empty preview response.");
        }
        finally
        {
            try { await _dockerClient.DeleteContainerAsync(helperId, ct: CancellationToken.None); } catch { }
        }
    }

    public async Task<bool> CreateDirectoryAsync(
        Guid workerId,
        string relativeDir,
        CancellationToken ct = default,
        Guid? workspaceId = null)
    {
        var (worker, dirParam) = await ResolveScopedPathAsync(workerId, workspaceId, relativeDir, ct);
        if (string.IsNullOrWhiteSpace(dirParam))
        {
            throw new ArgumentException("Directory path cannot be empty.");
        }

        await using var claim = await _claimStore.TryAcquireScopeAsync(workerId, "workspace:mutate", Guid.NewGuid(), ct);
        if (claim == null)
        {
            throw new InvalidOperationException($"Could not acquire mutation claim for worker {workerId}.");
        }

        var helperId = await _dockerClient.CreateHelperContainerAsync(
            image: GetWorkerImage(),
            cmd: new[] { "fs", "mkdir", dirParam },
            workspaceVolume: worker.WorkspaceVolumeName,
            readOnly: false,
            labels: BuildHelperLabels(worker),
            ct: ct);

        try
        {
            await _dockerClient.StartContainerAsync(helperId, ct);
            var exitCode = await _dockerClient.WaitContainerAsync(helperId, ct);
            var (_, stderr) = await _dockerClient.GetContainerLogsAsync(helperId, ct);

            if (exitCode != 0)
            {
                if (exitCode == 400) throw new ArgumentException(stderr);
                throw new InvalidOperationException($"Helper failed with exit code {exitCode}: {stderr}");
            }

            return true;
        }
        finally
        {
            try { await _dockerClient.DeleteContainerAsync(helperId, ct: CancellationToken.None); } catch { }
        }
    }

    public async Task<WorkspaceFileDownloadResult> DownloadFileAsync(
        Guid workerId,
        string relativeFile,
        CancellationToken ct = default,
        Guid? workspaceId = null)
    {
        var (worker, cleanPath) = await ResolveScopedPathAsync(workerId, workspaceId, relativeFile, ct);
        if (string.IsNullOrWhiteSpace(cleanPath))
        {
            throw new ArgumentException("File path is required.");
        }

        // Verify regular non-symlink-escaping file first via hardened helper
        await PreviewFileCoreAsync(worker, cleanPath, relativeFile, 1, ct);

        var helperId = await _dockerClient.CreateHelperContainerAsync(
            image: GetWorkerImage(),
            cmd: new[] { "workspace-wait", "30" },
            workspaceVolume: worker.WorkspaceVolumeName,
            readOnly: true,
            labels: BuildHelperLabels(worker),
            ct: ct);

        try
        {
            await _dockerClient.StartContainerAsync(helperId, ct);

            var tarStream = await _dockerClient.DownloadTarArchiveAsync(helperId, $"/workspace/{cleanPath}", ct);
            using var tarReader = new TarReader(tarStream);

            TarEntry? entry;
            while ((entry = await tarReader.GetNextEntryAsync(cancellationToken: ct)) != null)
            {
                if (entry.EntryType == TarEntryType.RegularFile || entry.EntryType == TarEntryType.V7RegularFile)
                {
                    var ms = new MemoryStream();
                    if (entry.DataStream != null)
                    {
                        await entry.DataStream.CopyToAsync(ms, ct);
                        ms.Position = 0;
                    }

                    using var sha = System.Security.Cryptography.SHA256.Create();
                    var hash = sha.ComputeHash(ms);
                    ms.Position = 0;

                    return new WorkspaceFileDownloadResult
                    {
                        FileName = Path.GetFileName(cleanPath),
                        SizeBytes = ms.Length,
                        ContentType = GetContentType(cleanPath),
                        ContentStream = ms,
                        Version = Convert.ToHexStringLower(hash)
                    };
                }
            }

            throw new FileNotFoundException($"File '{relativeFile}' not found inside archive.");
        }
        finally
        {
            try { await _dockerClient.DeleteContainerAsync(helperId, ct: CancellationToken.None); } catch { }
        }
    }

    public async Task<WorkspaceEntryDto> UploadFileAsync(
        Guid workerId,
        string directory,
        string fileName,
        Stream fileStream,
        string? expectedVersion = null,
        long maxBytes = 104_857_600L,
        CancellationToken ct = default,
        Guid? workspaceId = null)
    {
        var (worker, cleanDir) = await ResolveScopedPathAsync(workerId, workspaceId, directory, ct);
        var cleanFileName = Path.GetFileName(fileName);

        if (string.IsNullOrWhiteSpace(cleanFileName) ||
            cleanFileName == "." ||
            cleanFileName == ".." ||
            cleanFileName.Contains('\0'))
        {
            throw new ArgumentException("Invalid file name.");
        }

        await using var claim = await _claimStore.TryAcquireScopeAsync(workerId, "workspace:mutate", Guid.NewGuid(), ct);
        if (claim == null)
        {
            throw new InvalidOperationException($"Could not acquire mutation claim for worker {workerId}.");
        }

        var uploadedPath = string.IsNullOrEmpty(cleanDir) ? cleanFileName : $"{cleanDir}/{cleanFileName}";

        // If expectedVersion is specified, check current version first
        if (!string.IsNullOrEmpty(expectedVersion))
        {
            try
            {
                var cur = await PreviewFileCoreAsync(worker, uploadedPath, uploadedPath, 1024, ct);
                if (!string.Equals(cur.Version, expectedVersion, StringComparison.OrdinalIgnoreCase))
                {
                    throw new PreconditionFailedException($"Version mismatch: current {cur.Version} does not match expected {expectedVersion}");
                }
            }
            catch (FileNotFoundException)
            {
                throw new PreconditionFailedException($"Cannot update non-existent file with expected version {expectedVersion}");
            }
        }

        // Create target directory inside /workspace if needed
        if (!string.IsNullOrEmpty(cleanDir))
        {
            var mkdirHelper = await _dockerClient.CreateHelperContainerAsync(
                image: GetWorkerImage(),
                cmd: new[] { "fs", "mkdir", cleanDir },
                workspaceVolume: worker.WorkspaceVolumeName,
                readOnly: false,
                labels: BuildHelperLabels(worker),
                ct: ct);
            try
            {
                await _dockerClient.StartContainerAsync(mkdirHelper, ct);
                await _dockerClient.WaitContainerAsync(mkdirHelper, ct);
            }
            finally
            {
                try { await _dockerClient.DeleteContainerAsync(mkdirHelper, ct: CancellationToken.None); } catch { }
            }
        }

        // Create in-memory Tar containing the file
        var tarMs = new MemoryStream();
        using (var tarWriter = new TarWriter(tarMs, leaveOpen: true))
        {
            var fileMs = new MemoryStream();
            await fileStream.CopyToAsync(fileMs, ct);
            if (fileMs.Length > maxBytes)
            {
                throw new PayloadTooLargeException($"File exceeds maximum allowed size of {maxBytes} bytes.");
            }
            fileMs.Position = 0;

            var tarEntry = new PaxTarEntry(TarEntryType.RegularFile, cleanFileName)
            {
                DataStream = fileMs
            };
            await tarWriter.WriteEntryAsync(tarEntry, ct);
        }
        tarMs.Position = 0;

        var helperId = await _dockerClient.CreateHelperContainerAsync(
            image: GetWorkerImage(),
            cmd: new[] { "workspace-wait", "30" },
            workspaceVolume: worker.WorkspaceVolumeName,
            readOnly: false,
            labels: BuildHelperLabels(worker),
            ct: ct);

        try
        {
            await _dockerClient.StartContainerAsync(helperId, ct);

            var destPath = string.IsNullOrEmpty(cleanDir) ? "/workspace" : $"/workspace/{cleanDir}";
            await _dockerClient.UploadTarArchiveAsync(helperId, destPath, tarMs, ct);

            // Verify upload via preview
            var preview = await PreviewFileCoreAsync(worker, uploadedPath, uploadedPath, 1024, ct);

            return new WorkspaceEntryDto
            {
                Name = preview.Name,
                Type = "file",
                SizeBytes = preview.SizeBytes,
                ModifiedAtUtc = preview.ModifiedAtUtc,
                Version = preview.Version
            };
        }
        finally
        {
            try { await _dockerClient.DeleteContainerAsync(helperId, ct: CancellationToken.None); } catch { }
        }
    }

    public async Task<bool> DeleteEntryAsync(
        Guid workerId,
        string relativePath,
        string? expectedVersion = null,
        bool confirm = false,
        CancellationToken ct = default,
        Guid? workspaceId = null)
    {
        if (!confirm)
        {
            throw new ArgumentException("Deletion requires confirm=true.");
        }

        var (worker, cleanPath) = await ResolveScopedPathAsync(workerId, workspaceId, relativePath, ct);
        if (string.IsNullOrWhiteSpace(cleanPath))
        {
            throw new ArgumentException("Path to delete cannot be empty.");
        }

        await using var claim = await _claimStore.TryAcquireScopeAsync(workerId, "workspace:mutate", Guid.NewGuid(), ct);
        if (claim == null)
        {
            throw new InvalidOperationException($"Could not acquire mutation claim for worker {workerId}.");
        }

        var cmdList = new List<string> { "fs", "delete", cleanPath };
        if (!string.IsNullOrEmpty(expectedVersion))
        {
            cmdList.Add(expectedVersion);
        }

        var helperId = await _dockerClient.CreateHelperContainerAsync(
            image: GetWorkerImage(),
            cmd: cmdList.ToArray(),
            workspaceVolume: worker.WorkspaceVolumeName,
            readOnly: false,
            labels: BuildHelperLabels(worker),
            ct: ct);

        try
        {
            await _dockerClient.StartContainerAsync(helperId, ct);
            var exitCode = await _dockerClient.WaitContainerAsync(helperId, ct);
            var (_, stderr) = await _dockerClient.GetContainerLogsAsync(helperId, ct);

            if (exitCode != 0)
            {
                if (exitCode == 412) throw new PreconditionFailedException(stderr);
                if (exitCode == 404) throw new FileNotFoundException($"Path '{relativePath}' not found.");
                if (exitCode == 400) throw new ArgumentException(stderr);
                throw new InvalidOperationException($"Helper failed with exit code {exitCode}: {stderr}");
            }

            return true;
        }
        finally
        {
            try { await _dockerClient.DeleteContainerAsync(helperId, ct: CancellationToken.None); } catch { }
        }
    }

    private static string GetContentType(string filePath)
    {
        var ext = Path.GetExtension(filePath).ToLowerInvariant();
        return ext switch
        {
            ".txt" => "text/plain; charset=utf-8",
            ".md" => "text/markdown; charset=utf-8",
            ".json" => "application/json",
            ".csv" => "text/csv",
            ".html" => "text/html",
            ".xml" => "application/xml",
            ".pdf" => "application/pdf",
            ".png" => "image/png",
            ".jpg" or ".jpeg" => "image/jpeg",
            _ => "application/octet-stream"
        };
    }
}

public class PreconditionFailedException : Exception
{
    public PreconditionFailedException(string message) : base(message) { }
}

public class PayloadTooLargeException : Exception
{
    public PayloadTooLargeException(string message) : base(message) { }
}
