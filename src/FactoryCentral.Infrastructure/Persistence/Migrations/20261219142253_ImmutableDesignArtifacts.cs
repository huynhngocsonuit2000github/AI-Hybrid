using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace FactoryCentral.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class ImmutableDesignArtifacts : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "DesignArtifactId",
                table: "VisualQaRuns",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "DesignArtifactSource",
                table: "VisualQaRuns",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "DeviationsJson",
                table: "VisualQaRuns",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "VisualChecksJson",
                table: "VisualQaRuns",
                type: "TEXT",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "ApprovedDesignArtifacts",
                columns: table => new
                {
                    Id = table.Column<string>(type: "TEXT", nullable: false),
                    RequirementId = table.Column<string>(type: "TEXT", nullable: false),
                    RequirementVersion = table.Column<int>(type: "INTEGER", nullable: false),
                    PayloadHash = table.Column<string>(type: "TEXT", nullable: false),
                    ProjectId = table.Column<string>(type: "TEXT", nullable: false),
                    TargetId = table.Column<string>(type: "TEXT", nullable: false),
                    ArtifactSource = table.Column<string>(type: "TEXT", nullable: false),
                    IsUiProject = table.Column<bool>(type: "INTEGER", nullable: false),
                    UiFrameworkHint = table.Column<string>(type: "TEXT", nullable: false),
                    AppArchetype = table.Column<string>(type: "TEXT", nullable: false),
                    BrandName = table.Column<string>(type: "TEXT", nullable: false),
                    DesignIntentJson = table.Column<string>(type: "TEXT", nullable: false),
                    DesignSpecJson = table.Column<string>(type: "TEXT", nullable: false),
                    DesignSpecSha256 = table.Column<string>(type: "TEXT", nullable: false),
                    ReferenceHtml = table.Column<string>(type: "TEXT", nullable: false),
                    ReferenceHtmlSha256 = table.Column<string>(type: "TEXT", nullable: false),
                    ComponentSpecsJson = table.Column<string>(type: "TEXT", nullable: false),
                    AcceptanceCriteriaJson = table.Column<string>(type: "TEXT", nullable: false),
                    RoutesJson = table.Column<string>(type: "TEXT", nullable: false),
                    PromptGuidance = table.Column<string>(type: "TEXT", nullable: false),
                    KnowledgeCommit = table.Column<string>(type: "TEXT", nullable: false),
                    SpecPath = table.Column<string>(type: "TEXT", nullable: false),
                    ReferencePath = table.Column<string>(type: "TEXT", nullable: false),
                    CreatedAtUtc = table.Column<string>(type: "TEXT", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ApprovedDesignArtifacts", x => x.Id);
                });

            migrationBuilder.CreateIndex(
                name: "IX_ApprovedDesignArtifacts_ProjectId_CreatedAtUtc",
                table: "ApprovedDesignArtifacts",
                columns: new[] { "ProjectId", "CreatedAtUtc" });

            migrationBuilder.CreateIndex(
                name: "IX_ApprovedDesignArtifacts_RequirementId_RequirementVersion_PayloadHash",
                table: "ApprovedDesignArtifacts",
                columns: new[] { "RequirementId", "RequirementVersion", "PayloadHash" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_ApprovedDesignArtifacts_TargetId",
                table: "ApprovedDesignArtifacts",
                column: "TargetId");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "ApprovedDesignArtifacts");

            migrationBuilder.DropColumn(
                name: "DesignArtifactId",
                table: "VisualQaRuns");

            migrationBuilder.DropColumn(
                name: "DesignArtifactSource",
                table: "VisualQaRuns");

            migrationBuilder.DropColumn(
                name: "DeviationsJson",
                table: "VisualQaRuns");

            migrationBuilder.DropColumn(
                name: "VisualChecksJson",
                table: "VisualQaRuns");
        }
    }
}
