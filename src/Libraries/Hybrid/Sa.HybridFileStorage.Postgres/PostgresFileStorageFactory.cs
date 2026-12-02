using Microsoft.Extensions.DependencyInjection;
using Sa.Data.PostgreSql;
using Sa.HybridFileStorage.Domain;
using Sa.Partitional.PostgreSql;

namespace Sa.HybridFileStorage.Postgres;

/// <summary>
/// Creates the <see cref="PostgresFileStorage"/> for one keyed registration.
/// </summary>
/// <remarks>
/// Extracted from <see cref="PostgresFileStorageRegistrar"/> so the service-collection wiring does
/// not also own the runtime resolution order of the data source, partition manager and schema.
/// </remarks>
internal static class PostgresFileStorageFactory
{
    public static IFileStorage Create(
        IServiceProvider sp,
        string key,
        string moduleKey,
        Func<IServiceProvider, PostgresFileStorageOptions> readOptions)
    {
        // readOptions runs first, so an invalid options instance fails here — before
        // IPgDataSource and the rest are even touched.
        PostgresFileStorageOptions options = readOptions(sp);

        // The module's own named source when the chain pinned one, the shared default source
        // next, and an application-registered NpgsqlDataSource last — so a container that only
        // called AddNpgsqlDataSource(...) needs no separate AddDataSource(...) here.
        IPgDataSource dataSource = PgDataSourceResolver.Resolve(sp, moduleKey);

        return new PostgresFileStorage(
            dataSource: dataSource,
            partManager: sp.GetRequiredKeyedService<IPartitionManager>(moduleKey),
            options: options with { SchemaName = sp.GetRequiredKeyedService<PostgresFileStorageSchema>(key).Value },
            timeProvider: sp.GetRequiredService<TimeProvider>());
    }
}
