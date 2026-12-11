using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace FactoryCentral.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class InitialCreate : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "Activity",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "TEXT", nullable: false),
                    WorkerId = table.Column<Guid>(type: "TEXT", nullable: true),
                    ExecutionId = table.Column<Guid>(type: "TEXT", nullable: true),
                    Kind = table.Column<string>(type: "TEXT", maxLength: 64, nullable: false),
                    Message = table.Column<string>(type: "TEXT", nullable: false),
                    TimestampUtc = table.Column<long>(type: "INTEGER", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_Activity", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "Admins",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "TEXT", nullable: false),
                    Username = table.Column<string>(type: "TEXT", maxLength: 64, nullable: false),
                    PasswordHash = table.Column<string>(type: "TEXT", nullable: false),
                    CreatedAtUtc = table.Column<long>(type: "INTEGER", nullable: false),
                    LastLoginAtUtc = table.Column<long>(type: "INTEGER", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_Admins", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "AgentRuns",
                columns: table => new
                {
                    RunId = table.Column<Guid>(type: "TEXT", nullable: false),
                    TaskId = table.Column<string>(type: "TEXT", nullable: false),
                    IssueKey = table.Column<string>(type: "TEXT", nullable: false),
                    PreparationCorrelationId = table.Column<string>(type: "TEXT", nullable: false),
                    WorkerId = table.Column<Guid>(type: "TEXT", nullable: false),
                    RepositoryId = table.Column<Guid>(type: "TEXT", nullable: false),
                    CheckoutPath = table.Column<string>(type: "TEXT", nullable: false),
                    Branch = table.Column<string>(type: "TEXT", nullable: false),
                    Status = table.Column<string>(type: "TEXT", nullable: false),
                    CreatedAt = table.Column<string>(type: "TEXT", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_AgentRuns", x => x.RunId);
                });

            migrationBuilder.CreateTable(
                name: "AiAccounts",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "TEXT", nullable: false),
                    DisplayName = table.Column<string>(type: "TEXT", maxLength: 120, nullable: false),
                    Provider = table.Column<string>(type: "TEXT", maxLength: 40, nullable: false),
                    SubscriptionType = table.Column<string>(type: "TEXT", maxLength: 100, nullable: true),
                    AccountEmail = table.Column<string>(type: "TEXT", maxLength: 254, nullable: true),
                    SupportedModelsJson = table.Column<string>(type: "TEXT", nullable: false),
                    DefaultModel = table.Column<string>(type: "TEXT", nullable: true),
                    DefaultEffort = table.Column<string>(type: "TEXT", nullable: true),
                    MaxConcurrentExecutions = table.Column<int>(type: "INTEGER", nullable: false),
                    AuthStatus = table.Column<string>(type: "TEXT", maxLength: 40, nullable: false),
                    LastVerifiedAtUtc = table.Column<long>(type: "INTEGER", nullable: true),
                    IsEnabled = table.Column<bool>(type: "INTEGER", nullable: false),
                    CooldownUntilUtc = table.Column<long>(type: "INTEGER", nullable: true),
                    CooldownReason = table.Column<string>(type: "TEXT", nullable: true),
                    Notes = table.Column<string>(type: "TEXT", nullable: true),
                    CreatedAtUtc = table.Column<long>(type: "INTEGER", nullable: false),
                    UpdatedAtUtc = table.Column<long>(type: "INTEGER", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_AiAccounts", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "AiAccountWorkerLinks",
                columns: table => new
                {
                    AccountId = table.Column<Guid>(type: "TEXT", nullable: false),
                    WorkerId = table.Column<Guid>(type: "TEXT", nullable: false),
                    IsPrimary = table.Column<bool>(type: "INTEGER", nullable: false),
                    LinkedAtUtc = table.Column<long>(type: "INTEGER", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_AiAccountWorkerLinks", x => new { x.AccountId, x.WorkerId });
                });

            migrationBuilder.CreateTable(
                name: "AiQuotaSnapshots",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "TEXT", nullable: false),
                    AccountId = table.Column<Guid>(type: "TEXT", nullable: true),
                    WorkerId = table.Column<Guid>(type: "TEXT", nullable: true),
                    Provider = table.Column<string>(type: "TEXT", nullable: false),
                    DataSource = table.Column<string>(type: "TEXT", nullable: false),
                    RequestsUsed = table.Column<long>(type: "INTEGER", nullable: true),
                    RequestsLimit = table.Column<long>(type: "INTEGER", nullable: true),
                    TokensInput = table.Column<long>(type: "INTEGER", nullable: true),
                    TokensOutput = table.Column<long>(type: "INTEGER", nullable: true),
                    PrimaryRemainingPercent = table.Column<double>(type: "REAL", nullable: true),
                    SecondaryRemainingPercent = table.Column<double>(type: "REAL", nullable: true),
                    CreditsBalance = table.Column<decimal>(type: "TEXT", nullable: true),
                    PrimaryResetAtUtc = table.Column<long>(type: "INTEGER", nullable: true),
                    SecondaryResetAtUtc = table.Column<long>(type: "INTEGER", nullable: true),
                    RateLimitStatus = table.Column<string>(type: "TEXT", nullable: false),
                    DiagnosticMessage = table.Column<string>(type: "TEXT", nullable: true),
                    RawSummaryJson = table.Column<string>(type: "TEXT", nullable: true),
                    CapturedAtUtc = table.Column<long>(type: "INTEGER", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_AiQuotaSnapshots", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "AiUsageLedger",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "TEXT", nullable: false),
                    AccountId = table.Column<Guid>(type: "TEXT", nullable: true),
                    WorkerId = table.Column<Guid>(type: "TEXT", nullable: true),
                    ExecutionId = table.Column<string>(type: "TEXT", nullable: true),
                    Provider = table.Column<string>(type: "TEXT", nullable: false),
                    Model = table.Column<string>(type: "TEXT", nullable: true),
                    Effort = table.Column<string>(type: "TEXT", nullable: true),
                    InputTokens = table.Column<long>(type: "INTEGER", nullable: false),
                    OutputTokens = table.Column<long>(type: "INTEGER", nullable: false),
                    RequestCount = table.Column<int>(type: "INTEGER", nullable: false),
                    DataSource = table.Column<string>(type: "TEXT", nullable: false),
                    RecordedAtUtc = table.Column<long>(type: "INTEGER", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_AiUsageLedger", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "ExecutionChangeSummaries",
                columns: table => new
                {
                    Id = table.Column<string>(type: "TEXT", nullable: false),
                    ExecutionId = table.Column<string>(type: "TEXT", nullable: false),
                    TaskId = table.Column<string>(type: "TEXT", nullable: false),
                    IssueKey = table.Column<string>(type: "TEXT", nullable: false),
                    RepositoryId = table.Column<Guid>(type: "TEXT", nullable: false),
                    ExecutionType = table.Column<string>(type: "TEXT", nullable: false),
                    PrNumber = table.Column<int>(type: "INTEGER", nullable: true),
                    PrUrl = table.Column<string>(type: "TEXT", nullable: true),
                    PrHeadSha = table.Column<string>(type: "TEXT", nullable: true),
                    CommitSha = table.Column<string>(type: "TEXT", nullable: true),
                    JiraIssueKey = table.Column<string>(type: "TEXT", nullable: false),
                    SummaryJson = table.Column<string>(type: "TEXT", nullable: false),
                    SummarySource = table.Column<string>(type: "TEXT", nullable: false),
                    CreatedAt = table.Column<string>(type: "TEXT", nullable: false),
                    UpdatedAt = table.Column<string>(type: "TEXT", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ExecutionChangeSummaries", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "GitHubCredentials",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "TEXT", nullable: false),
                    Name = table.Column<string>(type: "TEXT", maxLength: 100, nullable: false),
                    Username = table.Column<string>(type: "TEXT", maxLength: 100, nullable: false),
                    ProtectedToken = table.Column<string>(type: "TEXT", nullable: false),
                    AuthStatus = table.Column<string>(type: "TEXT", nullable: false),
                    CheckedAt = table.Column<string>(type: "TEXT", nullable: true),
                    Detail = table.Column<string>(type: "TEXT", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_GitHubCredentials", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "IncomingRequirements",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "TEXT", nullable: false),
                    RequirementId = table.Column<string>(type: "TEXT", nullable: false),
                    Version = table.Column<int>(type: "INTEGER", nullable: false),
                    ProjectId = table.Column<string>(type: "TEXT", nullable: false),
                    SchemaVersion = table.Column<string>(type: "TEXT", nullable: false),
                    SourceRepository = table.Column<string>(type: "TEXT", nullable: false),
                    SourceCommit = table.Column<string>(type: "TEXT", nullable: false),
                    KnowledgeRevision = table.Column<int>(type: "INTEGER", nullable: false),
                    Title = table.Column<string>(type: "TEXT", nullable: false),
                    PayloadJson = table.Column<string>(type: "TEXT", nullable: false),
                    PayloadHash = table.Column<string>(type: "TEXT", nullable: false),
                    ApprovalJson = table.Column<string>(type: "TEXT", nullable: false),
                    GitHubPath = table.Column<string>(type: "TEXT", nullable: false),
                    GitHubCommitSha = table.Column<string>(type: "TEXT", nullable: false),
                    GitHubBlobUrl = table.Column<string>(type: "TEXT", nullable: false),
                    PublisherIdentity = table.Column<string>(type: "TEXT", nullable: true),
                    ProvenanceVerified = table.Column<bool>(type: "INTEGER", nullable: false),
                    ProvenanceDetail = table.Column<string>(type: "TEXT", nullable: true),
                    ValidationStatus = table.Column<string>(type: "TEXT", nullable: false),
                    ValidationErrorsJson = table.Column<string>(type: "TEXT", nullable: false),
                    ProcessingState = table.Column<string>(type: "TEXT", nullable: false),
                    SupersededByVersion = table.Column<int>(type: "INTEGER", nullable: true),
                    SupersedesVersion = table.Column<int>(type: "INTEGER", nullable: true),
                    TaskCount = table.Column<int>(type: "INTEGER", nullable: false),
                    AttemptCount = table.Column<int>(type: "INTEGER", nullable: false),
                    NextRetryAtUtc = table.Column<long>(type: "INTEGER", nullable: true),
                    LastError = table.Column<string>(type: "TEXT", nullable: true),
                    DiscoveredAtUtc = table.Column<long>(type: "INTEGER", nullable: false),
                    CompletedAtUtc = table.Column<long>(type: "INTEGER", nullable: true),
                    UpdatedAtUtc = table.Column<long>(type: "INTEGER", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_IncomingRequirements", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "IntakeLogs",
                columns: table => new
                {
                    Id = table.Column<long>(type: "INTEGER", nullable: false)
                        .Annotation("Sqlite:Autoincrement", true),
                    Timestamp = table.Column<string>(type: "TEXT", nullable: false),
                    Level = table.Column<string>(type: "TEXT", nullable: false),
                    CorrelationId = table.Column<string>(type: "TEXT", nullable: false),
                    IssueKey = table.Column<string>(type: "TEXT", nullable: true),
                    Outcome = table.Column<string>(type: "TEXT", nullable: false),
                    Message = table.Column<string>(type: "TEXT", nullable: false),
                    Success = table.Column<bool>(type: "INTEGER", nullable: false),
                    Description = table.Column<string>(type: "TEXT", nullable: true),
                    WorkerEventJson = table.Column<string>(type: "TEXT", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_IntakeLogs", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "JiraDependencyStates",
                columns: table => new
                {
                    IssueKey = table.Column<string>(type: "TEXT", nullable: false),
                    JiraStatus = table.Column<string>(type: "TEXT", nullable: true),
                    LabelsJson = table.Column<string>(type: "TEXT", nullable: false),
                    IsCodeTask = table.Column<bool>(type: "INTEGER", nullable: true),
                    IsAccessible = table.Column<bool>(type: "INTEGER", nullable: false),
                    LastError = table.Column<string>(type: "TEXT", nullable: true),
                    SyncedAt = table.Column<string>(type: "TEXT", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_JiraDependencyStates", x => x.IssueKey);
                });

            migrationBuilder.CreateTable(
                name: "JiraTasks",
                columns: table => new
                {
                    Id = table.Column<string>(type: "TEXT", maxLength: 64, nullable: false),
                    JiraSite = table.Column<string>(type: "TEXT", nullable: false),
                    IssueId = table.Column<string>(type: "TEXT", nullable: false),
                    IssueKey = table.Column<string>(type: "TEXT", maxLength: 128, nullable: false),
                    Summary = table.Column<string>(type: "TEXT", nullable: false),
                    JiraStatus = table.Column<string>(type: "TEXT", nullable: false),
                    Priority = table.Column<string>(type: "TEXT", nullable: true),
                    ReceivedAt = table.Column<string>(type: "TEXT", nullable: false),
                    LastReceivedAt = table.Column<string>(type: "TEXT", nullable: false),
                    ProcessingStatus = table.Column<string>(type: "TEXT", nullable: false),
                    JiraUpdatedAt = table.Column<string>(type: "TEXT", nullable: false),
                    LastUpdatedAt = table.Column<string>(type: "TEXT", nullable: true),
                    PayloadJson = table.Column<string>(type: "TEXT", nullable: false),
                    LifecycleStatus = table.Column<string>(type: "TEXT", nullable: true),
                    LifecycleLabel = table.Column<string>(type: "TEXT", nullable: true),
                    LifecycleReason = table.Column<string>(type: "TEXT", nullable: true),
                    LifecyclePrUrl = table.Column<string>(type: "TEXT", nullable: true),
                    LifecycleExecutionId = table.Column<string>(type: "TEXT", nullable: true),
                    LifecycleWorkerName = table.Column<string>(type: "TEXT", nullable: true),
                    LifecycleComment = table.Column<string>(type: "TEXT", nullable: true),
                    LifecycleVersion = table.Column<long>(type: "INTEGER", nullable: false),
                    JiraSyncedVersion = table.Column<long>(type: "INTEGER", nullable: false),
                    JiraSyncError = table.Column<string>(type: "TEXT", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_JiraTasks", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "MergeReservations",
                columns: table => new
                {
                    Resource = table.Column<string>(type: "TEXT", nullable: false),
                    ExpectedSha = table.Column<string>(type: "TEXT", nullable: false),
                    CreatedAt = table.Column<string>(type: "TEXT", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_MergeReservations", x => x.Resource);
                });

            migrationBuilder.CreateTable(
                name: "PrConflicts",
                columns: table => new
                {
                    Id = table.Column<string>(type: "TEXT", nullable: false),
                    TaskId = table.Column<string>(type: "TEXT", nullable: false),
                    IssueKey = table.Column<string>(type: "TEXT", nullable: false),
                    RepositoryId = table.Column<Guid>(type: "TEXT", nullable: false),
                    PrNumber = table.Column<int>(type: "INTEGER", nullable: false),
                    PrUrl = table.Column<string>(type: "TEXT", nullable: false),
                    Branch = table.Column<string>(type: "TEXT", nullable: false),
                    BaseBranch = table.Column<string>(type: "TEXT", nullable: false),
                    HeadSha = table.Column<string>(type: "TEXT", nullable: false),
                    BaseSha = table.Column<string>(type: "TEXT", nullable: false),
                    Status = table.Column<string>(type: "TEXT", nullable: false),
                    AttemptCount = table.Column<int>(type: "INTEGER", nullable: false),
                    ExecutionId = table.Column<string>(type: "TEXT", nullable: true),
                    ConflictingFilesJson = table.Column<string>(type: "TEXT", nullable: false),
                    ErrorMessage = table.Column<string>(type: "TEXT", nullable: true),
                    JiraSyncedAt = table.Column<string>(type: "TEXT", nullable: true),
                    CreatedAt = table.Column<string>(type: "TEXT", nullable: false),
                    UpdatedAt = table.Column<string>(type: "TEXT", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_PrConflicts", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "Projects",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "TEXT", nullable: false),
                    Name = table.Column<string>(type: "TEXT", maxLength: 80, nullable: false),
                    GitHubUrl = table.Column<string>(type: "TEXT", maxLength: 500, nullable: false),
                    DefaultBranch = table.Column<string>(type: "TEXT", maxLength: 160, nullable: false),
                    JiraProjectKey = table.Column<string>(type: "TEXT", maxLength: 64, nullable: false),
                    CredentialId = table.Column<Guid>(type: "TEXT", nullable: true),
                    AccessMode = table.Column<string>(type: "TEXT", maxLength: 40, nullable: false),
                    WorkspaceStrategy = table.Column<string>(type: "TEXT", maxLength: 40, nullable: false),
                    PreferredProvider = table.Column<string>(type: "TEXT", nullable: true),
                    PreferredModel = table.Column<string>(type: "TEXT", nullable: true),
                    BuildCommand = table.Column<string>(type: "TEXT", nullable: true),
                    TestCommand = table.Column<string>(type: "TEXT", nullable: true),
                    MaxConcurrency = table.Column<int>(type: "INTEGER", nullable: false),
                    IsExecutionEnabled = table.Column<bool>(type: "INTEGER", nullable: false),
                    ProtectedLegacyToken = table.Column<string>(type: "TEXT", nullable: true),
                    PermissionStatus = table.Column<string>(type: "TEXT", nullable: true),
                    PermissionDetail = table.Column<string>(type: "TEXT", nullable: true),
                    PermissionCheckedAt = table.Column<string>(type: "TEXT", nullable: true),
                    CreatedAtUtc = table.Column<long>(type: "INTEGER", nullable: false),
                    UpdatedAtUtc = table.Column<long>(type: "INTEGER", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_Projects", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "ProjectWorkerAssignments",
                columns: table => new
                {
                    ProjectId = table.Column<Guid>(type: "TEXT", nullable: false),
                    WorkerId = table.Column<Guid>(type: "TEXT", nullable: false),
                    PriorityOverride = table.Column<int>(type: "INTEGER", nullable: true),
                    AssignedAtUtc = table.Column<long>(type: "INTEGER", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ProjectWorkerAssignments", x => new { x.ProjectId, x.WorkerId });
                });

            migrationBuilder.CreateTable(
                name: "PrReviews",
                columns: table => new
                {
                    Id = table.Column<string>(type: "TEXT", nullable: false),
                    TaskId = table.Column<string>(type: "TEXT", nullable: false),
                    IssueKey = table.Column<string>(type: "TEXT", nullable: false),
                    RepositoryId = table.Column<Guid>(type: "TEXT", nullable: false),
                    PrNumber = table.Column<int>(type: "INTEGER", nullable: false),
                    PrUrl = table.Column<string>(type: "TEXT", nullable: false),
                    Branch = table.Column<string>(type: "TEXT", nullable: false),
                    BaseBranch = table.Column<string>(type: "TEXT", nullable: false),
                    HeadSha = table.Column<string>(type: "TEXT", nullable: false),
                    Status = table.Column<string>(type: "TEXT", nullable: false),
                    Verdict = table.Column<string>(type: "TEXT", nullable: true),
                    ReviewComment = table.Column<string>(type: "TEXT", nullable: true),
                    WorkerName = table.Column<string>(type: "TEXT", nullable: true),
                    ExecutionId = table.Column<string>(type: "TEXT", nullable: true),
                    GitHubCommentedAt = table.Column<string>(type: "TEXT", nullable: true),
                    JiraSyncedAt = table.Column<string>(type: "TEXT", nullable: true),
                    CreatedAt = table.Column<string>(type: "TEXT", nullable: false),
                    UpdatedAt = table.Column<string>(type: "TEXT", nullable: false),
                    FixStatus = table.Column<string>(type: "TEXT", nullable: true),
                    FixExecutionId = table.Column<string>(type: "TEXT", nullable: true),
                    FixSyncedAt = table.Column<string>(type: "TEXT", nullable: true),
                    BaseSha = table.Column<string>(type: "TEXT", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_PrReviews", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "RequirementJiraMappings",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "TEXT", nullable: false),
                    ProjectId = table.Column<string>(type: "TEXT", nullable: false),
                    JiraProjectKey = table.Column<string>(type: "TEXT", nullable: false),
                    EpicIssueType = table.Column<string>(type: "TEXT", nullable: false),
                    TaskIssueType = table.Column<string>(type: "TEXT", nullable: false),
                    StoryIssueType = table.Column<string>(type: "TEXT", nullable: false),
                    SubTaskIssueType = table.Column<string>(type: "TEXT", nullable: false),
                    ComponentsJson = table.Column<string>(type: "TEXT", nullable: false),
                    LabelsJson = table.Column<string>(type: "TEXT", nullable: false),
                    InitialStatus = table.Column<string>(type: "TEXT", nullable: false),
                    DependencyLinkType = table.Column<string>(type: "TEXT", nullable: false),
                    ReadyForAiStatus = table.Column<string>(type: "TEXT", nullable: false),
                    ReadyForAiLabel = table.Column<string>(type: "TEXT", nullable: false),
                    CorrelationLabelPrefix = table.Column<string>(type: "TEXT", nullable: false),
                    CorrelationFieldId = table.Column<string>(type: "TEXT", nullable: true),
                    CreateParentEpic = table.Column<bool>(type: "INTEGER", nullable: false),
                    IsActive = table.Column<bool>(type: "INTEGER", nullable: false),
                    ValidatedAtUtc = table.Column<long>(type: "INTEGER", nullable: true),
                    ValidationDetail = table.Column<string>(type: "TEXT", nullable: true),
                    UpdatedAtUtc = table.Column<long>(type: "INTEGER", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_RequirementJiraMappings", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "RequirementJiraTickets",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "TEXT", nullable: false),
                    RequirementId = table.Column<string>(type: "TEXT", nullable: false),
                    RequirementVersion = table.Column<int>(type: "INTEGER", nullable: false),
                    ProjectId = table.Column<string>(type: "TEXT", nullable: false),
                    TaskId = table.Column<string>(type: "TEXT", nullable: false),
                    CorrelationKey = table.Column<string>(type: "TEXT", nullable: false),
                    JiraIssueId = table.Column<string>(type: "TEXT", nullable: false),
                    JiraIssueKey = table.Column<string>(type: "TEXT", nullable: false),
                    JiraBrowseUrl = table.Column<string>(type: "TEXT", nullable: false),
                    IssueType = table.Column<string>(type: "TEXT", nullable: false),
                    InitialStatus = table.Column<string>(type: "TEXT", nullable: false),
                    CreatedAtUtc = table.Column<long>(type: "INTEGER", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_RequirementJiraTickets", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "RequirementSources",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "TEXT", nullable: false),
                    RepoOwner = table.Column<string>(type: "TEXT", nullable: false),
                    RepoName = table.Column<string>(type: "TEXT", nullable: false),
                    Branch = table.Column<string>(type: "TEXT", nullable: false),
                    ApprovedPathPrefix = table.Column<string>(type: "TEXT", nullable: false),
                    AuthorizedPublishersJson = table.Column<string>(type: "TEXT", nullable: false),
                    RequireCommitSignature = table.Column<bool>(type: "INTEGER", nullable: false),
                    PollingIntervalSeconds = table.Column<int>(type: "INTEGER", nullable: false),
                    IsEnabled = table.Column<bool>(type: "INTEGER", nullable: false),
                    CredentialId = table.Column<Guid>(type: "TEXT", nullable: true),
                    LastPolledAtUtc = table.Column<long>(type: "INTEGER", nullable: true),
                    LastSuccessfulSyncAtUtc = table.Column<long>(type: "INTEGER", nullable: true),
                    NextScheduledSyncAtUtc = table.Column<long>(type: "INTEGER", nullable: true),
                    LastPolledCommitSha = table.Column<string>(type: "TEXT", nullable: true),
                    LastError = table.Column<string>(type: "TEXT", nullable: true),
                    UpdatedAtUtc = table.Column<long>(type: "INTEGER", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_RequirementSources", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "RequirementSyncEvents",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "TEXT", nullable: false),
                    RequirementId = table.Column<string>(type: "TEXT", nullable: false),
                    RequirementVersion = table.Column<int>(type: "INTEGER", nullable: false),
                    EventType = table.Column<string>(type: "TEXT", nullable: false),
                    State = table.Column<string>(type: "TEXT", nullable: false),
                    Message = table.Column<string>(type: "TEXT", nullable: false),
                    ReceiptJson = table.Column<string>(type: "TEXT", nullable: true),
                    CreatedAtUtc = table.Column<long>(type: "INTEGER", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_RequirementSyncEvents", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "Settings",
                columns: table => new
                {
                    Key = table.Column<string>(type: "TEXT", maxLength: 64, nullable: false),
                    Value = table.Column<string>(type: "TEXT", nullable: false),
                    UpdatedAtUtc = table.Column<long>(type: "INTEGER", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_Settings", x => x.Key);
                });

            migrationBuilder.CreateTable(
                name: "TaskDeliveries",
                columns: table => new
                {
                    TaskId = table.Column<string>(type: "TEXT", nullable: false),
                    IssueKey = table.Column<string>(type: "TEXT", nullable: false),
                    WorkerId = table.Column<Guid>(type: "TEXT", nullable: false),
                    RepositoryId = table.Column<Guid>(type: "TEXT", nullable: false),
                    PreparationCorrelationId = table.Column<string>(type: "TEXT", nullable: false),
                    AgentRunId = table.Column<Guid>(type: "TEXT", nullable: false),
                    Branch = table.Column<string>(type: "TEXT", nullable: false),
                    CommitSha = table.Column<string>(type: "TEXT", nullable: false),
                    RemoteCommitSha = table.Column<string>(type: "TEXT", nullable: false),
                    PrUrl = table.Column<string>(type: "TEXT", nullable: false),
                    PrNumber = table.Column<int>(type: "INTEGER", nullable: false),
                    CreatedAt = table.Column<string>(type: "TEXT", nullable: false),
                    MergedAt = table.Column<string>(type: "TEXT", nullable: true),
                    ClosedWithoutMergeAt = table.Column<string>(type: "TEXT", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_TaskDeliveries", x => x.TaskId);
                });

            migrationBuilder.CreateTable(
                name: "TaskDependencies",
                columns: table => new
                {
                    Id = table.Column<string>(type: "TEXT", nullable: false),
                    IssueKey = table.Column<string>(type: "TEXT", nullable: false),
                    DependsOnIssueKey = table.Column<string>(type: "TEXT", nullable: false),
                    LinkType = table.Column<string>(type: "TEXT", nullable: false),
                    Source = table.Column<string>(type: "TEXT", nullable: false),
                    CreatedAt = table.Column<string>(type: "TEXT", nullable: false),
                    UpdatedAt = table.Column<string>(type: "TEXT", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_TaskDependencies", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "TaskExecutions",
                columns: table => new
                {
                    ExecutionId = table.Column<string>(type: "TEXT", maxLength: 64, nullable: false),
                    TaskId = table.Column<string>(type: "TEXT", nullable: false),
                    IssueKey = table.Column<string>(type: "TEXT", nullable: false),
                    WorkerId = table.Column<Guid>(type: "TEXT", nullable: true),
                    WorkerName = table.Column<string>(type: "TEXT", nullable: true),
                    RepositoryId = table.Column<Guid>(type: "TEXT", nullable: true),
                    RepositoryName = table.Column<string>(type: "TEXT", nullable: true),
                    AiAccountId = table.Column<Guid>(type: "TEXT", nullable: true),
                    Provider = table.Column<string>(type: "TEXT", nullable: false),
                    Verification = table.Column<string>(type: "TEXT", nullable: true),
                    TimeoutSeconds = table.Column<int>(type: "INTEGER", nullable: false),
                    ApproveWithoutChecks = table.Column<bool>(type: "INTEGER", nullable: false),
                    DraftPr = table.Column<bool>(type: "INTEGER", nullable: false),
                    Status = table.Column<string>(type: "TEXT", nullable: false),
                    Stage = table.Column<string>(type: "TEXT", nullable: false),
                    CheckoutPath = table.Column<string>(type: "TEXT", nullable: true),
                    Branch = table.Column<string>(type: "TEXT", nullable: true),
                    PreparationCorrelationId = table.Column<string>(type: "TEXT", nullable: true),
                    AgentRunId = table.Column<Guid>(type: "TEXT", nullable: true),
                    CommitSha = table.Column<string>(type: "TEXT", nullable: true),
                    RemoteCommitSha = table.Column<string>(type: "TEXT", nullable: true),
                    PrUrl = table.Column<string>(type: "TEXT", nullable: true),
                    PrNumber = table.Column<int>(type: "INTEGER", nullable: true),
                    BuildStatus = table.Column<string>(type: "TEXT", nullable: true),
                    TestStatus = table.Column<string>(type: "TEXT", nullable: true),
                    ErrorMessage = table.Column<string>(type: "TEXT", nullable: true),
                    Logs = table.Column<string>(type: "TEXT", nullable: false),
                    JiraClaimedAt = table.Column<string>(type: "TEXT", nullable: true),
                    JiraSyncedAt = table.Column<string>(type: "TEXT", nullable: true),
                    CreatedAt = table.Column<string>(type: "TEXT", nullable: false),
                    StartedAt = table.Column<string>(type: "TEXT", nullable: true),
                    FinishedAt = table.Column<string>(type: "TEXT", nullable: true),
                    UpdatedAt = table.Column<string>(type: "TEXT", nullable: false),
                    ExecutionType = table.Column<string>(type: "TEXT", nullable: false),
                    BaseBranch = table.Column<string>(type: "TEXT", nullable: true),
                    ExpectedHeadSha = table.Column<string>(type: "TEXT", nullable: true),
                    BaseSha = table.Column<string>(type: "TEXT", nullable: true),
                    ConflictingFilesJson = table.Column<string>(type: "TEXT", nullable: true),
                    AttemptCount = table.Column<int>(type: "INTEGER", nullable: false),
                    Priority = table.Column<int>(type: "INTEGER", nullable: true),
                    AiSelectionJson = table.Column<string>(type: "TEXT", nullable: true),
                    JobIdentity = table.Column<string>(type: "TEXT", nullable: true),
                    ProviderFailure = table.Column<string>(type: "TEXT", nullable: true),
                    JobPayloadJson = table.Column<string>(type: "TEXT", nullable: true),
                    JobResultJson = table.Column<string>(type: "TEXT", nullable: true),
                    DependencyStatus = table.Column<string>(type: "TEXT", nullable: true),
                    BlockingIssueKeysJson = table.Column<string>(type: "TEXT", nullable: true),
                    DependencyDetail = table.Column<string>(type: "TEXT", nullable: true),
                    ScheduledForUtc = table.Column<string>(type: "TEXT", nullable: true),
                    DispatchBlockedReason = table.Column<string>(type: "TEXT", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_TaskExecutions", x => x.ExecutionId);
                });

            migrationBuilder.CreateTable(
                name: "WorkerClaims",
                columns: table => new
                {
                    WorkerId = table.Column<Guid>(type: "TEXT", nullable: false),
                    OwnerKind = table.Column<string>(type: "TEXT", maxLength: 64, nullable: false),
                    OwnerId = table.Column<Guid>(type: "TEXT", nullable: false),
                    AcquiredAtUtc = table.Column<long>(type: "INTEGER", nullable: false),
                    HeartbeatAtUtc = table.Column<long>(type: "INTEGER", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_WorkerClaims", x => x.WorkerId);
                });

            migrationBuilder.CreateTable(
                name: "WorkerOperations",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "TEXT", nullable: false),
                    WorkerId = table.Column<Guid>(type: "TEXT", nullable: true),
                    InstallationId = table.Column<string>(type: "TEXT", maxLength: 64, nullable: false),
                    Action = table.Column<string>(type: "TEXT", maxLength: 64, nullable: false),
                    IdempotencyKey = table.Column<string>(type: "TEXT", maxLength: 128, nullable: false),
                    RequestFingerprint = table.Column<string>(type: "TEXT", nullable: false),
                    ProgressStep = table.Column<string>(type: "TEXT", nullable: false),
                    State = table.Column<string>(type: "TEXT", maxLength: 32, nullable: false),
                    Revision = table.Column<int>(type: "INTEGER", nullable: false),
                    CreatedAtUtc = table.Column<long>(type: "INTEGER", nullable: false),
                    CompletedAtUtc = table.Column<long>(type: "INTEGER", nullable: true),
                    SafeFailureCode = table.Column<string>(type: "TEXT", nullable: true),
                    SafeFailureDetail = table.Column<string>(type: "TEXT", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_WorkerOperations", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "WorkerPool",
                columns: table => new
                {
                    WorkerId = table.Column<Guid>(type: "TEXT", nullable: false),
                    DisplayName = table.Column<string>(type: "TEXT", maxLength: 120, nullable: false),
                    IsManagedWorker = table.Column<bool>(type: "INTEGER", nullable: false),
                    Host = table.Column<string>(type: "TEXT", maxLength: 256, nullable: false),
                    Port = table.Column<int>(type: "INTEGER", nullable: false),
                    Network = table.Column<string>(type: "TEXT", nullable: true),
                    Username = table.Column<string>(type: "TEXT", maxLength: 64, nullable: false),
                    WorkspaceRoot = table.Column<string>(type: "TEXT", maxLength: 1024, nullable: false),
                    HostFingerprint = table.Column<string>(type: "TEXT", maxLength: 200, nullable: false),
                    ProtectedPrivateKey = table.Column<string>(type: "TEXT", nullable: true),
                    Revision = table.Column<string>(type: "TEXT", nullable: false),
                    SshStatus = table.Column<string>(type: "TEXT", maxLength: 40, nullable: false),
                    LastCheckedAt = table.Column<string>(type: "TEXT", nullable: true),
                    Detail = table.Column<string>(type: "TEXT", nullable: true),
                    SchedulingEnabled = table.Column<bool>(type: "INTEGER", nullable: false),
                    IsPaused = table.Column<bool>(type: "INTEGER", nullable: false),
                    PausedReason = table.Column<string>(type: "TEXT", nullable: true),
                    PausedAt = table.Column<string>(type: "TEXT", nullable: true),
                    IsDraining = table.Column<bool>(type: "INTEGER", nullable: false),
                    Priority = table.Column<int>(type: "INTEGER", nullable: false),
                    SupportedModelsJson = table.Column<string>(type: "TEXT", nullable: false),
                    MaxConcurrentExecutions = table.Column<int>(type: "INTEGER", nullable: false),
                    AiAccountId = table.Column<Guid>(type: "TEXT", nullable: true),
                    AiSelectionJson = table.Column<string>(type: "TEXT", nullable: true),
                    AiObservationJson = table.Column<string>(type: "TEXT", nullable: true),
                    RegisteredAtUtc = table.Column<long>(type: "INTEGER", nullable: false),
                    UpdatedAtUtc = table.Column<long>(type: "INTEGER", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_WorkerPool", x => x.WorkerId);
                });

            migrationBuilder.CreateTable(
                name: "Workers",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "TEXT", nullable: false),
                    DisplayName = table.Column<string>(type: "TEXT", maxLength: 80, nullable: false),
                    Provider = table.Column<string>(type: "TEXT", maxLength: 40, nullable: false),
                    ContainerId = table.Column<string>(type: "TEXT", nullable: true),
                    ConfiguredImage = table.Column<string>(type: "TEXT", nullable: false),
                    ObservedImageId = table.Column<string>(type: "TEXT", nullable: true),
                    AgyVersion = table.Column<string>(type: "TEXT", nullable: true),
                    LogicalWorkspacePath = table.Column<string>(type: "TEXT", nullable: false),
                    WorkspaceVolumeName = table.Column<string>(type: "TEXT", nullable: false),
                    AuthVolumeName = table.Column<string>(type: "TEXT", nullable: false),
                    CpuNanoCpus = table.Column<long>(type: "INTEGER", nullable: false),
                    MemoryBytes = table.Column<long>(type: "INTEGER", nullable: false),
                    DesiredRuntime = table.Column<string>(type: "TEXT", nullable: false),
                    RuntimeState = table.Column<string>(type: "TEXT", nullable: false),
                    AuthState = table.Column<string>(type: "TEXT", nullable: false),
                    SafeAccountLabel = table.Column<string>(type: "TEXT", nullable: true),
                    CreatedAtUtc = table.Column<long>(type: "INTEGER", nullable: false),
                    LastHeartbeatUtc = table.Column<long>(type: "INTEGER", nullable: true),
                    LastExecutionUtc = table.Column<long>(type: "INTEGER", nullable: true),
                    Revision = table.Column<int>(type: "INTEGER", nullable: false),
                    IsDeleted = table.Column<bool>(type: "INTEGER", nullable: false),
                    DeletedAtUtc = table.Column<long>(type: "INTEGER", nullable: true),
                    ErrorDetail = table.Column<string>(type: "TEXT", nullable: true),
                    TemplateId = table.Column<Guid>(type: "TEXT", nullable: true),
                    TemplateName = table.Column<string>(type: "TEXT", maxLength: 80, nullable: true),
                    TemplateVersion = table.Column<int>(type: "INTEGER", nullable: true),
                    ResolvedConfigSnapshotJson = table.Column<string>(type: "TEXT", nullable: true),
                    LinuxUser = table.Column<string>(type: "TEXT", maxLength: 64, nullable: false, defaultValue: "worker"),
                    Shell = table.Column<string>(type: "TEXT", maxLength: 64, nullable: false, defaultValue: "/bin/bash"),
                    RestartPolicy = table.Column<string>(type: "TEXT", maxLength: 32, nullable: false, defaultValue: "unless-stopped"),
                    EnvironmentJson = table.Column<string>(type: "TEXT", nullable: false, defaultValue: "{}"),
                    SecretRefsJson = table.Column<string>(type: "TEXT", nullable: false, defaultValue: "[]"),
                    NetworkMode = table.Column<string>(type: "TEXT", maxLength: 120, nullable: true),
                    NetworkAlias = table.Column<string>(type: "TEXT", maxLength: 120, nullable: true),
                    SshEnabled = table.Column<bool>(type: "INTEGER", nullable: false),
                    SshUsername = table.Column<string>(type: "TEXT", maxLength: 64, nullable: false, defaultValue: "worker"),
                    SshInternalPort = table.Column<int>(type: "INTEGER", nullable: false, defaultValue: 2222),
                    SshHostPort = table.Column<int>(type: "INTEGER", nullable: true),
                    SshBindHost = table.Column<string>(type: "TEXT", maxLength: 64, nullable: true),
                    SshHostFingerprint = table.Column<string>(type: "TEXT", maxLength: 200, nullable: true),
                    SshAuthorizedKeysJson = table.Column<string>(type: "TEXT", nullable: false, defaultValue: "[]"),
                    ManagedSshPrivateKeyProtected = table.Column<string>(type: "TEXT", nullable: true),
                    LastConnectivityCheckJson = table.Column<string>(type: "TEXT", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_Workers", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "WorkerTemplates",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "TEXT", nullable: false),
                    Name = table.Column<string>(type: "TEXT", maxLength: 80, nullable: false),
                    Description = table.Column<string>(type: "TEXT", maxLength: 500, nullable: true),
                    Version = table.Column<int>(type: "INTEGER", nullable: false),
                    Architecture = table.Column<string>(type: "TEXT", maxLength: 32, nullable: false),
                    Provider = table.Column<string>(type: "TEXT", maxLength: 40, nullable: false),
                    BaseImage = table.Column<string>(type: "TEXT", maxLength: 200, nullable: false),
                    PackagesJson = table.Column<string>(type: "TEXT", maxLength: 2000, nullable: false),
                    CpuLimit = table.Column<double>(type: "REAL", nullable: false),
                    MemoryMiB = table.Column<long>(type: "INTEGER", nullable: false),
                    DiskMiB = table.Column<long>(type: "INTEGER", nullable: true),
                    LinuxUser = table.Column<string>(type: "TEXT", maxLength: 64, nullable: false),
                    Shell = table.Column<string>(type: "TEXT", maxLength: 64, nullable: false),
                    RestartPolicy = table.Column<string>(type: "TEXT", maxLength: 32, nullable: false),
                    HealthProbeCommand = table.Column<string>(type: "TEXT", maxLength: 250, nullable: false),
                    WorkspacePath = table.Column<string>(type: "TEXT", maxLength: 250, nullable: false),
                    AuthStrategy = table.Column<string>(type: "TEXT", maxLength: 64, nullable: false),
                    CacheStrategy = table.Column<string>(type: "TEXT", maxLength: 64, nullable: true),
                    DefaultEnvJson = table.Column<string>(type: "TEXT", nullable: false),
                    SecretRefsJson = table.Column<string>(type: "TEXT", nullable: false),
                    SshEnabled = table.Column<bool>(type: "INTEGER", nullable: false),
                    SshUsername = table.Column<string>(type: "TEXT", maxLength: 64, nullable: false),
                    NetworkName = table.Column<string>(type: "TEXT", maxLength: 80, nullable: false),
                    SshInternalPort = table.Column<int>(type: "INTEGER", nullable: false),
                    BindHostLoopback = table.Column<bool>(type: "INTEGER", nullable: false),
                    SshPublicKeysJson = table.Column<string>(type: "TEXT", nullable: false),
                    IsSeed = table.Column<bool>(type: "INTEGER", nullable: false),
                    IsArchived = table.Column<bool>(type: "INTEGER", nullable: false),
                    CreatedAtUtc = table.Column<long>(type: "INTEGER", nullable: false),
                    UpdatedAtUtc = table.Column<long>(type: "INTEGER", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_WorkerTemplates", x => x.Id);
                });

            migrationBuilder.CreateIndex(
                name: "IX_Activity_TimestampUtc",
                table: "Activity",
                column: "TimestampUtc");

            migrationBuilder.CreateIndex(
                name: "IX_Admins_Username",
                table: "Admins",
                column: "Username",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_AiAccounts_DisplayName",
                table: "AiAccounts",
                column: "DisplayName",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_AiQuotaSnapshots_AccountId_CapturedAtUtc",
                table: "AiQuotaSnapshots",
                columns: new[] { "AccountId", "CapturedAtUtc" });

            migrationBuilder.CreateIndex(
                name: "IX_AiQuotaSnapshots_WorkerId_CapturedAtUtc",
                table: "AiQuotaSnapshots",
                columns: new[] { "WorkerId", "CapturedAtUtc" });

            migrationBuilder.CreateIndex(
                name: "IX_AiUsageLedger_AccountId_RecordedAtUtc",
                table: "AiUsageLedger",
                columns: new[] { "AccountId", "RecordedAtUtc" });

            migrationBuilder.CreateIndex(
                name: "IX_AiUsageLedger_WorkerId_RecordedAtUtc",
                table: "AiUsageLedger",
                columns: new[] { "WorkerId", "RecordedAtUtc" });

            migrationBuilder.CreateIndex(
                name: "IX_ExecutionChangeSummaries_ExecutionId",
                table: "ExecutionChangeSummaries",
                column: "ExecutionId",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_ExecutionChangeSummaries_JiraIssueKey_CreatedAt",
                table: "ExecutionChangeSummaries",
                columns: new[] { "JiraIssueKey", "CreatedAt" });

            migrationBuilder.CreateIndex(
                name: "IX_ExecutionChangeSummaries_RepositoryId_CreatedAt",
                table: "ExecutionChangeSummaries",
                columns: new[] { "RepositoryId", "CreatedAt" });

            migrationBuilder.CreateIndex(
                name: "IX_GitHubCredentials_Name",
                table: "GitHubCredentials",
                column: "Name",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_IncomingRequirements_ProjectId_ProcessingState",
                table: "IncomingRequirements",
                columns: new[] { "ProjectId", "ProcessingState" });

            migrationBuilder.CreateIndex(
                name: "IX_IncomingRequirements_RequirementId_Version",
                table: "IncomingRequirements",
                columns: new[] { "RequirementId", "Version" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_IntakeLogs_CorrelationId",
                table: "IntakeLogs",
                column: "CorrelationId",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_IntakeLogs_Timestamp",
                table: "IntakeLogs",
                column: "Timestamp");

            migrationBuilder.CreateIndex(
                name: "IX_JiraTasks_IssueKey",
                table: "JiraTasks",
                column: "IssueKey");

            migrationBuilder.CreateIndex(
                name: "IX_JiraTasks_JiraSite_IssueId",
                table: "JiraTasks",
                columns: new[] { "JiraSite", "IssueId" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_JiraTasks_ReceivedAt_Id",
                table: "JiraTasks",
                columns: new[] { "ReceivedAt", "Id" });

            migrationBuilder.CreateIndex(
                name: "IX_PrConflicts_TaskId_PrNumber",
                table: "PrConflicts",
                columns: new[] { "TaskId", "PrNumber" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_Projects_JiraProjectKey",
                table: "Projects",
                column: "JiraProjectKey",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_Projects_Name",
                table: "Projects",
                column: "Name",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_PrReviews_TaskId_HeadSha",
                table: "PrReviews",
                columns: new[] { "TaskId", "HeadSha" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_RequirementJiraMappings_ProjectId",
                table: "RequirementJiraMappings",
                column: "ProjectId",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_RequirementJiraTickets_CorrelationKey",
                table: "RequirementJiraTickets",
                column: "CorrelationKey",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_RequirementJiraTickets_RequirementId_RequirementVersion_TaskId",
                table: "RequirementJiraTickets",
                columns: new[] { "RequirementId", "RequirementVersion", "TaskId" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_RequirementSources_RepoOwner_RepoName_Branch",
                table: "RequirementSources",
                columns: new[] { "RepoOwner", "RepoName", "Branch" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_RequirementSyncEvents_RequirementId_RequirementVersion_CreatedAtUtc",
                table: "RequirementSyncEvents",
                columns: new[] { "RequirementId", "RequirementVersion", "CreatedAtUtc" });

            migrationBuilder.CreateIndex(
                name: "IX_TaskDeliveries_IssueKey",
                table: "TaskDeliveries",
                column: "IssueKey");

            migrationBuilder.CreateIndex(
                name: "IX_TaskDependencies_DependsOnIssueKey",
                table: "TaskDependencies",
                column: "DependsOnIssueKey");

            migrationBuilder.CreateIndex(
                name: "IX_TaskDependencies_IssueKey",
                table: "TaskDependencies",
                column: "IssueKey");

            migrationBuilder.CreateIndex(
                name: "IX_TaskDependencies_IssueKey_DependsOnIssueKey",
                table: "TaskDependencies",
                columns: new[] { "IssueKey", "DependsOnIssueKey" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_TaskExecutions_Status_CreatedAt",
                table: "TaskExecutions",
                columns: new[] { "Status", "CreatedAt" });

            migrationBuilder.CreateIndex(
                name: "IX_TaskExecutions_TaskId_CreatedAt",
                table: "TaskExecutions",
                columns: new[] { "TaskId", "CreatedAt" });

            migrationBuilder.CreateIndex(
                name: "UX_TaskExecutions_ActivePr",
                table: "TaskExecutions",
                columns: new[] { "RepositoryId", "PrNumber" },
                unique: true,
                filter: "\"PrNumber\" IS NOT NULL AND \"Status\" IN ('Queued', 'Preparing', 'Coding', 'Verifying', 'Delivering', 'Recovery Required')");

            migrationBuilder.CreateIndex(
                name: "UX_TaskExecutions_ActiveTicket",
                table: "TaskExecutions",
                column: "TaskId",
                unique: true,
                filter: "\"Status\" IN ('Queued', 'Preparing', 'Coding', 'Verifying', 'Delivering', 'Recovery Required')");

            migrationBuilder.CreateIndex(
                name: "UX_TaskExecutions_ActiveWorker",
                table: "TaskExecutions",
                column: "WorkerId",
                unique: true,
                filter: "\"WorkerId\" IS NOT NULL AND \"Status\" IN ('Preparing', 'Coding', 'Verifying', 'Delivering', 'Recovery Required')");

            migrationBuilder.CreateIndex(
                name: "UX_TaskExecutions_JobIdentity",
                table: "TaskExecutions",
                column: "JobIdentity",
                unique: true,
                filter: "\"JobIdentity\" IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "UX_WorkerOperations_Idempotency",
                table: "WorkerOperations",
                columns: new[] { "InstallationId", "Action", "IdempotencyKey" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_Workers_IsDeleted",
                table: "Workers",
                column: "IsDeleted");

            migrationBuilder.CreateIndex(
                name: "IX_Workers_TemplateId",
                table: "Workers",
                column: "TemplateId");

            migrationBuilder.CreateIndex(
                name: "UX_Workers_SshHostPort",
                table: "Workers",
                column: "SshHostPort",
                unique: true,
                filter: "\"IsDeleted\" = 0 AND \"SshHostPort\" IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "UX_WorkerTemplates_Name",
                table: "WorkerTemplates",
                column: "Name",
                unique: true,
                filter: "\"IsArchived\" = 0");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "Activity");

            migrationBuilder.DropTable(
                name: "Admins");

            migrationBuilder.DropTable(
                name: "AgentRuns");

            migrationBuilder.DropTable(
                name: "AiAccounts");

            migrationBuilder.DropTable(
                name: "AiAccountWorkerLinks");

            migrationBuilder.DropTable(
                name: "AiQuotaSnapshots");

            migrationBuilder.DropTable(
                name: "AiUsageLedger");

            migrationBuilder.DropTable(
                name: "ExecutionChangeSummaries");

            migrationBuilder.DropTable(
                name: "GitHubCredentials");

            migrationBuilder.DropTable(
                name: "IncomingRequirements");

            migrationBuilder.DropTable(
                name: "IntakeLogs");

            migrationBuilder.DropTable(
                name: "JiraDependencyStates");

            migrationBuilder.DropTable(
                name: "JiraTasks");

            migrationBuilder.DropTable(
                name: "MergeReservations");

            migrationBuilder.DropTable(
                name: "PrConflicts");

            migrationBuilder.DropTable(
                name: "Projects");

            migrationBuilder.DropTable(
                name: "ProjectWorkerAssignments");

            migrationBuilder.DropTable(
                name: "PrReviews");

            migrationBuilder.DropTable(
                name: "RequirementJiraMappings");

            migrationBuilder.DropTable(
                name: "RequirementJiraTickets");

            migrationBuilder.DropTable(
                name: "RequirementSources");

            migrationBuilder.DropTable(
                name: "RequirementSyncEvents");

            migrationBuilder.DropTable(
                name: "Settings");

            migrationBuilder.DropTable(
                name: "TaskDeliveries");

            migrationBuilder.DropTable(
                name: "TaskDependencies");

            migrationBuilder.DropTable(
                name: "TaskExecutions");

            migrationBuilder.DropTable(
                name: "WorkerClaims");

            migrationBuilder.DropTable(
                name: "WorkerOperations");

            migrationBuilder.DropTable(
                name: "WorkerPool");

            migrationBuilder.DropTable(
                name: "Workers");

            migrationBuilder.DropTable(
                name: "WorkerTemplates");
        }
    }
}
