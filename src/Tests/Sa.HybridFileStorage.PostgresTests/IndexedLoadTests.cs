using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Sa.HybridFileStorage.Domain;
using Sa.HybridFileStorage.Postgres;
using System.Buffers.Binary;
using System.Diagnostics;
using System.Globalization;

namespace Sa.HybridFileStorage.PostgresTests;

/// <summary>Opt-in only. Uses one private Testcontainers database, one layout at a time.</summary>
public sealed partial class IndexedLoadTests(IndexedLoadTests.Fixture fixture, ITestOutputHelper output)
    : IClassFixture<IndexedLoadTests.Fixture>
{
    public sealed class Fixture : PostgresFileStorageFixture
    {
        public Fixture() : base("load_fixture") { }
    }

    private sealed class Clock : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => new(2030, 1, 1, 0, 0, 0, TimeSpan.Zero);
    }

    private static readonly bool Smoke = Environment.GetEnvironmentVariable("SA_PG_CLEANUP_SMOKE") == "1";
    private static readonly int Rows = Smoke ? 200_000 : 10_000_000;
    private const int Expired = 100_000;
    private const int Chunk = 100_000;
    private const int Workers = 8;
    private const int Writes = 500;
    private const long GiB = 1L << 30;
    private readonly Clock _clock = new();
    private static CancellationToken TestToken => TestContext.Current.CancellationToken;

    private void Log(FormattableString message) => output.WriteLine("LOAD " + FormattableString.Invariant(message));

    [Fact(Explicit = true)]
    public Task CompareTenMillion() => CompareAsync(cleanupOnly: false);

    [Fact(Explicit = true)]
    public Task CompareCatalogCleanup() => CompareAsync(cleanupOnly: true);

    private async Task CompareAsync(bool cleanupOnly)
    {
        string path = Environment.GetEnvironmentVariable("SA_PG_LOAD_VOLUME")
            ?? throw new InvalidOperationException("Set SA_PG_LOAD_VOLUME to the Docker data mount on the local host.");
        var drive = new DriveInfo(path);
        long initial = drive.AvailableFreeSpace;
        if (initial < 32 * GiB) throw new IOException("Need 32 GiB free before starting.");
        long floor = initial - 14 * GiB;
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(TestToken);
        var monitor = MonitorAsync(drive, floor, limit);
        try
        {
            await using var db = await fixture.DataSource.OpenDbConnectionAsync(limit.Token);
            Log($"pg={db.PostgreSqlVersion} disk={drive.Name} free={initial} rows={Rows} expired={Expired}");
            await using var cmd = new NpgsqlCommand("""
                SELECT current_setting('shared_buffers'), current_setting('fsync'), current_setting('synchronous_commit'),
                    current_setting('max_wal_size'), current_setting('full_page_writes')
                """, db);
            await using (var reader = await cmd.ExecuteReaderAsync(limit.Token))
            {
                Assert.True(await reader.ReadAsync(limit.Token));
                Log($"buffers={reader[0]} fsync={reader[1]} sync={reader[2]} wal={reader[3]} fpw={reader[4]}");
            }
            if (Smoke && !cleanupOnly) throw new InvalidOperationException("Smoke mode requires catalog cleanup.");
            foreach (int hash in new[] { 0, 16, 64 })
            {
                await RunLayoutAsync(db, hash, cleanupOnly, limit.Token);
                Log($"hash={hash} released free={drive.AvailableFreeSpace}");
            }
        }
        finally
        {
            await limit.CancelAsync();
            Log($"peak_disk_delta={initial - await monitor}");
        }
    }

    private static async Task<long> MonitorAsync(DriveInfo drive, long floor, CancellationTokenSource limit)
    {
        long low = drive.AvailableFreeSpace;
        try
        {
            while (true)
            {
                low = Math.Min(low, drive.AvailableFreeSpace);
                if (low < floor) throw new IOException("Stopping before exceeding the disk budget.");
                await Task.Delay(TimeSpan.FromSeconds(1), limit.Token);
            }
        }
        catch (OperationCanceledException) when (limit.IsCancellationRequested)
        {
            return low;
        }
        finally
        {
            await limit.CancelAsync();
        }
    }

    private static async Task<long> ScalarAsync(NpgsqlConnection db, string sql, CancellationToken ct)
    {
        await using var cmd = new NpgsqlCommand(sql, db) { CommandTimeout = 900 };
        return Assert.IsType<long>(await cmd.ExecuteScalarAsync(ct));
    }

    private static async Task<int> ExecuteAsync(NpgsqlConnection db, string sql, CancellationToken ct)
    {
        await using var cmd = new NpgsqlCommand(sql, db) { CommandTimeout = 900 };
        return await cmd.ExecuteNonQueryAsync(ct);
    }

    private async Task RunLayoutAsync(NpgsqlConnection db, int hash, bool cleanupOnly, CancellationToken ct)
    {
        var settings = new PostgresFileStorageOptions
        {
            SchemaName = "loadtest",
            TableName = "files",
            PartitionMode = FilePartitionMode.Indexed,
            IndexPartitions = hash,
            IndexModifiedAt = false,
            DataRetention = new() { Days = 30 },
            MetadataRetention = new() { Months = 1 },
            CleanupBatchSize = 1000
        };
        settings.Validate();
        await ExecuteAsync(db, "CREATE SCHEMA loadtest; SET search_path=loadtest; SET TIME ZONE 'UTC'; SET temp_file_limit='512MB'", ct);
        try
        {
            await SeedAsync(db, settings, ct);
            var pg = new PostgresFileStorage(fixture.DataSource, settings, _clock);
            if (cleanupOnly)
            {
                await CompareBatchesAsync(db, pg, hash, ct);
                return;
            }
            await using var sp = new ServiceCollection().AddSingleton<IFileStorage>(pg).AddSaHybridFileStorage().BuildServiceProvider();
            var storage = sp.GetRequiredService<IHybridFileStorage>();
            await ReadAsync(storage, hash, ct);
            await RaceAsync(db, pg, settings, ct);
        }
        finally
        {
            // Only the schema created above in this fixture's disposable database.
            if (db.State == System.Data.ConnectionState.Open)
                await ExecuteAsync(db, "DROP SCHEMA loadtest CASCADE; RESET search_path", TestToken);
        }
    }

    private async Task SeedAsync(NpgsqlConnection db, PostgresFileStorageOptions settings, CancellationToken ct)
    {
        var timer = Stopwatch.StartNew();
        var table = new PostgresFileStorageTable(fixture.DataSource, settings);
        var now = _clock.GetUtcNow();
        await table.EnsureWriteAsync(1, now.AddMonths(-2), now.AddDays(-17), ct);
        for (int day = 1; day <= 30; day++)
            await table.EnsureWriteAsync(1, now, now.AddDays(day), ct);
        int hash = settings.IndexPartitions;
        Log($"hash={hash} provisioned");
        for (int start = 0; start < Rows; start += Chunk)
        {
            // Ascending UUIDs and contiguous paths keep bulk loading sequential even on a rotating disk.
            string data = start < Expired ? "2029-12-15" : now.AddDays(1 + (start / Chunk % 30)).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            string meta = start < Expired ? "2029-12-01" : "2030-02-01";
            string deadline = start < Expired ? "2029-12-31" : meta;
            string sql = FormattableString.Invariant($"""
                INSERT INTO files_index(tenant_id,path,extension,version,file_key,created_at,modified_at,
                    data_period,meta_period,expires_at,metadata_expires_at)
                SELECT 1+n/100000,'f/'||lpad(n::text,8,'0'),'',
                    lpad(to_hex(n),32,'0')::uuid,lpad(to_hex(n),32,'0')::uuid,
                    '2029-11-01','2029-11-01','{data}','{meta}','{data}','{deadline}'
                FROM generate_series({start},{start + Chunk - 1}) n;
                INSERT INTO files_data(file_key,tenant_id,data_period,expires_at,data)
                SELECT lpad(to_hex(n),32,'0')::uuid,1+n/100000,'{data}','{data}',int4send(n)
                FROM generate_series({start},{start + Chunk - 1}) n;
                INSERT INTO files_meta(file_key,tenant_id,meta_period,expires_at,size)
                SELECT lpad(to_hex(n),32,'0')::uuid,1+n/100000,'{meta}','{deadline}',4
                FROM generate_series({start},{start + Chunk - 1}) n;
                """);
            Assert.Equal(3 * Chunk, await ExecuteAsync(db, sql, ct));
            if (start == 0 || (start + Chunk) % 1_000_000 == 0)
                Log($"hash={hash} seeded={start + Chunk} seconds={timer.Elapsed.TotalSeconds:F1}");
        }
        await ExecuteAsync(db, "ANALYZE files_index; ANALYZE files_meta; ANALYZE files_data; CHECKPOINT", ct);
        long heap = await ScalarAsync(db, """
            SELECT sum(pg_table_size(oid))::bigint FROM pg_class WHERE relnamespace='loadtest'::regnamespace
                AND relkind='r' AND relname LIKE 'files_index%'
            """, ct);
        long indexes = await ScalarAsync(db, """
            SELECT sum(pg_indexes_size(oid))::bigint FROM pg_class WHERE relnamespace='loadtest'::regnamespace
                AND relkind='r' AND relname LIKE 'files_index%'
            """, ct);
        long bytes = await ScalarAsync(db, "SELECT pg_database_size(current_database())", ct);
        Log($"hash={hash} ready_s={timer.Elapsed.TotalSeconds:F1} catalog_heap={heap} indexes={indexes} db={bytes}");
    }

    private static FileId Id(int n) => FileId.Parse(FormattableString.Invariant($"pg://share/{1 + n / Chunk}/f/{n:D8}"));

    private DownloadOptions Hint(int n)
        => new()
        {
            Locator = new()
            {
                Key = Guid.ParseExact(n.ToString("x32", CultureInfo.InvariantCulture), "N").ToString("D"),
                DataPartition = _clock.GetUtcNow().AddDays(1 + n / Chunk % 30).ToString("yyyyMMdd", CultureInfo.InvariantCulture),
                MetadataPartition = "203002"
            }
        };

    private void Stats(int hash, string name, double[] samples, double elapsed)
    {
        Array.Sort(samples);
        double P(double quantile) => samples[(int)Math.Ceiling(quantile * samples.Length) - 1];
        Log($"hash={hash} {name} n={samples.Length} seconds={elapsed:F3} ops_s={samples.Length / elapsed:F1} p50_us={P(.50):F1} p95_us={P(.95):F1} p99_us={P(.99):F1}");
    }

    private async Task ReadAsync(IHybridFileStorage storage, int hash, CancellationToken ct)
    {
        const int count = 2000;
        var random = new Random(737);
        var buffer = new byte[4];
        async Task Consume(Stream input, CancellationToken token) => await input.ReadExactlyAsync(buffer, token);
        double[][] times = [new double[count], new double[count]];
        for (int i = -100; i < count; i++)
        {
            int n = random.Next(Expired, Rows);
            var id = Id(n);
            var hint = Hint(n);
            if (i < 0) Assert.Equal(hint.Locator, (await storage.GetInfoAsync(id, ct)).Locator);
            for (int pass = 0; pass < 2; pass++)
            {
                int variant = (i + pass) & 1;
                long start = Stopwatch.GetTimestamp();
                if (variant == 0) await storage.DownloadAsync(id, Consume, ct);
                else await storage.DownloadAsync(id, hint, Consume, ct);
                double elapsed = Stopwatch.GetElapsedTime(start).TotalMicroseconds;
                Assert.Equal(n, BinaryPrimitives.ReadInt32BigEndian(buffer));
                if (i >= 0) times[variant][i] = elapsed;
            }
        }
        Stats(hash, "id", times[0], times[0].Sum() / 1e6);
        Stats(hash, "locator", times[1], times[1].Sum() / 1e6);
    }

    private static async Task<StorageResult> WriteAsync(PostgresFileStorage pg, int n, int value, CancellationToken ct)
    {
        var id = Id(n);
        using var stream = new MemoryStream(BitConverter.GetBytes(value));
        return await pg.UploadAsync(new UploadFileInput { TenantId = id.TenantId, FileName = id.FileName }, stream, ct);
    }

    private async Task RaceAsync(NpgsqlConnection db, PostgresFileStorage pg, PostgresFileStorageOptions settings, CancellationToken ct)
    {
        int hash = settings.IndexPartitions;
        // Renew expired keys before the sweep. Live keys are overwritten concurrently with cleanup.
        const int renewed = 100;
        for (int n = 0; n < renewed; n++) await WriteAsync(pg, n, -1, ct);
        await OverwriteAsync(pg, hash, "overwrite", ct);
        using var worker = new ExpiryWorker(fixture.DataSource, settings, _clock, null);
        var timer = Stopwatch.StartNew();
        var sweep = SweepAsync();
        var mixed = OverwriteAsync(pg, hash, "mixed", ct);
        await Task.WhenAll(sweep, mixed);
        Assert.Equal(Expired - renewed, await sweep);
        long expected = Rows - Expired + renewed;
        foreach (string table in new[] { "files_index", "files_meta", "files_data" })
            Assert.Equal(expected, await ScalarAsync(db, $"SELECT count(*) FROM {table}", ct));
        Assert.Equal(renewed, await ScalarAsync(db, "SELECT count(*) FROM files WHERE tenant_id=1 AND metadata_expires_at>'2030-01-01'", ct));
        Log($"hash={hash} verified={expected} renewed={renewed}");

        async Task<int> SweepAsync()
        {
            int removed = 0;
            List<double> samples = [];
            int batch;
            do
            {
                long start = Stopwatch.GetTimestamp();
                batch = await worker.SweepAsync(ct);
                samples.Add(Stopwatch.GetElapsedTime(start).TotalMicroseconds);
                removed += batch;
            } while (batch == settings.CleanupBatchSize);
            double elapsed = timer.Elapsed.TotalSeconds;
            Stats(hash, "sweep", [.. samples], elapsed);
            Log($"hash={hash} removed={removed} rows_s={removed / elapsed:F1}");
            return removed;
        }
    }

    private async Task OverwriteAsync(PostgresFileStorage pg, int hash, string label, CancellationToken ct)
    {
        const int keys = 16;
        var times = new double[Workers * Writes];
        var versions = new StorageResult[times.Length];
        var timer = Stopwatch.StartNew();
        await Task.WhenAll(Enumerable.Range(0, Workers).Select(async worker =>
        {
            for (int i = 0; i < Writes; i++)
            {
                int slot = worker * Writes + i;
                int n = Expired + (i + worker) % keys;
                long start = Stopwatch.GetTimestamp();
                versions[slot] = await WriteAsync(pg, n, slot, ct);
                times[slot] = Stopwatch.GetElapsedTime(start).TotalMicroseconds;
            }
        }));
        Stats(hash, label, times, timer.Elapsed.TotalSeconds);
        Assert.Equal(versions.Length, versions.Select(x => x.Locator!.Key).Distinct().Count());
        for (int n = Expired; n < Expired + keys; n++)
        {
            var id = Id(n);
            var info = Assert.IsType<FileMetadata>(await pg.GetMetadataAsync(id.ToString(), ct));
            using var stream = new MemoryStream();
            Assert.True(await pg.DownloadAsync(id.ToString(), (source, token) => source.CopyToAsync(stream, token), ct));
            int winner = BitConverter.ToInt32(stream.ToArray());
            Assert.Equal(id, versions[winner].Id);
            Assert.Equal(info.Locator, versions[winner].Locator);
        }
    }
}
