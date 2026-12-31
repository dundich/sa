using Npgsql;
using System.Diagnostics;

namespace Sa.HybridFileStorage.PostgresTests;

public sealed partial class LayoutLoadTests
{
    private const int Months = 36;
    private const int ClientCount = 8;
    private static readonly int HoldMs = Smoke ? 500 : 2000;
    private static readonly int WindowMs = Smoke ? 1000 : 5000;

    [Fact(Explicit = true)]
    public Task CompareConcurrentCleanup() => RunServerAsync(RunCleanupCasesAsync);

    private async Task RunCleanupCasesAsync(string connection, CancellationToken ct)
    {
        foreach (var (detach, hold) in new[] { (false, false), (true, false), (true, true), (false, true) })
            await RunCleanupCaseAsync(connection, detach, hold, null, ct);
    }

    private async Task RunCleanupCaseAsync(string connection, bool detach, bool hold, DelayedDrop? delay, CancellationToken ct)
    {
        var options = new NpgsqlConnectionStringBuilder(connection)
        {
            SearchPath = "bench",
            Timezone = "UTC",
            CommandTimeout = 3600
        };
        await using var pool = NpgsqlDataSource.Create(options.ConnectionString);
        await using var db = await pool.OpenConnectionAsync(ct);
        Log($"detach={detach} hold={hold} pg={db.PostgreSqlVersion} months={Months} rows={Rows}");
        await PrepareAsync(db, false, Months, ct);
        Assert.Equal(Expired, await ScalarAsync(db, "SELECT count(*) FROM data_0", ct));
        Assert.Equal(Expired, await ScalarAsync(db, "SELECT count(*) FROM meta_0", ct));
        await ExecuteAsync(db, "SET lock_timeout='15s'; SET statement_timeout='60s'", ct);
        await RunTrafficAsync(pool, db, detach, hold, delay, ct);
        await ExecuteAsync(db, "DROP SCHEMA bench CASCADE; CHECKPOINT", ct);
    }

    private readonly record struct Sample(double Start, double End)
    {
        internal double Duration => End - Start;
    }

    private sealed class TrafficClient(NpgsqlConnection connection, int id, int first)
    {
        internal int Pid => connection.ProcessID;
        internal bool Writer => id >= ClientCount / 2;
        internal List<Sample> Samples { get; } = [];
        internal int Added { get; private set; }

        internal async Task RunAsync(Stopwatch clock, CancellationToken stop, CancellationToken ct)
        {
            // Reserve alternating groups of 100 keys for reads and writes.
            // Writers have disjoint lanes. Each newly inserted name is unique in its lane.
            int lane = id % (ClientCount / 2);
            int capacity = (Rows - first) / ClientCount;
            while (!stop.IsCancellationRequested)
            {
                int i = Samples.Count;
                int pos = (int)(((long)i * 7919 % capacity) * (ClientCount / 2) + lane);
                int n = first + pos / 100 * 200 + pos % 100 + (Writer ? 100 : 0);
                double start = clock.Elapsed.TotalMilliseconds;
                if (Writer)
                {
                    bool create = i % 20 != 0;
                    Assert.True(i < capacity, "Writer exhausted the benchmark name range.");
                    Assert.True(await PutAsync(connection, 1 + n % 100, PathFor(n, create, Months), Guid.NewGuid(), false, ct));
                    if (create) Added++;
                }
                else
                {
                    await ReadActiveAsync(connection, n, ct);
                }
                Samples.Add(new Sample(start, clock.Elapsed.TotalMilliseconds));
            }
        }

        internal ValueTask CloseAsync() => connection.DisposeAsync();
    }

