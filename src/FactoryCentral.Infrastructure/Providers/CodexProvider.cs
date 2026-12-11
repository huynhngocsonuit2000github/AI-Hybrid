using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using FactoryCentral.Infrastructure.Docker;
using FactoryCentral.Infrastructure.Security;
using FactoryCentral.Domain.Workers;

namespace FactoryCentral.Infrastructure.Providers;

public class CodexProvider : IWorkerProvider
{
    private readonly ILogger<CodexProvider> _logger;
    private readonly IConfiguration? _configuration;
    private readonly EngineClient? _docker;

    public const string ReasonDisabledByPolicy = "CodexExecDisabledByPolicy";

    public CodexProvider(
        ILogger<CodexProvider> logger,
        IConfiguration? configuration = null,
        EngineClient? docker = null)
    {
        _logger = logger;
        _configuration = configuration;
        _docker = docker;
    }

    public string Key => "codex";
    public string DisplayName => "OpenAI Codex CLI";

    private bool IsExecAuthorized =>
        string.Equals(_configuration?["Manager:AuthorizedProviders:CodexExec"], "true", StringComparison.OrdinalIgnoreCase);

    public ProviderCapabilities GetCapabilities(WorkerContext worker)
    {
        if (!IsExecAuthorized)
        {
            return new ProviderCapabilities(
                Login: false,
                Execute: false,
                Reason: ReasonDisabledByPolicy
            );
        }

        return new ProviderCapabilities(
            Login: true,
            Execute: true,
            Reason: null
        );
    }

    public async Task<AuthProbe> ProbeAsync(WorkerContext worker, CancellationToken cancellationToken)
    {
        if (!IsExecAuthorized)
        {
            return new AuthProbe("Unknown", null, null, ReasonDisabledByPolicy);
        }

        if (_docker == null || string.IsNullOrWhiteSpace(worker.ContainerId))
        {
            return new AuthProbe("Unknown", null, null, "WorkerContainerNotRunning");
        }

        try
        {
            var res = await _docker.ExecCommandAsync(
                worker.ContainerId,
                new[] { "sh", "-lc", "if ! command -v codex >/dev/null 2>&1; then exit 127; fi; HOME=/home/worker codex login status 2>&1" },
                workingDir: "/workspace",
                user: "worker",
                timeoutSeconds: 15,
                maxOutputBytes: 16 * 1024,
                ct: cancellationToken);

            var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            var output = SecretRedactor.Redact($"{res.Stdout}\n{res.Stderr}".Trim());

            if (res.ExitCode == 127)
            {
                return new AuthProbe("Unavailable", null, now, "CodexCliNotInstalled");
            }

            if (res.ExitCode == 0 && !output.Contains("Not logged in", StringComparison.OrdinalIgnoreCase))
            {
                var firstLine = output.Split('\n', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault()?.Trim() ?? "Authenticated";
                var safeLabel = firstLine.Length > 60 ? firstLine[..60] : firstLine;
                return new AuthProbe("Authenticated", safeLabel, now, firstLine);
            }

            return new AuthProbe("LoginRequired", null, now, string.IsNullOrWhiteSpace(output) ? "Not logged in" : output);
        }
        catch (Exception ex)
        {
            return new AuthProbe("Unknown", null, null, SecretRedactor.Redact(ex.Message));
        }
    }

    public Task<AuthInstruction> BeginLoginAsync(WorkerContext worker, CancellationToken cancellationToken)
    {
        if (!IsExecAuthorized)
        {
            throw new ProviderUnavailableException(ReasonDisabledByPolicy);
        }

        return Task.FromResult(new AuthInstruction(
            Allowed: true,
            Code: "UseInteractiveTerminal",
            Reason: "Open the worker Terminal tab and run `codex login` or `codex login --device-auth` inside the isolated worker container."
        ));
    }

    public async Task<AuthOutcome> LogoutAsync(WorkerContext worker, CancellationToken cancellationToken)
    {
        if (IsExecAuthorized && _docker != null && !string.IsNullOrWhiteSpace(worker.ContainerId))
        {
            try
            {
                await _docker.ExecCommandAsync(
                    worker.ContainerId,
                    new[] { "sh", "-lc", "if command -v codex >/dev/null 2>&1; then HOME=/home/worker codex logout >/dev/null 2>&1 || true; fi" },
                    workingDir: "/workspace",
                    user: "worker",
                    timeoutSeconds: 15,
                    maxOutputBytes: 4096,
                    ct: cancellationToken);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Codex logout failed for worker {WorkerId}", worker.WorkerId);
            }
        }

        return new AuthOutcome(Success: true, State: "Unauthenticated");
    }

    public ProviderRunRequest PrepareRun(WorkerContext worker, string prompt) =>
        PrepareRun(worker, prompt, new ProviderRunOptions());

    public ProviderRunRequest PrepareRun(WorkerContext worker, string prompt, ProviderRunOptions options)
    {
        if (!IsExecAuthorized)
        {
            throw new ProviderUnavailableException(ReasonDisabledByPolicy);
        }

        var workDir = string.IsNullOrWhiteSpace(options.WorkingDirectory) ? "/workspace" : options.WorkingDirectory;
        return new ProviderRunRequest(
            Command: "codex",
            Arguments: new[] { "exec", "-C", workDir, "--skip-git-repo-check", "--color", "never", "--", prompt },
            EnvironmentVariables: new Dictionary<string, string>
            {
                ["HOME"] = "/home/worker"
            },
            WorkingDirectory: workDir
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
        if (combined.Contains("not logged in") ||
            combined.Contains("unauthorized") ||
            combined.Contains("401") ||
            combined.Contains("429") ||
            combined.Contains("insufficient_quota") ||
            combined.Contains("quota") ||
            combined.Contains("rate limit"))
        {
            return new ProviderResult(
                State: "Failed",
                DiagnosticCode: "AuthOrQuotaFailure",
                Detail: "Codex authentication missing/expired or quota exhausted on this worker. Re-authenticate inside this worker terminal.",
                AuthOrQuotaFailure: true);
        }

        return new ProviderResult(
            State: "Failed",
            DiagnosticCode: "CodexNonZeroExit",
            Detail: SecretRedactor.Redact(observed.Error ?? observed.Output ?? $"Codex exited with code {observed.ExitCode}.")
        );
    }
}
