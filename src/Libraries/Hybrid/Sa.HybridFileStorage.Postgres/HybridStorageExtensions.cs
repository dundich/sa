using Microsoft.Extensions.Options;

namespace Sa.HybridFileStorage.Postgres;

/// <summary>Registers providers inside AddSaHybridFileStorage.</summary>
public static class HybridStorageExtensions
{
    /// <summary>Registers a PostgreSQL provider using the default configuration.</summary>
    public static IHybridFileStorageConfiguration AddSaPostgreSqlFileStorage(
        this IHybridFileStorageConfiguration configuration, string key)
        => configuration.ConfigureServices(services => services.AddSaPostgreSqlFileStorage(key));

    /// <summary>Registers the provider at this position in the hybrid chain.</summary>
    public static IHybridFileStorageConfiguration AddSaPostgreSqlFileStorage(
        this IHybridFileStorageConfiguration configuration,
        string key,
        Action<IPostgresFileStorageBuilder>? configure)
        => configuration.ConfigureServices(services => services.AddSaPostgreSqlFileStorage(key, configure));

    /// <summary>Registers the provider at this position in the hybrid chain.</summary>
    public static IHybridFileStorageConfiguration AddSaPostgreSqlFileStorage(
        this IHybridFileStorageConfiguration configuration,
        string key,
        PostgresFileStorageOptions options)
        => configuration.ConfigureServices(services => services.AddSaPostgreSqlFileStorage(key, options));

    /// <summary>Registers the provider at this position in the hybrid chain.</summary>
    public static IHybridFileStorageConfiguration AddSaPostgreSqlFileStorage(
        this IHybridFileStorageConfiguration configuration,
        string key,
        IOptions<PostgresFileStorageOptions> options)
        => configuration.ConfigureServices(services => services.AddSaPostgreSqlFileStorage(key, options));
}
