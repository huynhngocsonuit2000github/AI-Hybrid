using System.Text.Json.Serialization;
using FactoryCentral.Api.Auth;
using FactoryCentral.Api.DesignBridge;
using FactoryCentral.Api.Endpoints;
using FactoryCentral.Api.Realtime;
using FactoryCentral.Application.Contracts;
using FactoryCentral.Infrastructure.AiAccounts;
using FactoryCentral.Infrastructure.Connectivity;
using FactoryCentral.Infrastructure.ControlCenter;
using FactoryCentral.Infrastructure.Deployment;
using FactoryCentral.Infrastructure.Docker;
using FactoryCentral.Infrastructure.Execution;
using FactoryCentral.Infrastructure.Git;
using FactoryCentral.Infrastructure.GitHub;
using FactoryCentral.Infrastructure.Jira;
using FactoryCentral.Infrastructure.Monitoring;
using FactoryCentral.Infrastructure.Onboarding;
using FactoryCentral.Infrastructure.Persistence;
using FactoryCentral.Infrastructure.Providers;
using FactoryCentral.Infrastructure.Requirements;
using FactoryCentral.Infrastructure.Security;
using FactoryCentral.Infrastructure.Templates;
using FactoryCentral.Infrastructure.Workers;
using FactoryCentral.Infrastructure.Workspace;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;

var builder = WebApplication.CreateBuilder(args);

static (string DataDir, string DbPath, string KeysDir) ResolvePaths(IConfiguration config)
{
    var dataDir = config["Factory:DataDir"]
        ?? config["Manager:DataDir"]
        ?? Path.Combine(AppContext.BaseDirectory, "data");
    Directory.CreateDirectory(dataDir);

    var dbPath = config["Factory:DbPath"] ?? Path.Combine(dataDir, "factory-central.db");
    var dbParent = Path.GetDirectoryName(Path.GetFullPath(dbPath));
    if (!string.IsNullOrEmpty(dbParent)) Directory.CreateDirectory(dbParent);

    var keysDir = config["Factory:KeysDir"] ?? Path.Combine(dataDir, "keys");
    Directory.CreateDirectory(keysDir);
    return (dataDir, dbPath, keysDir);
}

builder.Services.ConfigureHttpJsonOptions(opts =>
{
    opts.SerializerOptions.PropertyNamingPolicy = System.Text.Json.JsonNamingPolicy.CamelCase;
    opts.SerializerOptions.Converters.Add(new JsonStringEnumConverter());
});

builder.Services.AddDataProtection()
    .SetApplicationName("FactoryCentral");
builder.Services.AddSingleton<Microsoft.Extensions.Options.IConfigureOptions<Microsoft.AspNetCore.DataProtection.KeyManagement.KeyManagementOptions>>(sp =>
    new Microsoft.Extensions.Options.ConfigureOptions<Microsoft.AspNetCore.DataProtection.KeyManagement.KeyManagementOptions>(opts =>
    {
        var (_, _, keysDir) = ResolvePaths(sp.GetRequiredService<IConfiguration>());
        opts.XmlRepository = new Microsoft.AspNetCore.DataProtection.Repositories.FileSystemXmlRepository(
            new DirectoryInfo(keysDir),
            sp.GetRequiredService<ILoggerFactory>());
    }));

builder.Services.AddAntiforgery();

builder.Services.AddDbContextFactory<FactoryCentralDbContext>((sp, options) =>
{
    var (_, dbPath, _) = ResolvePaths(sp.GetRequiredService<IConfiguration>());
    options.UseSqlite($"Data Source={dbPath};Cache=Shared");
});
builder.Services.AddScoped(sp =>
    sp.GetRequiredService<IDbContextFactory<FactoryCentralDbContext>>().CreateDbContext());

// Authentication & Authorization
builder.Services.AddAuthentication(AuthSchemes.AdminCookie)
    .AddCookie(AuthSchemes.AdminCookie, opts =>
    {
        opts.Cookie.Name = ".FC.Session";
        opts.Cookie.HttpOnly = true;
        opts.Cookie.SameSite = SameSiteMode.Lax;
        opts.Events.OnRedirectToLogin = ctx =>
        {
            ctx.Response.StatusCode = 401;
            return Task.CompletedTask;
        };
        opts.Events.OnRedirectToAccessDenied = ctx =>
        {
            ctx.Response.StatusCode = 403;
            return Task.CompletedTask;
        };
    })
    .AddScheme<AuthenticationSchemeOptions, RunnerApiKeyAuthHandler>(AuthSchemes.RunnerApiKey, _ => { });

