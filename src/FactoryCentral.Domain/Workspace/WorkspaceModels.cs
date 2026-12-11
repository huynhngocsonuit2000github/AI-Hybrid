using System.Text.Json.Serialization;

namespace FactoryCentral.Domain.Workspace;

public class WorkspaceEntryDto
{
    [JsonPropertyName("name")]
    public string Name { get; set; } = string.Empty;

    [JsonPropertyName("type")]
    public string Type { get; set; } = "file";

    [JsonPropertyName("sizeBytes")]
    public long SizeBytes { get; set; }

    [JsonPropertyName("modifiedAtUtc")]
    public long ModifiedAtUtc { get; set; }

    [JsonPropertyName("version")]
    public string? Version { get; set; }
}

public class WorkspacePreviewDto
{
    [JsonPropertyName("name")]
    public string Name { get; set; } = string.Empty;

    [JsonPropertyName("path")]
    public string Path { get; set; } = string.Empty;

    [JsonPropertyName("sizeBytes")]
    public long SizeBytes { get; set; }

    [JsonPropertyName("modifiedAtUtc")]
    public long ModifiedAtUtc { get; set; }

    [JsonPropertyName("version")]
    public string Version { get; set; } = string.Empty;

    [JsonPropertyName("isText")]
    public bool IsText { get; set; }

    [JsonPropertyName("content")]
    public string Content { get; set; } = string.Empty;

    [JsonPropertyName("truncated")]
    public bool Truncated { get; set; }
}

public class WorkspaceErrorDto
{
    [JsonPropertyName("code")]
    public int Code { get; set; }

    [JsonPropertyName("error")]
    public string Error { get; set; } = string.Empty;
}
