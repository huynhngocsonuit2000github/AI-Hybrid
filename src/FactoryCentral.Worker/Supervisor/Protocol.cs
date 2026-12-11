using System;
using System.Text.Json.Serialization;

namespace WorkerManager.Worker.Supervisor;

public class ExecutionRunRequest
{
    [JsonPropertyName("v")]
    public int ProtocolVersion { get; set; } = 1;

    [JsonPropertyName("executionId")]
    public Guid ExecutionId { get; set; }

    [JsonPropertyName("deadlineUtc")]
    public long DeadlineUtc { get; set; }

    [JsonPropertyName("providerKey")]
    public string ProviderKey { get; set; } = "agy";

    [JsonPropertyName("prompt")]
    public string Prompt { get; set; } = string.Empty;

    [JsonPropertyName("vocabularyCase")]
    public string? VocabularyCase { get; set; }
}

public class SupervisorFrame
{
    [JsonPropertyName("v")]
    public int V { get; set; } = 1;

    [JsonPropertyName("kind")]
    public string Kind { get; set; } = string.Empty; // "started", "output", "exit"

    [JsonPropertyName("executionId")]
    public Guid? ExecutionId { get; set; }

    [JsonPropertyName("stream")]
    public string? Stream { get; set; } // "stdout", "stderr"

    [JsonPropertyName("text")]
    public string? Text { get; set; }

    [JsonPropertyName("exitCode")]
    public int? ExitCode { get; set; }

    [JsonPropertyName("providerStatus")]
    public string? ProviderStatus { get; set; }

    [JsonPropertyName("error")]
    public string? Error { get; set; }

    [JsonPropertyName("manifestJson")]
    public string? ManifestJson { get; set; }
}
