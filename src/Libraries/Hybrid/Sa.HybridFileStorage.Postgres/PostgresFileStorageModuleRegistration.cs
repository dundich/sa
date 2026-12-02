using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Sa.Partitional.PostgreSql;

namespace Sa.HybridFileStorage.Postgres;

/// <summary>
/// Registers the partitional module, migration schedule and cleanup schedule of one keyed storage.
/// </summary>
/// <remarks>
/// Extracted from <see cref="PostgresFileStorageRegistrar"/> so the DDL/retention wiring stays next
/// to the partitional rules instead of the storage descriptors.
/// </remarks>
internal static class PostgresFileStorageModuleRegistration
{
    public static IPartConfiguration Register(
        IServiceCollection services,
        string key,
        string moduleKey,
        Func<IServiceProvider, PostgresFileStorageOptions> readOptions)
    {
        // TimeProvider (singleton, shared)
        services.TryAddSingleton(TimeProvider.System);

        // Resolve the schema once per registration, so the DDL and the storage cannot disagree.
        PostgresFileStorageSchema.Register(services, key, moduleKey, sp => readOptions(sp).SchemaName);

        // The keyed partitional module: one table declaration, one migration schedule and one
        // cleanup schedule — the storage's own retention. The data source is the module's named
        // one when the chain configures it (AddDataSource), the shared default one otherwise.
        IPartConfiguration partConfig = services.AddSaPartitional(moduleKey, (sp, partBuilder) =>
        {
            PostgresFileStorageOptions options = readOptions(sp);
            string schema = sp.GetRequiredKeyedService<PostgresFileStorageSchema>(key).Value;

            partBuilder.AddSchema(schema, schemaBuilder =>
            {
                schemaBuilder.AddTable(options.TableName, PostgresFileStorageTable.Columns)
                    // `basket` is a list level even though it is constant per registration. The
                    // library derives the primary key from the declared columns —
                    // (id, tenant_id, basket, created_at) — and the upsert's ON CONFLICT target
                    // names those four. Dropping the level would change the key to
                    // (id, tenant_id, created_at), and PostgreSQL does not infer a narrower conflict
                    // target from an existing wider primary key ("there is no unique or exclusion
                    // constraint matching the ON CONFLICT specification", verified on PG 15), so
                    // every table created before such a change would start rejecting writes. The
                    // level costs one relation per tenant and stays until there is a migration.
                    .PartByList("tenant_id", "basket")
                    .PartByRange(PgPartBy.FromRange(options.PartByRange), PostgresFileStorageTable.PartByRangeFieldName);
            });
        });

        // Migration: pre-create this storage's upcoming partitions.
        partConfig.AddPartMigrationSchedule(b => b.Configure((sp, opts) =>
        {
            opts.AsBackgroundJob = true;
            opts.ForwardDays = readOptions(sp).MigrationScheduleForwardDays;
        }))
        // Cleanup: drop this storage's old partitions after its own retention.
        .AddPartCleanupSchedule(b => b.Configure((sp, opts) =>
        {
            opts.AsBackgroundJob = true;
            opts.DropPartsAfterRetention = TimeSpan.FromDays(readOptions(sp).ExpireDays);
        }));

        return partConfig;
    }
}
