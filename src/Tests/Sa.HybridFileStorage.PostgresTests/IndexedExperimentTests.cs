using Npgsql;
using Sa.Data.PostgreSql.Fixture;
using Sa.Partitional.PostgreSql;
using System.Diagnostics;
using System.Globalization;
using System.Text.Json;

namespace Sa.HybridFileStorage.PostgresTests;

/// <summary>Explicit comparisons in a private PostgreSQL database. Timings are observations, never assertions.</summary>
public sealed class IndexedExperimentTests(IndexedExperimentTests.Fixture fixture, ITestOutputHelper output)
    : IClassFixture<IndexedExperimentTests.Fixture>
{
    private static CancellationToken TestToken => TestContext.Current.CancellationToken;
    private static readonly string[] Catalogs = ["catalog0", "catalog16", "catalog64"];
    private static readonly string[] Fields =
    [
        "tenant_id int NOT NULL", "path varchar(512) COLLATE \"C\" NOT NULL", "version uuid NOT NULL",
        "data_period date NOT NULL", "meta_period date NOT NULL", "data_expires_at timestamptz NOT NULL",
        "metadata_expires_at timestamptz NOT NULL",
        "cleanup_day date GENERATED ALWAYS AS ((metadata_expires_at AT TIME ZONE 'UTC')::date) STORED"
    ];

    public sealed class Fixture : PgDataSourceFixture<IPartitionManager>
    {
        public Fixture()
        {
            Services.AddSaPartitional((_, builder) => builder.AddSchema(schema =>
            {
                schema.AddTable("catalog16", Fields).PartitionByHash(16, "tenant_id", "path").WithFillFactor(80);
                schema.AddTable("catalog64", Fields).PartitionByHash(64, "tenant_id", "path").WithFillFactor(80);
                foreach (string prefix in new[] { "single_id", "dual_id" })
                {
                    schema.AddTable(prefix + "_meta", "file_key uuid", "period date", "modified_at timestamptz")
                        .PartitionByMonth("period");
                    schema.AddTable(prefix + "_data", "file_key uuid", "period date", "data bytea")
                        .PartitionByDay("period");
                }
            })).AddDataSource(b => b.Options(o => o.Configure(s => s.ConnectionString = ConnectionString)));
        }

        public override async ValueTask InitializeAsync()
        {
            await base.InitializeAsync();
            await Sub.MigrateAsync([new DateTimeOffset(2030, 1, 1, 0, 0, 0, TimeSpan.Zero)], TestToken);
        }
    }

    private static async Task<long> CountAsync(NpgsqlConnection db, string sql)
    {
        await using var cmd = new NpgsqlCommand(sql, db);
        return Assert.IsType<long>(await cmd.ExecuteScalarAsync(TestToken));
    }

    private static async Task<int> ExecuteAsync(NpgsqlConnection db, string sql)
    {
        await using var cmd = new NpgsqlCommand(sql, db);
        return await cmd.ExecuteNonQueryAsync(TestToken);
    }

    // Only private, fixed table names and options reach the SQL templates below.
    private static async Task SeedAsync(NpgsqlConnection db, string table, int rows, int fillFactor = 80,
        bool exact = false, bool dual = false)
    {
        if (table is not ("catalog16" or "catalog64"))
        {
            await ExecuteAsync(db, $"""
                CREATE TABLE {table} ({string.Join(",", Fields)}, {(dual ? "file_key uuid NOT NULL," : "")}
                    PRIMARY KEY(tenant_id,path)) WITH (fillfactor={fillFactor});
                """);
        }
        await ExecuteAsync(db, $"""
            CREATE INDEX ON {table} ({(exact ? "metadata_expires_at" : "cleanup_day")});
            INSERT INTO {table}(tenant_id,path,version,data_period,meta_period,data_expires_at,metadata_expires_at{(dual ? ",file_key" : "")})
            SELECT n%37+1,'file/'||n,md5(n::text)::uuid,DATE '2030-01-01',DATE '2030-01-01',
                TIMESTAMPTZ '2030-01-01 00:00Z',TIMESTAMPTZ '2030-01-01 00:00Z' + n * interval '1 second'
                {(dual ? ",md5('key/'||n)::uuid" : "")}
            FROM generate_series(1,{rows}) n;
            ANALYZE {table};
            """);
    }

    [Fact(Explicit = true)]
    public async Task CompareHashCatalogs()
    {
        await using var db = await fixture.DataSource.OpenDbConnectionAsync(TestToken);
        const int rows = 120000;
        output.WriteLine($"PostgreSQL {db.PostgreSqlVersion}, {rows} paths, 37 tenants");
        foreach (string table in Catalogs)
        {
            var timer = Stopwatch.StartNew();
            await SeedAsync(db, table, rows);
            double load = timer.Elapsed.TotalMilliseconds;
            long bytes = await CountAsync(db, $"""
                SELECT sum(pg_indexes_size(relid))::bigint FROM (
                    SELECT relid FROM pg_partition_tree('{table}') WHERE isleaf
                    UNION ALL SELECT '{table}'::regclass WHERE '{table}'='catalog0') leaves
                """);
            long leaves = await CountAsync(db, $"SELECT count(DISTINCT tableoid) FROM {table}");
            Assert.Equal(table switch { "catalog16" => 16, "catalog64" => 64, _ => 1 }, leaves);
            output.WriteLine($"{table} load+analyze {load:F1} ms, indexes {bytes} B");
        }
        await CompareReadsAsync(db);
        foreach (string table in Catalogs)
        {
            var timer = Stopwatch.StartNew();
            Assert.Equal(12000, await ExecuteAsync(db, $"""
                UPDATE {table} SET version=gen_random_uuid() FROM generate_series(1,12000) n
                WHERE tenant_id=n%37+1 AND path='file/'||n
                """));
            output.WriteLine($"{table} overwrite {timer.Elapsed.TotalMilliseconds:F1} ms");
            timer.Restart();
            for (int i = 0; i < 10; i++)
            {
                Assert.Equal(1000, await ExecuteAsync(db, $"""
                    WITH expired AS (
                        SELECT tenant_id,path,version FROM {table}
                        WHERE cleanup_day < DATE '2030-01-02' ORDER BY cleanup_day
                        LIMIT 1000 FOR UPDATE SKIP LOCKED)
                    DELETE FROM {table} i USING expired e WHERE i.tenant_id=e.tenant_id
                        AND i.path=e.path AND i.version=e.version AND i.metadata_expires_at < '2030-01-02 00:00Z'
                    """));
            }
            output.WriteLine($"{table} cleanup 10 x 1000 {timer.Elapsed.TotalMilliseconds:F1} ms");
            Assert.Equal(rows - 10000, await CountAsync(db, $"SELECT count(*) FROM {table}"));
        }
    }

    private async Task CompareReadsAsync(NpgsqlConnection db)
    {
        const int rounds = 1000;
        var samples = Catalogs.Select(_ => new double[rounds]).ToArray();
        var commands = new List<NpgsqlCommand>();
        try
        {
            foreach (string table in Catalogs)
            {
                string query = $"SELECT version FROM {table} WHERE tenant_id=$1 AND path=$2";
                var cmd = new NpgsqlCommand(query, db);
                commands.Add(cmd);
                cmd.Parameters.AddWithValue(1);
                cmd.Parameters.AddWithValue("file/37");
                await cmd.PrepareAsync(TestToken);
                await using var explain = new NpgsqlCommand($"EXPLAIN (ANALYZE, FORMAT JSON) SELECT version FROM {table} WHERE tenant_id=1 AND path='file/37'", db);
                using var doc = JsonDocument.Parse(Assert.IsType<string>(await explain.ExecuteScalarAsync(TestToken)));
                var plan = doc.RootElement[0].GetProperty("Plan");
                Assert.Contains("Index", plan.GetProperty("Node Type").GetString());
                output.WriteLine($"{table} point lookup scans {plan.GetProperty("Relation Name").GetString()}");
            }
            for (int i = 0; i < rounds + 50; i++)
            {
                int n = (i * 7919) % 120000 + 1;
                string path = "file/" + n.ToString(CultureInfo.InvariantCulture);
                Guid? expected = null;
                for (int offset = 0; offset < commands.Count; offset++)
                {
                    int j = (i + offset) % commands.Count;
                    var cmd = commands[j];
                    cmd.Parameters[0].Value = n % 37 + 1;
                    cmd.Parameters[1].Value = path;
                    long start = Stopwatch.GetTimestamp();
                    var result = await cmd.ExecuteScalarAsync(TestToken);
                    if (i >= 50) samples[j][i - 50] = Stopwatch.GetElapsedTime(start).TotalMicroseconds;
                    var version = Assert.IsType<Guid>(result);
                    expected ??= version;
                    Assert.Equal(expected, version);
                }
            }
        }
        finally
        {
            foreach (var cmd in commands) await cmd.DisposeAsync();
        }
        for (int i = 0; i < Catalogs.Length; i++)
        {
            Array.Sort(samples[i]);
            output.WriteLine($"{Catalogs[i]} p50 {samples[i][499]:F1} us, p95 {samples[i][949]:F1} us");
        }
    }

    [Fact(Explicit = true)]
    public async Task CompareRenameKeys()
    {
        await using var db = await fixture.DataSource.OpenDbConnectionAsync(TestToken);
        foreach (bool dual in new[] { false, true })
        {
            string table = dual ? "dual_id" : "single_id";
            string key = dual ? "file_key" : "version";
            await SeedAsync(db, table, 20000, dual: dual);
            await ExecuteAsync(db, $"""
                INSERT INTO {table}_meta SELECT {key}, meta_period, now() FROM {table};
                INSERT INTO {table}_data SELECT {key}, data_period, convert_to(repeat('x',256),'UTF8') FROM {table};
                CREATE TEMP TABLE {table}_moves AS
                    SELECT tenant_id,path,version AS old_tag,{key} AS old_key,gen_random_uuid() AS new_tag
                    FROM {table} WHERE tenant_id <= 9;
                ANALYZE {table}_moves;
                """);
            long count = await CountAsync(db, $"SELECT count(*) FROM {table}_moves");
            long heap = await CountAsync(db, $"SELECT pg_relation_size('{table}')");
            long start = await CountAsync(db, "SELECT (pg_current_wal_insert_lsn() - '0/0')::bigint");
            var timer = Stopwatch.StartNew();
            await using var tx = await db.BeginTransactionAsync(TestToken);
            Assert.Equal(count, await ExecuteAsync(db, $"""
                UPDATE {table} i SET path='renamed/'||i.path,version=m.new_tag FROM {table}_moves m
                WHERE i.tenant_id=m.tenant_id AND i.path=m.path AND i.version=m.old_tag
                """));
            string newKey = dual ? "" : ",file_key=m.new_tag";
            Assert.Equal(count, await ExecuteAsync(db, $"""
                UPDATE {table}_meta f SET modified_at=statement_timestamp(){newKey}
                FROM {table}_moves m WHERE f.file_key=m.old_key AND f.period='2030-01-01'
                """));
            if (!dual)
            {
                Assert.Equal(count, await ExecuteAsync(db, $"""
                    UPDATE {table}_data d SET file_key=m.new_tag FROM {table}_moves m
                    WHERE d.file_key=m.old_key AND d.period='2030-01-01'
                    """));
            }
            await tx.CommitAsync(TestToken);
            timer.Stop();
            long wal = await CountAsync(db, "SELECT (pg_current_wal_insert_lsn() - '0/0')::bigint") - start;
            output.WriteLine($"{table} catalog heap {heap} B, {count} renames {timer.Elapsed.TotalMilliseconds:F1} ms, WAL delta {wal} B");
            Assert.Equal(count, await CountAsync(db, $"""
                SELECT count(*) FROM {table}_moves m
                JOIN {table} i ON i.tenant_id=m.tenant_id AND i.path='renamed/'||m.path
                JOIN {table}_meta f ON f.file_key=i.{key} AND f.period=i.meta_period
                JOIN {table}_data d ON d.file_key=i.{key} AND d.period=i.data_period
                WHERE i.version=m.new_tag AND i.version<>m.old_tag AND octet_length(d.data)=256
                  AND i.{key}={(dual ? "m.old_key" : "m.new_tag")}
                """));
            await CompareReplacementAsync(db, table, dual, count);
        }
    }

    private async Task CompareReplacementAsync(NpgsqlConnection db, string table, bool dual, long count)
    {
        // Replace the same renamed set. Both designs invalidate the previous physical key.
        string key = dual ? "file_key" : "version";
        string newKey = dual ? ",file_key=m.next_key" : "";
        await ExecuteAsync(db, $"""
            CREATE TEMP TABLE {table}_replacements AS
            SELECT tenant_id,path,{key} AS old_key,gen_random_uuid() AS next_key
            FROM {table} WHERE path LIKE 'renamed/%';
            ANALYZE {table}_replacements;
            """);
        var timer = Stopwatch.StartNew();
        await using var tx = await db.BeginTransactionAsync(TestToken);
        Assert.Equal(count, await ExecuteAsync(db, $"""
            UPDATE {table} i SET version={(dual ? "gen_random_uuid()" : "m.next_key")}{newKey}
            FROM {table}_replacements m WHERE i.tenant_id=m.tenant_id AND i.path=m.path AND i.{key}=m.old_key
            """));
        Assert.Equal(count, await ExecuteAsync(db, $"""
            UPDATE {table}_meta f SET modified_at=statement_timestamp(),file_key=m.next_key
            FROM {table}_replacements m WHERE f.file_key=m.old_key AND f.period='2030-01-01'
            """));
        Assert.Equal(count, await ExecuteAsync(db, $"""
            UPDATE {table}_data d SET file_key=m.next_key,data=convert_to(repeat('y',256),'UTF8')
            FROM {table}_replacements m WHERE d.file_key=m.old_key AND d.period='2030-01-01'
            """));
        await tx.CommitAsync(TestToken);
        timer.Stop();
        output.WriteLine($"{table} {count} replacements {timer.Elapsed.TotalMilliseconds:F1} ms");
        Assert.Equal(count, await CountAsync(db, $"""
            SELECT count(*) FROM {table}_moves m JOIN {table} i
              ON i.tenant_id=m.tenant_id AND i.path='renamed/'||m.path
            JOIN {table}_meta f ON f.file_key=i.{key} AND f.period=i.meta_period
            JOIN {table}_data d ON d.file_key=i.{key} AND d.period=i.data_period
            WHERE i.version<>m.new_tag AND i.{key}<>m.{(dual ? "old_key" : "new_tag")} AND get_byte(d.data,0)=121
            """));
    }

    // A backend may retain counters between commits until statistics are flushed.
    // Read both ends of each delta in the same transaction, where no flush intervenes.
    private static async Task<(long Updated, long Hot)> CountersAsync(NpgsqlConnection db, string table)
    {
        await using var cmd = new NpgsqlCommand("""
            SELECT n_tup_upd,n_tup_hot_upd FROM pg_stat_xact_user_tables WHERE relid=$1::regclass
            """, db);
        cmd.Parameters.AddWithValue(table);
        await using var reader = await cmd.ExecuteReaderAsync(TestToken);
        Assert.True(await reader.ReadAsync(TestToken));
        return (reader.GetInt64(0), reader.GetInt64(1));
    }

    [Fact(Explicit = true)]
    public async Task CompareHotUpdates()
    {
        await using var db = await fixture.DataSource.OpenDbConnectionAsync(TestToken);
        foreach (var (table, fill, exact, advance) in new[]
        {
            ("exact80", 80, true, "1 second"),
            ("day80", 80, false, "1 second"),
            ("day100", 100, false, "1 second"),
            ("rollover80", 80, false, "1 day")
        })
        {
            await SeedAsync(db, table, 10000, fill, exact);
            string size = $"SELECT pg_indexes_size('{table}')";
            long before = await CountAsync(db, size);
            long hot = 0;
            var timer = Stopwatch.StartNew();
            // Twenty independent commits. Touch the same 10% of paths, spread across heap pages.
            for (int i = 0; i < 20; i++)
            {
                await using var tx = await db.BeginTransactionAsync(TestToken);
                var initial = await CountersAsync(db, table);
                Assert.Equal(1000, await ExecuteAsync(db, $"""
                    UPDATE {table} SET version=gen_random_uuid(),
                        metadata_expires_at=metadata_expires_at + interval '{advance}'
                    FROM generate_series(10,10000,10) n WHERE tenant_id=n%37+1 AND path='file/'||n
                    """));
                var final = await CountersAsync(db, table);
                Assert.Equal(1000, final.Updated - initial.Updated);
                Assert.InRange(final.Hot - initial.Hot, 0, 1000);
                hot += final.Hot - initial.Hot;
                await tx.CommitAsync(TestToken);
            }
            timer.Stop();
            long after = await CountAsync(db, size);
            output.WriteLine($"{table} HOT {hot}/20000 ({hot / 200.0:F2}%), indexes {before} -> {after} B, {timer.Elapsed.TotalMilliseconds:F1} ms");
            if (exact || advance == "1 day") Assert.Equal(0, hot);
            if (table == "day80") Assert.True(hot > 0);
        }
    }
}
