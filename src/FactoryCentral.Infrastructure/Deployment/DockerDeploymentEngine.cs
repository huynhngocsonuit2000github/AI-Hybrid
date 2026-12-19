using System.Diagnostics;
using System.Text;
using System.Text.Json;
using FactoryCentral.Domain.Deployment;
using FactoryCentral.Infrastructure.Security;
using Microsoft.Extensions.Configuration;

namespace FactoryCentral.Infrastructure.Deployment;

public sealed record ComposeServiceState(string Name, string State, string Health);
public sealed record DeploymentRuntimeStatus(ComposeServiceState[] Containers, string Resources);

public sealed class DockerDeploymentEngine(DeploymentWorkspace workspace, DeploymentVerifier verifier, IConfiguration configuration)
{
    public static string ProjectName(Guid deploymentId) => $"fcapp-{deploymentId:N}";

    public async Task<DeploymentRuntimeStatus> MonitorAsync(Guid deploymentId, CancellationToken ct)
    {
        Directory.CreateDirectory(workspace.Root);
        var project = ProjectName(deploymentId);
        var (code, output) = await RunDockerAsync(workspace.Root, ["ps", "--all", "--no-trunc",
            "--filter", $"label=com.docker.compose.project={project}", "--format", "{{json .}}"], [], [], null, ct);
        DeploymentPolicy.Require(code == 0, "Docker host status is unavailable.");
        var entries = new List<ComposeServiceState>();
        var running = new List<string>();
        foreach (var line in output.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            using var parsed = JsonDocument.Parse(line);
            var item = parsed.RootElement;
            var id = item.GetProperty("ID").GetString() ?? "";
            var name = item.GetProperty("Names").GetString() ?? "";
            var state = item.GetProperty("State").GetString() ?? "";
            var status = item.GetProperty("Status").GetString() ?? "";
            if (!name.StartsWith(project + "-", StringComparison.Ordinal) || id.Length != 64 || !id.All(char.IsAsciiHexDigit))
                continue;
            entries.Add(new(name, state, status));
            if (state == "running")
                running.Add(id);
        }
        if (running.Count == 0)
            return new([.. entries], "");
        var (statsCode, stats) = await RunDockerAsync(workspace.Root,
            ["stats", "--no-stream", "--format", "{{json .}}", .. running], [], [], null, ct);
        return new([.. entries], statsCode == 0 ? stats.Trim() : "");
    }

