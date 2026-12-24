using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Sa.Data.PostgreSql;
using Sa.Partitional.PostgreSql;
using Sa.Partitional.PostgreSql.Configuration;

namespace Sa.HybridFileStorage.Postgres;

/// <summary>Wire the keyed data source and optional per-basket cleanup.</summary>
internal static class PostgresFileStorageModuleRegistration
{
    public static IPartitionBuilder Register(
        IServiceCollection services,
        string key,
        string moduleKey,
        Func<IServiceProvider, PostgresFileStorageOptions> readOptions)
    {
        // TimeProvider (singleton, shared)
        services.TryAddSingleton(TimeProvider.System);

        // Resolve the schema once per registration, so the DDL and the storage cannot disagree.
        PostgresFileStorageSchema.Register(services, key, moduleKey, sp => readOptions(sp).SchemaName);

        services.AddSingleton<IHostedService>(sp => new ExpiryWorker(
            PgDataSourceResolver.Resolve(sp, moduleKey),
            readOptions(sp) with { SchemaName = sp.GetRequiredKeyedService<PostgresFileStorageSchema>(key).Value },
            sp.GetRequiredService<TimeProvider>(), sp.GetService<Microsoft.Extensions.Logging.ILogger<ExpiryWorker>>()));
        return new PartConfiguration(services, moduleKey).AddDataSource();
    }
}
