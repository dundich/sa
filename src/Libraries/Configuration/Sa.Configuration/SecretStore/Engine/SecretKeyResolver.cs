using Sa.Configuration.SecretStore.Stores;
using System.Text;

namespace Sa.Configuration.SecretStore.Engine;

/// <summary>
/// Resolves the client list and the decryption key of the encrypted secret files.
/// </summary>
/// <remarks>
/// Split from <see cref="Secrets"/> so the public service stays a thin facade over the chain while
/// the rules for environment variables, .env files and key files live in one place.
/// </remarks>
internal static class SecretKeyResolver
{
    public static List<string> ResolveClients(
        SecretEncryptionOptions encryption,
        DotEnvSecretStore? dotEnv,
        DotEnvSecretStore? dotEnvEnvironment)
    {
        List<string> candidates = [];

        AddClients(candidates, GetEncryptionSetting(SecretEnvironmentVariables.Client, dotEnv, dotEnvEnvironment));
        AddClients(candidates, encryption.Client);

        if (encryption.Clients is { Length: > 0 })
        {
            candidates.AddRange(encryption.Clients);
        }

        // Clients are loaded in order and the last one wins, so earlier duplicates are dropped.
        List<string> result = [];
        HashSet<string> seen = new(StringComparer.Ordinal);

        for (int index = candidates.Count - 1; index >= 0; index--)
        {
            string client = candidates[index].Trim();
            if (client.Length == 0 || !seen.Add(client))
            {
                continue;
            }

            result.Add(SecretFileName.EnsureValid(client, "client"));
        }

        result.Reverse();
        return result;
    }

    public static string? ResolveDecryptionKey(
        string? client,
        SecretEncryptionOptions encryption,
        DotEnvSecretStore? dotEnv,
        DotEnvSecretStore? dotEnvEnvironment)
    {
        if (client is not null
            && encryption.ClientKeys is not null
            && encryption.ClientKeys.TryGetValue(client, out string? clientKey)
            && !string.IsNullOrWhiteSpace(clientKey))
        {
            return clientKey.Trim();
        }

        if (!string.IsNullOrWhiteSpace(encryption.DecryptionKey))
        {
            return encryption.DecryptionKey.Trim();
        }

        if (!string.IsNullOrWhiteSpace(encryption.DecryptionKeyFile))
        {
            return ReadKeyFile(encryption.DecryptionKeyFile);
        }

        if (client is not null)
        {
            string clientKeyVariable = GetClientKeyVariable(client);

            string? key = GetEncryptionSetting(clientKeyVariable, dotEnv, dotEnvEnvironment);
            if (!string.IsNullOrWhiteSpace(key))
            {
                return key.Trim();
            }

            string? keyFile = GetEncryptionSetting(clientKeyVariable + "_FILE", dotEnv, dotEnvEnvironment);
            if (!string.IsNullOrWhiteSpace(keyFile))
            {
                return ReadKeyFile(keyFile.Trim());
            }
        }

        string? globalKey = GetEncryptionSetting(SecretEnvironmentVariables.DecryptionKey, dotEnv, dotEnvEnvironment);
        if (!string.IsNullOrWhiteSpace(globalKey))
        {
            return globalKey.Trim();
        }

        string? globalKeyFile = GetEncryptionSetting(SecretEnvironmentVariables.DecryptionKeyFile, dotEnv, dotEnvEnvironment);
        if (!string.IsNullOrWhiteSpace(globalKeyFile))
        {
            return ReadKeyFile(globalKeyFile.Trim());
        }

        return null;
    }

    public static string BuildMissingKeyMessage(string fileName, string? client)
    {
        string variables = client is null
            ? $"{SecretEnvironmentVariables.DecryptionKey} or {SecretEnvironmentVariables.DecryptionKeyFile}"
            : $"{GetClientKeyVariable(client)} or {SecretEnvironmentVariables.DecryptionKey}";

        return $"Encrypted secrets file '{fileName}' was found, but no decryption key is configured. "
            + $"Set {variables}, or disable the encrypted layer with SecretOptions.Encryption.Enabled = false.";
    }

    private static void AddClients(List<string> target, string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return;
        }

        target.AddRange(value.Split(
            [',', ';'],
            StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
    }

    private static string? GetEncryptionSetting(
        string name,
        DotEnvSecretStore? dotEnv,
        DotEnvSecretStore? dotEnvEnvironment)
    {
        // A real environment variable always wins over a .env file.
        return Environment.GetEnvironmentVariable(name)
            ?? dotEnvEnvironment?.GetSecret(name)
            ?? dotEnv?.GetSecret(name);
    }

    private static string ReadKeyFile(string path)
    {
        string? resolved = SecretFileResolver.GetFilePath(path);
        if (resolved is null)
        {
            throw new InvalidOperationException($"Decryption key file '{path}' was not found.");
        }

        string key = File.ReadAllText(resolved).Trim();
        if (key.Length == 0)
        {
            throw new InvalidOperationException($"Decryption key file '{resolved}' is empty.");
        }

        return key;
    }

    private static string GetClientKeyVariable(string client)
    {
        StringBuilder result = new(client.Length);

        foreach (char character in client.ToUpperInvariant())
        {
            result.Append(char.IsAsciiLetterOrDigit(character) ? character : '_');
        }

        return SecretEnvironmentVariables.DecryptionKey + "_" + result;
    }
}
