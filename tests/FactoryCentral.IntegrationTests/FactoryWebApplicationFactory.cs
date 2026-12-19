using System.Net;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace FactoryCentral.IntegrationTests;

public sealed class FactoryWebApplicationFactory : WebApplicationFactory<Program>, IDisposable
{
    public string TempDir { get; } = Path.Combine(Path.GetTempPath(), $"fc-int-{Guid.NewGuid():N}");
    public string ApiKey => "integration-test-runner-key-123456";
    public MockJiraHandler JiraMock { get; } = new();
    public MockJiraHandler GitHubMock { get; } = new();

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        Directory.CreateDirectory(TempDir);
        var dbPath = Path.Combine(TempDir, "factory-central.db");
        var keysDir = Path.Combine(TempDir, "keys");

        builder.UseEnvironment("Development");
        builder.ConfigureAppConfiguration((_, cfg) =>
        {
            cfg.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Factory:DataDir"] = TempDir,
                ["Factory:DbPath"] = dbPath,
                ["Factory:KeysDir"] = keysDir,
                ["Factory:ApiKey"] = ApiKey,
                ["Factory:EnableDockerReconciler"] = "false",
                ["Factory:Agents:CodexEnabled"] = "true",
                ["Factory:JiraBaseUrl"] = "https://mock-jira.example.com",
                ["Factory:JiraEmail"] = "bot@example.com",
                ["Factory:JiraApiToken"] = "mock-jira-token-not-real"
            });
        });

        builder.ConfigureServices(services =>
        {
            services.AddHttpClient<FactoryCentral.Infrastructure.Jira.JiraRestClient>()
                .ConfigurePrimaryHttpMessageHandler(() => JiraMock);
            services.AddSingleton(sp => new FactoryCentral.Infrastructure.GitHub.GitHubClientService(
                sp.GetRequiredService<FactoryCentral.Infrastructure.Connectivity.WorkerSshClient>(),
                GitHubMock));
        });
    }

    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        if (disposing && Directory.Exists(TempDir))
        {
            try { Directory.Delete(TempDir, recursive: true); } catch { }
        }
    }
}

public sealed class MockJiraHandler : HttpMessageHandler
{
    public Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>>? CustomResponder { get; set; }
    public List<(HttpMethod Method, string Path, string Body)> RecordedRequests { get; } = [];

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var body = request.Content is null ? "" : await request.Content.ReadAsStringAsync(cancellationToken);
        RecordedRequests.Add((request.Method, request.RequestUri?.PathAndQuery ?? "", body));

        if (CustomResponder is not null)
            return await CustomResponder(request, cancellationToken);

        return new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("{}")
        };
    }
}
