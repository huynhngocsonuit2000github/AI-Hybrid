using Microsoft.Extensions.Configuration;

namespace FactoryCentral.Infrastructure.Security;

public sealed class FactoryVaultRegistry
{
    public SecretVault GitHubCredentials { get; }
    public SecretVault RepositoryTokens { get; }
    public SecretVault WorkerSshKeys { get; }
    public SecretVault SystemSecrets { get; }

    public FactoryVaultRegistry(IConfiguration configuration)
    {
        var apiKey = configuration["Factory:ApiKey"]
            ?? configuration["Runner:ApiKey"]
            ?? "factory-central-local-dev-key-placeholder-32chars";
        var workerKey = configuration["Factory:WorkerEncryptionKey"]
            ?? configuration["Runner:WorkerEncryptionKey"];
        var credKey = configuration["Factory:CredentialEncryptionKey"]
            ?? configuration["Runner:CredentialEncryptionKey"];
        var sysKey = configuration["Factory:SystemEncryptionKey"];

        var effectiveWorkerKey = !string.IsNullOrWhiteSpace(workerKey) ? workerKey : apiKey;
        var effectiveCredKey = !string.IsNullOrWhiteSpace(credKey) ? credKey
            : !string.IsNullOrWhiteSpace(workerKey) ? workerKey : apiKey;
        var effectiveSysKey = !string.IsNullOrWhiteSpace(sysKey) ? sysKey : effectiveCredKey;

        GitHubCredentials = new SecretVault(effectiveCredKey, "Runner GitHub credentials");
        RepositoryTokens = new SecretVault(effectiveWorkerKey, "Runner GitHub tokens");
        WorkerSshKeys = new SecretVault(effectiveWorkerKey, "Runner worker SSH keys");
        SystemSecrets = new SecretVault(effectiveSysKey, "Factory Central system secrets");
    }
}