    public async Task ExecuteAsync(DeploymentConfiguration target, DeploymentJob job, string checkout, string composeFile,
        IReadOnlyDictionary<string, string> variables, Func<string, Task> log, Func<string, Task> stage, CancellationToken ct)
    {
        var project = ProjectName(target.Id);
        var port = target.LocalPort;
        if (port == 0 && Uri.TryCreate(target.ApplicationUrl, UriKind.Absolute, out var current))
            port = current.Port;
        var source = DeploymentWorkspace.ReadText(checkout, composeFile) ?? throw new InvalidOperationException("The approved Compose file is missing.");
        var managed = ComposeDeploymentPolicy.Prepare(source, file => DeploymentWorkspace.ReadText(checkout, file),
            project, job.TargetCommitSha!, port);
        Dictionary<string, string> composeVariables = [];
        foreach (var (alias, name) in managed.Interpolation)
        {
            if (variables.TryGetValue(name, out var value))
                composeVariables.Add(alias, value);
            else if (managed.OptionalDefaults is not null && managed.OptionalDefaults.TryGetValue(alias, out var fallback))
                composeVariables.Add(alias, fallback);
            else
                throw new InvalidOperationException($"Configure the required deployment variable '{name}'.");
        }
        var secrets = variables.Values.Cast<string?>().ToArray();
        var directory = workspace.JobDirectory(job);
        Directory.CreateDirectory(directory);
        var configPath = Path.Combine(directory, "managed-compose.json");
        var emptyEnv = Path.Combine(directory, "runner.env");
        await File.WriteAllTextAsync(configPath, managed.Model.ToJsonString(DeploymentPolicy.Json), ct);
        await File.WriteAllTextAsync(emptyEnv, "", ct);
        var baseArgs = new[] { "compose", "--ansi", "never", "--progress", "plain", "--project-name", project,
            "--project-directory", checkout, "--env-file", emptyEnv, "-f", configPath };
        async Task<string> Run(string[] args, bool stream = false, bool allowFailure = false, CancellationToken? token = null)
        {
            var (code, output) = await RunDockerAsync(directory, [.. baseArgs, .. args], composeVariables, secrets,
                stream ? log : null, token ?? ct);
            if (code != 0 && !allowFailure)
                throw new InvalidOperationException($"Docker Compose {args[0]} failed (exit code {code}). {output[^Math.Min(output.Length, 1200)..].Trim()}");
            return output;
        }

        try
        {
            var build = job.Operation is "Deploy" or "Rollback" or "Redeploy";
            if (build)
                await stage("Building");
            await Run(["config", "--quiet"]);
            if (job.Operation == "Stop")
            {
                await stage("Deploying");
                await Run(["stop", "--timeout", "20"], stream: true);
                job.DeploymentStatus = "Stopped";
                return;
            }
            if (build)
            {
                await Run(["build"], stream: true);
                job.BuildStatus = "Succeeded";
            }
            await stage(job.Operation == "Rollback" ? "RollingBack" : "Deploying");
            if (job.Operation == "Restart")
                await Run(["restart", "--timeout", "20"], stream: true);
            if (build)
            {
                // Tear down containers (preserving named DB volumes — never pass -v) before recreating
                // so Docker Compose v2 cannot hit an in-place container-rename name conflict on Windows.
                await Run(["down", "--remove-orphans", "--timeout", "20"], allowFailure: true);
            }
            await Run(["up", "-d", "--no-build", "--remove-orphans", "--wait", "--wait-timeout", "100"], stream: true);
            job.DeploymentStatus = "Succeeded";
            await stage("Verifying");
            var mapping = (await Run(["port", managed.Service, managed.ContainerPort.ToString(System.Globalization.CultureInfo.InvariantCulture)])).Trim();
            DeploymentPolicy.Require(mapping.StartsWith("127.0.0.1:", StringComparison.Ordinal) &&
                int.TryParse(mapping.Split(':')[^1], out var mapped) && mapped is > 0 and <= 65535,
                "Docker did not report an isolated application port.");
            job.ApplicationUrl = $"http://127.0.0.1:{mapping.Split(':')[^1]}/";
            var services = ParseStates(await Run(["ps", "--all", "--format", "json"]));
            List<DeploymentEvidence> evidence = [];
            foreach (var serviceName in managed.RequiredServices)
            {
                var service = services.FirstOrDefault(s => s.Name == serviceName);
                var ok = service?.State == "running" && (!managed.HealthServices.Contains(serviceName) || service.Health == "healthy")
                    && service.Health != "unhealthy";
                evidence.Add(new("Container " + serviceName, ok, $"{service?.State ?? "missing"} {service?.Health}".Trim()));
            }
            var stats = await Run(["stats", "--no-stream", "--format", "json"], allowFailure: true);
            job.ServicesJson = JsonSerializer.Serialize(new { containers = services, resources = stats.Trim() }, DeploymentPolicy.Json);
            for (var i = 0; i < 6; i++)
            {
                var probes = await verifier.VerifyAsync(target, job.ApplicationUrl, job.TargetCommitSha!, ct);
                job.VerificationJson = JsonSerializer.Serialize(evidence.Concat(probes), DeploymentPolicy.Json);
                if (evidence.Concat(probes).All(e => e.Passed))
                {
                    job.VerificationStatus = "Healthy";
                    return;
                }
                if (i < 5)
                    await Task.Delay(TimeSpan.FromSeconds(3), ct);
            }
            job.VerificationStatus = "Unhealthy";
            throw new InvalidOperationException("The application or a required service failed deployment verification.");
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            if (job.Status is "Building")
                job.BuildStatus = "Failed";
            if (job.Status is "Deploying" or "RollingBack")
                job.DeploymentStatus = "Failed";
            using var bounded = CancellationTokenSource.CreateLinkedTokenSource(ct);
            bounded.CancelAfter(TimeSpan.FromSeconds(12));
            try
            {
                var logs = await Run(["logs", "--tail", "80", "--no-color", "--timestamps"], allowFailure: true, token: bounded.Token);
                if (!string.IsNullOrWhiteSpace(logs))
                    await log(logs);
                if (target.CurrentCommitSha is null && job.Status is "Deploying" or "Verifying")
                    await Run(["stop", "--timeout", "5"], stream: true, allowFailure: true, token: bounded.Token);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }
            throw;
        }
    }

