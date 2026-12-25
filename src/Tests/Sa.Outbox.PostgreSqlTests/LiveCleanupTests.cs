using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Sa.Data.PostgreSql.Fixture;
using Sa.Outbox.Delivery;
using Sa.Outbox.PostgreSql;
using Sa.Outbox.PostgreSql.Configuration;
using Sa.Outbox.PostgreSql.Partitional;
using Sa.Partitional.PostgreSql;
using System.Diagnostics;
using System.Diagnostics.Metrics;

namespace Sa.Outbox.PostgreSqlTests;

public sealed class LiveCleanupTests(LiveCleanupTests.Fixture fixture) : IClassFixture<LiveCleanupTests.Fixture>
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private static void Print(FormattableString line) => TestValue.Required(TestContext.Current.TestOutputHelper).WriteLine(FormattableString.Invariant(line));
    private const long Hot = 3786912000;
    private const long Old = 1704067200;
    private const int Size = 1000000;

    private sealed class Consumer : IBatchConsumer<TestMessage>
    {
        public ValueTask ConsumeAsync(OutboxConsumerSettings settings, OutboxMessageFilter filter,
            ReadOnlyMemory<IOutboxContextOperations<TestMessage>> messages, CancellationToken cancellationToken)
            => ValueTask.CompletedTask;
    }

    public sealed class Fixture : PgDataSourceFixture
    {
        public Fixture()
        {
            Services.AddSaOutbox(b => b.WithTenants((_, tenants) => tenants.WithTenantIds(1, 2))
                .WithDeliveries(d => d.AddBatchConsumer<Consumer, TestMessage>("g1")))
                .AddSaOutboxUsingPostgreSql(pg => pg.WithDataSource(ds => ds.Options(o => o.Configure(s => s.ConnectionString = new NpgsqlConnectionStringBuilder(ConnectionString) { CommandTimeout = 240 }.ConnectionString)))
                    .WithMessageSerializer(_ => OutboxMessageSerializer.Instance)
                    .WithSchema("live_test")
                    .WithPartitions(p => p.Message.ByDay().ArchiveAfter(TimeSpan.Zero).ToSchema("cold").RequireCompletedDeliveries()));
        }
    }

    private PgOutboxTableSettings Tables => fixture.ServiceProvider.GetRequiredService<PgOutboxTableSettings>();
    private IPartitionManager Manager => fixture.ServiceProvider.GetRequiredKeyedService<IPartitionManager>(OutboxScope.DefaultKey);
    private string Messages => Tables.GetQualifiedMsgTableName();
    private string Tasks => Tables.GetQualifiedTaskTableName();

    private async Task<long> ExecuteAsync(string sql)
    {
        await using var db = await fixture.DataSource.OpenDbConnectionAsync(Ct);
        await using var cmd = new NpgsqlCommand(sql, db) { CommandTimeout = 240 };
        return await cmd.ExecuteScalarAsync(Ct) is long n ? n : 0;
    }

    private readonly long[] _completed = new long[3];

    private async Task SeedAsync(long start, int scenario)
    {
        Array.Clear(_completed);
        await Manager.EnsureRangeAsync(Tables.Message.TableName, DateTimeOffset.FromUnixTimeSeconds(start), [1, "root"], Ct);
        await Manager.EnsureRangeAsync(Tables.TaskQueue.TableName, DateTimeOffset.FromUnixTimeSeconds(start + 86400), [1, "g1"], Ct);
        await ExecuteAsync($"""
            TRUNCATE {Messages}, {Tasks}, {Tables.GetQualifiedDeliveryTableName()};
            ANALYZE {Tasks};
            """);
        var sw = Stopwatch.StartNew();
        await ExecuteAsync($"""
            INSERT INTO {Messages}(msg_id,tenant_id,msg_part,msg_payload_type,msg_created_at,msg_payload)
                SELECT gen_random_uuid(),1,'root',42,{start}+i%86400,convert_to(repeat('x',64),'UTF8')
                FROM generate_series(1,{Size}) i
            """);
        double publication = sw.Elapsed.TotalMilliseconds;
        sw.Restart();
        await ExecuteAsync($"""
            INSERT INTO {Tasks}(tenant_id,consumer_group,msg_id,msg_seq,msg_part,msg_payload_type,msg_created_at,task_created_at)
                SELECT 1,'g1',msg_id,msg_seq,msg_part,msg_payload_type,msg_created_at,{start + 86400}
                FROM {Messages} WHERE tenant_id=1 AND msg_part='root' AND msg_created_at>={start} AND msg_created_at<{start + 86400}
            """);
        double formation = sw.Elapsed.TotalMilliseconds;
        sw.Restart();
        await ExecuteAsync($"UPDATE {Tasks} SET delivery_status_code=200,delivery_id=msg_seq");
        Print($"SEED {start} {scenario} publish={publication:F3} form={formation:F3} finish={sw.Elapsed.TotalMilliseconds:F3}");
        await ExecuteAsync($"""
            UPDATE {Tables.GetQualifiedOffsetTableName()} SET group_offset_seq=(SELECT max(msg_seq) FROM {Messages}) WHERE tenant_id=1;
            INSERT INTO {Tasks}(task_id,tenant_id,consumer_group,msg_id,msg_seq,msg_part,msg_payload_type,msg_created_at,task_created_at)
            SELECT 1000000000::bigint*t-i,t,'g1',gen_random_uuid(),i,'root',42,{Hot},{Hot}
            FROM generate_series(1,100000) i CROSS JOIN (VALUES(1),(2)) tenants(t);
            ANALYZE {Tasks}; ANALYZE {Messages};
            """);
    }

    private sealed record Worker(int Tenant, bool Publish)
    {
        internal readonly List<(long Start, long End)> Times = [];
        internal long LastStart;
        internal int Errors;
        internal int Timeouts;
    }

    private async Task PumpAsync(Worker w, CancellationToken stop)
    {
        await using var db = await fixture.DataSource.OpenDbConnectionAsync(Ct);
        string sql = w.Publish ? $"""
            INSERT INTO {Messages}(msg_id,tenant_id,msg_part,msg_payload_type,msg_created_at,msg_payload)
            VALUES(gen_random_uuid(),{w.Tenant},'root',42,{Hot},convert_to(repeat('x',64),'UTF8'))
            """ : $"""
            WITH delivery AS (
                INSERT INTO {Tables.GetQualifiedDeliveryTableName()}(tenant_id,consumer_group,delivery_created_at,delivery_status_code,task_id,task_created_at)
                VALUES({w.Tenant},'g1',{Hot},200,@id,{Hot}) RETURNING delivery_id)
            UPDATE {Tasks} SET delivery_status_code=200,delivery_id=delivery.delivery_id,delivery_created_at={Hot}
            FROM delivery WHERE tenant_id={w.Tenant} AND consumer_group='g1' AND task_created_at={Hot} AND task_id=@id
            """;
        await using var cmd = new NpgsqlCommand(sql, db) { CommandTimeout = 30 };
        long next = 1000000000L * w.Tenant - _completed[w.Tenant];
        while (!stop.IsCancellationRequested)
        {
            if (!w.Publish)
            {
                cmd.Parameters.Clear();
                cmd.Parameters.AddWithValue("id", --next);
            }
            long start = Stopwatch.GetTimestamp();
            try
            {
                await using var tx = await db.BeginTransactionAsync(Ct);
                cmd.Transaction = tx;
                Assert.Equal(1, await cmd.ExecuteNonQueryAsync(Ct));
                await tx.CommitAsync(Ct);
                w.Times.Add((start, Stopwatch.GetTimestamp()));
                Volatile.Write(ref w.LastStart, start);
            }
            catch (NpgsqlException error) when (!Ct.IsCancellationRequested)
            {
                w.Errors++;
                if (error.InnerException is TimeoutException || error.SqlState is "55P03" or "57014") w.Timeouts++;
                if (w.Errors == 1) Print($"ERROR {error.Message}");
            }
            await Task.Delay(1, Ct);
        }
    }

    private static void Stats(Worker worker, int run, int phase, long start, long end)
    {
        var times = worker.Times.Where(t => t.Start < end && t.End >= start)
            .Select(t => Stopwatch.GetElapsedTime(t.Start, t.End).TotalMilliseconds).Order().ToArray();
        Assert.True(times.Length > 10);
        double P(double p) => times[(int)Math.Ceiling(p * times.Length) - 1];
        Print($"LIVE {run} {phase} {worker.Tenant} {(worker.Publish ? "publish" : "confirm")} n={times.Length} ms={Stopwatch.GetElapsedTime(start, end).TotalMilliseconds:F3} p95={P(.95):F3} p99={P(.99):F3} max={P(1):F3} errors={worker.Errors} timeouts={worker.Timeouts}");
    }

    private async Task TrialAsync(int run, int scenario, IPartitionManager manager)
    {
        await SeedAsync(Old + 86400L * (2 * run + (scenario >= 3 ? 1 : 0)), scenario);
        await ObserveAsync(run, scenario, manager, false);
    }

    private async Task ObserveAsync(int run, int scenario, IPartitionManager manager, bool queue)
    {
        long before = await ExecuteAsync($"SELECT count(*) FROM {Messages} WHERE msg_created_at={Hot}");
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        Worker[] workers = [new(1, true), new(1, false), new(2, true), new(2, false)];
        var pumps = workers.Select(w => PumpAsync(w, stop.Token)).ToArray();
        long start, end, ddlEnd = 0;
        try
        {
            await Task.Delay(500, Ct);
            start = Stopwatch.GetTimestamp();
            if (scenario is 2 or 4 or >= 10 and < 20)
            {
                PartitionCleanupResult result;
                int attempts = 0;
                do
                {
                    if (attempts > 0) await Task.Delay(100, Ct);
                    result = await manager.CleanAsync(queue ? Tables.TaskQueue.TableName : Tables.Message.TableName, Ct);
                    end = Stopwatch.GetTimestamp();
                    Print($"RETIRE {run} mode={scenario} attempts={++attempts} duration={result.Duration.TotalMilliseconds:F3} archived={result.Archived} blocked={result.Blocked} skipped={result.Skipped} failed={result.Failed}");
                } while (result.Blocked > 0 && result.Archived == 0 && attempts < 12);
                ddlEnd = end;
                Assert.Equal(1, result.Archived);
                Assert.Equal(0, await ExecuteAsync(queue
                    ? $"SELECT count(*) FROM {Tasks} WHERE task_created_at<{Hot}"
                    : $"SELECT count(*) FROM {Messages} WHERE msg_created_at<{Hot}"));
            }
            else
            {
                await Task.Delay(4000, Ct);
                end = Stopwatch.GetTimestamp();
            }
            if (ddlEnd != 0 && Stopwatch.GetElapsedTime(start) < TimeSpan.FromSeconds(4))
            {
                await Task.Delay(TimeSpan.FromSeconds(4) - Stopwatch.GetElapsedTime(start), Ct);
                end = Stopwatch.GetTimestamp();
            }
            Assert.True(pumps.All(p => !p.IsCompleted));
            while (workers.Any(w => Volatile.Read(ref w.LastStart) < end))
            {
                Assert.True(Stopwatch.GetElapsedTime(end) < TimeSpan.FromSeconds(30) && pumps.All(p => !p.IsCompleted));
                await Task.Delay(10, Ct);
            }
        }
        finally
        {
            await stop.CancelAsync();
            await Task.WhenAll(pumps);
        }
        foreach (var w in workers)
        {
            if (ddlEnd != 0)
                Print($"OVERLAP {run} {scenario} {w.Tenant} {(w.Publish ? "publish" : "confirm")} n={w.Times.Count(t => t.Start < ddlEnd && t.End >= start)}");
            if (!w.Publish) _completed[w.Tenant] += w.Times.Count + w.Errors;
            Stats(w, run, scenario, start, end);
            Assert.Contains(w.Times, t => t.Start >= end);
            Assert.Equal(0, w.Errors);
        }
        Assert.Equal(before + workers.Where(w => w.Publish).Sum(w => w.Times.Count),
            await ExecuteAsync($"SELECT count(*) FROM {Messages} WHERE msg_created_at={Hot}"));
    }

    [Fact(Explicit = true)]
    public async Task Continuous()
    {
        using var listener = MonitorLocks();
        await InitializeAsync();
        await CompareAsync();
    }

    private static MeterListener MonitorLocks()
    {
        MeterListener listener = new();
        listener.InstrumentPublished = (i, l) =>
        {
            if (i.Meter.Name == PartitionTelemetry.MeterName && i.Name.StartsWith("partition.cleanup.lock.", StringComparison.Ordinal))
                l.EnableMeasurementEvents(i);
        };
        listener.SetMeasurementEventCallback<double>((i, v, _, _) => Print($"LOCK {i.Name} {v:F3}"));
        listener.Start();
        return listener;
    }

    private async Task InitializeAsync()
    {
        await Manager.MigrateAsync([DateTimeOffset.FromUnixTimeSeconds(Hot)], Ct);
        await ExecuteAsync($"""
            INSERT INTO {Tables.GetQualifiedTypeTableName()} VALUES(42,'TestMessage');
            INSERT INTO {Tables.GetQualifiedOffsetTableName()}(tenant_id,consumer_group,group_offset_seq) VALUES(1,'g1',0);
            CREATE INDEX live_task_id ON {Tasks}(task_id);
            """);
        Assert.Equal(0L, await ExecuteAsync($"SELECT count(*) FROM pg_trigger WHERE tgrelid='{Tasks}'::regclass AND NOT tgisinternal"));
        Assert.Equal(0L, await ExecuteAsync($"SELECT count(*) FROM pg_indexes WHERE schemaname='live_test' AND indexname='ix_{Tables.TaskQueue.TableName}_unfinished'"));
    }

    private async Task CompareAsync()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSaOutboxUsingPostgreSql(pg => pg
            .WithDataSource(ds => ds.Options(o => o.Configure(s => s.ConnectionString = new NpgsqlConnectionStringBuilder(fixture.ConnectionString) { CommandTimeout = 240 }.ConnectionString)))
            .WithMessageSerializer(_ => OutboxMessageSerializer.Instance)
            .WithSchema("live_test")
            .WithPartitions(p => p.Message.ByDay().ArchiveAfter(TimeSpan.Zero).ToSchema("cold")));
        await using var provider = services.BuildServiceProvider();
        var byAge = provider.GetRequiredKeyedService<IPartitionManager>(OutboxScope.DefaultKey);
        for (int run = 0; run < 3; run++)
        {
            await TrialAsync(run, 1, byAge);
            await TrialAsync(run, 2, byAge);
            await TrialAsync(run, 3, Manager);
            await TrialAsync(run, 4, Manager);
        }
        Assert.Equal(6L, await ExecuteAsync("SELECT count(*) FROM pg_tables WHERE schemaname='cold'"));
    }

    private ServiceProvider LossProvider(bool enabled)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSaOutbox(b => b.WithTenants((_, tenants) => tenants.WithTenantIds(1, 2))
            .WithDeliveries(d => d.AddBatchConsumer<Consumer, TestMessage>("g1")))
            .AddSaOutboxUsingPostgreSql(pg => pg
                .WithDataSource(ds => ds.Options(o => o.Configure(s => s.ConnectionString = new NpgsqlConnectionStringBuilder(fixture.ConnectionString) { CommandTimeout = 240 }.ConnectionString)))
                .WithMessageSerializer(_ => OutboxMessageSerializer.Instance)
                .WithSchema("live_test")
                .WithPartitions(p =>
                {
                    p.TaskQueue.ByDay().TrackLosses(enabled).ArchiveAfter(TimeSpan.Zero).ToSchema("cold");
                    p.Message.ByDay().TrackLosses(enabled).ArchiveAfter(TimeSpan.Zero).ToSchema("cold");
                    p.Lost.ByMonth().PreCreate(1);
                }));
        return services.BuildServiceProvider();
    }

    [Fact(Explicit = true)]
    public async Task Losses()
    {
        using var listener = MonitorLocks();
        await InitializeAsync();
        await using var off = LossProvider(false);
        await using var on = LossProvider(true);
        var reader = on.GetRequiredKeyedService<IOutboxLossReader>(OutboxScope.DefaultKey);
        for (int run = 0; run < 2; run++)
        {
            for (int step = 0; step < 4; step++)
            {
                int variant = run == 0 ? step : 3 - step;
                bool enabled = variant % 2 == 1;
                bool lag = variant >= 2;
                int mode = 10 + variant * 2;
                long from = Old + 86400L * (4 * run + step);
                await SeedAsync(from, mode);
                if (lag)
                {
                    await ExecuteAsync($"""
                        UPDATE {Tables.GetQualifiedOffsetTableName()} SET group_offset_seq=group_offset_seq-2000 WHERE tenant_id=1;
                        DELETE FROM {Tasks} WHERE task_created_at<{Hot} AND msg_seq>(SELECT group_offset_seq FROM {Tables.GetQualifiedOffsetTableName()} WHERE tenant_id=1);
                        UPDATE {Tasks} SET delivery_status_code=104 WHERE task_created_at<{Hot}
                          AND msg_seq>(SELECT group_offset_seq-1000 FROM {Tables.GetQualifiedOffsetTableName()} WHERE tenant_id=1);
                        """);
                }
                var manager = (enabled ? on : off).GetRequiredKeyedService<IPartitionManager>(OutboxScope.DefaultKey);
                await ObserveAsync(run, mode + 20, manager, true);
                await ObserveAsync(run, mode, manager, true);
                await ObserveAsync(run, mode + 21, manager, false);
                await ObserveAsync(run, mode + 1, manager, false);
                var rows = await reader.EnumerateAsync(cancellationToken: Ct).ToListAsync(Ct);
                long tasks = rows.Where(x => x.Source == "TaskQueue" && x.PeriodStart.ToUnixTimeSeconds() == from + 86400).Sum(x => x.LostCount);
                long messages = rows.Where(x => x.Source == "Message" && x.PeriodStart.ToUnixTimeSeconds() == from).Sum(x => x.LostCount);
                Assert.Equal(enabled && lag ? 1000 : 0, tasks);
                Assert.Equal(enabled && lag ? 2000 : 0, messages);
                Print($"LOSSES {run} mode={mode} tasks={tasks} messages={messages} rows={rows.Count}");
            }
        }
        long bytes = await ExecuteAsync("SELECT sum(pg_total_relation_size(relid))::bigint FROM pg_partition_tree('live_test.outbox_lost') WHERE isleaf");
        Print($"LOSS_BYTES {bytes}");
    }
}
