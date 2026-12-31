using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Sa.Data.PostgreSql.Fixture;
using Sa.Outbox.Delivery;
using Sa.Outbox.PlugServices;
using Sa.Outbox.PostgreSql.Commands;
using Sa.Outbox.PostgreSql.Services;
using Sa.Outbox.PostgreSql.SqlBuilder;

namespace Sa.Outbox.PostgreSqlTests.Delivery;

public sealed class TaskFloorTests(PgDataSourceFixture fixture) : IClassFixture<PgDataSourceFixture>
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private static readonly TimeSpan Lease = TimeSpan.FromMinutes(5);
    private readonly FixedTimeProvider _clock = new(DateTimeOffset.UtcNow);

    private OutboxMessageFilter Filter(string owner) => TestOutboxHost.Filter("floor", owner, _clock.Now);

    private async Task PublishAsync(IServiceProvider services, params string[] ids)
    {
        var messages = ids.Select(id => new TestMessage { PayloadId = id, TenantId = 1 }).ToArray();
        await TestOutboxHost.PublishAsync(services, messages, m => m.PayloadId, 1, "part", _clock.Now, Ct);
        _clock.Now = _clock.Now.AddSeconds(5);
    }

    private async Task<long> PollAsync(IServiceProvider services)
        => (await CursorAsync(services)).Floor;

    private async Task<TaskCursor> CursorAsync(IServiceProvider services) => (await LoadAsync(services)).Cursor;

    private Task<LoadGroupResult> LoadAsync(IServiceProvider services)
    {
        var loader = services.GetRequiredKeyedService<IOutboxTaskLoader>(OutboxScope.DefaultKey);
        return loader.LoadNewTasksAsync(Filter("poll"), 16, Ct);
    }

    private async Task EnterIdleAsync(IServiceProvider services)
    {
        var manager = services.GetRequiredService<IOutboxDeliveryManager>();
        var batch = new IOutboxContextOperations<TestMessage>[1];
        for (int i = 0; i < 3; i++)
        {
            Assert.False((await LoadAsync(services)).KnownEmpty);
            Assert.Equal(0, await manager.RentDelivery<TestMessage>(batch, Lease, Filter("idle"), Ct));
        }
        Assert.True((await LoadAsync(services)).KnownEmpty);
    }

    [Fact]
    public async Task Idle_NoRetries_ReconfirmsEveryThirtySecondsAndImmediatelySeesPublication()
    {
        await using var a = TestOutboxHost.Build(fixture.ConnectionString, "idle_refresh", _clock);
        var manager = a.GetRequiredService<IOutboxDeliveryManager>();
        var batch = new IOutboxContextOperations<TestMessage>[1];
        await PublishAsync(a, "old");
        var owner = Filter("initial");
        Assert.Equal(1, await manager.RentDelivery<TestMessage>(batch, Lease, owner, Ct));
        batch[0].Ok();
        Assert.Equal(1, await manager.ReturnDelivery<TestMessage>(batch, owner, Ct));
        await EnterIdleAsync(a);

        for (int cycle = 0; cycle < 3; cycle++)
        {
            _clock.Now += TimeSpan.FromMilliseconds(29_999);
            Assert.True((await LoadAsync(a)).KnownEmpty);
            _clock.Now += TimeSpan.FromMilliseconds(1);
            var refresh = await LoadAsync(a);
            Assert.False(refresh.KnownEmpty);
            Assert.Null(refresh.Cursor.RetryIds);
            Assert.True((await LoadAsync(a)).KnownEmpty);
        }

        await PublishAsync(a, "wake");
        var wake = Filter("wake");
        Assert.Equal(1, await manager.RentDelivery<TestMessage>(batch, Lease, wake, Ct));
        Assert.Equal("wake", batch[0].PayloadId);
        batch[0].Ok();
        Assert.Equal(1, await manager.ReturnDelivery<TestMessage>(batch, wake, Ct));
        Assert.False((await LoadAsync(a)).KnownEmpty);
    }

    [Fact]
    public async Task Idle_DueRetryBelowBoundIsRentedAndOtherInstanceObservesCompletion()
    {
        await using var a = TestOutboxHost.Build(fixture.ConnectionString, "idle_retry", _clock);
        await using var b = TestOutboxHost.Build(fixture.ConnectionString, "idle_retry", _clock);
        var manager = a.GetRequiredService<IOutboxDeliveryManager>();
        var batch = new IOutboxContextOperations<TestMessage>[2];
        await PublishAsync(a, "delayed", "done");
        var owner = Filter("initial");
        Assert.Equal(2, await manager.RentDelivery<TestMessage>(batch, Lease, owner, Ct));
        long old = batch[0].DeliveryInfo.TaskId;
        batch[0].Retry(TimeSpan.FromSeconds(10));
        batch[1].Ok();
        Assert.Equal(2, await manager.ReturnDelivery<TestMessage>(batch, owner, Ct));
        await EnterIdleAsync(a);
        await EnterIdleAsync(b);
        Assert.Equal(old, Assert.Single((await CursorAsync(b)).RetryIds!));

        _clock.Now += TimeSpan.FromSeconds(11);
        var due = Filter("due");
        Assert.Equal(1, await manager.RentDelivery<TestMessage>(batch, Lease, due, Ct));
        Assert.Equal(old, batch[0].DeliveryInfo.TaskId);
        batch[0].Ok();
        Assert.Equal(1, await manager.ReturnDelivery<TestMessage>(batch.AsMemory(0, 1), due, Ct));
        Assert.True((await LoadAsync(b)).KnownEmpty);
        _clock.Now += TimeSpan.FromSeconds(19);
        Assert.Null((await CursorAsync(b)).RetryIds);
        Assert.True((await LoadAsync(b)).KnownEmpty);
    }

    [Fact]
    public async Task Idle_AnotherInstanceLoadsAndAdvancesOffset_FirstInstanceRentsPendingTask()
    {
        await using var a = TestOutboxHost.Build(fixture.ConnectionString, "idle_offset", _clock);
        await using var b = TestOutboxHost.Build(fixture.ConnectionString, "idle_offset", _clock);
        var first = a.GetRequiredService<IOutboxDeliveryManager>();
        var second = b.GetRequiredService<IOutboxDeliveryManager>();
        var batch = new IOutboxContextOperations<TestMessage>[1];
        await PublishAsync(b, "seed");
        var owner = Filter("seed");
        Assert.Equal(1, await second.RentDelivery<TestMessage>(batch, Lease, owner, Ct));
        batch[0].Ok();
        Assert.Equal(1, await second.ReturnDelivery<TestMessage>(batch, owner, Ct));
        await EnterIdleAsync(a);
        await PublishAsync(b, "pending");
        Assert.Equal(1, (await LoadAsync(b)).CopiedRows);
        var wake = Filter("wake");
        Assert.Equal(1, await first.RentDelivery<TestMessage>(batch, Lease, wake, Ct));
        Assert.Equal("pending", batch[0].PayloadId);
        batch[0].Ok();
        Assert.Equal(1, await first.ReturnDelivery<TestMessage>(batch, wake, Ct));
        Assert.Equal(0, await second.RentDelivery<TestMessage>(batch, Lease, Filter("empty"), Ct));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task OtherInstance_CannotSkipRetryOrExpiredLease(bool retry)
    {
        string schema = retry ? "floor_retry" : "floor_lease";
        await using var a = TestOutboxHost.Build(fixture.ConnectionString, schema, _clock);
        await using var b = TestOutboxHost.Build(fixture.ConnectionString, schema, _clock);
        var first = a.GetRequiredService<IOutboxDeliveryManager>();
        var next = b.GetRequiredService<IOutboxDeliveryManager>();
        await PublishAsync(a, "old", "new");
        var one = new IOutboxContextOperations<TestMessage>[1];
        var owner = Filter("a");
        Assert.Equal(1, await first.RentDelivery<TestMessage>(one, Lease, owner, Ct));
        var old = one[0].DeliveryInfo.TaskId;
        if (retry)
        {
            one[0].Retry(Lease);
            Assert.Equal(1, await first.ReturnDelivery<TestMessage>(one, owner, Ct));
        }

        var other = Filter("b");
        var batch = new IOutboxContextOperations<TestMessage>[2];
        Assert.Equal(1, await next.RentDelivery<TestMessage>(batch, Lease, other, Ct));
        Assert.Equal("new", batch[0].PayloadId);
        batch[0].Ok();
        Assert.Equal(1, await next.ReturnDelivery<TestMessage>(batch.AsMemory(0, 1), other, Ct));
        for (int i = 0; i < 8; i++) await PollAsync(b);
        var cursor = await CursorAsync(b);
        if (retry)
        {
            Assert.True(cursor.Floor > old);
            Assert.Equal(old, Assert.Single(cursor.RetryIds!));
        }
        else
        {
            Assert.Equal(old, cursor.Floor);
            Assert.Null(cursor.RetryIds);
        }

        _clock.Now += Lease;
        await PublishAsync(a, "tail");
        var recovered = Filter("recovered");
        Assert.Equal(2, await next.RentDelivery<TestMessage>(batch, Lease, recovered, Ct));
        Assert.Equal(["old", "tail"], batch.Select(item => item.PayloadId));
        Assert.Equal(old, batch[0].DeliveryInfo.TaskId);
        if (!retry)
        {
            one[0].Ok();
            Assert.Equal(0, await first.ReturnDelivery<TestMessage>(one, owner, Ct));
        }

        foreach (var item in batch) item.Ok();
        Assert.Equal(2, await next.ReturnDelivery<TestMessage>(batch, recovered, Ct));
        for (int i = 0; i < 8; i++) await PollAsync(b);
        Assert.True(await PollAsync(b) > old);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CachedRetry_OtherInstanceCanAckBeforeRefreshAndInvalidateByOffsetOrTimeout(bool loadMore)
    {
        string schema = loadMore ? "floor_progress" : "floor_safety";
        await using var a = TestOutboxHost.Build(fixture.ConnectionString, schema, _clock);
        await using var b = TestOutboxHost.Build(fixture.ConnectionString, schema, _clock);
        var first = a.GetRequiredService<IOutboxDeliveryManager>();
        var second = b.GetRequiredService<IOutboxDeliveryManager>();
        await PublishAsync(a, "delayed", "done");
        var batch = new IOutboxContextOperations<TestMessage>[2];
        var owner = Filter("initial");
        Assert.Equal(2, await first.RentDelivery<TestMessage>(batch, Lease, owner, Ct));
        long old = batch[0].DeliveryInfo.TaskId;
        batch[0].Retry(TimeSpan.FromSeconds(5));
        batch[1].Ok();
        Assert.Equal(2, await first.ReturnDelivery<TestMessage>(batch, owner, Ct));
        var cachedAt = _clock.Now;
        Assert.Equal(old, Assert.Single((await CursorAsync(a)).RetryIds!));
        Assert.Equal(old, Assert.Single((await CursorAsync(b)).RetryIds!));

        _clock.Now += TimeSpan.FromSeconds(6);
        var due = Filter("due");
        Assert.Equal(1, await second.RentDelivery<TestMessage>(batch, Lease, due, Ct));
        Assert.Equal(old, batch[0].DeliveryInfo.TaskId);
        batch[0].Ok();
        Assert.Equal(1, await second.ReturnDelivery<TestMessage>(batch.AsMemory(0, 1), due, Ct));
        Assert.Equal(0, await first.RentDelivery<TestMessage>(batch, Lease, Filter("empty"), Ct));
        for (int i = 0; i < 8; i++) await PollAsync(a);
        Assert.Equal(old, Assert.Single((await CursorAsync(a)).RetryIds!));

        if (loadMore)
        {
            // Only B loads the new message. A observes the shared offset on its next poll.
            await PublishAsync(b, "tail");
            await PollAsync(b);
        }
        else
        {
            _clock.Now = cachedAt.AddSeconds(29);
            Assert.Equal(old, Assert.Single((await CursorAsync(a)).RetryIds!));
            _clock.Now = cachedAt.AddSeconds(30);
        }
        Assert.Null((await CursorAsync(a)).RetryIds);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SequenceChange_CannotHideNewTasks(bool restart)
    {
        string schema = restart ? "floor_restart" : "floor_cache";
        await using var a = TestOutboxHost.Build(fixture.ConnectionString, schema, _clock);
        await using var b = TestOutboxHost.Build(fixture.ConnectionString, schema, _clock);
        var manager = a.GetRequiredService<IOutboxDeliveryManager>();
        var batch = new IOutboxContextOperations<TestMessage>[3];
        await PublishAsync(a, "old1", "old2");
        var first = Filter("before");
        Assert.Equal(2, await manager.RentDelivery<TestMessage>(batch, Lease, first, Ct));
        foreach (var item in batch.Take(2)) item.Ok();
        Assert.Equal(2, await manager.ReturnDelivery<TestMessage>(batch.AsMemory(0, 2), first, Ct));
        long oldFloor = await PollAsync(a);
        Assert.Equal(batch[1].DeliveryInfo.TaskId, oldFloor);
        await EnterIdleAsync(a);

        await using var db = new NpgsqlConnection(fixture.ConnectionString);
        await db.OpenAsync(Ct);
        await using var command = new NpgsqlCommand(restart
            ? $"TRUNCATE {schema}.outbox RESTART IDENTITY"
            : $"ALTER SEQUENCE {schema}.outbox_task_id_seq CACHE 16", db);
        await command.ExecuteNonQueryAsync(Ct);

        // A different provider allocates past the old high before the first one polls.
        await PublishAsync(a, "one", "two", "three");
        await PollAsync(b);
        long floor = await PollAsync(a);
        Assert.Equal(restart ? 1L : 0L, floor);
        var after = Filter("after");
        Assert.Equal(3, await manager.RentDelivery<TestMessage>(batch, Lease, after, Ct));
        Assert.Equal(["one", "two", "three"], batch.Select(item => item.PayloadId));
        foreach (var item in batch) item.Ok();
        Assert.Equal(3, await manager.ReturnDelivery<TestMessage>(batch, after, Ct));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task InFlightReplay_ReservesLowerIdUntilCommitOrRollback(bool commit)
    {
        string schema = commit ? "floor_commit" : "floor_rollback";
        await using var a = TestOutboxHost.Build(fixture.ConnectionString, schema, _clock);
        await using var b = TestOutboxHost.Build(fixture.ConnectionString, schema, _clock);
        var first = a.GetRequiredService<IOutboxDeliveryManager>();
        var second = b.GetRequiredService<IOutboxDeliveryManager>();
        var batch = new IOutboxContextOperations<TestMessage>[2];
        await PublishAsync(a, "delayed", "initial");
        var owner = Filter("a");
        Assert.Equal(2, await first.RentDelivery<TestMessage>(batch, Lease, owner, Ct));
        long delayed = batch[0].DeliveryInfo.TaskId;
        long original = batch[1].DeliveryInfo.TaskId;
        batch[0].Retry(Lease);
        batch[1].Ok();
        Assert.Equal(2, await first.ReturnDelivery<TestMessage>(batch, owner, Ct));
        await EnterIdleAsync(b);

        Assert.Equal(delayed, Assert.Single((await CursorAsync(b)).RetryIds!));
        await PublishAsync(a, "later");
        await using var db = new NpgsqlConnection(fixture.ConnectionString);
        await db.OpenAsync(Ct);
        await using var tx = await db.BeginTransactionAsync(Ct);
        var sql = a.GetRequiredKeyedService<SqlOutboxBuilder>(OutboxScope.DefaultKey);
        await using var replay = new NpgsqlCommand(sql.SqlRequeueByTaskId.Insert, db, tx);
        replay.AddParamTenantId(1).AddParamConsumerGroupId("floor").AddParamMsgPart("part")
            .AddParamWindowFrom(owner.FromDate).AddParamWindowTo(_clock.Now)
            .AddParamTaskId(original).AddParamNowDate(_clock.Now);
        replay.Parameters.AddWithValue("prepared", new[] { "floor" });
        await using (var result = await replay.ExecuteReaderAsync(Ct))
        {
            Assert.True(await result.NextResultAsync(Ct));
            Assert.True(await result.ReadAsync(Ct));
            Assert.Equal(1, result.GetInt32(0));
        }

        // The new primary is visible before the lower replay ID. Exercise several refresh periods.
        await PollAsync(a);
        for (int i = 0; i < 17; i++) Assert.Equal(original, await PollAsync(b));
        if (commit) await tx.CommitAsync(Ct);
        else await tx.RollbackAsync(Ct);

        var filter = Filter("b");
        int count = await second.RentDelivery<TestMessage>(batch, Lease, filter, Ct);
        Assert.Equal(commit ? 2 : 1, count);
        if (commit)
        {
            Assert.Equal("initial", batch[0].PayloadId);
            Assert.True(batch[0].DeliveryInfo.TaskId < batch[1].DeliveryInfo.TaskId);
        }
        Assert.Equal("later", batch[count - 1].PayloadId);
        foreach (var item in batch.Take(count)) item.Ok();
        Assert.Equal(count, await second.ReturnDelivery<TestMessage>(batch.AsMemory(0, count), filter, Ct));
        Assert.Equal(0, await first.RentDelivery<TestMessage>(batch, Lease, Filter("empty"), Ct));
        _clock.Now += Lease;
        var due = Filter("due");
        Assert.Equal(1, await second.RentDelivery<TestMessage>(batch, Lease, due, Ct));
        Assert.Equal(delayed, batch[0].DeliveryInfo.TaskId);
        batch[0].Ok();
        Assert.Equal(1, await second.ReturnDelivery<TestMessage>(batch.AsMemory(0, 1), due, Ct));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(2)]
    [InlineData(200)]
    public async Task ConfiguredLimit_KeepsOverflowAndDrainsWithoutNewPublications(int limit)
    {
        await using var provider = TestOutboxHost.Build(fixture.ConnectionString,
            $"floor_limit_{limit}", _clock, maxCachedRetryIds: limit);
        var manager = provider.GetRequiredService<IOutboxDeliveryManager>();
        const int count = 200;
        await PublishAsync(provider, [.. Enumerable.Range(0, count + 1).Select(i => $"item-{i}")]);
        var batch = new IOutboxContextOperations<TestMessage>[count + 1];
        var owner = Filter("initial");
        Assert.Equal(batch.Length, await manager.RentDelivery<TestMessage>(batch, Lease, owner, Ct));
        var ids = batch.Select(item => item.DeliveryInfo.TaskId).ToArray();
        foreach (var item in batch.Take(count)) item.Retry(Lease);
        batch[^1].Ok();
        Assert.Equal(batch.Length, await manager.ReturnDelivery<TestMessage>(batch, owner, Ct));

        var cursor = await CursorAsync(provider);
        Assert.Equal(ids[limit], cursor.Floor);
        if (limit == 0) Assert.Null(cursor.RetryIds);
        else Assert.Equal(ids[..limit], cursor.RetryIds);

        _clock.Now += Lease + TimeSpan.FromSeconds(1);
        var due = Filter("due");
        Assert.Equal(count, await manager.RentDelivery<TestMessage>(batch, Lease, due, Ct));
        Assert.Equal(ids[..count], batch.Take(count).Select(item => item.DeliveryInfo.TaskId));
        foreach (var item in batch.Take(count)) item.Ok();
        Assert.Equal(count, await manager.ReturnDelivery<TestMessage>(batch.AsMemory(0, count), due, Ct));
        Assert.Equal(0, await manager.RentDelivery<TestMessage>(batch, Lease, Filter("empty"), Ct));
    }

    [Fact]
    public async Task Overflow_OtherInstanceRentsAcrossBoundaryAndRecoversCachedLease()
    {
        const int cap = 64;
        await using var a = TestOutboxHost.Build(fixture.ConnectionString, "floor_overflow", _clock);
        await using var b = TestOutboxHost.Build(fixture.ConnectionString, "floor_overflow", _clock);
        var first = a.GetRequiredService<IOutboxDeliveryManager>();
        var second = b.GetRequiredService<IOutboxDeliveryManager>();
        await PublishAsync(a, [.. Enumerable.Range(0, cap + 2).Select(i => $"item-{i}")]);
        var batch = new IOutboxContextOperations<TestMessage>[cap + 2];
        var owner = Filter("initial");
        Assert.Equal(batch.Length, await first.RentDelivery<TestMessage>(batch, Lease, owner, Ct));
        var ids = batch.Select(item => item.DeliveryInfo.TaskId).ToArray();
        foreach (var item in batch.Take(cap + 1)) item.Retry(Lease);
        batch[^1].Ok();
        Assert.Equal(batch.Length, await first.ReturnDelivery<TestMessage>(batch, owner, Ct));

        var cursor = await CursorAsync(b);
        Assert.Equal(ids[..cap], cursor.RetryIds);
        Assert.Equal(ids[cap], cursor.Floor);
        Assert.Equal(ids[..cap], (await CursorAsync(a)).RetryIds);

        _clock.Now += Lease;
        await PublishAsync(a, "tail");
        var one = new IOutboxContextOperations<TestMessage>[1];
        Assert.Equal(1, await first.RentDelivery<TestMessage>(one, Lease, Filter("lost"), Ct));
        Assert.Equal(ids[0], one[0].DeliveryInfo.TaskId);

        // A refresh must retain the old exception even after it changed to Processing.
        for (int i = 0; i < 8; i++) await PollAsync(b);
        Assert.Equal(ids[..cap], (await CursorAsync(b)).RetryIds);
        var other = Filter("other");
        int count = await second.RentDelivery<TestMessage>(batch, Lease, other, Ct);
        Assert.Equal(cap + 1, count);
        Assert.Equal(ids[1..(cap + 1)], batch.Take(cap).Select(item => item.DeliveryInfo.TaskId));
        Assert.Equal("tail", batch[cap].PayloadId);
        foreach (var item in batch.Take(count)) item.Ok();
        Assert.Equal(count, await second.ReturnDelivery<TestMessage>(batch.AsMemory(0, count), other, Ct));

        _clock.Now += Lease + TimeSpan.FromSeconds(1);
        var recovered = Filter("recovered");
        Assert.Equal(1, await second.RentDelivery<TestMessage>(batch, Lease, recovered, Ct));
        Assert.Equal(ids[0], batch[0].DeliveryInfo.TaskId);
        batch[0].Ok();
        Assert.Equal(1, await second.ReturnDelivery<TestMessage>(batch.AsMemory(0, 1), recovered, Ct));
        for (int i = 0; i < 8; i++) await PollAsync(b);
        Assert.Equal(ids[0], Assert.Single((await CursorAsync(b)).RetryIds!));
        _clock.Now += TimeSpan.FromSeconds(30);
        var empty = await CursorAsync(b);
        Assert.Null(empty.RetryIds);
        Assert.True(empty.Floor > ids[cap]);
    }
}
