namespace Sa.Configuration.SecretStore.Engine;

/// <summary>
/// Environment variable names the default secret chain reads its configuration from.
/// </summary>
internal static class SecretEnvironmentVariables
{
    public const string DecryptionKey = "SA_SECRETS_DECRYPTION_KEY";
    public const string DecryptionKeyFile = "SA_SECRETS_DECRYPTION_KEY_FILE";
    public const string Client = "SA_SECRETS_DECRYPTION_CLIENT";
}
