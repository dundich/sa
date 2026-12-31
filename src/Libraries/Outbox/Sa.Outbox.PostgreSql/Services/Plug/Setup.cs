using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Sa.Data.PostgreSql;
using Sa.Outbox.Partitional;
using Sa.Outbox.PlugServices;
using Sa.Outbox.PostgreSql.Commands;
using Sa.Outbox.PostgreSql.Configuration;
using Sa.Outbox.PostgreSql.Poison;
using Sa.Outbox.PostgreSql.SqlBuilder;
using Sa.Outbox.PostgreSql.Tracking;
using Sa.Outbox.Telemetry;
using Sa.Partitional.PostgreSql;

namespace Sa.Outbox.PostgreSql.Services.Plug;

internal static class Setup
{
    public static IServiceCollection AddOutboxPlugins(this IServiceCollection services, string providerKey)
    {
        // PostgreSQL already persists permanent failures in __error$, so this handler is an
        // additional sink. The NoOp default is unkeyed (the classic override registers it without a
        // key); WithPoisonHandler registers a keyed one per provider, and the delivery manager
        // prefers the keyed registration.
        services.TryAddSingleton<IPgOutboxPoisonHandler, NoOpPgOutboxPoisonHandler>();

        services.TryAddKeyedSingleton<PgOutboxRoutes>(providerKey, (sp, _) => new PgOutboxRoutes(sp, providerKey));

        services.TryAddKeyedSingleton<OutboxMetricPolicy>(providerKey, (sp, _) =>
        {
            var m = sp.GetRequiredKeyedService<PgOutboxSettings>(providerKey).Metrics;
            return new()
            {
                Publication = m.Publication.Enabled,
                Delivery = m.Delivery.Enabled,
                Database = m.Database.Enabled,
                Backlog = m.Backlog.Enabled,
                Tenant = m.Tags.TenantId,
                Provider = m.Tags.Provider,
                Group = m.Tags.ConsumerGroup,
                Operation = m.Tags.Operation,
                Part = m.Tags.Part,
                Outcome = m.Tags.Outcome
            };
        });
        services.TryAddKeyedSingleton<IOutboxSampler>(providerKey, (sp, _) =>
            new PgSampler(sp, providerKey, sp.GetRequiredKeyedService<PgOutboxSettings>(providerKey),
                sp.GetService<TimeProvider>() ?? TimeProvider.System));

        services.TryAddKeyedSingleton<IOutboxLossReader>(providerKey, (sp, _) =>
            new OutboxLossReader(PgDataSourceResolver.Resolve(sp, providerKey), sp.GetRequiredKeyedService<PgOutboxSettings>(providerKey)));

        services.TryAddKeyedSingleton<IOutboxCursorManager>(providerKey, (sp, _) =>
            new OutboxCursorManager(PgDataSourceResolver.Resolve(sp, providerKey),
                sp.GetRequiredKeyedService<PgOutboxSettings>(providerKey),
                Partitional.OutboxRetirementGuard.Routes(sp, providerKey), sp.GetService<TimeProvider>() ?? TimeProvider.System));

        services.TryAddKeyedSingleton<IPgOutboxDatabaseGuard>(providerKey, (sp, _) =>
            new PgOutboxDatabaseGuard(PgDataSourceResolver.Resolve(sp, providerKey)));

        services.TryAddKeyedSingleton<IOutboxProviderHealth>(providerKey, (sp, _) =>
            new PgOutboxHealth(PgDataSourceResolver.Resolve(sp, providerKey)));

        // The backlog gauges' storage source. Optional by design: a provider (or a deployment) that
        // does not want the extra periodic query simply does not resolve it, and the two gauges stay
        // absent rather than reporting a permanent zero.
        services.TryAddKeyedSingleton<IOutboxBacklogProbe>(providerKey, (sp, _) =>
            new PgOutboxBacklogProbe(
                PgDataSourceResolver.Resolve(sp, providerKey),
                sp.GetRequiredKeyedService<SqlOutboxBuilder>(providerKey),
                sp.GetRequiredKeyedService<PgOutboxStorageTablesProbe>(providerKey),
                sp.GetKeyedService<IOutboxPartitionalSupport>(providerKey),
                sp.GetRequiredKeyedService<PgOutboxBacklogSettings>(providerKey),
                sp.GetService<TimeProvider>())
            {
                DetectTenantsFromMessages = UsesBuiltInDetection(sp, providerKey),
                Routes = Partitional.OutboxRetirementGuard.Routes(sp, providerKey)
                    .GroupBy(r => r.Group)
                    .ToDictionary(g => g.Key, g => (g.Select(r => r.Part).ToArray(), g.Select(r => r.Type).ToArray()))
            });

        services.AddSingleton<Microsoft.Extensions.Hosting.IHostedService>(sp =>
            new MissingOriginalWorker(sp, providerKey, sp.GetService<TimeProvider>() ?? TimeProvider.System));

        services.TryAddKeyedSingleton(providerKey, (sp, _) => new PgOutboxSchema(
            sp.GetRequiredKeyedService<IPartitionMigrationService>(providerKey),
            sp.GetRequiredKeyedService<PartitionMigrationSettings>(providerKey)));

        // One-time warm-up before the first delivery cycle (SELECT 1 on the provider's data source).
        services.TryAddKeyedSingleton<IOutboxProviderInitializer>(providerKey, (sp, _) =>
            new PgOutboxInitializer(PgDataSourceResolver.Resolve(sp, providerKey),
                sp.GetRequiredKeyedService<PgOutboxSchema>(providerKey)));

        // Two providers on the same tables would deliver every message twice; the guard compares
        // the layouts at host start. One marker per provider key, one guard for all of them.
        // Unkeyed on purpose: an IEnumerable<T> injection does not see keyed registrations.
        services.AddSingleton(new PgProviderLayout(providerKey));
        services.TryAddEnumerable(
            Microsoft.Extensions.DependencyInjection.ServiceDescriptor
                .Singleton<Microsoft.Extensions.Hosting.IHostedService, PgMultiProviderGuard>());

        // The single provider-registration point: identity, capabilities, the three storage
        // contracts and the startup validation. Publish joins the caller's PgTransaction, tenant
        // detection reads the tenant list, lock renewal is honoured, and Postpone/Retry delays are
        // applied through lock_expires_on.
        services.AddOutboxProvider(
            providerKey,
            new OutboxProviderDescriptor
            {
                Name = "PostgreSql",
                Capabilities = OutboxProviderCapabilities.PublishContext
                | OutboxProviderCapabilities.TenantDetection
                | OutboxProviderCapabilities.LockExtension
                | OutboxProviderCapabilities.Postponement,
                Version = typeof(Setup).Assembly.GetName().Version?.ToString(),
            },
            provider => provider
                .WithBulkWriter(sp => new OutboxBulkWriter(
                    sp.GetRequiredKeyedService<IBulkInsertMsgCommand>(providerKey),
                    sp.GetRequiredKeyedService<IOutboxPartRepository>(providerKey),
                    sp.GetRequiredKeyedService<IPgOutboxDatabaseGuard>(providerKey),
                    sp.GetRequiredKeyedService<PgOutboxSchema>(providerKey),
                    sp.GetRequiredKeyedService<PgOutboxRoutes>(providerKey),
                    sp.GetService<TimeProvider>() ?? TimeProvider.System))
                .WithDeliveryManager(sp => new OutboxDeliveryManager(
                    sp.GetRequiredKeyedService<IStartDeliveryCommand>(providerKey),
                    sp.GetRequiredKeyedService<IErrorDeliveryCommand>(providerKey),
                    sp.GetRequiredKeyedService<IFinishDeliveryCommand>(providerKey),
                    sp.GetRequiredKeyedService<IExtendDeliveryCommand>(providerKey),
                    sp.GetRequiredKeyedService<IOutboxPartRepository>(providerKey),
                    sp.GetRequiredKeyedService<IOutboxTaskLoader>(providerKey),
                    new OutboxDeliveryEnvironment(
                        sp.GetService<TimeProvider>() ?? TimeProvider.System,
                        sp.GetKeyedService<IPgOutboxPoisonHandler>(providerKey)
                            ?? sp.GetRequiredService<IPgOutboxPoisonHandler>(),
                        sp.GetRequiredKeyedService<IFailRentedCommand>(providerKey),
                        sp.GetRequiredKeyedService<PgOutboxSchema>(providerKey),
                        sp.GetRequiredKeyedService<PgOutboxRoutes>(providerKey),
                        OutboxProviderMetrics.Resolve(sp, providerKey) ?? throw new InvalidOperationException("Missing outbox telemetry."),
                        sp.GetService<Microsoft.Extensions.Logging.ILogger<OutboxDeliveryManager>>())))
                .WithTenantDetector(sp => new OutboxTenantDetector(
                    sp.GetRequiredKeyedService<ISelectTenantCommand>(providerKey))));

        return services;
    }

    private static bool UsesBuiltInDetection(IServiceProvider services, string key)
    {
        var settings = services.GetKeyedService<TenantSettings>(key) ?? services.GetService<TenantSettings>();
        return settings?.AutoDetect == true
            && (services.GetService<IOutboxTenantDetector>() ?? services.GetKeyedService<IOutboxTenantDetector>(key))
                is OutboxTenantDetector;
    }
}
