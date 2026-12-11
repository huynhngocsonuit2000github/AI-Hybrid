using System;
using System.Text.RegularExpressions;

namespace FactoryCentral.Infrastructure.Security;

public static partial class SecretRedactor
{
    [GeneratedRegex(@"\b(ghp|gho|ghu|ghs|ghr)_[A-Za-z0-9_]{16,}\b", RegexOptions.Compiled)]
    private static partial Regex GitHubClassicTokenRegex();

    [GeneratedRegex(@"\bgithub_pat_[A-Za-z0-9_]{20,}\b", RegexOptions.Compiled)]
    private static partial Regex GitHubFineGrainedTokenRegex();

    [GeneratedRegex(@"\bya29\.[0-9A-Za-z\-_]+\b", RegexOptions.Compiled)]
    private static partial Regex GoogleOAuthTokenRegex();

    [GeneratedRegex(@"\bAIza[0-9A-Za-z\-_]{20,}\b", RegexOptions.Compiled)]
    private static partial Regex GoogleApiKeyRegex();

    [GeneratedRegex(@"\bsk-(?:proj-|svcacct-)?[A-Za-z0-9\-_]{20,}\b", RegexOptions.Compiled)]
    private static partial Regex OpenAiApiKeyRegex();

    [GeneratedRegex(@"\bATATT[A-Za-z0-9_\-=]{16,}\b", RegexOptions.Compiled)]
    private static partial Regex AtlassianTokenRegex();

    [GeneratedRegex(@"\bawm_(?:live|test)_[A-Za-z0-9\-_]{16,}\b", RegexOptions.Compiled)]
    private static partial Regex AwmClientKeyRegex();

    [GeneratedRegex(@"(?i)(authorization:\s*(?:basic|bearer)\s+)[A-Za-z0-9+/=._\-]+", RegexOptions.Compiled)]
    private static partial Regex AuthHeaderRegex();

    [GeneratedRegex(@"(?i)(x-(?:awm-worker-token|runner-api-key|architect-api-key|factory-api-key):\s*)[A-Za-z0-9._\-]+", RegexOptions.Compiled)]
    private static partial Regex WorkerTokenHeaderRegex();

    [GeneratedRegex(@"(https?://)([^:@/\s]+):([^@/\s]+)@", RegexOptions.Compiled | RegexOptions.IgnoreCase)]
    private static partial Regex UrlCredentialsRegex();

    [GeneratedRegex(@"-----BEGIN [A-Z0-9 ]*PRIVATE KEY-----[\s\S]*?(?:-----END [A-Z0-9 ]*PRIVATE KEY-----|\z)", RegexOptions.Compiled)]
    private static partial Regex PemPrivateKeyRegex();

    [GeneratedRegex(@"-----BEGIN OPENSSH PRIVATE KEY-----[\s\S]*?-----END OPENSSH PRIVATE KEY-----", RegexOptions.Compiled)]
    private static partial Regex OpenSshPrivateKeyRegex();

    public static string Redact(string? input, params string?[] knownSecrets)
    {
        if (string.IsNullOrEmpty(input))
            return string.Empty;

        var result = input;
        foreach (var secret in knownSecrets)
        {
            if (!string.IsNullOrEmpty(secret) && secret.Length >= 6)
                result = result.Replace(secret, "[REDACTED]", StringComparison.Ordinal);
        }

        result = OpenSshPrivateKeyRegex().Replace(result, "[REDACTED_PRIVATE_KEY]");
        result = PemPrivateKeyRegex().Replace(result, "[REDACTED_PRIVATE_KEY]");
        result = GitHubFineGrainedTokenRegex().Replace(result, "[REDACTED_GH_TOKEN]");
        result = GitHubClassicTokenRegex().Replace(result, "[REDACTED_GH_TOKEN]");
        result = GoogleOAuthTokenRegex().Replace(result, "[REDACTED_OAUTH_TOKEN]");
        result = GoogleApiKeyRegex().Replace(result, "[REDACTED_API_KEY]");
        result = OpenAiApiKeyRegex().Replace(result, "[REDACTED_API_KEY]");
        result = AtlassianTokenRegex().Replace(result, "[REDACTED_JIRA_TOKEN]");
        result = AwmClientKeyRegex().Replace(result, "[REDACTED_AWM_KEY]");
        result = AuthHeaderRegex().Replace(result, "$1[REDACTED]");
        result = WorkerTokenHeaderRegex().Replace(result, "$1[REDACTED]");
        result = UrlCredentialsRegex().Replace(result, "$1[REDACTED]@");
        return result;
    }
}
