using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using FactoryCentral.Infrastructure.Persistence;
using FactoryCentral.Infrastructure.Workers;
using FactoryCentral.Infrastructure.Docker;
using FactoryCentral.Infrastructure.Providers;
using FactoryCentral.Infrastructure.Security;
using FactoryCentral.Infrastructure.Templates;
using FactoryCentral.Infrastructure.Workspace;
using FactoryCentral.Domain.Workers;

namespace FactoryCentral.Infrastructure.Connectivity;

public record UpdateWorkerSshRequest(string[]? AuthorizedKeys);

public record ConnectivityTestRequest(
    string? Vantage = "auto",
    bool VerifyUnauthorizedRejection = true
);

public record ConnectivityTestResultDto(
    Guid WorkerId,
    bool DockerReady,
    bool SshEnabled,
    bool SshdRunning,
    bool TcpReachable,
    bool? SshBannerReceived,
    bool? UnauthorizedKeyRejected,
    string? SshBanner,
    string? HostFingerprint,
    string Vantage,
    string? TargetHost,
    int? TargetPort,
    int? LatencyMs,
    long TestedAtUtc,
    string Summary
);

public record ToolProbeDto(
    string Id,
    string Name,
    string Status,
    string? Version,
    string? BinaryPath
);

public record SecretRefMaskDto(
    string Name,
    string MaskedValue,
    string Source
);

public record WorkerEnvironmentDto(
    Guid WorkerId,
    string RuntimeState,
    string LinuxUser,
    string Shell,
    string WorkspacePath,
    string WorkspaceVolumeName,
    string AuthPath,
    string AuthVolumeName,
    bool AuthContextAligned,
    string? ObservedHome,
    string? ObservedUser,
    Dictionary<string, string> EnvironmentVariables,
    SecretRefMaskDto[] SecretReferences,
    ToolProbeDto[] Toolchains,
    string[] ConfiguredPackages,
    long ProbedAtUtc
);

public record WorkerConnectionDto(
    Guid WorkerId,
    string DisplayName,
    string ContainerName,
    string DockerStatus,
    bool SshEnabled,
    string SshStatus,
    string NetworkName,
    string? NetworkAlias,
    string SshUsername,
    int SshInternalPort,
    string? HostBindAddress,
    int? SshHostPort,
    string? HostFingerprint,
    string[] AuthorizedPublicKeys,
    bool HasManagedSshKey,
    string WorkspaceRoot,
    string Provider,
    string AuthStatus,
    string? DockerNetworkSshCommand,
    string? HostLoopbackSshCommand,
    ConnectivityTestResultDto? LastTest,
    object MigrationPlan
);

public record ConnectionExportContractDto(
    string SchemaVersion,
    Guid WorkerId,
    string DisplayName,
    string ContainerName,
    string DockerStatus,
    ConnectionEndpointContract Connection,
    string WorkspaceRoot,
    string Provider,
    string[] Capabilities,
    string AuthStatus,
    long ExportedAtUtc
);

public record ConnectionEndpointContract(
    bool SshEnabled,
    string? Host,
    int? Port,
    string Username,
    string? Network,
    string? HostLoopbackHost,
    int? HostLoopbackPort,
    string? HostFingerprint
);

public record ConnectionBundleSshDto(
    string Host,
    int? Port,
    string N8nDockerHost,
    string DockerNetwork,
    string DockerHost,
    int DockerPort,
    string Username,
    string PrivateKey,
    string? HostFingerprint
);

public record ConnectionBundleDto(
    string SchemaVersion,
    Guid WorkerId,
    string DisplayName,
    string DockerStatus,
    ConnectionBundleSshDto Ssh,
    string WorkspaceRoot,
    string Provider,
    string[] Capabilities,
    string AiAgentPrompt,
    long ExportedAtUtc
);

public class WorkerConnectionService
{
    private readonly FactoryCentralDbContext _db;
    private readonly EngineClient _docker;
    private readonly WorkerLifecycleService _lifecycle;
    private readonly ProviderRegistry _providers;
    private readonly ManagedSshKeyService _managedSshKeys;
    private readonly IConfiguration _configuration;
    private readonly ILogger<WorkerConnectionService> _logger;
    private readonly FactoryVaultRegistry? _vaults;

    private static readonly (string Id, string Name, string Bin, string VersionCmd)[] ProbedTools =
    {
        ("agy", "Antigravity CLI (agy)", "agy", "agy --version"),
        ("codex", "OpenAI Codex CLI (codex)", "codex", "codex --version"),
        ("git", "Git", "git", "git --version"),
        ("nodejs", "Node.js", "node", "node --version"),
        ("dotnet", ".NET SDK", "dotnet", "dotnet --list-sdks"),
        ("python", "Python 3", "python3", "python3 --version"),
        ("openssh", "OpenSSH Daemon (sshd)", "sshd", "sshd -V")
    };

