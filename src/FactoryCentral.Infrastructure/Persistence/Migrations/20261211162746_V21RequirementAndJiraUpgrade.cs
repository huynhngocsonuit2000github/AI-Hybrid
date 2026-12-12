using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace FactoryCentral.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class V21RequirementAndJiraUpgrade : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "AllowedProjectIdsJson",
                table: "RequirementSources",
                type: "TEXT",
                nullable: false,
                defaultValue: "[]");

            migrationBuilder.AddColumn<string>(
                name: "AuthorizedActorIdsJson",
                table: "RequirementSources",
                type: "TEXT",
                nullable: false,
                defaultValue: "[120291698]");

            migrationBuilder.AddColumn<long>(
                name: "ExpectedRepositoryId",
                table: "RequirementSources",
                type: "INTEGER",
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "RequireMergedPrProvenance",
                table: "RequirementSources",
                type: "INTEGER",
                nullable: false,
                defaultValue: true);

            migrationBuilder.AddColumn<string>(
                name: "BlobSha",
                table: "IncomingRequirements",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "KnowledgeCommit",
                table: "IncomingRequirements",
                type: "TEXT",
                nullable: false,
                defaultValue: "");

            migrationBuilder.AddColumn<string>(
                name: "MergeCommitSha",
                table: "IncomingRequirements",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "PublicationPrNumber",
                table: "IncomingRequirements",
                type: "INTEGER",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "AllowedProjectIdsJson",
                table: "RequirementSources");

            migrationBuilder.DropColumn(
                name: "AuthorizedActorIdsJson",
                table: "RequirementSources");

            migrationBuilder.DropColumn(
                name: "ExpectedRepositoryId",
                table: "RequirementSources");

            migrationBuilder.DropColumn(
                name: "RequireMergedPrProvenance",
                table: "RequirementSources");

            migrationBuilder.DropColumn(
                name: "BlobSha",
                table: "IncomingRequirements");

            migrationBuilder.DropColumn(
                name: "KnowledgeCommit",
                table: "IncomingRequirements");

            migrationBuilder.DropColumn(
                name: "MergeCommitSha",
                table: "IncomingRequirements");

            migrationBuilder.DropColumn(
                name: "PublicationPrNumber",
                table: "IncomingRequirements");
        }
    }
}
