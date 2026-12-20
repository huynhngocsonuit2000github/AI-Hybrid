using System;
using System.Collections.Generic;
using System.Linq;

namespace FactoryCentral.Domain.Execution;

public sealed record DesignArtifactFileRef(
    string Path,
    string Sha256,
    long SizeBytes = 0,
    string? MediaType = null,
    string? ImmutableBlobUrl = null);

public sealed record DesignScreenAsset(
    string AssetId,
    string Role,
    string Path,
    string Sha256,
    string MediaType,
    long SizeBytes,
    string Viewport = "desktop",
    int? Width = null,
    int? Height = null,
    string Theme = "light",
    string State = "default",
    string? Caption = null,
    string? ImmutableBlobUrl = null,
    string? LocalRelativePath = null)
{
    public bool IsRasterImage =>
        MediaType is "image/png" or "image/jpeg" or "image/webp";

    public bool IsHtmlPrototype =>
        MediaType == "text/html";
}

public sealed record DesignScreenDefinition(
    string ScreenId,
    string Name,
    string? Route = null,
    bool Required = true,
    string? Description = null,
    List<string>? InteractionSpecs = null,
    List<string>? AcceptanceCriteria = null,
    List<DesignScreenAsset>? Assets = null)
{
    public List<string> SafeInteractionSpecs => InteractionSpecs ?? [];
    public List<string> SafeAcceptanceCriteria => AcceptanceCriteria ?? [];
    public List<DesignScreenAsset> SafeAssets => Assets ?? [];
}

public sealed record DesignQualityThresholds(
    double MaxMeanPixelDiffRatio = 0.45,
    double MinLuminanceVariance = 4.0,
    double MinStructuralSimilarity = 0.50,
    bool RequireMultimodalInspection = true,
    bool FailOnConsoleErrors = true,
    bool FailOnPageErrors = true,
    bool FailOnFailedRequests = true,
    bool FailOnBrokenImages = true,
    bool FailOnHorizontalOverflow = true);

public sealed record DesignTaskBinding(
    string TaskId,
    string TaskTitle,
    bool IsVisualTask,
    bool VisualQaRequired,
    bool ExplicitNonUi,
    List<string> ScreenIds,
    List<string> ReferencedAssetIds);

public sealed class DesignArtifactManifest
{
    public string SchemaVersion { get; set; } = "1.0";
    public string DesignArtifactId { get; set; } = string.Empty;
    public string DesignVersion { get; set; } = "1.0.0";
    public string? Title { get; set; }
    public string? GeneratedFrom { get; set; }
    public bool VisualRequired { get; set; }
    public string ManifestPath { get; set; } = string.Empty;
    public string ManifestSha256 { get; set; } = string.Empty;
    public string ArtifactBundleSha256 { get; set; } = string.Empty;
    public string? KnowledgeRepository { get; set; }
    public string? KnowledgeCommit { get; set; }
    public DesignArtifactFileRef? Spec { get; set; }
    public DesignArtifactFileRef? ReferenceHtml { get; set; }
    public List<DesignScreenDefinition> Screens { get; set; } = [];
    public DesignQualityThresholds Thresholds { get; set; } = new();
    public List<DesignTaskBinding> TaskBindings { get; set; } = [];

    public IEnumerable<DesignScreenAsset> AllAssets() =>
        Screens.SelectMany(s => s.SafeAssets);

    public IEnumerable<DesignScreenAsset> AllImageAssets() =>
        AllAssets().Where(a => a.IsRasterImage);

    public List<DesignScreenDefinition> ResolveScreensForTask(string? taskId, string? taskTitle)
    {
        var binding = TaskBindings.FirstOrDefault(b =>
            (!string.IsNullOrWhiteSpace(taskId) && string.Equals(b.TaskId, taskId, StringComparison.OrdinalIgnoreCase)) ||
            (!string.IsNullOrWhiteSpace(taskTitle) && string.Equals(b.TaskTitle, taskTitle, StringComparison.OrdinalIgnoreCase)));

        if (binding is null)
            return Screens.Where(s => s.Required).ToList();

        if (binding.ExplicitNonUi || !binding.IsVisualTask)
            return [];

        if (binding.ScreenIds.Count == 0)
            return Screens.Where(s => s.Required).ToList();

        var set = new HashSet<string>(binding.ScreenIds, StringComparer.OrdinalIgnoreCase);
        return Screens.Where(s => set.Contains(s.ScreenId)).ToList();
    }
}

public class DesignArtifactAssetEntity
{
    public string Id { get; set; } = string.Empty;
    public string ArtifactId { get; set; } = string.Empty;
    public string RequirementId { get; set; } = string.Empty;
    public int RequirementVersion { get; set; }
    public string PayloadHash { get; set; } = string.Empty;
    public string KnowledgeCommit { get; set; } = string.Empty;
    public string DesignVersion { get; set; } = "1.0.0";
    public string ScreenId { get; set; } = string.Empty;
    public string AssetId { get; set; } = string.Empty;
    public string Role { get; set; } = "mockup";
    public string RepoPath { get; set; } = string.Empty;
    public string LocalRelativePath { get; set; } = string.Empty;
    public string Sha256 { get; set; } = string.Empty;
    public string MediaType { get; set; } = string.Empty;
    public long SizeBytes { get; set; }
    public string Viewport { get; set; } = "desktop";
    public int? Width { get; set; }
    public int? Height { get; set; }
    public string Theme { get; set; } = "light";
    public string State { get; set; } = "default";
    public string? Caption { get; set; }
    public string? ImmutableBlobUrl { get; set; }
    public string CreatedAt { get; set; } = string.Empty;
}

public sealed record DesignArtifactValidationResult(
    bool Success,
    bool IsVisualRequirement,
    bool HasPinnedAssets,
    string? ErrorCode = null,
    string? ErrorMessage = null,
    DesignArtifactManifest? Manifest = null,
    ApprovedDesignArtifact? Artifact = null,
    List<DesignArtifactAssetEntity>? Assets = null)
{
    public static DesignArtifactValidationResult NotVisual(string? reason = null) =>
        new(true, false, false, null, reason, null, null, []);

    public static DesignArtifactValidationResult Fail(string code, string message) =>
        new(false, true, true, code, message, null, null, []);
}