    private static async Task ReadActiveAsync(NpgsqlConnection db, int n, CancellationToken ct)
    {
        string path = PathFor(n, false, Months);
        await using var cmd = new NpgsqlCommand("""
            SELECT d.data FROM files_meta f JOIN files_data d USING (tenant_id,file_key,data_period)
            WHERE f.tenant_id=$1 AND f.path=$2 AND f.meta_period=$3 AND d.data_period=$3
            """, db);
        cmd.Parameters.AddWithValue(1 + n % 100);
        cmd.Parameters.AddWithValue(path);
        cmd.Parameters.AddWithValue(EventDate(path, Epoch));
        var data = Assert.IsType<byte[]>(await cmd.ExecuteScalarAsync(ct));
        Assert.Equal(n, System.Buffers.Binary.BinaryPrimitives.ReadInt32BigEndian(data));
    }

    private async Task RunTrafficAsync(NpgsqlDataSource pool, NpgsqlConnection db, bool detach, bool hold, DelayedDrop? delay, CancellationToken ct)
    {
        await using var observer = await pool.OpenConnectionAsync(ct);
        await using var reader = await pool.OpenConnectionAsync(ct);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var clients = new List<TrafficClient>();
        var clock = new Stopwatch();
        var tasks = new List<Task>();
        var locks = new LockSamples();
        double begin;
        double end;
        try
        {
            for (int i = 0; i < ClientCount; i++)
                clients.Add(new TrafficClient(await pool.OpenConnectionAsync(ct), i, delay?.First ?? Expired));
            clock.Start();
            tasks.AddRange(clients.Select(c => c.RunAsync(clock, stop.Token, ct)));
            await Task.Delay(WindowMs + (Smoke ? 300 : 2000), ct);
            tasks.Add(locks.ObserveAsync(observer, db.ProcessID, clients, clock, stop.Token, ct));
            if (hold)
            {
                await ExecuteAsync(reader, "BEGIN", ct);
                await ReadActiveAsync(reader, 0, ct);
            }
            begin = clock.Elapsed.TotalMilliseconds;
            if (hold) tasks.Add(ReleaseAsync(reader, ct));
            if (delay is null)
            {
                await RetireAsync(db, detach, ct);
                end = clock.Elapsed.TotalMilliseconds;
                await Task.Delay(WindowMs, ct);
            }
            else
            {
                await delay.RunAsync(db, clock, begin, ct);
                end = delay.Detached;
            }
        }
        finally
        {
            await stop.CancelAsync();
            try
            {
                await Task.WhenAll(tasks);
            }
            finally
            {
                foreach (var client in clients) await client.CloseAsync();
            }
        }
        Log($"initial_ddl_ms={end - begin:F1} {locks.Describe()}");
        foreach (bool write in new[] { false, true })
        {
            var samples = clients.Where(c => c.Writer == write).SelectMany(c => c.Samples).ToArray();
            ReportTraffic(write, "base", samples.Where(s => s.Start >= begin - WindowMs && s.End <= begin));
            if (delay is not null)
            {
                ReportDelay(delay, write, samples, begin);
                continue;
            }
            ReportTraffic(write, "overlap", samples.Where(s => s.Start <= end && s.End >= begin));
            ReportTraffic(write, "after", samples.Where(s => s.Start > end && s.End <= end + WindowMs));
        }
        // The DDL timeout must not cancel the full-table verification on a busy disk.
        await ExecuteAsync(db, "RESET statement_timeout", ct);
        long expected = Rows - Expired + clients.Sum(c => c.Added);
        Assert.Equal(expected, await ScalarAsync(db, "SELECT count(*) FROM files_data", ct));
        Assert.Equal(expected, await ScalarAsync(db, "SELECT count(*) FROM files_meta", ct));
        Assert.Equal(delay is { Seconds: null } ? 2 : 0, await ScalarAsync(db, """
            SELECT count(*) FROM pg_class WHERE relnamespace='bench'::regnamespace AND relname IN ('data_0','meta_0')
            """, ct));
        Log($"verified rows={expected}");
    }

    private async Task ReleaseAsync(NpgsqlConnection reader, CancellationToken ct)
    {
        var clock = Stopwatch.StartNew();
        await Task.Delay(HoldMs, ct);
        await ExecuteAsync(reader, "COMMIT", ct);
        Log($"released_ms={clock.Elapsed.TotalMilliseconds:F1}");
    }

