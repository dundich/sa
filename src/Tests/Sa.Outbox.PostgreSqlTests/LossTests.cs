using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Sa.Data.PostgreSql.Fixture;
using Sa.Outbox.Delivery;
using Sa.Outbox.PlugServices;
using Sa.Outbox.PostgreSql;
using Sa.Outbox.PostgreSql.Configuration;
using Sa.Outbox.PostgreSql.Services.Plug;
using Sa.Partitional.PostgreSql;

namespace Sa.Outbox.PostgreSqlTests;

public sealed class LossTests(PgDataSourceFixture fixture) : IClassFixture<PgDataSourceFixture>
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private sealed class Consumer : IBatchConsumer<TestMessage>
    {
        public ValueTask ConsumeAsync(OutboxConsumerSettings settings, OutboxMessageFilter filter,
            ReadOnlyMemory<IOutboxContextOperations<TestMessage>> messages, CancellationToken cancellationToken)
            => ValueTask.CompletedTask;
    }

    private sealed class Veto : IPartitionCleanupGuard
    {
        internal bool Deny { get; set; }
        public ValueTask<PartitionCleanupDecision> EvaluateAsync(PartitionCleanupContext context, CancellationToken cancellationToken)
            => ValueTask.FromResult(new PartitionCleanupDecision(!Deny, "test"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SweepFindsOrphansAfterLastMessageRetiresAndRespectsExplicitTenants(bool automatic)
    {
        var clock = new FixedTimeProvider(new(2026, 8, 1, 12, 0, 0, TimeSpan.Zero));
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<TimeProvider>(clock);
        services.AddSaOutbox(b =>
        {
            if (!automatic) b.WithTenants((_, tenants) => tenants.WithTenantIds(2));
            b.WithDeliveries(d => d.AddBatchConsumer<Consumer, TestMessage>("g1"));
        }).AddSaOutboxUsingPostgreSql(pg => pg.WithDataSource(ds => ds.Options(o => o.Configure(s => s.ConnectionString = fixture.ConnectionString)))
            .WithMessageSerializer(_ => OutboxMessageSerializer.Instance)
            .WithSchema(automatic ? "orphan_auto" : "orphan_explicit")
            .WithPartitions(p =>
            {
                p.Message.DropAfter(TimeSpan.Zero);
                p.TaskQueue.DropAfter(TimeSpan.Zero).RequireCompletedTasks();
            }));
        await using var provider = services.BuildServiceProvider();
        var worker = new MissingOriginalWorker(provider, OutboxScope.DefaultKey, clock);
        await worker.SweepAsync(Ct);
        var manager = provider.GetRequiredKeyedService<IPartitionManager>(OutboxScope.DefaultKey);
        var tables = provider.GetRequiredService<PgOutboxTableSettings>();
        await TestOutboxHost.PublishAsync(provider, new[] { new TestMessage { PayloadId = "orphan", TenantId = 1 } },
            m => m.PayloadId, 1, "root", clock.Now, Ct);
        clock.Now = clock.Now.AddMinutes(1);
        var buffer = new IOutboxContextOperations<TestMessage>[1];
        var filter = TestOutboxHost.Filter("g1", "abandoned", clock.Now, part: "root");
        Assert.Equal(1, await provider.GetRequiredService<IOutboxDeliveryManager>()
            .RentDelivery<TestMessage>(buffer, TimeSpan.FromMinutes(1), filter, Ct));
        clock.Now = clock.Now.AddDays(40);
        Assert.True((await manager.CleanAsync(tables.Message.TableName, Ct)).Dropped > 0);
        Assert.Empty(await provider.GetRequiredService<IOutboxTenantDetector>().GetTenantIdsAsync(Ct));
        await worker.SweepAsync(Ct);
        await worker.SweepAsync(Ct);
        await using var db = await fixture.DataSource.OpenDbConnectionAsync(Ct);
        await using var cmd = new NpgsqlCommand($"SELECT delivery_status_code::int FROM {tables.GetQualifiedTaskTableName()}", db);
        var expected = automatic ? DeliveryStatusCode.MessageExpired : DeliveryStatusCode.Processing;
        Assert.Equal((int)expected, await cmd.ExecuteScalarAsync(Ct));
        await manager.CleanAsync(tables.TaskQueue.TableName, Ct);
        Assert.Equal(automatic ? null : (int?)expected, await cmd.ExecuteScalarAsync(Ct));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CursorAndLossesUseLiveLookbackAndLoaderFloorWithoutReconfiguring(bool withinFloor)
    {
        var clock = new FixedTimeProvider(new(2026, 8, 15, 12, 0, 0, TimeSpan.Zero));
        var old = clock.Now.AddDays(-3);
        int calls = 0;
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<TimeProvider>(clock);
        services.AddSaOutbox(b => b.WithTenants((_, tenants) => tenants.WithTenantIds(1))
            .WithDeliveries(d => d.AddBatchConsumer<Consumer, TestMessage>("g1", (_, settings) =>
            {
                calls++;
                settings.WithLookbackInterval(TimeSpan.FromDays(1));
            })))
            .AddSaOutboxUsingPostgreSql(pg => pg.WithDataSource(ds => ds.Options(o => o.Configure(s => s.ConnectionString = fixture.ConnectionString)))
                .WithMessageSerializer(_ => OutboxMessageSerializer.Instance)
                .WithSchema(withinFloor ? "floor_included" : "floor_date")
                .WithPartitions(p => p.Message.TrackLosses().DropAfter(TimeSpan.Zero)));
        await using var provider = services.BuildServiceProvider();
        var consumers = provider.GetRequiredService<IOutboxConsumerManager>();
        var manager = provider.GetRequiredKeyedService<IPartitionManager>(OutboxScope.DefaultKey);
        var cursors = provider.GetRequiredKeyedService<IOutboxCursorManager>(OutboxScope.DefaultKey);
        var tables = provider.GetRequiredService<PgOutboxTableSettings>();
        var floors = provider.GetRequiredService<PgOutboxSettings>().ConsumeSettings;
        floors.WithMinOffset("g1", withinFloor ? old : old.AddSeconds(1));
        await manager.MigrateAsync([old], Ct);
        await using var db = await fixture.DataSource.OpenDbConnectionAsync(Ct);
        await using var cmd = new NpgsqlCommand($"""
            INSERT INTO {tables.GetQualifiedTypeTableName()} VALUES(42,'TestMessage');
            INSERT INTO {tables.GetQualifiedMsgTableName()}(tenant_id,msg_part,msg_payload_type,msg_created_at,msg_payload)
                VALUES(1,'root',42,@created,'');
            INSERT INTO {tables.GetQualifiedOffsetTableName()}(tenant_id,consumer_group,group_offset_seq) VALUES(1,'g1',0);
            """, db);
        cmd.Parameters.AddWithValue("created", old.ToUnixTimeSeconds());
        await cmd.ExecuteNonQueryAsync(Ct);

        var query = new OutboxCursorQuery { IncludeMessageCount = true };
        Assert.Equal(0L, TestValue.Required((await cursors.GetAsync(1, "g1", query, Ct))).PendingMessageCount);
        consumers.Apply("g1", s => s with { LookbackInterval = TimeSpan.FromDays(7) });
        Assert.Equal(withinFloor ? 1L : 0L, TestValue.Required((await cursors.GetAsync(1, "g1", query, Ct))).PendingMessageCount);
        await new MissingOriginalWorker(provider, OutboxScope.DefaultKey, clock).SweepAsync(Ct);
        Assert.Equal(1, calls);
        Assert.Equal(1, (await manager.CleanAsync(tables.Message.TableName, Ct)).Dropped);
        var reader = provider.GetRequiredKeyedService<IOutboxLossReader>(OutboxScope.DefaultKey);
        var losses = await reader.EnumerateAsync(cancellationToken: Ct).ToListAsync(Ct);
        if (withinFloor) Assert.Equal("not_created", Assert.Single(losses).Reason);
        else Assert.Empty(losses);
    }

    [Fact]
    public async Task FractionalLookbackUsesTheSameSecondForLoadingCursorsAndLosses()
    {
        var midnight = new DateTimeOffset(2026, 8, 15, 0, 0, 0, TimeSpan.Zero);
        var clock = new FixedTimeProvider(midnight.AddHours(1));
        var lookback = TimeSpan.FromMilliseconds(1500);
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<TimeProvider>(clock);
        services.AddSaOutboxUsingPostgreSql(pg => pg.WithConnectionString(fixture.ConnectionString)
            .WithSchema("fractional_lookback")
            .WithMessageSerializer(_ => OutboxMessageSerializer.Instance)
            .WithPartitions(p => p.Message.TrackLosses().DropAfter(TimeSpan.Zero)),
            b => b.WithTenants((_, tenants) => tenants.WithTenantIds(1))
                .WithDeliveries(d => d
                    .AddReader<TestMessage>("load", (_, s) => s.WithLookbackInterval(lookback))
                    .AddReader<TestMessage>("pending", (_, s) => s.WithLookbackInterval(lookback))));
        await using var provider = services.BuildServiceProvider();
        var delivery = provider.GetRequiredService<IOutboxDeliveryManager>();
        var buffer = new IOutboxContextOperations<TestMessage>[2];
        var pending = TestOutboxHost.Filter("pending", "initialize", clock.Now, part: "root", lookback: lookback);
        Assert.Equal(0, await delivery.RentDelivery<TestMessage>(buffer, TimeSpan.FromMinutes(1), pending, Ct));

        // The loader stores the lower bound 23:59:58.500 as Unix second 23:59:58.
        foreach (int seconds in new[] { 3, 2 })
        {
            await TestOutboxHost.PublishAsync(provider, new[] { new TestMessage { PayloadId = $"t{seconds}", TenantId = 1 } },
                m => m.PayloadId, 1, "root", midnight.AddSeconds(-seconds), Ct);
        }
        var load = TestOutboxHost.Filter("load", "read", clock.Now, part: "root", lookback: lookback);
        Assert.Equal(1, await delivery.RentDelivery<TestMessage>(buffer, TimeSpan.FromMinutes(1), load, Ct));
        Assert.Equal("t2", buffer[0].PayloadId);

        var cursors = provider.GetRequiredKeyedService<IOutboxCursorManager>(OutboxScope.DefaultKey);
        var query = new OutboxCursorQuery { IncludeMessageCount = true, IncludeLagAge = true };
        var cursor = TestValue.Required(await cursors.GetAsync(1, "pending", query, Ct));
        Assert.Equal(1L, cursor.PendingMessageCount);
        Assert.Equal(clock.Now - midnight.AddSeconds(-2), cursor.OldestPendingMessageAge);

        var partitions = provider.GetRequiredKeyedService<IPartitionManager>(OutboxScope.DefaultKey);
        var tables = provider.GetRequiredService<PgOutboxTableSettings>();
        Assert.True((await partitions.CleanAsync(tables.Message.TableName, Ct)).Dropped > 0);
        var reader = provider.GetRequiredKeyedService<IOutboxLossReader>(OutboxScope.DefaultKey);
        var losses = await reader.EnumerateAsync(new(ConsumerGroup: "pending"), Ct).ToListAsync(Ct);
        Assert.Equal(1L, Assert.Single(losses, row => row.Reason == "not_created").LostCount);
        Assert.Equal(1L, Assert.Single(losses, row => row.Reason == "outside_lookback").LostCount);
    }

    [Fact]
    public async Task OnlyProtectionOrLossTrackingRegistersRoutes()
    {
        await using var db = await fixture.DataSource.OpenDbConnectionAsync(Ct);
        bool switched = false;
        foreach (string mode in new[] { "basic", "lost", "message", "queue", "trackmessage", "trackqueue", "switch", "basic" })
        {
            string schema = "routes_" + (mode == "switch" ? "basic" : mode);
            var services = new ServiceCollection();
            services.AddLogging();
            services.AddSaOutbox(b => b.WithTenants((_, tenants) => tenants.WithTenantIds(1))
                .WithDeliveries(d => d.AddBatchConsumer<Consumer, TestMessage>("g1")))
                .AddSaOutboxUsingPostgreSql(pg => pg.WithDataSource(ds => ds.Options(o => o.Configure(s => s.ConnectionString = fixture.ConnectionString)))
                    .WithMessageSerializer(_ => OutboxMessageSerializer.Instance)
                    .WithSchema(schema)
                    .WithPartitions(p =>
                    {
                        if (mode == "lost") p.Lost.ByMonth().PreCreate(1);
                        if (mode == "message") p.Message.RequireCompletedDeliveries();
                        if (mode == "queue") p.TaskQueue.RequireCompletedTasks();
                        if (mode is "trackmessage" or "switch") p.Message.TrackLosses();
                        if (mode == "trackqueue") p.TaskQueue.TrackLosses();
                    }));
            await using var provider = services.BuildServiceProvider();
            var manager = provider.GetRequiredKeyedService<IPartitionManager>(OutboxScope.DefaultKey);
            await manager.MigrateAsync([TimeProvider.System.GetUtcNow()], Ct);
            await using var cmd = new NpgsqlCommand($"SELECT to_regclass('{schema}.__sa_outbox_routes') IS NOT NULL", db);
            bool registered = (bool)TestValue.Required((await cmd.ExecuteScalarAsync(Ct)));
            Assert.Equal(mode is not ("basic" or "lost") || switched, registered);
            if (mode == "switch") switched = true;
            if (!registered) continue;
            cmd.CommandText = $"SELECT count(*) FROM {schema}.__sa_outbox_routes WHERE grp='g1'";
            Assert.Equal(1L, await cmd.ExecuteScalarAsync(Ct));
        }
    }

    [Fact]
    public async Task ModuleRetiresMessageBeforePrimaryTasksEvenWithoutTaskProtection()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSaOutbox(b => b.WithTenants((_, tenants) => tenants.WithTenantIds(1))
            .WithDeliveries(d => d.AddBatchConsumer<Consumer, TestMessage>("g1")))
            .AddSaOutboxUsingPostgreSql(pg => pg.WithDataSource(ds => ds.Options(o => o.Configure(s => s.ConnectionString = fixture.ConnectionString)))
                .WithMessageSerializer(_ => OutboxMessageSerializer.Instance)
                .WithSchema("retire_order")
                .WithPartitions(p =>
                {
                    p.Message.ByMonth().DropAfter(TimeSpan.Zero).RequireCompletedDeliveries();
                    p.TaskQueue.ByDay().ArchiveAfter(TimeSpan.Zero).ToSchema("order_archive");
                }));
        await using var provider = services.BuildServiceProvider();
        var manager = provider.GetRequiredKeyedService<IPartitionManager>(OutboxScope.DefaultKey);
        var tables = provider.GetRequiredService<PgOutboxTableSettings>();
        await manager.MigrateAsync([DateTimeOffset.FromUnixTimeSeconds(1704067200)], Ct);
        await using var db = await fixture.DataSource.OpenDbConnectionAsync(Ct);
        await using var seed = new NpgsqlCommand($"""
            INSERT INTO {tables.GetQualifiedTypeTableName()} VALUES(42,'TestMessage');
            INSERT INTO {tables.GetQualifiedMsgTableName()}(tenant_id,msg_part,msg_payload_type,msg_created_at,msg_payload)
                VALUES(1,'root',42,1704067200,'');
            INSERT INTO {tables.GetQualifiedOffsetTableName()}(tenant_id,consumer_group,group_offset_seq) VALUES(1,'g1',1);
            INSERT INTO {tables.GetQualifiedTaskTableName()}(tenant_id,consumer_group,msg_seq,msg_part,msg_payload_type,
                msg_created_at,task_created_at,delivery_status_code,delivery_id)
                SELECT 1,'g1',msg_seq,msg_part,msg_payload_type,msg_created_at,1704067200,200,1
                FROM {tables.GetQualifiedMsgTableName()};
            """, db);
        await seed.ExecuteNonQueryAsync(Ct);
        Assert.Equal(1, (await manager.CleanAsync(tables.TaskQueue.TableName, Ct)).Blocked);
        var result = await manager.CleanAsync(Ct);
        Assert.Equal(1, result.Dropped);
        Assert.Equal(1, result.Archived);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SummariesCommitOnceAndExpireByDetection(bool messageFirst)
    {
        var clock = new FixedTimeProvider(new(2026, 8, 15, 0, 0, 0, TimeSpan.Zero));
        var veto = new Veto();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<TimeProvider>(clock);
        services.AddKeyedSingleton<IPartitionCleanupGuard>(OutboxScope.DefaultKey, veto);
        services.AddSaOutbox(b => b.WithTenants((_, tenants) => tenants.WithTenantIds(1))
            .WithDeliveries(d => d.AddBatchConsumer<Consumer, TestMessage>("g1")))
            .AddSaOutboxUsingPostgreSql(pg => pg.WithDataSource(ds => ds.Options(o => o.Configure(s => s.ConnectionString = fixture.ConnectionString)))
                .WithMessageSerializer(_ => OutboxMessageSerializer.Instance)
                .WithSchema(messageFirst ? "lost_m" : "lost_q")
                .WithPartitions(p =>
                {
                    p.Message.ByDay().TrackLosses().ArchiveAfter(TimeSpan.Zero).ToSchema(messageFirst ? "cold_m" : "cold_q");
                    p.TaskQueue.ByDay().TrackLosses().DropAfter(TimeSpan.Zero);
                    p.LostTableName = "loss_log";
                    p.Lost.ByMonth().PreCreate(1).DropAfter(TimeSpan.FromDays(90));
                }));
        await using var provider = services.BuildServiceProvider();
        var tables = provider.GetRequiredService<PgOutboxTableSettings>();
        var manager = provider.GetRequiredKeyedService<IPartitionManager>(OutboxScope.DefaultKey);
        var reader = provider.GetRequiredKeyedService<IOutboxLossReader>(OutboxScope.DefaultKey);
        var old = DateTimeOffset.FromUnixTimeSeconds(1704067200);
        await manager.MigrateAsync([old], Ct);
        await using var db = await fixture.DataSource.OpenDbConnectionAsync(Ct);
        await using var cmd = new NpgsqlCommand($"""
            INSERT INTO {tables.GetQualifiedTypeTableName()} VALUES(42,'TestMessage');
            INSERT INTO {tables.GetQualifiedMsgTableName()}(tenant_id,msg_part,msg_payload_type,msg_created_at,msg_payload)
                SELECT 1,'root',42,1704067200,'' FROM generate_series(1,5);
            INSERT INTO {tables.GetQualifiedOffsetTableName()}(tenant_id,consumer_group,group_offset_seq) VALUES(1,'g1',3);
            INSERT INTO {tables.GetQualifiedTaskTableName()}(tenant_id,consumer_group,msg_seq,msg_part,msg_payload_type,
                msg_created_at,task_created_at,delivery_status_code,delivery_id)
                SELECT 1,'g1',msg_seq,msg_part,msg_payload_type,msg_created_at,msg_created_at,
                    CASE msg_seq WHEN 1 THEN 200 WHEN 2 THEN 104 ELSE 0 END,1
                FROM {tables.GetQualifiedMsgTableName()} WHERE msg_seq<=3;
            INSERT INTO {tables.GetQualifiedTaskTableName()}(tenant_id,consumer_group,msg_seq,msg_part,msg_payload_type,
                msg_created_at,task_created_at,parent_task_id)
                SELECT tenant_id,consumer_group,msg_seq,msg_part,msg_payload_type,msg_created_at,task_created_at,task_id
                FROM {tables.GetQualifiedTaskTableName()} WHERE msg_seq=1
            """, db);
        await cmd.ExecuteNonQueryAsync(Ct);
        string first = messageFirst ? tables.Message.TableName : tables.TaskQueue.TableName;
        string second = messageFirst ? tables.TaskQueue.TableName : tables.Message.TableName;
        Assert.Single(await manager.PlanCleanupAsync(first, Ct).ToListAsync(Ct));
        Assert.Empty(await reader.EnumerateAsync(cancellationToken: Ct).ToListAsync(Ct));
        veto.Deny = true;
        Assert.Equal(1, (await manager.CleanAsync(first, Ct)).Blocked);
        Assert.Empty(await reader.EnumerateAsync(cancellationToken: Ct).ToListAsync(Ct));
        veto.Deny = false;
        await manager.CleanAsync(first, Ct);
        await manager.CleanAsync(second, Ct);
        await manager.CleanAsync(first, Ct);
        var rows = await reader.EnumerateAsync(new(TenantId: 1), Ct).ToListAsync(Ct);
        Assert.Equal(3, rows.Count);
        Assert.Contains(rows, x => x.Reason == "replay_removed" && x.LostCount == 1);
        Assert.Equal(5, rows.Sum(x => x.LostCount));
        Assert.Contains(rows, x => x.Reason == (messageFirst ? "message_removed" : "task_removed") && x.LostCount == 2);
        Assert.Contains(rows, x => x.Reason == "outside_lookback" && x.LostCount == 2);
        Assert.All(rows, x => Assert.Equal(clock.Now, x.DetectedAt));
        var after = clock.Now.AddTicks(1);
        Assert.Equal(3, await reader.EnumerateAsync(new(From: clock.Now, Until: after), Ct).CountAsync(Ct));
        Assert.Empty(await reader.EnumerateAsync(new(From: after), Ct).ToListAsync(Ct));
        Assert.Empty(await reader.EnumerateAsync(new(Until: clock.Now), Ct).ToListAsync(Ct));
        Assert.Empty(await reader.EnumerateAsync(new(TenantId: 2), Ct).ToListAsync(Ct));
        using var cancel = new CancellationTokenSource();
        cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
            await reader.EnumerateAsync(cancellationToken: cancel.Token).CountAsync(cancel.Token));
        await manager.CleanAsync("loss_log", Ct);
        Assert.Equal(3, await reader.EnumerateAsync(cancellationToken: Ct).CountAsync(Ct));
        clock.Now = clock.Now.AddMonths(6);
        Assert.Equal(1, (await manager.CleanAsync("loss_log", Ct)).Dropped);
        Assert.Empty(await reader.EnumerateAsync(cancellationToken: Ct).ToListAsync(Ct));
    }
}
