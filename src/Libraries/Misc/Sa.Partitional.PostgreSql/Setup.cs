using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Sa.Partitional.PostgreSql.Cache;
using Sa.Partitional.PostgreSql.Configuration;

namespace Sa.Partitional.PostgreSql;

/// <summary>
/// Provides extension methods for registering the Sa.Partitional.PostgreSql services into the ASP.NET Core dependency injection container.
/// </summary>
public static class Setup
{
    private sealed class ModuleMarker;

    /// <summary>Registers the default module with table declarations.</summary>
    public static IPartitionBuilder AddSaPartitional(this IServiceCollection services,
        Action<IServiceProvider, IPartitionSettingsBuilder> configure)
        => services.AddSaPartitional(configure, null);

    /// <summary>Registers a named module with table declarations.</summary>
    public static IPartitionBuilder AddSaPartitional(this IServiceCollection services, string key,
        Action<IServiceProvider, IPartitionSettingsBuilder> configure)
        => services.AddSaPartitional(key, configure, null);

    internal static bool Registered(IServiceCollection services, string? key)
        => services.Any(d => d.ServiceType == typeof(ModuleMarker) && Equals(d.ServiceKey, key));

    internal static void ReserveModuleKey(IServiceCollection services, string? key)
    {
        if (Registered(services, key))
        {
            throw new InvalidOperationException($"Partition module '{key ?? "default"}' already exists. Use ConfigureSaPartitional to extend it.");
        }

        services.AddKeyedSingleton(key, new ModuleMarker());
    }

    /// <summary>
    /// Registers all Sa.Partitional.PostgreSql services (partition manager, cache, migration schedule, cleanup schedule, and data source) into the <see cref="IServiceCollection"/>.
    /// </summary>
    /// <param name="services">The service collection to add services to.</param>
    /// <param name="configure">An action to configure partitioned tables via <see cref="IPartitionSettingsBuilder"/>.</param>
    /// <param name="asBackgroundJob">
    /// Optionally forces both migration and cleanup to run as background jobs (<c>true</c>) or disables them (<c>false</c>).
    /// When <c>null</c>, each component uses its own default.
    /// </param>
    /// <returns>An <see cref="IPartitionBuilder"/> for chained configuration of optional components.</returns>
    public static IPartitionBuilder AddSaPartitional(this IServiceCollection services,
        Action<IServiceProvider, IPartitionSettingsBuilder> configure,
        bool? asBackgroundJob)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configure);

        return Register(services, null, configure, asBackgroundJob);
    }

    /// <summary>
    /// Registers an independent, <b>keyed</b> partitional module under <paramref name="key"/>.
    /// </summary>
    /// <param name="services">The service collection to add services to.</param>
    /// <param name="key">
    /// The unique module key. Every service of the module is registered keyed under it —
    /// <see cref="IPartitionManager"/>, <see cref="IPartRepository"/>, <see cref="IPartitionMigrationService"/>,
    /// <see cref="IPartitionCleanupService"/>, the <see cref="IPartitionSettingsBuilder"/> / <see cref="ISqlBuilder"/>
    /// and the settings (<see cref="PartitionCacheSettings"/>, <see cref="PartitionMigrationSettings"/>,
    /// <see cref="PartitionCleanupSettings"/>) — plus its own named schedule with the migration and
    /// cleanup background jobs. Resolve them with
    /// <c>sp.GetRequiredKeyedService&lt;IPartitionManager&gt;(key)</c>. Must be unique per registration,
    /// non-empty, and not <see cref="Sa.Schedule.Setup.DefaultName"/>.
    /// </param>
    /// <param name="configure">An action to configure partitioned tables via <see cref="IPartitionSettingsBuilder"/> — scoped to this module only; use ConfigureSaPartitional to extend it.</param>
    /// <param name="asBackgroundJob">
    /// Optionally forces both migration and cleanup to run as background jobs (<c>true</c>) or disables them (<c>false</c>).
    /// When <c>null</c>, each component uses its own default.
    /// </param>
    /// <returns>An <see cref="IPartitionBuilder"/> for chained configuration of optional components (also scoped to this module).</returns>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="services"/> or <paramref name="configure"/> is <c>null</c>.</exception>
    /// <exception cref="ArgumentException">Thrown when <paramref name="key"/> is empty, whitespace, or the reserved <see cref="Sa.Schedule.Setup.DefaultName"/>.</exception>
    /// <remarks>
    /// Keyed modules fully coexist: each one has its own partition-table declarations, its own cache,
    /// its own migration and cleanup settings and its own named schedule (a dedicated scheduler with
    /// its own hosted service when background jobs are enabled). Different keys never see each other's
    /// services. The data source is the module's <b>named</b> data source when the chain configures one
    /// (the <c>AddDataSource(...)</c> call), and the shared <b>default</b> data source otherwise —
    /// so several modules can partition tables inside the same database.
    /// </remarks>
    public static IPartitionBuilder AddSaPartitional(this IServiceCollection services,
        string key,
        Action<IServiceProvider, IPartitionSettingsBuilder> configure,
        bool? asBackgroundJob)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configure);
        ValidateModuleKey(key);

        return Register(services, key, configure, asBackgroundJob);
    }

    internal static void ValidateModuleKey(string key)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);

        if (key == Sa.Schedule.Setup.DefaultName)
        {
            throw new ArgumentException(
                $"The key \"{Sa.Schedule.Setup.DefaultName}\" is reserved for the default (unkeyed) " +
                "partitional module. Use the keyless AddSaPartitional overload or pick a different key.",
                nameof(key));
        }
    }

    private static IPartitionBuilder Register(IServiceCollection services, string? key,
        Action<IServiceProvider, IPartitionSettingsBuilder> configure, bool? asBackgroundJob)
    {
        ReserveModuleKey(services, key);
        services.TryAddSingleton<TimeProvider>(TimeProvider.System);
        if (key is null)
        {
            services.TryAddSingleton<IPartitionManager, PartitionManager>();
        }
        else
        {
            services.TryAddKeyedSingleton<IPartitionManager>(key, (sp, _) => new PartitionManager(
                sp.GetRequiredKeyedService<IPartCache>(key),
                sp.GetRequiredKeyedService<IPartitionMigrationService>(key),
                sp.GetRequiredKeyedService<IPartitionCleanupService>(key),
                sp.GetRequiredKeyedService<ISqlBuilder>(key)));
        }

        return new PartConfiguration(services, key)
            .AddDataSource()
            .AddPartTables(configure)
            .AddPartCache()
            .AddPartMigrationSchedule(b =>
            {
                if (asBackgroundJob is { } flag) b.Configure((_, settings) => settings.AsBackgroundJob = flag);
            })
            .AddPartCleanupSchedule(b =>
            {
                if (asBackgroundJob is { } flag) b.Configure((_, settings) => settings.AsBackgroundJob = flag);
            });
    }
}
