using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using FactoryCentral.Domain.ControlCenter;
using FactoryCentral.Domain.Deployment;
using FactoryCentral.Infrastructure.GitHub;
using FactoryCentral.Infrastructure.Security;
using YamlDotNet.Core;
using YamlDotNet.Core.Events;
using YamlDotNet.RepresentationModel;

namespace FactoryCentral.Infrastructure.Deployment;

public sealed record DeploymentProbe(string Path, string? ExpectedContent = null);
public sealed record DeploymentOptions(string Mode, string? SourceBranch = null, string Environment = "production",
    bool AutoDeploy = false, bool AutoBootstrap = false, bool TargetAuthorized = false,
    bool PublishKnowledge = false, bool PublishUrl = false, Guid? PreferredWorkerId = null,
    string[]? ReadinessFiles = null, DeploymentProbe[]? Probes = null, Dictionary<string, string>? EnvironmentVariables = null,
    Dictionary<string, string>? SecretReferences = null, int LocalPort = 0, int MaxRecoveryAttempts = 1,
    bool AutoApprove = false);

public sealed record DeploymentFile(string Path, string Content);
public sealed record PagesRecipe(string Directory, string Output, string Build, string? NodeVersion = null);
public sealed record DeploymentPlan(string[] Stack, string[] Services, string[] Dependencies, string[] ExistingFiles,
    string Architecture, string[] EnvironmentVariables, string[] Risks, DeploymentFile[] Files, PagesRecipe? Pages = null,
    string? ComposeFile = null, string? RootCause = null, bool RequiresExplicitApproval = false, DeploymentFile[]? ReusedFiles = null);

public static partial class DeploymentPolicy
{
    public const string PagesWorkflow = ".github/workflows/factory-pages.yml";
    public const string ManagedBranchPrefix = "factory-deploy/";
    public const string PagesRecipePath = ".factory/pages.json";
    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    public static readonly string[] ComposePaths = ["compose.yaml", "compose.yml", "docker-compose.yml", "docker-compose.yaml"];