    public WorkerConnectionService(
        FactoryCentralDbContext db,
        EngineClient docker,
        WorkerLifecycleService lifecycle,
        ProviderRegistry providers,
        ManagedSshKeyService managedSshKeys,
        IConfiguration configuration,
        ILogger<WorkerConnectionService> logger,
        FactoryVaultRegistry? vaults = null)
    {
        _db = db;
        _docker = docker;
        _lifecycle = lifecycle;
        _providers = providers;
        _managedSshKeys = managedSshKeys;
        _configuration = configuration;
        _logger = logger;
        _vaults = vaults;
    }

    public async Task<WorkerEnvironmentDto> GetEnvironmentAsync(Guid workerId, CancellationToken ct = default)
    {
        var worker = await GetWorkerOrThrowAsync(workerId, ct);
        var env = WorkerTemplateService.DeserializeEnv(worker.EnvironmentJson);
        var secretRefs = WorkerTemplateService.DeserializeStringArray(worker.SecretRefsJson)
            .Select(r => new SecretRefMaskDto(r, "•••••••• (masked reference)", "Template / Worker Spec"))
            .ToArray();

        var configuredPackages = WorkerPackageCatalog.ParseInstalledPackages(
            worker.ConfiguredImage,
            _lifecycle.GetBaseWorkerImage()).ToArray();

        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        string? observedUser = null;
        string? observedHome = null;
        var tools = new List<ToolProbeDto>();

        var inspect = !string.IsNullOrWhiteSpace(worker.ContainerId)
            ? await SafeInspectAsync(worker.ContainerId, ct)
            : null;

        if (inspect is { Running: true })
        {
            var probed = await ProbeContainerToolchainAsync(worker.ContainerId!, worker.LinuxUser, ct);
            observedUser = probed.User;
            observedHome = probed.Home;
            tools.AddRange(probed.Tools);
        }
        else
        {
            foreach (var spec in ProbedTools)
            {
                tools.Add(new ToolProbeDto(spec.Id, spec.Name, "Unknown", null, null));
            }
        }

        var aligned = string.Equals(observedUser, worker.LinuxUser, StringComparison.Ordinal) &&
                      string.Equals(observedHome, "/home/worker", StringComparison.Ordinal);

        return new WorkerEnvironmentDto(
            WorkerId: worker.Id,
            RuntimeState: worker.RuntimeState.ToString(),
            LinuxUser: worker.LinuxUser,
            Shell: worker.Shell,
            WorkspacePath: worker.LogicalWorkspacePath,
            WorkspaceVolumeName: worker.WorkspaceVolumeName,
            AuthPath: "/home/worker",
            AuthVolumeName: worker.AuthVolumeName,
            AuthContextAligned: inspect is { Running: true } && aligned,
            ObservedHome: observedHome,
            ObservedUser: observedUser,
            EnvironmentVariables: env,
            SecretReferences: secretRefs,
            Toolchains: tools.ToArray(),
            ConfiguredPackages: configuredPackages,
            ProbedAtUtc: now
        );
    }

