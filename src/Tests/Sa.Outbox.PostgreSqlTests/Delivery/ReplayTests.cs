using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Sa.Data.PostgreSql.Fixture;
using Sa.Outbox.Delivery;
using Sa.Outbox.PlugServices;
using Sa.Outbox.PostgreSql;
using Sa.Outbox.PostgreSql.Configuration;
using Sa.Outbox.PostgreSql.Services;
using Sa.Outbox.PostgreSql.SqlBuilder;
using Sa.Outbox.PostgreSql.Tracking;
using Sa.Partitional.PostgreSql;
using System.Diagnostics;

namespace Sa.Outbox.PostgreSqlTests.Delivery;

public sealed class ReplayTests(PgDataSourceFixture fixture) : IClassFixture<PgDataSourceFixture>
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static OutboxMessageBatch<TestMessage> Batch() => new(
        new OutboxMessageBatchItem<TestMessage>[] { new("test-id", new TestMessage { PayloadId = "test-id", TenantId = 1 }) },
        new OutboxWriteTarget(1, "part"));

    private sealed class Consumer : IBatchConsumer<TestMessage>
    {
        public ValueTask ConsumeAsync(OutboxConsumerSettings settings, OutboxMessageFilter filter,
            ReadOnlyMemory<IOutboxContextOperations<TestMessage>> messages, CancellationToken cancellationToken)
            => ValueTask.CompletedTask;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReplaysUseFreshPositiveValuesFromTheTaskSequence(bool customNames)
    {
        var clock = new FixedTimeProvider(new(2026, 8, 1, 12, 0, 0, TimeSpan.Zero));
        var collection = new ServiceCollection();
        collection.AddLogging();
        collection.AddSingleton<TimeProvider>(clock);
        collection.AddSaOutbox(b => b.WithTenants((_, tenants) => tenants.WithTenantIds(1))
            .WithMetadata((_, metadata) => metadata.AddMetadata<TestMessage>("part", m => m.PayloadId))
            .WithDeliveries(d => d.AddBatchConsumer<Consumer, TestMessage>("g1")))
            .AddSaOutboxUsingPostgreSql(pg => pg.WithDataSource(ds => ds.Options(o => o.Configure(s => s.ConnectionString = fixture.ConnectionString)))
                .WithMessageSerializer(_ => OutboxMessageSerializer.Instance)
                .WithPartitions(p => p.TaskQueue.ByDay().DropAfter(TimeSpan.Zero).RequireCompletedTasks())
                .WithSchema(customNames ? "replay_custom" : "replay_default")
                .WithOutboxSettings((_, settings) =>
                {
                    if (customNames)
                    {
                        settings.TableSettings.TaskQueue.TableName = "custom_tasks";
                        settings.TableSettings.TaskQueue.Fields.TaskId = "queue_id";
                        settings.TableSettings.TaskQueue.Fields.ParentTaskId = "source_task_id";
                    }
                }));
        await using var services = collection.BuildServiceProvider();
        var tables = services.GetRequiredService<PgOutboxTableSettings>();
        var manager = services.GetRequiredService<IOutboxDeliveryManager>();
        await services.GetRequiredService<IOutboxBulkWriter>().InsertBulk(Batch(), Ct);
        clock.Now = clock.Now.AddMinutes(1);
        var filter = TestOutboxHost.Filter("g1", "original", clock.Now);
        var buffer = new IOutboxContextOperations<TestMessage>[1];
        Assert.Equal(1, await manager.RentDelivery<TestMessage>(buffer, TimeSpan.FromMinutes(1), filter, Ct));
        buffer[0].Ok("done");
        Assert.Equal(1, await manager.ReturnDelivery<TestMessage>(buffer, filter, Ct));

        var maintenance = services.GetRequiredService<IPgOutboxMessageMaintenance>();
        clock.Now = clock.Now.AddDays(2);
        for (int i = 0; i < 2; i++)
            Assert.Equal(new PgRequeueResult(1, 0), await maintenance.RequeueAsync("test-id", 1, cancellationToken: Ct));

        string tasks = tables.GetQualifiedTaskTableName();
        string id = tables.TaskQueue.Fields.TaskId;
        await using var db = await fixture.DataSource.OpenDbConnectionAsync(Ct);
        await using var cmd = new NpgsqlCommand($"SELECT array_agg({id} ORDER BY {id}) FROM {tasks}", db);
        Assert.Equal(new long[] { 1, 2, 3 }, Assert.IsType<long[]>(await cmd.ExecuteScalarAsync(Ct)));
        string parent = tables.TaskQueue.Fields.ParentTaskId;
        cmd.CommandText = $"SELECT count(*) FROM {tasks} WHERE ({id}=1 AND {parent} IS NULL) OR ({id}>1 AND {parent}=1)";
        Assert.Equal(3L, await cmd.ExecuteScalarAsync(Ct));
        cmd.CommandText = $"SELECT nextval(pg_get_serial_sequence('{tasks}', '{id}'))";
        Assert.Equal(4L, await cmd.ExecuteScalarAsync(Ct));

        // Task-only retention can retire the source while the payload remains available.
        var partitions = services.GetRequiredKeyedService<IPartitionManager>(OutboxScope.DefaultKey);
        Assert.True((await partitions.CleanAsync(tables.TaskQueue.TableName, Ct)).Dropped > 0);
        cmd.CommandText = $"SELECT array_agg({parent} ORDER BY {id}) FROM {tasks}";
        Assert.Equal(new long[] { 1, 1 }, Assert.IsType<long[]>(await cmd.ExecuteScalarAsync(Ct)));
        var replay = TestOutboxHost.Filter("g1", "replay", clock.Now);
        Assert.Equal(1, await manager.RentDelivery<TestMessage>(buffer, TimeSpan.FromMinutes(1), replay, Ct));
        Assert.Equal(2L, buffer[0].DeliveryInfo.TaskId);
        buffer[0].Ok();
        Assert.Equal(1, await manager.ReturnDelivery<TestMessage>(buffer, replay, Ct));
    }

    [Fact]
    public async Task FractionalWindowExcludesThePrecedingSecondFromSearchAndAllReplayKeys()
    {
        var clock = new FixedTimeProvider(new(2026, 8, 1, 12, 0, 0, TimeSpan.Zero));
        await using var services = TestOutboxHost.Build(fixture.ConnectionString, "fractional_window", clock);
        var manager = services.GetRequiredService<IOutboxDeliveryManager>();
        await services.GetRequiredService<IOutboxBulkWriter>().InsertBulk(Batch(), Ct);
        clock.Now = clock.Now.AddMinutes(1);
        var filter = TestOutboxHost.Filter("g1", "first", clock.Now);
        var buffer = new IOutboxContextOperations<TestMessage>[1];
        Assert.Equal(1, await manager.RentDelivery<TestMessage>(buffer, TimeSpan.FromMinutes(1), filter, Ct));
        buffer[0].Ok();
        Assert.Equal(1, await manager.ReturnDelivery<TestMessage>(buffer, filter, Ct));

        var tracker = services.GetRequiredService<IPgOutboxMessageTracker>();
        var maintenance = services.GetRequiredService<IPgOutboxMessageMaintenance>();
        var start = clock.Now.AddMilliseconds(500);
        var end = clock.Now.AddMilliseconds(900);
        var task = Assert.Single(await tracker.SearchAsync(new PgOutboxTaskQuery
        {
            TenantId = 1,
            FromDate = clock.Now,
            ToDate = end
        }, Ct));
        Assert.Equal(clock.Now, task.TaskCreatedAt);
        Assert.Empty(await tracker.SearchAsync(new PgOutboxTaskQuery
        {
            TenantId = 1,
            FromDate = start,
            ToDate = end
        }, Ct));
        Assert.Equal(0, (await maintenance.RequeueAsync("test-id", 1, fromDate: start, toDate: end, cancellationToken: Ct)).Created);
        Assert.Equal(0, (await maintenance.RequeueBySequenceAsync(task.MsgSeq, 1, fromDate: start, toDate: end, cancellationToken: Ct)).Created);
        Assert.Equal(0, (await maintenance.RequeueTaskAsync(task.TaskId, 1, start, end, Ct)).Created);
        Assert.Equal(1, (await maintenance.RequeueTaskAsync(task.TaskId, 1, clock.Now, end, Ct)).Created);
    }

    [Fact]
    public async Task LateReportRemainsInHistoryWithoutReplacingTheWinner()
    {
        var clock = new FixedTimeProvider(new(2026, 8, 1, 12, 0, 0, TimeSpan.Zero));
        await using var services = TestOutboxHost.Build(fixture.ConnectionString, "late_report", clock);
        var manager = services.GetRequiredService<IOutboxDeliveryManager>();
        await services.GetRequiredService<IOutboxBulkWriter>().InsertBulk(Batch(), Ct);
        clock.Now = clock.Now.AddMinutes(1);
        var first = TestOutboxHost.Filter("g1", "first", clock.Now);
        var stale = new IOutboxContextOperations<TestMessage>[1];
        var current = new IOutboxContextOperations<TestMessage>[1];
        Assert.Equal(1, await manager.RentDelivery<TestMessage>(stale, TimeSpan.FromMinutes(1), first, Ct));
        clock.Now = clock.Now.AddMinutes(2);
        var second = TestOutboxHost.Filter("g1", "second", clock.Now);
        Assert.Equal(1, await manager.RentDelivery<TestMessage>(current, TimeSpan.FromMinutes(1), second, Ct));
        current[0].Ok("winner");
        Assert.Equal(1, await manager.ReturnDelivery<TestMessage>(current, second, Ct));
        stale[0].Ok("late");
        Assert.Equal(0, await manager.ReturnDelivery<TestMessage>(stale, first, Ct));
        var tracker = services.GetRequiredService<IPgOutboxMessageTracker>();
        var trace = Assert.Single(await tracker.GetAsync("test-id", 1, cancellationToken: Ct));
        Assert.Equal("winner", Assert.Single(trace.Deliveries).StatusMessage);
        var history = await tracker.GetHistoryAsync("test-id", 1, cancellationToken: Ct);
        Assert.Equal(2, history.Count);
        Assert.Contains(history, h => h.StatusMessage == "late");
        Assert.Contains(history, h => h.StatusMessage == "winner");
    }

    [Fact]
    public async Task GroupSettlingDuringPreparationIsRequeuedExactlyOnceAlongsideOriginalGroup()
    {
        var clock = new FixedTimeProvider(new(2026, 8, 1, 12, 0, 0, TimeSpan.Zero));
        await using var services = TestOutboxHost.Build(fixture.ConnectionString, "late_group", clock);
        var manager = services.GetRequiredService<IOutboxDeliveryManager>();
        await services.GetRequiredService<IOutboxBulkWriter>().InsertBulk(Batch(), Ct);
        clock.Now = clock.Now.AddMinutes(1);
        async Task SettleAsync(string group)
        {
            var filter = TestOutboxHost.Filter(group, group, clock.Now);
            var buffer = new IOutboxContextOperations<TestMessage>[1];
            Assert.Equal(1, await manager.RentDelivery<TestMessage>(buffer, TimeSpan.FromMinutes(1), filter, Ct));
            buffer[0].Ok("done");
            Assert.Equal(1, await manager.ReturnDelivery<TestMessage>(buffer, filter, Ct));
        }
        await SettleAsync("g1");
        var key = OutboxScope.DefaultKey;
        var parts = new DuringPreparation(services.GetRequiredKeyedService<IOutboxPartRepository>(key), () => SettleAsync("g2"));
        var replay = new PgOutboxMessageMaintenance(fixture.DataSource,
            services.GetRequiredKeyedService<SqlOutboxBuilder>(key),
            services.GetRequiredKeyedService<PgOutboxStorageTablesProbe>(key), parts, clock);
        Assert.Equal(new PgRequeueResult(2, 0), await replay.RequeueAsync("test-id", 1, cancellationToken: Ct));
        clock.Now = clock.Now.AddMinutes(1);
        foreach (var group in new[] { "g1", "g2" })
        {
            var buffer = new IOutboxContextOperations<TestMessage>[2];
            Assert.Equal(1, await manager.RentDelivery<TestMessage>(buffer, TimeSpan.FromMinutes(1),
                TestOutboxHost.Filter(group, "replay", clock.Now), Ct));
        }
    }

    private sealed class DuringPreparation(IOutboxPartRepository inner, Func<Task> settle) : IOutboxPartRepository
    {
        private bool _settled;

        public async Task<int> EnsureTaskPartsAsync(IEnumerable<OutboxPartInfo> parts, CancellationToken cancellationToken)
        {
            int result = await inner.EnsureTaskPartsAsync(parts, cancellationToken);
            if (!_settled)
            {
                _settled = true;
                await settle();
            }
            return result;
        }

        public Task<int> EnsureMsgPartsAsync(IEnumerable<OutboxPartInfo> parts, CancellationToken cancellationToken)
            => throw new NotSupportedException();
        public Task<int> EnsureDeliveryPartsAsync(IEnumerable<OutboxPartInfo> parts, CancellationToken cancellationToken)
            => throw new NotSupportedException();
        public Task<int> EnsureErrorPartsAsync(IEnumerable<DateTimeOffset> dates, CancellationToken cancellationToken)
            => throw new NotSupportedException();
    }

    [Fact]
    public async Task WarmFreshPathHasTheSameCommandCountWithProtection()
    {
        var clock = new FixedTimeProvider(new(2026, 8, 1, 12, 0, 0, TimeSpan.Zero));
        async Task<int[]> Measure(bool protect)
        {
            await using var services = TestOutboxHost.Build(fixture.ConnectionString, protect ? "on_guard" : "off_guard", clock, protectMessages: protect);
            var writer = services.GetRequiredService<IOutboxBulkWriter>();
            var manager = services.GetRequiredService<IOutboxDeliveryManager>();
            var buffer = new IOutboxContextOperations<TestMessage>[1];
            using var root = new Activity("warm-path").Start();
            int commands = 0;
            using var listener = new ActivityListener
            {
                ShouldListenTo = s => s.Name == "Npgsql",
                Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllData,
                ActivityStarted = a =>
                {
                    if (a.TraceId == root.TraceId) Interlocked.Increment(ref commands);
                }
            };
            ActivitySource.AddActivityListener(listener);
            int[] counts = new int[3];
            for (int i = 0; i < 2; i++)
            {
                commands = 0;
                await writer.InsertBulk(Batch(), Ct);
                counts[0] = commands;
                clock.Now = clock.Now.AddMinutes(1);
                var filter = TestOutboxHost.Filter("fresh", $"tx-{i}", clock.Now);
                commands = 0;
                Assert.Equal(1, await manager.RentDelivery<TestMessage>(buffer, TimeSpan.FromMinutes(1), filter, Ct));
                counts[1] = commands;
                commands = 0;
                buffer[0].Ok("done");
                Assert.Equal(1, await manager.ReturnDelivery<TestMessage>(buffer, filter, Ct));
                counts[2] = commands;
            }
            TestValue.Required(TestContext.Current.TestOutputHelper).WriteLine($"SQL protected={protect} publish/rent/confirm {string.Join("/", counts)}");
            return counts;
        }
        var baseline = await Measure(false);
        var guarded = await Measure(true);
        Assert.True(baseline.Sum() > 0);
        Assert.Equal(baseline, guarded);
    }

    [Fact]
    public async Task ConcurrentReplayAndRetirementNeverDeliverAMissingOriginal()
    {
        var clock = new FixedTimeProvider(new(2026, 1, 31, 12, 0, 0, TimeSpan.Zero));
        var old = clock.Now;
        await using var services = TestOutboxHost.Build(fixture.ConnectionString, "race", clock, expireMessages: true);
        var manager = services.GetRequiredService<IOutboxDeliveryManager>();
        var tables = services.GetRequiredService<PgOutboxTableSettings>();
        var cleanup = services.GetRequiredKeyedService<IPartitionManager>(OutboxScope.DefaultKey);
        var replay = services.GetRequiredService<IPgOutboxMessageMaintenance>();
        await services.GetRequiredService<IOutboxBulkWriter>().InsertBulk(Batch(), Ct);
        clock.Now = clock.Now.AddMinutes(2);
        var filter = TestOutboxHost.Filter("g1", "original", clock.Now);
        var buffer = new IOutboxContextOperations<TestMessage>[1];
        Assert.Equal(1, await manager.RentDelivery<TestMessage>(buffer, TimeSpan.FromMinutes(1), filter, Ct));
        buffer[0].Ok("original");
        Assert.Equal(1, await manager.ReturnDelivery<TestMessage>(buffer, filter, Ct));
        clock.Now = clock.Now.AddDays(2);
        var request = replay.RequeueAsync("test-id", 1, fromDate: old, cancellationToken: Ct).AsTask();
        var run = cleanup.CleanAsync(tables.Message.TableName, Ct);
        await Task.WhenAll(request, run);
        var result = await request;
        var report = await run;
        if (report.Blocked > 0) report = await cleanup.CleanAsync(tables.Message.TableName, Ct);
        Assert.Equal(1, report.Dropped);
        Assert.Equal(1, result.Created + result.MessageExpired);
        Assert.Equal(0, await manager.RentDelivery<TestMessage>(buffer, TimeSpan.FromMinutes(1),
            TestOutboxHost.Filter("g1", "after", clock.Now), Ct));
        await using var db = await fixture.DataSource.OpenDbConnectionAsync(Ct);
        await using var cmd = new NpgsqlCommand($"SELECT count(*) FROM {tables.GetQualifiedTaskTableName()} WHERE delivery_status_code=410", db);
        Assert.Equal((long)result.Created, await cmd.ExecuteScalarAsync(Ct));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(100)]
    [InlineData(103)]
    [InlineData(104)]
    public async Task ExpirationFinalizesPrimaryTasksBeyondLookback(int status)
    {
        var clock = new FixedTimeProvider(new(2026, 1, 31, 12, 0, 0, TimeSpan.Zero));
        await using var services = TestOutboxHost.Build(fixture.ConnectionString, $"expired_{status}", clock, expireMessages: true);
        var manager = services.GetRequiredService<IOutboxDeliveryManager>();
        var tables = services.GetRequiredService<PgOutboxTableSettings>();
        var maintenance = services.GetRequiredKeyedService<IPartitionManager>(OutboxScope.DefaultKey);
        await services.GetRequiredService<IOutboxBulkWriter>().InsertBulk(Batch(), Ct);
        clock.Now = clock.Now.AddMinutes(2);
        var buffer = new IOutboxContextOperations<TestMessage>[1];
        var filter = TestOutboxHost.Filter("g1", "before", clock.Now);
        Assert.Equal(1, await manager.RentDelivery<TestMessage>(buffer, TimeSpan.FromMinutes(1), filter, Ct));
        await using var db = await fixture.DataSource.OpenDbConnectionAsync(Ct);
        await using var cmd = new NpgsqlCommand($"UPDATE {tables.GetQualifiedTaskTableName()} SET delivery_status_code={status}", db);
        Assert.Equal(1, await cmd.ExecuteNonQueryAsync(Ct));
        clock.Now = clock.Now.AddDays(40);
        var probe = services.GetRequiredService<IPgOutboxMessageMaintenance>();
        Assert.Equal(0, await probe.ExpireMissingAsync(1, "g1", 10, Ct));
        Assert.Equal(1, (await maintenance.CleanAsync(tables.Message.TableName, Ct)).Dropped);
        cmd.CommandText = $"UPDATE {tables.GetQualifiedTaskTableName()} SET task_lock_expires_on={clock.Now.AddMinutes(1).ToUnixTimeSeconds()}";
        Assert.Equal(1, await cmd.ExecuteNonQueryAsync(Ct));
        Assert.Equal(0, await probe.ExpireMissingAsync(1, "g1", 10, Ct));
        clock.Now = clock.Now.AddMinutes(2);
        Assert.Equal(0, await probe.ExpireMissingAsync(1, "other", 10, Ct));
        Assert.Equal(0, await probe.ExpireMissingAsync(2, "g1", 10, Ct));
        using var canceled = new CancellationTokenSource();
        canceled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => probe.ExpireMissingAsync(1, "g1", 10, canceled.Token).AsTask());
        Assert.Equal(1, await probe.ExpireMissingAsync(1, "g1", 10, Ct));
        Assert.Equal(0, await probe.ExpireMissingAsync(1, "g1", 10, Ct));
        filter = TestOutboxHost.Filter("g1", "after", clock.Now);
        Assert.Equal(0, await manager.RentDelivery<TestMessage>(buffer, TimeSpan.FromMinutes(1), filter, Ct));
        Assert.Equal(0, await manager.RentDelivery<TestMessage>(buffer, TimeSpan.FromMinutes(1), filter, Ct));
        cmd.CommandText = $"SELECT count(*) FROM {tables.GetQualifiedTaskTableName()} WHERE delivery_status_code=410";
        Assert.Equal(1L, await cmd.ExecuteScalarAsync(Ct));
        cmd.CommandText = $"SELECT count(*) FROM {tables.GetQualifiedDeliveryTableName()} WHERE delivery_status_code=410";
        Assert.Equal(1L, await cmd.ExecuteScalarAsync(Ct));
        Assert.False(DeliveryStatusCode.MessageExpired.IsWarning());
        Assert.True(DeliveryStatusCode.MessageExpired.IsError());
    }

    [Fact]
    public async Task ReusingTheSameBatchAcrossMidnightUsesTheWriterClock()
    {
        var clock = new FixedTimeProvider(new(2026, 1, 31, 23, 59, 59, TimeSpan.Zero));
        await using var services = TestOutboxHost.Build(fixture.ConnectionString, "midnight", clock);
        var writer = services.GetRequiredService<IOutboxBulkWriter>();
        var batch = Batch();
        long first = clock.Now.ToUnixTimeSeconds();
        await writer.InsertBulk(batch, Ct);
        clock.Now = clock.Now.AddSeconds(2);
        await writer.InsertBulk(batch, Ct);
        await using var db = await fixture.DataSource.OpenDbConnectionAsync(Ct);
        var t = services.GetRequiredService<PgOutboxTableSettings>();
        await using var cmd = new NpgsqlCommand($"SELECT msg_created_at,tableoid::oid FROM {t.GetQualifiedMsgTableName()} ORDER BY msg_seq", db);
        await using var rows = await cmd.ExecuteReaderAsync(Ct);
        Assert.True(await rows.ReadAsync(Ct));
        Assert.Equal(first, rows.GetInt64(0));
        uint original = rows.GetFieldValue<uint>(1);
        Assert.True(await rows.ReadAsync(Ct));
        Assert.Equal(first + 2, rows.GetInt64(0));
        Assert.NotEqual(original, rows.GetFieldValue<uint>(1));
    }

    [Fact]
    public async Task ConcurrentReplaysCreateIndependentTasksAndKeepHistory()
    {
        var clock = new FixedTimeProvider(new(2026, 1, 31, 12, 0, 0, TimeSpan.Zero));
        var old = clock.Now;
        await using var services = TestOutboxHost.Build(fixture.ConnectionString, "replay", clock);
        await using var replica = TestOutboxHost.Build(fixture.ConnectionString, "replay", clock);
        var writer = services.GetRequiredService<IOutboxBulkWriter>();
        var manager = services.GetRequiredService<IOutboxDeliveryManager>();
        var t = services.GetRequiredService<PgOutboxTableSettings>();
        var first = services.GetRequiredService<IPgOutboxMessageMaintenance>();
        var second = replica.GetRequiredService<IPgOutboxMessageMaintenance>();
        await writer.InsertBulk(Batch(), Ct);
        clock.Now = clock.Now.AddMinutes(2);
        var created = clock.Now.ToUnixTimeSeconds();
        var buffer = new IOutboxContextOperations<TestMessage>[1];
        var filter = TestOutboxHost.Filter("g1", "first", clock.Now) with { NowDate = old.AddDays(-40) };
        Assert.Equal(1, await manager.RentDelivery<TestMessage>(buffer, TimeSpan.FromMinutes(1), filter, Ct));
        buffer[0].Ok("original");
        Assert.Equal(1, await manager.ReturnDelivery<TestMessage>(buffer, filter with { NowDate = clock.Now }, Ct));
        await using var db = await fixture.DataSource.OpenDbConnectionAsync(Ct);
        async Task<long> Read(string query)
        {
            await using var cmd = new NpgsqlCommand(query, db);
            return Assert.IsType<long>(await cmd.ExecuteScalarAsync(Ct));
        }
        var tasks = t.GetQualifiedTaskTableName();
        var id = await Read($"SELECT task_id FROM {tasks}");
        var offset = await Read($"SELECT group_offset_seq FROM {t.GetQualifiedOffsetTableName()}");
        Assert.Equal(created, await Read($"SELECT task_created_at FROM {tasks}"));
        clock.Now = old.AddDays(40);
        // A constraint violation in the last INSERT must leave the original intact.
        async Task Execute(string query)
        {
            await using var cmd = new NpgsqlCommand(query, db);
            await cmd.ExecuteNonQueryAsync(Ct);
        }
        await Execute($"ALTER TABLE {tasks} ADD CONSTRAINT reject_replay CHECK (parent_task_id IS NULL)");
        var failure = await Assert.ThrowsAsync<PostgresException>(() =>
            first.RequeueTaskAsync(id, 1, old, cancellationToken: Ct).AsTask());
        Assert.Equal(PostgresErrorCodes.CheckViolation, failure.SqlState);
        Assert.Equal(0, await Read($"SELECT count(*) FROM {tasks} WHERE parent_task_id={id}"));
        await Execute($"ALTER TABLE {tasks} DROP CONSTRAINT reject_replay");
        var results = await Task.WhenAll(
            first.RequeueTaskAsync(id, 1, old, cancellationToken: Ct).AsTask(),
            second.RequeueAsync("test-id", 1, fromDate: old, cancellationToken: Ct).AsTask());
        Assert.Equal(2, results.Sum(x => x.Created));
        Assert.Equal(3, await Read($"SELECT count(*) FROM {tasks}"));
        Assert.Equal(1, await Read($"SELECT count(*) FROM {tasks} WHERE task_id={id} AND delivery_status_code=200"));
        long successor = await Read($"SELECT min(task_id) FROM {tasks} WHERE parent_task_id={id} AND task_created_at={clock.Now.ToUnixTimeSeconds()}");
        Assert.True(successor > id);
        Assert.Equal(2, await Read($"SELECT count(DISTINCT task_id) FROM {tasks} WHERE parent_task_id={id}"));
        clock.Now = clock.Now.AddDays(10);
        for (int attempt = 0; attempt < 2; attempt++)
        {
            var current = TestOutboxHost.Filter("g1", "replay", clock.Now);
            Assert.Equal(1, await manager.RentDelivery<TestMessage>(buffer, TimeSpan.FromMinutes(1), current, Ct));
            Assert.Equal("test-id", buffer[0].Payload.PayloadId);
            buffer[0].Ok("replayed");
            Assert.Equal(1, await manager.ReturnDelivery<TestMessage>(buffer, current, Ct));
        }
        Assert.Equal(3, await Read($"SELECT count(*) FROM {t.GetQualifiedDeliveryTableName()}"));
        Assert.Equal(offset, await Read($"SELECT group_offset_seq FROM {t.GetQualifiedOffsetTableName()}"));
        clock.Now = clock.Now.AddDays(1);
        Assert.Equal(1, (await first.RequeueAsync("test-id", 1, fromDate: old, cancellationToken: Ct)).Created);
        Assert.Equal(1, (await first.RequeueTaskAsync(successor, 1, old, cancellationToken: Ct)).Created);
        Assert.Equal(1, await Read($"SELECT count(*) FROM {tasks} WHERE parent_task_id={successor} AND task_id>{successor}"));
        long seq = await Read($"SELECT msg_seq FROM {tasks} WHERE task_id={id}");
        Assert.Equal(1, (await first.RequeueBySequenceAsync(seq, 1, fromDate: old, cancellationToken: Ct)).Created);
        Assert.Equal(4, await Read($"SELECT count(*) FROM {tasks} WHERE parent_task_id={id}"));
    }
}
