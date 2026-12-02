using System.Security.Cryptography;
using System.Text;

namespace Sa.Configuration.SecretStore.Engine;

/// <summary>
/// AES-256-GCM primitives and key derivation used by <see cref="SecretsCipher"/>.
/// </summary>
/// <remarks>
/// Split from the file-format code so the cryptographic operations can be reviewed and tested on
/// their own. The public facade keeps the constants and the document-level methods.
/// </remarks>
internal static class SecretsCipherCrypto
{
    internal const int NonceSize = 12;
    internal const int TagSize = 16;
    internal const int KeySize = 32;

    public static byte[] DeriveKey(string key, byte[] salt, int iterations)
    {
        if (SecretsCipherFormat.IsRawKey(key))
        {
            byte[] rawKey;
            try
            {
                rawKey = Convert.FromBase64String(key[SecretsCipher.RawKeyPrefix.Length..].Trim());
            }
            catch (FormatException exception)
            {
                throw new ArgumentException("The raw decryption key is not valid base64.", nameof(key), exception);
            }

            if (rawKey.Length != KeySize)
            {
                CryptographicOperations.ZeroMemory(rawKey);
                throw new ArgumentException(
                    $"A raw decryption key must be {KeySize} bytes long, got {rawKey.Length}.",
                    nameof(key));
            }

            return rawKey;
        }

        if (iterations < SecretsCipher.MinimumIterations)
        {
            throw new InvalidOperationException(
                $"PBKDF2 iterations must be at least {SecretsCipher.MinimumIterations}, got {iterations}.");
        }

        return Rfc2898DeriveBytes.Pbkdf2(key, salt, iterations, HashAlgorithmName.SHA256, KeySize);
    }

    public static string EncryptValue(string name, string value, byte[] masterKey)
        => EncryptValue(name, value, masterKey, RandomNumberGenerator.GetBytes(NonceSize));

    public static string EncryptValue(string name, string value, byte[] masterKey, ReadOnlySpan<byte> nonce)
    {
        byte[] plaintext = Encoding.UTF8.GetBytes(value);
        byte[] tag = new byte[TagSize];
        byte[] ciphertext = new byte[plaintext.Length];

        try
        {
            using AesGcm aes = new(masterKey, TagSize);
            aes.Encrypt(nonce, plaintext, ciphertext, tag, CreateAssociatedData(name));

            byte[] blob = new byte[NonceSize + TagSize + ciphertext.Length];
            nonce.CopyTo(blob.AsSpan(0, NonceSize));
            tag.CopyTo(blob, NonceSize);
            ciphertext.CopyTo(blob, NonceSize + TagSize);

            return Convert.ToBase64String(blob);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plaintext);
        }
    }

    public static string DecryptValue(string name, string base64, byte[] masterKey)
    {
        byte[] blob;
        try
        {
            blob = Convert.FromBase64String(base64);
        }
        catch (FormatException exception)
        {
            throw new InvalidOperationException($"The secret '{name}' contains invalid base64.", exception);
        }

        if (blob.Length < NonceSize + TagSize)
        {
            throw new InvalidOperationException($"The secret '{name}' is truncated.");
        }

        ReadOnlySpan<byte> nonce = blob.AsSpan(0, NonceSize);
        ReadOnlySpan<byte> tag = blob.AsSpan(NonceSize, TagSize);
        ReadOnlySpan<byte> ciphertext = blob.AsSpan(NonceSize + TagSize);
        byte[] plaintext = new byte[ciphertext.Length];

        try
        {
            using AesGcm aes = new(masterKey, TagSize);
            aes.Decrypt(nonce, ciphertext, tag, plaintext, CreateAssociatedData(name));

            return Encoding.UTF8.GetString(plaintext);
        }
        catch (CryptographicException exception)
        {
            throw new InvalidOperationException(
                $"Failed to decrypt the secret '{name}'. The decryption key is wrong or the file is corrupted.",
                exception);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plaintext);
        }
    }

    private static byte[] CreateAssociatedData(string name)
        => Encoding.UTF8.GetBytes($"{SecretsCipher.Version}|{name}");
}