    public async Task<WorkerConnectionDto> GetConnectionAsync(Guid workerId, CancellationToken ct = default)
    {
        var worker = await GetWorkerOrThrowAsync(workerId, ct);
        var inspect = !string.IsNullOrWhiteSpace(worker.ContainerId)
            ? await SafeInspectAsync(worker.ContainerId, ct)
            : null;

        if (worker.SshEnabled &&
            string.IsNullOrWhiteSpace(worker.SshHostFingerprint) &&
            inspect is { Running: true })
        {
            var fp = await ReadSshHostFingerprintAsync(worker.ContainerId!, worker.LinuxUser, ct);
            if (!string.IsNullOrWhiteSpace(fp))
            {
                worker.SshHostFingerprint = fp;
                await _db.SaveChangesAsync(ct);
            }
        }

        var containerName = $"awm_{worker.Id:N}";
        var dockerStatus = inspect?.Running == true ? "Running" : worker.RuntimeState.ToString();
        var authStatus = await GetHonestAuthStatusAsync(worker, ct);
        var authKeys = WorkerTemplateService.DeserializeStringArray(worker.SshAuthorizedKeysJson);

        var sshStatus = !worker.SshEnabled
            ? (worker.TemplateId == null ? "Not configured (Legacy / Custom)" : "Disabled")
            : (inspect?.Running == true ? "Enabled (Running)" : "Enabled (Container Stopped)");

        var hostAlias = string.IsNullOrWhiteSpace(worker.NetworkAlias) ? containerName : worker.NetworkAlias;
        var netName = string.IsNullOrWhiteSpace(worker.NetworkMode) ? $"awm_net_{worker.Id:N}" : worker.NetworkMode!;

        string? dockerCmd = worker.SshEnabled
            ? $"ssh -p {worker.SshInternalPort} {worker.SshUsername}@{hostAlias}"
            : null;
        string? hostCmd = worker.SshEnabled && worker.SshHostPort.HasValue
            ? $"ssh -p {worker.SshHostPort.Value} {worker.SshUsername}@{worker.SshBindHost ?? "127.0.0.1"}"
            : null;

        ConnectivityTestResultDto? lastTest = null;
        if (!string.IsNullOrWhiteSpace(worker.LastConnectivityCheckJson))
        {
            try
            {
                lastTest = JsonSerializer.Deserialize<ConnectivityTestResultDto>(worker.LastConnectivityCheckJson);
            }
            catch { }
        }

        var migrationPlan = new
        {
            required = !worker.SshEnabled,
            preservesVolumes = true,
            preservesContainerWhenReadOnly = true,
            summary = worker.SshEnabled
                ? "Opt-in SSH is active on this worker with persistent host key storage under /home/worker/.awm/ssh."
                : "SSH is disabled on this worker. Use Recreate Worker (Preview -> Confirm) with OpenSSH enabled to expose port 2222 without losing /workspace or /home/worker auth volumes."
        };

        return new WorkerConnectionDto(
            WorkerId: worker.Id,
            DisplayName: worker.DisplayName,
            ContainerName: containerName,
            DockerStatus: dockerStatus,
            SshEnabled: worker.SshEnabled,
            SshStatus: sshStatus,
            NetworkName: netName,
            NetworkAlias: hostAlias,
            SshUsername: worker.SshUsername,
            SshInternalPort: worker.SshInternalPort,
            HostBindAddress: worker.SshHostPort.HasValue ? (worker.SshBindHost ?? "127.0.0.1") : null,
            SshHostPort: worker.SshHostPort,
            HostFingerprint: worker.SshHostFingerprint,
            AuthorizedPublicKeys: authKeys,
            HasManagedSshKey: !string.IsNullOrWhiteSpace(worker.ManagedSshPrivateKeyProtected),
            WorkspaceRoot: worker.LogicalWorkspacePath,
            Provider: worker.Provider,
            AuthStatus: authStatus,
            DockerNetworkSshCommand: dockerCmd,
            HostLoopbackSshCommand: hostCmd,
            LastTest: lastTest,
            MigrationPlan: migrationPlan
        );
    }

    public async Task<ConnectionExportContractDto> ExportConnectionAsync(Guid workerId, CancellationToken ct = default)
    {
        var conn = await GetConnectionAsync(workerId, ct);
        var env = await GetEnvironmentAsync(workerId, ct);

        // Include only strictly verified executables when running, otherwise configured package IDs or empty.
        var capabilities = env.Toolchains
            .Where(t => string.Equals(t.Status, "Verified", StringComparison.Ordinal))
            .Select(t => t.Id)
            .ToArray();

        if (capabilities.Length == 0 && env.RuntimeState != "Running")
        {
            capabilities = env.ConfiguredPackages;
        }

        return new ConnectionExportContractDto(
            SchemaVersion: "1.0",
            WorkerId: conn.WorkerId,
            DisplayName: conn.DisplayName,
            ContainerName: conn.ContainerName,
            DockerStatus: conn.DockerStatus,
            Connection: new ConnectionEndpointContract(
                SshEnabled: conn.SshEnabled,
                Host: conn.SshEnabled ? (conn.NetworkAlias ?? conn.ContainerName) : null,
                Port: conn.SshEnabled ? conn.SshInternalPort : null,
                Username: conn.SshUsername,
                Network: conn.NetworkName,
                HostLoopbackHost: conn.HostBindAddress,
                HostLoopbackPort: conn.SshHostPort,
                HostFingerprint: conn.HostFingerprint
            ),
            WorkspaceRoot: conn.WorkspaceRoot,
            Provider: conn.Provider,
            Capabilities: capabilities,
            AuthStatus: conn.AuthStatus,
            ExportedAtUtc: DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
        );
    }

