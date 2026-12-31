using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Sa.Outbox.Telemetry;

namespace Sa.Outbox.PostgreSql.Configuration;

internal static class PgOutboxRoot
{
    internal static string Connection(IConfiguration config, string path)
    {
        var section = config.GetRequiredSection(path);
        string name = section["ConnectionStringName"] ?? section.Key;
        string? value = config.GetConnectionString(name);
        if (string.IsNullOrWhiteSpace(value)) throw new InvalidOperationException($"Connection string for {path} is missing.");
        return value;
    }

    internal static void Register(IServiceCollection services, string path)
    {
        services.AddSaOutboxProviderTelemetry(sp =>
        {
            var section = sp.GetRequiredService<IConfiguration>().GetRequiredSection(path).GetSection("Telemetry");
            if (!section.Exists()) return null;
            OutboxTelemetryOptions options = new();
            section.Bind(options, static b => b.ErrorOnUnknownConfiguration = true);
            return options;
        });
    }

    internal static void Apply(IConfigurationSection root, PgOutboxSettings settings)
    {
        // The core binds DeliveryGroups separately under the conventional Outbox root.
        CheckKeys(root, "ConnectionStringName", "Postgres", "Metrics", "Partitions", "Telemetry", "DeliveryGroups");
        var postgres = root.GetSection("Postgres");
        CheckKeys(postgres, "Schema", "UseDefaultPartition", "MaxCachedRetryIds", "Tables", "Migration", "Cleanup");
        var cleanup = postgres.GetSection("Cleanup");
        CheckKeys(cleanup, "ExecutionInterval", "AsBackgroundJob", "MaxPartitionsPerRun", "MaxBytesPerRun", "MaxRunDuration");
        PgOutboxOptions options = new();
        postgres.Bind(options);
        options.ApplyTo(settings);
        cleanup.Bind(settings.CleanupSettings);
        var metrics = root.GetSection("Metrics");
        if (metrics.GetValue<MetricsProfile?>("Profile") is { } profile) settings.Metrics.Apply(profile);
        metrics.Bind(settings.Metrics);
        var partitions = root.GetSection("Partitions");
        CheckKeys(partitions, "Message", "TaskQueue", "Delivery", "Error", "Lost", "LostTableName");
        if (partitions["LostTableName"] is { } name) settings.Partitions.LostTableName = name;
        Configure(partitions.GetSection("Lost"), settings.Partitions.Lost);
        Configure(partitions.GetSection("Message"), settings.Partitions.Message);
        Configure(partitions.GetSection("TaskQueue"), settings.Partitions.TaskQueue);
        Configure(partitions.GetSection("Delivery"), settings.Partitions.Delivery);
        Configure(partitions.GetSection("Error"), settings.Partitions.Error);
    }

    private static void Configure(IConfigurationSection section, PgOutboxPartition table)
    {
        CheckKeys(section, "TrackLosses", "Period", "PreCreate", "DropAfter", "ArchiveAfter", "ToSchema",
            "RequireCompletedDeliveries", "RequireCompletedTasks", "FillFactor", "VacuumScaleFactor", "AnalyzeScaleFactor");
        if (section.GetValue<bool?>("TrackLosses") is { } tracking) table.TrackLosses(tracking);
        if (section["Period"] is { } period) SetPeriod(table, period);
        if (section.GetValue<int?>("PreCreate") is { } n) table.PreCreate(n);
        if (section.GetValue<int?>("FillFactor") is { } fill) table.WithFillFactor(fill);
        var vacuum = section.GetValue<decimal?>("VacuumScaleFactor");
        var analyze = section.GetValue<decimal?>("AnalyzeScaleFactor");
        if (vacuum.HasValue || analyze.HasValue)
        {
            table.WithAutovacuum(
                vacuum ?? throw new InvalidOperationException($"Missing VacuumScaleFactor at {section.Path}."),
                analyze ?? throw new InvalidOperationException($"Missing AnalyzeScaleFactor at {section.Path}."));
        }
        if (section.GetValue<TimeSpan?>("DropAfter") is { } drop) table.DropAfter(drop);
        if (section.GetValue<TimeSpan?>("ArchiveAfter") is { } age) table.ArchiveAfter(age);
        if (section["ToSchema"] is { } schema) table.ToSchema(schema);
        if (section.GetValue<bool?>("RequireCompletedDeliveries") is { } deliveries) table.CheckDeliveries = deliveries;
        if (section.GetValue<bool?>("RequireCompletedTasks") is { } tasks) table.CheckTasks = tasks;
        table.Validate();
    }

    private static void SetPeriod(PgOutboxPartition table, string period)
    {
        _ = period.ToUpperInvariant() switch
        {
            "DAY" => table.ByDay(),
            "MONTH" => table.ByMonth(),
            "YEAR" => table.ByYear(),
            _ => throw new InvalidOperationException("Partition period must be Day, Month or Year.")
        };
    }

    private static void CheckKeys(IConfigurationSection section, params string[] allowed)
    {
        foreach (var child in section.GetChildren())
        {
            if (!allowed.Contains(child.Key, StringComparer.OrdinalIgnoreCase))
                throw new InvalidOperationException($"Unknown Outbox option at {child.Path}.");
        }
    }
}
