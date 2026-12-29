using Npgsql;
using System.Diagnostics;

namespace Sa.HybridFileStorage.PostgresTests;

public sealed partial class LayoutLoadTests
{
    private async Task CleanupAsync(NpgsqlConnection db, bool indexed, CancellationToken ct)
    {
        // Advance the virtual clock beyond the first period only.
        string old = PathFor(0, false, 3);
        Assert.Throws<InvalidOperationException>(() => EventDate(old, Epoch.AddMonths(1)));
        Assert.Equal(Expired, await ScalarAsync(db, "SELECT count(*) FROM data_0", ct));
        Assert.Equal(Expired, await ScalarAsync(db, "SELECT count(*) FROM meta_0", ct));
        long before = await ScalarAsync(db, "SELECT count(*) FROM files_data", ct);
        const string wal = "SELECT pg_wal_lsn_diff(pg_current_wal_insert_lsn(),'0/0')::bigint";
        long start = await ScalarAsync(db, wal, ct);
        var clock = Stopwatch.StartNew();
        await ExecuteAsync(db, "DROP TABLE data_0", ct);
        var data = clock.Elapsed;
        await ExecuteAsync(db, "DROP TABLE meta_0", ct);
        var meta = clock.Elapsed - data;
        int deleted = 0;
        if (indexed)
        {
            int batch;
            do
            {
                batch = await ExecuteAsync(db, """
                    WITH expired AS MATERIALIZED (
                        SELECT ctid FROM files_index WHERE cleanup_day < date '2035-02-01'
                        ORDER BY cleanup_day LIMIT 10000 FOR UPDATE SKIP LOCKED
                    )
                    DELETE FROM files_index f USING expired e WHERE f.ctid=e.ctid
                        AND f.cleanup_day < date '2035-02-01'
                    """, ct);
                deleted += batch;
            } while (batch > 0);
        }
        clock.Stop();
        long bytes = await ScalarAsync(db, wal, ct) - start;
        Log($"cleanup rows={Expired} data_ms={data.TotalMilliseconds:F2} meta_ms={meta.TotalMilliseconds:F2} deleted={deleted} total_ms={clock.Elapsed.TotalMilliseconds:F2} wal={bytes}");
        Assert.Equal(indexed ? Expired : 0, deleted);
        foreach (string table in indexed ? new[] { "files_data", "files_meta", "files_index" } : new[] { "files_data", "files_meta" })
            Assert.Equal(before - Expired, await ScalarAsync(db, $"SELECT count(*) FROM {table}", ct));
    }
}
