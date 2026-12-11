using System.Text.Json;
using FactoryCentral.Domain.Requirements;
using FactoryCentral.Infrastructure.DataMigration;
using FactoryCentral.Infrastructure.GitHub;
using FactoryCentral.Infrastructure.Persistence;
using FactoryCentral.Infrastructure.Requirements;
using Microsoft.EntityFrameworkCore;

namespace FactoryCentral.UnitTests;

public class RequirementContractValidationTests
{
    private static readonly string ValidExampleJson = File.ReadAllText(@"D:\AI-Hybrid\contracts\requirement.approved.example.json");

    private static string BuildAndHash(Action<Dictionary<string, object?>> mutate)
    {
        var dict = JsonSerializer.Deserialize<Dictionary<string, object?>>(ValidExampleJson)!;
        mutate(dict);
        var jsonWithoutRehash = JsonSerializer.Serialize(dict);
        dict["payloadHash"] = CanonicalJsonHasher.ComputePayloadHash(jsonWithoutRehash);
        return JsonSerializer.Serialize(dict);
    }

    [Fact]
    public void ValidApprovedExample_PassesCSharpValidator_AndMatchesCanonicalHash()
    {
        var outcome = ApprovedRequirementValidator.ValidatePayload(ValidExampleJson);
        Assert.True(outcome.IsValid, string.Join("; ", outcome.Errors));
        Assert.NotNull(outcome.Parsed);
        Assert.Equal("REQ-8f4d2c10-4b21-4e7a-9c31-0f45e1a2b3c4", outcome.Parsed!.RequirementId);
        Assert.Equal(2, outcome.Parsed.Tasks.Length);
        Assert.Equal("ac06901823234c2ff1c62ce484a27ff19350f70fc1c44d06389b18ecd1df4399", outcome.Parsed.PayloadHash);
    }

    [Fact]
    public void DraftOrNullApproval_IsRejected()
    {
        var draftJson = ValidExampleJson.Replace("\"approved\"", "\"draft\"");
        var draftOutcome = ApprovedRequirementValidator.ValidatePayload(draftJson);
        Assert.False(draftOutcome.IsValid);
        Assert.Contains(draftOutcome.Errors, e => e.Contains("approved", StringComparison.OrdinalIgnoreCase));

        using var doc = JsonDocument.Parse(ValidExampleJson);
        var dict = JsonSerializer.Deserialize<Dictionary<string, object?>>(ValidExampleJson)!;
        dict["approval"] = null;
        var nullAppOutcome = ApprovedRequirementValidator.ValidatePayload(JsonSerializer.Serialize(dict));
        Assert.False(nullAppOutcome.IsValid);
    }