    public async Task<ConnectionBundleDto> ExportConnectionBundleAsync(Guid workerId, CancellationToken ct = default)
    {
        var worker = await GetWorkerOrThrowAsync(workerId, ct);
        if (!worker.SshEnabled)
        {
            throw new InvalidOperationException(
                "SSH is disabled on this worker. Enable SSH via Recreate Worker (Opt-In SSH Migration) first.");
        }

        var privateKey = _managedSshKeys.UnprotectPrivateKey(worker.ManagedSshPrivateKeyProtected);
        if (string.IsNullOrWhiteSpace(privateKey))
        {
            throw new InvalidOperationException(
                "This worker does not have a managed SSH keypair yet. Click 'Generate / Rotate Managed Key' first.");
        }

        var conn = await GetConnectionAsync(workerId, ct);
        var env = await GetEnvironmentAsync(workerId, ct);
        var capabilities = env.Toolchains
            .Where(t => string.Equals(t.Status, "Verified", StringComparison.Ordinal))
            .Select(t => t.Id)
            .ToArray();
        if (capabilities.Length == 0 && env.RuntimeState != "Running")
        {
            capabilities = env.ConfiguredPackages;
        }

        var hostLoopback = conn.HostBindAddress ?? "127.0.0.1";
        var hostPort = conn.SshHostPort;
        var dockerHost = conn.NetworkAlias ?? conn.ContainerName;
        var prompt =
            $"Connect to worker '{conn.DisplayName}' via SSH as user '{conn.SshUsername}'. " +
            (hostPort.HasValue
                ? $"From Windows/host Runner: {hostLoopback}:{hostPort}. From n8n Docker container: host.docker.internal:{hostPort} (or {dockerHost}:{conn.SshInternalPort} on Docker network '{conn.NetworkName}'). "
                : $"From Docker network '{conn.NetworkName}': {dockerHost}:{conn.SshInternalPort}. ") +
            $"Working directory: {conn.WorkspaceRoot}. Authenticate using the included OpenSSH privateKey.";

        return new ConnectionBundleDto(
            SchemaVersion: "1.0-bundle",
            WorkerId: conn.WorkerId,
            DisplayName: conn.DisplayName,
            DockerStatus: conn.DockerStatus,
            Ssh: new ConnectionBundleSshDto(
                Host: hostLoopback,
                Port: hostPort,
                N8nDockerHost: "host.docker.internal",
                DockerNetwork: conn.NetworkName,
                DockerHost: dockerHost,
                DockerPort: conn.SshInternalPort,
                Username: conn.SshUsername,
                PrivateKey: privateKey,
                HostFingerprint: conn.HostFingerprint
            ),
            WorkspaceRoot: conn.WorkspaceRoot,
            Provider: conn.Provider,
            Capabilities: capabilities,
            AiAgentPrompt: prompt,
            ExportedAtUtc: DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
        );
    }

    public async Task<WorkerConnectionDto> RotateManagedSshKeyAsync(Guid workerId, CancellationToken ct = default)
    {
        var worker = await GetWorkerOrThrowAsync(workerId, ct);
        if (!worker.SshEnabled)
        {
            throw new InvalidOperationException(
                "SSH is disabled on this worker. Enable SSH via Recreate Worker (Opt-In SSH Migration) first.");
        }

        var generated = await _managedSshKeys.GenerateKeyPairAsync(workerId, ct);
        var existingKeys = WorkerTemplateService.DeserializeStringArray(worker.SshAuthorizedKeysJson)
            .Where(k => !k.Contains("awm-managed-", StringComparison.OrdinalIgnoreCase))
            .ToList();
        existingKeys.Insert(0, generated.PublicKey);

        worker.ManagedSshPrivateKeyProtected = generated.ProtectedPrivateKey;
        worker.SshAuthorizedKeysJson = JsonSerializer.Serialize(existingKeys);
        worker.Revision++;
        await _db.SaveChangesAsync(ct);

        if (!string.IsNullOrWhiteSpace(worker.ContainerId))
        {
            var inspect = await SafeInspectAsync(worker.ContainerId, ct);
            if (inspect is { Running: true })
            {
                await SyncAuthorizedKeysIntoContainerAsync(worker.ContainerId, worker.LinuxUser, existingKeys, ct);
            }
        }

        var poolEntry = await _db.WorkerPool.FirstOrDefaultAsync(p => p.WorkerId == workerId, ct);
        if (poolEntry is not null && _vaults is not null)
        {
            var plainKey = _managedSshKeys.UnprotectPrivateKey(worker.ManagedSshPrivateKeyProtected);
            if (!string.IsNullOrWhiteSpace(plainKey))
            {
                poolEntry.ProtectedPrivateKey = _vaults.WorkerSshKeys.Protect(workerId, plainKey);
                poolEntry.SshStatus = "connected";
                poolEntry.Detail = null;
                if (poolEntry.IsPaused && (poolEntry.PausedReason?.Contains("SSH", StringComparison.OrdinalIgnoreCase) ?? false))
                {
                    poolEntry.IsPaused = false;
                    poolEntry.PausedReason = null;
                    poolEntry.PausedAt = null;
                }
                poolEntry.Revision = Guid.NewGuid().ToString("N");
                poolEntry.UpdatedAtUtc = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                await _db.SaveChangesAsync(ct);
            }
        }

        return await GetConnectionAsync(workerId, ct);
    }

