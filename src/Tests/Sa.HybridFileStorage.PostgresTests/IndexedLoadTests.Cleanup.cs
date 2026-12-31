using Npgsql;
using Sa.HybridFileStorage.Postgres;
using System.Diagnostics;

namespace Sa.HybridFileStorage.PostgresTests;

public sealed partial class IndexedLoadTests
{
    private const int Renewed = 100;
    private const int Victims = Expired - Renewed;
    private const int HotKeys = 16;
    private const string Root = "loadtest.files_index";
    private const string Columns = """
        tenant_id,path,extension,version,file_key,created_at,modified_at,data_period,meta_period,expires_at,metadata_expires_at
        """;

    private readonly record struct SweepCase(int Batch, bool Leaves)
    {
        public override string ToString() => FormattableString.Invariant($"{(Leaves ? "leaf" : "root")}_{Batch}");
    }

    private async Task CompareBatchesAsync(NpgsqlConnection db, PostgresFileStorage pg, int hash, CancellationToken ct)
    {
        // Keep the content and metadata trees unchanged. Only the catalog is being timed.
        for (int n = 0; n < Renewed; n++) await WriteAsync(pg, n, -1, ct);
        await ExecuteAsync(db, $"""
            CREATE TEMP TABLE victims AS SELECT {Columns} FROM files_index
            WHERE tenant_id=1 AND cleanup_day < date '2030-01-01' ORDER BY path;
            """, ct);
        Assert.Equal(Victims, await ScalarAsync(db, "SELECT count(*) FROM victims", ct));
        Assert.Equal(Rows, await ScalarAsync(db, "SELECT count(*) FROM files_index", ct));
        var leaves = new List<string>();
        await using (var cmd = new NpgsqlCommand("""
            SELECT inhrelid::regclass::text FROM pg_inherits
            WHERE inhparent='loadtest.files_index'::regclass ORDER BY inhrelid
            """, db))
        await using (var reader = await cmd.ExecuteReaderAsync(ct))
        {
            while (await reader.ReadAsync(ct)) leaves.Add(reader.GetString(0));
        }
        Assert.Equal(hash, leaves.Count);
        var cases = new List<SweepCase>();
        foreach (int batch in Smoke ? new[] { 10000 } : new[] { 1000, 10000, 50000 })
        {
            cases.Add(new(batch, false));
            if (hash > 0) cases.Add(new(batch, true));
        }

        // Cold start costs are outside the timed windows. Reverse the second mixed pass.
        await OverwriteAsync(pg, hash, "warmup", ct);
        for (int pass = 0; pass < (Smoke ? 2 : 3); pass++)
        {
            if (pass == 2) cases.Reverse();
            if (pass > 0) await MeasureAsync(pg, hash, $"baseline{pass}", null, ct);
            foreach (var item in cases)
            {
                string name = $"pass{pass}_{item}";
                string[] targets = item.Leaves ? [.. leaves] : [Root];
                Task Sweep() => SweepCatalogAsync(db, targets, item.Batch, hash, name, ct);
                if (pass == 0) await Sweep();
                else await MeasureAsync(pg, hash, name, Sweep, ct);
                Assert.Equal(Renewed, await ScalarAsync(db, "SELECT count(*) FROM files_index WHERE tenant_id=1", ct));
                Assert.Equal(Renewed, await ScalarAsync(db, "SELECT count(*) FROM files_index WHERE tenant_id=1 AND metadata_expires_at>'2030-01-01'", ct));
                Log($"hash={hash} restoring={name}");
                Assert.Equal(Victims, await ExecuteAsync(db, $"INSERT INTO files_index({Columns}) SELECT * FROM victims ORDER BY path", ct));
                // Remove dead candidates before the next run to avoid repeated scans of obsolete index entries.
                Log($"hash={hash} vacuum={name}");
                await ExecuteAsync(db, "VACUUM (INDEX_CLEANUP ON, PARALLEL 0, TRUNCATE FALSE) files_index", ct);
            }
        }
        Assert.Equal(Rows, await ScalarAsync(db, "SELECT count(*) FROM files_index", ct));
        Assert.Equal(Renewed, await ScalarAsync(db, "SELECT count(*) FROM files WHERE tenant_id=1 AND metadata_expires_at>'2030-01-01'", ct));
        await ExecuteAsync(db, "DROP TABLE pg_temp.victims", ct);
        Log($"hash={hash} verified={Rows} renewed={Renewed}");
    }

