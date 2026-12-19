using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace FactoryCentral.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class JiraSyncBackOutbox : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "JiraSyncOutbox",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "TEXT", nullable: false),
                    ProjectId = table.Column<string>(type: "TEXT", nullable: false),
                    RequirementId = table.Column<string>(type: "TEXT", nullable: false),
                    RequirementVersion = table.Column<int>(type: "INTEGER", nullable: false),
                    PayloadHash = table.Column<string>(type: "TEXT", nullable: false),
                    TargetPath = table.Column<string>(type: "TEXT", nullable: false),
                    State = table.Column<string>(type: "TEXT", nullable: false),
                    Revision = table.Column<int>(type: "INTEGER", nullable: false),
                    ProvisioningState = table.Column<string>(type: "TEXT", nullable: false),
                    MappedTaskCount = table.Column<int>(type: "INTEGER", nullable: false),
                    VerifiedLinkCount = table.Column<int>(type: "INTEGER", nullable: false),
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
                    LastError = table.Column<string>(type: "TEXT", nullable: true),
                    LastObservedAtUtc = table.Column<string>(type: "TEXT", nullable: true),
                    LastSyncedAtUtc = table.Column<long>(type: "INTEGER", nullable: true),
                    UpdatedAtUtc = table.Column<long>(type: "INTEGER", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_JiraSyncOutbox", x => x.Id);
                });

            migrationBuilder.CreateIndex(
                name: "IX_JiraSyncOutbox_ProjectId_RequirementId_RequirementVersion",
                table: "JiraSyncOutbox",
                columns: new[] { "ProjectId", "RequirementId", "RequirementVersion" },
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "JiraSyncOutbox");
        }
    }
}
