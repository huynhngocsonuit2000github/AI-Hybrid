using System;

namespace FactoryCentral.Domain.Execution;

public static class QualityGateNames
{
    public const string RequirementCoverage = "RequirementCoverage";
    public const string FunctionalCorrectness = "FunctionalCorrectness";
    public const string BuildAndTests = "BuildAndTests";
    public const string UiUxAcceptance = "UiUxAcceptance";
    public const string RegressionTesting = "RegressionTesting";
    public const string Security = "Security";
    public const string DeploymentVerification = "DeploymentVerification";

    public static readonly string[] Ordered =
    [
        RequirementCoverage,
        FunctionalCorrectness,
        BuildAndTests,
        UiUxAcceptance,
        RegressionTesting,
        Security,
        DeploymentVerification
    ];
}

public static class QualityGateStatuses
{
    public const string Passed = "Passed";
    public const string Failed = "Failed";
    public const string Missing = "Missing";
    public const string Unknown = "Unknown";
    public const string Stale = "Stale";
    public const string Blocked = "Blocked";
    public const string NotApplicable = "NotApplicable";

    public static bool IsBlocking(string? status) =>
        !string.Equals(status, Passed, StringComparison.OrdinalIgnoreCase) &&
        !string.Equals(status, NotApplicable, StringComparison.OrdinalIgnoreCase);
}

public static class PipelineStages
{
    public const string Coding = "Coding";
    public const string BuildVerification = "Build Verification";
    public const string FunctionalQa = "Functional QA";
    public const string VisualQa = "Visual QA";
    public const string Fixing = "Fixing";
    public const string ReadyForMerge = "Ready for Merge";
    public const string DeployedAndVerified = "Deployed and Verified";
    public const string Blocked = "Blocked";
}

public static class ReviewFindingStatuses
{
    public const string Open = "Open";
    public const string FixClaimed = "FixClaimed";
    public const string ResolvedVerified = "ResolvedVerified";
    public const string StillFailing = "StillFailing";
    public const string Waived = "Waived";

    public static bool IsUnresolved(string? status) =>
        !string.Equals(status, ResolvedVerified, StringComparison.OrdinalIgnoreCase) &&
        !string.Equals(status, Waived, StringComparison.OrdinalIgnoreCase);
}

public class ReviewFinding
{
    public string Id { get; set; } = string.Empty;
    public string FindingCode { get; set; } = string.Empty;
    public string TaskId { get; set; } = string.Empty;
    public string IssueKey { get; set; } = string.Empty;
    public Guid RepositoryId { get; set; }
    public int PrNumber { get; set; }
    public string HeadSha { get; set; } = string.Empty;
    public string? BaseSha { get; set; }
    public string PrReviewId { get; set; } = string.Empty;
    public int ReviewRound { get; set; } = 1;
    public string AcceptanceCriterion { get; set; } = "General";
    public string Severity { get; set; } = "High"; // Critical | High | Medium | Low
    public bool Mandatory { get; set; } = true;
    public string Title { get; set; } = string.Empty;
    public string Summary { get; set; } = string.Empty;
    public string Evidence { get; set; } = string.Empty;
    public string AffectedFilesJson { get; set; } = "[]";
    public string ResolutionStatus { get; set; } = ReviewFindingStatuses.Open;
    public string? VerificationResult { get; set; }
    public string? ResolvedHeadSha { get; set; }
    public string? ResolvedByExecutionId { get; set; }
    public string? VerifiedByExecutionId { get; set; }
    public string? VerifiedByReviewerId { get; set; }
    public string CreatedAtUtc { get; set; } = string.Empty;
    public string UpdatedAtUtc { get; set; } = string.Empty;
    public string? ResolvedAtUtc { get; set; }
}

public class VisualQaRun
{
    public string Id { get; set; } = string.Empty;
    public string TaskId { get; set; } = string.Empty;
    public string IssueKey { get; set; } = string.Empty;
    public Guid RepositoryId { get; set; }
    public string? ExecutionId { get; set; }
    public int PrNumber { get; set; }
    public string HeadSha { get; set; } = string.Empty;
    public string BaseSha { get; set; } = string.Empty;
    public string RequirementId { get; set; } = string.Empty;
    public int RequirementVersion { get; set; } = 1;
    public string PayloadHash { get; set; } = string.Empty;
    public string TargetName { get; set; } = string.Empty;
    public string KnowledgeCommit { get; set; } = string.Empty;
    public string SpecSha256 { get; set; } = string.Empty;
    public string ReferenceSha256 { get; set; } = string.Empty;
    public string? VerifierScriptSha256 { get; set; }
    public string DeveloperWorkerId { get; set; } = string.Empty;
    public string ReviewerId { get; set; } = string.Empty;
    public bool IndependentReview { get; set; }
    public string Status { get; set; } = "Queued"; // Queued | Running | Passed | Failed | Blocked | Stale
    public int TotalCases { get; set; }
    public int PassedCases { get; set; }
    public int FailedCases { get; set; }
    public string? ArtifactDir { get; set; }
    public string ScreenshotManifestJson { get; set; } = "[]";
    public string? Summary { get; set; }
    public string FailureReasonsJson { get; set; } = "[]";
    public string? ConsoleErrorsJson { get; set; }
    public string? ApiFailuresJson { get; set; }
    public string? DesignArtifactId { get; set; }
    public string? DesignArtifactSource { get; set; }
    public string? DesignArtifactHash { get; set; }
    public string? VisualChecksJson { get; set; }
    public string? DeviationsJson { get; set; }
    public string? ScreenResultsJson { get; set; }
    public string? MultimodalComparisonJson { get; set; }
    public int ScreensExpected { get; set; }
    public int ScreensVerified { get; set; }
    public int ImagesCompared { get; set; }
    public bool IsStale { get; set; }
    public string? StaleReason { get; set; }
    public string CreatedAtUtc { get; set; } = string.Empty;
    public string? CompletedAtUtc { get; set; }
    public string UpdatedAtUtc { get; set; } = string.Empty;
}