    [Fact]
    public void TamperedPayloadHashMismatch_IsRejected()
    {
        var tampered = ValidExampleJson.Replace(
            "Add keyboard shortcut overlay to watch player",
            "Tampered requirement title");
        var outcome = ApprovedRequirementValidator.ValidatePayload(tampered);
        Assert.False(outcome.IsValid);
        Assert.Contains(outcome.Errors, e => e.Contains("integrity check failed", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void DependencyCyclesAndUnknownDependencies_AreRejected()
    {
        using var doc = JsonDocument.Parse(ValidExampleJson);
        var rootDict = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(ValidExampleJson)!;
        var tasks = JsonSerializer.Deserialize<List<Dictionary<string, object?>>>(rootDict["tasks"].GetRawText())!;

        // 2-node cycle: TASK-001 depends on TASK-002 (and TASK-002 already depends on TASK-001)
        tasks[0]["dependsOn"] = new[] { "TASK-002" };
        var cycleJson = BuildAndHash(d => d["tasks"] = tasks);
        var cycleOutcome = ApprovedRequirementValidator.ValidatePayload(cycleJson);
        Assert.False(cycleOutcome.IsValid);
        Assert.Contains(cycleOutcome.Errors, e => e.Contains("cycle", StringComparison.OrdinalIgnoreCase));

        // Unknown dependency
        tasks[0]["dependsOn"] = new[] { "TASK-999" };
        var unknownDepJson = BuildAndHash(d => d["tasks"] = tasks);
        var unknownOutcome = ApprovedRequirementValidator.ValidatePayload(unknownDepJson);
        Assert.False(unknownOutcome.IsValid);
        Assert.Contains(unknownOutcome.Errors, e => e.Contains("unknown task", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void PublicationProvenance_FailsClosed_OnUnauthenticatedOrUnauthorizedPublisher()
    {
        var cfg = new RequirementSourceConfig
        {
            RepoOwner = "huynhngocsonuit2000github",
            RepoName = "application-factory-knowledge",
            Branch = "main",
            AuthorizedPublishersJson = "[\"huynhngocsonuit2000github\"]",
            RequireCommitSignature = true
        };
        var parsed = ApprovedRequirementValidator.ValidatePayload(ValidExampleJson).Parsed!;

        // Spoofed git commit author email without GitHub login -> must reject
        var spoofed = new GitHubCommitProvenance(true, new string('a', 40), null, null,
            "huynhngocsonuit2000github", "spoof@example.com", false, "unsigned", null, null);
        var (ok1, detail1) = ApprovedRequirementValidator.VerifyPublicationProvenance(
            cfg, cfg.RepoOwner, cfg.RepoName, cfg.Branch, spoofed, parsed.Approval);
        Assert.False(ok1);
        Assert.Contains("Fail-closed", detail1);

        // Unauthorized publisher login -> must reject
        var otherActor = new GitHubCommitProvenance(true, new string('a', 40), "random-fork-user", "random-fork-user",
            "Random", "r@example.com", true, "valid", null, null);
        var (ok2, detail2) = ApprovedRequirementValidator.VerifyPublicationProvenance(
            cfg, cfg.RepoOwner, cfg.RepoName, cfg.Branch, otherActor, parsed.Approval);
        Assert.False(ok2);
        Assert.Contains("not in the authorized publishers allowlist", detail2);

        // Unsigned commit when signature required -> must reject
        var unsignedAuthorized = new GitHubCommitProvenance(true, new string('a', 40), "huynhngocsonuit2000github", "web-flow",
            "Owner", "o@example.com", false, "unsigned", null, null);
        var (ok3, detail3) = ApprovedRequirementValidator.VerifyPublicationProvenance(
            cfg, cfg.RepoOwner, cfg.RepoName, cfg.Branch, unsignedAuthorized, parsed.Approval);
        Assert.False(ok3);
        Assert.Contains("signature verification required", detail3, StringComparison.OrdinalIgnoreCase);

        // Signed + allowlisted -> passes
        var verified = unsignedAuthorized with { SignatureVerified = true, SignatureReason = "valid" };
        var (ok4, _) = ApprovedRequirementValidator.VerifyPublicationProvenance(
            cfg, cfg.RepoOwner, cfg.RepoName, cfg.Branch, verified, parsed.Approval);
        Assert.True(ok4);
    }

    [Fact]
    public async Task PolicyValidation_BlocksCrossVersionMutationAndMissingMapping()
    {
        var dbPath = Path.Combine(Path.GetTempPath(), $"fc-unit-{Guid.NewGuid():N}.db");
        try
        {
            var opts = new DbContextOptionsBuilder<FactoryCentralDbContext>().UseSqlite($"Data Source={dbPath}").Options;
            await using var db = new FactoryCentralDbContext(opts);
            await db.Database.EnsureCreatedAsync();

            var parsed = ApprovedRequirementValidator.ValidatePayload(ValidExampleJson).Parsed!;
            var path = $"requirements/approved/{parsed.ProjectId}/{parsed.RequirementId}/v0001.json";

            // Without Jira mapping -> invalid
            var noMap = await ApprovedRequirementValidator.ValidatePolicyAgainstDatabaseAsync(db, parsed, path, default);
            Assert.False(noMap.IsValid);

            // Add Jira mapping -> valid
            db.RequirementJiraMappings.Add(new RequirementJiraMapping
            {
                ProjectId = parsed.ProjectId,
                JiraProjectKey = "HWT",
                IsActive = true
            });
            await db.SaveChangesAsync();

            var validRes = await ApprovedRequirementValidator.ValidatePolicyAgainstDatabaseAsync(db, parsed, path, default);
            Assert.True(validRes.IsValid);

            // Already recorded Completed -> detected as duplicate
            db.IncomingRequirements.Add(new IncomingRequirement
            {
                RequirementId = parsed.RequirementId,
                Version = 1,
                ProjectId = parsed.ProjectId,
                PayloadHash = parsed.PayloadHash,
                ProcessingState = RequirementProcessingState.Completed
            });
            await db.SaveChangesAsync();

            var dupRes = await ApprovedRequirementValidator.ValidatePolicyAgainstDatabaseAsync(db, parsed, path, default);
            Assert.True(dupRes.IsDuplicate);

            // Tampered payload hash for existing v1 -> immutable violation
            var modifiedSameVersion = parsed with { PayloadHash = new string('b', 64) };
            var mutRes = await ApprovedRequirementValidator.ValidatePolicyAgainstDatabaseAsync(db, modifiedSameVersion, path, default);
            Assert.False(mutRes.IsValid);
            Assert.True(mutRes.IsStaleOrSuperseded);
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            if (File.Exists(dbPath)) File.Delete(dbPath);
        }
    }
}
