using Sa.Classes;
namespace Sa.Configuration.Clients;

/// <summary>
/// Owns the registered row providers and folds their output into the per-client row snapshot.
/// </summary>
/// <remarks>
/// Split from <see cref="ClientConfigurations"/> so the registry keeps entry lifecycle and change
/// tokens while this type keeps the provider list and the loading rules. The snapshot it returns is
/// immutable from the caller's point of view (a fresh dictionary per load).
/// </remarks>
internal sealed class ClientRowLoader(ClientConfigurationOptions options)
{
    private readonly List<RowLoader> _loaders = [];
    private readonly object _loadersGate = new();

    /// <summary>Appends a provider. The registry calls this under its own disposed check.</summary>
    public void Add(RowLoader loader)
    {
        ArgumentNullException.ThrowIfNull(loader);

        lock (_loadersGate)
        {
            _loaders.Add(loader);
        }
    }

    /// <summary>
    /// Calls every provider once and groups the rows by client, normalizing the key spelling the
    /// same way the core database layer does.
    /// </summary>
    public async Task<Dictionary<string, Dictionary<string, string?>>> LoadAsync(
        IServiceProvider services,
        CancellationToken cancellationToken)
    {
        RowLoader[] loaders;

        lock (_loadersGate)
        {
            loaders = [.. _loaders];
        }

        Dictionary<string, Dictionary<string, string?>> rows = new(StringComparer.OrdinalIgnoreCase);

        foreach (RowLoader loader in loaders)
        {
            IReadOnlyList<ClientSetting> settings = await loader(services, cancellationToken)
                .ConfigureAwait(false);

            foreach (ClientSetting setting in settings)
            {
                // The same rule the core database layer applies: a blank row must not blank the
                // setting for the client — it delegates to the core value instead. Blanks a
                // transform produced are written after this point and are not affected.
                if (options.SkipEmptyValues && string.IsNullOrWhiteSpace(setting.Value))
                    continue;

                if (!rows.TryGetValue(setting.ClientId, out Dictionary<string, string?>? values))
                    rows[setting.ClientId] = values = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);

                // The same canonical spelling the core pass uses, so `sa__pg__host` and
                // `sa:pg:host` are one setting here too.
                values[ConfigurationKey.Normalize(setting.Key)] = setting.Value;
            }
        }

        return rows;
    }
}
