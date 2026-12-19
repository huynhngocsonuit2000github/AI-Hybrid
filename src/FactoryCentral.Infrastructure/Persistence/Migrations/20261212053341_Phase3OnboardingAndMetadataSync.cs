using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace FactoryCentral.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class Phase3OnboardingAndMetadataSync : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "KnowledgeProjectId",
                table: "Projects",
                type: "TEXT",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "GreenfieldIntakes",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "TEXT", nullable: false),
                    RequirementId = table.Column<string>(type: "TEXT", nullable: false),
                    Version = table.Column<int>(type: "INTEGER", nullable: false),
                    ProjectId = table.Column<string>(type: "TEXT", nullable: false),
                    ProjectName = table.Column<string>(type: "TEXT", nullable: false),
                    KnowledgeCommit = table.Column<string>(type: "TEXT", nullable: false),
                    KnowledgeRevision = table.Column<int>(type: "INTEGER", nullable: false),
                    Title = table.Column<string>(type: "TEXT", nullable: false),
                    Objective = table.Column<string>(type: "TEXT", nullable: false),
                    PayloadJson = table.Column<string>(type: "TEXT", nullable: false),
                    PayloadHash = table.Column<string>(type: "TEXT", nullable: false),
                    ApprovalJson = table.Column<string>(type: "TEXT", nullable: false),
                    GitHubPath = table.Column<string>(type: "TEXT", nullable: false),
                    GitHubCommitSha = table.Column<string>(type: "TEXT", nullable: false),
                    GitHubBlobUrl = table.Column<string>(type: "TEXT", nullable: false),
                    PublisherIdentity = table.Column<string>(type: "TEXT", nullable: true),
                    ProvenanceVerified = table.Column<bool>(type: "INTEGER", nullable: false),
                    ProvenanceDetail = table.Column<string>(type: "TEXT", nullable: true),
                    TaskCount = table.Column<int>(type: "INTEGER", nullable: false),
                    DependencyLinkCount = table.Column<int>(type: "INTEGER", nullable: false),
                    WaveCount = table.Column<int>(type: "INTEGER", nullable: false),
                    OnboardingStatus = table.Column<string>(type: "TEXT", nullable: false),
                    ExecutionEligible = table.Column<bool>(type: "INTEGER", nullable: false),
                    PromotedRequirementId = table.Column<string>(type: "TEXT", nullable: true),
                    PromotedVersion = table.Column<int>(type: "INTEGER", nullable: true),
                    CorrelationToken = table.Column<string>(type: "TEXT", nullable: false),
                    DiscoveredAtUtc = table.Column<long>(type: "INTEGER", nullable: false),
                    UpdatedAtUtc = table.Column<long>(type: "INTEGER", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_GreenfieldIntakes", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "ProjectMetadataOutbox",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "TEXT", nullable: false),
                    ProjectId = table.Column<string>(type: "TEXT", nullable: false),
                    TargetPath = table.Column<string>(type: "TEXT", nullable: false),
                    State = table.Column<string>(type: "TEXT", nullable: false),
                    Revision = table.Column<int>(type: "INTEGER", nullable: false),
                    ExpectedBlobSha = table.Column<string>(type: "TEXT", nullable: true),
                    ExpectedHeadSha = table.Column<string>(type: "TEXT", nullable: true),
                    LastPublishedHash = table.Column<string>(type: "TEXT", nullable: true),
                    LastPublishedPayloadJson = table.Column<string>(type: "TEXT", nullable: true),
                    PendingPayloadJson = table.Column<string>(type: "TEXT", nullable: true),
                    PendingHash = table.Column<string>(type: "TEXT", nullable: true),
                    PullRequestNumber = table.Column<int>(type: "INTEGER", nullable: true),
                    PullRequestUrl = table.Column<string>(type: "TEXT", nullable: true),
                    MergeCommitSha = table.Column<string>(type: "TEXT", nullable: true),
                    AttemptCount = table.Column<int>(type: "INTEGER", nullable: false),
                    NextRetryAtUtc = table.Column<long>(type: "INTEGER", nullable: true),
                    LastError = table.Column<string>(type: "TEXT", nullable: true),
                    LastSyncedAtUtc = table.Column<long>(type: "INTEGER", nullable: true),
                    UpdatedAtUtc = table.Column<long>(type: "INTEGER", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ProjectMetadataOutbox", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "ProjectOnboardingCheckpoints",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "TEXT", nullable: false),
                    ProjectId = table.Column<string>(type: "TEXT", nullable: false),
                    KnowledgeSourceId = table.Column<Guid>(type: "TEXT", nullable: true),
                    LocalProjectConfigId = table.Column<Guid>(type: "TEXT", nullable: true),
                    JiraMappingId = table.Column<Guid>(type: "TEXT", nullable: true),
                    State = table.Column<string>(type: "TEXT", nullable: false),
                    GitHubMode = table.Column<string>(type: "TEXT", nullable: false),
                    GitHubOwner = table.Column<string>(type: "TEXT", nullable: false),
                    GitHubRepo = table.Column<string>(type: "TEXT", nullable: false),
                    GitHubVisibility = table.Column<string>(type: "TEXT", nullable: false),
                    GitHubBranch = table.Column<string>(type: "TEXT", nullable: false),
                    GitHubCredentialId = table.Column<Guid>(type: "TEXT", nullable: true),
                    GitHubInitializeReadme = table.Column<bool>(type: "INTEGER", nullable: false),
                    GitHubNumericId = table.Column<long>(type: "INTEGER", nullable: true),
                    GitHubCanonicalUrl = table.Column<string>(type: "TEXT", nullable: true),
                    GitHubHeadSha = table.Column<string>(type: "TEXT", nullable: true),
                    GitHubVerified = table.Column<bool>(type: "INTEGER", nullable: false),
                    JiraMode = table.Column<string>(type: "TEXT", nullable: false),
                    JiraBaseUrl = table.Column<string>(type: "TEXT", nullable: true),
                    JiraProjectName = table.Column<string>(type: "TEXT", nullable: false),
                    JiraProjectKey = table.Column<string>(type: "TEXT", nullable: false),
                    JiraProjectId = table.Column<string>(type: "TEXT", nullable: true),
                    JiraProjectTypeKey = table.Column<string>(type: "TEXT", nullable: true),
                    JiraTemplateKey = table.Column<string>(type: "TEXT", nullable: true),
                    JiraLeadAccountId = table.Column<string>(type: "TEXT", nullable: true),
                    JiraIssueTypesJson = table.Column<string>(type: "TEXT", nullable: false),
                    JiraVerified = table.Column<bool>(type: "INTEGER", nullable: false),
                    AllowPublicStatusDisclosure = table.Column<bool>(type: "INTEGER", nullable: false),
                    AllowPublicSourceUrl = table.Column<bool>(type: "INTEGER", nullable: false),
                    AllowPublicJiraUrl = table.Column<bool>(type: "INTEGER", nullable: false),
                    PendingOperation = table.Column<string>(type: "TEXT", nullable: true),
                    AttemptCount = table.Column<int>(type: "INTEGER", nullable: false),
                    LastError = table.Column<string>(type: "TEXT", nullable: true),
                    ReceiptJson = table.Column<string>(type: "TEXT", nullable: true),
                    CreatedAtUtc = table.Column<long>(type: "INTEGER", nullable: false),
                    UpdatedAtUtc = table.Column<long>(type: "INTEGER", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ProjectOnboardingCheckpoints", x => x.Id);
                });

            migrationBuilder.CreateIndex(
                name: "IX_GreenfieldIntakes_ProjectId",
                table: "GreenfieldIntakes",
                column: "ProjectId");

            migrationBuilder.CreateIndex(
                name: "IX_GreenfieldIntakes_RequirementId_Version",
                table: "GreenfieldIntakes",
                columns: new[] { "RequirementId", "Version" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_ProjectMetadataOutbox_ProjectId",
                table: "ProjectMetadataOutbox",
                column: "ProjectId",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_ProjectOnboardingCheckpoints_ProjectId",
                table: "ProjectOnboardingCheckpoints",
                column: "ProjectId",
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "GreenfieldIntakes");

            migrationBuilder.DropTable(
                name: "ProjectMetadataOutbox");

            migrationBuilder.DropTable(
                name: "ProjectOnboardingCheckpoints");

            migrationBuilder.DropColumn(
                name: "KnowledgeProjectId",
                table: "Projects");
        }
    }
}
