using System;
using System.Collections.Generic;
using System.Formats.Tar;
using System.IO;
using System.IO.Pipes;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;

namespace FactoryCentral.Infrastructure.Docker;

public class DockerVersionInfo
{
    public string Version { get; set; } = string.Empty;
    public string ApiVersion { get; set; } = "1.44";
    public string MinApiVersion { get; set; } = "1.24";
    public string Os { get; set; } = string.Empty;
    public string Arch { get; set; } = string.Empty;
}

public class DockerContainerInspect
{
    public string Id { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string Image { get; set; } = string.Empty;
    public string Status { get; set; } = string.Empty; // created, running, paused, restarting, removing, exited, dead
    public bool Running { get; set; }
    public int ExitCode { get; set; }
    public string? Error { get; set; }
    public Dictionary<string, string> Labels { get; set; } = new();
}

public class DockerContainerStats
{
    public double CpuPercent { get; set; }
    public long MemoryUsageBytes { get; set; }
    public long MemoryLimitBytes { get; set; }
    public long TimestampUtc { get; set; } = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
}

public sealed record DockerExecResult(
    int ExitCode,
    string Stdout,
    string Stderr,
    bool Truncated
);

public sealed record DockerExecInspect(
    string ExecId,
    bool Running,
    int ExitCode,
    int Pid
);

public sealed record DockerStreamingExecResult(
    string ExecId,
    int ExitCode,
    string Stdout,
    string Stderr,
    bool Truncated,
    bool TimedOut,
    bool Cancelled
);

public sealed class DockerExecSession : IDisposable
{
    public string ExecId { get; }
    public Stream Stream { get; }
    public ReadOnlyMemory<byte> InitialBuffer { get; }

    public DockerExecSession(string execId, Stream stream, ReadOnlyMemory<byte> initialBuffer)
    {
        ExecId = execId;
        Stream = stream;
        InitialBuffer = initialBuffer;
    }

    public void Dispose()
    {
        try
        {
            Stream.Dispose();
        }
        catch
        {
            // Ignore disposal errors on already-closed sockets/pipes
        }
    }
}

public class EngineClient : IDisposable
{
    private readonly string _socketOrEndpoint;
    private readonly HttpClient _httpClient;
    private readonly HttpClient _buildHttpClient;
    private readonly string? _runnerWorkerId;
    private readonly string? _runnerSandboxProfile;
    private readonly string? _runnerSandboxImage;
    private string _negotiatedApiVersion = "v1.44";
    private bool _versionNegotiated;
    private readonly SemaphoreSlim _initLock = new(1, 1);

    public EngineClient(string socketOrEndpoint, string? runnerWorkerId = null, string? runnerSandboxProfile = null,
        string? runnerSandboxImage = null)
    {
        _socketOrEndpoint = socketOrEndpoint;
        _runnerWorkerId = runnerWorkerId;
        _runnerSandboxProfile = runnerSandboxProfile;
        _runnerSandboxImage = runnerSandboxImage;

        var handler = new SocketsHttpHandler
        {
            ConnectCallback = async (context, cancellationToken) =>
            {
                return await OpenTransportStreamAsync(cancellationToken);
            }
        };

        _httpClient = new HttpClient(handler, disposeHandler: false)
        {
            BaseAddress = new Uri("http://localhost"),
            Timeout = TimeSpan.FromSeconds(60)
        };

        _buildHttpClient = new HttpClient(handler, disposeHandler: true)
        {
            BaseAddress = new Uri("http://localhost"),
            Timeout = TimeSpan.FromMinutes(15)
        };
    }

