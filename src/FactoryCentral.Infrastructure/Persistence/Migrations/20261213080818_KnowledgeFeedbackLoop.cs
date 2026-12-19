using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace FactoryCentral.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class KnowledgeFeedbackLoop : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "MergeCommitSha",
                table: "TaskDeliveries",
                type: "TEXT",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "KnowledgeSyncJobs",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "TEXT", nullable: false),
                    ProjectId = table.Column<string>(type: "TEXT", nullable: false),
                    RepositoryId = table.Column<Guid>(type: "TEXT", nullable: false),
                    ProposalId = table.Column<string>(type: "TEXT", nullable: true),
                    RequirementVersion = table.Column<int>(type: "INTEGER", nullable: true),
                    JiraTicketId = table.Column<string>(type: "TEXT", nullable: false),
                    TaskId = table.Column<string>(type: "TEXT", nullable: true),
                    ExecutionId = table.Column<string>(type: "TEXT", nullable: true),
                    Repository = table.Column<string>(type: "TEXT", nullable: false),
                    PullRequestNumber = table.Column<int>(type: "INTEGER", nullable: false),
                    PullRequestUrl = table.Column<string>(type: "TEXT", nullable: true),
                    MergeCommitSha = table.Column<string>(type: "TEXT", nullable: false),
                    KnowledgeCommitSha = table.Column<string>(type: "TEXT", nullable: true),
                    KnowledgePullRequestNumber = table.Column<int>(type: "INTEGER", nullable: true),
                    KnowledgePullRequestUrl = table.Column<string>(type: "TEXT", nullable: true),
                    Status = table.Column<string>(type: "TEXT", nullable: false),
                    JiraSyncStatus = table.Column<string>(type: "TEXT", nullable: false),
                    JiraSyncError = table.Column<string>(type: "TEXT", nullable: true),
                    TriggerSource = table.Column<string>(type: "TEXT", nullable: false),
                    ChangedSectionsJson = table.Column<string>(type: "TEXT", nullable: true),
                    SummaryNote = table.Column<string>(type: "TEXT", nullable: true),
                    PagesVerified = table.Column<bool>(type: "INTEGER", nullable: false),
                    PagesStatus = table.Column<string>(type: "TEXT", nullable: true),
                    RetryCount = table.Column<int>(type: "INTEGER", nullable: false),
                    NextRetryAtUtc = table.Column<long>(type: "INTEGER", nullable: true),
                    LastError = table.Column<string>(type: "TEXT", nullable: true),
                    CreatedAt = table.Column<string>(type: "TEXT", nullable: false),
                    CompletedAt = table.Column<string>(type: "TEXT", nullable: true),
                    UpdatedAtUtc = table.Column<long>(type: "INTEGER", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_KnowledgeSyncJobs", x => x.Id);
                });

            migrationBuilder.CreateIndex(
                name: "IX_KnowledgeSyncJobs_ProjectId_Repository_MergeCommitSha",
                table: "KnowledgeSyncJobs",
                columns: new[] { "ProjectId", "Repository", "MergeCommitSha" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_KnowledgeSyncJobs_RepositoryId_CreatedAt",
                table: "KnowledgeSyncJobs",
                columns: new[] { "RepositoryId", "CreatedAt" });

            migrationBuilder.CreateIndex(
                name: "IX_KnowledgeSyncJobs_Status_NextRetryAtUtc",
                table: "KnowledgeSyncJobs",
                columns: new[] { "Status", "NextRetryAtUtc" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "KnowledgeSyncJobs");

            migrationBuilder.DropColumn(
                name: "MergeCommitSha",
                table: "TaskDeliveries");
        }
    }
}
