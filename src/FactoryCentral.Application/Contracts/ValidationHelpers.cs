using System.Text.Json;
using System.Text.RegularExpressions;

namespace FactoryCentral.Application.Contracts;

public sealed record RepositoryInputDto(
    string Name,
    string Url,
    string DefaultBranch,
    string ProjectKey,
    string? Token = null,
    bool ClearToken = false,
    Guid? CredentialId = null,
    string? AccessMode = null,
    string? BuildCommand = null,
    string? TestCommand = null,
    string? WorkspaceStrategy = null,
    string? PreferredProvider = null,
    string? PreferredModel = null,
    int? MaxConcurrency = null,
    bool? IsExecutionEnabled = null);

public sealed record CredentialInputDto(string Name, string Username, string? Token = null);

public static partial class RepositoryValidation
{
    public static RepositoryConfigDto Read(Guid id, RepositoryInputDto input, bool allowUnchangedExistingAuth = false)
    {
        var name = input.Name?.Trim() ?? "";
        var project = input.ProjectKey?.Trim().ToUpperInvariant() ?? "";
        var branch = input.DefaultBranch?.Trim() ?? "";
        var accessMode = string.IsNullOrWhiteSpace(input.AccessMode)
            ? "public"
            : input.AccessMode.Trim().ToLowerInvariant();
        if (!NamePattern().IsMatch(name))
            throw new ArgumentException("Use 1–64 letters, numbers, hyphens or underscores for the repository name.");
        if (!ProjectPattern().IsMatch(project))
            throw new ArgumentException("Enter a Jira project key such as HWT.");
        if (!IsBranch(branch))
            throw new ArgumentException("Enter a valid default branch.");
        var match = UrlPattern().Match(input.Url?.Trim() ?? "");
        if (!match.Success || match.Groups[2].Value is "." or "..")
            throw new ArgumentException("Use a GitHub HTTPS URL in the form https://github.com/owner/repository.");
        if (!string.IsNullOrEmpty(input.Token) && !TokenPattern().IsMatch(input.Token))
            throw new ArgumentException("Enter a valid GitHub token without spaces.");
        if (accessMode is not ("public" or "authenticated_read" or "authenticated_read_write"))
            throw new ArgumentException("Access mode must be public, authenticated_read, or authenticated_read_write.");

        var credentialId = input.CredentialId == Guid.Empty ? null : input.CredentialId;
        if (accessMode != "public" && credentialId is null && string.IsNullOrEmpty(input.Token) && !allowUnchangedExistingAuth)
            throw new ArgumentException("Select a GitHub credential for authenticated repository access.");

        var buildCmd = CleanCommand(input.BuildCommand, "Build command");
        var testCmd = CleanCommand(input.TestCommand, "Test command");
        var strategy = string.IsNullOrWhiteSpace(input.WorkspaceStrategy) ? "isolated_worktree" : input.WorkspaceStrategy.Trim().ToLowerInvariant();
        if (strategy is not ("isolated_worktree" or "clean_clone" or "shared_cache"))
            throw new ArgumentException("Workspace strategy must be isolated_worktree, clean_clone, or shared_cache.");
        var prefProv = string.IsNullOrWhiteSpace(input.PreferredProvider) ? null : input.PreferredProvider.Trim().ToLowerInvariant();
        if (prefProv is not (null or "agy" or "codex"))
            throw new ArgumentException("Preferred provider must be 'agy' or 'codex'.");
        var maxConc = Math.Clamp(input.MaxConcurrency ?? 0, 0, 32);

        return new(id, name, $"https://github.com/{match.Groups[1]}/{match.Groups[2]}.git",
            branch, project, false, credentialId, null, accessMode, buildCmd, testCmd,
            WorkspaceStrategy: strategy,
            PreferredProvider: prefProv,
            PreferredModel: string.IsNullOrWhiteSpace(input.PreferredModel) ? null : input.PreferredModel.Trim(),
            MaxConcurrency: maxConc,
            IsExecutionEnabled: input.IsExecutionEnabled ?? true);
    }

