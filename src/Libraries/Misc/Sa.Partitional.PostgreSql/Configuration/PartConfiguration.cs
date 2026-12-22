using Microsoft.Extensions.DependencyInjection;
using Sa.Data.PostgreSql;
using Sa.Partitional.PostgreSql.Cache;
using Sa.Partitional.PostgreSql.Cleaning;
using Sa.Partitional.PostgreSql.Configuration.Builder;
using Sa.Partitional.PostgreSql.Migration;
using Sa.Partitional.PostgreSql.Repositories;
using Sa.Partitional.PostgreSql.SqlBuilder;

namespace Sa.Partitional.PostgreSql.Configuration;

internal sealed class PartConfiguration(IServiceCollection services, string? key = null) : IPartitionBuilder
{

    public IPartitionBuilder AddPartTables(Action<IServiceProvider, IPartitionSettingsBuilder> configure)
    {
        services
            .AddSettings(key, configure)
            .AddSqlBuilder(key)
            ;

        return this;
    }

    public IPartitionBuilder AddDataSource(Action<IDataSourceBuilder>? configure = null)
    {
        if (key is null)
        {
            services.AddSaPostgreSqlDataSource(configure);
        }
        else if (configure is not null)
        {
            // A configuring call: this module pins its own named data source under the module key.
            // Without it the module falls back to the shared default data source (PgDataSourceResolver),
            // so several keyed modules can partition tables inside the same database.
            services.AddSaPostgreSqlDataSource(key, configure);
        }

        // The repository resolves the shared source when a named module does not pin one.
        services.AddPartRepository(key);
        return this;
    }

    public IPartitionBuilder AddPartCache(Action<IPartSettingsBuilder<PartitionCacheSettings>>? configure = null)
    {
        services.AddPartCache(key, configure);
        return this;
    }

    public IPartitionBuilder AddPartMigrationSchedule(Action<IPartSettingsBuilder<PartitionMigrationSettings>>? configure = null)
    {
        services.AddMigration(key, configure);
        return this;
    }

    public IPartitionBuilder AddPartCleanupSchedule(Action<IPartSettingsBuilder<PartitionCleanupSettings>>? configure = null)
    {
        services.AddPartCleaning(key, configure);
        return this;
    }
}