    private async Task RetireAsync(NpgsqlConnection db, bool detach, CancellationToken ct)
    {
        foreach (string kind in new[] { "data", "meta" })
        {
            var clock = Stopwatch.StartNew();
            // CONCURRENTLY must be its own top-level command outside a transaction.
            if (detach) await ExecuteAsync(db, $"ALTER TABLE files_{kind} DETACH PARTITION {kind}_0 CONCURRENTLY", ct);
            double split = detach ? clock.Elapsed.TotalMilliseconds : 0;
            await ExecuteAsync(db, $"DROP TABLE {kind}_0", ct);
            Log($"{kind} detach_ms={split:F1} drop_ms={clock.Elapsed.TotalMilliseconds - split:F1}");
        }
    }

    private void ReportTraffic(bool write, string period, IEnumerable<Sample> samples)
    {
        var times = samples.Select(s => s.Duration * 1000).ToArray();
        Assert.NotEmpty(times);
        Log($"write={write} {period} n={times.Length} {Stats(times)} max_ms={times.Max() / 1000:F1} over100ms={times.Count(t => t > 100000)}");
    }

    private sealed class LockSamples
    {
        private readonly HashSet<string> _modes = [];
        private int _peak;
        private int _ddlPeak;
        private int _ddlPolls;
        private int _peakReads;
        private int _peakWrites;
        private double? _first;
        private double _last;
        private int _polls;

        internal async Task ObserveAsync(NpgsqlConnection db, int ddl, List<TrafficClient> clients,
            Stopwatch clock, CancellationToken stop, CancellationToken ct)
        {
            await using var cmd = new NpgsqlCommand("""
                SELECT l.pid, l.mode, l.granted, coalesce(c.relname::text,l.locktype),
                       CASE WHEN l.pid<>$1 AND NOT l.granted THEN $1=ANY(pg_blocking_pids(l.pid)) ELSE false END
                FROM pg_locks l LEFT JOIN pg_class c ON c.oid=l.relation
                WHERE (l.pid=$1 AND (NOT l.granted OR c.relname IN ('files_meta','files_data')))
                   OR (l.pid=ANY($2) AND NOT l.granted)
                """, db);
            cmd.Parameters.AddWithValue(ddl);
            cmd.Parameters.AddWithValue(clients.Select(c => c.Pid).ToArray());
            while (!stop.IsCancellationRequested)
            {
                int reads = 0;
                int blocked = 0;
                int writes = 0;
                await using (var result = await cmd.ExecuteReaderAsync(ct))
                {
                    while (await result.ReadAsync(ct))
                    {
                        int pid = result.GetInt32(0);
                        bool granted = result.GetBoolean(2);
                        string owner = pid == ddl ? "ddl" : "client";
                        _modes.Add($"{owner}/{result.GetString(3)}/{result.GetString(1)}/{(granted ? "held" : "wait")}");
                        if (pid == ddl) continue;
                        if (result.GetBoolean(4)) blocked++;
                        if (clients.Single(c => c.Pid == pid).Writer) writes++;
                        else reads++;
                    }
                }
                _polls++;
                if (blocked != 0) _ddlPolls++;
                _ddlPeak = Math.Max(_ddlPeak, blocked);
                _peak = Math.Max(_peak, reads + writes);
                _peakReads = Math.Max(_peakReads, reads);
                _peakWrites = Math.Max(_peakWrites, writes);
                if (reads + writes > 0)
                {
                    _last = clock.Elapsed.TotalMilliseconds;
                    _first ??= _last;
                }
                await Task.Delay(20, ct);
            }
        }

        internal string Describe() => FormattableString.Invariant(
            $"polls={_polls} ddl_blocked_peak={_ddlPeak} ddl_blocked_polls={_ddlPolls} waiting={_peak} reads={_peakReads} writes={_peakWrites} wait_span_ms={_last - (_first ?? 0):F1} modes={string.Join(",", _modes)}");
    }
}
