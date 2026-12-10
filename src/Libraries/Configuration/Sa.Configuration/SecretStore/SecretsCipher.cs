using Sa.Configuration.SecretStore.Engine;
using System.Security.Cryptography;
using System.Text;

namespace Sa.Configuration.SecretStore;

/// <summary>
/// Header metadata of an encrypted secrets file.
/// </summary>
public sealed record SecretsFileHeader
{
    /// <summary>Key derivation function: <c>pbkdf2-sha256</c> or <c>none</c>.</summary>
    public required string Kdf { get; init; }

    /// <summary>PBKDF2 iterations; <c>0</c> for a raw key.</summary>
    public int Iterations { get; init; }

    /// <summary>Client the file belongs to, if declared.</summary>
    public string? Client { get; init; }

    /// <summary>Environment the file belongs to, if declared.</summary>
    public string? Environment { get; init; }
}

/// <summary>
/// Encrypts and decrypts <c>key=value</c> secrets files.
/// </summary>
/// <remarks>
/// <para>
/// The format is a text file with a <c># saenc: v1</c> header followed by regular
/// <c>key=value</c> lines where every value is stored as <c>ENC1:&lt;base64&gt;</c>.
/// Comments and blank lines are preserved, so the file stays readable and diff-friendly.
/// </para>
/// <para>
/// Values are encrypted with AES-256-GCM. The per-file key is derived from the passphrase
/// with PBKDF2-SHA256 and a random 16-byte salt; every value gets a random 12-byte nonce.
/// The key name is authenticated as associated data, so a value cannot be moved to another key.
/// A raw 32-byte key can be supplied with the <c>base64:</c> prefix instead of a passphrase.
/// </para>
/// <para>
/// The document format lives in <see cref="SecretsCipherFormat"/> and the primitives in
/// <see cref="SecretsCipherCrypto"/>; this class is the public facade.
/// </para>
/// </remarks>
public static class SecretsCipher
{
    /// <summary>Prefix of an encrypted value.</summary>
    public const string ValuePrefix = "ENC1:";

    /// <summary>Format version used in the associated data.</summary>
    public const string Version = "SAENC1";

    /// <summary>Default number of PBKDF2 iterations.</summary>
    public const int DefaultIterations = 600_000;

    /// <summary>Minimum accepted number of PBKDF2 iterations.</summary>
    public const int MinimumIterations = 100_000;

    /// <summary>Prefix of a raw base64 key.</summary>
    public const string RawKeyPrefix = "base64:";

    /// <summary>
    /// Encrypts every value of a plaintext <c>key=value</c> document.
    /// </summary>
    /// <param name="plaintextContent">Source document; comments and blank lines are preserved.</param>
    /// <param name="key">Passphrase or a raw key prefixed with <c>base64:</c>.</param>
    /// <param name="client">Optional client name written to the header.</param>
    /// <param name="environment">Optional environment name written to the header.</param>
    /// <param name="iterations">PBKDF2 iterations for a passphrase; ignored for a raw key.</param>
    public static string Encrypt(
        string plaintextContent,
        string key,
        string? client = null,
        string? environment = null,
        int iterations = DefaultIterations)
    {
        ArgumentNullException.ThrowIfNull(plaintextContent);
        ArgumentException.ThrowIfNullOrWhiteSpace(key);

        SecretsCipherFormat.ValidateMetadataValue(client, nameof(client));
        SecretsCipherFormat.ValidateMetadataValue(environment, nameof(environment));

        string normalizedKey = SecretsCipherFormat.NormalizeKey(key);
        bool rawKey = SecretsCipherFormat.IsRawKey(normalizedKey);

        if (!rawKey && iterations < MinimumIterations)
        {
            throw new ArgumentOutOfRangeException(
                nameof(iterations),
                iterations,
                $"PBKDF2 iterations must be at least {MinimumIterations}.");
        }

        byte[] salt = rawKey ? [] : RandomNumberGenerator.GetBytes(SecretsCipherFormat.SaltSize);
        byte[] masterKey = SecretsCipherCrypto.DeriveKey(normalizedKey, salt, iterations);

        try
        {
            StringBuilder result = new();

            SecretsCipherFormat.AppendHeader(result, rawKey, iterations, salt, client, environment);

            foreach (string originalLine in SecretsCipherFormat.SplitLines(plaintextContent))
            {
                AppendEncryptedLine(result, originalLine, masterKey);
            }

            return result.ToString();
        }
        finally
        {
            CryptographicOperations.ZeroMemory(masterKey);
        }
    }

    /// <summary>
    /// Appends one source line to <paramref name="result"/>, encrypting it when it is a secret.
    /// </summary>
    private static void AppendEncryptedLine(StringBuilder result, string originalLine, byte[] masterKey)
    {
        string line = originalLine.Trim();

        if (line.Length == 0 || line.StartsWith('#'))
        {
            if (line.StartsWith(SecretsCipherFormat.HeaderPrefix, StringComparison.Ordinal))
            {
                throw new InvalidOperationException("The source document is already encrypted.");
            }

            result.Append(originalLine).Append('\n');
            return;
        }

        int separator = line.IndexOf('=');
        if (separator <= 0)
        {
            throw new InvalidOperationException(
                $"Invalid secrets file line: '{originalLine}'. Expected 'key=value'.");
        }

        string name = line[..separator].Trim();
        string value = line[(separator + 1)..].Trim();

        if (name.Length == 0)
        {
            throw new InvalidOperationException(
                $"Invalid secrets file line: '{originalLine}'. The key is empty.");
        }

        if (value.StartsWith(ValuePrefix, StringComparison.Ordinal))
        {
            throw new InvalidOperationException($"The secret '{name}' is already encrypted.");
        }

        result
            .Append(name)
            .Append('=')
            .Append(ValuePrefix)
            .Append(SecretsCipherCrypto.EncryptValue(name, value, masterKey))
            .Append('\n');
    }