    private async Task<Stream> OpenTransportStreamAsync(CancellationToken cancellationToken)
    {
        if (_socketOrEndpoint.StartsWith("tcp://", StringComparison.OrdinalIgnoreCase) ||
            _socketOrEndpoint.StartsWith("http://", StringComparison.OrdinalIgnoreCase))
        {
            var uri = new Uri(_socketOrEndpoint.Replace("tcp://", "http://", StringComparison.OrdinalIgnoreCase));
            var socket = new Socket(SocketType.Stream, ProtocolType.Tcp);
            using var connectCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            connectCts.CancelAfter(TimeSpan.FromSeconds(5));
            await socket.ConnectAsync(uri.Host, uri.Port, connectCts.Token);
            return new NetworkStream(socket, ownsSocket: true);
        }

        if (_socketOrEndpoint.StartsWith("npipe://", StringComparison.OrdinalIgnoreCase) ||
            _socketOrEndpoint.StartsWith(@"\\.\pipe\", StringComparison.OrdinalIgnoreCase) ||
            _socketOrEndpoint.StartsWith("//./pipe/", StringComparison.OrdinalIgnoreCase))
        {
            var (serverName, pipeName) = ParseNamedPipeEndpoint(_socketOrEndpoint);
            var pipeClient = new NamedPipeClientStream(serverName, pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
            using var connectCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            connectCts.CancelAfter(TimeSpan.FromSeconds(5));
            await pipeClient.ConnectAsync(connectCts.Token);
            return pipeClient;
        }

        // Default to Unix Domain Socket
        var unixPath = _socketOrEndpoint.StartsWith("unix://", StringComparison.OrdinalIgnoreCase)
            ? _socketOrEndpoint[7..]
            : _socketOrEndpoint;

        var unixEndpoint = new UnixDomainSocketEndPoint(unixPath);
        var unixSocket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        using var unixConnectCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        unixConnectCts.CancelAfter(TimeSpan.FromSeconds(5));
        await unixSocket.ConnectAsync(unixEndpoint, unixConnectCts.Token);
        return new NetworkStream(unixSocket, ownsSocket: true);
    }

    public static (string ServerName, string PipeName) ParseNamedPipeEndpoint(string endpoint)
    {
        var normalized = endpoint.Replace('\\', '/').Trim();
        if (normalized.StartsWith("npipe:", StringComparison.OrdinalIgnoreCase))
            normalized = normalized[6..];

        normalized = normalized.TrimStart('/');
        const string pipeMarker = "/pipe/";
        var markerIndex = normalized.IndexOf(pipeMarker, StringComparison.OrdinalIgnoreCase);
        if (markerIndex > 0)
        {
            var server = normalized[..markerIndex];
            var pipe = normalized[(markerIndex + pipeMarker.Length)..].Trim('/');
            return (string.IsNullOrWhiteSpace(server) ? "." : server, pipe);
        }

        if (normalized.StartsWith("pipe/", StringComparison.OrdinalIgnoreCase))
            return (".", normalized[5..].Trim('/'));

        return (".", normalized.Trim('/'));
    }

    public async Task<DockerVersionInfo> GetVersionAsync(CancellationToken ct = default)
    {
        await EnsureNegotiatedVersionAsync(ct);
        var res = await _httpClient.GetAsync($"/{_negotiatedApiVersion}/version", ct);
        res.EnsureSuccessStatusCode();
        var doc = await res.Content.ReadFromJsonAsync<JsonObject>(cancellationToken: ct);

        return new DockerVersionInfo
        {
            Version = doc?["Version"]?.ToString() ?? string.Empty,
            ApiVersion = doc?["ApiVersion"]?.ToString() ?? "1.44",
            MinApiVersion = doc?["MinAPIVersion"]?.ToString() ?? "1.24",
            Os = doc?["Os"]?.ToString() ?? string.Empty,
            Arch = doc?["Arch"]?.ToString() ?? string.Empty
        };
    }

    private async Task EnsureNegotiatedVersionAsync(CancellationToken ct = default)
    {
        if (_versionNegotiated) return;

        await _initLock.WaitAsync(ct);
        try
        {
            if (_versionNegotiated) return;

            using var versionCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            versionCts.CancelAfter(TimeSpan.FromSeconds(5));

            var res = await _httpClient.GetAsync("/version", versionCts.Token);
            if (res.IsSuccessStatusCode)
            {
                var doc = await res.Content.ReadFromJsonAsync<JsonObject>(cancellationToken: ct);
                var serverApiVersion = doc?["ApiVersion"]?.ToString();
                if (!string.IsNullOrEmpty(serverApiVersion))
                {
                    // Use up to 1.44 or server version if lower
                    if (Version.TryParse(serverApiVersion, out var sVer) && sVer < new Version(1, 44))
                    {
                        _negotiatedApiVersion = $"v{serverApiVersion}";
                    }
                    else
                    {
                        _negotiatedApiVersion = "v1.44";
                    }
                }
            }
            _versionNegotiated = true;
        }
        finally
        {
            _initLock.Release();
        }
    }

    public async Task<string?> InspectImageAsync(string image, CancellationToken ct = default)
    {
        await EnsureNegotiatedVersionAsync(ct);
        var res = await _httpClient.GetAsync($"/{_negotiatedApiVersion}/images/{Uri.EscapeDataString(image)}/json", ct);
        if (res.StatusCode == System.Net.HttpStatusCode.NotFound)
        {
            return null;
        }
        res.EnsureSuccessStatusCode();
        var doc = await res.Content.ReadFromJsonAsync<JsonObject>(cancellationToken: ct);
        return doc?["Id"]?.ToString();
    }

    public async Task CreateVolumeAsync(string name, Dictionary<string, string> labels, CancellationToken ct = default)
    {
        await EnsureNegotiatedVersionAsync(ct);
        var payload = new
        {
            Name = name,
            Labels = labels
        };
        var res = await _httpClient.PostAsJsonAsync($"/{_negotiatedApiVersion}/volumes/create", payload, ct);
        res.EnsureSuccessStatusCode();
    }

    public async Task DeleteVolumeAsync(string name, CancellationToken ct = default)
    {
        await EnsureNegotiatedVersionAsync(ct);
        var res = await _httpClient.DeleteAsync($"/{_negotiatedApiVersion}/volumes/{Uri.EscapeDataString(name)}?force=true", ct);
        // Ignore 404
        if (res.StatusCode != System.Net.HttpStatusCode.NotFound)
        {
            res.EnsureSuccessStatusCode();
        }
    }

    public async Task<string> CreateNetworkAsync(string name, Dictionary<string, string> labels, CancellationToken ct = default)
    {
        await EnsureNegotiatedVersionAsync(ct);
        var payload = new
        {
            Name = name,
            Driver = "bridge",
            Labels = labels
        };
        var res = await _httpClient.PostAsJsonAsync($"/{_negotiatedApiVersion}/networks/create", payload, ct);
        res.EnsureSuccessStatusCode();
        var doc = await res.Content.ReadFromJsonAsync<JsonObject>(cancellationToken: ct);
        return doc?["Id"]?.ToString() ?? string.Empty;
    }

    public async Task<string> EnsureNetworkAsync(string name, Dictionary<string, string> labels, CancellationToken ct = default)
    {
        await EnsureNegotiatedVersionAsync(ct);
        var inspect = await _httpClient.GetAsync($"/{_negotiatedApiVersion}/networks/{Uri.EscapeDataString(name)}", ct);
        if (inspect.IsSuccessStatusCode)
        {
            var existingDoc = await inspect.Content.ReadFromJsonAsync<JsonObject>(cancellationToken: ct);
            return existingDoc?["Id"]?.ToString() ?? name;
        }

        var payload = new
        {
            Name = name,
            Driver = "bridge",
            CheckDuplicate = true,
            Labels = labels
        };
        var res = await _httpClient.PostAsJsonAsync($"/{_negotiatedApiVersion}/networks/create", payload, ct);
        if (res.StatusCode == System.Net.HttpStatusCode.Conflict)
        {
            var retry = await _httpClient.GetAsync($"/{_negotiatedApiVersion}/networks/{Uri.EscapeDataString(name)}", ct);
            if (retry.IsSuccessStatusCode)
            {
                var docRetry = await retry.Content.ReadFromJsonAsync<JsonObject>(cancellationToken: ct);
                return docRetry?["Id"]?.ToString() ?? name;
            }
        }
        res.EnsureSuccessStatusCode();
        var doc = await res.Content.ReadFromJsonAsync<JsonObject>(cancellationToken: ct);
        return doc?["Id"]?.ToString() ?? name;
    }

    public async Task<HashSet<int>> ListContainerHostPortsAsync(CancellationToken ct = default)
    {
        await EnsureNegotiatedVersionAsync(ct);
        var res = await _httpClient.GetAsync($"/{_negotiatedApiVersion}/containers/json?all=true", ct);
        var ports = new HashSet<int>();
        if (!res.IsSuccessStatusCode)
        {
            return ports;
        }

        var items = await res.Content.ReadFromJsonAsync<JsonArray>(cancellationToken: ct);
        if (items == null)
        {
            return ports;
        }

        foreach (var item in items)
        {
            var portArray = item?["Ports"] as JsonArray;
            if (portArray == null) continue;
            foreach (var p in portArray)
            {
                var pubPort = p?["PublicPort"]?.GetValue<int>() ?? 0;
                if (pubPort > 0)
                {
                    ports.Add(pubPort);
                }
            }
        }

        return ports;
    }

    public async Task DeleteNetworkAsync(string nameOrId, CancellationToken ct = default)
    {
        await EnsureNegotiatedVersionAsync(ct);
        var res = await _httpClient.DeleteAsync($"/{_negotiatedApiVersion}/networks/{Uri.EscapeDataString(nameOrId)}", ct);
        if (res.StatusCode != System.Net.HttpStatusCode.NotFound)
        {
            res.EnsureSuccessStatusCode();
        }
    }

    public async Task<string> CreateContainerAsync(
        string name,
        string image,
        string[] cmd,
        string workspaceVolume,
        string authVolume,
        string? networkId,
        long nanoCpus,
        long memoryBytes,
        Dictionary<string, string> labels,
        CancellationToken ct = default,
        string? user = null,
        string[]? env = null,
        int? exposedSshPort = null,
        int? hostSshPort = null,
        string? bindHost = "127.0.0.1",
        string[]? networkAliases = null,
        string? restartPolicy = null)
    {
        await EnsureNegotiatedVersionAsync(ct);

        var binds = new List<string>
        {
            $"{workspaceVolume}:/workspace:rw",
            $"{authVolume}:/home/worker:rw"
        };

        var hostConfig = new Dictionary<string, object>
        {
            ["Binds"] = binds,
            ["NanoCpus"] = nanoCpus,
            ["Memory"] = memoryBytes,
            ["SecurityOpt"] = new[] { "no-new-privileges:true" },
            ["CapDrop"] = new[] { "ALL" },
            ["Privileged"] = false
        };

        var sandboxAllowed = _runnerSandboxProfile is not null &&
            (string.IsNullOrWhiteSpace(_runnerWorkerId) ||
             _runnerWorkerId.Trim() == "*" ||
             (labels.TryGetValue("awm.worker", out var workerId) &&
              _runnerWorkerId.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
                  .Any(entry => string.Equals(workerId, entry, StringComparison.OrdinalIgnoreCase))));
        if (sandboxAllowed)
        {
            hostConfig["SecurityOpt"] = new[] { "no-new-privileges:true", $"seccomp={_runnerSandboxProfile}" };
            if (!string.IsNullOrWhiteSpace(_runnerSandboxImage)) image = _runnerSandboxImage;
        }

        if (!string.IsNullOrEmpty(networkId))
        {
            hostConfig["NetworkMode"] = networkId;
        }

        if (!string.IsNullOrWhiteSpace(restartPolicy) &&
            !string.Equals(restartPolicy, "no", StringComparison.OrdinalIgnoreCase))
        {
            hostConfig["RestartPolicy"] = new Dictionary<string, object>
            {
                ["Name"] = restartPolicy
            };
        }

        var payload = new Dictionary<string, object>
        {
            ["Image"] = image,
            ["Cmd"] = cmd,
            ["Labels"] = labels,
            ["HostConfig"] = hostConfig
        };

        if (!string.IsNullOrWhiteSpace(user))
        {
            payload["User"] = user;
        }

        if (env != null && env.Length > 0)
        {
            payload["Env"] = env;
        }

        if (exposedSshPort.HasValue && exposedSshPort.Value > 0)
        {
            var portKey = $"{exposedSshPort.Value}/tcp";
            payload["ExposedPorts"] = new Dictionary<string, object>
            {
                [portKey] = new Dictionary<string, object>()
            };

            if (hostSshPort.HasValue && hostSshPort.Value > 0)
            {
                hostConfig["PortBindings"] = new Dictionary<string, object>
                {
                    [portKey] = new[]
                    {
                        new Dictionary<string, string>
                        {
                            ["HostIp"] = string.IsNullOrWhiteSpace(bindHost) ? "127.0.0.1" : bindHost,
                            ["HostPort"] = hostSshPort.Value.ToString()
                        }
                    }
                };
            }
        }

        if (!string.IsNullOrEmpty(networkId) && networkAliases != null && networkAliases.Length > 0)
        {
            payload["NetworkingConfig"] = new Dictionary<string, object>
            {
                ["EndpointsConfig"] = new Dictionary<string, object>
                {
                    [networkId] = new Dictionary<string, object>
                    {
                        ["Aliases"] = networkAliases
                    }
                }
            };
        }

        var res = await _httpClient.PostAsJsonAsync($"/{_negotiatedApiVersion}/containers/create?name={Uri.EscapeDataString(name)}", payload, ct);
        if (!res.IsSuccessStatusCode)
        {
            var err = await res.Content.ReadAsStringAsync(ct);
            throw new HttpRequestException($"Docker container create failed ({res.StatusCode}): {err}");
        }
        var doc = await res.Content.ReadFromJsonAsync<JsonObject>(cancellationToken: ct);
        return doc?["Id"]?.ToString() ?? string.Empty;
    }

    public async Task StartContainerAsync(string containerId, CancellationToken ct = default)
    {
        await EnsureNegotiatedVersionAsync(ct);
        using var emptyContent = new ByteArrayContent(Array.Empty<byte>());
        emptyContent.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        var res = await _httpClient.PostAsync($"/{_negotiatedApiVersion}/containers/{Uri.EscapeDataString(containerId)}/start", emptyContent, ct);
        if (res.StatusCode != System.Net.HttpStatusCode.NotModified)
        {
            res.EnsureSuccessStatusCode();
        }
    }

    public async Task StopContainerAsync(string containerId, int timeoutSeconds = 5, CancellationToken ct = default)
    {
        await EnsureNegotiatedVersionAsync(ct);
        using var emptyContent = new ByteArrayContent(Array.Empty<byte>());
        emptyContent.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        var res = await _httpClient.PostAsync($"/{_negotiatedApiVersion}/containers/{Uri.EscapeDataString(containerId)}/stop?t={timeoutSeconds}", emptyContent, ct);
        if (res.StatusCode != System.Net.HttpStatusCode.NotModified && res.StatusCode != System.Net.HttpStatusCode.NotFound)
        {
            res.EnsureSuccessStatusCode();
        }
    }

    public async Task RestartContainerAsync(string containerId, int timeoutSeconds = 5, CancellationToken ct = default)
    {
        await EnsureNegotiatedVersionAsync(ct);
        using var emptyContent = new ByteArrayContent(Array.Empty<byte>());
        emptyContent.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        var res = await _httpClient.PostAsync($"/{_negotiatedApiVersion}/containers/{Uri.EscapeDataString(containerId)}/restart?t={timeoutSeconds}", emptyContent, ct);
        res.EnsureSuccessStatusCode();
    }

    public async Task DeleteContainerAsync(string containerId, CancellationToken ct = default)
    {
        await EnsureNegotiatedVersionAsync(ct);
        var res = await _httpClient.DeleteAsync($"/{_negotiatedApiVersion}/containers/{Uri.EscapeDataString(containerId)}?force=true&v=false", ct);
        if (res.StatusCode != System.Net.HttpStatusCode.NotFound)
        {
            res.EnsureSuccessStatusCode();
        }
    }

    public async Task<DockerContainerInspect?> InspectContainerAsync(string containerId, CancellationToken ct = default)
    {
        await EnsureNegotiatedVersionAsync(ct);
        var res = await _httpClient.GetAsync($"/{_negotiatedApiVersion}/containers/{Uri.EscapeDataString(containerId)}/json", ct);
        if (res.StatusCode == System.Net.HttpStatusCode.NotFound)
        {
            return null;
        }
        res.EnsureSuccessStatusCode();
        var doc = await res.Content.ReadFromJsonAsync<JsonObject>(cancellationToken: ct);
        if (doc == null) return null;

        var state = doc["State"] as JsonObject;
        var config = doc["Config"] as JsonObject;
        var labelsObj = config?["Labels"] as JsonObject;
        var labels = new Dictionary<string, string>();
        if (labelsObj != null)
        {
            foreach (var prop in labelsObj)
            {
                if (prop.Value != null)
                {
                    labels[prop.Key] = prop.Value.ToString();
                }
            }
        }

        return new DockerContainerInspect
        {
            Id = doc["Id"]?.ToString() ?? string.Empty,
            Name = doc["Name"]?.ToString() ?? string.Empty,
            Image = doc["Image"]?.ToString() ?? string.Empty,
            Status = state?["Status"]?.ToString() ?? "unknown",
            Running = state?["Running"]?.GetValue<bool>() ?? false,
            ExitCode = state?["ExitCode"]?.GetValue<int>() ?? 0,
            Error = state?["Error"]?.ToString(),
            Labels = labels
        };
    }

    public async Task<DockerContainerStats?> GetContainerStatsAsync(string containerId, CancellationToken ct = default)
    {
        await EnsureNegotiatedVersionAsync(ct);
        var res = await _httpClient.GetAsync($"/{_negotiatedApiVersion}/containers/{Uri.EscapeDataString(containerId)}/stats?stream=false", ct);
        if (res.StatusCode == System.Net.HttpStatusCode.NotFound) return null;
        res.EnsureSuccessStatusCode();

        var doc = await res.Content.ReadFromJsonAsync<JsonObject>(cancellationToken: ct);
        if (doc == null) return null;

        var cpuStats = doc["cpu_stats"] as JsonObject;
        var precpuStats = doc["precpu_stats"] as JsonObject;
        var memoryStats = doc["memory_stats"] as JsonObject;

        var cpuUsage = cpuStats?["cpu_usage"]?["total_usage"]?.GetValue<ulong>() ?? 0;
        var preCpuUsage = precpuStats?["cpu_usage"]?["total_usage"]?.GetValue<ulong>() ?? 0;
        var systemCpuUsage = cpuStats?["system_cpu_usage"]?.GetValue<ulong>() ?? 0;
        var preSystemCpuUsage = precpuStats?["system_cpu_usage"]?.GetValue<ulong>() ?? 0;
        var onlineCpus = cpuStats?["online_cpus"]?.GetValue<uint>() ?? 1;

        double cpuPercent = 0.0;
        var cpuDelta = (double)(cpuUsage - preCpuUsage);
        var systemDelta = (double)(systemCpuUsage - preSystemCpuUsage);
        if (systemDelta > 0.0 && cpuDelta > 0.0)
        {
            cpuPercent = (cpuDelta / systemDelta) * onlineCpus * 100.0;
        }

        var memoryUsage = memoryStats?["usage"]?.GetValue<long>() ?? 0;
        var memoryLimit = memoryStats?["limit"]?.GetValue<long>() ?? 0;

        return new DockerContainerStats
        {
            CpuPercent = Math.Round(cpuPercent, 2),
            MemoryUsageBytes = memoryUsage,
            MemoryLimitBytes = memoryLimit,
            TimestampUtc = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
        };
    }

    public async Task<string> CreateHelperContainerAsync(
        string image,
        string[] cmd,
        string workspaceVolume,
        bool readOnly,
        Dictionary<string, string> labels,
        CancellationToken ct = default)
    {
        await EnsureNegotiatedVersionAsync(ct);
        var binds = new List<string>
        {
            $"{workspaceVolume}:/workspace:{(readOnly ? "ro" : "rw")}"
        };

        var hostConfig = new Dictionary<string, object>
        {
            ["Binds"] = binds,
            ["NetworkMode"] = "none",
            ["NanoCpus"] = 1_000_000_000L,
            ["Memory"] = 536870912L,
            ["SecurityOpt"] = new[] { "no-new-privileges:true" },
            ["CapDrop"] = new[] { "ALL" },
            ["Privileged"] = false
        };

        var payload = new Dictionary<string, object>
        {
            ["Image"] = image,
            ["Cmd"] = cmd,
            ["User"] = "10001:10001",
            ["Labels"] = labels,
            ["HostConfig"] = hostConfig
        };

        var res = await _httpClient.PostAsJsonAsync($"/{_negotiatedApiVersion}/containers/create", payload, ct);
        res.EnsureSuccessStatusCode();
        var doc = await res.Content.ReadFromJsonAsync<JsonObject>(cancellationToken: ct);
        return doc?["Id"]?.ToString() ?? throw new InvalidOperationException("Failed to create helper container.");
    }

    public async Task<int> WaitContainerAsync(string containerId, CancellationToken ct = default)
    {
        await EnsureNegotiatedVersionAsync(ct);
        var res = await _httpClient.PostAsync($"/{_negotiatedApiVersion}/containers/{Uri.EscapeDataString(containerId)}/wait", null, ct);
        res.EnsureSuccessStatusCode();
        var doc = await res.Content.ReadFromJsonAsync<JsonObject>(cancellationToken: ct);
        return doc?["StatusCode"]?.GetValue<int>() ?? -1;
    }

    public async Task<(string Stdout, string Stderr)> GetContainerLogsAsync(string containerId, CancellationToken ct = default)
    {
        await EnsureNegotiatedVersionAsync(ct);
        var res = await _httpClient.GetAsync($"/{_negotiatedApiVersion}/containers/{Uri.EscapeDataString(containerId)}/logs?stdout=true&stderr=true", ct);
        res.EnsureSuccessStatusCode();

        var bytes = await res.Content.ReadAsByteArrayAsync(ct);
        var stdoutBuilder = new System.Text.StringBuilder();
        var stderrBuilder = new System.Text.StringBuilder();

        int i = 0;
        // Check for Docker 8-byte multiplex framing
        while (i + 8 <= bytes.Length)
        {
            byte streamType = bytes[i];
            if (streamType != 1 && streamType != 2 && streamType != 0)
            {
                // Not standard Docker framing, treat entire output as stdout
                return (System.Text.Encoding.UTF8.GetString(bytes), string.Empty);
            }

            int frameLen = (bytes[i + 4] << 24) | (bytes[i + 5] << 16) | (bytes[i + 6] << 8) | bytes[i + 7];
            if (frameLen < 0 || i + 8 + frameLen > bytes.Length)
            {
                return (System.Text.Encoding.UTF8.GetString(bytes), string.Empty);
            }

            var chunk = System.Text.Encoding.UTF8.GetString(bytes, i + 8, frameLen);
            if (streamType == 1)
            {
                stdoutBuilder.Append(chunk);
            }
            else
            {
                stderrBuilder.Append(chunk);
            }

            i += 8 + frameLen;
        }

        if (i == 0 && bytes.Length > 0)
        {
            return (System.Text.Encoding.UTF8.GetString(bytes), string.Empty);
        }

        return (stdoutBuilder.ToString(), stderrBuilder.ToString());
    }

    public async Task UploadTarArchiveAsync(string containerId, string destPath, Stream tarStream, CancellationToken ct = default)
    {
        await EnsureNegotiatedVersionAsync(ct);
        using var content = new StreamContent(tarStream);
        content.Headers.ContentType = new MediaTypeHeaderValue("application/x-tar");

        var pathQuery = Uri.EscapeDataString(destPath.Replace('\\', '/'));
        var res = await _httpClient.PutAsync($"/{_negotiatedApiVersion}/containers/{Uri.EscapeDataString(containerId)}/archive?path={pathQuery}", content, ct);
        res.EnsureSuccessStatusCode();
    }

    public async Task<Stream> DownloadTarArchiveAsync(string containerId, string srcPath, CancellationToken ct = default)
    {
        await EnsureNegotiatedVersionAsync(ct);
        var pathQuery = Uri.EscapeDataString(srcPath.Replace('\\', '/'));
        var res = await _httpClient.GetAsync($"/{_negotiatedApiVersion}/containers/{Uri.EscapeDataString(containerId)}/archive?path={pathQuery}", HttpCompletionOption.ResponseHeadersRead, ct);
        res.EnsureSuccessStatusCode();
        return await res.Content.ReadAsStreamAsync(ct);
    }

    public async Task<string> CreateExecAsync(
        string containerId,
        string[] cmd,
        string workingDir = "/workspace",
        string? user = "worker",
        string[]? env = null,
        bool tty = true,
        CancellationToken ct = default)
    {
        await EnsureNegotiatedVersionAsync(ct);

        var payload = new Dictionary<string, object>
        {
            ["AttachStdin"] = true,
            ["AttachStdout"] = true,
            ["AttachStderr"] = true,
            ["Tty"] = tty,
            ["Cmd"] = cmd,
            ["WorkingDir"] = workingDir,
            ["Env"] = env ?? new[] { "TERM=xterm-256color", "COLORTERM=truecolor" }
        };

        if (!string.IsNullOrWhiteSpace(user))
        {
            payload["User"] = user;
        }

        var res = await _httpClient.PostAsJsonAsync(
            $"/{_negotiatedApiVersion}/containers/{Uri.EscapeDataString(containerId)}/exec",
            payload,
            ct);

        if (!res.IsSuccessStatusCode)
        {
            var err = await res.Content.ReadAsStringAsync(ct);
            throw new HttpRequestException($"Docker exec create failed ({res.StatusCode}): {err}");
        }

        var doc = await res.Content.ReadFromJsonAsync<JsonObject>(cancellationToken: ct);
        var execId = doc?["Id"]?.ToString();
        if (string.IsNullOrWhiteSpace(execId))
        {
            throw new InvalidOperationException("Docker exec create returned an empty exec ID.");
        }

        return execId;
    }

    public async Task<DockerExecSession> StartExecTtyAsync(string execId, CancellationToken ct = default)
    {
        await EnsureNegotiatedVersionAsync(ct);

        var stream = await OpenTransportStreamAsync(ct);
        try
        {
            var body = "{\"Detach\":false,\"Tty\":true}";
            var bodyBytes = System.Text.Encoding.ASCII.GetBytes(body);
            var requestText =
                $"POST /{_negotiatedApiVersion}/exec/{Uri.EscapeDataString(execId)}/start HTTP/1.1\r\n" +
                "Host: localhost\r\n" +
                "Content-Type: application/json\r\n" +
                "Connection: Upgrade\r\n" +
                "Upgrade: tcp\r\n" +
                $"Content-Length: {bodyBytes.Length}\r\n" +
                "\r\n";

            var headerBytes = System.Text.Encoding.ASCII.GetBytes(requestText);
            await stream.WriteAsync(headerBytes, ct);
            await stream.WriteAsync(bodyBytes, ct);
            await stream.FlushAsync(ct);

            // Read HTTP/1.1 101 UPGRADED response headers up to \r\n\r\n
            var buffer = new byte[4096];
            using var headerAcc = new MemoryStream();
            int headerEndIndex = -1;

            while (headerEndIndex < 0)
            {
                var read = await stream.ReadAsync(buffer, ct);
                if (read == 0)
                {
                    throw new IOException("Docker daemon closed connection before completing exec upgrade handshake.");
                }

                headerAcc.Write(buffer, 0, read);
                if (headerAcc.Length > 16384)
                {
                    throw new InvalidDataException("Docker exec upgrade response headers exceeded maximum allowed size.");
                }

                var arr = headerAcc.GetBuffer();
                var len = (int)headerAcc.Length;
                for (int i = 0; i <= len - 4; i++)
                {
                    if (arr[i] == '\r' && arr[i + 1] == '\n' && arr[i + 2] == '\r' && arr[i + 3] == '\n')
                    {
                        headerEndIndex = i + 4;
                        break;
                    }
                }
            }

            var fullBytes = headerAcc.ToArray();
            var responseHeaderText = System.Text.Encoding.ASCII.GetString(fullBytes, 0, headerEndIndex);
            var firstLineEnd = responseHeaderText.IndexOf("\r\n", StringComparison.Ordinal);
            var statusLine = firstLineEnd > 0 ? responseHeaderText[..firstLineEnd] : responseHeaderText;

            if (!statusLine.Contains(" 101 ", StringComparison.Ordinal))
            {
                throw new HttpRequestException($"Docker exec hijack failed. Expected HTTP 101, got: {statusLine}");
            }

            var remainingCount = fullBytes.Length - headerEndIndex;
            var initialBuffer = remainingCount > 0
                ? fullBytes.AsMemory(headerEndIndex, remainingCount)
                : ReadOnlyMemory<byte>.Empty;

            return new DockerExecSession(execId, stream, initialBuffer);
        }
        catch
        {
            stream.Dispose();
            throw;
        }
    }

    public async Task ResizeExecAsync(string execId, int rows, int cols, CancellationToken ct = default)
    {
        await EnsureNegotiatedVersionAsync(ct);
        var clampedRows = Math.Clamp(rows, 5, 200);
        var clampedCols = Math.Clamp(cols, 20, 500);
        using var emptyContent = new ByteArrayContent(Array.Empty<byte>());
        var res = await _httpClient.PostAsync(
            $"/{_negotiatedApiVersion}/exec/{Uri.EscapeDataString(execId)}/resize?h={clampedRows}&w={clampedCols}",
            emptyContent,
            ct);

        // Ignore 404/409 if the exec process already exited while resizing
        if (res.StatusCode != System.Net.HttpStatusCode.NotFound &&
            res.StatusCode != System.Net.HttpStatusCode.Conflict)
        {
            res.EnsureSuccessStatusCode();
        }
    }

    /// <summary>
    /// Executes a non-interactive structured command inside a running container (never shell-concatenated),
    /// returning demultiplexed stdout/stderr (bounded to maxOutputBytes) and the exact process exit code.
    /// </summary>
    public async Task<DockerExecResult> ExecCommandAsync(
        string containerId,
        string[] cmd,
        string workingDir = "/workspace",
        string user = "worker",
        string[]? env = null,
        int timeoutSeconds = 120,
        int maxOutputBytes = 512 * 1024,
        CancellationToken ct = default)
    {
        await EnsureNegotiatedVersionAsync(ct);

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(Math.Clamp(timeoutSeconds, 5, 600)));

        var createPayload = new Dictionary<string, object>
        {
            ["AttachStdin"] = false,
            ["AttachStdout"] = true,
            ["AttachStderr"] = true,
            ["Tty"] = false,
            ["Cmd"] = cmd,
            ["WorkingDir"] = workingDir,
            ["User"] = user
        };

        if (env is { Length: > 0 })
        {
            createPayload["Env"] = env;
        }

        var createRes = await _httpClient.PostAsJsonAsync(
            $"/{_negotiatedApiVersion}/containers/{Uri.EscapeDataString(containerId)}/exec",
            createPayload,
            timeoutCts.Token);

        if (!createRes.IsSuccessStatusCode)
        {
            var err = await createRes.Content.ReadAsStringAsync(timeoutCts.Token);
            throw new HttpRequestException($"Docker exec create failed ({createRes.StatusCode}): {err}");
        }

        var createDoc = await createRes.Content.ReadFromJsonAsync<JsonObject>(cancellationToken: timeoutCts.Token);
        var execId = createDoc?["Id"]?.ToString();
        if (string.IsNullOrWhiteSpace(execId))
        {
            throw new InvalidOperationException("Docker exec create returned an empty exec ID.");
        }

        using var startReq = new HttpRequestMessage(
            HttpMethod.Post,
            $"/{_negotiatedApiVersion}/exec/{Uri.EscapeDataString(execId)}/start")
        {
            Content = new StringContent("{\"Detach\":false,\"Tty\":false}", Encoding.UTF8, "application/json")
        };

        using var startRes = await _buildHttpClient.SendAsync(startReq, HttpCompletionOption.ResponseHeadersRead, timeoutCts.Token);
        startRes.EnsureSuccessStatusCode();

        await using var stream = await startRes.Content.ReadAsStreamAsync(timeoutCts.Token);
        using var ms = new MemoryStream();
        var buffer = new byte[8192];
        var truncated = false;
        int read;
        while ((read = await stream.ReadAsync(buffer, timeoutCts.Token)) > 0)
        {
            if (ms.Length < maxOutputBytes)
            {
                var toWrite = (int)Math.Min(read, maxOutputBytes - ms.Length);
                ms.Write(buffer, 0, toWrite);
                if (toWrite < read) truncated = true;
            }
            else
            {
                truncated = true;
            }
        }

        var (stdout, stderr) = DemultiplexDockerStream(ms.ToArray());

        // Inspect exec exit code
        var inspectRes = await _httpClient.GetAsync(
            $"/{_negotiatedApiVersion}/exec/{Uri.EscapeDataString(execId)}/json",
            timeoutCts.Token);
        inspectRes.EnsureSuccessStatusCode();
        var inspectDoc = await inspectRes.Content.ReadFromJsonAsync<JsonObject>(cancellationToken: timeoutCts.Token);
        var exitCode = inspectDoc?["ExitCode"]?.GetValue<int>() ?? -1;

        return new DockerExecResult(exitCode, stdout, stderr, truncated);
    }

    public async Task<DockerExecInspect?> InspectExecAsync(string execId, CancellationToken ct = default)
    {
        await EnsureNegotiatedVersionAsync(ct);
        var res = await _httpClient.GetAsync($"/{_negotiatedApiVersion}/exec/{Uri.EscapeDataString(execId)}/json", ct);
        if (res.StatusCode == System.Net.HttpStatusCode.NotFound)
        {
            return null;
        }
        res.EnsureSuccessStatusCode();
        var doc = await res.Content.ReadFromJsonAsync<JsonObject>(cancellationToken: ct);
        if (doc == null) return null;

        return new DockerExecInspect(
            ExecId: execId,
            Running: doc["Running"]?.GetValue<bool>() ?? false,
            ExitCode: doc["ExitCode"]?.GetValue<int>() ?? -1,
            Pid: doc["Pid"]?.GetValue<int>() ?? 0
        );
    }

    /// <summary>
    /// Executes a structured command inside a container in its own process group (recording PGID to pgidFilePath),
    /// streaming demultiplexed stdout/stderr lines incrementally and guaranteeing process-tree termination on cancel/timeout.
    /// </summary>
    public async Task<DockerStreamingExecResult> ExecStreamingProcessGroupAsync(
        string containerId,
        string[] cmd,
        string pgidFilePath,
        string workingDir = "/workspace",
        string user = "worker",
        string[]? env = null,
        int timeoutSeconds = 600,
        int maxCapturedBytes = 256 * 1024,
        Func<string, Task>? onExecCreated = null,
        Func<string, string, Task>? onLine = null,
        CancellationToken ct = default)
    {
        await EnsureNegotiatedVersionAsync(ct);

        // Wrap safely via argv positional params ("$@") — zero shell interpolation of cmd arguments.
        // Docker exec launches the entrypoint as its own process group leader (PID == PGID),
        // so `exec "$@"` preserves exact PID/PGID, streams, and exit code without forking.
        var wrappedCmd = new List<string>
        {
            "/bin/sh",
            "-c",
            "echo $$ > \"$1\"; shift; exec \"$@\"",
            "_",
            pgidFilePath
        };
        wrappedCmd.AddRange(cmd);

        var createPayload = new Dictionary<string, object>
        {
            ["AttachStdin"] = false,
            ["AttachStdout"] = true,
            ["AttachStderr"] = true,
            ["Tty"] = false,
            ["Cmd"] = wrappedCmd.ToArray(),
            ["WorkingDir"] = workingDir,
            ["User"] = user
        };

        if (env is { Length: > 0 })
        {
            createPayload["Env"] = env;
        }

        var createRes = await _httpClient.PostAsJsonAsync(
            $"/{_negotiatedApiVersion}/containers/{Uri.EscapeDataString(containerId)}/exec",
            createPayload,
            ct);

        if (!createRes.IsSuccessStatusCode)
        {
            var err = await createRes.Content.ReadAsStringAsync(ct);
            throw new HttpRequestException($"Docker exec create failed ({createRes.StatusCode}): {err}");
        }

        var createDoc = await createRes.Content.ReadFromJsonAsync<JsonObject>(cancellationToken: ct);
        var execId = createDoc?["Id"]?.ToString();
        if (string.IsNullOrWhiteSpace(execId))
        {
            throw new InvalidOperationException("Docker exec create returned an empty exec ID.");
        }

        if (onExecCreated != null)
        {
            await onExecCreated(execId);
        }

        using var timeoutCts = new CancellationTokenSource(TimeSpan.FromSeconds(Math.Clamp(timeoutSeconds, 5, 3600)));
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct, timeoutCts.Token);

        var stdoutCapture = new StringBuilder();
        var stderrCapture = new StringBuilder();
        var stdoutLineBuf = new StringBuilder();
        var stderrLineBuf = new StringBuilder();
        var capturedBytes = 0;
        var truncated = false;
        var timedOut = false;
        var cancelled = false;

        try
        {
            using var startReq = new HttpRequestMessage(
                HttpMethod.Post,
                $"/{_negotiatedApiVersion}/exec/{Uri.EscapeDataString(execId)}/start")
            {
                Content = new StringContent("{\"Detach\":false,\"Tty\":false}", Encoding.UTF8, "application/json")
            };

            using var startRes = await _buildHttpClient.SendAsync(startReq, HttpCompletionOption.ResponseHeadersRead, linkedCts.Token);
            startRes.EnsureSuccessStatusCode();

            await using var stream = await startRes.Content.ReadAsStreamAsync(linkedCts.Token);
            var header = new byte[8];

            while (true)
            {
                var headerRead = await ReadExactOrEofAsync(stream, header, 8, linkedCts.Token);
                if (headerRead == 0)
                {
                    break;
                }
                if (headerRead < 8)
                {
                    var rawChunk = Encoding.UTF8.GetString(header, 0, headerRead);
                    await EmitStreamChunkAsync("stdout", rawChunk, stdoutCapture, stdoutLineBuf, maxCapturedBytes, () => capturedBytes, v => capturedBytes = v, () => truncated = true, onLine);
                    break;
                }

                byte streamType = header[0];
                int frameLen = (header[4] << 24) | (header[5] << 16) | (header[6] << 8) | header[7];

                if ((streamType != 0 && streamType != 1 && streamType != 2) || frameLen < 0 || frameLen > 16 * 1024 * 1024)
                {
                    var rawChunk = Encoding.UTF8.GetString(header, 0, headerRead);
                    await EmitStreamChunkAsync("stdout", rawChunk, stdoutCapture, stdoutLineBuf, maxCapturedBytes, () => capturedBytes, v => capturedBytes = v, () => truncated = true, onLine);
                    var fallbackBuf = new byte[4096];
                    int r;
                    while ((r = await stream.ReadAsync(fallbackBuf, linkedCts.Token)) > 0)
                    {
                        var text = Encoding.UTF8.GetString(fallbackBuf, 0, r);
                        await EmitStreamChunkAsync("stdout", text, stdoutCapture, stdoutLineBuf, maxCapturedBytes, () => capturedBytes, v => capturedBytes = v, () => truncated = true, onLine);
                    }
                    break;
                }

                if (frameLen == 0)
                {
                    continue;
                }

                var payload = new byte[frameLen];
                var payloadRead = await ReadExactOrEofAsync(stream, payload, frameLen, linkedCts.Token);
                if (payloadRead == 0)
                {
                    break;
                }

                var chunkText = Encoding.UTF8.GetString(payload, 0, payloadRead);
                var isStderr = streamType == 2;
                await EmitStreamChunkAsync(
                    isStderr ? "stderr" : "stdout",
                    chunkText,
                    isStderr ? stderrCapture : stdoutCapture,
                    isStderr ? stderrLineBuf : stdoutLineBuf,
                    maxCapturedBytes,
                    () => capturedBytes,
                    v => capturedBytes = v,
                    () => truncated = true,
                    onLine);
            }

            // Flush any trailing partial lines
            if (stdoutLineBuf.Length > 0 && onLine != null)
            {
                await onLine("stdout", stdoutLineBuf.ToString());
                stdoutLineBuf.Clear();
            }
            if (stderrLineBuf.Length > 0 && onLine != null)
            {
                await onLine("stderr", stderrLineBuf.ToString());
                stderrLineBuf.Clear();
            }
        }
        catch (OperationCanceledException)
        {
            if (ct.IsCancellationRequested)
            {
                cancelled = true;
            }
            else if (timeoutCts.IsCancellationRequested)
            {
                timedOut = true;
            }
            else
            {
                cancelled = true;
            }

            await TerminateProcessGroupAsync(containerId, pgidFilePath, execId, CancellationToken.None);
        }
        finally
        {
            // Clean up pgid file if process is no longer running
            try
            {
                var status = await InspectExecAsync(execId, CancellationToken.None);
                if (status == null || !status.Running)
                {
                    await CleanupPgidFileAsync(containerId, pgidFilePath, CancellationToken.None);
                }
            }
            catch
            {
                // Ignore cleanup error if container stopped
            }
        }

        int exitCode = -1;
        try
        {
            var inspect = await InspectExecAsync(execId, CancellationToken.None);
            if (inspect != null)
            {
                exitCode = inspect.ExitCode;
            }
        }
        catch
        {
            // Ignore inspect errors after container stop
        }

        return new DockerStreamingExecResult(execId, exitCode, stdoutCapture.ToString(), stderrCapture.ToString(), truncated, timedOut, cancelled);
    }

