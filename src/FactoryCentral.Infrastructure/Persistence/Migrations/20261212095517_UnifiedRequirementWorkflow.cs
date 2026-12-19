using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace FactoryCentral.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class UnifiedRequirementWorkflow : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "ResolvedSourceBranch",
                table: "IncomingRequirements",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "ResolvedSourceCommit",
                table: "IncomingRequirements",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "ResolvedSourceRepository",
                table: "IncomingRequirements",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<long>(
                name: "ReviewedAtUtc",
                table: "IncomingRequirements",
                type: "INTEGER",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "ReviewedDryRunFingerprint",
                table: "IncomingRequirements",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "ReviewedMappingDigest",
                table: "IncomingRequirements",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "ReviewedPlanDigest",
                table: "IncomingRequirements",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "SourceBranch",
                table: "IncomingRequirements",
                type: "TEXT",
                nullable: false,
                defaultValue: "main");

            migrationBuilder.AddColumn<string>(
                name: "UnifiedStatus",
                table: "IncomingRequirements",
                type: "TEXT",
                nullable: false,
                defaultValue: "Ready for Review");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "ResolvedSourceBranch",
                table: "IncomingRequirements");

            migrationBuilder.DropColumn(
                name: "ResolvedSourceCommit",
                table: "IncomingRequirements");

            migrationBuilder.DropColumn(
                name: "ResolvedSourceRepository",
                table: "IncomingRequirements");

            migrationBuilder.DropColumn(
                name: "ReviewedAtUtc",
                table: "IncomingRequirements");

            migrationBuilder.DropColumn(
                name: "ReviewedDryRunFingerprint",
                table: "IncomingRequirements");

            migrationBuilder.DropColumn(
                name: "ReviewedMappingDigest",
                table: "IncomingRequirements");

            migrationBuilder.DropColumn(
                name: "ReviewedPlanDigest",
                table: "IncomingRequirements");

            migrationBuilder.DropColumn(
                name: "SourceBranch",
                table: "IncomingRequirements");

            migrationBuilder.DropColumn(
                name: "UnifiedStatus",
                table: "IncomingRequirements");
        }
    }
}
