using Sa.Configuration.SecretStore.Stores;

namespace Sa.Configuration.SecretStore.Engine;

/// <summary>
/// Composes the default store chain from <see cref="SecretOptions"/>.
/// </summary>
/// <remarks>
/// Split from <see cref="Secrets"/> so the public service stays a thin facade over the chain. The
/// file-name and key rules live in <see cref="SecretFileName"/> and <see cref="SecretKeyResolver"/>.
/// </remarks>
internal static class SecretStoreComposer
{
    public static Secrets CreateDefault(SecretOptions? options = null)
    {
        options ??= new();

        var filename = string.IsNullOrWhiteSpace(options.FileName)
            ? Secrets.DefaultFileName
            : options.FileName;
        var environmentName = string.IsNullOrWhiteSpace(options.EnvironmentName)
            ? Secrets.GetEnvironmentName()
            : options.EnvironmentName;
        var args = options.Args ?? Environment.GetCommandLineArgs();

        string prefixName = Path.GetFileNameWithoutExtension(filename);
        string extName = Path.GetExtension(filename);

        DotEnvSecretStore? dotEnv = null;
        DotEnvSecretStore? dotEnvEnvironment = null;

        if (options.LoadDotEnv)
        {
            string dotEnvFileName = string.IsNullOrWhiteSpace(options.DotEnvFileName)
                ? DotEnvSecretStore.DefaultFileName
                : options.DotEnvFileName;

            dotEnv = TryCreateDotEnv(dotEnvFileName);
            dotEnvEnvironment = TryCreateDotEnv($"{dotEnvFileName}.{environmentName}");
        }

        List<ISecretStore> chain =
        [
            new FileSecretStore(filename),
            new FileSecretStore($"{prefixName}.{environmentName}{extName}")
        ];

        chain.AddRange(CreateEncryptedStores(options, environmentName, dotEnv, dotEnvEnvironment));

        if (dotEnv is not null)
        {
            chain.Add(dotEnv);
        }

        if (dotEnvEnvironment is not null)
        {
            chain.Add(dotEnvEnvironment);
        }

        chain.Add(new EnvironmentVariableSecretStore());
        chain.Add(new CommandLineArgsSecretStore(args));

        return new(options.Resolution, [.. chain]);
    }

    private static List<ISecretStore> CreateEncryptedStores(
        SecretOptions options,
        string environmentName,
        DotEnvSecretStore? dotEnv,
        DotEnvSecretStore? dotEnvEnvironment)
    {
        List<ISecretStore> stores = [];
        SecretEncryptionOptions encryption = options.Encryption ?? new();

        if (!encryption.Enabled)
        {
            return stores;
        }

        bool hasEnvironmentFilePart = SecretFileName.IsValid(environmentName);
        HashSet<string> seenPaths = new(StringComparer.Ordinal);

        AddStore(Secrets.EncryptedFileName, client: null, expectedEnvironment: null);

        if (hasEnvironmentFilePart)
        {
            AddStore($"secrets.{environmentName}.pub", client: null, expectedEnvironment: environmentName);
        }

        foreach (string client in SecretKeyResolver.ResolveClients(encryption, dotEnv, dotEnvEnvironment))
        {
            AddStore($"secrets.{client}.pub", client, expectedEnvironment: null);

            if (hasEnvironmentFilePart)
            {
                AddStore($"secrets.{client}.{environmentName}.pub", client, expectedEnvironment: environmentName);
            }
        }

        return stores;

        void AddStore(string fileName, string? client, string? expectedEnvironment)
        {
            string? path = SecretFileResolver.GetFilePath(fileName);
            if (path is null || !seenPaths.Add(Path.GetFullPath(path)))
            {
                return;
            }

            string? decryptionKey = SecretKeyResolver.ResolveDecryptionKey(
                client,
                encryption,
                dotEnv,
                dotEnvEnvironment);

            if (decryptionKey is null)
            {
                throw new InvalidOperationException(
                    SecretKeyResolver.BuildMissingKeyMessage(fileName, client));
            }

            stores.Add(new EncryptedFileSecretStore(path, decryptionKey, client, expectedEnvironment));
        }
    }

    private static DotEnvSecretStore? TryCreateDotEnv(string path)
        => SecretFileResolver.GetFilePath(path) is null ? null : new DotEnvSecretStore(path);
}