    public static DeploymentConfiguration Apply(ProjectConfig project, DeploymentOptions input, DeploymentConfiguration? existing = null)
    {
        Require(input.Mode is DeploymentModes.Pages or DeploymentModes.Compose, "Select GitHub Pages or Docker Compose.");
        Require(GitHubClientService.TryParseOwnerRepo(project.GitHubUrl, out var owner, out var repo), "Register a GitHub repository for this project.");
        var repository = $"https://github.com/{owner}/{repo}".ToLowerInvariant();
        var branch = string.IsNullOrWhiteSpace(input.SourceBranch) ? project.DefaultBranch : input.SourceBranch.Trim();
        Require(Branch().IsMatch(branch) && !branch.Contains("..") && !branch.EndsWith('/')
            && branch.Split('/').All(p => p.Length > 0 && !p.StartsWith('.') && !p.EndsWith('.') && !p.EndsWith(".lock")),
            "The deployment source branch is invalid.");
        Require(Name().IsMatch(input.Environment ?? ""), "The deployment environment has an invalid name.");
        Require(!(input.AutoBootstrap || input.AutoDeploy || input.AutoApprove) || input.TargetAuthorized, "Authorize the target before enabling automatic deployment.");
        Require(input.Mode != DeploymentModes.Pages || string.Equals(branch, project.DefaultBranch, StringComparison.Ordinal),
            "Managed GitHub Pages workflows require the repository default branch.");
        Require(input.LocalPort is 0 or (>= 1024 and <= 65535), "Choose automatic port allocation or a port from 1024 to 65535.");
        Require(input.MaxRecoveryAttempts is >= 0 and <= 5, "Choose between zero and five recovery attempts.");
        var files = input.ReadinessFiles ?? [];
        Require(files.Length <= 20 && files.All(p => SafePath(p)), "Readiness criteria must contain at most 20 repository-relative files.");
        var probes = input.Probes ?? [];
        Require(probes.Length <= 12 && probes.All(p => p?.Path is not null && ProbePath().IsMatch(p.Path) &&
            !p.Path.StartsWith("//") && !p.Path.Contains("..") && (p.ExpectedContent?.Length ?? 0) <= 250),
            "Verification requires up to 12 same-application paths and optional expected content.");
        var env = input.EnvironmentVariables ?? [];
        var refs = input.SecretReferences ?? [];
        Require(input.Mode != DeploymentModes.Pages || (env.Count == 0 && refs.Count == 0), "GitHub Pages builds cannot receive deployment variables or secrets.");
        Require(env.Count + refs.Count <= 100 && !env.Keys.Intersect(refs.Keys, StringComparer.Ordinal).Any(), "Environment variable names must be unique.");
        Require(env.All(p => Variable().IsMatch(p.Key) && !SecretKey().IsMatch(p.Key) && p.Value is { Length: <= 4096 } && !p.Value.Any(char.IsControl)
            && SecretRedactor.Redact(p.Value) == p.Value), "Use an encrypted secret reference for sensitive environment variables.");
        Require(refs.All(p => Variable().IsMatch(p.Key) && Name().IsMatch(p.Value ?? "")), "A secret reference must point to a named deployment secret.");
        var result = existing ?? new DeploymentConfiguration { ProjectId = project.Id, Mode = input.Mode };
        Require(result!.Mode == input.Mode, "A deployment's mode is fixed. Configure another target for the other mode.");
        Require(result.CurrentCommitSha is null || (result.RepositoryUrl == repository && result.SourceBranch == branch),
            "A deployed target cannot switch repositories or source branches.");
        if (result.RepositoryUrl != repository || result.SourceBranch != branch ||
            (!result.AutoDeploy && input.AutoDeploy) || (!result.AutoBootstrap && input.AutoBootstrap))
            result.ObserveAfter = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        result.RepositoryUrl = repository;
        result.SourceBranch = branch;
        result.Environment = input.Environment!;
        result.AutoDeploy = input.AutoDeploy;
        result.AutoBootstrap = input.AutoBootstrap;
        result.AutoApprove = input.AutoApprove;
        result.TargetAuthorized = input.TargetAuthorized;
        result.PublishKnowledge = input.PublishKnowledge;
        result.PublishUrl = input.PublishKnowledge && input.PublishUrl;
        result.PreferredWorkerId = input.PreferredWorkerId;
        result.ReadinessFilesJson = JsonSerializer.Serialize(files, Json);
        result.ProbesJson = JsonSerializer.Serialize(probes, Json);
        result.EnvironmentJson = JsonSerializer.Serialize(env, Json);
        result.SecretReferencesJson = JsonSerializer.Serialize(refs, Json);
        if (result.LocalPort != input.LocalPort)
            result.ApprovedRuntimeHash = null;
        result.LocalPort = input.LocalPort;
        result.MaxRecoveryAttempts = input.MaxRecoveryAttempts;
        result.Revision++;
        return result;
    }

    public static bool IsSha(string? value) => value is { Length: 40 } && value.All(char.IsAsciiHexDigit);
    public static bool IsSecretName(string value) => Name().IsMatch(value);
    public static bool IsDocumentation(string path) =>
        Regex.IsMatch(path, @"(?i)^(?:\.github/)?(?:readme|license|licence|changelog|contributing|code_of_conduct|security|support)(?:\.[a-z]+)?$");

    public static bool SafePath(string? path, bool dot = false) =>
        (dot && path == ".") || (path is { Length: > 0 and <= 250 } && PathChars().IsMatch(path) &&
        path.Split('/').All(part => part is not ("" or "." or "..") && !part.EndsWith('.') &&
            !part.Equals(".git", StringComparison.OrdinalIgnoreCase) && !Device().IsMatch(part)));

