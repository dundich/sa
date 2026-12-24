using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Sa.Data.PostgreSql.Fixture;
using Sa.Outbox;
using Sa.Outbox.PlugServices;
using Sa.Outbox.PostgreSql.Configuration;
using Sa.Outbox.PostgreSql.SqlBuilder;

namespace Sa.Outbox.PostgreSqlTests.Delivery;

public sealed class DeliveryConcurrentFloorTests(PgDataSourceFixture fixture) : IClassFixture<PgDataSourceFixture>
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task LegacyTranslation_SeesEarlierUncommittedPublication(bool otherQualifies)
    {
        var ct = TestContext.Current.CancellationToken;
        const string group = "orders";
        DateTimeOffset now = new(2026, 5, 6, 12, 0, 0, TimeSpan.Zero);
        string schema = otherQualifies ? "legacy_concurrent_min" : "legacy_concurrent_max";
        await using var provider = TestOutboxHost.Build(fixture.ConnectionString, schema, new FixedTimeProvider(now));
        var sql = provider.GetRequiredKeyedService<SqlOutboxBuilder>(OutboxScope.DefaultKey);
        var writer = provider.GetRequiredService<IOutboxBulkWriter>();
        var clock = (FixedTimeProvider)provider.GetRequiredService<TimeProvider>();
        await Publish(clock, writer, "audit", now.AddMinutes(-11), null, ct);
        await using var migration = new NpgsqlConnection(fixture.ConnectionString);
        await migration.OpenAsync(ct);
        await using var create = new NpgsqlCommand(sql.SqlCreateOffsetTable, migration);
        await create.ExecuteNonQueryAsync(ct);
        var fields = sql.TableSettings.Offset.Fields;
        await using var seed = new NpgsqlCommand($"""
            INSERT INTO {sql.TableSettings.GetQualifiedOffsetTableName()}
                ({fields.ConsumerGroup}, {fields.TenantId}, {fields.GroupOffset})
            VALUES ('orders', 1, @legacy)
            """, migration);
        seed.Parameters.AddWithValue("legacy", Guid.CreateVersion7(now.AddMinutes(-5)));
        await seed.ExecuteNonQueryAsync(ct);

        await using var connection = new NpgsqlConnection(fixture.ConnectionString);
        await connection.OpenAsync(ct);
        await using var tx = await connection.BeginTransactionAsync(ct);
        await Publish(clock, writer, "orders", now.AddMinutes(-1), tx, ct);
        await Publish(clock, writer, "audit", otherQualifies ? now.AddMinutes(-2) : now.AddMinutes(-10), null, ct);

        await using var translate = new NpgsqlCommand(sql.SqlTranslateLegacyCursors, migration);
        var running = translate.ExecuteNonQueryAsync(ct);
        // Wait until PostgreSQL has either read the old snapshot or blocked on the publisher.
        await using var blocked = new NpgsqlCommand(
            "SELECT pg_backend_pid() = ANY(pg_blocking_pids(@migration))", connection, tx);
        blocked.Parameters.AddWithValue("migration", migration.ProcessID);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        while (!running.IsCompleted && !Equals(true, await blocked.ExecuteScalarAsync(timeout.Token)))
            await Task.Delay(10, timeout.Token);
        await tx.CommitAsync(ct);
        await running;

        // Once translated, migrations must not take the table lock again.
        await using var repeat = await migration.BeginTransactionAsync(ct);
        translate.Transaction = repeat;
        await translate.ExecuteNonQueryAsync(ct);
        await using var locks = new NpgsqlCommand("""
            SELECT EXISTS (SELECT 1 FROM pg_locks
                WHERE pid = pg_backend_pid() AND relation = @table::regclass AND mode = 'ShareLock')
            """, migration, repeat);
        locks.Parameters.AddWithValue("table", sql.TableSettings.GetQualifiedMsgTableName());
        Assert.False(Assert.IsType<bool>(await locks.ExecuteScalarAsync(ct)));
        await repeat.CommitAsync(ct);

        var buffer = new IOutboxContextOperations<TestMessage>[1];
        var manager = provider.GetRequiredService<IOutboxDeliveryManager>();
        var filter = TestOutboxHost.Filter(group, "after", now, part: "orders");
        Assert.Equal(1, await manager.RentDelivery<TestMessage>(buffer, TimeSpan.FromSeconds(30), filter, ct));
        Assert.Equal("orders", buffer[0].PayloadId);
    }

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
