using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Sa.Outbox.Delivery;
using Sa.Outbox.PostgreSql;
using Sa.Outbox.PostgreSql.Configuration;
using Sa.Outbox.Telemetry;

namespace Sa.Outbox.PostgreSqlTests.Configuration;

public sealed class RootSettingsTests
{
    private static ServiceProvider Build(Dictionary<string, string?> values)
    {
        values["ConnectionStrings:orders"] = "Host=localhost;Database=orders;Username=test";
        values["Domain:Orders:ConnectionStringName"] = "orders";
        values["ConnectionStrings:Audit"] = "Host=localhost;Database=audit;Username=test";
        values["Audit:Postgres:Schema"] = "audit";
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder().AddInMemoryCollection(values).Build());
        services.AddSaOutboxUsingPostgreSql("orders", pg => pg.FromConfiguration("Domain:Orders")
            .WithMetrics(m => m.Tags.Part = false), configureOutbox: b => b.WithTenants((_, tenants) => tenants.WithTenantIds(42)));
        services.AddSaOutboxUsingPostgreSql("audit", pg => pg.FromConfiguration("Audit"),
            configureOutbox: b => b.WithTenants((_, tenants) => tenants.WithTenantIds(3)));
        return services.BuildServiceProvider();
    }

    [Fact]
    public void DefaultRootAcceptsTheConventionalDeliveryGroupsSection()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ConnectionStrings:Outbox"] = "Host=localhost;Database=orders;Username=test",
            ["Outbox:Postgres:Schema"] = "orders",
            ["Outbox:DeliveryGroups:shared:MaxBatchSize"] = "50"
        }).Build());
        services.AddSaOutboxUsingPostgreSql("orders", pg => pg.FromConfiguration("Outbox"),
            b => b.WithDeliveries(d => d.AddConsumer<string>("shared").Run(static (_, _) => default)));
        using var provider = services.BuildServiceProvider();

        var settings = provider.GetRequiredKeyedService<PgOutboxSettings>("orders");
        Assert.Equal("orders", settings.TableSettings.DatabaseSchemaName);
        Assert.Equal(50, provider.GetRequiredService<IOutboxConsumerManager>().GetSettings("shared")?.MaxBatchSize);
    }

    [Theory]
    [InlineData("VacuumScaleFactor", "AnalyzeScaleFactor")]
    [InlineData("AnalyzeScaleFactor", "VacuumScaleFactor")]
    public void AutovacuumRequiresBothFactors(string supplied, string missing)
    {
        using var provider = Build(new() { [$"Domain:Orders:Partitions:TaskQueue:{supplied}"] = "0.05" });
        var error = Assert.Throws<InvalidOperationException>(() => provider.GetRequiredKeyedService<PgOutboxSettings>("orders"));
        Assert.Contains(missing, error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void AutovacuumAppliesBothFactorsOnlyToTheConfiguredTable()
    {
        using var provider = Build(new()
        {
            ["Domain:Orders:Partitions:TaskQueue:VacuumScaleFactor"] = "0.05",
            ["Domain:Orders:Partitions:TaskQueue:AnalyzeScaleFactor"] = "0.02"
        });
        var partitions = provider.GetRequiredKeyedService<PgOutboxSettings>("orders").Partitions;
        Assert.Equal((0.05m, 0.02m), partitions.TaskQueue.Vacuum);
        Assert.Null(partitions.Message.Vacuum);
    }

    [Fact]
    public void SeparateProvidersShareOnlySignalNames()
    {
        using var provider = Build(new()
        {
            ["Domain:Orders:Postgres:Schema"] = "orders",
            ["Domain:Orders:Postgres:MaxCachedRetryIds"] = "200",
            ["Domain:Orders:Postgres:Cleanup:MaxBytesPerRun"] = "1234",
            ["Domain:Orders:Postgres:Cleanup:MaxRunDuration"] = "00:00:20",
            ["Domain:Orders:Partitions:Message:Period"] = "Month",
            ["Domain:Orders:Partitions:TaskQueue:TrackLosses"] = "true",
            ["Domain:Orders:Partitions:LostTableName"] = "lost_events",
            ["Domain:Orders:Partitions:Lost:Period"] = "Month",
            ["Domain:Orders:Partitions:Lost:DropAfter"] = "90.00:00:00",
            ["Domain:Orders:Partitions:Message:PreCreate"] = "0",
            ["Domain:Orders:Partitions:Message:DropAfter"] = "30.00:00:00",
            ["Domain:Orders:Partitions:Message:RequireCompletedDeliveries"] = "true",
            ["Domain:Orders:Metrics:Profile"] = "Diagnostics",
            ["Domain:Orders:Metrics:Tags:TenantId"] = "false",
            ["Domain:Orders:Metrics:Tags:Part"] = "true",
            ["Domain:Orders:Metrics:Cursors:IncludeTaskCount"] = "false",
            ["Domain:Orders:Telemetry:SourceName"] = "custom.trace",
            ["Domain:Orders:Telemetry:MeterName"] = "custom.metrics"
        });
        var orders = provider.GetRequiredKeyedService<PgOutboxSettings>("orders");
        var audit = provider.GetRequiredKeyedService<PgOutboxSettings>("audit");
        Assert.Equal(200, orders.ConsumeSettings.MaxCachedRetryIds);
        Assert.Equal(64, audit.ConsumeSettings.MaxCachedRetryIds);
        Assert.True(orders.Partitions.TaskQueue.Losses);
        Assert.False(orders.Partitions.Message.Losses);
        Assert.False(audit.Partitions.UseLost);
        Assert.Equal("lost_events", orders.Partitions.LostTableName);
        Assert.NotNull(orders.Partitions.Lost.Policy);
        Assert.Equal("orders", orders.TableSettings.DatabaseSchemaName);
        Assert.Equal("audit", audit.TableSettings.DatabaseSchemaName);
        Assert.True(orders.Partitions.ProtectMessages);
        Assert.False(audit.Partitions.ProtectMessages);
        Assert.Equal(0, orders.Partitions.Message.Future);
        Assert.Null(audit.Partitions.Message.Policy);
        Assert.Equal(1234, orders.CleanupSettings.MaxBytesPerRun);
        Assert.Equal(TimeSpan.FromSeconds(20), orders.CleanupSettings.MaxRunDuration);
        Assert.Null(audit.CleanupSettings.MaxRunDuration);
        Assert.False(orders.Metrics.IncludeTenantId);
        Assert.False(orders.Metrics.Tags.Part);
        Assert.True(orders.Metrics.Cursors.IncludeMessageCount);
        Assert.False(orders.Metrics.Cursors.IncludeTaskCount);
        Assert.NotSame(provider.GetRequiredKeyedService<IOutboxCursorManager>("orders"),
            provider.GetRequiredKeyedService<IOutboxCursorManager>("audit"));
        var names = provider.GetRequiredKeyedService<Tuple<string, string>>("Sa.Outbox.Telemetry.Names");
        Assert.Equal("custom.trace", names.Item1);
        Assert.Equal("custom.metrics", names.Item2);
    }

    [Fact]
    public void ConflictsAreRejected()
    {
        using var provider = Build(new()
        {
            ["Domain:Orders:Telemetry:SourceName"] = "a",
            ["Audit:Telemetry:SourceName"] = "b",
            ["Domain:Orders:Partitions:Message:DropAfter"] = "01:00:00",
            ["Domain:Orders:Partitions:Message:RequireCompletedDelivery"] = "true"
        });
        Assert.Throws<InvalidOperationException>(() => provider.GetRequiredService<OutboxTelemetry>());
        Assert.Throws<InvalidOperationException>(() => provider.GetRequiredKeyedService<PgOutboxSettings>("orders"));
    }
}
