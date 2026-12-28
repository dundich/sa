using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Sa.Data.PostgreSql.Fixture;
using Sa.Outbox;
using Sa.Outbox.PlugServices;
using Sa.Outbox.PostgreSql.Commands;
using Sa.Outbox.PostgreSql.Configuration;

namespace Sa.Outbox.PostgreSqlTests.Delivery;

public sealed class DeliveryConcurrentFloorTests(PgDataSourceFixture fixture) : IClassFixture<PgDataSourceFixture>
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FirstPoll_CannotAdvancePastUncommittedMessageInOwnPart(bool otherQualifies)
    {
        var ct = TestContext.Current.CancellationToken;
        const string group = "orders";
        DateTimeOffset now = new(2026, 5, 6, 12, 0, 0, TimeSpan.Zero);
        var floor = now.AddMinutes(-5);
        var schema = $"concurrent_floor_date_{(otherQualifies ? "min" : "max")}";
        await using var provider = TestOutboxHost.Build(fixture.ConnectionString, schema, new FixedTimeProvider(now));
        var settings = provider.GetRequiredService<PgOutboxSettings>().ConsumeSettings;
        settings.WithMinOffset(group, floor);

        var writer = provider.GetRequiredService<IOutboxBulkWriter>();
        var clock = (FixedTimeProvider)provider.GetRequiredService<TimeProvider>();
        var manager = provider.GetRequiredService<IOutboxDeliveryManager>();
        var buffer = new IOutboxContextOperations<TestMessage>[1];
        var filter = TestOutboxHost.Filter(group, "before", now, part: "orders");
        await using var connection = new NpgsqlConnection(fixture.ConnectionString);
        await connection.OpenAsync(ct);

        // Commit the shared type registration and create the second partition before
        // opening the transaction. This seed is below the date floor and precedes both writes.
        await Publish(clock, writer, "audit", now.AddMinutes(-11), null, ct);

        await using var tx = await connection.BeginTransactionAsync(ct);
        await Publish(clock, writer, "orders", now.AddMinutes(-1), tx, ct);
        await Publish(clock, writer, "audit", otherQualifies ? now.AddMinutes(-2) : now.AddMinutes(-10), null, ct);
        Assert.Equal(0, await manager.RentDelivery<TestMessage>(buffer, TimeSpan.FromSeconds(30), filter, ct));
        await tx.CommitAsync(ct);

        Assert.Equal(1, await manager.RentDelivery<TestMessage>(buffer, TimeSpan.FromSeconds(30),
            filter with { TransactId = "after" }, ct));
        Assert.Equal("orders", buffer[0].PayloadId);
        // The audit seed took sequence 1. Both groups must receive the same identity for order 2.
        Guid id = buffer[0].OutboxId;
        Assert.Equal(2, PgMessageIdentity.Sequence(id));
        var second = TestOutboxHost.Filter("another", "again", now, part: "orders");
        Assert.Equal(1, await manager.RentDelivery<TestMessage>(buffer, TimeSpan.FromSeconds(30), second, ct));
        Assert.Equal(id, buffer[0].OutboxId);
    }

    private static async Task Publish(FixedTimeProvider clock, IOutboxBulkWriter writer, string part, DateTimeOffset timestamp,
        NpgsqlTransaction? transaction, CancellationToken ct)
    {
        OutboxMessageBatchItem<TestMessage>[] messages =
            [new(part, new TestMessage { PayloadId = part, TenantId = 1 })];
        var batch = new OutboxMessageBatch<TestMessage>(messages, new OutboxWriteTarget(1, part));
        var original = clock.Now;
        clock.Now = timestamp;
        try
        {
            Assert.Equal(1UL, await writer.InsertBulk(batch, transaction, ct));
        }
        finally
        {
            clock.Now = original;
        }
    }
}
