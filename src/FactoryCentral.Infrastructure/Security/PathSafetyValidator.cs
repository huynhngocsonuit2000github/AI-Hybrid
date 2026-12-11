using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

namespace FactoryCentral.Infrastructure.Security;

public static partial class PathSafetyValidator
{
    [GeneratedRegex(@"^[A-Za-z_][A-Za-z0-9_]{0,63}$", RegexOptions.Compiled)]
    private static partial Regex EnvVarNameRegex();

    [GeneratedRegex(@"^(ssh-ed25519|ssh-rsa|ecdsa-sha2-nistp256|ecdsa-sha2-nistp384|ecdsa-sha2-nistp521|sk-ssh-ed25519@openssh\.com)\s+[A-Za-z0-9+/=]{16,}(?:\s+[^\r\n]*)?$", RegexOptions.Compiled)]
    private static partial Regex OpenSshPublicKeyRegex();

    private static readonly string[] SecretKeyHints =
    {
        "SECRET", "TOKEN", "PASSWORD", "PASSWD", "API_KEY", "APIKEY", "PRIVATE_KEY", "CREDENTIAL", "AUTH_KEY", "PAT"
    };

    public static string ValidateWorkspaceCwd(string? cwd)
    {
        if (string.IsNullOrWhiteSpace(cwd))
            return "/workspace";

        var normalized = cwd.Trim().Replace('\\', '/');
        if (normalized.Any(char.IsControl) || normalized.Contains(".."))
            throw new ArgumentException("Invalid workspace working directory.");

        if (normalized != "/workspace" && !normalized.StartsWith("/workspace/", StringComparison.Ordinal))
            throw new ArgumentException("Working directory must remain inside /workspace.");

        var trimmed = normalized.TrimEnd('/');
        return string.IsNullOrEmpty(trimmed) ? "/workspace" : trimmed;
    }

    public static string ValidateEnvVarName(string? name)
    {
        var trimmed = (name ?? string.Empty).Trim();
        if (!EnvVarNameRegex().IsMatch(trimmed))
            throw new ArgumentException($"Invalid environment variable key '{name}'. Use uppercase/alphanumeric/underscore identifiers.");
        return trimmed;
    }

    public static Dictionary<string, string> ValidateNonSecretEnvironment(IDictionary<string, string>? env)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        if (env == null) return result;

        foreach (var (rawKey, rawVal) in env)
        {
            var key = ValidateEnvVarName(rawKey);
            if (SecretKeyHints.Any(h => key.Contains(h, StringComparison.OrdinalIgnoreCase)))
                throw new ArgumentException($"Environment variable '{key}' looks like a secret. Place secret names in secretRefs instead.");

            var val = rawVal ?? string.Empty;
            if (val.Contains('\0') || val.Contains('\n') || val.Contains('\r'))
                throw new ArgumentException($"Environment value for '{key}' contains invalid control characters.");

            if (val.Contains("-----BEGIN", StringComparison.OrdinalIgnoreCase) ||
                val.StartsWith("ghp_", StringComparison.Ordinal) ||
                val.StartsWith("github_pat_", StringComparison.Ordinal) ||
                val.StartsWith("sk-", StringComparison.Ordinal) ||
                val.StartsWith("AIza", StringComparison.Ordinal) ||
                val.StartsWith("ATATT", StringComparison.Ordinal) ||
                val.StartsWith("awm_live_", StringComparison.Ordinal))
                throw new ArgumentException($"Environment value for '{key}' appears to contain a raw secret.");

            result[key] = val;
        }

        return result;
    }

    public static IReadOnlyList<string> ValidateSecretRefs(IEnumerable<string>? refs)
    {
        if (refs == null) return Array.Empty<string>();
        var list = new List<string>();
        foreach (var raw in refs)
        {
            if (string.IsNullOrWhiteSpace(raw)) continue;
            var key = ValidateEnvVarName(raw);
            if (!list.Contains(key, StringComparer.Ordinal))
                list.Add(key);
        }
        return list;
    }

    public static IReadOnlyList<string> ValidateSshPublicKeys(IEnumerable<string>? keys)
    {
        if (keys == null) return Array.Empty<string>();
        var result = new List<string>();
        foreach (var raw in keys)
        {
            if (string.IsNullOrWhiteSpace(raw)) continue;
            var line = raw.Trim();
            if (line.Contains("PRIVATE KEY", StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException("Private SSH keys must NEVER be stored or submitted.");
            if (line.Contains('\r') || line.Contains('\n') || !OpenSshPublicKeyRegex().IsMatch(line))
                throw new ArgumentException("Invalid OpenSSH public key format. Expected ssh-ed25519, ssh-rsa, or ecdsa-sha2 public key line.");
            if (!result.Contains(line, StringComparer.Ordinal))
                result.Add(line);
        }
        return result;
    }
}
