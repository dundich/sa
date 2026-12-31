using Npgsql;
using Sa.Data.PostgreSql;
using Sa.Data.PostgreSql.Fixture;
using Sa.Outbox.PostgreSql;
using Sa.Outbox.PostgreSql.Configuration;
using Sa.Outbox.PostgreSql.Partitional;
using Sa.Outbox.PostgreSql.Tracking;
using Sa.Partitional.PostgreSql;
using System.Diagnostics.Metrics;

namespace Sa.Outbox.PostgreSqlTests;

public sealed class CursorTests(PgDataSourceFixture fixture) : IClassFixture<PgDataSourceFixture>
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private sealed class Clock : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => DateTimeOffset.FromUnixTimeSeconds(1704067300);
    }

    [Fact]
    public void ProtectedMessagesRequireMatchingOrLongerTaskRetention()
    {
        var p = new PgOutboxPartitions();
        p.Message.ByMonth().DropAfter(TimeSpan.FromDays(30)).RequireCompletedDeliveries();
        p.Validate();
        p.TaskQueue.ByDay().ArchiveAfter(TimeSpan.FromDays(7)).ToSchema("cold");
        Assert.Throws<InvalidOperationException>(p.Validate);
    }

    [Fact]
    public void ProtectionIsExplicitAndIndependent()
    {
        var p = new PgOutboxPartitions();
        p.Message.ByDay().PreCreate(3).DropAfter(TimeSpan.Zero);
        p.TaskQueue.ByMonth().ArchiveAfter(TimeSpan.FromDays(3)).ToSchema("cold");
        Assert.False(p.ProtectMessages);
        Assert.False(p.ProtectTasks);
        p.Message.RequireCompletedDeliveries();
        Assert.True(p.ProtectMessages);
        Assert.False(p.ProtectTasks);
        p.TaskQueue.RequireCompletedTasks();
        Assert.True(p.ProtectTasks);
        p.Validate();
        p.Error.RequireCompletedTasks();
        Assert.Throws<InvalidOperationException>(p.Validate);
    }

    [Fact]
    public async Task ReadOnlyDiagnosticsAndRetirement()
    {
        var settings = new PgOutboxSettings();
        var tables = settings.TableSettings.WithSchema("public").UseBaseTableName("diag");
        var offsets = tables.GetQualifiedOffsetTableName();
        var messages = tables.GetQualifiedMsgTableName();
        var tasks = tables.GetQualifiedTaskTableName();
        var types = tables.GetQualifiedTypeTableName();
        OutboxRoute[] routes = [new("events", "Event", "g1"), new("events", "Event", "g2")];
        IOutboxCursorManager manager = new OutboxCursorManager(fixture.DataSource, settings, routes, new Clock());
        await using var connection = await fixture.DataSource.OpenDbConnectionAsync(Ct);
        async Task Execute(string sql)
        {
            await using var cmd = new NpgsqlCommand(sql, connection);
            await cmd.ExecuteNonQueryAsync(Ct);
        }
        await Execute($"""
            CREATE TABLE {offsets}(tenant_id int,consumer_group text,group_offset_seq bigint,group_updated_at timestamptz);
            INSERT INTO {offsets} VALUES(1,'g1',5,now()),(1,'g2',99,now()),(2,'g1',0,null);
            """);
        var light = Assert.IsType<OutboxCursor>(await manager.GetAsync(1, "g1", Ct));
        Assert.Null(light.PendingMessageCount);
        Assert.Null(await manager.GetAsync(1, "unknown", Ct));
        Assert.Equal(3, await manager.EnumerateAsync(Ct).CountAsync(Ct));
        var guard = new OutboxRetirementGuard(tables, routes, true);
        await Execute($"""
            CREATE TABLE {messages}(tenant_id int,msg_part text,msg_created_at bigint,msg_seq bigint,msg_payload_type bigint);
            INSERT INTO {messages} SELECT 1,'events',1704067200,i,42 FROM (VALUES(3),(99)) a(i);
            CREATE TABLE {types}(type_id bigint,type_name text);
            INSERT INTO {types} VALUES(42,'Event');
            {guard.SupportSql}
            """);
        var q = new OutboxCursorQuery { TenantId = 1, IncludeMessageCount = true, IncludeSequenceBounds = true };
        var first = Assert.IsType<OutboxCursor>(await manager.GetAsync(1, "g1", q, Ct));
        Assert.Equal(1, first.PendingMessageCount);
        Assert.Equal(3, first.FirstAvailableSequence);
        Assert.Equal(99, first.LastAvailableSequence);
        Assert.Null(first.PendingTaskCount);
        // A message-only age sample must work even before the task table is created.
        var sampler = Assert.IsType<OutboxCursorManager>(manager);
        var lag = await sampler.SampleAsync(new OutboxCursorQuery
        {
            TenantId = 1,
            IncludeMessageCount = true,
            IncludeLagAge = true
        }, false, Ct).ToArrayAsync(Ct);
        var pending = Assert.Single(lag, x => x.ConsumerGroup == "g1");
        Assert.Equal(1, pending.PendingMessageCount);
        Assert.Equal(TimeSpan.FromSeconds(100), pending.OldestPendingMessageAge);
        Assert.Null(pending.FirstAvailableSequence);
        var caughtUp = Assert.Single(lag, x => x.ConsumerGroup == "g2");
        Assert.Equal(0, caughtUp.PendingMessageCount);
        Assert.Null(caughtUp.OldestPendingMessageAge);
        await Execute($"""
            CREATE TABLE {tasks}(tenant_id int,msg_part text,msg_created_at bigint,msg_seq bigint,msg_payload_type bigint,
                consumer_group text, delivery_status_code int,delivery_id bigint,task_created_at bigint,task_id bigserial,parent_task_id bigint);
            INSERT INTO {tasks} SELECT m.*,grp,200,1,1704153600 FROM {messages} m CROSS JOIN (VALUES('g1'),('g2')) v(grp);
            UPDATE {tasks} SET delivery_status_code=103,task_created_at=1704067220 WHERE msg_seq=3 AND consumer_group='g1';
            """);
        var page = await manager.EnumerateAsync(q with { IncludeTaskCount = true, IncludeLagAge = true }, Ct).ToArrayAsync(Ct);
        Assert.Equal(2, page.Length);
        var g1 = Assert.Single(page, x => x.ConsumerGroup == "g1");
        Assert.Equal(1, g1.PendingTaskCount);
        Assert.Equal(TimeSpan.FromSeconds(80), g1.OldestPendingTaskAge);
        Assert.Equal(TimeSpan.FromSeconds(100), g1.OldestPendingMessageAge);
        var g2 = Assert.Single(page, x => x.ConsumerGroup == "g2");
        Assert.Equal(0, g2.PendingMessageCount);
        Assert.Null(g2.OldestPendingTaskAge);
        await Execute($"""
            INSERT INTO {types} VALUES(43,'Other');
            INSERT INTO {messages} VALUES(1,'other',1704067210,110,43);
            INSERT INTO {tasks} SELECT m.*,'g1',104,1,1704067210 FROM {messages} m WHERE msg_seq=110;
            """);
        IOutboxCursorManager multi = new OutboxCursorManager(fixture.DataSource, settings,
            [.. routes, new("other", "Other", "g1")], new Clock());
        var details = q with { IncludeTaskCount = true, IncludeLagAge = true };
        var combined = Assert.Single(await multi.EnumerateAsync(details, Ct).ToListAsync(Ct), x => x.ConsumerGroup == "g1");
        var sample = await Assert.IsType<OutboxCursorManager>(multi)
            .SampleAsync(new OutboxCursorQuery(), true, Ct).ToArrayAsync(Ct);
        Assert.Equal(combined.OldestPendingTaskAge,
            Assert.Single(sample, x => x.TenantId == 1 && x.ConsumerGroup == "g1").OldestPendingTaskAge);
        Assert.All(sample.Where(x => x.TenantId != 1 || x.ConsumerGroup != "g1"),
            x => Assert.Null(x.OldestPendingTaskAge));
        Assert.Equal(combined, await multi.GetAsync(1, "g1", details, Ct));
        Assert.Equal(2, combined.PendingMessageCount);
        Assert.Equal(2, combined.PendingTaskCount);
        Assert.Equal(3, combined.FirstAvailableSequence);
        Assert.Equal(110, combined.LastAvailableSequence);
        Assert.Equal(TimeSpan.FromSeconds(100), combined.OldestPendingMessageAge);
        Assert.Equal(TimeSpan.FromSeconds(90), combined.OldestPendingTaskAge);
        await Execute($"DELETE FROM {tasks} WHERE msg_seq=110; DELETE FROM {messages} WHERE msg_seq=110");
        var part = new PartByRangeInfo
        {
            Id = messages,
            RootTableName = messages,
            PartBy = PgPartBy.Day,
            PartValues = new StrOrNum[] { 1,
            "events" },
            FromDate = DateTimeOffset.FromUnixTimeSeconds(1704067200)
        };
        async Task<string> Check(bool plan)
        {
            await using var tx = await fixture.DataSource.BeginTransactionAsync(Ct);
            var result = await guard.EvaluateAsync(new(tx, messages, part, plan), Ct);
            return result.Reason;
        }
        using (var listener = new MeterListener())
        {
            int durations = 0, skips = 0;
            listener.InstrumentPublished = (instrument, current) =>
            {
                if (instrument.Meter.Name == PgOutboxMetrics.RetentionMeterName)
                    current.EnableMeasurementEvents(instrument);
            };
            listener.SetMeasurementEventCallback<double>((_, _, _, _) =>
            {
                Interlocked.Increment(ref durations);
                throw new IOException("duration");
            });
            listener.SetMeasurementEventCallback<long>((_, _, _, _) =>
            {
                Interlocked.Increment(ref skips);
                throw new IOException("skipped");
            });
            listener.Start();
            Assert.Equal("unfinished_task", await Check(true));
            Assert.True(durations > 0);
            Assert.True(skips > 0);
        }
        await Execute($"UPDATE {tasks} SET delivery_status_code=200");
        Assert.Equal("missing_route_or_offset", await Check(false));
        await Execute($"UPDATE {offsets} SET group_offset_seq=99 WHERE tenant_id=1");
        Assert.Equal("complete", await Check(true));
        await using (var writer = await connection.BeginTransactionAsync(Ct))
        {
            await Execute($"UPDATE {tasks} SET delivery_status_code=104 WHERE msg_seq=99");
            Assert.Equal("lock", await Check(false));
            await writer.CommitAsync(Ct);
        }
        Assert.Equal("unfinished_task", await Check(false));
        await Execute($"DELETE FROM {tasks} WHERE msg_seq=99");
        Assert.Equal("missing_task", await Check(false));
        await Execute($"UPDATE {offsets} SET group_offset_seq=5 WHERE tenant_id=1 AND consumer_group='g1'");
        await using (var tx = await fixture.DataSource.BeginTransactionAsync(Ct))
        {
            await using var drop = new NpgsqlCommand($"TRUNCATE {messages}", tx.Connection, tx.Transaction);
            await drop.ExecuteNonQueryAsync(Ct);
            await tx.CommitAsync(Ct);
        }
        var after = Assert.IsType<OutboxCursor>(await manager.GetAsync(1, "g1", q, Ct));
        Assert.Null(after.FirstAvailableSequence);
        Assert.Null(after.LastAvailableSequence);
        Assert.Equal(5, after.Offset);
        Assert.Equal(0, after.PendingMessageCount);
        using var cancel = new CancellationTokenSource();
        cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await manager.EnumerateAsync(cancel.Token).CountAsync(cancel.Token));
    }
}
