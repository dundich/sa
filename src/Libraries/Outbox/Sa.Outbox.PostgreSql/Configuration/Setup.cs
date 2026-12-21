using Microsoft.Extensions.DependencyInjection;

namespace Sa.Outbox.PostgreSql.Configuration;

internal static class Setup
{
    /// <summary>
    /// Builds the configurator and records the built-in layers plus the user callback, without
    /// writing anything to DI: the caller decides whether the provider is enabled and then calls
    /// <see cref="PgOutboxConfiguration.Commit"/>.
    /// </summary>
    public static PgOutboxConfiguration CreatePgOutboxConfiguration(
        this IServiceCollection services,
        string providerKey,
        Action<IPgOutboxConfiguration>? configure = null)
    {
        var configuration = new PgOutboxConfiguration(services, providerKey);

        configuration.WithOutboxSettings();
        configuration.WithDataSource();

        configure?.Invoke(configuration);

        return configuration;
    }
}