public class QualityGateRun
{
    public string Id { get; set; } = string.Empty;
    public string TaskId { get; set; } = string.Empty;
    public string IssueKey { get; set; } = string.Empty;
    public Guid RepositoryId { get; set; }
    public int PrNumber { get; set; }
    public string PrUrl { get; set; } = string.Empty;
    public string HeadSha { get; set; } = string.Empty;
    public string BaseSha { get; set; } = string.Empty;
    public string RequirementId { get; set; } = string.Empty;
    public int RequirementVersion { get; set; } = 1;
    public string PayloadHash { get; set; } = string.Empty;
    public string EvaluationPhase { get; set; } = "pre_merge"; // pre_merge | post_deploy
    public string OverallDecision { get; set; } = "NEED_FIX"; // READY_FOR_MERGE | DEPLOYED_AND_VERIFIED | NEED_FIX | BLOCKED
    public string PipelineStage { get; set; } = PipelineStages.Coding;
    public bool MergeEligible { get; set; }
    public bool DoneEligible { get; set; }
    public bool IsStale { get; set; }
    public string? StaleReason { get; set; }
    public string GatesJson { get; set; } = "[]";
    public string BlockingReasonsJson { get; set; } = "[]";
    public string? EvidenceSummaryJson { get; set; }
    public string CreatedAtUtc { get; set; } = string.Empty;
    public string UpdatedAtUtc { get; set; } = string.Empty;
}

public class EngineeringFeedbackEntry
{
    public string Id { get; set; } = string.Empty;
    public Guid? RepositoryId { get; set; }
    public string? KnowledgeProjectId { get; set; }
    public string IssueKey { get; set; } = string.Empty;
    public string TaskId { get; set; } = string.Empty;
    public Guid? WorkerId { get; set; }
    public string? WorkerName { get; set; }
    public string? Provider { get; set; }
    public string Category { get; set; } = string.Empty;
    public string Severity { get; set; } = "High";
    public string Summary { get; set; } = string.Empty;
    public string GuidanceForNextAttempt { get; set; } = string.Empty;
    public string? SourceExecutionId { get; set; }
    public string? SourceFindingCode { get; set; }
    public string? HeadSha { get; set; }
    public int RecurrenceCount { get; set; } = 1;
    public bool IsActive { get; set; } = true;
    public string CreatedAtUtc { get; set; } = string.Empty;
    public string UpdatedAtUtc { get; set; } = string.Empty;
}

public static class DesignArtifactSources
{
    public const string PinnedKnowledge = "pinned_knowledge";
    public const string GeneratedFromIntent = "generated_from_intent";
}

/// <summary>
/// Immutable, payload-hash-bound UI/UX design specification, reference prototype,
/// component matrix, and acceptance contract derived for an approved requirement.
/// </summary>
public class ApprovedDesignArtifact
{
    public string Id { get; set; } = string.Empty;
    public string RequirementId { get; set; } = string.Empty;
    public int RequirementVersion { get; set; } = 1;
    public string PayloadHash { get; set; } = string.Empty;
    public string ProjectId { get; set; } = string.Empty;
    public string TargetId { get; set; } = string.Empty;
    public string ArtifactSource { get; set; } = DesignArtifactSources.GeneratedFromIntent;
    public bool IsUiProject { get; set; } = true;
    public string UiFrameworkHint { get; set; } = "auto";
    public string AppArchetype { get; set; } = "web_application";
    public string BrandName { get; set; } = string.Empty;
    public string DesignIntentJson { get; set; } = "{}";
    public string DesignSpecJson { get; set; } = "{}";
    public string DesignSpecSha256 { get; set; } = string.Empty;
    public string ReferenceHtml { get; set; } = string.Empty;
    public string ReferenceHtmlSha256 { get; set; } = string.Empty;
    public string ComponentSpecsJson { get; set; } = "[]";
    public string AcceptanceCriteriaJson { get; set; } = "[]";
    public string RoutesJson { get; set; } = "[]";
    public string PromptGuidance { get; set; } = string.Empty;
    public string KnowledgeCommit { get; set; } = string.Empty;
    public string SpecPath { get; set; } = string.Empty;
    public string ReferencePath { get; set; } = string.Empty;
    public string? DesignVersion { get; set; }
    public string? ManifestPath { get; set; }
    public string? ManifestSha256 { get; set; }
    public string? ArtifactBundleSha256 { get; set; }
    public string? ManifestJson { get; set; }
    public string? TaskBindingsJson { get; set; }
    public int AssetCount { get; set; }
    public long TotalAssetBytes { get; set; }
    public bool HasImageAssets { get; set; }
    public bool HasHtmlPrototype { get; set; }
    public string? LocalCacheRelativeDir { get; set; }
    public string CreatedAtUtc { get; set; } = string.Empty;
}
