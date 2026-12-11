using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace WorkerManager.Worker.Ssh;

public static class SshRuntimeSupervisor
{
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    public static async Task RunIfEnabledAsync(CancellationToken ct)
    {
        var enabled = string.Equals(
            Environment.GetEnvironmentVariable("AWM_SSH_ENABLED"),
            "true",
            StringComparison.OrdinalIgnoreCase);
        if (!enabled)
        {
            return;
        }

        var portRaw = Environment.GetEnvironmentVariable("AWM_SSH_PORT");
        var port = int.TryParse(portRaw, out var parsed) && parsed >= 1024 && parsed <= 65535
            ? parsed
            : 2222;

        var sshdBin = FindExecutable("sshd", "/usr/sbin/sshd", "/sbin/sshd");
        var keygenBin = FindExecutable("ssh-keygen", "/usr/bin/ssh-keygen");
        if (sshdBin == null || keygenBin == null)
        {
            Console.Error.WriteLine("AWM SSH enabled, but openssh-server binaries (sshd/ssh-keygen) are not installed in this image.");
            return;
        }

        var homeDir = Environment.GetEnvironmentVariable("HOME");
        if (string.IsNullOrWhiteSpace(homeDir))
        {
            homeDir = "/home/worker";
        }

        var awmDir = Path.Combine(homeDir, ".awm");
        var sshDir = Path.Combine(awmDir, "ssh");
        var userSshDir = Path.Combine(homeDir, ".ssh");

        Directory.CreateDirectory(awmDir);
        Directory.CreateDirectory(sshDir);
        Directory.CreateDirectory(userSshDir);

        SetUnixModeSafe(homeDir, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute |
                                 UnixFileMode.GroupRead | UnixFileMode.GroupExecute |
                                 UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
        SetUnixModeSafe(awmDir, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        SetUnixModeSafe(sshDir, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        SetUnixModeSafe(userSshDir, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

        var hostKeyPath = Path.Combine(sshDir, "ssh_host_ed25519_key");
        var hostPubPath = hostKeyPath + ".pub";
        if (!File.Exists(hostKeyPath))
        {
            var keygen = Process.Start(new ProcessStartInfo
            {
                FileName = keygenBin,
                Arguments = $"-q -t ed25519 -N \"\" -f \"{hostKeyPath}\"",
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false
            });
            if (keygen != null)
            {
                await keygen.WaitForExitAsync(ct);
                if (keygen.ExitCode != 0)
                {
                    var err = await keygen.StandardError.ReadToEndAsync(ct);
                    Console.Error.WriteLine($"Failed to generate SSH host key: {err}");
                    return;
                }
            }
        }

        SetUnixModeSafe(hostKeyPath, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        if (File.Exists(hostPubPath))
        {
            SetUnixModeSafe(hostPubPath, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.OtherRead);
        }

        var authKeysPath = Path.Combine(sshDir, "authorized_keys");
        var keysB64 = Environment.GetEnvironmentVariable("AWM_SSH_AUTHORIZED_KEYS_B64");
        if (!string.IsNullOrWhiteSpace(keysB64))
        {
            try
            {
                var decoded = Encoding.UTF8.GetString(Convert.FromBase64String(keysB64)).Trim();
                var normalized = string.IsNullOrEmpty(decoded) ? string.Empty : decoded + "\n";
                await File.WriteAllTextAsync(authKeysPath, normalized, Utf8NoBom, ct);
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"Warning: failed to decode AWM_SSH_AUTHORIZED_KEYS_B64: {ex.Message}");
            }
        }
        else if (!File.Exists(authKeysPath))
        {
            await File.WriteAllTextAsync(authKeysPath, string.Empty, Utf8NoBom, ct);
        }
        SetUnixModeSafe(authKeysPath, UnixFileMode.UserRead | UnixFileMode.UserWrite);

        var defaultPath = "/usr/local/bin:/home/worker/.local/bin:/usr/share/dotnet:/usr/local/sbin:/usr/sbin:/usr/bin:/sbin:/bin";
        var envLines = new List<string>
        {
            $"HOME={homeDir}",
            $"PATH={defaultPath}",
            "DOTNET_ROOT=/usr/share/dotnet",
            "LANG=C.UTF-8"
        };

        var extraEnvB64 = Environment.GetEnvironmentVariable("AWM_WORKER_ENV_B64");
        if (!string.IsNullOrWhiteSpace(extraEnvB64))
        {
            try
            {
                var envJson = Encoding.UTF8.GetString(Convert.FromBase64String(extraEnvB64));
                var extra = JsonSerializer.Deserialize<Dictionary<string, string>>(envJson);
                if (extra != null)
                {
                    foreach (var (k, v) in extra)
                    {
                        if (!string.IsNullOrWhiteSpace(k) &&
                            !k.Equals("HOME", StringComparison.Ordinal) &&
                            !k.Equals("PATH", StringComparison.Ordinal))
                        {
                            envLines.Add($"{k}={v}");
                        }
                    }
                }
            }
            catch
            {
                // Ignore malformed optional extra env metadata
            }
        }

        var userEnvPath = Path.Combine(userSshDir, "environment");
        await File.WriteAllTextAsync(userEnvPath, string.Join('\n', envLines) + "\n", Utf8NoBom, ct);
        SetUnixModeSafe(userEnvPath, UnixFileMode.UserRead | UnixFileMode.UserWrite);

        var pidFilePath = Path.Combine(sshDir, "sshd.pid");
        var sshdConfigPath = Path.Combine(sshDir, "sshd_config");
        var linuxUser = Environment.GetEnvironmentVariable("USER");
        if (string.IsNullOrWhiteSpace(linuxUser)) linuxUser = "worker";

        var configContent = string.Join('\n', new[]
        {
            $"Port {port}",
            "ListenAddress 0.0.0.0",
            $"HostKey {hostKeyPath}",
            $"PidFile {pidFilePath}",
            $"AuthorizedKeysFile {authKeysPath}",
            "PubkeyAuthentication yes",
            "PasswordAuthentication no",
            "KbdInteractiveAuthentication no",
            "ChallengeResponseAuthentication no",
            "PermitRootLogin no",
            $"AllowUsers {linuxUser}",
            "StrictModes yes",
            "UsePAM no",
            "AllowTcpForwarding no",
            "AllowAgentForwarding no",
            "X11Forwarding no",
            "PermitTunnel no",
            "PrintMotd no",
            "PermitUserEnvironment yes",
            $"SetEnv HOME={homeDir} PATH={defaultPath} DOTNET_ROOT=/usr/share/dotnet LANG=C.UTF-8",
            "Subsystem sftp internal-sftp"
        }) + "\n";

        await File.WriteAllTextAsync(sshdConfigPath, configContent, Utf8NoBom, ct);
        SetUnixModeSafe(sshdConfigPath, UnixFileMode.UserRead | UnixFileMode.UserWrite);

        Console.WriteLine($"AWM OpenSSH daemon supervising on port {port} (user={linuxUser}, hostKey={hostKeyPath})");

        while (!ct.IsCancellationRequested)
        {
            using var proc = new Process
            {
                StartInfo = new ProcessStartInfo
                {
                    FileName = sshdBin,
                    Arguments = $"-D -e -f \"{sshdConfigPath}\"",
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    UseShellExecute = false
                }
            };

            try
            {
                if (!proc.Start())
                {
                    Console.Error.WriteLine("Failed to start sshd process.");
                    await Task.Delay(5000, ct);
                    continue;
                }

                var outTask = PumpAsync(proc.StandardOutput, "[sshd]", ct);
                var errTask = PumpAsync(proc.StandardError, "[sshd]", ct);

                using var reg = ct.Register(() =>
                {
                    try { if (!proc.HasExited) proc.Kill(entireProcessTree: true); } catch { }
                });

                await proc.WaitForExitAsync(ct);
                await Task.WhenAll(outTask, errTask);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"sshd error: {ex.Message}");
            }

            if (!ct.IsCancellationRequested)
            {
                await Task.Delay(2000, ct);
            }
        }
    }

    private static async Task PumpAsync(StreamReader reader, string prefix, CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                var line = await reader.ReadLineAsync(ct);
                if (line == null) break;
                Console.WriteLine($"{prefix} {line}");
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    private static string? FindExecutable(params string[] candidates)
    {
        foreach (var candidate in candidates)
        {
            if (candidate.StartsWith('/') && File.Exists(candidate))
            {
                return candidate;
            }
        }

        var path = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
        foreach (var dir in path.Split(':', StringSplitOptions.RemoveEmptyEntries))
        {
            foreach (var name in candidates)
            {
                if (name.StartsWith('/')) continue;
                var full = Path.Combine(dir, name);
                if (File.Exists(full)) return full;
            }
        }

        return null;
    }

    private static void SetUnixModeSafe(string path, UnixFileMode mode)
    {
        if (OperatingSystem.IsWindows()) return;
        try
        {
            File.SetUnixFileMode(path, mode);
        }
        catch
        {
            // Ignore on filesystems without full POSIX mode support
        }
    }
}