    public static string? CleanCommand(string? command, string label)
    {
        if (string.IsNullOrWhiteSpace(command)) return null;
        var trimmed = command.Trim();
        if (trimmed.Length > 1024 || trimmed.Contains('\0') || trimmed.Contains('\r') || trimmed.Contains('\n'))
            throw new ArgumentException($"{label} must be a single line of up to 1024 characters.");
        return trimmed;
    }

    public static string ReadCommitMessage(string? message)
    {
        var trimmed = message?.Trim() ?? "";
        if (string.IsNullOrEmpty(trimmed) || trimmed.Length > 2000 || trimmed.Contains('\0'))
            throw new ArgumentException("Enter a commit message of 1–2000 characters.");
        return trimmed;
    }

    public static bool IsProtectedBranch(string branch, string defaultBranch) =>
        string.Equals(branch, "main", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(branch, "master", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(branch, defaultBranch, StringComparison.OrdinalIgnoreCase);

    public static bool IsBranch(string value) => BranchPattern().IsMatch(value) &&
        !value.Contains("..", StringComparison.Ordinal) &&
        value.Split('/').All(part => part.Length != 0 && !part.StartsWith('.') && !part.EndsWith(".lock", StringComparison.Ordinal)) &&
        !value.EndsWith('.') && value != "HEAD";

    [GeneratedRegex(@"\A[A-Za-z0-9][A-Za-z0-9_-]{0,63}\z")]
    private static partial Regex NamePattern();
    [GeneratedRegex(@"\A[A-Z][A-Z0-9_]{0,63}\z")]
    private static partial Regex ProjectPattern();
    [GeneratedRegex(@"\A[A-Za-z0-9][A-Za-z0-9._/-]{0,150}\z")]
    private static partial Regex BranchPattern();
    [GeneratedRegex(@"\Ahttps://github\.com/([A-Za-z0-9-]{1,39})/([A-Za-z0-9_.-]{1,100}?)(?:\.git)?/?\z", RegexOptions.IgnoreCase)]
    private static partial Regex UrlPattern();
    [GeneratedRegex(@"\A[A-Za-z0-9_\-]{8,512}\z")]
    private static partial Regex TokenPattern();
}

public static partial class CredentialValidation
{
    public static (string Name, string Username, string? Token) Read(CredentialInputDto input, bool requireToken)
    {
        var name = input.Name?.Trim() ?? "";
        var username = input.Username?.Trim() ?? "";
        var token = string.IsNullOrWhiteSpace(input.Token) ? null : input.Token.Trim();
        if (!NamePattern().IsMatch(name))
            throw new ArgumentException("Use 1–64 letters, numbers, spaces, hyphens or underscores for the credential name.");
        if (!UserPattern().IsMatch(username))
            throw new ArgumentException("Enter a valid GitHub username.");
        if (requireToken && token is null)
            throw new ArgumentException("Enter a GitHub Personal Access Token.");
        if (token is not null && !TokenPattern().IsMatch(token))
            throw new ArgumentException("Enter a valid GitHub token without spaces.");
        return (name, username, token);
    }

    [GeneratedRegex(@"\A[A-Za-z0-9][A-Za-z0-9 _-]{0,63}\z")]
    private static partial Regex NamePattern();
    [GeneratedRegex(@"\A[A-Za-z0-9](?:[A-Za-z0-9-]{0,37}[A-Za-z0-9])?\z")]
    private static partial Regex UserPattern();
    [GeneratedRegex(@"\A[A-Za-z0-9_\-]{8,512}\z")]
    private static partial Regex TokenPattern();
}

public static partial class WorkerInputValidation
{
    public static (WorkerConfigDto Connection, string? Key) ReadExport(JsonElement input, string? dockerNetwork)
    {
        var export = input.ValueKind == JsonValueKind.Object && input.TryGetProperty("bundle", out var bundle)
            ? bundle : input;
        if (export.ValueKind != JsonValueKind.Object)
            throw new ArgumentException("Worker export must contain a JSON object.");
        var separateKey = ReadString(input, "privateKey");
        var version = ReadString(export, "schemaVersion");
        if (!Guid.TryParse(ReadString(export, "workerId"), out var id) || id == Guid.Empty)
            throw new ArgumentException("Worker export needs a valid workerId.");
        if (version is not ("1.0" or "1.0-bundle"))
            throw new ArgumentException("Use a Worker Manager 1.0 metadata export or 1.0-bundle.");

        var bundled = version == "1.0-bundle";
        if (!export.TryGetProperty(bundled ? "ssh" : "connection", out var ssh) || ssh.ValueKind != JsonValueKind.Object)
            throw new ArgumentException("Worker export is missing its SSH connection information.");
        if (!bundled && (!ssh.TryGetProperty("sshEnabled", out var enabled) || enabled.ValueKind != JsonValueKind.True))
            throw new ArgumentException("Enable SSH in Worker Manager before exporting.");

        var insideDocker = Environment.GetEnvironmentVariable("DOTNET_RUNNING_IN_CONTAINER") == "true";
        var useDocker = insideDocker || dockerNetwork is not null;
        var host = ReadString(ssh, bundled ? useDocker ? "dockerHost" : "host"
            : useDocker ? "host" : "hostLoopbackHost") ?? "";
        var port = ReadInt(ssh, bundled ? useDocker ? "dockerPort" : "port"
            : useDocker ? "port" : "hostLoopbackPort");
        var network = useDocker ? ReadString(ssh, bundled ? "dockerNetwork" : "network") : null;
        if (useDocker && (dockerNetwork is null || network != dockerNetwork))
            throw new ArgumentException("Worker network does not match the configured worker network.");
        var username = ReadString(ssh, "username") ?? "";
        var fingerprint = ReadString(ssh, "hostFingerprint") ?? "";
        var name = ReadString(export, "displayName") ?? "";
        var directory = ReadString(export, "workspaceRoot") ?? "";
        ValidateEdit(name, directory);
        ValidateEndpoint(host, port, username, fingerprint, useDocker);
        return (new(id, name.Trim(), host, port, network, username, directory, fingerprint),
            separateKey ?? ReadString(ssh, "privateKey"));
    }

    public static void ValidateEdit(string? name, string? root)
    {
        if (string.IsNullOrWhiteSpace(name) || name.Length > 120 || name.Any(char.IsControl))
            throw new ArgumentException("Enter a worker name of up to 120 characters.");
        if (!ValidDirectory(root))
            throw new ArgumentException("Workspace root must be an absolute Linux path.");
    }

    public static void ValidateEndpoint(string host, int port, string username, string fingerprint, bool docker)
    {
        if (!HostPattern().IsMatch(host) || (docker && (host.Equals("localhost", StringComparison.OrdinalIgnoreCase)
            || System.Net.IPAddress.TryParse(host, out _))) || port is < 1 or > 65535)
            throw new ArgumentException("Enter a usable SSH host and port. In Docker, use the worker network alias.");
        if (!UsernamePattern().IsMatch(username) || !FingerprintPattern().IsMatch(fingerprint))
            throw new ArgumentException("Enter an SSH username and a SHA256 host fingerprint.");
    }

    public static bool ValidDirectory(string? path) =>
        path is { Length: > 0 and <= 1024 } && path.StartsWith('/') && !path.Any(char.IsControl);
    public static bool ValidIssueKey(string value) => value.Length <= 128 && IssueKeyPattern().IsMatch(value);
    private static string? ReadString(JsonElement item, string name) =>
        item.ValueKind == JsonValueKind.Object && item.TryGetProperty(name, out var value) &&
        value.ValueKind == JsonValueKind.String ? value.GetString() : null;
    private static int ReadInt(JsonElement item, string name) =>
        item.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number &&
        value.TryGetInt32(out var number) ? number : 0;

    [GeneratedRegex(@"\A[a-zA-Z0-9][a-zA-Z0-9.-]{0,252}\z")]
    private static partial Regex HostPattern();
    [GeneratedRegex(@"\A[a-z_][a-z0-9_-]{0,63}\z")]
    private static partial Regex UsernamePattern();
    [GeneratedRegex(@"\ASHA256:[A-Za-z0-9+/]{43}\z")]
    private static partial Regex FingerprintPattern();
    [GeneratedRegex(@"\A[A-Z][A-Z0-9_]*-[0-9]+\z")]
    private static partial Regex IssueKeyPattern();
}
