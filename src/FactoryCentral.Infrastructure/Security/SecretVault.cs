using System.Security.Cryptography;
using System.Text;

namespace FactoryCentral.Infrastructure.Security;

public sealed class SecretVault(string secret, string purpose)
{
    private readonly byte[] _key = HKDF.DeriveKey(
        HashAlgorithmName.SHA256,
        Encoding.UTF8.GetBytes(secret),
        32,
        info: Encoding.UTF8.GetBytes(purpose));

    public string Protect(Guid id, string value)
    {
        var plaintext = Encoding.UTF8.GetBytes(value);
        var encrypted = new byte[28 + plaintext.Length];
        RandomNumberGenerator.Fill(encrypted.AsSpan(0, 12));
        try
        {
            using var cipher = new AesGcm(_key, 16);
            cipher.Encrypt(encrypted.AsSpan(0, 12), plaintext, encrypted.AsSpan(28),
                encrypted.AsSpan(12, 16), id.ToByteArray());
            return Convert.ToBase64String(encrypted);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plaintext);
        }
    }

    public byte[] Unprotect(Guid id, string value)
    {
        var encrypted = Convert.FromBase64String(value);
        if (encrypted.Length < 28)
            throw new CryptographicException("Invalid protected value.");

        var plaintext = new byte[encrypted.Length - 28];
        try
        {
            using var cipher = new AesGcm(_key, 16);
            cipher.Decrypt(encrypted.AsSpan(0, 12), encrypted.AsSpan(28), encrypted.AsSpan(12, 16),
                plaintext, id.ToByteArray());
            return plaintext;
        }
        catch
        {
            CryptographicOperations.ZeroMemory(plaintext);
            throw;
        }
    }

    public string UnprotectString(Guid id, string value)
    {
        var bytes = Unprotect(id, value);
        try
        {
            return Encoding.UTF8.GetString(bytes);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(bytes);
        }
    }
}
