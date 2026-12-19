using FactoryCentral.Domain.Deployment;
using FactoryCentral.Infrastructure.Deployment;
using Xunit;

namespace FactoryCentral.UnitTests;

public class DevOpsAgentTests
{
    [Fact]
    public void BuildPrompt_IncludesConfiguredKeyNamesWithoutExposingValues()
    {
        var target = new DeploymentConfiguration
        {
            Mode = DeploymentModes.Compose,
            SourceBranch = "main",
            EnvironmentJson = """{"APP_ENV":"production","PERSISTENCE_LEGACY_OWNER_EMAIL":"owner@example.com"}""",
            SecretReferencesJson = """{"DB_PASSWORD":"super-secret-ref-value"}"""
        };
        var source = new DeploymentRepository(
            ["compose.yaml"],
            new Dictionary<string, string>(),
            new Dictionary<string, string>());

        var prompt = DevOpsAgent.BuildPrompt(target, source, null);

        Assert.Contains("configuredEnvironmentKeys", prompt);
        Assert.Contains("APP_ENV", prompt);
        Assert.Contains("PERSISTENCE_LEGACY_OWNER_EMAIL", prompt);
        Assert.Contains("configuredSecretReferenceKeys", prompt);
        Assert.Contains("DB_PASSWORD", prompt);
        Assert.DoesNotContain("owner@example.com", prompt);
        Assert.DoesNotContain("super-secret-ref-value", prompt);
        Assert.Contains("Never include container_name", prompt);
        Assert.Contains("isolated default Compose network", prompt);
        Assert.Contains("AT MOST ONE public entry service", prompt);
    }
}