    public async Task<bool> IsProcessGroupAliveAsync(string containerId, string pgidFilePath, CancellationToken ct = default)
    {
        try
        {
            var res = await ExecCommandAsync(
                containerId,
                new[]
                {
                    "/bin/sh",
                    "-c",
                    "if [ -f \"$1\" ]; then P=$(cat \"$1\" 2>/dev/null); if [ -n \"$P\" ] && (kill -0 -- -\"$P\" 2>/dev/null || kill -0 \"$P\" 2>/dev/null); then echo ALIVE; fi; fi",
                    "_",
                    pgidFilePath
                },
                "/workspace",
                "worker",
                null,
                10,
                1024,
                ct);
            return res.Stdout.Contains("ALIVE", StringComparison.Ordinal);
        }
        catch
        {
            return false;
        }
    }

    public async Task TerminateProcessGroupAsync(string containerId, string pgidFilePath, string? execId = null, CancellationToken ct = default)
    {
        try
        {
            // Step 1: SIGTERM entire process group (and direct PID)
            await ExecCommandAsync(
                containerId,
                new[]
                {
                    "/bin/sh",
                    "-c",
                    "if [ -f \"$1\" ]; then P=$(cat \"$1\" 2>/dev/null); if [ -n \"$P\" ]; then kill -TERM -- -\"$P\" 2>/dev/null || true; kill -TERM \"$P\" 2>/dev/null || true; fi; fi",
                    "_",
                    pgidFilePath
                },
                "/workspace",
                "worker",
                null,
                10,
                1024,
                ct);

            // Step 2: Grace period wait (up to 3s)
            for (int i = 0; i < 12; i++)
            {
                await Task.Delay(250, ct);
                var alive = await IsProcessGroupAliveAsync(containerId, pgidFilePath, ct);
                var execRunning = !string.IsNullOrEmpty(execId) && (await InspectExecAsync(execId, ct))?.Running == true;
                if (!alive && !execRunning)
                {
                    await CleanupPgidFileAsync(containerId, pgidFilePath, ct);
                    return;
                }
            }

            // Step 3: SIGKILL entire process group
            await ExecCommandAsync(
                containerId,
                new[]
                {
                    "/bin/sh",
                    "-c",
                    "if [ -f \"$1\" ]; then P=$(cat \"$1\" 2>/dev/null); if [ -n \"$P\" ]; then kill -KILL -- -\"$P\" 2>/dev/null || true; kill -KILL \"$P\" 2>/dev/null || true; fi; fi",
                    "_",
                    pgidFilePath
                },
                "/workspace",
                "worker",
                null,
                10,
                1024,
                ct);

            // Step 4: Await exit confirmation (up to 3s)
            for (int i = 0; i < 12; i++)
            {
                await Task.Delay(250, ct);
                var alive = await IsProcessGroupAliveAsync(containerId, pgidFilePath, ct);
                var execRunning = !string.IsNullOrEmpty(execId) && (await InspectExecAsync(execId, ct))?.Running == true;
                if (!alive && !execRunning)
                {
                    break;
                }
            }

            await CleanupPgidFileAsync(containerId, pgidFilePath, ct);
        }
        catch
        {
            // Best-effort termination if container already exited
        }
    }

