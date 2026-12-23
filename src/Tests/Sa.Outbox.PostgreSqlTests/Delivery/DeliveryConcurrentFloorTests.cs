using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Sa.Data.PostgreSql.Fixture;
using Sa.Outbox;
using Sa.Outbox.PlugServices;
using Sa.Outbox.PostgreSql.Configuration;

namespace Sa.Outbox.PostgreSqlTests.Delivery;

public sealed class DeliveryConcurrentFloorTests(PgDataSourceFixture fixture) : IClassFixture<PgDataSourceFixture>
{
    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task FirstPoll_CannotAdvancePastUncommittedMessageInOwnPart(bool byId, bool otherQualifies)
    {
        var ct = TestContext.Current.CancellationToken;
        const string group = "orders";
        DateTimeOffset now = new(2026, 5, 6, 12, 0, 0, TimeSpan.Zero);
        var floor = now.AddMinutes(-5);
        var schema = $"concurrent_floor_{(byId ? "id" : "date")}_{(otherQualifies ? "min" : "max")}";
        await using var provider = TestOutboxHost.Build(fixture.ConnectionString, schema, new FixedTimeProvider(now));
        var settings = provider.GetRequiredService<PgOutboxSettings>().ConsumeSettings;
        if (byId)
            settings.WithMinOffset(group, Guid.CreateVersion7(floor));
        else
            settings.WithMinOffset(group, floor);

        var writer = provider.GetRequiredService<IOutboxBulkWriter>();
        var manager = provider.GetRequiredService<IOutboxDeliveryManager>();
        var buffer = new IOutboxContextOperations<TestMessage>[1];
        var filter = TestOutboxHost.Filter(group, "before", now, part: "orders");
        await using var connection = new NpgsqlConnection(fixture.ConnectionString);
        await connection.OpenAsync(ct);

        // Commit the shared type registration and create the second partition before
        // opening the transaction. This seed is below both floors and precedes both writes.
        await Publish("audit", now.AddMinutes(-11), null);

        await using var tx = await connection.BeginTransactionAsync(ct);
        await Publish("orders", now.AddMinutes(-1), tx);
        await Publish("audit", otherQualifies ? now.AddMinutes(-2) : now.AddMinutes(-10), null);
        Assert.Equal(0, await manager.RentDelivery<TestMessage>(buffer, TimeSpan.FromSeconds(30), filter, ct));
        await tx.CommitAsync(ct);

        Assert.Equal(1, await manager.RentDelivery<TestMessage>(buffer, TimeSpan.FromSeconds(30),
            filter with { TransactId = "after" }, ct));
        Assert.Equal("orders", buffer[0].PayloadId);

        async Task Publish(string part, DateTimeOffset timestamp, NpgsqlTransaction? transaction)
        {
            OutboxMessageBatchItem<TestMessage>[] messages =
                [new(part, new TestMessage { PayloadId = part, TenantId = 1 })];
            var batch = new OutboxMessageBatch<TestMessage>(messages, new OutboxPartInfo(1, part, timestamp));
            Assert.Equal(1UL, await writer.InsertBulk(batch, transaction, ct));
        }
    }
}
