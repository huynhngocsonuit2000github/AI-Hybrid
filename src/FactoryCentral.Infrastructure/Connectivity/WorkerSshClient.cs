using System.Diagnostics;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using FactoryCentral.Application.Contracts;
using FactoryCentral.Infrastructure.Security;
using Microsoft.Extensions.Configuration;
using Renci.SshNet;
using Renci.SshNet.Common;

namespace FactoryCentral.Infrastructure.Connectivity;

public partial class WorkerSshClient
{
    private const int OutputLimit = 1048576;
    private readonly string _apiKey;
    private readonly string? _workerEncryptionKey;
    private readonly string? _credentialEncryptionKey;
    private readonly string? _dockerNetwork;
    private readonly SecretVault _vault;

    public WorkerSshClient(IConfiguration configuration, FactoryVaultRegistry vaults)
    {
        _apiKey = configuration["Factory:ApiKey"] ?? configuration["Runner:ApiKey"] ?? "";
        _workerEncryptionKey = configuration["Factory:WorkerEncryptionKey"] ?? configuration["Runner:WorkerEncryptionKey"];
        _credentialEncryptionKey = configuration["Factory:CredentialEncryptionKey"] ?? configuration["Runner:CredentialEncryptionKey"];
        _dockerNetwork = configuration["Factory:WorkersNetwork"] ?? configuration["Runner:WorkerNetwork"];
        _vault = vaults.WorkerSshKeys;
    }

    public string? Protect(Guid workerId, string? pem)
    {
        if (string.IsNullOrWhiteSpace(pem)) return null;
        if (pem.Length > 16000) throw new ArgumentException("The SSH private key is too large.");
        pem = pem.TrimEnd() + "\n";
        try { using var parsed = OpenKey(pem); }
        catch (Exception e) when (e is SshException or ArgumentException or InvalidOperationException or
                                  NotSupportedException or CryptographicException or FormatException)
        {
            throw new ArgumentException("Use an unencrypted OpenSSH private key from the worker bundle.");
        }
        return _vault.Protect(workerId, pem);
    }

    public string Redact(string input)
    {
        if (string.IsNullOrEmpty(input)) return input;
        return SecretRedactor.Redact(input, _apiKey, _workerEncryptionKey, _credentialEncryptionKey);
    }

    public string Redact(string input, params string?[] extraSecrets)
    {
        var all = new List<string?> { _apiKey, _workerEncryptionKey, _credentialEncryptionKey };
        all.AddRange(extraSecrets);
        return SecretRedactor.Redact(input, all.ToArray());
    }

    public virtual Task<WorkerResult> Run(StoredWorkerRef stored, string? command, string? directory, int timeout,
        CancellationToken cancelled) => Run(stored, command, directory, null, timeout, cancelled);

    public virtual Task<WorkerResult> Publish(StoredWorkerRef stored, string path, byte[] contents, int timeout,
        CancellationToken cancelled) => Run(stored, null, null, new(path, contents), timeout, cancelled);

    public Task<WorkerResult> UploadBundle(StoredWorkerRef stored, string path, byte[] contents, int timeout,
        CancellationToken cancelled) => Run(stored, null, null, new(path, contents, "Git bundle transferred to the worker."), timeout, cancelled);

