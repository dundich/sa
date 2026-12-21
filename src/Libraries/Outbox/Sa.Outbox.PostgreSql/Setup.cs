using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Sa.Outbox.Delivery;
using Sa.Outbox.PostgreSql.Commands;
using Sa.Outbox.PostgreSql.Configuration;
using Sa.Outbox.PostgreSql.Interceptors;
using Sa.Outbox.PostgreSql.Partitional;
using Sa.Outbox.PostgreSql.Services;
using Sa.Outbox.PostgreSql.Services.Plug;
using Sa.Outbox.PostgreSql.SqlBuilder;
using Sa.Outbox.PostgreSql.TypeResolve;

namespace Sa.Outbox.PostgreSql;

/// <summary>Registers the PostgreSQL-backed outbox provider.</summary>
public static class Setup
{
    /// <summary>
    /// Registers the PostgreSQL-backed Outbox.
    /// </summary>
    /// <param name="services">The service collection to add outbox services to.</param>
    /// <param name="configure">An optional action to configure the outbox through <see cref="IPgOutboxConfiguration"/>.</param>
    /// <param name="configureOutbox">
    /// An optional action to configure the provider-agnostic Outbox core (<see cref="IOutboxBuilder"/>):
    /// tenants, deliveries, metadata, serializer. Supplying it here is the one-call form and removes
    /// the need to repeat <paramref name="scopeKey"/> in a separate <c>AddSaOutbox</c> call.
    /// </param>
    /// <param name="scopeKey">
    /// The dependency-injection scope of the outbox — the key under which its internal
    /// <c>Sa.Partitional.PostgreSql</c> module and its named <c>Sa.Schedule</c> schedule (migration,
    /// cleanup and delivery jobs) are registered. Use <see cref="OutboxScope.DefaultKey"/> for the default provider.
    /// Pass it once here; the core is registered by this method, so no separate <c>AddSaOutbox</c>
    /// call is needed.
    /// </param>
    /// <returns>The updated <see cref="IServiceCollection"/>.</returns>
    /// <exception cref="InvalidOperationException">The provider key is already registered.</exception>
    /// <exception cref="ArgumentException">Thrown when <paramref name="scopeKey"/> is null, empty,
    /// whitespace, or <see cref="Sa.Schedule.Setup.DefaultName"/>.</exception>
    public static IServiceCollection AddSaOutboxUsingPostgreSql(
        this IServiceCollection services,
        string scopeKey,
        Action<IPgOutboxConfiguration>? configure = null,
        Action<IOutboxBuilder>? configureOutbox = null)
    {
        OutboxScope.EnsureValid(scopeKey);

        PgOutboxConfiguration pg = services.CreatePgOutboxConfiguration(scopeKey, configure);

        // A disabled provider registers nothing: no settings, no keyed data source (whose
        // ValidateOnStart would fail on an empty connection string), no groups, no schedule.
        if (!pg.Enabled) return services;

        if (IsRegistered(services, scopeKey))
        {
            throw new InvalidOperationException(
                $"PostgreSQL outbox '{scopeKey}' is already registered. Use ConfigureSaOutboxPostgreSql to append settings.");
        }

        pg.Commit();

        services
            .AddOutboxSqlBuilder(pg)
            .AddOutboxRepositories(scopeKey)
            .AddOutboxPartitional(scopeKey)
            .AddOutboxCommands(scopeKey)
            .AddOutboxTypeResolver(scopeKey)
            .AddOutboxJobInterceptors(scopeKey)
            ;

        services.AddSaOutbox(configureOutbox, scopeKey);

        // Replace the base no-op delivery-group options provider with the PostgreSQL
        // implementation: it applies the polling defaults and binds a group's settings from the
        // IConfiguration section named by the configurationKey (or the convention) passed to
        // AddDelivery/AddDeliveryScoped. Both IConfiguration and PgPollingSettings are resolved as
        // optional services — absent, the corresponding layer is simply not applied.
        // Keyed per provider: polling defaults and the group section convention are provider-local.
        services.AddKeyedSingleton<IDeliveryGroupOptionsProvider>(
            scopeKey,
            (sp, _) => new PgOutboxDeliveryOptionsProvider(
                sp.GetService<IConfiguration>(),
                sp.GetKeyedService<PgPollingSettings>(scopeKey)));

        if (string.Equals(scopeKey, OutboxScope.DefaultKey, StringComparison.Ordinal))
        {
            // Replace only the core fallback. Leave application registrations intact.
            for (int i = services.Count - 1; i >= 0; i--)
            {
                var descriptor = services[i];
                if (!descriptor.IsKeyedService && descriptor.ServiceType == typeof(IDeliveryGroupOptionsProvider)
                    && descriptor.ImplementationType == typeof(NoopDeliveryGroupOptionsProvider))
                {
                    services.RemoveAt(i);
                }
            }

            services.TryAddSingleton<IDeliveryGroupOptionsProvider>(
                sp => sp.GetRequiredKeyedService<IDeliveryGroupOptionsProvider>(scopeKey));
        }

        return services;
    }

    /// <summary>Registers the default PostgreSQL outbox using the shared data source.</summary>
    public static IServiceCollection AddSaOutboxUsingPostgreSql(this IServiceCollection services)
        => services.AddSaOutboxUsingPostgreSql(OutboxScope.DefaultKey);

    /// <summary>Registers the default PostgreSQL outbox.</summary>
    public static IServiceCollection AddSaOutboxUsingPostgreSql(
        this IServiceCollection services,
        Action<IPgOutboxConfiguration>? configure)
        => services.AddSaOutboxUsingPostgreSql(OutboxScope.DefaultKey, configure);

    /// <summary>Registers the default PostgreSQL outbox and configures the core in one call.</summary>
    public static IServiceCollection AddSaOutboxUsingPostgreSql(
        this IServiceCollection services,
        Action<IPgOutboxConfiguration>? configure,
        Action<IOutboxBuilder>? configureOutbox)
        => services.AddSaOutboxUsingPostgreSql(OutboxScope.DefaultKey, configure, configureOutbox);

    /// <summary>
    /// Appends storage and polling settings to an existing PostgreSQL outbox in registration order.
    /// The original connection, serializer and consumers remain unchanged.
    /// </summary>
    /// <exception cref="InvalidOperationException">No enabled PostgreSQL outbox has this key.</exception>
    public static IServiceCollection ConfigureSaOutboxPostgreSql(
        this IServiceCollection services,
        Action<IServiceProvider, PgOutboxSettings>? configure = null,
        Action<IServiceProvider, PgPollingSettings>? configurePolling = null,
        string scopeKey = OutboxScope.DefaultKey)
    {
        OutboxScope.EnsureValid(scopeKey);
        if (!IsRegistered(services, scopeKey))
            throw new InvalidOperationException($"Register PostgreSQL outbox '{scopeKey}' before configuring it.");
        if (configure is null && configurePolling is null)
            throw new ArgumentException("Supply storage or polling settings.", nameof(configure));

        if (configure is not null)
            services.AddKeyedSingleton(scopeKey, configure);
        if (configurePolling is not null)
        {
            services.AddKeyedSingleton(scopeKey, configurePolling);
            new PgOutboxConfiguration(services, scopeKey).RegisterPollingSettings();
        }

        return services;
    }

    private static bool IsRegistered(IServiceCollection services, string scopeKey)
        => services.Any(d => !d.IsKeyedService && d.ImplementationInstance is PgProviderLayout layout
            && string.Equals(layout.ProviderKey, scopeKey, StringComparison.Ordinal));
}