    private async Task CleanupPgidFileAsync(string containerId, string pgidFilePath, CancellationToken ct)
    {
        try
        {
            await ExecCommandAsync(containerId, new[] { "rm", "-f", "--", pgidFilePath }, "/workspace", "worker", null, 10, 1024, ct);
        }
        catch
        {
            // Ignore
        }
    }

    private static async Task<int> ReadExactOrEofAsync(Stream stream, byte[] buffer, int count, CancellationToken ct)
    {
        int total = 0;
        while (total < count)
        {
            var n = await stream.ReadAsync(buffer.AsMemory(total, count - total), ct);
            if (n == 0)
            {
                return total;
            }
            total += n;
        }
        return total;
    }

    private static async Task EmitStreamChunkAsync(
        string streamName,
        string chunk,
        StringBuilder capture,
        StringBuilder lineBuf,
        int maxCapturedBytes,
        Func<int> getCaptured,
        Action<int> setCaptured,
        Action markTruncated,
        Func<string, string, Task>? onLine)
    {
        var current = getCaptured();
        if (current < maxCapturedBytes)
        {
            var remain = maxCapturedBytes - current;
            if (chunk.Length <= remain)
            {
                capture.Append(chunk);
                setCaptured(current + chunk.Length);
            }
            else
            {
                capture.Append(chunk, 0, remain);
                setCaptured(maxCapturedBytes);
                markTruncated();
            }
        }
        else
        {
            markTruncated();
        }

        if (onLine == null) return;

        foreach (var ch in chunk)
        {
            if (ch == '\r') continue;
            if (ch == '\n')
            {
                var line = lineBuf.ToString();
                lineBuf.Clear();
                await onLine(streamName, line);
            }
            else
            {
                lineBuf.Append(ch);
                if (lineBuf.Length >= 4000)
                {
                    var line = lineBuf.ToString();
                    lineBuf.Clear();
                    await onLine(streamName, line);
                }
            }
        }
    }

