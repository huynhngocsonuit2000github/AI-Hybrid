using System.Text;
using FactoryCentral.Infrastructure.Git;
using Xunit;

namespace FactoryCentral.UnitTests;

public class RepositoryGitServiceTests
{
    [Fact]
    public void ExtractFailureExcerpt_PreservesKarmaFailureDetailsPastTrailingProgressAndAnsi()
    {
        var sb = new StringBuilder();
        sb.AppendLine("Build succeeded.");
        sb.AppendLine("    0 Warning(s)");
        sb.AppendLine("    0 Error(s)");
        sb.AppendLine("Passed!  - Failed:     0, Passed:   202, Skipped:     0, Total:   202");
        sb.AppendLine("> ng test --watch=false --browsers=ChromeHeadless");
        sb.AppendLine("Karma v6.4.4 server started at http://localhost:9876/");
        for (var i = 0; i <= 142; i++)
            sb.AppendLine($"\x1b[1A\x1b[2KChrome Headless 160.0.0.0 (Linux 0.0.0): Executed {i} of 153 SUCCESS (0 secs / 0.5 secs)");

        sb.AppendLine("Chrome Headless 160.0.0.0 (Linux 0.0.0) AppComponent redirects unauthenticated root navigation to /login FAILED");
        sb.AppendLine("\tExpected '/login?returnUrl=%2Ftodos' to be '/login'.");
        sb.AppendLine("\t    at UserContext.<anonymous> (src/app/app.component.spec.ts:84:29)");

        for (var i = 144; i <= 153; i++)
            sb.AppendLine($"\x1b[1A\x1b[2KChrome Headless 160.0.0.0 (Linux 0.0.0): Executed {i} of 153 (1 FAILED) (0 secs / 1.0{i % 10} secs)");
        sb.AppendLine("TOTAL: 1 FAILED, 152 SUCCESS");

        var stderr = "- Generating browser application bundles (phase: setup)...\n✔ Browser application bundle generation complete.";

        var excerpt = RepositoryGitService.ExtractFailureExcerpt(sb.ToString(), stderr, "fallback", 1500);

        Assert.Contains("AppComponent redirects unauthenticated root navigation to /login FAILED", excerpt);
        Assert.Contains("Expected '/login?returnUrl=%2Ftodos' to be '/login'.", excerpt);
        Assert.Contains("src/app/app.component.spec.ts:84:29", excerpt);
        Assert.DoesNotContain("\x1b[", excerpt);
        Assert.DoesNotContain("0 Error(s)", excerpt);
    }

    [Fact]
    public void ExtractFailureExcerpt_ReturnsFallbackWhenBothStreamsEmpty()
    {
        var excerpt = RepositoryGitService.ExtractFailureExcerpt("  ", null, "Process exited with code 1");
        Assert.Equal("Process exited with code 1", excerpt);
    }

    [Fact]
    public void ExtractFailureExcerpt_CapturesXUnitErrorMessageAndSqliteException()
    {
        var stdout = string.Join("\n",
            Enumerable.Range(1, 25).Select(i => $"[xUnit.net 00:00:01.{i:D2}]     TodoApp.Api.Tests.Test{i} [FAIL]")) +
            "\n  Failed TodoApp.Api.Tests.Test1 [15 ms]\n" +
            "  Error Message:\n" +
            "   Microsoft.Data.Sqlite.SqliteException : SQLite Error 1: 'table \"Projects\" already exists'.\n" +
            "  Stack Trace:\n" +
            "     at Microsoft.Data.Sqlite.SqliteException.ThrowExceptionForRC(Int32 rc, sqlite3 db)\n";

        var excerpt = RepositoryGitService.ExtractFailureExcerpt(stdout, null, "fallback", 1500);

        Assert.Contains("Error Message:", excerpt);
        Assert.Contains("table \"Projects\" already exists", excerpt);
    }

    [Theory]
    [InlineData("legacy-peer-deps=true\n", true)]
    [InlineData("legacy-peer-deps=true\naudit=false\nfund=false\nregistry=https://registry.npmjs.org/\n", true)]
    [InlineData("//registry.npmjs.org/:_authToken=npm_secret_token_123456\n", false)]
    [InlineData("_auth=dXNlcjpwYXNz\n", false)]
    [InlineData("registry=http://insecure.registry.local/\n", false)]
    [InlineData("registry=https://evil.example.com/\n", false)]
    [InlineData("script-shell=/bin/sh\n", false)]
    [InlineData("legacy-peer-deps=true\n//npm.pkg.github.com/:_authToken=${NODE_AUTH_TOKEN}\n", false)]
    [InlineData("# ghp_1234567890abcdefghij\nlegacy-peer-deps=true\n", false)]
    public void ValidateProjectNpmrc_AllowsSafeConfig_AndBlocksAuthOrSecrets(string content, bool expectedSafe)
    {
        var (isSafe, _) = RepositoryGitService.ValidateProjectNpmrc(content);
        Assert.Equal(expectedSafe, isSafe);
    }
}
