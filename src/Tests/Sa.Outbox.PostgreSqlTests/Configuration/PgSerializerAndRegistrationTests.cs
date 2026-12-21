using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Sa.Outbox;
using Sa.Outbox.Delivery;
using Sa.Outbox.PostgreSql;
using Sa.Outbox.PostgreSql.Configuration;
using Sa.Outbox.Serialization;

namespace Sa.Outbox.PostgreSqlTests.Configuration;

/// <summary>
/// Provider-level registration rules: the serializer is keyed by the provider key (a second provider
/// never overwrites it, and one without an explicit serializer follows the container-level one), and
/// duplicate keys fail before any settings are changed.
/// </summary>
public class PgSerializerAndRegistrationTests
{
    /// <summary>Delegates to JSON so the storage behaviour is unchanged; the type is the marker.</summary>
    private sealed class MarkerSerializer(IOutboxMessageSerializer inner) : IOutboxMessageSerializer
    {
        public T? Deserialize<T>(Stream stream) => inner.Deserialize<T>(stream);

        public void Serialize<T>(Stream stream, T value) => inner.Serialize(stream, value);
    }

    [Fact]
    public void Serializer_IsRegisteredPerProviderKey()
    {
        var explicitSerializer = new MarkerSerializer(JsonOutboxMessageSerializer.Instance);
        var services = new ServiceCollection();

        services.AddSaOutboxUsingPostgreSql(
            "pg-a",
            cfg => cfg.WithDataSource().WithMessageSerializer(explicitSerializer));

        services.AddSaOutboxUsingPostgreSql(
            "pg-b",
            cfg => cfg.WithDataSource());

        using ServiceProvider provider = services.BuildServiceProvider();

        Assert.Same(explicitSerializer, provider.GetRequiredKeyedService<IOutboxMessageSerializer>("pg-a"));

        // A provider without its own serializer follows the container-level (core JSON) one.
        Assert.Same(
            JsonOutboxMessageSerializer.Instance,
            provider.GetRequiredKeyedService<IOutboxMessageSerializer>("pg-b"));
    }

    [Fact]
    public void Serializer_OnDefaultKey_IsProviderLocal()
    {
        var serializer = new MarkerSerializer(JsonOutboxMessageSerializer.Instance);
        var services = new ServiceCollection();

        services.AddSaOutboxUsingPostgreSql(cfg => cfg.WithDataSource().WithMessageSerializer(serializer));

        using ServiceProvider provider = services.BuildServiceProvider();

        Assert.Same(
            serializer,
            provider.GetRequiredKeyedService<IOutboxMessageSerializer>(OutboxScope.DefaultKey));

        Assert.Same(JsonOutboxMessageSerializer.Instance, provider.GetRequiredService<IOutboxMessageSerializer>());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void RegistrationOrder_PreservesDefaultOptionsAndIsolatesSerializers(bool defaultFirst)
    {
        var services = new ServiceCollection();
        var serializer = new MarkerSerializer(JsonOutboxMessageSerializer.Instance);
        void AddDefault() => services.AddSaOutboxUsingPostgreSql(pg => pg.WithMessageSerializer(serializer));

        if (defaultFirst) AddDefault();
        services.AddSaOutboxUsingPostgreSql("named", pg => pg.WithSchema("other"));
        if (!defaultFirst) AddDefault();

        using var provider = services.BuildServiceProvider();
        Assert.Same(provider.GetRequiredKeyedService<IDeliveryGroupOptionsProvider>(OutboxScope.DefaultKey),
            provider.GetRequiredService<IDeliveryGroupOptionsProvider>());
        Assert.NotSame(provider.GetRequiredKeyedService<IDeliveryGroupOptionsProvider>("named"),
            provider.GetRequiredService<IDeliveryGroupOptionsProvider>());
        Assert.Same(serializer, provider.GetRequiredKeyedService<IOutboxMessageSerializer>(OutboxScope.DefaultKey));
        Assert.Same(JsonOutboxMessageSerializer.Instance, provider.GetRequiredKeyedService<IOutboxMessageSerializer>("named"));
    }

    [Theory]
    [InlineData("outbox")]
    [InlineData("named")]
    public void DuplicateRegistration_ThrowsBeforeMutatingServices(string key)
    {
        var services = new ServiceCollection();
        services.AddSaOutboxUsingPostgreSql(key, pg => pg.WithSchema("one"));
        var before = services.ToArray();
        services.AddSaOutboxUsingPostgreSql(key, pg => pg.WithEnabled(false));
        Assert.Throws<InvalidOperationException>(() =>
            services.AddSaOutboxUsingPostgreSql(key, pg => pg.WithSchema("two")));
        Assert.Equal(before, services.ToArray());
    }

    [Fact]
    public void Configure_AppendsSettingsAndCanEnablePolling()
    {
        var services = new ServiceCollection();
        services.AddSingleton(typeof(ILogger<>), typeof(NullLogger<>));
        Assert.Throws<InvalidOperationException>(() =>
            services.ConfigureSaOutboxPostgreSql((_, _) => { }, scopeKey: "missing"));

        services.AddSaOutboxUsingPostgreSql("orders", pg => pg
            .WithConnectionString("Host=localhost;Database=orders")
            .WithSchema("initial")
            .WithTablePrefix("events"));
        services.ConfigureSaOutboxPostgreSql((_, settings) =>
        {
            Assert.Equal("initial", settings.TableSettings.DatabaseSchemaName);
            settings.TableSettings.WithSchema("final");
        }, (_, polling) => polling.WithPerTenantParallelism(2), "orders");

        using var provider = services.BuildServiceProvider();
        var tables = provider.GetRequiredKeyedService<PgOutboxTableSettings>("orders");
        Assert.Equal("final", tables.DatabaseSchemaName);
        Assert.Equal("events", tables.TaskQueue.TableName);
        Assert.Equal("events" + PgOutboxTableSettings.MessageTable.Suffix, tables.Message.TableName);
        Assert.Equal(2, provider.GetRequiredKeyedService<PgPollingSettings>("orders").PerTenantMaxDegreeOfParallelism);
    }
}
