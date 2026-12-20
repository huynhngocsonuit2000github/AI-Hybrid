using System;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace FactoryCentral.Application.Contracts;

public static class FactoryJson
{
    public static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web);
}

public sealed record JiraDependencyLink(string IssueKey, string LinkType = "is_blocked_by");
public sealed record IssueContent(string? Text, JsonElement? Original);
public sealed record JiraAssignee(string? AccountId, string? DisplayName);

public sealed record JiraIssueDto(
    string IssueId,
    string IssueKey,
    string Summary,
    IssueContent? Description,
    IssueContent? AcceptanceCriteria,
    string IssueType,
    string Status,
    string? Priority,
    JiraAssignee? Assignee,
    string[] Labels,
    string JiraUrl,
    DateTimeOffset UpdatedAt,
    JiraDependencyLink[]? Dependencies = null)
{
    private static readonly Regex KeyPattern = new(@"\A[A-Z][A-Z0-9_]*-[0-9]+\z",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

    public bool HasValidKey() => IssueKey is { Length: <= 128 } && KeyPattern.IsMatch(IssueKey);
    public static bool IsValidIssueKey(string? value) => value is { Length: > 0 and <= 128 } && KeyPattern.IsMatch(value);

    public string? Validate(out string site)
    {
        site = "";
        if (string.IsNullOrWhiteSpace(IssueId) || IssueId.Length > 128 || !HasValidKey())
            return "A valid issueId and issueKey are required.";
        if (string.IsNullOrWhiteSpace(Summary) || string.IsNullOrWhiteSpace(IssueType) ||
            string.IsNullOrWhiteSpace(Status) || UpdatedAt == default)
            return "summary, issueType, status and updatedAt are required.";
        if (Labels is null || Labels.Any(string.IsNullOrWhiteSpace))
            return "labels must be an array of non-empty strings.";
        if (!Uri.TryCreate(JiraUrl, UriKind.Absolute, out var url) ||
            url.Scheme is not ("https" or "http") || url.UserInfo.Length != 0 ||
            url.Query.Length != 0 || url.Fragment.Length != 0 ||
            url.AbsolutePath != $"/browse/{IssueKey}")
            return "jiraUrl must be an HTTP(S) Jira browse URL for issueKey.";
        site = url.GetLeftPart(UriPartial.Authority);
        return null;
    }
}

public sealed record IntakeResult(
    string Outcome,
    string CorrelationId,
    string? TaskId = null,
    string? IssueKey = null,
    string? Message = null);

public sealed record TaskRowDto(
    string Id,
    string IssueKey,
    string Summary,
    string JiraStatus,
    string? Priority,
    string ReceivedAt,
    string LastReceivedAt,
    string ProcessingStatus,
    string? LifecycleStatus = null,
    string? LifecycleLabel = null,
    string? LifecycleReason = null,
    bool JiraSyncPending = false,
    string? JiraSyncError = null);

public sealed record TaskDetailsDto(TaskRowDto Task, string UpdatedAt, string? LastUpdatedAt, JsonElement Payload);
public sealed record IntakeStatsDto(long TotalTasks, long SuccessfulRequests, long FailedRequests);

public sealed record WorkerConfigDto(
    Guid Id,
    string Name,
    string Host,
    int Port,
    string? Network,
    string Username,
    string WorkspaceRoot,
    string HostFingerprint);

public sealed record WorkerRowDto(
    WorkerConfigDto Connection,
    bool HasKey,
    string Status,
    string? CheckedAt,
    string? Detail,
    string? PausedReason = null,
    string? PausedAt = null);

public sealed record StoredWorkerRef(WorkerRowDto Public, string? ProtectedKey, string Revision);

public sealed record WorkerResult(
    bool Success,
    string SshStatus,
    string Stdout,
    string Stderr,
    int? ExitCode,
    long DurationMs,
    string Message,
    bool OutputTruncated = false);

public sealed record WorkerAiSelection(string Provider, string? Model = null, string? Effort = null);
public sealed record WorkerAiConfiguration(WorkerAiSelection Selection, string? Account = null, string? Subscription = null);
public sealed record WorkerAiModel(string Id, string Name, string[] Efforts, bool? SupportsMultimodal = null);
public sealed record WorkerAiObservation(
    string Provider,
    string Authentication,
    string? Version,
    string? Account,
    string? Subscription,
    WorkerAiModel[] Models,
    JsonElement? Quota,
    DateTimeOffset RefreshedAt,
    string? Error,
    string? ActiveModel = null,
    string? ActiveEffort = null,
    bool? SupportsMultimodal = null,
    string? MultimodalReason = null);
public sealed record WorkerAiState(
    WorkerAiSelection? Selection,
    WorkerAiConfiguration? Configuration,
    WorkerAiObservation? Observation);

public sealed record AgentTelemetry(string? Model, string? Effort, long? InputTokens, long? OutputTokens)
{
    public static AgentTelemetry? Read(string stdout, AgentTelemetry? previous)
    {
        string? model = null, effort = null;
        long? input = null, output = null;
        foreach (var line in stdout.Split('\n'))
        {
            if (!line.StartsWith('{')) continue;
            try
            {
                using var json = JsonDocument.Parse(line);
                var value = json.RootElement;
                if (value.ValueKind != JsonValueKind.Object) continue;
                var init = value.TryGetProperty("init", out var start) ? start : value;
                var result = value.TryGetProperty("result", out var end) ? end : value;
                model = ReadString(result, "model") ?? ReadString(init, "model") ?? model;
                effort = ReadString(result, "effort") ?? ReadString(init, "reasoning_effort") ?? effort;
                if (result.ValueKind == JsonValueKind.Object && result.TryGetProperty("usage", out var usage) &&
                    usage.ValueKind == JsonValueKind.Object && !value.TryGetProperty("step_update", out _))
                {
                    if (usage.TryGetProperty("input_tokens", out var i) && i.ValueKind == JsonValueKind.Number && i.TryGetInt64(out var n)) input = n;
                    if (usage.TryGetProperty("output_tokens", out var o) && o.ValueKind == JsonValueKind.Number && o.TryGetInt64(out var m)) output = m;
                }
            }
            catch (JsonException) { }
        }
        if (model is null && effort is null && input is null && output is null) return previous;
        return new(model ?? previous?.Model, effort ?? previous?.Effort, Sum(previous?.InputTokens, input), Sum(previous?.OutputTokens, output));
    }

    private static long? Sum(long? first, long? second) => second is null ? first : (first ?? 0) + second.Value;
    private static string? ReadString(JsonElement value, string name) => value.ValueKind == JsonValueKind.Object &&
        value.TryGetProperty(name, out var field) && field.ValueKind == JsonValueKind.String ? field.GetString() : null;
}

public sealed record AgentResult(
    Guid RunId,
    string Status,
    string Provider,
    string Message,
    string? WorkingDirectory,
    string? Branch,
    string[] ModifiedFiles,
    string[] CreatedFiles,
    string GitStatus,
    string Diff,
    string Stdout,
    string Stderr,
    int? ExitCode,
    long DurationMs,
    bool OutputTruncated,
    string? Code = null,
    int Attempts = 1,
    WorkerResult? Verification = null,
    WorkerAiSelection? ActualAi = null,
    AgentTelemetry? Telemetry = null);

public sealed record WorkerEventDto(
    Guid WorkerId,
    string WorkerName,
    string? Command,
    string? WorkingDirectory,
    string? ParentCorrelationId,
    WorkerResult Result,
    string? FilePath = null,
    string? Repository = null,
    string? GitOperation = null,
    string? Branch = null,
    AgentResult? Agent = null,
    Guid? RepositoryId = null,
    string? RepositoryUrl = null,
    string? TaskId = null);

public sealed record LogRowDto(
    string Timestamp,
    string Level,
    string CorrelationId,
    string? IssueKey,
    string Outcome,
    string Message,
    string? Description,
    WorkerEventDto? Worker);

public sealed record RepositoryConfigDto(
    Guid Id,
    string Name,
    string Url,
    string DefaultBranch,
    string ProjectKey,
    bool HasToken,
    Guid? CredentialId = null,
    string? CredentialName = null,
    string AccessMode = "public",
    string? BuildCommand = null,
    string? TestCommand = null,
    string? PermissionStatus = null,
    string? PermissionDetail = null,
    string? PermissionCheckedAt = null,
    string WorkspaceStrategy = "isolated_worktree",
    string? PreferredProvider = null,
    string? PreferredModel = null,
    int MaxConcurrency = 0,
    bool IsExecutionEnabled = true);

public sealed record StoredRepositoryRef(RepositoryConfigDto Config, string? ProtectedToken);

public sealed record PullRequestConflictInfo(
    bool Found,
    string Classification,
    bool Merged,
    bool IsOpen,
    string? HeadSha,
    string? BaseSha,
    string? HeadRef,
    string? BaseRef,
    string? PrUrl,
    string? MergeableState,
    string? Error);

public sealed record DependencyEvaluation(
    string Status,
    string[] BlockingIssueKeys,
    string? Detail);

public sealed record DependencyEdgeView(
    string IssueKey,
    string DependsOnIssueKey,
    string LinkType,
    string Source,
    string? PrerequisiteStatus,
    bool PrerequisiteSatisfied,
    string? PrerequisiteReason,
    string UpdatedAt);

public sealed record TaskDependencySyncItem(
    string IssueKey,
    string? JiraStatus = null,
    string[]? Labels = null,
    bool? IsCodeTask = null,
    bool IsAccessible = true,
    string? LastError = null,
    JiraDependencyLink[]? DependsOn = null);

public sealed record JiraLifecycleSyncItem(
    string TaskId,
    string IssueKey,
    string TargetJiraStatus,
    string TargetLabel,
    string? Reason,
    string? PrUrl,
    string? ExecutionId,
    string? WorkerName,
    string? CommentBody,
    long LifecycleVersion,
    long JiraSyncedVersion,
    string? LastSyncError);

public sealed record ExecutionStatsDto(
    long Queued,
    long Active,
    long PrCreated,
    long Failed,
    long Cancelled,
    long RecoveryRequired);