builder.Services.AddAuthorizationBuilder()
    .AddPolicy(AuthSchemes.AdminOnlyPolicy, policy =>
        policy.AddAuthenticationSchemes(AuthSchemes.AdminCookie).RequireAuthenticatedUser())
    .AddPolicy(AuthSchemes.AdminOrRunnerKeyPolicy, policy =>
        policy.AddAuthenticationSchemes(AuthSchemes.AdminCookie, AuthSchemes.RunnerApiKey).RequireAuthenticatedUser());

builder.Services.AddSignalR();
builder.Services.AddSingleton<AdminAccountManager>();
builder.Services.AddSingleton<IRealtimeNotifier, SignalRRealtimeNotifier>();
builder.Services.AddSingleton<FactoryVaultRegistry>();
builder.Services.AddSingleton<DesignUploadService>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<DesignUploadService>());
var dockerEndpoint = builder.Configuration["Manager:DockerSocket"]
    ?? builder.Configuration["DOCKER_HOST"]
    ?? (OperatingSystem.IsWindows() ? "npipe://./pipe/docker_engine" : "unix:///var/run/docker.sock");
var runnerWorkerId = builder.Configuration["Manager:RunnerAgy:WorkerId"] ?? "*";
var runnerProfilePath = builder.Configuration["Manager:RunnerAgy:SandboxProfile"];
string? runnerSandboxProfile = null;
if (!string.IsNullOrWhiteSpace(runnerProfilePath))
{
    var resolvedProfile = Path.IsPathRooted(runnerProfilePath)
        ? runnerProfilePath
        : new[]
        {
            Path.Combine(builder.Environment.ContentRootPath, runnerProfilePath),
            Path.Combine(AppContext.BaseDirectory, runnerProfilePath)
        }.FirstOrDefault(File.Exists);
    if (!string.IsNullOrWhiteSpace(resolvedProfile) && File.Exists(resolvedProfile))
        runnerSandboxProfile = File.ReadAllText(resolvedProfile);
}
var runnerSandboxImage = builder.Configuration["Manager:RunnerAgy:Image"];
builder.Services.AddSingleton(_ => new EngineClient(dockerEndpoint, runnerWorkerId, runnerSandboxProfile, runnerSandboxImage));
builder.Services.AddSingleton<ActiveTerminalTracker>();
builder.Services.AddSingleton<ManagedSshKeyService>();
builder.Services.AddSingleton<FactoryCentral.Domain.Workers.IWorkerProvider, AgyProvider>();
builder.Services.AddSingleton<FactoryCentral.Domain.Workers.IWorkerProvider, CodexProvider>();
builder.Services.AddSingleton<ProviderRegistry>();
builder.Services.AddSingleton<WorkerSshClient>();
builder.Services.AddSingleton<GitHubClientService>();
builder.Services.AddSingleton<RepositoryGitService>();
builder.Services.AddHttpClient<JiraRestClient>();

// Scoped Manager Services
builder.Services.AddScoped<WorkerClaimStore>();
builder.Services.AddScoped<WorkerTemplateService>();
builder.Services.AddScoped<WorkerLifecycleService>();
builder.Services.AddScoped<WorkerConnectionService>();
builder.Services.AddScoped<WorkspaceService>();

// Singleton Orchestration, Scheduler, AI Accounts & Requirements
builder.Services.AddSingleton<ControlCenterStore>();
builder.Services.AddSingleton<ExecutionPool>();
builder.Services.AddSingleton<AgentPolicyService>();
builder.Services.AddSingleton<AgentRunnerService>();
builder.Services.AddSingleton<VisualTargetResolver>();
builder.Services.AddSingleton<QualityGateEvaluatorService>();
builder.Services.AddSingleton<VisualQaService>();
builder.Services.AddSingleton<WorkerAiProbeService>();
builder.Services.AddSingleton<SmartScheduler>();
builder.Services.AddSingleton<WorkerDesignStagingService>();
builder.Services.AddSingleton<AiAccountService>();
builder.Services.AddSingleton<JiraProvisionerService>();
builder.Services.AddSingleton<ProjectOnboardingService>();
builder.Services.AddSingleton<JiraSyncBackService>();
builder.Services.AddSingleton<FactoryCentral.Infrastructure.Knowledge.IKnowledgeAnalyzer, FactoryCentral.Infrastructure.Knowledge.WorkerKnowledgeAnalyzer>();
builder.Services.AddSingleton<FactoryCentral.Infrastructure.Knowledge.KnowledgeFeedbackService>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<FactoryCentral.Infrastructure.Knowledge.KnowledgeFeedbackService>());

