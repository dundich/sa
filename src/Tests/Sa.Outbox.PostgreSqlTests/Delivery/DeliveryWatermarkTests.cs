using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Sa.Data.PostgreSql.Fixture;
using Sa.Outbox.Delivery;
using Sa.Outbox.PlugServices;
using Sa.Outbox.PostgreSql.Configuration;

namespace Sa.Outbox.PostgreSqlTests.Delivery;

public sealed class DeliveryWatermarkTests(PgDataSourceFixture fixture) : IClassFixture<PgDataSourceFixture>
{
    private static CancellationToken TestToken => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task OverlappingCopies_OnlyExposeTheSafePrefix(bool rollback, bool reverse)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(45));
        var ct = timeout.Token;
        var now = DateTimeOffset.UtcNow;
        string schema = $"watermark_{(rollback ? 1 : 0)}_{(reverse ? 1 : 0)}";
        await using var provider = TestOutboxHost.Build(fixture.ConnectionString, schema, new FixedTimeProvider(now));
        var delivery = provider.GetRequiredService<IOutboxDeliveryManager>();
        var writer = provider.GetRequiredService<IOutboxBulkWriter>();
        provider.GetRequiredService<PgOutboxSettings>().ConsumeSettings.WithMinOffset("fresh", now.AddMinutes(-1));
        await using var gate = new NpgsqlConnection(fixture.ConnectionString);
        await gate.OpenAsync(ct);

        async Task Publish(string id)
        {
            OutboxMessageBatchItem<TestMessage>[] items = [new(id, new TestMessage { PayloadId = id, TenantId = 1 })];
            var batch = new OutboxMessageBatch<TestMessage>(items, new OutboxWriteTarget(1, "part"));
            Assert.Equal(1UL, await writer.InsertBulk(batch, null, ct));
        }

        async Task Execute(string sql)
        {
            await using var command = new NpgsqlCommand(sql, gate);
            await command.ExecuteNonQueryAsync(ct);
        }

        async Task WaitForWriter(int key)
        {
            await using var command = new NpgsqlCommand($"""
                SELECT EXISTS (SELECT FROM pg_locks WHERE locktype = 'advisory'
                    AND objsubid = 1 AND objid = {key} AND NOT granted
                    AND database = (SELECT oid FROM pg_database WHERE datname = current_database()))
                """, gate);
            while (!true.Equals(await command.ExecuteScalarAsync(ct)))
                await Task.Delay(10, ct);
        }

        int poll = 0;
        async Task Read(string group, params string[] expected)
        {
            var filter = TestOutboxHost.Filter(group, $"read{poll++}", now);
            var buffer = new IOutboxContextOperations<TestMessage>[8];
            int count = await delivery.RentDelivery<TestMessage>(buffer, TimeSpan.FromMinutes(2), filter, ct);
            Assert.Equal(expected, buffer.Take(count).Select(m => m.PayloadId));
            if (count == 0) return;
            foreach (var item in buffer.Take(count)) item.Ok();
            Assert.Equal(count, await delivery.ReturnDelivery<TestMessage>(buffer.AsMemory(0, count), filter, ct));
        }

        await Publish("seed");
        await Read("ready", "seed");
        await Execute($"""
            DELETE FROM {schema}.outbox__msg$ WHERE msg_payload_id = 'seed';
            SELECT setval(pg_get_serial_sequence('{schema}.outbox__msg$', 'msg_seq'), 4294967294, true);
            CREATE FUNCTION {schema}.pause_writer() RETURNS trigger LANGUAGE plpgsql AS $$
            BEGIN
                IF NEW.msg_payload_id = 'early' THEN
                    PERFORM pg_advisory_xact_lock(901::bigint);
                    {(rollback ? "RAISE EXCEPTION 'injected rollback';" : "")}
                ELSIF NEW.msg_payload_id = 'middle' THEN
                    PERFORM pg_advisory_xact_lock(902::bigint);
                END IF;
                RETURN NEW;
            END $$;
            CREATE TRIGGER pause_writer BEFORE INSERT ON {schema}.outbox__msg$
                FOR EACH ROW EXECUTE FUNCTION {schema}.pause_writer();
            SELECT pg_advisory_lock(901::bigint), pg_advisory_lock(902::bigint);
            """);

        // A fresh group without a ready prefix must not cache the first visible late sequence.
        if (!reverse) await Publish("prefix");
        var early = Publish("early");
        await WaitForWriter(901);
        await Publish("between");
        var middle = Publish("middle");
        await WaitForWriter(902);
        await Publish("late");
        await Read("fresh", reverse ? [] : ["prefix"]);
        await Read("fresh");

        if (reverse)
        {
            await Execute("SELECT pg_advisory_unlock(902::bigint)");
            await middle;
            await Read("fresh");
        }

        await Execute("SELECT pg_advisory_unlock(901::bigint)");
        if (rollback)
        {
            var error = await Assert.ThrowsAsync<PostgresException>(() => early);
            Assert.Equal("injected rollback", error.MessageText);
        }
        else
        {
            await early;
        }

        string[] first = rollback ? ["between"] : ["early", "between"];
        if (reverse)
        {
            await Read("fresh", [.. first, "middle", "late"]);
        }
        else
        {
            await Read("fresh", first);
            await Execute("SELECT pg_advisory_unlock(902::bigint)");
            await middle;
            await Read("fresh", "middle", "late");
        }
        await Read("fresh");
    }

    [Fact]
    public async Task CachedSequence_RefusesToAdvanceCursor()
    {
        const string schema = "unsafe_sequence";
        var now = DateTimeOffset.UtcNow;
        await using var provider = TestOutboxHost.Build(fixture.ConnectionString, schema, new FixedTimeProvider(now));
        await TestOutboxHost.PublishAsync<TestMessage>(provider, [new() { PayloadId = "pending" }],
            m => m.PayloadId, 1, "part", now, TestToken);
        await using var connection = new NpgsqlConnection(fixture.ConnectionString);
        await connection.OpenAsync(TestToken);
        await using var command = new NpgsqlCommand($"""
            DO $$ BEGIN EXECUTE 'ALTER SEQUENCE ' ||
              pg_get_serial_sequence('{schema}.outbox__msg$', 'msg_seq') || ' CACHE 8'; END $$;
            """, connection);
        await command.ExecuteNonQueryAsync(TestToken);
        var delivery = provider.GetRequiredService<IOutboxDeliveryManager>();
        var buffer = new IOutboxContextOperations<TestMessage>[1];
        var filter = TestOutboxHost.Filter("group1", "load", now);
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            delivery.RentDelivery<TestMessage>(buffer, TimeSpan.FromMinutes(1), filter, TestToken));
        Assert.Contains("CACHE 1", error.Message, StringComparison.Ordinal);
    }
}