    private async Task SweepCatalogAsync(NpgsqlConnection db, string[] targets, int batch, int hash, string name, CancellationToken ct)
    {
        int deleted = 0, statements = 0, largest = 0;
        double maxMs = 0;
        var timer = Stopwatch.StartNew();
        foreach (string target in targets)
        {
            // Fixed schema or PostgreSQL-quoted regclass of a direct child in this private schema.
            await using var cmd = new NpgsqlCommand($"""
                WITH expired AS (
                    SELECT tenant_id,path,version FROM {target}
                    WHERE cleanup_day < (@now AT TIME ZONE 'UTC')::date AND metadata_expires_at <= @now
                    ORDER BY cleanup_day LIMIT @batch FOR UPDATE SKIP LOCKED
                ) DELETE FROM {target} i USING expired e
                  WHERE i.tenant_id=e.tenant_id AND i.path=e.path AND i.version=e.version AND i.metadata_expires_at<=@now
                """, db)
            { CommandTimeout = 900 };
            cmd.Parameters.AddWithValue("now", _clock.GetUtcNow());
            cmd.Parameters.AddWithValue("batch", batch);
            int count;
            do
            {
                long start = Stopwatch.GetTimestamp();
                count = await cmd.ExecuteNonQueryAsync(ct);
                maxMs = Math.Max(maxMs, Stopwatch.GetElapsedTime(start).TotalMilliseconds);
                largest = Math.Max(largest, count);
                statements++;
                deleted += count;
                if (statements % 25 == 0 && timer.Elapsed.TotalSeconds > 10)
                    Log($"hash={hash} progress={name} deleted={deleted} seconds={timer.Elapsed.TotalSeconds:F2}");
            } while (count == batch);
        }
        double elapsed = timer.Elapsed.TotalSeconds;
        Log($"hash={hash} sweep={name} seconds={elapsed:F4} rows_s={deleted / elapsed:F1} deleted={deleted} statements={statements} largest={largest} max_ms={maxMs:F2}");
        Assert.Equal(Victims, deleted);
        Assert.InRange(largest, 1, batch);
    }

    private async Task MeasureAsync(PostgresFileStorage pg, int hash, string name, Func<Task>? sweep, CancellationToken ct)
    {
        // All eight clients write continuously through the final DELETE, including long HASH sweeps.
        var samples = Enumerable.Range(0, Workers).Select(_ => new List<double>()).ToArray();
        var last = new Dictionary<string, int>[Workers];
        int active = 0;
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int phase = 0;
        var writers = Enumerable.Range(0, Workers).Select(WriterAsync).ToArray();
        double elapsed;
        try
        {
            await ready.Task.WaitAsync(TimeSpan.FromSeconds(60), ct);
            var timer = Stopwatch.StartNew();
            Volatile.Write(ref phase, 1);
            if (sweep == null) await Task.Delay(TimeSpan.FromSeconds(4), ct);
            else await sweep();
            elapsed = timer.Elapsed.TotalSeconds;
        }
        finally
        {
            Volatile.Write(ref phase, 2);
            await Task.WhenAll(writers);
        }
        var times = samples.SelectMany(x => x).ToArray();
        Assert.NotEmpty(times);
        Stats(hash, "writers=" + name, times, elapsed);
        for (int n = Expired; n < Expired + HotKeys; n++)
        {
            var id = Id(n);
            var info = Assert.IsType<FileMetadata>(await pg.GetMetadataAsync(id.ToString(), ct));
            using var stream = new MemoryStream();
            Assert.True(await pg.DownloadAsync(id.ToString(), (source, token) => source.CopyToAsync(stream, token), ct));
            int value = BitConverter.ToInt32(stream.ToArray());
            Assert.Equal(value, last[value % Workers][info.Locator!.Key]);
        }

        async Task WriterAsync(int worker)
        {
            var latest = new Dictionary<int, (string Key, int Value)>();
            int i = 0;
            while (Volatile.Read(ref phase) != 2)
            {
                int n = Expired + (i + worker) % HotKeys;
                int value = i * Workers + worker;
                bool timed = Volatile.Read(ref phase) == 1;
                long start = Stopwatch.GetTimestamp();
                var result = await WriteAsync(pg, n, value, ct);
                double us = Stopwatch.GetElapsedTime(start).TotalMicroseconds;
                if (timed && Volatile.Read(ref phase) == 1) samples[worker].Add(us);
                latest[n] = (result.Locator!.Key, value);
                if (++i == HotKeys && Interlocked.Increment(ref active) == Workers) ready.TrySetResult();
            }
            last[worker] = latest.Values.ToDictionary(x => x.Key, x => x.Value);
        }
    }
}
