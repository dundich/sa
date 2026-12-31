using Microsoft.Extensions.DependencyInjection;
using Sa.Data.PostgreSql;
using Sa.Data.PostgreSql.Fixture;
using Sa.Outbox.Delivery;
using Sa.Outbox.PlugServices;
using Sa.Outbox.PostgreSql;
using Sa.Outbox.PostgreSql.Configuration;
using Sa.Outbox.PostgreSql.Publication;
using Sa.Outbox.Publication;

namespace Sa.Outbox.PostgreSqlTests;

public sealed class RouteValidationTests(PgDataSourceFixture fixture) : IClassFixture<PgDataSourceFixture>
{
    private static CancellationToken TestToken => TestContext.Current.CancellationToken;

    private static class Sales
    {
        internal sealed record Changed(int Id);
    }

    private static class Warehouse
    {
        internal sealed record Changed(int Id);
    }

    [Theory]
    [InlineData(false, "events")]
    [InlineData(true, "events")]
    [InlineData(false, "stock")]
    [InlineData(true, "stock")]
    public async Task PublishChecksTheConsumerTypeBeforeWriting(bool transactional, string part)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSaOutboxUsingPostgreSql(pg => pg.WithConnectionString(fixture.ConnectionString)
            .WithSchema("publish_routes").WithMessageSerializer(_ => OutboxMessageSerializer.Instance),
            b => b.WithMetadata((_, m) =>
            {
                m.AddMetadata<Sales.Changed>("events");
                m.AddMetadata<Warehouse.Changed>(part);
            }).WithDeliveries(d => d.AddReader<Sales.Changed>("sales")));
        await using var provider = services.BuildServiceProvider();
        var publisher = provider.GetRequiredService<IOutboxMessagePublisher>();
        await using var connection = await fixture.DataSource.OpenDbConnectionAsync(TestToken);
        await using var transaction = transactional ? await connection.BeginTransactionAsync(TestToken) : null;
        var options = transaction is null ? default : PgOutboxPublishOptions.InTransaction(transaction);
        var message = new Warehouse.Changed(1);
        if (part == "events")
        {
            var error = await Assert.ThrowsAsync<ArgumentException>(async () =>
                await publisher.PublishAsync(message, 1, options, TestToken));
            Assert.Contains("events/Changed", error.Message, StringComparison.Ordinal);
            var result = Assert.Single(await publisher.PublishBatchDetailedAsync([message], 1, options, TestToken));
            Assert.Equal(OutboxPublishStatus.Rejected, result.Status);
            Assert.IsType<ArgumentException>(result.Error);
            // A rejected route must leave the caller's transaction usable.
            Assert.Equal(1UL, await publisher.PublishAsync(new Sales.Changed(2), 1, options, TestToken));
        }
        else
        {
            Assert.Equal(1UL, await publisher.PublishAsync(message, 1, options, TestToken));
        }
        if (transaction is not null) await transaction.RollbackAsync(TestToken);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task MismatchedRentalCannotAdvanceARegisteredGroup(int parallelism)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSaOutboxUsingPostgreSql(pg => pg.WithConnectionString(fixture.ConnectionString)
            .WithSchema(parallelism == 1 ? "sequential_routes" : "parallel_routes")
            .WithMessageSerializer(_ => OutboxMessageSerializer.Instance),
            b => b.WithTenants((_, tenants) => tenants.WithTenantIds(1))
                .WithDeliveries(d => d.AddConsumer<Sales.Changed>("sales").Run(static (_, _) => default)));
        await using var provider = services.BuildServiceProvider();
        var publisher = provider.GetRequiredService<IOutboxMessagePublisher>();
        await publisher.PublishAsync(new Sales.Changed(1), 1, cancellationToken: TestToken);
        await publisher.PublishAsync("later", 1, cancellationToken: TestToken);

        var delivery = provider.GetRequiredService<IOutboxDeliveryManager>();
        var filter = TestOutboxHost.Filter("sales", "test", DateTimeOffset.UtcNow, part: "root") with
        {
            PayloadType = nameof(Sales.Changed)
        };
        var buffer = new IOutboxContextOperations<Sales.Changed>[1];
        var duration = TimeSpan.FromMinutes(1);
        await Assert.ThrowsAsync<ArgumentException>(() =>
            delivery.RentDelivery<Sales.Changed>(buffer, duration, filter with { Part = "other" }, TestToken));
        await Assert.ThrowsAsync<ArgumentException>(() =>
            delivery.RentDelivery<Sales.Changed>(buffer, duration, filter with { PayloadType = "String" }, TestToken));
        await Assert.ThrowsAsync<ArgumentException>(() =>
            delivery.RentDelivery<Warehouse.Changed>(new IOutboxContextOperations<Warehouse.Changed>[1], duration, filter, TestToken));

        var processor = provider.GetRequiredService<IDeliveryProcessor>();
        var groups = provider.GetRequiredService<IOutboxConsumerManager>();
        var settings = TestValue.Required(groups.GetSettings("sales")) with { PerTenantMaxDegreeOfParallelism = parallelism };
        await Assert.ThrowsAsync<ArgumentException>(() => processor.ProcessMessages<string>(settings, TestToken));
        var cursors = provider.GetRequiredKeyedService<IOutboxCursorManager>(OutboxScope.DefaultKey);
        Assert.Null(await cursors.GetAsync(1, "sales", TestToken));
        var tables = provider.GetRequiredService<PgOutboxTableSettings>();
        Assert.Equal(0L, await fixture.DataSource.ExecuteReaderFirstAsync<long>(
            $"SELECT count(*) FROM {tables.GetQualifiedTaskTableName()}", [], TestToken));

        Assert.Equal(1L, await processor.ProcessMessages<Sales.Changed>(settings, TestToken));
    }
}
