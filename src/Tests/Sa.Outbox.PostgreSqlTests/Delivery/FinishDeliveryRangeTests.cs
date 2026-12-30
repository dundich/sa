using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Sa.Data.PostgreSql.Fixture;
using Sa.Outbox.Delivery;
using Sa.Outbox.PlugServices;
using Sa.Outbox.PostgreSql.Configuration;
using Sa.Outbox.PostgreSql.Services;
using Sa.Outbox.PostgreSql.Tracking;

namespace Sa.Outbox.PostgreSqlTests.Delivery;

public sealed class FinishDeliveryRangeTests(PgDataSourceFixture fixture) : IClassFixture<PgDataSourceFixture>
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private static readonly TimeSpan Lease = TimeSpan.FromMinutes(1);
    private readonly FixedTimeProvider _clock = new(new(2026, 8, 1, 12, 0, 0, TimeSpan.Zero));

    private async Task PublishAsync(IServiceProvider services, int count, string prefix)
    {
        var messages = Enumerable.Range(0, count)
            .Select(i => new TestMessage { PayloadId = $"{prefix}-{i}", TenantId = 1 })
            .ToArray();
        await TestOutboxHost.PublishAsync(services, messages, m => m.PayloadId, 1, "part", _clock.Now, Ct);
        _clock.Now = _clock.Now.AddMinutes(1);
    }

    [Fact]
    public async Task ReleaseRenewal_SkipsLockedTaskAndRenewsOnlyRemainingOwnedIds()
    {
        await using var services = TestOutboxHost.Build(fixture.ConnectionString, "ack_renewal", _clock);
        var manager = services.GetRequiredService<IOutboxDeliveryManager>();
        var renewal = Assert.IsAssignableFrom<IBatchLeaseRenewer>(manager);
        string tasks = services.GetRequiredService<PgOutboxTableSettings>().GetQualifiedTaskTableName();
        var batch = new IOutboxContextOperations<TestMessage>[4];
        await PublishAsync(services, batch.Length, "renew");
        var filter = TestOutboxHost.Filter("g1", "renew", _clock.Now);
        Assert.Equal(batch.Length, await manager.RentDelivery<TestMessage>(batch, Lease, filter, Ct));

        long locked = batch[0].DeliveryInfo.TaskId;
        long stolen = batch[1].DeliveryInfo.TaskId;
        long available = batch[2].DeliveryInfo.TaskId;
        await using var db = new NpgsqlConnection(fixture.ConnectionString);
        await db.OpenAsync(Ct);
        await using var cmd = new NpgsqlCommand($"UPDATE {tasks} SET task_transact_id='other' WHERE task_id={stolen}", db);
        Assert.Equal(1, await cmd.ExecuteNonQueryAsync(Ct));

        // Hold the first row as an in-flight ACK would. The last row is outside the supplied batch.
        await using var tx = await db.BeginTransactionAsync(Ct);
        cmd.CommandText = $"SELECT task_id FROM {tasks} WHERE task_id={locked} FOR UPDATE";
        Assert.Equal(locked, await cmd.ExecuteScalarAsync(Ct));
        var release = filter with { IsReleasing = true, NowDate = _clock.Now.AddSeconds(10) };
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(5));
        Assert.Equal(1, await renewal.RenewBatchAsync<TestMessage>(batch.AsMemory(0, 3), Lease, release, timeout.Token));
        await tx.RollbackAsync(Ct);

        long expires = (release.NowDate + Lease).ToUnixTimeSeconds();
        cmd.CommandText = $"SELECT array_agg(task_id) FROM {tasks} WHERE task_lock_expires_on={expires}";
        Assert.Equal([available], Assert.IsType<long[]>(await cmd.ExecuteScalarAsync(Ct)));

        // Once unlocked, the normal ownership check must still detect the stolen lease.
        Assert.Equal(3, await renewal.RenewBatchAsync<TestMessage>(batch, Lease, filter, Ct));
        foreach (var item in batch) item.Ok();
        Assert.Equal(3, await manager.ReturnDelivery<TestMessage>(batch, filter, Ct));
        Assert.Equal(0, await renewal.RenewBatchAsync<TestMessage>(batch, Lease, release, Ct));
    }

    [Theory]
    [InlineData(1025)]
    [InlineData(4096)]
    [InlineData(8192)]
    public async Task LargeBatch_WritesAllDeliveriesInOneStatement(int size)
    {
        string schema = $"ack_large_{size}";
        await using var services = TestOutboxHost.Build(fixture.ConnectionString, schema, _clock);
        var manager = services.GetRequiredService<IOutboxDeliveryManager>();
        var tables = services.GetRequiredService<PgOutboxTableSettings>();
        var batch = new IOutboxContextOperations<TestMessage>[size];
        await PublishAsync(services, size, "large");
        var filter = TestOutboxHost.Filter("g1", "large", _clock.Now);
        Assert.Equal(size, await manager.RentDelivery<TestMessage>(batch, Lease, filter, Ct));

        // Count statements on the partitioned parent even if several run in one transaction.
        await using var db = new NpgsqlConnection(fixture.ConnectionString);
        await db.OpenAsync(Ct);
        await using var cmd = new NpgsqlCommand($"""
            CREATE TABLE {schema}.ack_calls (id int);
            CREATE FUNCTION {schema}.count_ack() RETURNS trigger LANGUAGE plpgsql AS $$
            BEGIN
                INSERT INTO {schema}.ack_calls VALUES (1);
                RETURN NULL;
            END $$;
            CREATE TRIGGER count_ack AFTER UPDATE ON {tables.GetQualifiedTaskTableName()}
                FOR EACH STATEMENT EXECUTE FUNCTION {schema}.count_ack();
            """, db);
        await cmd.ExecuteNonQueryAsync(Ct);

        foreach (var item in batch) item.Ok();
        Assert.Equal(size, await manager.ReturnDelivery<TestMessage>(batch, filter, Ct));
        cmd.CommandText = $"SELECT count(*) FROM {schema}.ack_calls";
        Assert.Equal(1L, await cmd.ExecuteScalarAsync(Ct));
        cmd.CommandText = $"SELECT count(DISTINCT task_id) FROM {tables.GetQualifiedDeliveryTableName()}";
        Assert.Equal((long)size, await cmd.ExecuteScalarAsync(Ct));
    }

    [Fact]
    public async Task MixedOutcomes_KeepColumnsAlignedAcrossFormerBatchLimit()
    {
        await using var services = TestOutboxHost.Build(fixture.ConnectionString, "ack_columns", _clock);
        var manager = services.GetRequiredService<IOutboxDeliveryManager>();
        var tables = services.GetRequiredService<PgOutboxTableSettings>();
        var batch = new IOutboxContextOperations<TestMessage>[1027];
        await PublishAsync(services, batch.Length, "columns");
        var filter = TestOutboxHost.Filter("g1", "columns", _clock.Now);
        Assert.Equal(batch.Length, await manager.RentDelivery<TestMessage>(batch, Lease, filter, Ct));

        Array.Reverse(batch);
        foreach (var item in batch) item.Ok();
        batch[0].Ok("успешно");
        batch[1023].Postpone(TimeSpan.FromSeconds(43), "wait");
        batch[1024].Error501(new InvalidOperationException("failed"), string.Empty);
        batch[1025].Postpone(TimeSpan.FromSeconds(17));
        batch[1026].Ok("last");

        Assert.Equal(batch.Length, await manager.ReturnDelivery<TestMessage>(batch, filter, Ct));
        var pending = batch.ToDictionary(item => item.DeliveryInfo.TaskId);
        await using var db = new NpgsqlConnection(fixture.ConnectionString);
        await db.OpenAsync(Ct);
        await using var cmd = new NpgsqlCommand($"""
            SELECT task_id, msg_payload_id, delivery_status_code, delivery_status_message,
                   delivery_created_at, task_created_at, task_lock_expires_on, error_id
            FROM {tables.GetQualifiedDeliveryTableName()}
            """, db);
        await using var rows = await cmd.ExecuteReaderAsync(Ct);
        while (await rows.ReadAsync(Ct))
        {
            Assert.True(pending.Remove(rows.GetInt64(0), out var item));
            var status = item.DeliveryResult;
            Assert.Equal(item.PayloadId, rows.GetString(1));
            Assert.Equal((int)status.Code, rows.GetInt32(2));
            Assert.Equal(item.Exception?.Message ?? status.Message ?? string.Empty, rows.GetString(3));
            Assert.Equal(status.CreatedAt.ToUnixTimeSeconds(), rows.GetInt64(4));
            Assert.Equal(item.DeliveryInfo.PartInfo.CreatedAt.ToUnixTimeSeconds(), rows.GetInt64(5));
            Assert.Equal((status.CreatedAt + item.PostponeDelay).ToUnixTimeSeconds(), rows.GetInt64(6));
            Assert.Equal(item.Exception != null, rows.GetInt64(7) > 0);
        }
        Assert.Empty(pending);
    }

    [Fact]
    public async Task SparseReversedIds_OnlyFinishSelectedTasksInLargeBatch()
    {
        await using var services = TestOutboxHost.Build(fixture.ConnectionString, "ack_sparse", _clock);
        var manager = services.GetRequiredService<IOutboxDeliveryManager>();
        var buffer = new IOutboxContextOperations<TestMessage>[8193];
        await PublishAsync(services, buffer.Length, "sparse");
        var filter = TestOutboxHost.Filter("g1", "sparse", _clock.Now);
        Assert.Equal(buffer.Length, await manager.RentDelivery<TestMessage>(buffer, Lease, filter, Ct));

        Assert.Equal(buffer.Select(x => x.DeliveryInfo.TaskId).Order(), buffer.Select(x => x.DeliveryInfo.TaskId));
        foreach (var item in buffer) item.Ok();
        var selected = buffer.Where((_, i) => i % 8 == 0).Reverse().ToArray();
        var remaining = buffer.Where((_, i) => i % 8 != 0).ToArray();
        Assert.Equal(selected.Length, await manager.ReturnDelivery<TestMessage>(selected, filter, Ct));
        Assert.Equal(remaining.Length, await manager.ReturnDelivery<TestMessage>(remaining, filter, Ct));
    }

    [Fact]
    public async Task MixedIds_FinishOldReplaysAndNewTasksInLargeBatch()
    {
        await using var services = TestOutboxHost.Build(fixture.ConnectionString, "ack_mixed", _clock);
        var manager = services.GetRequiredService<IOutboxDeliveryManager>();
        await PublishAsync(services, 1, "original");
        var first = TestOutboxHost.Filter("g1", "first", _clock.Now);
        var original = new IOutboxContextOperations<TestMessage>[1];
        Assert.Equal(1, await manager.RentDelivery<TestMessage>(original, Lease, first, Ct));
        long originalId = original[0].DeliveryInfo.TaskId;
        original[0].Ok();
        Assert.Equal(1, await manager.ReturnDelivery<TestMessage>(original, first, Ct));

        var maintenance = services.GetRequiredService<IPgOutboxMessageMaintenance>();
        Assert.Equal(1, (await maintenance.RequeueAsync("original-0", 1, cancellationToken: Ct)).Created);
        _clock.Now = _clock.Now.AddDays(10);
        await PublishAsync(services, 2048, "fresh");
        var mixed = TestOutboxHost.Filter("g1", "mixed", _clock.Now);
        var buffer = new IOutboxContextOperations<TestMessage>[2049];
        Assert.Equal(buffer.Length, await manager.RentDelivery<TestMessage>(buffer, Lease, mixed, Ct));
        Assert.Equal("original-0", buffer[0].Payload.PayloadId);
        Assert.True(buffer[0].DeliveryInfo.TaskId > originalId);
        Assert.True(buffer[1].DeliveryInfo.TaskId > buffer[0].DeliveryInfo.TaskId);
        Array.Reverse(buffer);
        foreach (var item in buffer) item.Ok();
        Assert.Equal(buffer.Length, await manager.ReturnDelivery<TestMessage>(buffer, mixed, Ct));
    }

    [Fact]
    public async Task ReplayAck_MatchesOnlyItsPartitionWhenAnotherDayHasTheSameIdAndOwner()
    {
        await using var services = TestOutboxHost.Build(fixture.ConnectionString, "ack_partition", _clock);
        var manager = services.GetRequiredService<IOutboxDeliveryManager>();
        var maintenance = services.GetRequiredService<IPgOutboxMessageMaintenance>();
        string tasks = services.GetRequiredService<PgOutboxTableSettings>().GetQualifiedTaskTableName();
        var batch = new IOutboxContextOperations<TestMessage>[2];
        await PublishAsync(services, 1, "original");
        var first = TestOutboxHost.Filter("g1", "first", _clock.Now);
        Assert.Equal(1, await manager.RentDelivery<TestMessage>(batch, Lease, first, Ct));
        long id = batch[0].DeliveryInfo.TaskId;
        batch[0].Ok();
        Assert.Equal(1, await manager.ReturnDelivery<TestMessage>(batch.AsMemory(0, 1), first, Ct));

        _clock.Now = _clock.Now.AddDays(1);
        Assert.Equal(1, (await maintenance.RequeueTaskAsync(id, 1, cancellationToken: Ct)).Created);
        _clock.Now = _clock.Now.AddDays(1);
        await PublishAsync(services, 1, "fresh");
        var filter = TestOutboxHost.Filter("g1", "mixed", _clock.Now);
        Assert.Equal(2, await manager.RentDelivery<TestMessage>(batch, Lease, filter, Ct));
        Assert.Equal("original-0", batch[0].PayloadId);
        Assert.True(batch[0].DeliveryInfo.TaskId < batch[1].DeliveryInfo.TaskId);
        Assert.NotEqual(batch[0].DeliveryInfo.PartInfo.CreatedAt, batch[1].DeliveryInfo.PartInfo.CreatedAt);

        // A sequence normally gives distinct IDs. Force a collision allowed by the partitioned PK.
        await using var db = new NpgsqlConnection(fixture.ConnectionString);
        await db.OpenAsync(Ct);
        await using var cmd = new NpgsqlCommand($"UPDATE {tasks} SET task_id=$1 WHERE task_id=$2", db);
        cmd.Parameters.AddWithValue(batch[0].DeliveryInfo.TaskId);
        cmd.Parameters.AddWithValue(batch[1].DeliveryInfo.TaskId);
        Assert.Equal(1, await cmd.ExecuteNonQueryAsync(Ct));
        cmd.Parameters.RemoveAt(1);
        cmd.CommandText = $"SELECT count(DISTINCT tableoid) FROM {tasks} WHERE task_id=$1";
        Assert.Equal(2L, await cmd.ExecuteScalarAsync(Ct));

        batch[0].Ok();
        Assert.Equal(1, await manager.ReturnDelivery<TestMessage>(batch.AsMemory(0, 1), filter, Ct));
        cmd.CommandText = $"SELECT delivery_status_code FROM {tasks} WHERE task_id=$1 ORDER BY task_created_at";
        await using var rows = await cmd.ExecuteReaderAsync(Ct);
        Assert.True(await rows.ReadAsync(Ct));
        Assert.Equal((int)DeliveryStatusCode.Ok, rows.GetInt32(0));
        Assert.True(await rows.ReadAsync(Ct));
        Assert.Equal((int)DeliveryStatusCode.Processing, rows.GetInt32(0));
    }

    [Fact]
    public async Task ReplayDoesNotOvertakeAnAlreadyQueuedPrimary()
    {
        await using var services = TestOutboxHost.Build(fixture.ConnectionString, "ack_order", _clock);
        var manager = services.GetRequiredService<IOutboxDeliveryManager>();
        await PublishAsync(services, 1, "ordered");
        var filter = TestOutboxHost.Filter("g1", "ordered", _clock.Now);
        var buffer = new IOutboxContextOperations<TestMessage>[1];
        Assert.Equal(1, await manager.RentDelivery<TestMessage>(buffer, Lease, filter, Ct));
        var id = buffer[0].DeliveryInfo.TaskId;
        var payload = buffer[0].Payload.PayloadId;
        buffer[0].Ok();
        Assert.Equal(1, await manager.ReturnDelivery<TestMessage>(buffer, filter, Ct));
        await PublishAsync(services, 1, "queued");
        filter = TestOutboxHost.Filter("g1", "next", _clock.Now);
        var loader = services.GetRequiredKeyedService<IOutboxTaskLoader>(OutboxScope.DefaultKey);
        Assert.Equal(1, (await loader.LoadNewTasksAsync(filter, 1, Ct)).CopiedRows);
        var maintenance = services.GetRequiredService<IPgOutboxMessageMaintenance>();
        Assert.Equal(1, (await maintenance.RequeueTaskAsync(id, 1, cancellationToken: Ct)).Created);
        Assert.Equal(1, await manager.RentDelivery<TestMessage>(buffer, Lease, filter, Ct));
        Assert.NotEqual(payload, buffer[0].Payload.PayloadId);
        buffer[0].Ok();
        Assert.Equal(1, await manager.ReturnDelivery<TestMessage>(buffer, filter, Ct));
        Assert.Equal(1, await manager.RentDelivery<TestMessage>(buffer, Lease, filter, Ct));
        Assert.Equal(payload, buffer[0].Payload.PayloadId);
    }

    [Fact]
    public async Task PartialLeaseLoss_OnlyFinishesTasksStillOwnedByTheCaller()
    {
        await using var services = TestOutboxHost.Build(fixture.ConnectionString, "ack_lease", _clock);
        var manager = services.GetRequiredService<IOutboxDeliveryManager>();
        var batch = new IOutboxContextOperations<TestMessage>[2051];
        await PublishAsync(services, batch.Length, "lease");
        var first = TestOutboxHost.Filter("g1", "first", _clock.Now);
        Assert.Equal(batch.Length, await manager.RentDelivery<TestMessage>(batch, Lease, first, Ct));

        _clock.Now = _clock.Now.AddMinutes(2);
        var second = TestOutboxHost.Filter("g1", "second", _clock.Now);
        var reclaimed = new IOutboxContextOperations<TestMessage>[1025];
        Assert.Equal(reclaimed.Length, await manager.RentDelivery<TestMessage>(reclaimed, Lease, second, Ct));
        Assert.Equal(batch.Take(reclaimed.Length).Select(x => x.DeliveryInfo.TaskId), reclaimed.Select(x => x.DeliveryInfo.TaskId));

        foreach (var item in batch) item.Ok();
        Assert.Equal(batch.Length - reclaimed.Length, await manager.ReturnDelivery<TestMessage>(batch, first, Ct));
        await using var db = new NpgsqlConnection(fixture.ConnectionString);
        await db.OpenAsync(Ct);
        string tasks = services.GetRequiredService<PgOutboxTableSettings>().GetQualifiedTaskTableName();
        await using var cmd = new NpgsqlCommand(
            $"SELECT count(*) FROM {tasks} WHERE task_transact_id=$1 AND delivery_status_code=$2", db);
        cmd.Parameters.AddWithValue(second.TransactId);
        cmd.Parameters.AddWithValue((int)DeliveryStatusCode.Processing);
        Assert.Equal((long)reclaimed.Length, await cmd.ExecuteScalarAsync(Ct));
        foreach (var item in reclaimed) item.Ok();
        Assert.Equal(reclaimed.Length, await manager.ReturnDelivery<TestMessage>(reclaimed, second, Ct));
    }
}
