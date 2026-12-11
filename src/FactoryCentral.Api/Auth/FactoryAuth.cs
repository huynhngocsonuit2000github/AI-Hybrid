using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using FactoryCentral.Domain.System;
using FactoryCentral.Infrastructure.Persistence;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace FactoryCentral.Api.Auth;

public static class AuthSchemes
{
    public const string AdminCookie = CookieAuthenticationDefaults.AuthenticationScheme;
    public const string RunnerApiKey = "RunnerApiKey";
    public const string AdminOnlyPolicy = "AdminOnly";
    public const string AdminOrRunnerKeyPolicy = "AdminOrRunnerKey";
}

public sealed class RunnerApiKeyAuthHandler : AuthenticationHandler<AuthenticationSchemeOptions>
{
    private readonly IConfiguration _config;

    public RunnerApiKeyAuthHandler(
        IOptionsMonitor<AuthenticationSchemeOptions> options,
        ILoggerFactory logger,
        UrlEncoder encoder,
        IConfiguration config) : base(options, logger, encoder)
    {
        _config = config;
    }

    protected override Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        if (!Request.Headers.TryGetValue("X-Runner-Api-Key", out var providedValues))
            return Task.FromResult(AuthenticateResult.NoResult());

        var provided = providedValues.FirstOrDefault()?.Trim() ?? string.Empty;
        if (string.IsNullOrEmpty(provided))
            return Task.FromResult(AuthenticateResult.Fail("Missing X-Runner-Api-Key."));

        var configuredKeys = new[]
        {
            _config["Factory:ApiKey"],
            _config["Runner:ApiKey"],
            _config["RUNNER_API_KEY"]
        }
        .Where(k => !string.IsNullOrWhiteSpace(k))
        .Select(k => k!.Trim())
        .Distinct()
        .ToArray();

        if (configuredKeys.Length == 0)
            return Task.FromResult(AuthenticateResult.Fail("Runner API key is not configured on the server."));

        foreach (var expected in configuredKeys)
        {
            var a = Encoding.UTF8.GetBytes(provided);
            var b = Encoding.UTF8.GetBytes(expected);
            if (a.Length == b.Length && CryptographicOperations.FixedTimeEquals(a, b))
            {
                var identity = new ClaimsIdentity(
                    [
                        new Claim(ClaimTypes.Name, "n8n-runner-client"),
                        new Claim(ClaimTypes.Role, "AutomationClient")
                    ],
                    AuthSchemes.RunnerApiKey);
                var principal = new ClaimsPrincipal(identity);
                return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(principal, AuthSchemes.RunnerApiKey)));
            }
        }

        return Task.FromResult(AuthenticateResult.Fail("Invalid X-Runner-Api-Key."));
    }
}

public sealed class AdminAccountManager
{
    private readonly PasswordHasher<AdminUser> _hasher = new();

    public string HashPassword(AdminUser user, string password) =>
        _hasher.HashPassword(user, password);

    public bool VerifyPassword(AdminUser user, string password) =>
        _hasher.VerifyHashedPassword(user, user.PasswordHash, password) != PasswordVerificationResult.Failed;

    public async Task<int> ExecuteAdminCliAsync(IServiceProvider sp, string[] args)
    {
        if (args.Length < 2)
        {
            Console.Error.WriteLine("Usage: admin <setup|reset> [--username admin] [--password <pw>]");
            return 1;
        }

        var action = args[1].ToLowerInvariant();
        string username = "admin";
        string? password = Environment.GetEnvironmentVariable("FC_ADMIN_PASSWORD") ?? Environment.GetEnvironmentVariable("AWM_ADMIN_PASSWORD");
        for (int i = 2; i < args.Length; i++)
        {
            if (args[i] == "--username" && i + 1 < args.Length) username = args[++i].Trim();
            else if (args[i] == "--password" && i + 1 < args.Length) password = args[++i];
        }

        if (string.IsNullOrWhiteSpace(password) || password.Length < 8)
        {
            Console.Error.WriteLine("Admin password must be at least 8 characters (pass --password or set FC_ADMIN_PASSWORD).");
            return 1;
        }

        await using var scope = sp.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<FactoryCentralDbContext>();
        await db.Database.MigrateAsync();

        var existing = await db.Admins.FirstOrDefaultAsync(a => a.Username == username);
        if (action == "setup")
        {
            if (existing is not null)
            {
                Console.WriteLine($"Admin '{username}' already exists.");
                return 0;
            }
            var admin = new AdminUser { Username = username };
            admin.PasswordHash = HashPassword(admin, password);
            db.Admins.Add(admin);
            await db.SaveChangesAsync();
            Console.WriteLine($"Created admin '{username}'.");
            return 0;
        }
        if (action == "reset")
        {
            if (existing is null)
            {
                existing = new AdminUser { Username = username };
                db.Admins.Add(existing);
            }
            existing.PasswordHash = HashPassword(existing, password);
            await db.SaveChangesAsync();
            Console.WriteLine($"Updated password for admin '{username}'.");
            return 0;
        }

        Console.Error.WriteLine($"Unknown admin subcommand '{action}'.");
        return 1;
    }
}

public static class CsrfHelper
{
    public static bool ValidateForCookieUser(HttpContext ctx, IAntiforgery antiforgery)
    {
        if (ctx.Request.Method is "GET" or "HEAD" or "OPTIONS") return true;
        if (ctx.Request.Headers.ContainsKey("X-Runner-Api-Key")) return true;
        if (ctx.User.Identity?.AuthenticationType != AuthSchemes.AdminCookie) return true;

        var cookieToken = ctx.Request.Cookies["XSRF-TOKEN"];
        var headerToken = ctx.Request.Headers["X-XSRF-TOKEN"].FirstOrDefault();
        if (string.IsNullOrWhiteSpace(cookieToken) || string.IsNullOrWhiteSpace(headerToken))
            return false;

        var a = Encoding.UTF8.GetBytes(cookieToken);
        var b = Encoding.UTF8.GetBytes(headerToken);
        return a.Length == b.Length && CryptographicOperations.FixedTimeEquals(a, b);
    }

    public static void IssueXsrfCookie(HttpContext ctx)
    {
        var token = Convert.ToBase64String(RandomNumberGenerator.GetBytes(24));
        ctx.Response.Cookies.Append("XSRF-TOKEN", token, new CookieOptions
        {
            HttpOnly = false,
            SameSite = SameSiteMode.Lax,
            Secure = ctx.Request.IsHttps,
            Path = "/"
        });
    }
}