    public async Task<(WorkerResult Result, byte[]? Data)> Download(StoredWorkerRef stored, string remotePath,
        int maxBytes, int timeout, CancellationToken cancelled)
    {
        var timer = Stopwatch.StartNew();
        var config = stored.Public.Connection;
        var status = "unreachable";
        var mismatched = false;
        WorkerResult Fail(string message) => new(false, status, "", "", null, timer.ElapsedMilliseconds, message);

        if (stored.ProtectedKey is null)
        {
            status = "needs_key";
            return (Fail("Import or link this worker's managed SSH key."), null);
        }
        if (Environment.GetEnvironmentVariable("DOTNET_RUNNING_IN_CONTAINER") == "true" &&
            (_dockerNetwork is null || config.Network != _dockerNetwork))
            return (Fail("Factory Central is outside the worker's Docker network."), null);

        using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancelled);
        budget.CancelAfter(TimeSpan.FromSeconds(timeout));
        try
        {
            using var identity = Unprotect(config.Id, stored.ProtectedKey);
            var info = new PrivateKeyConnectionInfo(config.Host, config.Port, config.Username, identity)
            {
                Timeout = TimeSpan.FromSeconds(Math.Min(timeout, 8))
            };
            foreach (var algorithm in info.HostKeyAlgorithms.Keys.Where(keyName => keyName != "ssh-ed25519").ToArray())
                info.HostKeyAlgorithms.Remove(algorithm);
            using var sftp = new SftpClient(info);
            sftp.HostKeyReceived += (_, host) =>
            {
                host.CanTrust = config.HostFingerprint == $"SHA256:{host.FingerPrintSHA256}";
                mismatched = !host.CanTrust;
            };
            await sftp.ConnectAsync(budget.Token);
            status = "connected";
            sftp.OperationTimeout = TimeSpan.FromSeconds(timeout);
            var attrs = await sftp.GetAttributesAsync(remotePath, budget.Token);
            if (attrs.IsSymbolicLink)
                throw new SftpPermissionDeniedException("Refusing to read through a symbolic link.");
            if (attrs.Size > maxBytes)
                return (Fail($"Git bundle exceeds maximum allowed transfer size ({maxBytes / (1024 * 1024)} MiB)."), null);
            using var buffer = new MemoryStream((int)Math.Min(attrs.Size, maxBytes));
            await Task.Run(() => sftp.DownloadFile(remotePath, buffer), budget.Token);
            return (new(true, status, "", "", 0, timer.ElapsedMilliseconds, "Git bundle downloaded from worker."), buffer.ToArray());
        }
        catch (Exception e) when (e is SshOperationTimeoutException or OperationCanceledException)
        {
            return (Fail(cancelled.IsCancellationRequested ? "SSH request cancelled." : "SSH operation timed out."), null);
        }
        catch (Exception e) when (e is CryptographicException or FormatException)
        {
            status = "invalid_key";
            return (Fail("SSH credential could not be decrypted."), null);
        }
        catch (SshAuthenticationException)
        {
            status = "authentication_failed";
            return (Fail("Worker rejected the SSH key."), null);
        }
        catch (SftpPermissionDeniedException)
        {
            return (Fail("Worker denied access to read the Git bundle."), null);
        }
        catch (Exception e) when (e is SshException or SocketException or IOException or InvalidOperationException)
        {
            if (mismatched) status = "fingerprint_mismatch";
            return (Fail(mismatched ? "SSH host fingerprint differs from the expected fingerprint."
                : status == "connected" ? "SFTP could not read the Git bundle from the worker."
                : "Could not connect to the worker over SSH."), null);
        }
    }

    public virtual Task<WorkerResult> RunGit(StoredWorkerRef worker, string command, string input, string? token,
        int timeout, CancellationToken cancelled) =>
        Run(worker, command, "/", null, timeout, cancelled, input, token);

    public virtual Task<WorkerResult> RunAgent(StoredWorkerRef worker, string command, string input, int timeout,
        CancellationToken cancelled) => Run(worker, command, "/", null, timeout, cancelled, input);

    private async Task<WorkerResult> Run(StoredWorkerRef stored, string? command, string? directory,
        FileUpload? file, int timeout, CancellationToken cancelled, string? input = null, string? token = null)
    {
        var timer = Stopwatch.StartNew();
        var config = stored.Public.Connection;
        var status = "unreachable";
        var mismatched = false;
        var stdout = new CapturedText();
        var stderr = new CapturedText();
        WorkerResult Result(bool success, string message, int? exitCode = null) =>
            new(success, status, Output(stdout.Text), Output(stderr.Text), exitCode, timer.ElapsedMilliseconds,
                message, stdout.Truncated || stderr.Truncated);
        string Output(string text)
        {
            if (!string.IsNullOrEmpty(input)) text = text.Replace(input, "[redacted]", StringComparison.Ordinal);
            if (token is not null) text = text.Replace(token, "[redacted]", StringComparison.Ordinal);
            return Redact(text);
        }

        if (stored.ProtectedKey is null)
        {
            status = "needs_key";
            return Result(false, "Worker has no protected SSH private key configured.");
        }
        if (Environment.GetEnvironmentVariable("DOTNET_RUNNING_IN_CONTAINER") == "true" &&
            (_dockerNetwork is null || config.Network != _dockerNetwork))
            return Result(false, "Factory Central is outside the worker's Docker network.");

        using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancelled);
        budget.CancelAfter(TimeSpan.FromSeconds(timeout));
        try
        {
            using var identity = Unprotect(config.Id, stored.ProtectedKey);
            var info = new PrivateKeyConnectionInfo(config.Host, config.Port, config.Username, identity)
            {
                Timeout = TimeSpan.FromSeconds(Math.Min(timeout, 8))
            };
            foreach (var algorithm in info.HostKeyAlgorithms.Keys.Where(keyName => keyName != "ssh-ed25519").ToArray())
                info.HostKeyAlgorithms.Remove(algorithm);
            using BaseClient client = file is null ? new SshClient(info) : new SftpClient(info);
            client.HostKeyReceived += (_, host) =>
            {
                host.CanTrust = config.HostFingerprint == $"SHA256:{host.FingerPrintSHA256}";
                mismatched = !host.CanTrust;
            };
            await client.ConnectAsync(budget.Token);
            status = "connected";
            if (client is SftpClient sftp)
            {
                await Upload(sftp, file!, timeout, budget.Token);
                return Result(true, file!.SuccessMessage);
            }
            if (command is null) return Result(true, "SSH connection verified.");

            using var remote = ((SshClient)client).CreateCommand($"cd -- {Quote(directory!)} && exec /bin/sh -c {Quote(command)}");
            remote.CommandTimeout = TimeSpan.FromSeconds(timeout);
            var execution = remote.ExecuteAsync(budget.Token);
            if (input is not null)
            {
                using var stream = remote.CreateInputStream();
                await stream.WriteAsync(Encoding.UTF8.GetBytes(input + "\n"), budget.Token);
            }
            await Task.WhenAll(execution,
                Task.Run(() => stdout.Read(remote.OutputStream)),
                Task.Run(() => stderr.Read(remote.ExtendedOutputStream)));
            return remote.ExitStatus == 0 ? Result(true, "Worker command completed.", 0)
                : Result(false, "Worker command returned a failure.", remote.ExitStatus);
        }
        catch (Exception e) when (e is SshOperationTimeoutException or OperationCanceledException)
        {
            return Result(false, cancelled.IsCancellationRequested ? "SSH request cancelled." : "SSH operation timed out.");
        }
        catch (Exception e) when (e is CryptographicException or FormatException)
        {
            status = "invalid_key";
            return Result(false, "SSH credential could not be decrypted.");
        }
        catch (SshAuthenticationException)
        {
            status = "authentication_failed";
            return Result(false, "Worker rejected the SSH key.");
        }
        catch (SftpPermissionDeniedException)
        {
            return Result(false, "Worker denied access to write the file.");
        }
        catch (Exception e) when (e is SshException or SocketException or IOException or InvalidOperationException)
        {
            if (mismatched) status = "fingerprint_mismatch";
            return Result(false, mismatched ? "SSH host fingerprint differs from the expected fingerprint."
                : status == "connected" ? file is null ? "SSH command failed or the session disconnected."
                    : "SFTP could not write the file in the worker workspace."
                : "Could not connect to the worker over SSH.");
        }
    }

    private static async Task Upload(SftpClient client, FileUpload file, int timeout, CancellationToken cancellation)
    {
        var separator = file.Path.LastIndexOf('/');
        var directory = separator == 0 ? "/" : file.Path[..separator];
        var name = file.Path[(separator + 1)..];
        await foreach (var entry in client.ListDirectoryAsync(directory, cancellation))
            if (entry.Name == name && entry.IsSymbolicLink)
                throw new SftpPermissionDeniedException("Refusing to write through a symbolic link.");

        var temporaryPath = $"{file.Path}.{Guid.NewGuid():N}.tmp";
        client.OperationTimeout = TimeSpan.FromSeconds(timeout);
        try
        {
            using var stream = new MemoryStream(file.Contents, writable: false);
            await client.UploadFileAsync(stream, temporaryPath, canOverride: false, cancellationToken: cancellation);
            cancellation.ThrowIfCancellationRequested();
            client.RenameFile(temporaryPath, file.Path, isPosix: true);
        }
        catch
        {
            using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(1));
            try { await client.DeleteFileAsync(temporaryPath, cleanup.Token); }
            catch { }
            throw;
        }
    }

    private sealed record FileUpload(string Path, byte[] Contents, string SuccessMessage = "File saved to the worker.");

    private PrivateKeyFile Unprotect(Guid id, string protectedKey)
    {
        var plain = _vault.Unprotect(id, protectedKey);
        try
        {
            using var stream = new MemoryStream(plain);
            return new PrivateKeyFile(stream);
        }
        finally { CryptographicOperations.ZeroMemory(plain); }
    }

    private static PrivateKeyFile OpenKey(string value)
    {
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes(value.TrimEnd() + "\n"));
        return new PrivateKeyFile(stream);
    }

    private static string Quote(string value) => "'" + value.Replace("'", "'\"'\"'") + "'";

    private sealed class CapturedText
    {
        private readonly StringBuilder kept = new();
        public string Text => kept.ToString();
        public bool Truncated { get; private set; }
        public void Read(Stream stream)
        {
            using var reader = new StreamReader(stream, Encoding.UTF8, leaveOpen: true);
            var buffer = new char[4096];
            for (int read; (read = reader.Read(buffer, 0, buffer.Length)) > 0;)
            {
                var count = Math.Min(read, OutputLimit - kept.Length);
                kept.Append(buffer, 0, count);
                Truncated |= count < read;
            }
        }
    }
}
