namespace Sa.Outbox.PostgreSql.Configuration;

/// <summary>Common connection and table settings for a PostgreSQL outbox.</summary>
public static class PgOutboxConfigurationExtensions
{
    /// <summary>Set metric switches for this provider.</summary>
    public static IPgOutboxConfiguration WithMetrics(this IPgOutboxConfiguration configuration, Action<PgOutboxMetrics> configure)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        ArgumentNullException.ThrowIfNull(configure);
        return configuration.WithOutboxSettings((_, settings) =>
        {
            configure(settings.Metrics);
            settings.Metrics.Validate();
        });
    }

    /// <summary>Apply a preset before any explicit overrides.</summary>
    public static IPgOutboxConfiguration WithMetrics(this IPgOutboxConfiguration configuration, MetricsProfile profile,
        Action<PgOutboxMetrics>? configure = null)
        => configuration.WithMetrics(m =>
        {
            m.Apply(profile);
            configure?.Invoke(m);
        });

    /// <summary>Configure periods, future leaves and retirement separately for each table.</summary>
    public static IPgOutboxConfiguration WithPartitions(this IPgOutboxConfiguration configuration, Action<PgOutboxPartitions> configure)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        ArgumentNullException.ThrowIfNull(configure);
        return configuration.WithOutboxSettings((_, settings) =>
        {
            configure(settings.Partitions);
            settings.Partitions.Validate();
        });
    }

    /// <summary>Configures the provider's PostgreSQL connection string.</summary>
    public static IPgOutboxConfiguration WithConnectionString(
        this IPgOutboxConfiguration configuration, string connectionString)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);
        return configuration.WithDataSource(ds => ds.Options(options =>
            options.Configure(o => o.ConnectionString = connectionString)));
    }

    /// <summary>Sets the schema for all outbox tables, overriding the connection search path.</summary>
    public static IPgOutboxConfiguration WithSchema(
        this IPgOutboxConfiguration configuration, string schemaName)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        ArgumentException.ThrowIfNullOrWhiteSpace(schemaName);
        return configuration.WithOutboxSettings((_, settings) => settings.TableSettings.WithSchema(schemaName));
    }

    /// <summary>Sets the task table name and derives the remaining table names with their standard suffixes.</summary>
    public static IPgOutboxConfiguration WithTablePrefix(
        this IPgOutboxConfiguration configuration, string prefix)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        ArgumentException.ThrowIfNullOrWhiteSpace(prefix);
        return configuration.WithOutboxSettings((_, settings) => settings.TableSettings.UseBaseTableName(prefix));
    }
}
