using System.Net;
using FactoryCentral.Domain.ControlCenter;
using FactoryCentral.Domain.Deployment;
using FactoryCentral.Infrastructure.Deployment;
using YamlDotNet.RepresentationModel;

namespace FactoryCentral.UnitTests;

public sealed class DeploymentPolicyTests
{
    [Fact]
    public void ComposePlanAllowsImageBundledNginxConfigurationAndRejectsApplicationChanges()
    {
        var plan = new DeploymentPlan([], [], [], [], "Angular and API through an internal reverse proxy", [], [],
            [new("frontend/nginx.conf", "server { location /api/ { proxy_pass http://backend:8080; } }")],
            ComposeFile: "compose.yaml");

        DeploymentPolicy.ValidatePlan(plan, DeploymentModes.Compose);
        Assert.Contains("nginx.conf", plan.Files[0].Path);
        var error = Assert.Throws<InvalidOperationException>(() => DeploymentPolicy.ValidatePlan(
            plan with { Files = [new("frontend/src/environments/environment.prod.ts", "export const environment = {};")] },
            DeploymentModes.Compose));
        Assert.Contains("outside the scope of deployment configuration changes", error.Message);
    }

    [Theory]
    [InlineData("privileged: true")]
    [InlineData("network_mode: host")]
    [InlineData("container_name: factory-central-api")]
    [InlineData("devices: [/dev/sda]")]
    [InlineData("volumes: ['/var/run/docker.sock:/var/run/docker.sock']")]
    [InlineData("env_file: /outside/runner.env")]
    [InlineData("extends: { file: /outside/app.yml, service: api }")]
    [InlineData("build: { context: '.', privileged: true }")]
    [InlineData("build: { context: '../other-project' }")]
    [InlineData("environment: { DB_PASSWORD: example-plaintext-value }")]
    public void ComposeRejectsUnsafeInput(string additional)
    {
        var compose = $"services:\n  app:\n    image: python:3.12-alpine\n    ports: ['8080']\n    {additional}\n";
        Assert.Throws<InvalidOperationException>(() => ComposeDeploymentPolicy.Prepare(compose, _ => "FROM python:3.12-alpine", "test", new string('a', 40), 0));
    }

    [Theory]
    [InlineData("include: /etc/passwd\nservices: {}")]
    [InlineData("services: &shared {app: {}}\nvolumes: *shared")]
    [InlineData("services: {app: {}} \n---\nservices: {app: {}}")]
    public void ComposeRejectsExternalOrAmbiguousConfiguration(string compose)
    {
        Assert.Throws<InvalidOperationException>(() => ComposeDeploymentPolicy.Prepare(compose, _ => null, "test", new string('a', 40), 0));
    }

    [Theory]
    [InlineData("environment: { DB_PASSWORD: '${DB_PASSWORD:-fallback}' }")]
    public void ComposeRejectsInlineDefaultsOnSecretVariables(string additional)
    {
        var compose = $"services:\n  app:\n    image: python:3.12-alpine\n    ports: ['8080']\n    {additional}\n";
        Assert.Throws<InvalidOperationException>(() => ComposeDeploymentPolicy.Prepare(compose, _ => null, "test", new string('a', 40), 0));
    }

    [Fact]
    public void ComposeAllowsOptionalDefaultsForNonSecretVariables()
    {
        const string compose = """
            services:
              app:
                image: python:3.12-alpine
                ports: ['8080']
                environment:
                  Persistence__LegacyOwnerEmail: ${PERSISTENCE_LEGACY_OWNER_EMAIL:-}
                  APP_MODE: ${APP_MODE:-production}
            """;
        var model = ComposeDeploymentPolicy.Prepare(compose, _ => null, "test", new string('a', 40), 0);
        Assert.Equal("PERSISTENCE_LEGACY_OWNER_EMAIL", model.Interpolation["FCDEPLOY_VALUE_0"]);
        Assert.Equal("APP_MODE", model.Interpolation["FCDEPLOY_VALUE_1"]);
        Assert.NotNull(model.OptionalDefaults);
        Assert.Equal("", model.OptionalDefaults!["FCDEPLOY_VALUE_0"]);
        Assert.Equal("production", model.OptionalDefaults!["FCDEPLOY_VALUE_1"]);
    }

    [Fact]
    public void ComposeAllowsHyphenatedAspNetYarpConfigurationKeys()
    {
        const string compose = """
            services:
              gateway:
                image: mcr.microsoft.com/dotnet/aspnet:10.0
                ports: ['8080']
                environment:
                  ReverseProxy__Clusters__identity-cluster__Destinations__identity-primary__Address: http://identity-service:8080
                  ReverseProxy__Clusters__social-cluster__Destinations__social-primary__Address: http://social-service:8080
            """;
        var model = ComposeDeploymentPolicy.Prepare(compose, _ => null, "test", new string('a', 40), 0);
        Assert.Equal("http://identity-service:8080",
            model.Model["services"]!["gateway"]!["environment"]!["ReverseProxy__Clusters__identity-cluster__Destinations__identity-primary__Address"]!.GetValue<string>());
    }