    public async Task<WorkerConnectionDto> UpdateAuthorizedKeysAsync(
        Guid workerId,
        UpdateWorkerSshRequest req,
        CancellationToken ct = default)
    {
        var worker = await GetWorkerOrThrowAsync(workerId, ct);
        if (!worker.SshEnabled)
        {
            throw new InvalidOperationException(
                "SSH is disabled on this worker. Preview and run Recreate Worker with SSH enabled before adding authorized public keys.");
        }

        var validatedKeys = PathSafetyValidator.ValidateSshPublicKeys(req.AuthorizedKeys);
        worker.SshAuthorizedKeysJson = JsonSerializer.Serialize(validatedKeys);
        worker.Revision++;
        await _db.SaveChangesAsync(ct);

        if (!string.IsNullOrWhiteSpace(worker.ContainerId))
        {
            var inspect = await SafeInspectAsync(worker.ContainerId, ct);
            if (inspect is { Running: true })
            {
                await SyncAuthorizedKeysIntoContainerAsync(worker.ContainerId, worker.LinuxUser, validatedKeys, ct);
            }
        }

        return await GetConnectionAsync(workerId, ct);
    }

    public async Task SyncAuthorizedKeysIntoContainerAsync(
        string containerId,
        string linuxUser,
        IEnumerable<string> publicKeys,
        CancellationToken ct = default)
    {
        var normalized = string.Join('\n', publicKeys.Where(k => !string.IsNullOrWhiteSpace(k))).Trim();
        var content = string.IsNullOrEmpty(normalized) ? string.Empty : normalized + "\n";
        var b64 = Convert.ToBase64String(Encoding.UTF8.GetBytes(content));

        var cmd = $"mkdir -p /home/worker/.awm/ssh && chmod 700 /home/worker/.awm /home/worker/.awm/ssh && printf '%s' '{b64}' | base64 -d > /home/worker/.awm/ssh/authorized_keys && chmod 600 /home/worker/.awm/ssh/authorized_keys";
        await _docker.ExecCommandAsync(
            containerId,
            new[] { "sh", "-lc", cmd },
            workingDir: "/home/worker",
            user: linuxUser,
            timeoutSeconds: 10,
            maxOutputBytes: 4096,
            ct: ct);
    }

