using Npgsql;
using Sa.Data.PostgreSql;
using Sa.Data.PostgreSql.Fixture;
using Sa.Outbox.PostgreSql.Configuration;
using Sa.Outbox.PostgreSql.Partitional;
using Sa.Partitional.PostgreSql;
using System.Diagnostics;

namespace Sa.Outbox.PostgreSqlTests;

public sealed class CleanupScaleTests(PgDataSourceFixture fixture) : IClassFixture<PgDataSourceFixture>
{
    private static string LegacyIndex(PgOutboxTableSettings settings)
    {
        var task = settings.TaskQueue;
        var t = task.Fields;
        return $"""
            CREATE INDEX IF NOT EXISTS {("ix_" + task.TableName + "_unfinished").QuoteDerivedIdentifier()}
              ON {settings.GetQualifiedTaskTableName()} ({t.MsgCreatedAt})
              WHERE {OutboxRetirementGuard.Incomplete(settings, "")};
            """;
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private static void Print(string value) => TestValue.Required(TestContext.Current.TestOutputHelper).WriteLine(value);

    private readonly PgOutboxTableSettings _settings = new PgOutboxTableSettings().WithSchema("public").UseBaseTableName("bench");
    private static readonly PartByRangeInfo Leaf = new()
    {
        Id = "public.bench_leaf",
        RootTableName = "public.bench_msg",
        PartBy = PgPartBy.Day,
        FromDate = DateTimeOffset.FromUnixTimeSeconds(1704067200),
        PartValues = new StrOrNum[] { 1, "events" }
    };

    private static readonly OutboxRoute[] Routes = [new("events", "Event", "g1"), new("events", "Event", "g2")];

    private async Task RunSqlAsync(string sql, string label = "")
    {
        await using var connection = await fixture.DataSource.OpenDbConnectionAsync(Ct);
        await using var cmd = new NpgsqlCommand(sql, connection) { CommandTimeout = 240 };
        var sw = Stopwatch.StartNew();
        var result = await cmd.ExecuteScalarAsync(Ct);
        if (label.Length > 0) Print(FormattableString.Invariant($"MEASURE {label} {sw.Elapsed.TotalMilliseconds:F3} ms {result}"));
    }

    private async Task CheckAsync(OutboxRetirementGuard guard, string expected, bool ddl = false)
    {
        await using var tx = await fixture.DataSource.BeginTransactionAsync(Ct);
        await using var cmd = new NpgsqlCommand(null, tx.Connection, tx.Transaction) { CommandTimeout = 240 };
        var timer = Stopwatch.StartNew();
        if (ddl) await guard.LockAsync(cmd, Ct);
        double wait = ddl ? timer.Elapsed.TotalMilliseconds : 0;
        timer.Restart();
        var actual = await guard.MessagesAsync(cmd, Leaf.Id, Leaf, false, Ct);
        double check = timer.Elapsed.TotalMilliseconds;
        Print(FormattableString.Invariant($"MEASURE {actual} {check:F3} lock {wait:F3}"));
        Assert.Equal(expected, actual);
        if (ddl)
        {
            timer.Restart();
            cmd.CommandText = $"DROP TABLE {Leaf.Id}";
            await cmd.ExecuteNonQueryAsync(Ct);
            Print(FormattableString.Invariant($"MEASURE ddl {timer.Elapsed.TotalMilliseconds:F3}"));
            await tx.RollbackAsync(Ct);
        }
        else
        {
            await tx.CommitAsync(Ct);
        }
    }

    private async Task ExplainAsync(OutboxRetirementGuard guard, string sql)
    {
        await using var connection = await fixture.DataSource.OpenDbConnectionAsync(Ct);
        await using var cmd = new NpgsqlCommand("EXPLAIN (ANALYZE, BUFFERS) " + sql, connection) { CommandTimeout = 240 };
        guard.Bind(cmd, Leaf.Id, Leaf);
        await using var reader = await cmd.ExecuteReaderAsync(Ct);
        while (await reader.ReadAsync(Ct)) Print("PLAN " + reader.GetString(0));
    }

    [Fact(Explicit = true)]
    public async Task Million()
    {
        var guard = new OutboxRetirementGuard(_settings, Routes, true);
        string message = _settings.GetQualifiedMsgTableName();
        string tasks = _settings.GetQualifiedTaskTableName();
        string offsets = _settings.GetQualifiedOffsetTableName();
        await RunSqlAsync($"""
            SELECT version()||' work_mem='||current_setting('work_mem')||' shared_buffers='||current_setting('shared_buffers');
            CREATE TABLE {message} (tenant_id int, msg_part text, msg_created_at bigint, msg_seq bigint,
                msg_id uuid, msg_payload_type bigint, payload bytea) PARTITION BY RANGE(msg_created_at);
            CREATE TABLE {Leaf.Id} PARTITION OF {message} FOR VALUES FROM (1704067200) TO (1704153600);
            CREATE TABLE {tasks} (tenant_id int, msg_part text, msg_created_at bigint, msg_seq bigint, msg_id uuid,
                msg_payload_type bigint, consumer_group text, delivery_status_code int, delivery_id bigint, task_created_at bigint, task_id bigint)
                PARTITION BY RANGE(task_created_at);
            CREATE TABLE task_later PARTITION OF {tasks} FOR VALUES FROM (1704153600) TO (1704240000);
            CREATE TABLE {_settings.GetQualifiedTypeTableName()} (type_id bigint, type_name text);
            INSERT INTO {_settings.GetQualifiedTypeTableName()} VALUES (42,'Event');
            CREATE TABLE {offsets} (tenant_id int, consumer_group text, group_offset_seq bigint);
            INSERT INTO {offsets} VALUES (1,'g1',1000000),(1,'g2',1000000);
            {guard.SupportSql}
            """, "environment");
        await RunSqlAsync($"""
            INSERT INTO {message} SELECT 1,'events',1704067200+i%86400,i,gen_random_uuid(),42,
                convert_to(repeat('x',64),'UTF8') FROM generate_series(1,1000000) i
            """, "publish");
        for (int repeat = 0; repeat < 3; repeat++)
        {
            foreach (bool indexed in new[] { repeat % 2 == 1, repeat % 2 == 0 })
            {
                await RunSqlAsync($"TRUNCATE {tasks}; DROP INDEX IF EXISTS \"ix_{_settings.TaskQueue.TableName}_unfinished\";");
                if (indexed) await RunSqlAsync(LegacyIndex(_settings));
                await RunSqlAsync($"""
                    INSERT INTO {tasks} SELECT tenant_id,msg_part,msg_created_at,msg_seq,msg_id,msg_payload_type,
                      grp,0,0,1704153600,msg_seq FROM {message} CROSS JOIN (VALUES ('g1'),('g2')) v(grp)
                    """, $"insert-{indexed}");
                await RunSqlAsync($"UPDATE {tasks} SET delivery_status_code=200,delivery_id=msg_seq", $"finish-{indexed}");
                if (indexed) await RunSqlAsync("SELECT pg_indexes_size('task_later')", "index-bytes");
            }
        }
        await RunSqlAsync($"DROP INDEX IF EXISTS \"ix_{_settings.TaskQueue.TableName}_unfinished\";");
        await RunSqlAsync($"VACUUM ANALYZE {tasks}");
        await RunSqlAsync($"ANALYZE {message}; ANALYZE {offsets}; ANALYZE {_settings.GetQualifiedTypeTableName()};");
        await using (var tx = await fixture.DataSource.BeginTransactionAsync(Ct))
        {
            Assert.True((await guard.ArmAsync(new(tx, Leaf.Id, Leaf, false), Ct)).Allowed);
            await tx.CommitAsync(Ct);
        }
        await ExplainAsync(guard, guard.ActiveSql);
        await ExplainAsync(guard, guard.OffsetSql(Leaf.Id));
        await ExplainAsync(guard, guard.MissingSql(Leaf.Id));
        for (int i = 0; i < 3; i++)
        {
            await RunSqlAsync($"BEGIN; DROP TABLE {Leaf.Id}; ROLLBACK;", "baseline-ddl");
            await using (var arm = await fixture.DataSource.BeginTransactionAsync(Ct))
            {
                Assert.True((await guard.ArmAsync(new(arm, Leaf.Id, Leaf, false), Ct)).Allowed);
                await arm.CommitAsync(Ct);
            }
            await RunSqlAsync("UPDATE __sa_outbox_snapshots SET subscriptions=NULL,node=NULL");
            await CheckAsync(guard, "complete");
            await CheckAsync(guard, "cached", true);
            await RunSqlAsync($"UPDATE {tasks} SET delivery_status_code=104 WHERE msg_seq=10");
            await CheckAsync(guard, "unfinished_task");
            await RunSqlAsync($"UPDATE {tasks} SET delivery_status_code=200 WHERE msg_seq=10; UPDATE {offsets} SET group_offset_seq=10 WHERE consumer_group='g2'");
            await CheckAsync(guard, "missing_route_or_offset");
            await RunSqlAsync($"UPDATE {offsets} SET group_offset_seq=1000000");
        }
        await RunSqlAsync("UPDATE __sa_outbox_snapshots SET subscriptions=NULL,node=NULL");
        await RunSqlAsync($"DELETE FROM {tasks} WHERE msg_seq=10 AND consumer_group='g2'");
        await CheckAsync(guard, "missing_task");
    }
}