    [Fact]
    public void ComposeKeepsDataInProjectVolumeAndResolvesSecretsOnlyByReference()
    {
        const string compose = """
            services:
              app:
                build: .
                ports: ['8080:80']
                volumes: [data:/var/lib/data]
                environment:
                  DB_PASSWORD: \u0024{PASSWORD}
            volumes:
              data:
            """;
        var model = ComposeDeploymentPolicy.Prepare(compose.Replace("\\u0024", "$", StringComparison.Ordinal),
            file => file == "Dockerfile" ? "FROM python:3.12-alpine" : null, "test", new string('a', 40), 40123);
        Assert.Equal(80, model.ContainerPort);
        Assert.Equal("app", model.Service);
        Assert.Equal("PASSWORD", Assert.Single(model.Interpolation).Value);
        Assert.Equal("127.0.0.1", model.Model["services"]!["app"]!["ports"]![0]!["host_ip"]!.GetValue<string>());
        Assert.Equal("40123", model.Model["services"]!["app"]!["ports"]![0]!["published"]!.GetValue<string>());
        Assert.Equal("volume", model.Model["services"]!["app"]!["volumes"]![0]!["type"]!.GetValue<string>());
    }

    [Theory]
    [InlineData("static", ".")]
    [InlineData("npm-vite", "dist")]
    [InlineData("npm-angular", "dist/app/browser")]
    public void ManagedPagesWorkflowHasDispatchOnlyAndIsolatesDeploymentPermissions(string build, string output)
    {
        var workflow = PagesWorkflowTemplate.Render(new PagesRecipe(".", output, build));
        var yaml = new YamlStream();
        yaml.Load(new StringReader(workflow));
        var root = Assert.IsType<YamlMappingNode>(Assert.Single(yaml.Documents).RootNode);
        var trigger = Assert.IsType<YamlMappingNode>(root.Children[new YamlScalarNode("on")]);
        Assert.Equal("workflow_dispatch", Assert.IsType<YamlScalarNode>(Assert.Single(trigger.Children).Key).Value);
        var jobs = Assert.IsType<YamlMappingNode>(root.Children[new YamlScalarNode("jobs")]);
        var steps = Assert.IsType<YamlMappingNode>(jobs.Children[new YamlScalarNode("build")]);
        Assert.Contains("contents: read", workflow);
        Assert.DoesNotContain("id-token", steps.ToString());
        Assert.Contains("factory-deployment-sha.txt", workflow);
        Assert.Contains("persist-credentials: false", workflow);
    }

    [Fact]
    public void RejectsBackendPagesAndEmptyReadmeRepositories()
    {
        Assert.False(DeploymentPolicy.IsReady(["README.md", ".github/workflows/factory-pages.yml"], []));
        Assert.False(DeploymentPolicy.IsReady(["index.html"], ["package-lock.json"]));
        Assert.True(DeploymentPolicy.IsReady(["docs/index.html"], ["docs/index.html"]));
        Assert.Throws<InvalidOperationException>(() => DevOpsAgent.ValidateStaticSource(new(["index.html", "Api.csproj"],
            new Dictionary<string, string>(), new Dictionary<string, string>())));
    }

    [Fact]
    public void AcceptsFencedDevOpsReviewAndEnforcesVerdict()
    {
        Assert.Equal("Configuration reviewed.", DevOpsAgent.ReadReviewSummary(
            "```json\n{\"verdict\":\"ready-for-merge\",\"summary\":\"Configuration reviewed.\"}\n```"));
        Assert.Throws<InvalidOperationException>(() => DevOpsAgent.ReadReviewSummary(
            "{\"verdict\":\"need-fix\",\"summary\":\"The HTTP smoke test is missing.\"}"));
    }

    [Fact]
    public void AutomaticDeploymentRequiresConsentAndDefaultsToManual()
    {
        var project = new ProjectConfig { GitHubUrl = "https://github.com/example/web", DefaultBranch = "main" };
        var target = DeploymentPolicy.Apply(project, new(DeploymentModes.Pages));
        Assert.False(target.AutoDeploy);
        Assert.False(target.AutoBootstrap);
        Assert.False(target.AutoApprove);
        Assert.False(target.PublishUrl);
        Assert.Throws<InvalidOperationException>(() => DeploymentPolicy.Apply(project, new(DeploymentModes.Pages, AutoBootstrap: true)));
        Assert.Throws<InvalidOperationException>(() => DeploymentPolicy.Apply(project, new(DeploymentModes.Pages, AutoApprove: true)));
        var authorized = DeploymentPolicy.Apply(project, new(DeploymentModes.Pages, TargetAuthorized: true, AutoApprove: true));
        Assert.True(authorized.AutoApprove);
        Assert.Throws<InvalidOperationException>(() => DeploymentPolicy.Apply(project, new(DeploymentModes.Compose,
            EnvironmentVariables: new() { ["DB_PASSWORD"] = "secret12345" })));
    }

    [Theory]
    [InlineData("127.0.0.1", false)]
    [InlineData("169.254.169.254", false)]
    [InlineData("::ffff:10.0.0.1", false)]
    [InlineData("::1", false)]
    [InlineData("8.8.8.8", true)]
    public void PagesProbesRefusePrivateNetworkAddresses(string address, bool expected) =>
        Assert.Equal(expected, DeploymentVerifier.IsPublicAddress(IPAddress.Parse(address)));
}
