using Npgsql;
using Sa.Data.PostgreSql.Fixture;
using Sa.Partitional.PostgreSql;
using System.Diagnostics;
using System.Text.Json;

namespace Sa.HybridFileStorage.PostgresTests;

public sealed class IndexedPrototypeTests(IndexedPrototypeTests.Fixture fixture, ITestOutputHelper output)
    : IClassFixture<IndexedPrototypeTests.Fixture>
{
    private static CancellationToken TestToken => TestContext.Current.CancellationToken;

    public sealed class Fixture : PgDataSourceFixture<IPartitionManager>
    {
        public Fixture()
        {
            Services.AddSaPartitional((_, builder) => builder.AddSchema(schema =>
            {
                schema.AddTable("files_data", "version uuid NOT NULL", "tenant_id int NOT NULL",
                    "data_period date NOT NULL", "data bytea NOT NULL")
                    .PartitionByRange("data_period", PgPartBy.Day).WithRangeKey(RangeKeyType.Date);
                schema.AddTable("files_meta", "version uuid NOT NULL", "tenant_id int NOT NULL",
                    "meta_period date NOT NULL", "size bigint NOT NULL", "created_at timestamptz NOT NULL",
                    "modified_at timestamptz NOT NULL")
                    .PartitionByRange("meta_period", PgPartBy.Month).WithRangeKey(RangeKeyType.Date);
            })).AddDataSource(b => b.Options(o => o.Configure(s => s.ConnectionString = ConnectionString)));
        }

        public override async ValueTask InitializeAsync()
        {
            await base.InitializeAsync();
            var dates = Enumerable.Range(1, 12).Select(m => new DateTimeOffset(2030, m, 1, 0, 0, 0, TimeSpan.Zero));
            await Sub.MigrateAsync([.. dates], TestToken);
            var sql = await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory, "IndexedPrototype.sql"), TestToken);
            await DataSource.ExecuteNonQueryAsync(sql, TestToken);
        }
    }

    private ValueTask<NpgsqlConnection> OpenAsync() => fixture.DataSource.OpenDbConnectionAsync(TestToken);

    private static async Task<object?> ScalarAsync(NpgsqlConnection db, string sql, params object[] values)
    {
        await using var cmd = new NpgsqlCommand(sql, db);
        foreach (var value in values) cmd.Parameters.AddWithValue(value);
        return await cmd.ExecuteScalarAsync(TestToken);
    }

    private const string Put = "SELECT put_file(42,$1,$2,$3,$3)";
    private const string Sweep = "SELECT count(*) FROM sweep('2030-03-01 00:00Z', 1000)";
    private static readonly DateTimeOffset Old = new(2030, 1, 1, 0, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset Fresh = Old.AddMonths(6);

    private static async Task WaitForBlockAsync(NpgsqlConnection blocker, NpgsqlConnection waiter)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(TestToken);
        limit.CancelAfter(TimeSpan.FromSeconds(10));
        while (!Equals(true, await ScalarAsync(blocker, "SELECT pg_backend_pid()=ANY(pg_blocking_pids($1))", waiter.ProcessID)))
            await Task.Delay(10, limit.Token);
    }

    [Fact]
    public async Task ConcurrentOverwriteKeepsOnlyWinnerAcrossPeriods()
    {
        await using var a = await OpenAsync();
        await using var b = await OpenAsync();
        var original = Assert.IsType<Guid>(await ScalarAsync(a, Put, "race", "original"u8.ToArray(), Fresh));
        var created = await ScalarAsync(a, "SELECT created_at FROM files_meta WHERE version=$1", original);
        await using var tx = await a.BeginTransactionAsync(TestToken);
        var first = await ScalarAsync(a, Put, "race", "first"u8.ToArray(), Fresh.AddMonths(1));
        var pending = ScalarAsync(b, Put, "race", "winner"u8.ToArray(), Fresh.AddMonths(2));
        await WaitForBlockAsync(a, b);
        await tx.CommitAsync(TestToken);
        var winner = Assert.IsType<Guid>(await pending);
        Assert.Equal(DBNull.Value, await ScalarAsync(b, "SELECT put_file(42,'race','bad',$1,$1,$2)", Fresh, original));
        Assert.Equal(created, await ScalarAsync(b, "SELECT created_at FROM files_meta WHERE version=$1", winner));
        Assert.Equal(0L, await ScalarAsync(b, """
            SELECT (SELECT count(*) FROM files_meta WHERE version IN ($1,$2))
                 + (SELECT count(*) FROM files_data WHERE version IN ($1,$2))
            """, original, first!));
        Assert.Equal("winner"u8.ToArray(), Assert.IsType<byte[]>(await ScalarAsync(b, Read, 42, "race")));
    }

    [Fact]
    public async Task CleanupSkipsWriterAndRechecksVersion()
    {
        await using var a = await OpenAsync();
        await using var b = await OpenAsync();
        var old = await ScalarAsync(a, Put, "busy", new byte[1], Old);
        await ScalarAsync(a, Put, "expired", new byte[1], Old);
        await using var tx = await a.BeginTransactionAsync(TestToken);
        var current = await ScalarAsync(a, Put, "busy", new byte[2], Fresh);
        Assert.Equal(1L, await ScalarAsync(b, Sweep));
        await tx.CommitAsync(TestToken);
        Assert.Equal(0L, await ScalarAsync(b, Sweep));
        Assert.Equal(current, await ScalarAsync(b, "SELECT version FROM files_index WHERE path='busy'"));
        Assert.Equal(0L, await ScalarAsync(b, "SELECT count(*) FROM files_index WHERE version=$1 OR path='expired'", old!));
    }

    [Fact]
    public async Task CleanupFirstAllowsRecreationAndRejectsStaleIfMatch()
    {
        await using var a = await OpenAsync();
        await using var b = await OpenAsync();
        var old = await ScalarAsync(a, Put, "reuse", new byte[1], Old);
        await using var tx = await a.BeginTransactionAsync(TestToken);
        Assert.Equal(1L, await ScalarAsync(a, Sweep));
        var pending = ScalarAsync(b, Put, "reuse", new byte[2], Fresh);
        await WaitForBlockAsync(a, b);
        await tx.CommitAsync(TestToken);
        var current = await pending;
        Assert.Equal(DBNull.Value, await ScalarAsync(b, "SELECT put_file(42,'reuse','bad',$1,$1,$2)", Fresh, old!));
        Assert.Equal(current, await ScalarAsync(b, "SELECT version FROM files_index WHERE path='reuse'"));
    }

    // Use the same correlated lookup for all three cases. A stale hint gives no row,
    // allowing a caller to retry by path without ever serving obsolete bytes.
    private const string SelectData = """
        SELECT (SELECT d.data FROM files_data d WHERE d.tenant_id=i.tenant_id
                AND d.data_period=i.data_period AND d.version=i.version
        """;
    private const string FromIndex = """
        ) FROM files_index i WHERE i.tenant_id=$1 AND i.path=$2 AND i.data_expires_at > '2029-12-31 00:00Z'
        """;
    private const string Read = SelectData + FromIndex;
    private const string ByPeriod = SelectData + " AND d.data_period=$3" + FromIndex + " AND i.data_period=$3";
    private const string Hinted = ByPeriod + " AND i.version=$4";

    [Fact]
    public async Task LocatorMustMatchCurrentPathTenantAndVersion()
    {
        await using var db = await OpenAsync();
        var key = await ScalarAsync(db, Put, "locator", new byte[1], Fresh);
        var day = DateOnly.FromDateTime(Fresh.UtcDateTime);
        Assert.Equal(new byte[1], Assert.IsType<byte[]>(await ScalarAsync(db, Hinted, 42, "locator", day, key!)));
        Assert.Null(await ScalarAsync(db, Hinted, 43, "locator", day, key!));
        Assert.Null(await ScalarAsync(db, Hinted, 42, "locator", day.AddMonths(1), key!));
        await ScalarAsync(db, Put, "locator", new byte[2], Fresh);
        Assert.Null(await ScalarAsync(db, Hinted, 42, "locator", day, key!));
        Assert.Equal(new byte[2], Assert.IsType<byte[]>(await ScalarAsync(db, Read, 42, "locator")));
    }

    [Fact]
    public async Task ParallelSweepsSkipLockedRowsAndRetryAfterRollback()
    {
        await using var a = await OpenAsync();
        await using var b = await OpenAsync();
        await ScalarAsync(a, Put, "one", new byte[1], Old);
        await ScalarAsync(a, Put, "two", new byte[1], Old);
        await using var tx = await a.BeginTransactionAsync(TestToken);
        var locked = Assert.IsType<Guid>(await ScalarAsync(a, "SELECT * FROM sweep('2030-03-01 00:00Z',1)"));
        var deleted = Assert.IsType<Guid>(await ScalarAsync(b, "SELECT * FROM sweep('2030-03-01 00:00Z',1)"));
        Assert.NotEqual(locked, deleted);
        Assert.Equal(0L, await ScalarAsync(b, Sweep));
        await tx.RollbackAsync(TestToken);
        Assert.Equal(locked, await ScalarAsync(b, "SELECT * FROM sweep('2030-03-01 00:00Z',1)"));
        Assert.Equal(0L, await ScalarAsync(b, Sweep));
    }

    [Fact(Explicit = true)]
    public async Task CompareLookupPlans()
    {
        await using var db = await OpenAsync();
        await ScalarAsync(db, """
            INSERT INTO files_index (tenant_id,path,version,data_period,meta_period,data_expires_at,metadata_expires_at)
            SELECT n%37+1,'file/'||n,gen_random_uuid(),period,period,period,period
            FROM generate_series(1,120000) AS n
            CROSS JOIN LATERAL (SELECT make_date(2030,1+n%12,1) AS period) AS d;
            INSERT INTO files_data (version,tenant_id,data_period,data)
                SELECT version,tenant_id,data_period,convert_to(repeat('x',256),'UTF8')
                FROM files_index WHERE tenant_id<=37;
            INSERT INTO files_meta (version,tenant_id,meta_period,size,created_at,modified_at)
                SELECT version,tenant_id,meta_period,256,now(),now() FROM files_index WHERE tenant_id<=37;
            ANALYZE files_index; ANALYZE files_data; ANALYZE files_meta;
            """);
        output.WriteLine($"PostgreSQL {db.PostgreSqlVersion}");
        const int tenant = 60006 % 37 + 1;
        const string path = "file/60006";
        var key = await ScalarAsync(db, "SELECT version FROM files_index WHERE tenant_id=$1 AND path=$2", tenant, path);
        var plain = new object[] { tenant, path };
        var hinted = new object[] { tenant, path, new DateOnly(2030, 7, 1), key! };
        await using var byPath = await ExplainAsync(db, Read, plain);
        await using var byPeriod = await ExplainAsync(db, ByPeriod, hinted[..3]);
        await using var byLocator = await ExplainAsync(db, Hinted, hinted);
        await CompareAsync([byPath, byPeriod, byLocator]);
        var timer = Stopwatch.StartNew();
        for (int i = 0; i < 20; i++) Assert.Equal(1000L, await ScalarAsync(db, Sweep));
        Assert.Equal(0L, await ScalarAsync(db, Sweep));
        output.WriteLine($"20,000 catalog rows, 20 autocommit batches: {timer.Elapsed.TotalMilliseconds:F1} ms");
    }

    private async Task<NpgsqlCommand> ExplainAsync(NpgsqlConnection db, string sql, object[] values)
    {
        var json = await ScalarAsync(db, "EXPLAIN (ANALYZE, BUFFERS, FORMAT JSON) " + sql, values);
        using var doc = JsonDocument.Parse(Assert.IsType<string>(json));
        var root = doc.RootElement[0];
        var leaves = DataScans(root.GetProperty("Plan")).ToArray();
        int active = leaves.Count(n => n.GetProperty("Actual Loops").GetInt32() > 0);
        output.WriteLine($"Lookup ({values.Length} parameters): planned {leaves.Length}, scanned {active}, " +
            $"planning {root.GetProperty("Planning Time")} ms, execution {root.GetProperty("Execution Time")} ms");
        Assert.Equal(1, active);

        var cmd = new NpgsqlCommand(sql, db);
        try
        {
            foreach (var value in values) cmd.Parameters.AddWithValue(value);
            await cmd.PrepareAsync(TestToken);
            return cmd;
        }
        catch
        {
            await cmd.DisposeAsync();
            throw;
        }
    }

    private async Task CompareAsync(NpgsqlCommand[] commands)
    {
        const int count = 500;
        var samples = commands.Select(_ => new double[count]).ToArray();
        // Rotate the first query to distribute warm-up and scheduling noise.
        for (int round = 0; round < count + 20; round++)
        {
            for (int offset = 0; offset < commands.Length; offset++)
            {
                int i = (round + offset) % commands.Length;
                long start = Stopwatch.GetTimestamp();
                var data = await commands[i].ExecuteScalarAsync(TestToken);
                if (round >= 20) samples[i][round - 20] = Stopwatch.GetElapsedTime(start).TotalMicroseconds;
                Assert.Equal(256, Assert.IsType<byte[]>(data).Length);
            }
        }
        for (int i = 0; i < commands.Length; i++)
        {
            var times = samples[i];
            Array.Sort(times);
            output.WriteLine($"Prepared ({commands[i].Parameters.Count} parameters), {count} warm reads: " +
                $"p50 {times[249]:F1} us, p95 {times[474]:F1} us");
        }
    }

    private static IEnumerable<JsonElement> DataScans(JsonElement plan)
    {
        if (plan.TryGetProperty("Relation Name", out var name)
            && name.GetString()!.StartsWith("files_data", StringComparison.Ordinal))
        {
            yield return plan;
        }
        if (plan.TryGetProperty("Plans", out var children))
        {
            foreach (var child in children.EnumerateArray())
            {
                foreach (var node in DataScans(child)) yield return node;
            }
        }
    }
}