    public async Task<ConnectivityTestResultDto> TestConnectivityAsync(
        Guid workerId,
        ConnectivityTestRequest req,
        CancellationToken ct = default)
    {
        var worker = await GetWorkerOrThrowAsync(workerId, ct);
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var containerName = $"awm_{worker.Id:N}";
        var inspect = !string.IsNullOrWhiteSpace(worker.ContainerId)
            ? await SafeInspectAsync(worker.ContainerId, ct)
            : null;
        var dockerReady = inspect?.Running == true;

        if (!dockerReady)
        {
            var stoppedResult = new ConnectivityTestResultDto(
                WorkerId: worker.Id,
                DockerReady: false,
                SshEnabled: worker.SshEnabled,
                SshdRunning: false,
                TcpReachable: false,
                SshBannerReceived: null,
                UnauthorizedKeyRejected: null,
                SshBanner: null,
                HostFingerprint: worker.SshHostFingerprint,
                Vantage: "manager",
                TargetHost: worker.NetworkAlias ?? containerName,
                TargetPort: worker.SshEnabled ? worker.SshInternalPort : null,
                LatencyMs: null,
                TestedAtUtc: now,
                Summary: "Worker container is not running. Start the container before testing connectivity.");
            worker.LastConnectivityCheckJson = JsonSerializer.Serialize(stoppedResult);
            await _db.SaveChangesAsync(ct);
            return stoppedResult;
        }

        if (!worker.SshEnabled)
        {
            var disabledResult = new ConnectivityTestResultDto(
                WorkerId: worker.Id,
                DockerReady: true,
                SshEnabled: false,
                SshdRunning: false,
                TcpReachable: false,
                SshBannerReceived: null,
                UnauthorizedKeyRejected: null,
                SshBanner: null,
                HostFingerprint: null,
                Vantage: "manager",
                TargetHost: null,
                TargetPort: null,
                LatencyMs: null,
                TestedAtUtc: now,
                Summary: "Docker container is running, but SSH access is Disabled / Not configured on this worker.");
            worker.LastConnectivityCheckJson = JsonSerializer.Serialize(disabledResult);
            await _db.SaveChangesAsync(ct);
            return disabledResult;
        }

        // 1. Check sshd process & host fingerprint inside running container
        var sshdCheck = await _docker.ExecCommandAsync(
            worker.ContainerId!,
            new[] { "sh", "-lc", "pgrep -x sshd >/dev/null 2>&1 && echo SSHD_UP || echo SSHD_DOWN; if [ -f /home/worker/.awm/ssh/ssh_host_ed25519_key.pub ]; then ssh-keygen -lf /home/worker/.awm/ssh/ssh_host_ed25519_key.pub; fi" },
            workingDir: "/home/worker",
            user: worker.LinuxUser,
            timeoutSeconds: 10,
            maxOutputBytes: 4096,
            ct: ct);

        var sshdRunning = sshdCheck.Stdout.Contains("SSHD_UP", StringComparison.Ordinal);
        var fp = ExtractFingerprint(sshdCheck.Stdout) ?? worker.SshHostFingerprint;
        if (!string.IsNullOrWhiteSpace(fp) && fp != worker.SshHostFingerprint)
        {
            worker.SshHostFingerprint = fp;
        }

        // 2. Determine reachable host:port from manager vantage
        var requestedVantage = (req.Vantage ?? "auto").Trim().ToLowerInvariant();
        var candidateHost = worker.NetworkAlias ?? containerName;
        var candidatePort = worker.SshInternalPort;
        var effectiveVantage = "docker-network";

        if (requestedVantage == "host-loopback" || (!File.Exists("/.dockerenv") && worker.SshHostPort.HasValue))
        {
            candidateHost = worker.SshBindHost ?? "127.0.0.1";
            candidatePort = worker.SshHostPort ?? worker.SshInternalPort;
            effectiveVantage = "host-loopback";
        }

        // 3. Real TCP + SSH-2.0 banner check
        var sw = Stopwatch.StartNew();
        var tcpOk = false;
        string? banner = null;
        bool? bannerOk = null;
        string? tcpErr = null;

        try
        {
            using var tcp = new TcpClient();
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(5));
            await tcp.ConnectAsync(candidateHost, candidatePort, timeoutCts.Token);
            tcpOk = true;

            var stream = tcp.GetStream();
            stream.ReadTimeout = 3000;
            var buf = new byte[256];
            var read = await stream.ReadAsync(buf.AsMemory(0, buf.Length), timeoutCts.Token);
            if (read > 0)
            {
                banner = Encoding.ASCII.GetString(buf, 0, read).Trim();
                bannerOk = banner.StartsWith("SSH-2.0-", StringComparison.Ordinal);
            }
        }
        catch (Exception ex)
        {
            tcpErr = ex.Message;
            if (effectiveVantage == "docker-network" && worker.SshHostPort.HasValue)
            {
                // Retry loopback fallback if manager runs outside ai-workers network
                try
                {
                    using var tcp2 = new TcpClient();
                    using var cts2 = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    cts2.CancelAfter(TimeSpan.FromSeconds(4));
                    var lbHost = worker.SshBindHost ?? "127.0.0.1";
                    await tcp2.ConnectAsync(lbHost, worker.SshHostPort.Value, cts2.Token);
                    tcpOk = true;
                    candidateHost = lbHost;
                    candidatePort = worker.SshHostPort.Value;
                    effectiveVantage = "host-loopback";
                    tcpErr = null;

                    var buf2 = new byte[256];
                    var read2 = await tcp2.GetStream().ReadAsync(buf2.AsMemory(0, buf2.Length), cts2.Token);
                    if (read2 > 0)
                    {
                        banner = Encoding.ASCII.GetString(buf2, 0, read2).Trim();
                        bannerOk = banner.StartsWith("SSH-2.0-", StringComparison.Ordinal);
                    }
                }
                catch { }
            }
        }

        sw.Stop();

