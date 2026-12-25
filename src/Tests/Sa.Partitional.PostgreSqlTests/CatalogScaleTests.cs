using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Sa.Data.PostgreSql.Fixture;
using Sa.Partitional.PostgreSql;
using Sa.Partitional.PostgreSql.Cache;
using Sa.Partitional.PostgreSql.Configuration.Builder;
using Sa.Partitional.PostgreSql.SqlBuilder;
using System.Diagnostics;

namespace Sa.Partitional.PostgreSqlTests;

public sealed class CatalogScaleTests(CatalogScaleTests.Fixture fixture) : IClassFixture<CatalogScaleTests.Fixture>
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private static readonly DateTimeOffset Start = new(2040, 1, 1, 0, 0, 0, TimeSpan.Zero);

    private sealed class Clock : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => Start;
    }

    public sealed class Fixture : PgDataSourceFixture<IPartitionManager>
    {
        public Fixture()
        {
            Services.AddSingleton<TimeProvider>(new Clock());
            Services.AddSaPartitional((_, b) => b.AddSchema("public", s =>
                s.AddTable("scale", "id int", "tenant int").PartitionByList("tenant")
                    .ThenByRange("ts", PgPartBy.Day).PreCreate(0).DropAfter(TimeSpan.Zero).WithBranches([1])))
                .AddDataSource(b => b.Options(o => o.Configure(x => x.ConnectionString =
                    new NpgsqlConnectionStringBuilder(ConnectionString) { CommandTimeout = 240 }.ConnectionString)));
        }
    }

    private static void Print(FormattableString line) => TestValue.Required(TestContext.Current.TestOutputHelper).WriteLine(FormattableString.Invariant(line));

    private static async Task<double> Time(Func<Task> action, int repeats = 1)
    {
        long start = Stopwatch.GetTimestamp();
        for (int i = 0; i < repeats; i++) await action();
        return Stopwatch.GetElapsedTime(start).TotalMilliseconds / repeats;
    }

    [Fact(Explicit = true)]
    public async Task Compare()
    {
        var manager = fixture.Sub;
        var sp = fixture.ServiceProvider;
        var cache = sp.GetRequiredService<IPartCache>();
        var repo = sp.GetRequiredService<IPartRepository>();
        var table = TestValue.Required(sp.GetRequiredService<ISqlBuilder>()["public.scale"]).Settings;
        await using var db = await fixture.DataSource.OpenDbConnectionAsync(Ct);
        async Task<long> Run(string sql)
        {
            await using var cmd = new NpgsqlCommand(sql, db) { CommandTimeout = 240 };
            return Convert.ToInt64(await cmd.ExecuteScalarAsync(Ct), System.Globalization.CultureInfo.InvariantCulture);
        }
        await manager.EnsureRangeAsync("scale", Start, [1], Ct);
        await Run("""
            CREATE TABLE legacy (id text PRIMARY KEY, root text, part_values text, part_by text,
              from_date bigint, to_date bigint, leaf_oid oid, archived boolean DEFAULT false);
            """);
        Print($"Server {db.PostgreSqlVersion} shared_buffers={await Run("SELECT pg_size_bytes(current_setting('shared_buffers'))")} locks={await Run("SHOW max_locks_per_transaction")}");
        using var root = new Activity("catalog-probes").Start();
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
        int count = 0;
        foreach (int total in new[] { 100, 1000, 10000, 50000, 100000 })
        {
            while (count < total)
            {
                int tenant = count / 100 + 1;
                await manager.EnsureRangeAsync("scale", Start, [tenant], Ct);
                string parent = table.GetQualifiedTableName(new StrOrNum[] { tenant }.AsSpan());
                await Run($"""
                    DO $do$
                    DECLARE n text; lo bigint; stamp text; branch oid := '{parent}'::regclass;
                    BEGIN
                      FOR j IN 0..99 LOOP
                        n := '{parent.TrimEnd('"')}__y' || to_char(date '2040-01-01'+j,'YYYY"m"MM"d"DD') || '"';
                        lo := {Start.ToUnixTimeSeconds()}+86400*j;
                        IF j>0 THEN
                          EXECUTE format('CREATE TABLE %s PARTITION OF {parent} FOR VALUES FROM (%s) TO (%s)',n,lo,lo+86400);
                          SELECT 'sa1:'||oid||':'||branch||':'||encode(convert_to(relpartbound::text,'UTF8'),'hex')||':'||
                            lo||':'||(lo+86400)||':Day:'||upper(encode(convert_to('n:{tenant}','UTF8'),'hex'))
                          INTO stamp FROM pg_class WHERE oid=n::regclass;
                          EXECUTE format('COMMENT ON TABLE %s IS %L',n,stamp);
                        END IF;
                        INSERT INTO legacy VALUES(n,'public.scale','n:{tenant}','Day',lo,lo+86400,n::regclass);
                      END LOOP;
                    END $do$;
                    """);
                count += 100;
                if (count % 5000 == 0) Print($"Built {count}");
            }
            await Run("""
                INSERT INTO public.__sa_partitions(id,root,part_values,part_by,from_date,to_date,leaf_oid)
                SELECT id,root,part_values,part_by,from_date,to_date,leaf_oid FROM legacy ON CONFLICT DO NOTHING;
                ANALYZE public.__sa_partitions;
                ANALYZE legacy;
                """);
            for (int run = 0; run < 3; run++)
            {
                int tenant = total / 100;
                var day = Start.AddDays(99);
                Task Ensure() => manager.EnsureRangeAsync("scale", day, [tenant], Ct);
                await cache.RemoveCacheAsync();
                commands = 0;
                long bytesBefore = GC.GetTotalAllocatedBytes(true);
                double cold = await Time(Ensure);
                long coldAlloc = GC.GetTotalAllocatedBytes(true) - bytesBefore;
                int coldCommands = commands;
                commands = 0;
                double warm = await Time(Ensure, 10000);
                Assert.Equal(0, commands);
                double miss = await Time(async () => { await cache.RemoveCacheAsync(); await Ensure(); }, 10);
                int missCommands = commands;
                long before = GC.GetTotalAllocatedBytes(true);
                var snapshot = new List<PartByRangeInfo>();
                double oldCold = await Time(async () =>
                {
                    await using var cmd = new NpgsqlCommand("SELECT id,root,part_values,part_by,from_date,leaf_oid FROM legacy WHERE NOT archived ORDER BY from_date DESC", db);
                    await using var reader = await cmd.ExecuteReaderAsync(Ct);
                    while (await reader.ReadAsync(Ct))
                    {
                        snapshot.Add(new PartByRangeInfo
                        {
                            Id = reader.GetString(0),
                            RootTableName = reader.GetString(1),
                            PartValues = Array.AsReadOnly(SqlTemplate.ParseStrOrNums(reader.GetString(2))),
                            PartBy = PgPartBy.FromPartName(reader.GetString(3)),
                            FromDate = DateTimeOffset.FromUnixTimeSeconds(reader.GetInt64(4)),
                            LeafOid = reader.GetFieldValue<uint>(5)
                        });
                    }
                });
                long allocated = GC.GetTotalAllocatedBytes(true) - before;
                Assert.Equal(total, snapshot.Count);
                double oldMiss = await Time(() =>
                {
                    Assert.Contains(snapshot, x => x.FromDate == day && (long)x.PartValues[0] == tenant);
                    return Task.CompletedTask;
                }, 10);
                double legacyMigration = await Time(() => Run($"""
                    CREATE TABLE IF NOT EXISTS public.scale__1__y2040m01d01 PARTITION OF public.scale__1
                        FOR VALUES FROM ({Start.ToUnixTimeSeconds()}) TO ({Start.AddDays(1).ToUnixTimeSeconds()});
                    INSERT INTO legacy SELECT * FROM legacy WHERE id='"public"."scale__1__y2040m01d01"'
                      ON CONFLICT(id) DO UPDATE SET archived=false
                    """));
                double migration = await Time(() => manager.MigrateAsync("scale", Ct));
                var old = Start.AddDays(-1);
                await manager.EnsureRangeAsync("scale", old, [1], Ct);
                string leaf = table.GetQualifiedTableName(old, [1]);
                await Run($"INSERT INTO legacy VALUES('{leaf}','public.scale','n:1','Day',{old.ToUnixTimeSeconds()},{Start.ToUnixTimeSeconds()},'{leaf}'::regclass)");
                double legacyFind = await Time(() => Run($"SELECT count(*) FROM legacy WHERE NOT archived AND to_date<={Start.ToUnixTimeSeconds()}"));
                double oldPlan = await Time(() => Run($"""
                    SELECT pg_total_relation_size(leaf_oid) FROM legacy l JOIN pg_inherits i ON i.inhrelid=l.leaf_oid
                    WHERE NOT archived AND to_date<={Start.ToUnixTimeSeconds()} AND to_regclass(id)=leaf_oid
                      AND inhparent='public.scale__1'::regclass AND NOT inhdetachpending
                    """));
                double oldClean = await Time(() => Run($"""
                    BEGIN;
                    LOCK TABLE ONLY public.scale__1 IN ACCESS EXCLUSIVE MODE;
                    LOCK TABLE {leaf} IN ACCESS EXCLUSIVE MODE;
                    SELECT pg_total_relation_size(leaf_oid) FROM legacy l JOIN pg_inherits i ON i.inhrelid=l.leaf_oid
                      WHERE NOT archived AND to_date<={Start.ToUnixTimeSeconds()} AND to_regclass(id)=leaf_oid;
                    DROP TABLE {leaf};
                    DELETE FROM legacy WHERE id='{leaf}';
                    COMMIT;
                    """));
                await cache.RemoveCacheAsync();
                await manager.EnsureRangeAsync("scale", old, [1], Ct);
                double scan = await Time(async () => Assert.Equal(1, await Run($"""
                    SELECT count(*) FROM {PartitionCatalog.Discover(table)} m
                    WHERE root='public.scale' AND to_date<={Start.ToUnixTimeSeconds()}
                    """)));
                double find = await Time(async () => Assert.Single(await repo.GetPartsToDateAsync("scale", Start, Ct)));
                double plan = await Time(async () => Assert.Single(await manager.PlanCleanupAsync("scale", Ct).ToListAsync(Ct)));
                double clean = await Time(async () => Assert.Equal(1, (await manager.CleanAsync("scale", Ct)).Dropped));
                Print($"COMPARE {total} {run} coldCommands={coldCommands} warmCommands=0 miss10={missCommands} coldAlloc={coldAlloc} oldPlan={oldPlan:F3} oldClean={oldClean:F3} oldMigration={legacyMigration:F3}");
                Print($"SCALE {total} {run} cold={cold:F4} miss={miss:F4} warm={warm:F6} oldCold={oldCold:F4} oldMiss={oldMiss:F4} alloc={allocated} migration={migration:F3} legacyFind={legacyFind:F3} scan={scan:F3} find={find:F3} plan={plan:F3} clean={clean:F3} legacyBytes={await Run("SELECT pg_total_relation_size('legacy')")} sharedBytes={await Run("SELECT pg_total_relation_size('public.__sa_partitions')")}");
            }
        }
    }
}
