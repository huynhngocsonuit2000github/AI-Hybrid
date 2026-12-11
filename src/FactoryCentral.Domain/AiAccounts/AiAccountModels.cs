using System;

namespace FactoryCentral.Domain.AiAccounts;

public enum TelemetrySource
{
    ProviderReported,
    LocallyMeasured,
    Estimated,
    Unknown
}

public enum QuotaRateLimitStatus
{
    Unknown,
    Ok,
    Warning,
    Exhausted,
    Cooldown
}

public class AiAccount
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string DisplayName { get; set; } = string.Empty;
    public string Provider { get; set; } = "agy"; // agy | codex
    public string? SubscriptionType { get; set; }
    public string? AccountEmail { get; set; }
    public string SupportedModelsJson { get; set; } = "[]";
    public string? DefaultModel { get; set; }
    public string? DefaultEffort { get; set; }
    public int MaxConcurrentExecutions { get; set; } = 1;
    public string AuthStatus { get; set; } = "Unknown"; // Unknown, Authenticated, LoginRequired, Expired, Unavailable, Error
    public long? LastVerifiedAtUtc { get; set; }
    public bool IsEnabled { get; set; } = true;
    public long? CooldownUntilUtc { get; set; }
    public string? CooldownReason { get; set; }
    public string? Notes { get; set; }
    public long CreatedAtUtc { get; set; } = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
    public long UpdatedAtUtc { get; set; } = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
}

public class AiAccountWorkerLink
{
    public Guid AccountId { get; set; }
    public Guid WorkerId { get; set; }
    public bool IsPrimary { get; set; } = true;
    public long LinkedAtUtc { get; set; } = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
}

public class AiQuotaSnapshot
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid? AccountId { get; set; }
    public Guid? WorkerId { get; set; }
    public string Provider { get; set; } = "agy";
    public TelemetrySource DataSource { get; set; } = TelemetrySource.Unknown;
    public long? RequestsUsed { get; set; }
    public long? RequestsLimit { get; set; }
    public long? TokensInput { get; set; }
    public long? TokensOutput { get; set; }
    public double? PrimaryRemainingPercent { get; set; }
    public double? SecondaryRemainingPercent { get; set; }
    public decimal? CreditsBalance { get; set; }
    public long? PrimaryResetAtUtc { get; set; }
    public long? SecondaryResetAtUtc { get; set; }
    public QuotaRateLimitStatus RateLimitStatus { get; set; } = QuotaRateLimitStatus.Unknown;
    public string? DiagnosticMessage { get; set; }
    public string? RawSummaryJson { get; set; }
    public long CapturedAtUtc { get; set; } = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
}

public class AiUsageLedgerEntry
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid? AccountId { get; set; }
    public Guid? WorkerId { get; set; }
    public string? ExecutionId { get; set; }
    public string Provider { get; set; } = "agy";
    public string? Model { get; set; }
    public string? Effort { get; set; }
    public long InputTokens { get; set; }
    public long OutputTokens { get; set; }
    public int RequestCount { get; set; } = 1;
    public TelemetrySource DataSource { get; set; } = TelemetrySource.LocallyMeasured;
    public long RecordedAtUtc { get; set; } = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
}
