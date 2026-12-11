using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using FactoryCentral.Infrastructure.Docker;
using FactoryCentral.Infrastructure.Security;
using FactoryCentral.Domain.Workers;

namespace FactoryCentral.Infrastructure.Providers;

public class ProviderUnavailableException : Exception
{
    public string Code { get; } = "ProviderUnavailable";
    public string Reason { get; }

    public ProviderUnavailableException(string reason = "ConsumerPlanApplicationWrappingUnsupported")
        : base($"Provider operation unavailable: {reason}")
    {
        Reason = reason;
    }
}

public class AgyProvider : IWorkerProvider
{
    private readonly ILogger<AgyProvider> _logger;
    private readonly IConfiguration? _configuration;
    private readonly EngineClient? _docker;

    public const string ReasonUnavailable = "ConsumerPlanApplicationWrappingUnsupported";

    public AgyProvider(
        ILogger<AgyProvider> logger,
        IConfiguration? configuration = null,
        EngineClient? docker = null)
    {
        _logger = logger;
        _configuration = configuration;
        _docker = docker;
    }

    public string Key => "agy";
    public string DisplayName => "Antigravity CLI (AGY)";

    private bool IsHeadlessAuthorized =>
        string.Equals(_configuration?["Manager:AuthorizedProviders:AgyHeadless"], "true", StringComparison.OrdinalIgnoreCase);

    private bool CanRun(WorkerContext worker)
    {
        if (!IsHeadlessAuthorized) return false;
        var selected = _configuration?["Manager:RunnerAgy:WorkerId"];
        if (string.IsNullOrWhiteSpace(selected) || selected.Trim() == "*") return true;
        return selected.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
            .Any(entry => string.Equals(entry, worker.WorkerId.ToString(), StringComparison.OrdinalIgnoreCase));
    }

    public ProviderCapabilities GetCapabilities(WorkerContext worker)
    {
        if (!CanRun(worker))
        {
            return new ProviderCapabilities(
                Login: false,
                Execute: false,
                Reason: ReasonUnavailable
            );
        }

        return new ProviderCapabilities(
            Login: false,
            Execute: true,
            Reason: null
        );
    }

    public async Task<AuthProbe> ProbeAsync(WorkerContext worker, CancellationToken cancellationToken)
    {
        if (!CanRun(worker))
        {
            return new AuthProbe(
                State: "Unknown",
                AccountLabel: null,
                VerifiedAtUtc: null,
                Diagnostic: ReasonUnavailable
            );
        }

        if (_docker == null || string.IsNullOrWhiteSpace(worker.ContainerId))
        {
            return new AuthProbe(
                State: "Unknown",
                AccountLabel: null,
                VerifiedAtUtc: null,
                Diagnostic: "WorkerContainerNotRunning"
            );
        }

        try
        {
            var res = await _docker.ExecCommandAsync(
                worker.ContainerId,
                new[]
                {
                    "sh",
                    "-lc",
                    "if ! command -v agy >/dev/null 2>&1; then exit 127; fi; if [ -d /home/worker/.gemini ] && [ -n \"$(ls -A /home/worker/.gemini 2>/dev/null)\" ]; then agy --version 2>&1 || true; exit 0; else exit 2; fi"
                },
                workingDir: "/workspace",
                user: "worker",
                timeoutSeconds: 15,
                maxOutputBytes: 16 * 1024,
                ct: cancellationToken);

            var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            if (res.ExitCode == 0)
            {
                return new AuthProbe("Authenticated", "agy-profile", now, SecretRedactor.Redact(res.Stdout.Trim()));
            }
            if (res.ExitCode == 127)
            {
                return new AuthProbe("Unavailable", null, now, "AgyCliNotInstalled");
            }
            return new AuthProbe("LoginRequired", null, now, "AgySessionDirectoryEmpty");
        }
        catch (Exception ex)
        {
            return new AuthProbe("Unknown", null, null, SecretRedactor.Redact(ex.Message));
        }
    }

    public Task<AuthInstruction> BeginLoginAsync(WorkerContext worker, CancellationToken cancellationToken)
    {
        _logger.LogWarning("Rejecting login attempt for worker {WorkerId} on provider {Provider}: {Reason}", worker.WorkerId, Key, ReasonUnavailable);
        throw new ProviderUnavailableException(ReasonUnavailable);
    }

    public Task<AuthOutcome> LogoutAsync(WorkerContext worker, CancellationToken cancellationToken)
    {
        // Safe logout clears metadata state without touching other workers' sessions
        return Task.FromResult(new AuthOutcome(
            Success: true,
            State: "Unauthenticated"
        ));
    }

    public ProviderRunRequest PrepareRun(WorkerContext worker, string prompt) =>
        PrepareRun(worker, prompt, new ProviderRunOptions());

    public ProviderRunRequest PrepareRun(WorkerContext worker, string prompt, ProviderRunOptions options)
    {
        if (!CanRun(worker))
        {
            _logger.LogWarning("Rejecting run attempt for worker {WorkerId} on provider {Provider}: {Reason}", worker.WorkerId, Key, ReasonUnavailable);
            throw new ProviderUnavailableException(ReasonUnavailable);
        }

        var timeoutSec = Math.Clamp(options.TimeoutSeconds, 5, 3600);
        return new ProviderRunRequest(
            Command: "agy",
            Arguments: new[] { "-p", prompt, "--output-format", "text", "--print-timeout", $"{timeoutSec}s" },
            EnvironmentVariables: new Dictionary<string, string>
            {
                ["HOME"] = "/home/worker"
            },
            WorkingDirectory: string.IsNullOrWhiteSpace(options.WorkingDirectory) ? "/workspace" : options.WorkingDirectory
        );
    }

    public ProviderResult InterpretExit(ProviderExit observed)
    {
        if (observed.Cancelled)
        {
            return new ProviderResult("Cancelled", "Cancelled", "Execution was cancelled.");
        }
        if (observed.TimedOut)
        {
            return new ProviderResult("TimedOut", "TimedOut", "Execution exceeded deadline.");
        }
        if (observed.ExitCode == 0)
        {
            return new ProviderResult("Succeeded", null, null);
        }

        var combined = $"{observed.Error}\n{observed.Output}".ToLowerInvariant();
        if (combined.Contains("login") ||
            combined.Contains("unauthorized") ||
            combined.Contains("not authenticated") ||
            combined.Contains("401") ||
            combined.Contains("429") ||
            combined.Contains("quota") ||
            combined.Contains("rate limit"))
        {
            return new ProviderResult(
                State: "Failed",
                DiagnosticCode: "AuthOrQuotaFailure",
                Detail: "Worker provider reported authentication or quota exhaustion. Re-authenticate or resolve quota on this worker; never fail over automatically.",
                AuthOrQuotaFailure: true);
        }

        return new ProviderResult(
            State: "Failed",
            DiagnosticCode: IsHeadlessAuthorized ? "ProviderNonZeroExit" : ReasonUnavailable,
            Detail: SecretRedactor.Redact(observed.Error ?? observed.Output ?? $"Process exited with code {observed.ExitCode}.")
        );
    }
}
