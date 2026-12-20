using System.Net;
using System.Text;
using System.Text.Json;
using FactoryCentral.Domain.Requirements;
using FactoryCentral.Infrastructure.GitHub;
using FactoryCentral.Infrastructure.Jira;
using FactoryCentral.Infrastructure.Persistence;
using FactoryCentral.Infrastructure.Requirements;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;

namespace FactoryCentral.UnitTests;

public class RequirementContractValidationTests
{
    private static readonly string OfficialSampleJson = File.ReadAllText(Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "contracts", "requirement.approved.example.json")));
    private static readonly byte[] RealEntertainmentBytes = File.ReadAllBytes(Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "tests", "Fixtures", "entertainment-req-v1.json")));
    private static readonly string RealEntertainmentJson = Encoding.UTF8.GetString(RealEntertainmentBytes);

    private static string Reapprove(Dictionary<string, object?> dict)
    {
        var jsonWithoutRehash = JsonSerializer.Serialize(dict);
        var hash = CanonicalJsonHasher.ComputePayloadHash(jsonWithoutRehash);
        dict["payloadHash"] = hash;
        var idStr = dict["id"] is JsonElement idEl ? idEl.GetString()! : dict["id"]!.ToString()!;
        var verInt = dict["version"] is JsonElement vEl ? vEl.GetInt32() : Convert.ToInt32(dict["version"]);
        dict["approval"] = new Dictionary<string, object?>
        {
            ["method"] = "chatgpt-explicit",
            ["approvedAt"] = "2026-12-11T15:48:06Z",
            ["statement"] = CanonicalJsonHasher.BuildApprovalStatement(idStr, verInt, hash),
            ["approvedPayloadHash"] = hash
        };
        return JsonSerializer.Serialize(dict);
    }

    private static string BuildAndHash(Action<Dictionary<string, object?>> mutate)
    {
        var dict = JsonSerializer.Deserialize<Dictionary<string, object?>>(RealEntertainmentJson)!;
        mutate(dict);
        return Reapprove(dict);
    }

    [Fact]
    public void OfficialGoldenHash_AndRealEntertainmentFixture_MatchCanonicalSha256()
    {
        // Golden hash check from application-factory-knowledge REQUIREMENT_CONTRACT.md
        Assert.Equal("b3f6d4ebf04c8a4f2141b7e62a538ceec89525880f70d0097a11546f187ec719",
            CanonicalJsonHasher.ComputePayloadHash(OfficialSampleJson));

        // Reserved synthetic example ID MUST be rejected by Handler validator
        var sampleOutcome = ApprovedRequirementValidator.ValidatePayload(OfficialSampleJson);
        Assert.False(sampleOutcome.IsValid);
        Assert.Contains(sampleOutcome.Errors, e => e.Contains("Reserved synthetic sample ID", StringComparison.OrdinalIgnoreCase));

        // Real Entertainment v0001.json raw bytes MUST pass strict canonical byte + SHA-256 + DAG validation
        var outcome = ApprovedRequirementValidator.ValidatePayloadBytes(RealEntertainmentBytes);
        Assert.True(outcome.IsValid, string.Join("; ", outcome.Errors));
        Assert.NotNull(outcome.Parsed);
        Assert.Equal("REQ-8cc6f4a5-ab6e-430e-9535-22a4aef712fb", outcome.Parsed!.RequirementId);
        Assert.Equal("b031730e6c3afdeb9cfe663a11319b9e3d27b2f7b3c9d4685dd71bc65bad764c", outcome.Parsed.PayloadHash);
        Assert.Equal(3, outcome.Parsed.Tasks.Length);
        Assert.Equal(["TASK-001", "TASK-002", "TASK-003"], outcome.Parsed.Tasks.Select(t => t.Id).ToArray());
    }

    [Fact]
    public void NonCanonicalBytes_Bom_Crlf_DraftOrNullApproval_AreRejected()
    {
        var withBom = new byte[] { 0xEF, 0xBB, 0xBF }.Concat(RealEntertainmentBytes).ToArray();
        Assert.False(ApprovedRequirementValidator.ValidatePayloadBytes(withBom).IsValid);

        var withCrlf = Encoding.UTF8.GetBytes(RealEntertainmentJson.Replace("\n", "\r\n"));
        Assert.False(ApprovedRequirementValidator.ValidatePayloadBytes(withCrlf).IsValid);

        var draftJson = RealEntertainmentJson.Replace("\"status\":\"approved\"", "\"status\":\"draft\"");
        var draftOutcome = ApprovedRequirementValidator.ValidatePayload(draftJson);
        Assert.False(draftOutcome.IsValid);
        Assert.Contains(draftOutcome.Errors, e => e.Contains("approved", StringComparison.OrdinalIgnoreCase));

        var dict = JsonSerializer.Deserialize<Dictionary<string, object?>>(RealEntertainmentJson)!;
        dict["approval"] = null;
        Assert.False(ApprovedRequirementValidator.ValidatePayload(JsonSerializer.Serialize(dict)).IsValid);
    }

    [Fact]
    public void TamperedPayloadHashMismatch_IsRejected()
    {
        var tampered = RealEntertainmentJson.Replace(
            "Google Login & Authentication",
            "Tampered feature title");
        var outcome = ApprovedRequirementValidator.ValidatePayload(tampered);
        Assert.False(outcome.IsValid);
        Assert.Contains(outcome.Errors, e => e.Contains("integrity check failed", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void DependencyCyclesAndUnknownDependencies_AreRejected()
    {
        var rootDict = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(RealEntertainmentJson)!;
        var tasks = JsonSerializer.Deserialize<List<Dictionary<string, object?>>>(rootDict["tasks"].GetRawText())!;

        // Cycle: TASK-001 depends on TASK-002 (which already depends on TASK-001)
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
    public void PublicationProvenance_EnforcesMergedPr_RepoId_ActorId_AndRejectsForkOrDirectPush()
    {
        var cfg = new RequirementSourceConfig
        {
            RepoOwner = "huynhngocsonuit2000github",
            RepoName = "application-factory-knowledge",
            ExpectedRepositoryId = 1488766833,
            Branch = "main",
            AuthorizedPublishersJson = "[\"huynhngocsonuit2000github\"]",
            AuthorizedActorIdsJson = "[120291698]",
            RequireMergedPrProvenance = true,
            RequireCommitSignature = false
        };
        var parsed = ApprovedRequirementValidator.ValidatePayloadBytes(RealEntertainmentBytes).Parsed!;

        var validPr2 = new GitHubCommitProvenance(
            Found: true,
            Sha: "66cdeb83ccd7cbc2fa450662f26afb66aeb2d7eb",
            AuthorLogin: "huynhngocsonuit2000github",
            CommitterLogin: "web-flow",
            CommitAuthorName: "Son Huynh",
            CommitAuthorEmail: "hidden@users.noreply.github.com",
            SignatureVerified: false,
            SignatureReason: "unsigned",
            HtmlUrl: null,
            CommittedAt: "2026-12-11T15:50:00Z",
            RepositoryId: 1488766833,
            AuthorId: 120291698,
            PullRequestNumber: 2,
            PullRequestMerged: true,
            PullRequestBaseRef: "main",
            PullRequestBaseRepoId: 1488766833,
            PullRequestHeadRepoId: 1488766833,
            PullRequestUserId: 120291698,
            PullRequestUserLogin: "huynhngocsonuit2000github",
            MergedById: 120291698,
            MergedByLogin: "huynhngocsonuit2000github",
            MergeCommitSha: "66cdeb83ccd7cbc2fa450662f26afb66aeb2d7eb",
            MergeCommitParentCount: 1,
            FileBlobSha: "blob123",
            PullRequestChangedFileCount: 1,
            PullRequestFileStatus: "added",
            FileAbsentInMergeParent: true,
            PullRequestHeadFileBlobSha: "blob123");

        Assert.True(ApprovedRequirementValidator.VerifyPublicationProvenance(cfg, cfg.RepoOwner, cfg.RepoName, cfg.Branch, validPr2, parsed).Trusted);

        // Direct push / missing PR -> rejected
        var directPush = validPr2 with { PullRequestNumber = null, PullRequestMerged = null };
        Assert.False(ApprovedRequirementValidator.VerifyPublicationProvenance(cfg, cfg.RepoOwner, cfg.RepoName, cfg.Branch, directPush, parsed).Trusted);

        // Fork PR -> rejected
        var forkPr = validPr2 with { PullRequestHeadRepoId = 999999 };
        Assert.False(ApprovedRequirementValidator.VerifyPublicationProvenance(cfg, cfg.RepoOwner, cfg.RepoName, cfg.Branch, forkPr, parsed).Trusted);

        // Wrong numeric actor ID even if string login looks right -> rejected
        var spoofedActor = validPr2 with { MergedById = 777777 };
        Assert.False(ApprovedRequirementValidator.VerifyPublicationProvenance(cfg, cfg.RepoOwner, cfg.RepoName, cfg.Branch, spoofedActor, parsed).Trusted);

        // PR modifying >1 files -> rejected
        var multiFile = validPr2 with { PullRequestChangedFileCount = 2 };
        Assert.False(ApprovedRequirementValidator.VerifyPublicationProvenance(cfg, cfg.RepoOwner, cfg.RepoName, cfg.Branch, multiFile, parsed).Trusted);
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

            var parsed = ApprovedRequirementValidator.ValidatePayloadBytes(RealEntertainmentBytes).Parsed!;
            var path = $"requirements/approved/{parsed.ProjectId}/{parsed.RequirementId}/v0001.json";

            // Without Jira mapping -> invalid
            var noMap = await ApprovedRequirementValidator.ValidatePolicyAgainstDatabaseAsync(db, parsed, path, default);
            Assert.False(noMap.IsValid);

            db.RequirementJiraMappings.Add(new RequirementJiraMapping
            {
                ProjectId = parsed.ProjectId,
                JiraProjectKey = "ENT",
                CreateParentEpic = false,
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

    [Fact]
    public void JiraProvisioner_BuildPlannedTickets_MatchesEntertainmentThreeFeatureTasks()
    {
        var parsed = ApprovedRequirementValidator.ValidatePayloadBytes(RealEntertainmentBytes).Parsed!;
        var req = new IncomingRequirement
        {
            RequirementId = parsed.RequirementId,
            Version = parsed.Version,
            ProjectId = parsed.ProjectId,
            GitHubBlobUrl = $"https://github.com/huynhngocsonuit2000github/application-factory-knowledge/blob/66cdeb83ccd7/requirements/approved/entertainment/{parsed.RequirementId}/v0001.json",
            PublicationPrNumber = 2,
            MergeCommitSha = "66cdeb83ccd70000000000000000000000000000"
        };
        var mapping = new RequirementJiraMapping
        {
            ProjectId = "entertainment",
            JiraProjectKey = "ET",
            TaskIssueType = "Task",
            InitialStatus = "To Do",
            DependencyLinkType = "Blocks",
            CreateParentEpic = false,
            IsActive = true
        };

        var planned = JiraProvisionerService.BuildPlannedTickets(req, parsed, mapping);

        Assert.Equal(3, planned.Length);
        Assert.Equal("TASK-001", planned[0].TaskId);
        Assert.Equal("TASK-002", planned[1].TaskId);
        Assert.Equal("TASK-003", planned[2].TaskId);
        Assert.All(planned, t =>
        {
            Assert.Equal("Task", t.IssueType);
            Assert.Equal("To Do", t.InitialStatus);
            Assert.Equal("Blocks", t.DependencyLinkType);
            Assert.False(t.IsEpic);
            Assert.NotEmpty(t.TechnicalRequirements);
            Assert.NotEmpty(t.AcceptanceCriteria);
            Assert.NotEmpty(t.Tests);
        });
        Assert.Equal(JiraProvisionerService.BuildTaskDescription(req, parsed, parsed.Tasks[0]), planned[0].Description);
        Assert.Empty(planned[0].Dependencies);
        Assert.Equal(["TASK-002", "TASK-003"], planned[0].BlocksTasks!);
        Assert.Equal(["TASK-001"], planned[1].Dependencies);
        Assert.Equal(["TASK-001"], planned[2].Dependencies);
        Assert.Contains("Blocked by: None", planned[0].Description);
        Assert.Contains("Blocks: TASK-002, TASK-003", planned[0].Description);
        Assert.Contains("Blocked by: TASK-001", planned[1].Description);
        Assert.Contains("Blocked by: TASK-001", planned[2].Description);

        // Product-level OutOfScope constraints must be included; dry-run-only restriction must be excluded
        Assert.Contains("Other identity providers and account linking", planned[0].Description);
        Assert.Contains("Public playlist sharing and collaborative playlists", planned[1].Description);
        Assert.DoesNotContain("during this dry-run", planned[0].Description, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("during this dry-run", planned[1].Description, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task DryRunPreview_ReadOnlyEntertainmentValidation_And_TamperedChecks()
    {
        var dbPath = Path.Combine(Path.GetTempPath(), $"fc-dryrun-{Guid.NewGuid():N}.db");
        try
        {
            var opts = new DbContextOptionsBuilder<FactoryCentralDbContext>().UseSqlite($"Data Source={dbPath}").Options;
            await using var db = new FactoryCentralDbContext(opts);
            await db.Database.EnsureCreatedAsync();

            var parsed = ApprovedRequirementValidator.ValidatePayloadBytes(RealEntertainmentBytes).Parsed!;
            var path = $"requirements/approved/{parsed.ProjectId}/{parsed.RequirementId}/v0001.json";

            db.RequirementJiraMappings.Add(new RequirementJiraMapping
            {
                ProjectId = "entertainment",
                JiraProjectKey = "ET",
                TaskIssueType = "Task",
                InitialStatus = "To Do",
                DependencyLinkType = "Blocks",
                CreateParentEpic = false,
                IsActive = true,
                ValidationDetail = "Verified Jira project ET"
            });
            await db.SaveChangesAsync();

            var cfg = new RequirementSourceConfig
            {
                RepoOwner = "huynhngocsonuit2000github",
                RepoName = "application-factory-knowledge",
                ExpectedRepositoryId = 1488766833,
                Branch = "main",
                AuthorizedActorIdsJson = "[120291698]",
                AuthorizedPublishersJson = "[\"huynhngocsonuit2000github\"]",
                AllowedProjectIdsJson = "[\"entertainment\"]",
                RequireMergedPrProvenance = true,
                RequireCommitSignature = false
            };

            var provenance = new GitHubCommitProvenance(
                Found: true,
                Sha: "66cdeb83ccd7cbc2fa450662f26afb66aeb2d7eb",
                AuthorLogin: "huynhngocsonuit2000github",
                CommitterLogin: "web-flow",
                CommitAuthorName: "Son Huynh",
                CommitAuthorEmail: "hidden@users.noreply.github.com",
                SignatureVerified: false,
                SignatureReason: "unsigned",
                HtmlUrl: null,
                CommittedAt: "2026-12-11T15:50:00Z",
                RepositoryId: 1488766833,
                AuthorId: 120291698,
                PullRequestNumber: 2,
                PullRequestMerged: true,
                PullRequestBaseRef: "main",
                PullRequestBaseRepoId: 1488766833,
                PullRequestHeadRepoId: 1488766833,
                PullRequestUserId: 120291698,
                PullRequestUserLogin: "huynhngocsonuit2000github",
                MergedById: 120291698,
                MergedByLogin: "huynhngocsonuit2000github",
                MergeCommitSha: "66cdeb83ccd7cbc2fa450662f26afb66aeb2d7eb",
                MergeCommitParentCount: 1,
                FileBlobSha: "blob123",
                PullRequestChangedFileCount: 1,
                PullRequestFileStatus: "added",
                FileAbsentInMergeParent: true,
                PullRequestHeadFileBlobSha: "blob123");

            var verifiedAt = 1797012345000L;
            var preview = await RequirementSyncService.BuildDryRunPreviewAsync(
                cfg, db, path, RealEntertainmentBytes, RealEntertainmentJson, provenance,
                pinnedKnowledgeJson: null, snapshotFetchError: null,
                jiraConn: (true, true, "Connected as Son Huynh", verifiedAt), ct: default);

            Assert.Equal("VALIDATED", preview.OverallState);
            Assert.True(preview.WillProvision);
            Assert.Equal(3, preview.PlannedTickets.Length);
            Assert.Equal(3, preview.DependencyGraph.Length);
            Assert.True(preview.Provenance.Verified);
            Assert.Equal(2, preview.Provenance.PullRequestNumber);
            Assert.True(preview.Jira.JiraConnected);
            Assert.Equal(verifiedAt, preview.Jira.LastVerifiedAtUtc);
            Assert.Equal("ET", preview.Jira.JiraProjectKey);
            Assert.Contains(preview.Checks, c => c.Name == "Canonical SHA-256 Integrity" && c.State == "PASS");
            Assert.Contains(preview.Checks, c => c.Name == "Task Dependency DAG" && c.State == "PASS");
            Assert.Contains(preview.Checks, c => c.Name == "Jira Connection & Project Mapping" && c.State == "PASS");
            Assert.Contains(preview.Checks, c => c.Name == "Pinned Knowledge Snapshot" && c.State == "NOT CHECKED");

            // Dry run must stay strictly read-only with zero persisted incoming requirements
            Assert.Empty(db.IncomingRequirements.ToList());
            Assert.Empty(db.RequirementJiraTickets.ToList());
            Assert.Empty(db.RequirementSyncEvents.ToList());

            // Tampered bytes -> FAIL on SHA-256, NOT CHECKED on skipped DB policy
            var tampered = RealEntertainmentJson.Replace("Google Login", "Google Hijack");
            var tamperedPreview = await RequirementSyncService.BuildDryRunPreviewAsync(
                cfg, db, path, Encoding.UTF8.GetBytes(tampered), tampered, provenance,
                pinnedKnowledgeJson: null, snapshotFetchError: null,
                jiraConn: (true, true, "Connected as Son Huynh", verifiedAt), ct: default);

            Assert.Equal("REJECTED", tamperedPreview.OverallState);
            Assert.False(tamperedPreview.WillProvision);
            Assert.Empty(tamperedPreview.PlannedTickets);
            Assert.Contains(tamperedPreview.Checks, c => c.Name == "Canonical SHA-256 Integrity" && c.State == "FAIL");
            Assert.Contains(tamperedPreview.Checks, c => c.Name == "Database Policy & Supersession" && c.State == "NOT CHECKED");
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            if (File.Exists(dbPath)) File.Delete(dbPath);
        }
    }

    [Fact]
    public async Task JiraProvisioner_ActualIssueLinkPayload_BlocksDirection()
    {
        // 1. Direct payload shape verification for live Jira Cloud Blocks link:
        // inwardIssue = blocker (ET-1) blocks outwardIssue = blocked target (ET-2)
        var directJson = JsonSerializer.Serialize(JiraRestClient.BuildIssueLinkPayload("ET-1", "ET-2", "Blocks"));
        using (var doc = JsonDocument.Parse(directJson))
        {
            Assert.Equal("Blocks", doc.RootElement.GetProperty("type").GetProperty("name").GetString());
            Assert.Equal("ET-1", doc.RootElement.GetProperty("inwardIssue").GetProperty("key").GetString());
            Assert.Equal("ET-2", doc.RootElement.GetProperty("outwardIssue").GetProperty("key").GetString());
        }

        // 2. End-to-end ProvisionAsync HTTP capture on Entertainment requirement + Reversed Link Reconciliation
        var dbPath = Path.Combine(Path.GetTempPath(), $"fc-prov-link-{Guid.NewGuid():N}.db");
        try
        {
            var dbOpts = new DbContextOptionsBuilder<FactoryCentralDbContext>().UseSqlite($"Data Source={dbPath}").Options;
            await using (var initDb = new FactoryCentralDbContext(dbOpts))
                await initDb.Database.EnsureCreatedAsync();

            var dbFactory = new TestDbContextFactory(dbOpts);
            var parsed = ApprovedRequirementValidator.ValidatePayloadBytes(RealEntertainmentBytes).Parsed!;
            var req = new IncomingRequirement
            {
                RequirementId = parsed.RequirementId,
                Version = parsed.Version,
                ProjectId = parsed.ProjectId,
                Title = parsed.Title,
                PayloadJson = RealEntertainmentJson,
                PayloadHash = parsed.PayloadHash,
                GitHubPath = $"requirements/approved/{parsed.ProjectId}/{parsed.RequirementId}/v0001.json",
                GitHubBlobUrl = $"https://github.com/huynhngocsonuit2000github/application-factory-knowledge/blob/66cdeb83ccd7/requirements/approved/entertainment/{parsed.RequirementId}/v0001.json",
                PublicationPrNumber = 2,
                MergeCommitSha = "66cdeb83ccd70000000000000000000000000000",
                ProvenanceVerified = true,
                ValidationStatus = RequirementValidationStatus.Valid,
                ProcessingState = RequirementProcessingState.Validated
            };

            await using (var db = dbFactory.CreateDbContext())
            {
                db.RequirementJiraMappings.Add(new RequirementJiraMapping
                {
                    ProjectId = "entertainment",
                    JiraProjectKey = "ET",
                    TaskIssueType = "Task",
                    InitialStatus = "To Do",
                    DependencyLinkType = "Blocks",
                    ReadyForAiLabel = "ready-for-ai",
                    CreateParentEpic = false,
                    IsActive = true
                });
                db.IncomingRequirements.Add(req);
                await db.SaveChangesAsync();
            }

            var createdBodies = new List<string>();
            var linkBodies = new List<string>();
            var deletedLinkIds = new List<string>();
            var liveEt1Links = new List<object>();
            int issueSeq = 0;

            var handler = new CapturingHttpHandler(async (request, ct) =>
            {
                var path = request.RequestUri!.AbsolutePath;
                var body = request.Content is not null ? await request.Content.ReadAsStringAsync(ct) : "";

                if (request.Method == HttpMethod.Get && path.Contains("/rest/api/3/project/ET"))
                    return JsonResponse(HttpStatusCode.OK, new { key = "ET", name = "Entertainment", issueTypes = new[] { new { name = "Task" }, new { name = "Epic" } } });

                if (request.Method == HttpMethod.Get && path.Contains("/statuses"))
                    return JsonResponse(HttpStatusCode.OK, new[] { new { statuses = new[] { new { name = "To Do" } } } });

                if (request.Method == HttpMethod.Get && path.Contains("/issueLinkType"))
                    return JsonResponse(HttpStatusCode.OK, new { issueLinkTypes = new[] { new { name = "Blocks", inward = "is blocked by", outward = "blocks" } } });

                if (request.Method == HttpMethod.Post && path.EndsWith("/rest/api/3/search/jql"))
                    return JsonResponse(HttpStatusCode.OK, new { issues = Array.Empty<object>() });

                if (request.Method == HttpMethod.Post && path.EndsWith("/rest/api/3/issue"))
                {
                    createdBodies.Add(body);
                    issueSeq++;
                    var key = $"ET-{issueSeq}";
                    return JsonResponse(HttpStatusCode.Created, new { id = $"{10000 + issueSeq}", key });
                }

                if (request.Method == HttpMethod.Get && path.Contains("/rest/api/3/issue/ET-"))
                {
                    var key = path.Split('/').Last();
                    return JsonResponse(HttpStatusCode.OK, new
                    {
                        id = "10001",
                        key,
                        fields = new
                        {
                            summary = "Task",
                            status = new { name = "To Do" },
                            issuetype = new { name = "Task" },
                            labels = Array.Empty<string>(),
                            issuelinks = key == "ET-1" ? liveEt1Links.ToArray() : Array.Empty<object>()
                        }
                    });
                }

                if (request.Method == HttpMethod.Post && path.EndsWith("/rest/api/3/issueLink"))
                {
                    linkBodies.Add(body);
                    return JsonResponse(HttpStatusCode.Created, new { });
                }

                if (request.Method == HttpMethod.Delete && path.StartsWith("/rest/api/3/issueLink/"))
                {
                    deletedLinkIds.Add(path.Split('/').Last());
                    return new HttpResponseMessage(HttpStatusCode.NoContent);
                }

                return JsonResponse(HttpStatusCode.NotFound, new { error = $"Unhandled {request.Method} {path}" });
            });

            var config = new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["Factory:JiraBaseUrl"] = "https://example.atlassian.net",
                    ["Factory:JiraEmail"] = "bot@example.com",
                    ["Factory:JiraApiToken"] = "test-token"
                })
                .Build();

            var jiraClient = new JiraRestClient(new HttpClient(handler), config);
            var provisioner = new JiraProvisionerService(dbFactory, jiraClient);
            var result = await provisioner.ProvisionAsync(req, parsed, CancellationToken.None);

            Assert.True(result.Success, result.Message);
            Assert.Equal(3, createdBodies.Count);
            Assert.Equal(2, linkBodies.Count);

            // Every created issue must stay in non-executable review gate without ready-for-ai
            Assert.All(createdBodies, b => Assert.DoesNotContain("ready-for-ai", b, StringComparison.OrdinalIgnoreCase));

            // Actual POST /rest/api/3/issueLink payloads: ET-1 (inwardIssue / blocker) blocks ET-2 & ET-3 (outwardIssue / blocked)
            var parsedLinks = linkBodies.Select(b => JsonDocument.Parse(b)).ToList();
            Assert.Contains(parsedLinks, d =>
                d.RootElement.GetProperty("type").GetProperty("name").GetString() == "Blocks" &&
                d.RootElement.GetProperty("inwardIssue").GetProperty("key").GetString() == "ET-1" &&
                d.RootElement.GetProperty("outwardIssue").GetProperty("key").GetString() == "ET-2");
            Assert.Contains(parsedLinks, d =>
                d.RootElement.GetProperty("type").GetProperty("name").GetString() == "Blocks" &&
                d.RootElement.GetProperty("inwardIssue").GetProperty("key").GetString() == "ET-1" &&
                d.RootElement.GetProperty("outwardIssue").GetProperty("key").GetString() == "ET-3");
            Assert.All(parsedLinks, d => Assert.Equal("ET-1", d.RootElement.GetProperty("inwardIssue").GetProperty("key").GetString()));
            foreach (var d in parsedLinks) d.Dispose();

            // 3. Reconcile reversed links on an already-Completed requirement WITHOUT creating duplicate tickets
            createdBodies.Clear();
            linkBodies.Clear();
            deletedLinkIds.Clear();
            liveEt1Links.Add(new { id = "rev-link-2", type = new { name = "Blocks" }, inwardIssue = new { key = "ET-2" } });
            liveEt1Links.Add(new { id = "rev-link-3", type = new { name = "Blocks" }, inwardIssue = new { key = "ET-3" } });

            var repairResult = await provisioner.ProvisionAsync(req, parsed, CancellationToken.None);
            Assert.True(repairResult.Success, repairResult.Message);
            Assert.Empty(createdBodies); // Zero duplicate tickets!
            Assert.Equal(3, repairResult.AlreadyProvisionedTickets);
            Assert.Equal(2, repairResult.LinksRepaired);
            Assert.Contains("rev-link-2", deletedLinkIds);
            Assert.Contains("rev-link-3", deletedLinkIds);
            Assert.Equal(2, linkBodies.Count);

            // 4. Repeated sync once live links are already correct -> zero deletes, zero creates!
            createdBodies.Clear();
            linkBodies.Clear();
            deletedLinkIds.Clear();
            liveEt1Links.Clear();
            liveEt1Links.Add(new { id = "ok-link-2", type = new { name = "Blocks" }, outwardIssue = new { key = "ET-2" } });
            liveEt1Links.Add(new { id = "ok-link-3", type = new { name = "Blocks" }, outwardIssue = new { key = "ET-3" } });

            var noopResult = await provisioner.ProvisionAsync(req, parsed, CancellationToken.None);
            Assert.True(noopResult.Success, noopResult.Message);
            Assert.Empty(createdBodies);
            Assert.Empty(deletedLinkIds);
            Assert.Empty(linkBodies);
            Assert.Equal(3, noopResult.AlreadyProvisionedTickets);
            Assert.Equal(0, noopResult.LinksRepaired);
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            if (File.Exists(dbPath)) File.Delete(dbPath);
        }
    }

    [Fact]
    public void UnifiedV3_And_PocFixtures_ValidateSchemaCanonicalHashAndDagStats()
    {
        // 1. Personal Expense Tracker (legacy greenfield-1.0 unified reader)
        var expenseBytes = File.ReadAllBytes(Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "tests", "Fixtures", "personal-expense-tracker-v1.json")));
        var expenseOutcome = ApprovedRequirementValidator.ValidatePayloadBytes(expenseBytes);
        Assert.True(expenseOutcome.IsValid, string.Join("; ", expenseOutcome.Errors));
        var exp = expenseOutcome.Parsed!;
        Assert.Equal("REQ-2e6527c7-d070-4312-957c-92e150e61439", exp.RequirementId);
        Assert.Equal("personal-expense-tracker", exp.ProjectId);
        Assert.Equal(13, exp.Tasks.Length);
        Assert.Equal(22, exp.DependencyLinkCount);
        Assert.Equal(6, exp.WaveCount);
        Assert.True(exp.RequiresSourceResolution);

        // 2. Todo App (legacy greenfield-1.0 unified reader)
        var todoBytes = File.ReadAllBytes(Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "tests", "Fixtures", "todo-app-greenfield-v1.json")));
        var todoOutcome = ApprovedRequirementValidator.ValidatePayloadBytes(todoBytes);
        Assert.True(todoOutcome.IsValid, string.Join("; ", todoOutcome.Errors));
        var todo = todoOutcome.Parsed!;
        Assert.Equal("REQ-5fdb4ab2-fc22-4181-aa15-013a3595fd23", todo.RequirementId);
        Assert.Equal("todo-app", todo.ProjectId);
        Assert.Equal(20, todo.Tasks.Length);
        Assert.Equal(36, todo.DependencyLinkCount);
        Assert.Equal(8, todo.WaveCount);
        Assert.True(todo.RequiresSourceResolution);

        // 3. New Unified Contract V3 (omits sourceRepository & sourceCommit at publication time)
        var v3Dict = JsonSerializer.Deserialize<Dictionary<string, object?>>(RealEntertainmentJson)!;
        v3Dict["schemaVersion"] = "3.0";
        v3Dict["projectId"] = "personal-expense-tracker";
        v3Dict.Remove("sourceRepository");
        v3Dict.Remove("sourceCommit");
        var v3Json = Reapprove(v3Dict);
        var v3Outcome = ApprovedRequirementValidator.ValidatePayload(v3Json);
        Assert.True(v3Outcome.IsValid, string.Join("; ", v3Outcome.Errors));
        var v3 = v3Outcome.Parsed!;
        Assert.Equal("3.0", v3.SchemaVersion);
        Assert.True(v3.RequiresSourceResolution);
        Assert.True(string.IsNullOrEmpty(v3.SourceRepository));
        Assert.True(string.IsNullOrEmpty(v3.SourceCommit));
        Assert.Equal(3, v3.Tasks.Length);
        Assert.Equal(2, v3.DependencyLinkCount);
        Assert.Equal(2, v3.WaveCount);
    }

    [Fact]
    public void JiraSyncSnapshotValidator_ValidatesSchema11_States_AndRejectsReversedLinksOrDisallowedFields()
    {
        var expenseBytes = File.ReadAllBytes(Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "tests", "Fixtures", "personal-expense-tracker-v1.json")));
        var approved = ApprovedRequirementValidator.ValidatePayloadBytes(expenseBytes).Parsed!;

        var tasks = approved.Tasks
            .Select((t, i) => new FactoryCentral.Infrastructure.Onboarding.JiraSyncTaskEntry(t.Id, $"PERSONAL-{i + 1}", "To Do"))
            .ToArray();
        var links = approved.Tasks
            .SelectMany(t => t.DependsOn.Select(d => new FactoryCentral.Infrastructure.Onboarding.JiraSyncLinkEntry(d, t.Id)))
            .ToArray();

        Assert.Equal(13, tasks.Length);
        Assert.Equal(22, links.Length);

        var snap = new FactoryCentral.Infrastructure.Onboarding.PublicJiraSyncSnapshot(
            SchemaVersion: "1.1",
            ProjectId: approved.ProjectId,
            RequirementId: approved.RequirementId,
            Version: approved.Version,
            PayloadHash: approved.PayloadHash,
            Revision: 1,
            ObservedAt: "2026-12-13T02:00:00Z",
            JiraProjectUrl: "https://huynhngocsonuit2000.atlassian.net/browse/PERSONAL",
            Tasks: tasks,
            Links: links,
            ProvisioningState: "complete");

        var json = FactoryCentral.Infrastructure.Onboarding.JiraSyncSnapshotValidator.Serialize(snap);
        var (ok, parsedSnap, errs) = FactoryCentral.Infrastructure.Onboarding.JiraSyncSnapshotValidator.ValidateJson(json, approved.ProjectId, approved);
        Assert.True(ok, string.Join("; ", errs));
        Assert.NotNull(parsedSnap);
        Assert.True(FactoryCentral.Infrastructure.Onboarding.JiraSyncSnapshotValidator.IsLogicallyEqual(snap, snap with { Revision = 2, ObservedAt = "2026-12-13T03:00:00Z" }));

        // Reversed edge must fail fail-closed
        var badLinks = links.Select((l, idx) => idx == 0 ? new FactoryCentral.Infrastructure.Onboarding.JiraSyncLinkEntry(l.Blocked, l.Blocks) : l).ToArray();
        var reversedJson = FactoryCentral.Infrastructure.Onboarding.JiraSyncSnapshotValidator.Serialize(snap with { Links = badLinks });
        Assert.False(FactoryCentral.Infrastructure.Onboarding.JiraSyncSnapshotValidator.ValidateJson(reversedJson, approved.ProjectId, approved).Valid);

        // Partial count with state='complete' must fail
        var partialWrongState = FactoryCentral.Infrastructure.Onboarding.JiraSyncSnapshotValidator.Serialize(snap with { Tasks = tasks[..5], Links = [] });
        Assert.False(FactoryCentral.Infrastructure.Onboarding.JiraSyncSnapshotValidator.ValidateJson(partialWrongState, approved.ProjectId, approved).Valid);

        // Valid partial snapshot passes
        var partialOk = FactoryCentral.Infrastructure.Onboarding.JiraSyncSnapshotValidator.Serialize(snap with { Tasks = tasks[..5], Links = [], ProvisioningState = "partial" });
        Assert.True(FactoryCentral.Infrastructure.Onboarding.JiraSyncSnapshotValidator.ValidateJson(partialOk, approved.ProjectId, approved).Valid);

        // Non-Atlassian URL or extra secret field must fail
        var badUrl = FactoryCentral.Infrastructure.Onboarding.JiraSyncSnapshotValidator.Serialize(snap with { JiraProjectUrl = "https://jira.internal/browse/PERSONAL" });
        Assert.False(FactoryCentral.Infrastructure.Onboarding.JiraSyncSnapshotValidator.ValidateJson(badUrl, approved.ProjectId, approved).Valid);
        Assert.False(FactoryCentral.Infrastructure.Onboarding.JiraSyncSnapshotValidator.ValidateJson(json.TrimEnd() + ",\"token\":\"x\"}", approved.ProjectId, approved).Valid);
    }

    private static HttpResponseMessage JsonResponse(HttpStatusCode status, object body) =>
        new(status) { Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json") };

    private sealed class TestDbContextFactory(DbContextOptions<FactoryCentralDbContext> options) : IDbContextFactory<FactoryCentralDbContext>
    {
        public FactoryCentralDbContext CreateDbContext() => new(options);
    }

    private sealed class CapturingHttpHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> fn) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => fn(request, cancellationToken);
    }
}
