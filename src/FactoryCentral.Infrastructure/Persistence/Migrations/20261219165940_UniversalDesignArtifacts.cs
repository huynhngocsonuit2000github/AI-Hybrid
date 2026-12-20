using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace FactoryCentral.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class UniversalDesignArtifacts : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "DesignArtifactHash",
                table: "VisualQaRuns",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "ImagesCompared",
                table: "VisualQaRuns",
                type: "INTEGER",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<string>(
                name: "MultimodalComparisonJson",
                table: "VisualQaRuns",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "ScreenResultsJson",
                table: "VisualQaRuns",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "ScreensExpected",
                table: "VisualQaRuns",
                type: "INTEGER",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<int>(
                name: "ScreensVerified",
                table: "VisualQaRuns",
                type: "INTEGER",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<string>(
                name: "ArtifactBundleSha256",
                table: "ApprovedDesignArtifacts",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "AssetCount",
                table: "ApprovedDesignArtifacts",
                type: "INTEGER",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<string>(
                name: "DesignVersion",
                table: "ApprovedDesignArtifacts",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "HasHtmlPrototype",
                table: "ApprovedDesignArtifacts",
                type: "INTEGER",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<bool>(
                name: "HasImageAssets",
                table: "ApprovedDesignArtifacts",
                type: "INTEGER",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<string>(
                name: "LocalCacheRelativeDir",
                table: "ApprovedDesignArtifacts",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "ManifestJson",
                table: "ApprovedDesignArtifacts",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "ManifestPath",
                table: "ApprovedDesignArtifacts",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "ManifestSha256",
                table: "ApprovedDesignArtifacts",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "TaskBindingsJson",
                table: "ApprovedDesignArtifacts",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<long>(
                name: "TotalAssetBytes",
                table: "ApprovedDesignArtifacts",
                type: "INTEGER",
                nullable: false,
                defaultValue: 0L);

            migrationBuilder.CreateTable(
                name: "DesignArtifactAssets",
                columns: table => new
                {
                    Id = table.Column<string>(type: "TEXT", nullable: false),
                    ArtifactId = table.Column<string>(type: "TEXT", nullable: false),
                    RequirementId = table.Column<string>(type: "TEXT", nullable: false),
                    RequirementVersion = table.Column<int>(type: "INTEGER", nullable: false),
                    PayloadHash = table.Column<string>(type: "TEXT", nullable: false),
                    KnowledgeCommit = table.Column<string>(type: "TEXT", nullable: false),
                    DesignVersion = table.Column<string>(type: "TEXT", nullable: false),
                    ScreenId = table.Column<string>(type: "TEXT", nullable: false),
                    AssetId = table.Column<string>(type: "TEXT", nullable: false),
                    Role = table.Column<string>(type: "TEXT", nullable: false),
                    RepoPath = table.Column<string>(type: "TEXT", nullable: false),
                    LocalRelativePath = table.Column<string>(type: "TEXT", nullable: false),
                    Sha256 = table.Column<string>(type: "TEXT", nullable: false),
                    MediaType = table.Column<string>(type: "TEXT", nullable: false),
                    SizeBytes = table.Column<long>(type: "INTEGER", nullable: false),
                    Viewport = table.Column<string>(type: "TEXT", nullable: false),
                    Width = table.Column<int>(type: "INTEGER", nullable: true),
                    Height = table.Column<int>(type: "INTEGER", nullable: true),
                    Theme = table.Column<string>(type: "TEXT", nullable: false),
                    State = table.Column<string>(type: "TEXT", nullable: false),
                    Caption = table.Column<string>(type: "TEXT", nullable: true),
                    ImmutableBlobUrl = table.Column<string>(type: "TEXT", nullable: true),
                    CreatedAt = table.Column<string>(type: "TEXT", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_DesignArtifactAssets", x => x.Id);
                });

            migrationBuilder.CreateIndex(
                name: "IX_DesignArtifactAssets_ArtifactId",
                table: "DesignArtifactAssets",
                column: "ArtifactId");

            migrationBuilder.CreateIndex(
                name: "IX_DesignArtifactAssets_ArtifactId_ScreenId",
                table: "DesignArtifactAssets",
                columns: new[] { "ArtifactId", "ScreenId" });

            migrationBuilder.CreateIndex(
                name: "IX_DesignArtifactAssets_RequirementId_RequirementVersion_PayloadHash",
                table: "DesignArtifactAssets",
                columns: new[] { "RequirementId", "RequirementVersion", "PayloadHash" });

            migrationBuilder.CreateIndex(
                name: "IX_DesignArtifactAssets_Sha256",
                table: "DesignArtifactAssets",
                column: "Sha256");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "DesignArtifactAssets");

            migrationBuilder.DropColumn(
                name: "DesignArtifactHash",
                table: "VisualQaRuns");

            migrationBuilder.DropColumn(
                name: "ImagesCompared",
                table: "VisualQaRuns");

            migrationBuilder.DropColumn(
                name: "MultimodalComparisonJson",
                table: "VisualQaRuns");

            migrationBuilder.DropColumn(
                name: "ScreenResultsJson",
                table: "VisualQaRuns");

            migrationBuilder.DropColumn(
                name: "ScreensExpected",
                table: "VisualQaRuns");

            migrationBuilder.DropColumn(
                name: "ScreensVerified",
                table: "VisualQaRuns");

            migrationBuilder.DropColumn(
                name: "ArtifactBundleSha256",
                table: "ApprovedDesignArtifacts");

            migrationBuilder.DropColumn(
                name: "AssetCount",
                table: "ApprovedDesignArtifacts");

            migrationBuilder.DropColumn(
                name: "DesignVersion",
                table: "ApprovedDesignArtifacts");

            migrationBuilder.DropColumn(
                name: "HasHtmlPrototype",
                table: "ApprovedDesignArtifacts");

            migrationBuilder.DropColumn(
                name: "HasImageAssets",
                table: "ApprovedDesignArtifacts");

            migrationBuilder.DropColumn(
                name: "LocalCacheRelativeDir",
                table: "ApprovedDesignArtifacts");

            migrationBuilder.DropColumn(
                name: "ManifestJson",
                table: "ApprovedDesignArtifacts");

            migrationBuilder.DropColumn(
                name: "ManifestPath",
                table: "ApprovedDesignArtifacts");

            migrationBuilder.DropColumn(
                name: "ManifestSha256",
                table: "ApprovedDesignArtifacts");

            migrationBuilder.DropColumn(
                name: "TaskBindingsJson",
                table: "ApprovedDesignArtifacts");

            migrationBuilder.DropColumn(
                name: "TotalAssetBytes",
                table: "ApprovedDesignArtifacts");
        }
    }
}