    public static bool IsDeploymentFile(string path) => ComposePaths.Contains(path, StringComparer.Ordinal) ||
        path is PagesWorkflow or PagesRecipePath or ".env.example" ||
        path.Split('/')[^1] is "Dockerfile" or ".dockerignore" or "nginx.conf" or "default.conf" ||
        path.Split('/')[^1].EndsWith(".Dockerfile", StringComparison.Ordinal) ||
        path.EndsWith(".dockerignore", StringComparison.Ordinal) ||
        path.Split('/')[^1].StartsWith("Dockerfile.", StringComparison.Ordinal);

    public static bool IsEnvironmentFile(string path) => path.Split('/')[^1].StartsWith(".env", StringComparison.OrdinalIgnoreCase) &&
        !path.EndsWith(".env.example", StringComparison.OrdinalIgnoreCase);

    public static bool IsReady(string[] paths, string[] required) => required.All(r => paths.Contains(r, StringComparer.Ordinal)) &&
        paths.Any(p => !p.StartsWith('.') && !IsDocumentation(p) && !IsEnvironmentFile(p) && !IsDeploymentFile(p) &&
            (p.EndsWith(".html", StringComparison.OrdinalIgnoreCase) || p.EndsWith(".cs") || p.EndsWith(".fs") ||
             p.EndsWith(".py") || p.EndsWith(".js") || p.EndsWith(".ts") || p.EndsWith(".tsx") || p.EndsWith(".vue") ||
             p.EndsWith(".jsx") || p.EndsWith(".svelte") || p.EndsWith(".astro") || p.EndsWith(".go") ||
             p.EndsWith(".rb") || p.EndsWith(".php") || p.EndsWith(".java") || p.EndsWith(".rs")));

