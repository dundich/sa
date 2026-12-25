using Microsoft.Extensions.DependencyInjection;
using Sa.Partitional.PostgreSql.Configuration;

namespace Sa.Partitional.PostgreSql;

/// <summary>Registers a partition module once and extends it explicitly.</summary>
public static class PartitionBuilderExtensions
{
    /// <summary>Register a named repository using the keyed or shared data source, without scheduling migration or cleanup.</summary>
    public static IPartitionBuilder AddSaPartitionRepository(this IServiceCollection services, string key)
    {
        ArgumentNullException.ThrowIfNull(services);
        Setup.ValidateModuleKey(key);
        Setup.ReserveModuleKey(services, key);
        return new PartConfiguration(services, key).AddDataSource().AddPartTables(static (_, _) => { });
    }

    /// <summary>Registers the default module.</summary>
    public static IPartitionBuilder AddSaPartitional(this IServiceCollection services, Action<IPartitionBuilder> configure)
    {
        ArgumentNullException.ThrowIfNull(configure);
        var module = services.AddSaPartitional(static (_, _) => { });
        configure(module);
        return module;
    }

    /// <summary>Registers a named module.</summary>
    public static IPartitionBuilder AddSaPartitional(this IServiceCollection services, string key, Action<IPartitionBuilder> configure)
    {
        ArgumentNullException.ThrowIfNull(configure);
        var module = services.AddSaPartitional(key, static (_, _) => { });
        configure(module);
        return module;
    }

    /// <summary>Extends the existing default module.</summary>
    public static IPartitionBuilder ConfigureSaPartitional(this IServiceCollection services, Action<IPartitionBuilder> configure)
        => Extend(services, null, configure);

    /// <summary>Extends an existing named module without registering another scheduler.</summary>
    public static IPartitionBuilder ConfigureSaPartitional(this IServiceCollection services, string key, Action<IPartitionBuilder> configure)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        return Extend(services, key, configure);
    }

    private static PartConfiguration Extend(IServiceCollection services, string? key, Action<IPartitionBuilder> configure)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configure);
        if (!Setup.Registered(services, key))
        {
            throw new InvalidOperationException($"Register partition module '{key ?? "default"}' with AddSaPartitional first.");
        }

        var module = new PartConfiguration(services, key);
        configure(module);
        return module;
    }

    /// <summary>Configures a module-specific PostgreSQL connection.</summary>
    public static IPartitionBuilder WithConnectionString(this IPartitionBuilder module, string connectionString)
    {
        ArgumentNullException.ThrowIfNull(module);
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);
        return module.AddDataSource(b => b.Options(o => o.Configure(s => s.ConnectionString = connectionString)));
    }

    /// <summary>Declares schemas and tables when the module is resolved.</summary>
    public static IPartitionBuilder WithTables(this IPartitionBuilder module, Action<IServiceProvider, IPartitionSettingsBuilder> configure)
    {
        ArgumentNullException.ThrowIfNull(module);
        ArgumentNullException.ThrowIfNull(configure);
        return module.AddPartTables(configure);
    }

    /// <summary>Configures cache options for this module.</summary>
    public static IPartitionBuilder WithCache(this IPartitionBuilder module, Action<PartitionCacheSettings> configure)
    {
        ArgumentNullException.ThrowIfNull(module);
        ArgumentNullException.ThrowIfNull(configure);
        return module.AddPartCache(b => b.Configure((_, settings) => configure(settings)));
    }

    /// <summary>Configures migration options for this module.</summary>
    public static IPartitionBuilder WithMigration(this IPartitionBuilder module, Action<PartitionMigrationSettings> configure)
    {
        ArgumentNullException.ThrowIfNull(module);
        ArgumentNullException.ThrowIfNull(configure);
        return module.AddPartMigrationSchedule(b => b.Configure((_, settings) => configure(settings)));
    }

    /// <summary>Configures cleanup options for this module.</summary>
    public static IPartitionBuilder WithCleanup(this IPartitionBuilder module, Action<PartitionCleanupSettings> configure)
    {
        ArgumentNullException.ThrowIfNull(module);
        ArgumentNullException.ThrowIfNull(configure);
        return module.AddPartCleanupSchedule(b => b.Configure((_, settings) => configure(settings)));
    }
}
