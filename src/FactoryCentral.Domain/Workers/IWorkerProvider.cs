using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace FactoryCentral.Domain.Workers;

public record WorkerContext(
    Guid WorkerId,
    string DisplayName,
    string Provider,
    string WorkspaceVolumeName,
    string AuthVolumeName,
    string? ContainerId,
    long CpuNanoCpus,
    long MemoryBytes
);

public record ProviderCapabilities(
    bool Login,
    bool Execute,
    string? Reason,
    Dictionary<string, object>? Extra = null
);

public record AuthProbe(
    string State,
    string? AccountLabel,
    long? VerifiedAtUtc,
    string? Diagnostic
);

public record AuthInstruction(
    bool Allowed,
    string? Code,
    string? Reason,
    Guid? OperationId = null
);

public record AuthOutcome(
    bool Success,
    string State,
    string? Error = null
);

public record ProviderRunOptions(
    string WorkingDirectory = "/workspace",
    int TimeoutSeconds = 600
);

public record ProviderRunRequest(
    string Command,
    string[] Arguments,
    Dictionary<string, string> EnvironmentVariables,
    string WorkingDirectory
);

public record ProviderExit(
    int ExitCode,
    string? Output,
    string? Error,
    bool TerminatedBySignal,
    bool TimedOut = false,
    bool Cancelled = false
);

public record ProviderResult(
    string State,
    string? DiagnosticCode,
    string? Detail,
    bool ToolDenied = false,
    bool AuthOrQuotaFailure = false
);

public interface IWorkerProvider
{
    string Key { get; }
    string DisplayName => Key;
    ProviderCapabilities GetCapabilities(WorkerContext worker);
    Task<AuthProbe> ProbeAsync(WorkerContext worker, CancellationToken cancellationToken);
    Task<AuthInstruction> BeginLoginAsync(WorkerContext worker, CancellationToken cancellationToken);
    Task<AuthOutcome> LogoutAsync(WorkerContext worker, CancellationToken cancellationToken);
    ProviderRunRequest PrepareRun(WorkerContext worker, string prompt);
    ProviderRunRequest PrepareRun(WorkerContext worker, string prompt, ProviderRunOptions options) => PrepareRun(worker, prompt);
    ProviderResult InterpretExit(ProviderExit observed);
}
