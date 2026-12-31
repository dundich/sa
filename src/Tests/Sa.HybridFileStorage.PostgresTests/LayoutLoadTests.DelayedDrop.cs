using Npgsql;
using System.Diagnostics;
using System.Globalization;

namespace Sa.HybridFileStorage.PostgresTests;

public sealed partial class LayoutLoadTests
{
    private static readonly int?[] Delays = [null, 5, 0, 30, 1];

    [Fact(Explicit = true)]
    public Task CompareDelayedDrop() => RunServerAsync(RunDelayedCasesAsync);

    private async Task RunDelayedCasesAsync(string connection, CancellationToken ct)
    {
        string? selected = Environment.GetEnvironmentVariable("SA_LAYOUT_DELAY");
        bool ran = false;
        foreach (int? seconds in Delays)
        {
            string label = seconds?.ToString(CultureInfo.InvariantCulture) ?? "none";
            if (selected is not null && selected != label) continue;
            Log($"delay={label}");
            await RunCleanupCaseAsync(connection, true, false, new DelayedDrop(seconds), ct);
            ran = true;
        }
        Assert.True(ran, "SA_LAYOUT_DELAY must be none, 0, 1, 5 or 30.");
    }

    [Fact(Explicit = true)]
    public Task CompareWarmDrop() => RunServerAsync(RunWarmAsync);

    private async Task RunWarmAsync(string connection, CancellationToken ct)
    {
        var options = new NpgsqlConnectionStringBuilder(connection)
        {
            SearchPath = "bench",
            Timezone = "UTC",
            CommandTimeout = 3600
        };
        await using var pool = NpgsqlDataSource.Create(options.ConnectionString);
        await using var db = await pool.OpenConnectionAsync(ct);
        Log($"warm pg={db.PostgreSqlVersion} months={Months} rows={Rows}");
        await PrepareAsync(db, false, Months, ct);
        await ExecuteAsync(db, "CREATE EXTENSION pg_prewarm WITH SCHEMA public", ct);
        var delays = Environment.GetEnvironmentVariable("SA_LAYOUT_REVERSE") == "1" ? Delays.Reverse().ToArray() : Delays;
        for (int i = 0; i < delays.Length; i++)
        {
            if (i > 0) await ResetPeriodsAsync(db, ct);
            await ExecuteAsync(db, """
                CHECKPOINT;
                SELECT public.pg_prewarm(oid) FROM pg_class WHERE relnamespace='bench'::regnamespace
                    AND (relname IN ('data_35','meta_35') OR oid IN
                        (SELECT indexrelid FROM pg_index WHERE indrelid IN ('data_35'::regclass,'meta_35'::regclass)));
                SET lock_timeout='15s'; SET statement_timeout='60s';
                """, ct);
            Log($"delay={delays[i]?.ToString(CultureInfo.InvariantCulture) ?? "none"}");
            await RunTrafficAsync(pool, db, true, false, new DelayedDrop(delays[i], Smoke ? Expired : Rows - 200_000), ct);
        }
    }

    private static async Task ResetPeriodsAsync(NpgsqlConnection db, CancellationToken ct)
    {
        // Only the last month receives traffic. Restore the original populations between runs.
        await ExecuteAsync(db, "RESET statement_timeout; DROP TABLE IF EXISTS data_0,meta_0", ct);
        if (Smoke)
        {
            await ExecuteAsync(db, "DROP SCHEMA bench CASCADE; CREATE SCHEMA bench", ct);
            await ExecuteAsync(db, Roots(false) + Leaves(Months) + Seed(false, Months, 0, Rows)
                + Indexes(false) + PutFunction(false), ct);
            return;
        }
        int last = (Rows - Expired) / (Months - 1);
        await using var tx = await db.BeginTransactionAsync(ct);
        await ExecuteAsync(db, Leaves(1) + "TRUNCATE data_35,meta_35", ct);
        for (int n = 0; n < Expired; n += 200_000)
            Assert.Equal(400_000, await ExecuteAsync(db, Seed(false, Months, n, 200_000), ct));
        Assert.Equal(last * 2, await ExecuteAsync(db, Seed(false, Months, Rows - last, last), ct));
        await tx.CommitAsync(ct);
        await ExecuteAsync(db, "ANALYZE data_35; ANALYZE meta_35; ANALYZE data_0; ANALYZE meta_0", ct);
    }

    private sealed class DelayedDrop(int? seconds, int? first = null)
    {
        internal int First { get; } = first ?? Expired;
        internal int? Seconds { get; } = seconds;
        internal double Detached { get; private set; }
        internal double DropStart { get; private set; }
        internal double DropEnd { get; private set; }
        internal static int ObserveMs => Smoke ? 4000 : 40000;

        internal async Task RunAsync(NpgsqlConnection db, Stopwatch clock, double begin, CancellationToken ct)
        {
            await ExecuteAsync(db, "ALTER TABLE files_data DETACH PARTITION data_0 CONCURRENTLY", ct);
            await ExecuteAsync(db, "ALTER TABLE files_meta DETACH PARTITION meta_0 CONCURRENTLY", ct);
            Detached = clock.Elapsed.TotalMilliseconds;
            if (Seconds is int delay)
            {
                if (delay > 0) await Task.Delay(delay * (Smoke ? 50 : 1000), ct);
                DropStart = clock.Elapsed.TotalMilliseconds;
                await ExecuteAsync(db, "DROP TABLE data_0", ct);
                await ExecuteAsync(db, "DROP TABLE meta_0", ct);
                DropEnd = clock.Elapsed.TotalMilliseconds;
            }
            double remaining = Math.Max(begin + ObserveMs, DropEnd + WindowMs) - clock.Elapsed.TotalMilliseconds;
            if (remaining > 0) await Task.Delay(TimeSpan.FromMilliseconds(remaining + 1), ct);
        }
    }

    private void ReportDelay(DelayedDrop delay, bool write, Sample[] samples, double begin)
    {
        // Phase intersections capture in-flight stalls. The fixed window counts each start once.
        ReportTraffic(write, "detach", samples.Where(s => s.Start < delay.Detached && s.End > begin));
        if (delay.Seconds.HasValue)
        {
            if (!write) Log($"pause_ms={delay.DropStart - delay.Detached:F1} drop_ms={delay.DropEnd - delay.DropStart:F1}");
            ReportTraffic(write, "drop", samples.Where(s => s.Start < delay.DropEnd && s.End > delay.DropStart));
        }
        double after = delay.Seconds.HasValue ? delay.DropEnd : delay.Detached;
        ReportTraffic(write, "after", samples.Where(s => s.Start >= after && s.Start < after + WindowMs));
        ReportTraffic(write, "fixed", samples.Where(s => s.Start >= begin && s.Start < begin + DelayedDrop.ObserveMs));
    }
}