        // 4. Optional bounded public-key enforcement check (generates throwaway ephemeral key, ensures server REJECTS it)
        bool? unauthRejected = null;
        if (tcpOk && req.VerifyUnauthorizedRejection)
        {
            unauthRejected = await ProbeUnauthorizedKeyRejectionAsync(candidateHost, candidatePort, worker.SshUsername, ct);
        }

        var summaryParts = new List<string>
        {
            $"Docker Running",
            sshdRunning ? "sshd active" : "sshd not running",
            tcpOk ? $"TCP reachable at {candidateHost}:{candidatePort}" : $"TCP unreachable ({tcpErr ?? "refused"})"
        };
        if (bannerOk == true) summaryParts.Add($"SSH banner verified ({banner})");
        if (unauthRejected.HasValue)
        {
            summaryParts.Add(unauthRejected.Value ? "unauthorized key rejected cleanly" : "unauthorized key probe inconclusive");
        }

        var result = new ConnectivityTestResultDto(
            WorkerId: worker.Id,
            DockerReady: true,
            SshEnabled: true,
            SshdRunning: sshdRunning,
            TcpReachable: tcpOk,
            SshBannerReceived: bannerOk,
            UnauthorizedKeyRejected: unauthRejected,
            SshBanner: banner,
            HostFingerprint: fp,
            Vantage: effectiveVantage,
            TargetHost: candidateHost,
            TargetPort: candidatePort,
            LatencyMs: (int)sw.ElapsedMilliseconds,
            TestedAtUtc: now,
            Summary: string.Join("; ", summaryParts) + "."
        );

