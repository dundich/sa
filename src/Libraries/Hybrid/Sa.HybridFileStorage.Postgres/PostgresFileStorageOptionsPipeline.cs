using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;

namespace Sa.HybridFileStorage.Postgres;

/// <summary>
/// Registers the named options instance of one keyed PostgreSQL file storage and returns the single
/// reader every consumer shares.
/// </summary>
/// <remarks>
/// Extracted from <see cref="PostgresFileStorageRegistrar"/> so the registration orchestration does
/// not also own the options-pipeline ordering (section, validator, caller actions).
/// </remarks>
internal static class PostgresFileStorageOptionsPipeline
{
    public static Func<IServiceProvider, PostgresFileStorageOptions> Register(
        IServiceCollection services,
        string optionsName,
        PostgresFileStorageBuilder? builder,
        PostgresFileStorageOptions? instance)
    {
        var optionsBuilder = services.AddOptions<PostgresFileStorageOptions>(optionsName);

        if (instance is not null)
        {
            // Explicit instance: copied at registration, replayed into the pipeline's fresh
            // instance as its only source — the caller's object stays untouched, and nothing
            // else can rewrite the values.
            PostgresFileStorageOptions captured = instance.Copy();
            optionsBuilder.Configure(target => captured.CopyTo(target));
        }
        else if (builder?.ConfigSectionPath is { } sectionPath)
        {
            // Fixed slot: the section binds after the callback has recorded it, before its
            // Options(...) actions replay — wherever those calls sit in the callback.
            optionsBuilder.BindConfiguration(sectionPath);
        }

        optionsBuilder.ValidateOnStart();

        // IValidateOptions rather than ValidateDataAnnotations(): the latter is marked
        // RequiresUnreferencedCode (IL2026) and breaks Native AOT. The registry is shared, so the
        // single validator sees every registration and rejects two storages owning one table.
        services.TryAddSingleton<PostgresFileStorageTableRegistry>();
        services.TryAddEnumerable(
            ServiceDescriptor.Singleton<IValidateOptions<PostgresFileStorageOptions>, PostgresFileStorageOptionsValidator>());

        // Replayed in this slot — after the section binding and after this method's own
        // Validate — so the caller's Configure beats the section and its Validate runs after ours.
        if (builder is { SettingsActions.Count: > 0 })
        {
            foreach (var settingsAction in builder.SettingsActions)
            {
                settingsAction(optionsBuilder);
            }
        }

        // The single reader every consumer below shares: IOptionsMonitor caches one instance
        // per name, so the DDL, the schedules, the schema resolver and the storage all see the
        // same options — and the first of them to run is what validates.
        return sp => sp.GetRequiredService<IOptionsMonitor<PostgresFileStorageOptions>>().Get(optionsName);
    }
}
