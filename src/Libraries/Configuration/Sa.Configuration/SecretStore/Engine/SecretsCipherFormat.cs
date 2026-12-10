using System.Text;

namespace Sa.Configuration.SecretStore.Engine;

/// <summary>
/// Text format of an encrypted secrets file: the header and the line splitting used by both
/// directions of <see cref="SecretsCipher"/>.
/// </summary>
/// <remarks>
/// Split from the cipher so the file format can be read without touching the cryptographic code.
/// The values themselves are handled by <see cref="SecretsCipherCrypto"/>.
/// </remarks>
internal static class SecretsCipherFormat
{
    internal const string HeaderPrefix = "# saenc:";
    internal const string HeaderVersion = HeaderPrefix + " v1";
    internal const string KdfPbkdf2 = "pbkdf2-sha256";
    internal const string KdfNone = "none";
    internal const int SaltSize = 16;

    public static void AppendHeader(
        StringBuilder result,
        bool rawKey,
        int iterations,
        byte[] salt,
        string? client,
        string? environment)
    {
        result.Append(HeaderVersion).Append('\n');
        result.Append(HeaderPrefix).Append(" kdf=").Append(rawKey ? KdfNone : KdfPbkdf2).Append('\n');

        if (!rawKey)
        {
            result.Append(HeaderPrefix).Append(" iterations=").Append(iterations).Append('\n');
            result.Append(HeaderPrefix).Append(" salt=").Append(Convert.ToBase64String(salt)).Append('\n');
        }

        if (!string.IsNullOrWhiteSpace(client))
        {
            result.Append(HeaderPrefix).Append(" client=").Append(client.Trim()).Append('\n');
        }

        if (!string.IsNullOrWhiteSpace(environment))
        {
            result.Append(HeaderPrefix).Append(" env=").Append(environment.Trim()).Append('\n');
        }
    }

    public static ParsedHeader ParseHeader(string[] lines, out int firstDataLine)
    {
        int index = 0;

        while (index < lines.Length && lines[index].Trim().Length == 0)
        {
            index++;
        }

        if (index >= lines.Length)
        {
            throw new InvalidOperationException("The encrypted secrets file is empty.");
        }

        string firstLine = lines[index].Trim().TrimStart('\uFEFF');
        if (!string.Equals(firstLine, HeaderVersion, StringComparison.Ordinal))
        {
            throw new InvalidOperationException(
                $"The file is not a valid encrypted secrets file: expected the '{HeaderVersion}' header.");
        }

        index++;

        HeaderState state = new();

        while (index < lines.Length)
        {
            string line = lines[index].Trim();
            if (!line.StartsWith(HeaderPrefix, StringComparison.Ordinal))
            {
                break;
            }

            ApplyEntry(state, line);

            index++;
        }

        ValidateRequired(state);

        firstDataLine = index;

        return new ParsedHeader(state.IsRawKey, state.Iterations, state.Salt, state.Client, state.Environment);
    }

    /// <summary>
    /// Applies one <c># saenc:</c> metadata line to the accumulating header state.
    /// </summary>
    private static void ApplyEntry(HeaderState state, string line)
    {
        string metadata = line[HeaderPrefix.Length..].Trim();
        int separator = metadata.IndexOf('=');
        if (separator <= 0)
        {
            throw new InvalidOperationException($"Invalid encrypted file header line: '{line}'.");
        }

        string name = metadata[..separator].Trim();
        string value = metadata[(separator + 1)..].Trim();

        switch (name)
        {
            case "kdf":
                ApplyKdf(state, value);
                break;

            case "iterations":
                ApplyIterations(state, value);
                break;

            case "salt":
                ApplySalt(state, value);
                break;

            case "client":
                ApplyClient(state, value);
                break;

            case "env":
                ApplyEnvironment(state, value);
                break;

            default:
                throw new InvalidOperationException($"Unknown encrypted file header entry '{name}'.");
        }
    }