    private static (string Stdout, string Stderr) DemultiplexDockerStream(byte[] bytes)
    {
        if (bytes.Length == 0)
        {
            return (string.Empty, string.Empty);
        }

        var stdoutBuilder = new StringBuilder();
        var stderrBuilder = new StringBuilder();
        int i = 0;

        while (i + 8 <= bytes.Length)
        {
            byte streamType = bytes[i];
            if (streamType != 0 && streamType != 1 && streamType != 2)
            {
                return (Encoding.UTF8.GetString(bytes), string.Empty);
            }

            int frameLen = (bytes[i + 4] << 24) | (bytes[i + 5] << 16) | (bytes[i + 6] << 8) | bytes[i + 7];
            if (frameLen < 0 || i + 8 + frameLen > bytes.Length)
            {
                if (i == 0)
                {
                    return (Encoding.UTF8.GetString(bytes), string.Empty);
                }
                break;
            }

            var chunk = Encoding.UTF8.GetString(bytes, i + 8, frameLen);
            if (streamType == 2)
            {
                stderrBuilder.Append(chunk);
            }
            else
            {
                stdoutBuilder.Append(chunk);
            }

            i += 8 + frameLen;
        }

        if (i == 0 && bytes.Length > 0)
        {
            return (Encoding.UTF8.GetString(bytes), string.Empty);
        }

        return (stdoutBuilder.ToString(), stderrBuilder.ToString());
    }