builder.Services.AddSingleton<StatsCollector>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<StatsCollector>());

builder.Services.AddSingleton<ExecutionOrchestratorService>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<ExecutionOrchestratorService>());

builder.Services.AddSingleton<RequirementSyncService>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<RequirementSyncService>());

builder.Services.AddSingleton<JiraTaskPollingService>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<JiraTaskPollingService>());

builder.Services.AddSingleton<PrLifecycleAutomationService>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<PrLifecycleAutomationService>());

builder.Services.AddSingleton<DeploymentWorkspace>();
builder.Services.AddSingleton<DeploymentVerifier>();
builder.Services.AddSingleton<IDeploymentAgent, DevOpsAgent>();
builder.Services.AddSingleton<DockerDeploymentEngine>();
builder.Services.AddSingleton<PagesDeploymentEngine>();
builder.Services.AddSingleton<DeploymentKnowledgePublisher>();
builder.Services.AddSingleton<DeploymentManager>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<DeploymentManager>());

var enableDockerReconciler = builder.Configuration.GetValue("Factory:EnableDockerReconciler", true);
if (enableDockerReconciler)
{
    builder.Services.AddHostedService<WorkerReconciler>();
}

var app = builder.Build();

// Handle administrative CLI subcommands cleanly without starting HTTP listeners
if (args.Length > 0 && string.Equals(args[0], "admin", StringComparison.OrdinalIgnoreCase))
{
    var mgr = app.Services.GetRequiredService<AdminAccountManager>();
    Environment.ExitCode = await mgr.ExecuteAdminCliAsync(app.Services, args);
    return;
}

if (args.Length > 0 && string.Equals(args[0], "migrate", StringComparison.OrdinalIgnoreCase))
{
    var (_, dbPath, keysDir) = ResolvePaths(app.Configuration);
    string? managerDb = null, runnerDb = null, sourceKeys = null, reportOut = null;
    string targetDb = dbPath, targetKeys = keysDir;
    bool dryRun = false;
    for (int i = 1; i < args.Length; i++)
    {
        if (args[i] == "--manager-db" && i + 1 < args.Length) managerDb = args[++i];
        else if (args[i] == "--runner-db" && i + 1 < args.Length) runnerDb = args[++i];
        else if (args[i] == "--target-db" && i + 1 < args.Length) targetDb = args[++i];
        else if (args[i] == "--keys-dir" && i + 1 < args.Length) sourceKeys = args[++i];
        else if (args[i] == "--target-keys-dir" && i + 1 < args.Length) targetKeys = args[++i];
        else if (args[i] == "--report-out" && i + 1 < args.Length) reportOut = args[++i];
        else if (args[i] == "--dry-run") dryRun = true;
    }

    var migrator = new FactoryCentral.Infrastructure.DataMigration.V1DatabaseMigrator();
    var report = await migrator.MigrateAsync(new FactoryCentral.Infrastructure.DataMigration.MigrationOptions(
        managerDb, runnerDb, targetDb, sourceKeys, targetKeys, dryRun));
    var json = System.Text.Json.JsonSerializer.Serialize(report, new System.Text.Json.JsonSerializerOptions { WriteIndented = true });
    if (!string.IsNullOrWhiteSpace(reportOut))
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(reportOut))!);
        await File.WriteAllTextAsync(reportOut, json);
    }
    Console.WriteLine(json);
    Environment.ExitCode = report.Success ? 0 : 1;
    return;
}

if (args.Length > 0 && string.Equals(args[0], "healthcheck", StringComparison.OrdinalIgnoreCase))
{
    await using var scope = app.Services.CreateAsyncScope();
    var db = scope.ServiceProvider.GetRequiredService<FactoryCentralDbContext>();
    var ok = await db.Database.CanConnectAsync();
    Environment.ExitCode = ok ? 0 : 1;
    return;
}