    public static string Fingerprint(IEnumerable<DeploymentFile> files) =>
        Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(
            files.OrderBy(f => f.Path, StringComparer.Ordinal).Select(f => f with { Content = f.Content.ReplaceLineEndings("\n") }), Json)));

    public static void ValidatePlan(DeploymentPlan plan, string mode)
    {
        Require(plan.Files is { Length: <= 30 } && plan.Files.Select(f => f.Path).Distinct(StringComparer.OrdinalIgnoreCase).Count() == plan.Files.Length,
            "The plan contains duplicate files or exceeds the file limit.");
        foreach (var file in plan.Files)
        {
            Require(SafePath(file.Path), "The plan contains an invalid repository-relative file path.");
            var path = SecretRedactor.Redact(file.Path);
            Require(IsDeploymentFile(file.Path) && !IsEnvironmentFile(file.Path), $"'{path}' is outside the scope of deployment configuration changes.");
            Require(file.Content is { Length: > 0 and <= 64_000 } && !file.Content.Contains('\0'),
                $"Deployment file '{path}' has invalid content or exceeds its size limit.");
            Require(SecretRedactor.Redact(file.Content) == file.Content, $"Deployment file '{path}' contains a possible credential.");
            Require(mode == DeploymentModes.Pages
                ? file.Path is PagesWorkflow or PagesRecipePath
                : file.Path is not (PagesWorkflow or PagesRecipePath), "The plan contains files for a different deployment mode.");
            if (file.Path.Split('/')[^1].Contains("Dockerfile", StringComparison.Ordinal))
                ValidateDockerfile(file.Content);
            if (file.Path == ".env.example")
                Require(file.Content.Split('\n').All(l => string.IsNullOrWhiteSpace(l) || l.TrimStart().StartsWith('#') ||
                    Regex.IsMatch(l.TrimEnd(), @"^[A-Za-z_][A-Za-z0-9_]*=$")), "The generated .env.example may contain only empty values.");
        }
        if (mode == DeploymentModes.Pages)
            PagesWorkflowTemplate.Validate(plan.Pages ?? throw new InvalidOperationException("A static build recipe is required."));
        else
            Require(ComposePaths.Contains(plan.ComposeFile), "The plan must identify a root Compose file.");
    }

    public static void ValidateDockerfile(string text)
    {
        Require(!Regex.IsMatch(text, @"(?im)^\s*(?:#\s*(?:syntax|escape)\s*=|ADD\s|ONBUILD\s)|--mount\s*=|--security\s*=|--network\s*="),
            "Dockerfiles with custom frontends, ADD, ONBUILD or build mounts/entitlements require an infrastructure review outside this runner.");
        Require(SecretRedactor.Redact(text) == text && !Regex.IsMatch(text,
            @"(?im)^\s*(?:ENV|ARG)\s+.*\b[A-Z0-9_]*(?:PASSWORD|PASSWD|SECRET|TOKEN|API_KEY|PRIVATE_KEY|CONNECTION_STRING)[A-Z0-9_]*(?:\s|=|$)"),
            "Pass sensitive values through Runner's encrypted runtime environment.");
    }

    public static JsonNode ParseCompose(string text)
    {
        Require(text.Length is > 0 and <= 128_000, "The Compose configuration exceeds its size limit.");
        var parser = new Parser(new StringReader(text));
        var depth = 0;
        var events = 0;
        while (parser.MoveNext())
        {
            var current = parser.Current;
            if (current is MappingStart or SequenceStart)
                depth++;
            else if (current is MappingEnd or SequenceEnd)
                depth--;
            Require(++events <= 10_000 && depth < 20 && current is not AnchorAlias &&
                (current is not NodeEvent node || (node.Anchor.IsEmpty && node.Tag.IsEmpty)),
                "Compose aliases, custom tags and deeply nested configuration are unsupported.");
        }
        var yaml = new YamlStream();
        yaml.Load(new StringReader(text));
        Require(yaml.Documents.Count == 1, "Compose must contain exactly one YAML document.");
        var count = 0;
        return ConvertNode(yaml.Documents[0].RootNode, 0, ref count);
    }

    private static JsonNode ConvertNode(YamlNode node, int depth, ref int count)
    {
        Require(depth < 20 && ++count <= 5000 && node.Anchor.IsEmpty && node.Tag.IsEmpty,
            "Compose aliases, custom tags and deeply nested configuration are unsupported.");
        if (node is YamlMappingNode map)
        {
            var result = new JsonObject();
            foreach (var (key, value) in map.Children)
            {
                Require(key is YamlScalarNode { Value: not null } && key.Anchor.IsEmpty && key.Tag.IsEmpty, "Compose keys must be scalar names.");
                var name = ((YamlScalarNode)key).Value!;
                Require(!result.ContainsKey(name), "Compose contains duplicate keys.");
                result.Add(name, ConvertNode(value, depth + 1, ref count));
            }
            return result;
        }
        if (node is YamlSequenceNode seq)
        {
            var result = new JsonArray();
            foreach (var item in seq.Children)
                result.Add(ConvertNode(item, depth + 1, ref count));
            return result;
        }
        Require(node is YamlScalarNode, "Unsupported Compose YAML value.");
        return JsonValue.Create(((YamlScalarNode)node).Value ?? "")!;
    }

    public static void Require(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }

    [GeneratedRegex(@"^[a-zA-Z0-9][a-zA-Z0-9._/-]{0,100}$")]
    private static partial Regex Branch();
    [GeneratedRegex(@"^[a-zA-Z0-9][a-zA-Z0-9_.-]{0,62}$")]
    internal static partial Regex Name();
    [GeneratedRegex(@"^[a-zA-Z_][a-zA-Z0-9_]{0,100}$")]
    internal static partial Regex Variable();
    [GeneratedRegex(@"(?i)secret|password|passwd|token|private.?key|api.?key|credential|connection.?string|database.?url")]
    internal static partial Regex SecretKey();
    [GeneratedRegex(@"^[a-zA-Z0-9._/-]+$")]
    private static partial Regex PathChars();
    [GeneratedRegex(@"^(?i:con|prn|aux|nul|com[1-9]|lpt[1-9])(?:\.|$)")]
    private static partial Regex Device();
    [GeneratedRegex(@"^/[a-zA-Z0-9._/~!@%&=+/?-]{0,255}$")]
    private static partial Regex ProbePath();
}