        worker.LastConnectivityCheckJson = JsonSerializer.Serialize(result);
        await _db.SaveChangesAsync(ct);
        return result;
    }

    private async Task<bool?> ProbeUnauthorizedKeyRejectionAsync(string host, int port, string username, CancellationToken ct)
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"awm-ssh-probe-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        var keyPath = Path.Combine(tempDir, "id_ed25519");

        try
        {
            using var kg = Process.Start(new ProcessStartInfo
            {
                FileName = "ssh-keygen",
                Arguments = $"-q -t ed25519 -N \"\" -f \"{keyPath}\"",
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false
            });
            if (kg == null) return null;
            await kg.WaitForExitAsync(ct);
            if (kg.ExitCode != 0) return null;

            using var sshProc = Process.Start(new ProcessStartInfo
            {
                FileName = "ssh",
                Arguments = $"-o BatchMode=yes -o StrictHostKeyChecking=no -o UserKnownHostsFile=/dev/null -o IdentitiesOnly=yes -o ConnectTimeout=5 -i \"{keyPath}\" -p {port} {username}@{host} id",
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false
            });
            if (sshProc == null) return null;

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(8));
            await sshProc.WaitForExitAsync(timeoutCts.Token);
            var err = await sshProc.StandardError.ReadToEndAsync(timeoutCts.Token);
            return sshProc.ExitCode != 0 &&
                   (err.Contains("Permission denied", StringComparison.OrdinalIgnoreCase) ||
                    err.Contains("Authentication failed", StringComparison.OrdinalIgnoreCase));
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Skipped SSH CLI unauthorized rejection probe on {Host}:{Port}", host, port);
            return null;
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    private async Task<(string? User, string? Home, List<ToolProbeDto> Tools)> ProbeContainerToolchainAsync(
        string containerId,
        string linuxUser,
        CancellationToken ct)
    {
        const string probeScript = """
export PATH=/usr/local/bin:/home/worker/.local/bin:/usr/share/dotnet:/usr/local/sbin:/usr/sbin:/usr/bin:/sbin:/bin
echo "UID_USER=$(id -un)"
echo "HOME_DIR=$HOME"
for pair in 'agy:agy --version' 'codex:codex --version' 'git:git --version' 'nodejs:node --version' 'dotnet:dotnet --list-sdks' 'python:python3 --version' 'openssh:sshd -V'; do
  id="${pair%%:*}"
  cmd_full="${pair#*:}"
  bin="${cmd_full%% *}"
  if loc="$(command -v "$bin" 2>/dev/null)"; then
    if [ "$id" = "dotnet" ]; then
      ver="$(dotnet --list-sdks 2>/dev/null | head -n 1 | tr -d '\r')"
      if [ -n "$ver" ]; then
        echo "TOOL|$id|Verified|$loc|$ver"
      else
        echo "TOOL|$id|Missing||"
      fi
    elif [ "$id" = "openssh" ]; then
      ver="$(sshd -V 2>&1 | head -n 1 | tr -d '\r')"
      echo "TOOL|$id|Verified|$loc|$ver"
    else
      if out="$($cmd_full 2>&1)"; then
        ver="$(printf '%s\n' "$out" | head -n 1 | tr -d '\r')"
        echo "TOOL|$id|Verified|$loc|$ver"
      else
        echo "TOOL|$id|Missing||"
      fi
    fi
  else
    echo "TOOL|$id|Missing||"
  fi
done
""";
        var toolsById = new Dictionary<string, ToolProbeDto>(StringComparer.OrdinalIgnoreCase);
        string? observedUser = null;
        string? observedHome = null;

        try
        {
            var res = await _docker.ExecCommandAsync(
                containerId,
                new[] { "bash", "-c", probeScript },
                workingDir: "/workspace",
                user: linuxUser,
                timeoutSeconds: 15,
                maxOutputBytes: 32 * 1024,
                ct: ct);

            foreach (var rawLine in res.Stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries))
            {
                var line = rawLine.Trim();
                if (line.StartsWith("UID_USER=", StringComparison.Ordinal))
                {
                    observedUser = line["UID_USER=".Length..];
                }
                else if (line.StartsWith("HOME_DIR=", StringComparison.Ordinal))
                {
                    observedHome = line["HOME_DIR=".Length..];
                }
                else if (line.StartsWith("TOOL|", StringComparison.Ordinal))
                {
                    var parts = line.Split('|', 5);
                    if (parts.Length >= 3)
                    {
                        var id = parts[1];
                        var status = parts[2];
                        var binPath = parts.Length > 3 && !string.IsNullOrWhiteSpace(parts[3]) ? parts[3] : null;
                        var version = parts.Length > 4 && !string.IsNullOrWhiteSpace(parts[4]) ? SecretRedactor.Redact(parts[4]) : null;
                        var display = ProbedTools.FirstOrDefault(p => p.Id == id).Name ?? id;
                        toolsById[id] = new ToolProbeDto(id, display, status, version, binPath);
                    }
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Toolchain probe failed for container {ContainerId}", containerId);
        }

        var result = new List<ToolProbeDto>();
        foreach (var spec in ProbedTools)
        {
            result.Add(toolsById.TryGetValue(spec.Id, out var dto)
                ? dto
                : new ToolProbeDto(spec.Id, spec.Name, "Unknown", null, null));
        }

        return (observedUser, observedHome, result);
    }

    private async Task<string?> ReadSshHostFingerprintAsync(string containerId, string linuxUser, CancellationToken ct)
    {
        try
        {
            var res = await _docker.ExecCommandAsync(
                containerId,
                new[] { "sh", "-lc", "if [ -f /home/worker/.awm/ssh/ssh_host_ed25519_key.pub ]; then ssh-keygen -lf /home/worker/.awm/ssh/ssh_host_ed25519_key.pub; fi" },
                workingDir: "/home/worker",
                user: linuxUser,
                timeoutSeconds: 8,
                maxOutputBytes: 4096,
                ct: ct);
            return ExtractFingerprint(res.Stdout);
        }
        catch
        {
            return null;
        }
    }

    private static string? ExtractFingerprint(string text)
    {
        foreach (var line in text.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            if (line.Contains("SHA256:", StringComparison.Ordinal))
            {
                var tokens = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                var fpToken = tokens.FirstOrDefault(t => t.StartsWith("SHA256:", StringComparison.Ordinal));
                if (!string.IsNullOrWhiteSpace(fpToken))
                {
                    return fpToken.Trim();
                }
            }
        }
        return null;
    }

    private async Task<string> GetHonestAuthStatusAsync(Worker worker, CancellationToken ct)
    {
        if (_providers.TryGetProvider(worker.Provider, out var prov) && prov != null)
        {
            var ctx = new WorkerContext(
                worker.Id,
                worker.DisplayName,
                worker.Provider,
                worker.WorkspaceVolumeName,
                worker.AuthVolumeName,
                worker.ContainerId,
                worker.CpuNanoCpus,
                worker.MemoryBytes);
            var probe = await prov.ProbeAsync(ctx, ct);
            return probe.State;
        }

        return "Unknown";
    }

    private async Task<Worker> GetWorkerOrThrowAsync(Guid id, CancellationToken ct)
    {
        var w = await _db.Workers.FirstOrDefaultAsync(x => x.Id == id && !x.IsDeleted, ct);
        if (w == null)
        {
            throw new KeyNotFoundException($"Worker {id} not found.");
        }
        return w;
    }

    private async Task<DockerContainerInspect?> SafeInspectAsync(string containerId, CancellationToken ct)
    {
        try
        {
            return await _docker.InspectContainerAsync(containerId, ct);
        }
        catch
        {
            return null;
        }
    }
}
