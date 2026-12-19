using System.IO.Compression;
using System.Text;
using FactoryCentral.Domain.Deployment;
using FactoryCentral.Infrastructure.GitHub;
using Microsoft.Extensions.Configuration;

namespace FactoryCentral.Infrastructure.Deployment;

public sealed class DeploymentWorkspace(IConfiguration configuration, GitHubClientService github)
{
    public string Root { get; } = Path.GetFullPath(Path.Combine(
        configuration["Factory:DataDir"] ?? configuration["Manager:DataDir"] ?? Path.Combine(AppContext.BaseDirectory, "data"), "deployments"));

    public string JobDirectory(DeploymentJob job) => Path.Combine(Root, job.ProjectId.ToString("N"), job.Id.ToString("N"));

    public async Task<string> CheckoutAsync(DeploymentConfiguration target, DeploymentJob job, string? token, CancellationToken ct)
    {
        var directory = JobDirectory(job);
        Directory.CreateDirectory(directory);
        var sha = job.TargetCommitSha;
        DeploymentPolicy.Require(DeploymentPolicy.IsSha(sha), "A full commit SHA is required for a workspace.");
        var destination = Path.Combine(directory, sha!);
        if (Directory.Exists(destination))
            return destination;

        var stage = Path.Combine(directory, $"stage-{Guid.NewGuid():N}");
        Directory.CreateDirectory(stage);
        var zipPath = Path.Combine(stage, "source.zip");
        var files = Path.Combine(stage, "source");
        Directory.CreateDirectory(files);
        try
        {
            await github.DownloadDeploymentArchiveAsync(target.RepositoryUrl, sha!, token, zipPath, ct);
            await ExtractAsync(zipPath, files, ct);
            Directory.Move(files, destination);
            return destination;
        }
        finally
        {
            Directory.Delete(stage, recursive: true);
        }
    }

    public static async Task ExtractAsync(string zipPath, string destination, CancellationToken ct)
    {
        using var archive = ZipFile.OpenRead(zipPath);
        DeploymentPolicy.Require(archive.Entries.Count is > 0 and <= 20_000, "The source archive contains too many files.");
        var basePath = Path.GetFullPath(destination) + Path.DirectorySeparatorChar;
        HashSet<string> paths = new(StringComparer.OrdinalIgnoreCase);
        long total = 0;
        string? root = null;
        foreach (var draft in archive.Entries)
        {
            ct.ThrowIfCancellationRequested();
            var name = draft.FullName;
            var slash = name.IndexOf('/');
            DeploymentPolicy.Require(slash > 0 && !name.Contains('\\') && !name.Contains(':'), "Unsafe source archive path.");
            root ??= name[..slash];
            DeploymentPolicy.Require(name[..slash] == root, "The source archive has multiple roots.");
            var isDirectory = name.EndsWith('/');
            var relative = name[(slash + 1)..].TrimEnd('/');
            var kind = (draft.ExternalAttributes >> 16) & 0xF000;
            DeploymentPolicy.Require(kind is 0 or 0x4000 or 0x8000, "The source archive contains a link or special file.");
            if (relative.Length == 0)
                continue;
            DeploymentPolicy.Require(relative.Length <= 350 && relative.Split('/').All(p => DeploymentPolicy.SafePath(p.Replace(' ', '_')) &&
                p.Trim() == p), "Unsafe source archive filename.");
            DeploymentPolicy.Require(!DeploymentPolicy.IsEnvironmentFile(relative), "A committed .env file was found. Move deployment values to the deployment environment.");
            DeploymentPolicy.Require(paths.Add(relative), "The source archive contains duplicate or case-conflicting paths.");
            var output = Path.GetFullPath(Path.Combine(destination, relative));
            DeploymentPolicy.Require(output.StartsWith(basePath, StringComparison.Ordinal), "The archive attempted to write outside its workspace.");
            if (isDirectory)
            {
                Directory.CreateDirectory(output);
                continue;
            }
            total = checked(total + draft.Length);
            DeploymentPolicy.Require(total <= 256 * 1024 * 1024, "The expanded deployment source exceeds its size limit.");
            Directory.CreateDirectory(Path.GetDirectoryName(output)!);
            await using var input = draft.Open();
            await using var file = new FileStream(output, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            await GitHubClientService.CopyDeploymentBytesAsync(input, file, draft.Length, ct);
            if (!OperatingSystem.IsWindows() && (draft.ExternalAttributes & (0x40 << 16)) != 0)
                File.SetUnixFileMode(output, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute |
                    UnixFileMode.GroupRead | UnixFileMode.OtherRead);
        }
    }

    public static string? ReadText(string root, string relative)
    {
        DeploymentPolicy.Require(DeploymentPolicy.SafePath(relative), "Unsafe deployment configuration path.");
        var filename = Path.Combine(root, relative);
        if (!File.Exists(filename))
            return null;
        DeploymentPolicy.Require(new FileInfo(filename).Length <= 128_000, $"Configuration file '{relative}' is too large.");
        return File.ReadAllText(filename, new UTF8Encoding(false, true));
    }
}
