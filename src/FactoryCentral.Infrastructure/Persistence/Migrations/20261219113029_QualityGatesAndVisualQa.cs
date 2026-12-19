using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace FactoryCentral.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class QualityGatesAndVisualQa : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "BlockedReason",
                table: "TaskDeliveries",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "DeployedCommitSha",
                table: "TaskDeliveries",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "DeployedVerifiedAt",
                table: "TaskDeliveries",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "LatestGateDecision",
                table: "TaskDeliveries",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "LatestGateRunId",
                table: "TaskDeliveries",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "LatestVisualQaRunId",
                table: "TaskDeliveries",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "MaxRetryLimit",
                table: "TaskDeliveries",
                type: "INTEGER",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<string>(
                name: "PipelineStage",
                table: "TaskDeliveries",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "RetryCount",
                table: "TaskDeliveries",
                type: "INTEGER",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<string>(
                name: "DeveloperWorkerId",
                table: "PrReviews",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "FindingsJson",
                table: "PrReviews",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "PayloadHash",
                table: "PrReviews",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "PriorFindingsVerificationJson",
                table: "PrReviews",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "RequirementId",
                table: "PrReviews",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "ReviewRound",
                table: "PrReviews",
                type: "INTEGER",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<string>(
                name: "ReviewerWorkerId",
                table: "PrReviews",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "VisualQaRequired",
                table: "PrReviews",
                type: "INTEGER",
                nullable: false,
                defaultValue: false);

            migrationBuilder.CreateTable(
                name: "EngineeringFeedback",
                columns: table => new
                {
                    Id = table.Column<string>(type: "TEXT", nullable: false),
                    RepositoryId = table.Column<Guid>(type: "TEXT", nullable: true),
                    KnowledgeProjectId = table.Column<string>(type: "TEXT", nullable: true),
                    IssueKey = table.Column<string>(type: "TEXT", nullable: false),
                    TaskId = table.Column<string>(type: "TEXT", nullable: false),
                    WorkerId = table.Column<Guid>(type: "TEXT", nullable: true),
                    WorkerName = table.Column<string>(type: "TEXT", nullable: true),
                    Provider = table.Column<string>(type: "TEXT", nullable: true),
                    Category = table.Column<string>(type: "TEXT", nullable: false),
                    Severity = table.Column<string>(type: "TEXT", nullable: false),
                    Summary = table.Column<string>(type: "TEXT", nullable: false),
                    GuidanceForNextAttempt = table.Column<string>(type: "TEXT", nullable: false),
                    SourceExecutionId = table.Column<string>(type: "TEXT", nullable: true),
                    SourceFindingCode = table.Column<string>(type: "TEXT", nullable: true),
                    HeadSha = table.Column<string>(type: "TEXT", nullable: true),
                    RecurrenceCount = table.Column<int>(type: "INTEGER", nullable: false),
                    IsActive = table.Column<bool>(type: "INTEGER", nullable: false),
                    CreatedAtUtc = table.Column<string>(type: "TEXT", nullable: false),
                    UpdatedAtUtc = table.Column<string>(type: "TEXT", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_EngineeringFeedback", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "QualityGateRuns",
                columns: table => new
                {
                    Id = table.Column<string>(type: "TEXT", nullable: false),
                    TaskId = table.Column<string>(type: "TEXT", nullable: false),
                    IssueKey = table.Column<string>(type: "TEXT", nullable: false),
                    RepositoryId = table.Column<Guid>(type: "TEXT", nullable: false),
                    PrNumber = table.Column<int>(type: "INTEGER", nullable: false),
                    PrUrl = table.Column<string>(type: "TEXT", nullable: false),
                    HeadSha = table.Column<string>(type: "TEXT", nullable: false),
                    BaseSha = table.Column<string>(type: "TEXT", nullable: false),
                    RequirementId = table.Column<string>(type: "TEXT", nullable: false),
                    RequirementVersion = table.Column<int>(type: "INTEGER", nullable: false),
                    PayloadHash = table.Column<string>(type: "TEXT", nullable: false),
                    EvaluationPhase = table.Column<string>(type: "TEXT", nullable: false),
                    OverallDecision = table.Column<string>(type: "TEXT", nullable: false),
                    PipelineStage = table.Column<string>(type: "TEXT", nullable: false),
                    MergeEligible = table.Column<bool>(type: "INTEGER", nullable: false),
                    DoneEligible = table.Column<bool>(type: "INTEGER", nullable: false),
                    IsStale = table.Column<bool>(type: "INTEGER", nullable: false),
                    StaleReason = table.Column<string>(type: "TEXT", nullable: true),
                    GatesJson = table.Column<string>(type: "TEXT", nullable: false),
                    BlockingReasonsJson = table.Column<string>(type: "TEXT", nullable: false),
                    EvidenceSummaryJson = table.Column<string>(type: "TEXT", nullable: true),
                    CreatedAtUtc = table.Column<string>(type: "TEXT", nullable: false),
                    UpdatedAtUtc = table.Column<string>(type: "TEXT", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_QualityGateRuns", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "ReviewFindings",
                columns: table => new
                {
                    Id = table.Column<string>(type: "TEXT", nullable: false),
                    FindingCode = table.Column<string>(type: "TEXT", nullable: false),
                    TaskId = table.Column<string>(type: "TEXT", nullable: false),
                    IssueKey = table.Column<string>(type: "TEXT", nullable: false),
                    RepositoryId = table.Column<Guid>(type: "TEXT", nullable: false),
                    PrNumber = table.Column<int>(type: "INTEGER", nullable: false),
                    HeadSha = table.Column<string>(type: "TEXT", nullable: false),
                    BaseSha = table.Column<string>(type: "TEXT", nullable: true),
                    PrReviewId = table.Column<string>(type: "TEXT", nullable: false),
                    ReviewRound = table.Column<int>(type: "INTEGER", nullable: false),
                    AcceptanceCriterion = table.Column<string>(type: "TEXT", nullable: false),
                    Severity = table.Column<string>(type: "TEXT", nullable: false),
                    Mandatory = table.Column<bool>(type: "INTEGER", nullable: false),
                    Title = table.Column<string>(type: "TEXT", nullable: false),
                    Summary = table.Column<string>(type: "TEXT", nullable: false),
                    Evidence = table.Column<string>(type: "TEXT", nullable: false),
                    AffectedFilesJson = table.Column<string>(type: "TEXT", nullable: false),
                    ResolutionStatus = table.Column<string>(type: "TEXT", nullable: false),
                    VerificationResult = table.Column<string>(type: "TEXT", nullable: true),
                    ResolvedHeadSha = table.Column<string>(type: "TEXT", nullable: true),
                    ResolvedByExecutionId = table.Column<string>(type: "TEXT", nullable: true),
                    VerifiedByExecutionId = table.Column<string>(type: "TEXT", nullable: true),
                    VerifiedByReviewerId = table.Column<string>(type: "TEXT", nullable: true),
                    CreatedAtUtc = table.Column<string>(type: "TEXT", nullable: false),
                    UpdatedAtUtc = table.Column<string>(type: "TEXT", nullable: false),
                    ResolvedAtUtc = table.Column<string>(type: "TEXT", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ReviewFindings", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "VisualQaRuns",
                columns: table => new
                {
                    Id = table.Column<string>(type: "TEXT", nullable: false),
                    TaskId = table.Column<string>(type: "TEXT", nullable: false),
                    IssueKey = table.Column<string>(type: "TEXT", nullable: false),
                    RepositoryId = table.Column<Guid>(type: "TEXT", nullable: false),
                    ExecutionId = table.Column<string>(type: "TEXT", nullable: true),
                    PrNumber = table.Column<int>(type: "INTEGER", nullable: false),
                    HeadSha = table.Column<string>(type: "TEXT", nullable: false),
                    BaseSha = table.Column<string>(type: "TEXT", nullable: false),
                    RequirementId = table.Column<string>(type: "TEXT", nullable: false),
                    RequirementVersion = table.Column<int>(type: "INTEGER", nullable: false),
                    PayloadHash = table.Column<string>(type: "TEXT", nullable: false),
                    TargetName = table.Column<string>(type: "TEXT", nullable: false),
                    KnowledgeCommit = table.Column<string>(type: "TEXT", nullable: false),
                    SpecSha256 = table.Column<string>(type: "TEXT", nullable: false),
                    ReferenceSha256 = table.Column<string>(type: "TEXT", nullable: false),
                    VerifierScriptSha256 = table.Column<string>(type: "TEXT", nullable: true),
                    DeveloperWorkerId = table.Column<string>(type: "TEXT", nullable: false),
                    ReviewerId = table.Column<string>(type: "TEXT", nullable: false),
                    IndependentReview = table.Column<bool>(type: "INTEGER", nullable: false),
                    Status = table.Column<string>(type: "TEXT", nullable: false),
                    TotalCases = table.Column<int>(type: "INTEGER", nullable: false),
                    PassedCases = table.Column<int>(type: "INTEGER", nullable: false),
                    FailedCases = table.Column<int>(type: "INTEGER", nullable: false),
                    ArtifactDir = table.Column<string>(type: "TEXT", nullable: true),
                    ScreenshotManifestJson = table.Column<string>(type: "TEXT", nullable: false),
                    Summary = table.Column<string>(type: "TEXT", nullable: true),
                    FailureReasonsJson = table.Column<string>(type: "TEXT", nullable: false),
                    ConsoleErrorsJson = table.Column<string>(type: "TEXT", nullable: true),
                    ApiFailuresJson = table.Column<string>(type: "TEXT", nullable: true),
                    IsStale = table.Column<bool>(type: "INTEGER", nullable: false),
                    StaleReason = table.Column<string>(type: "TEXT", nullable: true),
                    CreatedAtUtc = table.Column<string>(type: "TEXT", nullable: false),
                    CompletedAtUtc = table.Column<string>(type: "TEXT", nullable: true),
                    UpdatedAtUtc = table.Column<string>(type: "TEXT", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_VisualQaRuns", x => x.Id);
                });

            migrationBuilder.CreateIndex(
                name: "IX_EngineeringFeedback_IssueKey_Category",
                table: "EngineeringFeedback",
                columns: new[] { "IssueKey", "Category" });

            migrationBuilder.CreateIndex(
                name: "IX_EngineeringFeedback_RepositoryId_IsActive_UpdatedAtUtc",
                table: "EngineeringFeedback",
                columns: new[] { "RepositoryId", "IsActive", "UpdatedAtUtc" });

            migrationBuilder.CreateIndex(
                name: "IX_QualityGateRuns_IssueKey_CreatedAtUtc",
                table: "QualityGateRuns",
                columns: new[] { "IssueKey", "CreatedAtUtc" });

            migrationBuilder.CreateIndex(
                name: "IX_QualityGateRuns_OverallDecision",
                table: "QualityGateRuns",
                column: "OverallDecision");

            migrationBuilder.CreateIndex(
                name: "IX_QualityGateRuns_TaskId_HeadSha",
                table: "QualityGateRuns",
                columns: new[] { "TaskId", "HeadSha" });

            migrationBuilder.CreateIndex(
                name: "IX_ReviewFindings_ResolutionStatus",
                table: "ReviewFindings",
                column: "ResolutionStatus");

            migrationBuilder.CreateIndex(
                name: "IX_ReviewFindings_TaskId_FindingCode",
                table: "ReviewFindings",
                columns: new[] { "TaskId", "FindingCode" });

            migrationBuilder.CreateIndex(
                name: "IX_ReviewFindings_TaskId_HeadSha",
                table: "ReviewFindings",
                columns: new[] { "TaskId", "HeadSha" });

            migrationBuilder.CreateIndex(
                name: "IX_ReviewFindings_TaskId_ReviewRound",
                table: "ReviewFindings",
                columns: new[] { "TaskId", "ReviewRound" });

            migrationBuilder.CreateIndex(
                name: "IX_VisualQaRuns_IssueKey_CreatedAtUtc",
                table: "VisualQaRuns",
                columns: new[] { "IssueKey", "CreatedAtUtc" });

            migrationBuilder.CreateIndex(
                name: "IX_VisualQaRuns_Status",
                table: "VisualQaRuns",
                column: "Status");

            migrationBuilder.CreateIndex(
                name: "IX_VisualQaRuns_TaskId_HeadSha",
                table: "VisualQaRuns",
                columns: new[] { "TaskId", "HeadSha" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "EngineeringFeedback");

            migrationBuilder.DropTable(
                name: "QualityGateRuns");

            migrationBuilder.DropTable(
                name: "ReviewFindings");

            migrationBuilder.DropTable(
                name: "VisualQaRuns");

            migrationBuilder.DropColumn(
                name: "BlockedReason",
                table: "TaskDeliveries");

            migrationBuilder.DropColumn(
                name: "DeployedCommitSha",
                table: "TaskDeliveries");

            migrationBuilder.DropColumn(
                name: "DeployedVerifiedAt",
                table: "TaskDeliveries");

            migrationBuilder.DropColumn(
                name: "LatestGateDecision",
                table: "TaskDeliveries");

            migrationBuilder.DropColumn(
                name: "LatestGateRunId",
                table: "TaskDeliveries");

            migrationBuilder.DropColumn(
                name: "LatestVisualQaRunId",
                table: "TaskDeliveries");

            migrationBuilder.DropColumn(
                name: "MaxRetryLimit",
                table: "TaskDeliveries");

            migrationBuilder.DropColumn(
                name: "PipelineStage",
                table: "TaskDeliveries");

            migrationBuilder.DropColumn(
                name: "RetryCount",
                table: "TaskDeliveries");

            migrationBuilder.DropColumn(
                name: "DeveloperWorkerId",
                table: "PrReviews");

            migrationBuilder.DropColumn(
                name: "FindingsJson",
                table: "PrReviews");

            migrationBuilder.DropColumn(
                name: "PayloadHash",
                table: "PrReviews");

            migrationBuilder.DropColumn(
                name: "PriorFindingsVerificationJson",
                table: "PrReviews");

            migrationBuilder.DropColumn(
                name: "RequirementId",
                table: "PrReviews");

            migrationBuilder.DropColumn(
                name: "ReviewRound",
                table: "PrReviews");

            migrationBuilder.DropColumn(
                name: "ReviewerWorkerId",
                table: "PrReviews");

            migrationBuilder.DropColumn(
                name: "VisualQaRequired",
                table: "PrReviews");
        }
    }
}
