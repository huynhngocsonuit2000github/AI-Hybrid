using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace FactoryCentral.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AiDeploymentManager : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "DeploymentConfigurations",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "TEXT", nullable: false),
                    ProjectId = table.Column<Guid>(type: "TEXT", nullable: false),
                    RepositoryUrl = table.Column<string>(type: "TEXT", nullable: false),
                    SourceBranch = table.Column<string>(type: "TEXT", nullable: false),
                    Mode = table.Column<string>(type: "TEXT", nullable: false),
                    Environment = table.Column<string>(type: "TEXT", nullable: false),
                    AutoDeploy = table.Column<bool>(type: "INTEGER", nullable: false),
                    AutoBootstrap = table.Column<bool>(type: "INTEGER", nullable: false),
                    TargetAuthorized = table.Column<bool>(type: "INTEGER", nullable: false),
                    PublishKnowledge = table.Column<bool>(type: "INTEGER", nullable: false),
                    PublishUrl = table.Column<bool>(type: "INTEGER", nullable: false),
                    PreferredWorkerId = table.Column<Guid>(type: "TEXT", nullable: true),
                    ReadinessFilesJson = table.Column<string>(type: "TEXT", nullable: false),
                    ProbesJson = table.Column<string>(type: "TEXT", nullable: false),
                    EnvironmentJson = table.Column<string>(type: "TEXT", nullable: false),
                    SecretReferencesJson = table.Column<string>(type: "TEXT", nullable: false),
                    LocalPort = table.Column<int>(type: "INTEGER", nullable: false),
                    MaxRecoveryAttempts = table.Column<int>(type: "INTEGER", nullable: false),
                    Status = table.Column<string>(type: "TEXT", nullable: false),
                    CurrentCommitSha = table.Column<string>(type: "TEXT", nullable: true),
                    PreviousCommitSha = table.Column<string>(type: "TEXT", nullable: true),
                    CurrentJobId = table.Column<Guid>(type: "TEXT", nullable: true),
                    ApprovedRuntimeHash = table.Column<string>(type: "TEXT", nullable: true),
                    InitializingPagesSite = table.Column<bool>(type: "INTEGER", nullable: false),
                    ApplicationUrl = table.Column<string>(type: "TEXT", nullable: true),
                    LastDeploymentAt = table.Column<long>(type: "INTEGER", nullable: true),
                    ObserveAfter = table.Column<long>(type: "INTEGER", nullable: false),
                    Revision = table.Column<int>(type: "INTEGER", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_DeploymentConfigurations", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "DeploymentJobs",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "TEXT", nullable: false),
                    DeploymentId = table.Column<Guid>(type: "TEXT", nullable: false),
                    ProjectId = table.Column<Guid>(type: "TEXT", nullable: false),
                    WorkerId = table.Column<Guid>(type: "TEXT", nullable: true),
                    RecoveryOf = table.Column<Guid>(type: "TEXT", nullable: true),
                    RestoreFrom = table.Column<Guid>(type: "TEXT", nullable: true),
                    Mode = table.Column<string>(type: "TEXT", nullable: false),
                    Operation = table.Column<string>(type: "TEXT", nullable: false),
                    Trigger = table.Column<string>(type: "TEXT", nullable: false),
                    EventKey = table.Column<string>(type: "TEXT", nullable: true),
                    Status = table.Column<string>(type: "TEXT", nullable: false),
                    TargetCommitSha = table.Column<string>(type: "TEXT", nullable: true),
                    PreviousCommitSha = table.Column<string>(type: "TEXT", nullable: true),
                    RuntimeHash = table.Column<string>(type: "TEXT", nullable: true),
                    PlanJson = table.Column<string>(type: "TEXT", nullable: true),
                    PreparedHeadSha = table.Column<string>(type: "TEXT", nullable: true),
                    ReviewedHeadSha = table.Column<string>(type: "TEXT", nullable: true),
                    ReviewSummary = table.Column<string>(type: "TEXT", nullable: true),
                    ApplicationUrl = table.Column<string>(type: "TEXT", nullable: true),
                    ErrorMessage = table.Column<string>(type: "TEXT", nullable: true),
                    PullRequestUrl = table.Column<string>(type: "TEXT", nullable: true),
                    PullRequestNumber = table.Column<int>(type: "INTEGER", nullable: true),
                    SourcePullRequestNumber = table.Column<int>(type: "INTEGER", nullable: true),
                    ExternalRunId = table.Column<long>(type: "INTEGER", nullable: true),
                    DispatchRequested = table.Column<bool>(type: "INTEGER", nullable: false),
                    CancelRequested = table.Column<bool>(type: "INTEGER", nullable: false),
                    PlanApproved = table.Column<bool>(type: "INTEGER", nullable: false),
                    SnapshotBound = table.Column<bool>(type: "INTEGER", nullable: false),
                    RetryCount = table.Column<int>(type: "INTEGER", nullable: false),
                    ConfigurationRevision = table.Column<int>(type: "INTEGER", nullable: false),
                    BuildStatus = table.Column<string>(type: "TEXT", nullable: false),
                    DeploymentStatus = table.Column<string>(type: "TEXT", nullable: false),
                    VerificationStatus = table.Column<string>(type: "TEXT", nullable: false),
                    VerificationJson = table.Column<string>(type: "TEXT", nullable: false),
                    ServicesJson = table.Column<string>(type: "TEXT", nullable: false),
                    KnowledgeStatus = table.Column<string>(type: "TEXT", nullable: false),
                    KnowledgePullRequestUrl = table.Column<string>(type: "TEXT", nullable: true),
                    KnowledgePullRequestNumber = table.Column<int>(type: "INTEGER", nullable: true),
                    KnowledgeError = table.Column<string>(type: "TEXT", nullable: true),
                    KnowledgeAttempts = table.Column<int>(type: "INTEGER", nullable: false),
                    KnowledgeRunAfter = table.Column<long>(type: "INTEGER", nullable: false),
                    KnowledgePayloadJson = table.Column<string>(type: "TEXT", nullable: true),
                    Logs = table.Column<string>(type: "TEXT", nullable: false),
                    CreatedAt = table.Column<long>(type: "INTEGER", nullable: false),
                    StartedAt = table.Column<long>(type: "INTEGER", nullable: true),
                    CompletedAt = table.Column<long>(type: "INTEGER", nullable: true),
                    RunAfter = table.Column<long>(type: "INTEGER", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_DeploymentJobs", x => x.Id);
                    table.ForeignKey(
                        name: "FK_DeploymentJobs_DeploymentConfigurations_DeploymentId",
                        column: x => x.DeploymentId,
                        principalTable: "DeploymentConfigurations",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "DeploymentSecrets",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "TEXT", nullable: false),
                    DeploymentId = table.Column<Guid>(type: "TEXT", nullable: false),
                    Name = table.Column<string>(type: "TEXT", nullable: false),
                    ProtectedValue = table.Column<string>(type: "TEXT", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_DeploymentSecrets", x => x.Id);
                    table.ForeignKey(
                        name: "FK_DeploymentSecrets_DeploymentConfigurations_DeploymentId",
                        column: x => x.DeploymentId,
                        principalTable: "DeploymentConfigurations",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_DeploymentConfigurations_ProjectId_Mode",
                table: "DeploymentConfigurations",
                columns: new[] { "ProjectId", "Mode" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_DeploymentConfigurations_RepositoryUrl_Mode",
                table: "DeploymentConfigurations",
                columns: new[] { "RepositoryUrl", "Mode" });

            migrationBuilder.CreateIndex(
                name: "IX_DeploymentJobs_DeploymentId_CreatedAt",
                table: "DeploymentJobs",
                columns: new[] { "DeploymentId", "CreatedAt" });

            migrationBuilder.CreateIndex(
                name: "IX_DeploymentJobs_DeploymentId_EventKey",
                table: "DeploymentJobs",
                columns: new[] { "DeploymentId", "EventKey" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_DeploymentJobs_Status_RunAfter",
                table: "DeploymentJobs",
                columns: new[] { "Status", "RunAfter" });

            migrationBuilder.CreateIndex(
                name: "IX_DeploymentSecrets_DeploymentId_Name",
                table: "DeploymentSecrets",
                columns: new[] { "DeploymentId", "Name" },
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "DeploymentJobs");

            migrationBuilder.DropTable(
                name: "DeploymentSecrets");

            migrationBuilder.DropTable(
                name: "DeploymentConfigurations");
        }
    }
}