    private static void ApplyKdf(HeaderState state, string value)
    {
        if (state.HasKdf)
        {
            throw new InvalidOperationException("Duplicate 'kdf' header entry.");
        }

        state.HasKdf = true;
        state.IsRawKey = value switch
        {
            KdfPbkdf2 => false,
            KdfNone => true,
            _ => throw new InvalidOperationException($"Unsupported key derivation function '{value}'.")
        };
    }

    private static void ApplyIterations(HeaderState state, string value)
    {
        if (state.HasIterations)
        {
            throw new InvalidOperationException("Duplicate 'iterations' header entry.");
        }

        state.HasIterations = true;
        if (!int.TryParse(value, out int iterations) || iterations < SecretsCipher.MinimumIterations)
        {
            throw new InvalidOperationException(
                $"'iterations' must be an integer greater than or equal to {SecretsCipher.MinimumIterations}.");
        }

        state.Iterations = iterations;
    }

    private static void ApplySalt(HeaderState state, string value)
    {
        if (state.HasSalt)
        {
            throw new InvalidOperationException("Duplicate 'salt' header entry.");
        }

        state.HasSalt = true;
        try
        {
            state.Salt = Convert.FromBase64String(value);
        }
        catch (FormatException exception)
        {
            throw new InvalidOperationException("The 'salt' header entry is not valid base64.", exception);
        }
    }

    private static void ApplyClient(HeaderState state, string value)
    {
        if (state.HasClient)
        {
            throw new InvalidOperationException("Duplicate 'client' header entry.");
        }

        state.HasClient = true;
        // The value is validated against the expected file name in Decrypt.
        state.Client = EmptyToNull(value);
    }

    private static void ApplyEnvironment(HeaderState state, string value)
    {
        if (state.HasEnvironment)
        {
            throw new InvalidOperationException("Duplicate 'env' header entry.");
        }

        state.HasEnvironment = true;
        state.Environment = EmptyToNull(value);
    }

    /// <summary>
    /// Rejects a header which does not carry the entries its key derivation function requires.
    /// </summary>
    private static void ValidateRequired(HeaderState state)
    {
        if (!state.HasKdf)
        {
            throw new InvalidOperationException("The encrypted file header does not declare a 'kdf'.");
        }

        if (state.IsRawKey)
        {
            return;
        }

        if (!state.HasIterations)
        {
            throw new InvalidOperationException("The encrypted file header does not declare 'iterations'.");
        }

        if (!state.HasSalt)
        {
            throw new InvalidOperationException("The encrypted file header does not declare a 'salt'.");
        }

        if (state.Salt.Length != SaltSize)
        {
            throw new InvalidOperationException($"The salt must be {SaltSize} bytes long.");
        }
    }

    public static string[] SplitLines(string content)
    {
        string normalized = content.Replace("\r\n", "\n").Replace('\r', '\n');

        if (normalized.EndsWith('\n'))
        {
            normalized = normalized[..^1];
        }

        return normalized.Length == 0 ? [] : normalized.Split('\n');
    }

    public static string NormalizeKey(string key) => key.Trim();

    public static bool IsRawKey(string key) => key.StartsWith(SecretsCipher.RawKeyPrefix, StringComparison.Ordinal);

    public static void ValidateMetadataValue(string? value, string parameterName)
    {
        if (value is not null && (value.Contains('\r') || value.Contains('\n')))
        {
            throw new ArgumentException("Header values must not contain line breaks.", parameterName);
        }
    }

    public static string? EmptyToNull(string? value)
        => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    internal readonly record struct ParsedHeader(
        bool IsRawKey,
        int Iterations,
        byte[] Salt,
        string? Client,
        string? Environment);

    /// <summary>
    /// Mutable accumulator for the header entries <see cref="ParseHeader"/> reads.
    /// </summary>
    private sealed class HeaderState
    {
        public bool HasKdf { get; set; }

        public bool HasIterations { get; set; }

        public bool HasSalt { get; set; }

        public bool HasClient { get; set; }

        public bool HasEnvironment { get; set; }

        public bool IsRawKey { get; set; }

        public int Iterations { get; set; }

        public byte[] Salt { get; set; } = [];

        public string? Client { get; set; }

        public string? Environment { get; set; }
    }
}