    private async Task<(int ExitCode, string Output)> RunDockerAsync(string directory, string[] args,
        Dictionary<string, string> values, string?[] secrets, Func<string, Task>? stream, CancellationToken ct)
    {
        var start = new ProcessStartInfo(configuration["Factory:Deployments:DockerExecutable"] ?? "docker")
        {
            WorkingDirectory = directory,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        var allowed = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            { "PATH", "SYSTEMROOT", "SYSTEMDRIVE", "ProgramFiles", "ProgramFiles(x86)", "ProgramW6432", "TEMP", "TMP", "TMPDIR", "HOME", "USERPROFILE", "LOCALAPPDATA" };
        foreach (var key in start.Environment.Keys.Where(k => !allowed.Contains(k)).ToArray())
            start.Environment.Remove(key);
        var engine = configuration["Manager:DockerSocket"] ?? configuration["DOCKER_HOST"];
        if (!string.IsNullOrWhiteSpace(engine))
        {
            start.ArgumentList.Add("--host");
            start.ArgumentList.Add(engine);
        }
        foreach (var arg in args)
            start.ArgumentList.Add(arg);
        foreach (var (alias, value) in values)
            start.Environment[alias] = value;
        using var process = Process.Start(start) ?? throw new InvalidOperationException("Unable to start Docker Compose.");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromMinutes(Math.Clamp(configuration.GetValue("Factory:Deployments:DockerTimeoutMinutes", 20), 1, 60)));
        using var registration = timeout.Token.Register(() =>
        {
            try { if (!process.HasExited) process.Kill(entireProcessTree: true); }
            catch (InvalidOperationException) { }
        });
        var stdout = Pump(process.StandardOutput);
        var stderr = Pump(process.StandardError);
        try
        {
            await process.WaitForExitAsync(timeout.Token);
            var output = await stdout;
            var error = await stderr;
            return (process.ExitCode, process.ExitCode == 0 ? output : $"{output}\n{error}");
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new InvalidOperationException("Docker Compose exceeded the configured operation timeout.");
        }

        async Task<string> Pump(StreamReader reader)
        {
            var buffer = new StringBuilder();
            var batch = new StringBuilder();
            while (await reader.ReadLineAsync(timeout.Token) is { } line)
            {
                foreach (var secret in secrets.Where(s => !string.IsNullOrEmpty(s)).OrderByDescending(s => s!.Length))
                    line = line.Replace(secret!, "[REDACTED]", StringComparison.Ordinal);
                line = SecretRedactor.Redact(line);
                if (line.Length > 16_000)
                    line = line[..16_000];
                buffer.AppendLine(line);
                if (buffer.Length > 128_000)
                    buffer.Remove(0, buffer.Length - 128_000);
                if (stream is not null)
                {
                    batch.AppendLine(line);
                    if (batch.Length >= 350)
                    {
                        await stream(batch.ToString());
                        batch.Clear();
                    }
                }
            }
            if (stream is not null && batch.Length > 0)
                await stream(batch.ToString());
            return buffer.ToString();
        }
    }

    private static ComposeServiceState[] ParseStates(string data)
    {
        List<ComposeServiceState> states = [];
        var stripped = data.Trim();
        if (stripped.StartsWith('['))
        {
            using var doc = JsonDocument.Parse(stripped);
            foreach (var node in doc.RootElement.EnumerateArray())
                Add(node);
        }
        else
        {
            foreach (var line in stripped.Split('\n', StringSplitOptions.RemoveEmptyEntries))
            {
                using var doc = JsonDocument.Parse(line);
                Add(doc.RootElement);
            }
        }
        return [.. states];

        void Add(JsonElement node) => states.Add(new(
            node.GetProperty("Service").GetString() ?? "",
            node.GetProperty("State").GetString() ?? "",
            node.TryGetProperty("Health", out var health) ? health.GetString() ?? "" : ""));
    }
}