    /// <summary>
    /// Decrypts an encrypted <c>key=value</c> document.
    /// </summary>
    /// <param name="encryptedContent">Encrypted document.</param>
    /// <param name="key">Passphrase or a raw key prefixed with <c>base64:</c>.</param>
    /// <param name="expectedClient">
    /// Client expected from the header. Pass <see langword="null"/> to require an absent client.
    /// </param>
    /// <param name="expectedEnvironment">
    /// Environment expected from the header. Pass <see langword="null"/> to require an absent environment.
    /// </param>
    /// <exception cref="InvalidOperationException">
    /// The document is malformed, the key is wrong, or the header does not match the expectations.
    /// </exception>
    public static string Decrypt(
        string encryptedContent,
        string key,
        string? expectedClient = null,
        string? expectedEnvironment = null)
    {
        ArgumentNullException.ThrowIfNull(encryptedContent);
        ArgumentException.ThrowIfNullOrWhiteSpace(key);

        string normalizedKey = SecretsCipherFormat.NormalizeKey(key);
        string[] lines = SecretsCipherFormat.SplitLines(encryptedContent);
        SecretsCipherFormat.ParsedHeader header = SecretsCipherFormat.ParseHeader(lines, out int firstDataLine);

        if (!string.Equals(header.Client, SecretsCipherFormat.EmptyToNull(expectedClient), StringComparison.Ordinal))
        {
            throw new InvalidOperationException(
                $"The encrypted document belongs to client '{header.Client ?? "<none>"}', "
                + $"expected '{SecretsCipherFormat.EmptyToNull(expectedClient) ?? "<none>"}'.");
        }

        if (!string.Equals(header.Environment, SecretsCipherFormat.EmptyToNull(expectedEnvironment), StringComparison.Ordinal))
        {
            throw new InvalidOperationException(
                $"The encrypted document belongs to environment '{header.Environment ?? "<none>"}', "
                + $"expected '{SecretsCipherFormat.EmptyToNull(expectedEnvironment) ?? "<none>"}'.");
        }

        bool rawKey = SecretsCipherFormat.IsRawKey(normalizedKey);
        if (rawKey != header.IsRawKey)
        {
            throw new InvalidOperationException(
                header.IsRawKey
                    ? "The document was encrypted with a raw key; provide it with the 'base64:' prefix."
                    : "The document was encrypted with a passphrase; a raw 'base64:' key cannot decrypt it.");
        }

        byte[] masterKey = SecretsCipherCrypto.DeriveKey(normalizedKey, header.Salt, header.Iterations);

        try
        {
            StringBuilder result = new();

            for (int index = firstDataLine; index < lines.Length; index++)
            {
                string originalLine = lines[index];
                string line = originalLine.Trim();

                if (line.Length == 0 || line.StartsWith('#'))
                {
                    result.Append(originalLine).Append('\n');
                    continue;
                }

                int separator = line.IndexOf('=');
                if (separator <= 0)
                {
                    throw new InvalidOperationException(
                        $"Invalid secrets file line: '{originalLine}'. Expected 'key=value'.");
                }

                string name = line[..separator].Trim();
                string value = line[(separator + 1)..].Trim();

                if (name.Length == 0)
                {
                    throw new InvalidOperationException(
                        $"Invalid secrets file line: '{originalLine}'. The key is empty.");
                }

                if (!value.StartsWith(ValuePrefix, StringComparison.Ordinal))
                {
                    throw new InvalidOperationException(
                        $"The value of '{name}' is not encrypted. Encrypted secrets files must not contain plaintext values.");
                }

                result
                    .Append(name)
                    .Append('=')
                    .Append(SecretsCipherCrypto.DecryptValue(name, value[ValuePrefix.Length..], masterKey))
                    .Append('\n');
            }

            return result.ToString();
        }
        finally
        {
            CryptographicOperations.ZeroMemory(masterKey);
        }
    }

    /// <summary>
    /// Reads the header of an encrypted document without decrypting it.
    /// </summary>
    public static SecretsFileHeader ReadHeaderAsync(string encryptedContent)
    {
        ArgumentNullException.ThrowIfNull(encryptedContent);

        SecretsCipherFormat.ParsedHeader header = SecretsCipherFormat.ParseHeader(
            SecretsCipherFormat.SplitLines(encryptedContent),
            out _);

        return new SecretsFileHeader
        {
            Kdf = header.IsRawKey ? SecretsCipherFormat.KdfNone : SecretsCipherFormat.KdfPbkdf2,
            Iterations = header.IsRawKey ? 0 : header.Iterations,
            Client = header.Client,
            Environment = header.Environment,
        };
    }

}