if (args.Length > 0 && string.Equals(args[0], "upgrade-db", StringComparison.OrdinalIgnoreCase))
{
    await using var scope = app.Services.CreateAsyncScope();
    var db = scope.ServiceProvider.GetRequiredService<FactoryCentralDbContext>();
    var repairedColumns = await FactoryCentralDatabaseUpgrade.ApplyAsync(db);
    Console.WriteLine($"Database upgrade complete. Added {repairedColumns} missing deployment columns.");
    return;
}

if (args.Length >= 3 && string.Equals(args[0], "atlas-pr", StringComparison.OrdinalIgnoreCase))
{
    await using (var scope = app.Services.CreateAsyncScope())
    {
        var db = scope.ServiceProvider.GetRequiredService<FactoryCentralDbContext>();
        await db.Database.MigrateAsync();
    }
    var kb = app.Services.GetRequiredService<FactoryCentral.Infrastructure.Knowledge.KnowledgeFeedbackService>();
    var res = await kb.PublishRepositoryFilesPrAsync(args[1], args[2..], "feat(atlas): proposal lifecycle, knowledge sync status & jira-sync v1.2");
    Console.WriteLine(System.Text.Json.JsonSerializer.Serialize(res));
    Environment.ExitCode = res.Success ? 0 : 1;
    return;
}

// Initialize & migrate database on startup
{
    await using var scope = app.Services.CreateAsyncScope();
    var db = scope.ServiceProvider.GetRequiredService<FactoryCentralDbContext>();
    var repairedColumns = await FactoryCentralDatabaseUpgrade.ApplyAsync(db);
    if (repairedColumns > 0)
        app.Logger.LogInformation("Added {ColumnCount} missing deployment columns during database upgrade.", repairedColumns);
    await db.Database.ExecuteSqlRawAsync("PRAGMA journal_mode=WAL; PRAGMA synchronous=NORMAL;");

    var templates = scope.ServiceProvider.GetRequiredService<WorkerTemplateService>();
    var defaultImg = app.Configuration["Manager:WorkerImage"] ?? "local/awm-worker:v1";
    await templates.SeedDefaultsAsync(defaultImg);

    var visualTargets = scope.ServiceProvider.GetRequiredService<FactoryCentral.Infrastructure.Execution.VisualTargetResolver>();
    var existingReqs = await db.IncomingRequirements.AsNoTracking().ToListAsync();
    foreach (var existingReq in existingReqs)
    {
        try
        {
            await visualTargets.EnsureDesignArtifactForRequirementAsync(existingReq);
        }
        catch (Exception ex)
        {
            app.Logger.LogWarning(ex, "Could not backfill design artifact for {RequirementId} v{Version}",
                existingReq.RequirementId, existingReq.Version);
        }
    }
}

app.UseWebSockets();
app.UseDefaultFiles();
app.UseStaticFiles();

app.UseAuthentication();
app.UseAuthorization();

// Enforce CSRF check on cookie-authenticated mutations
app.Use(async (ctx, next) =>
{
    var path = ctx.Request.Path.Value ?? "";
    if (!path.StartsWith("/api/v1/session/login", StringComparison.OrdinalIgnoreCase) &&
        !path.StartsWith("/api/v1/session/setup", StringComparison.OrdinalIgnoreCase))
    {
        var af = ctx.RequestServices.GetRequiredService<Microsoft.AspNetCore.Antiforgery.IAntiforgery>();
        if (!CsrfHelper.ValidateForCookieUser(ctx, af))
        {
            ctx.Response.StatusCode = 403;
            await ctx.Response.WriteAsJsonAsync(new { error = "CSRF validation failed." });
            return;
        }
    }
    await next();
});

app.MapSessionAndSystemEndpoints();
app.MapWorkerManagerEndpoints();
app.MapControlCenterEndpoints();
app.MapRequirementSyncEndpoints();
app.MapDesignUploadEndpoints();
app.MapOnboardingEndpoints();
app.MapKnowledgeSyncEndpoints();
app.MapDeploymentEndpoints();
app.MapHub<FactoryHub>("/hubs/factory");
app.MapFallbackToFile("index.html");

app.Run();

public partial class Program;