    public async Task BuildImageFromDockerfileAsync(
        string imageTag,
        string dockerfileContent,
        CancellationToken ct = default)
    {
        await EnsureNegotiatedVersionAsync(ct);

        // Pack Dockerfile into an in-memory POSIX tar archive
        using var tarStream = new MemoryStream();
        await using (var tarWriter = new TarWriter(tarStream, TarEntryFormat.Pax, leaveOpen: true))
        {
            var dockerfileBytes = Encoding.UTF8.GetBytes(dockerfileContent);
            var entry = new PaxTarEntry(TarEntryType.RegularFile, "Dockerfile")
            {
                DataStream = new MemoryStream(dockerfileBytes),
                Mode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.OtherRead
            };
            await tarWriter.WriteEntryAsync(entry, ct);
        }

        tarStream.Position = 0;

        using var content = new StreamContent(tarStream);
        content.Headers.ContentType = new MediaTypeHeaderValue("application/x-tar");

        using var request = new HttpRequestMessage(
            HttpMethod.Post,
            $"/{_negotiatedApiVersion}/build?t={Uri.EscapeDataString(imageTag)}&rm=true&forcerm=true")
        {
            Content = content
        };

        using var response = await _buildHttpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        if (!response.IsSuccessStatusCode)
        {
            var errBody = await response.Content.ReadAsStringAsync(ct);
            throw new HttpRequestException($"Docker image build failed ({response.StatusCode}): {errBody}");
        }

        await using var responseStream = await response.Content.ReadAsStreamAsync(ct);
        using var reader = new StreamReader(responseStream, Encoding.UTF8);

        string? lastError = null;
        var recentLines = new Queue<string>();
        string? line;
        while ((line = await reader.ReadLineAsync(ct)) != null)
        {
            if (string.IsNullOrWhiteSpace(line)) continue;
            try
            {
                using var doc = JsonDocument.Parse(line);
                if (doc.RootElement.TryGetProperty("stream", out var streamProp))
                {
                    var s = streamProp.GetString()?.Trim();
                    if (!string.IsNullOrWhiteSpace(s))
                    {
                        recentLines.Enqueue(s);
                        if (recentLines.Count > 8) recentLines.Dequeue();
                    }
                }
                if (doc.RootElement.TryGetProperty("error", out var errorProp))
                {
                    lastError = errorProp.GetString();
                }
                else if (doc.RootElement.TryGetProperty("errorDetail", out var detailProp) &&
                         detailProp.TryGetProperty("message", out var msgProp))
                {
                    lastError = msgProp.GetString();
                }
            }
            catch (JsonException)
            {
                // Ignore non-JSON lines if any
            }
        }

        if (!string.IsNullOrWhiteSpace(lastError))
        {
            var tail = recentLines.Count > 0 ? $" | Output: {string.Join(" ; ", recentLines)}" : string.Empty;
            throw new InvalidOperationException($"Docker image build failed for '{imageTag}': {lastError}{tail}");
        }
    }

    public void Dispose()
    {
        _httpClient.Dispose();
        _buildHttpClient.Dispose();
        _initLock.Dispose();
    }
}
