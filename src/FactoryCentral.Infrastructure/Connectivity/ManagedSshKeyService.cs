using System;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.DataProtection;

namespace FactoryCentral.Infrastructure.Connectivity;

public sealed record GeneratedManagedSshKey(
    string PublicKey,
    string ProtectedPrivateKey
);

public sealed class ManagedSshKeyService
{
    private const string ProtectorPurpose = "WorkerManager.ManagedSshKey.v1";
    private readonly IDataProtector _protector;

    public ManagedSshKeyService(IDataProtectionProvider dataProtectionProvider)
    {
        _protector = dataProtectionProvider.CreateProtector(ProtectorPurpose);
    }

    public async Task<GeneratedManagedSshKey> GenerateKeyPairAsync(Guid workerId, CancellationToken ct = default)
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"fc-managed-ssh-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        var keyPath = Path.Combine(tempDir, "id_ed25519");
        var comment = $"awm-managed-{workerId:N}";

        try
        {
            using var proc = Process.Start(new ProcessStartInfo
            {
                FileName = "ssh-keygen",
                Arguments = $"-q -t ed25519 -N \"\" -C \"{comment}\" -f \"{keyPath}\"",
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false
            });
            if (proc == null)
                throw new InvalidOperationException("Failed to start ssh-keygen to generate a managed worker SSH keypair.");

            await proc.WaitForExitAsync(ct);
            if (proc.ExitCode != 0)
            {
                var err = await proc.StandardError.ReadToEndAsync(ct);
                throw new InvalidOperationException($"ssh-keygen failed with exit code {proc.ExitCode}: {err}".Trim());
            }

            var privateKey = await File.ReadAllTextAsync(keyPath, ct);
            var publicKey = (await File.ReadAllTextAsync(keyPath + ".pub", ct)).Trim();
            if (string.IsNullOrWhiteSpace(privateKey) || string.IsNullOrWhiteSpace(publicKey))
                throw new InvalidOperationException("Generated SSH keypair was empty.");

            return new GeneratedManagedSshKey(publicKey, _protector.Protect(privateKey));
        }
        finally
        {
            try
            {
                if (Directory.Exists(tempDir))
                    Directory.Delete(tempDir, recursive: true);
            }
            catch { }
        }
    }

    public string? ProtectPrivateKey(string? privateKey)
    {
        if (string.IsNullOrWhiteSpace(privateKey)) return null;
        return _protector.Protect(privateKey);
    }

    public string? UnprotectPrivateKey(string? protectedPrivateKey)
    {
        if (string.IsNullOrWhiteSpace(protectedPrivateKey))
            return null;
        try
        {
            return _protector.Unprotect(protectedPrivateKey);
        }
        catch
        {
            return null;
        }
    }
}
