using Npgsql;
using Testcontainers.PostgreSql;

namespace Sa.HybridFileStorage.PostgresTests;

public sealed partial class LayoutLoadTests(ITestOutputHelper output)
{
    private static readonly bool Smoke = Environment.GetEnvironmentVariable("SA_LAYOUT_SMOKE") == "1";
    private static readonly int Rows = Smoke ? 20_000 : 10_000_000;
    private const long GiB = 1L << 30;

    private void Log(FormattableString message) => output.WriteLine("LAYOUT " + FormattableString.Invariant(message));

    [Fact(Explicit = true)]
    public Task CompareLayouts() => RunServerAsync(RunLayoutsAsync);

    private async Task RunLayoutsAsync(string connection, CancellationToken ct)
    {
        foreach (int months in new[] { 3, 12, 36, 60 })
        {
            bool first = months is 3 or 36;
            await CaseAsync(connection, first, months, ct);
            await CaseAsync(connection, !first, months, ct);
        }
    }

    private async Task RunServerAsync(Func<string, CancellationToken, Task> run)
    {
        var drive = new DriveInfo(Environment.GetEnvironmentVariable("SA_PG_LOAD_VOLUME")
            ?? throw new InvalidOperationException("Set SA_PG_LOAD_VOLUME to the local Docker data mount."));
        long initial = drive.AvailableFreeSpace;
        if (initial < 32 * GiB) throw new IOException("Need 32 GiB free before starting.");
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var monitor = MonitorAsync(drive, initial, limit);
        try
        {
            await using var server = new PostgreSqlBuilder("postgres:15")
                .WithCommand("-c", "fsync=on", "-c", "synchronous_commit=on", "-c", "full_page_writes=on",
                    "-c", "shared_buffers=512MB", "-c", "wal_level=minimal", "-c", "max_wal_senders=0", "-c", "autovacuum=off").Build();
            await server.StartAsync(limit.Token);
            await run(server.GetConnectionString(), limit.Token);
        }
        finally
        {
            await limit.CancelAsync();
            Log($"peakGiB={(initial - await monitor) / (double)GiB:F2}");
        }
    }

    private static async Task<long> MonitorAsync(DriveInfo drive, long initial, CancellationTokenSource limit)
    {
        long low = initial;
        try
        {
            while (true)
            {
                low = Math.Min(low, drive.AvailableFreeSpace);
                if (initial - low >= 14 * GiB) throw new IOException("Docker volume budget reached.");
                await Task.Delay(1000, limit.Token);
            }
        }
        catch (OperationCanceledException) when (limit.IsCancellationRequested)
        {
            return low;
        }
        catch
        {
            await limit.CancelAsync();
            throw;
        }
    }

    private async Task CaseAsync(string connection, bool indexed, int months, CancellationToken ct)
    {
        var options = new NpgsqlConnectionStringBuilder(connection) { SearchPath = "bench", Timezone = "UTC", CommandTimeout = 3600 };
        await using var pool = NpgsqlDataSource.Create(options.ConnectionString);
        await using var db = await pool.OpenConnectionAsync(ct);
        Log($"indexed={indexed} months={months} rows={Rows} pg={db.PostgreSqlVersion}");
        await PrepareAsync(db, indexed, months, ct);
        string catalog = indexed ? "files_index" : "files_meta";
        foreach (string mode in new[] { "hit", "locator", "miss" })
            await ReadsAsync(db, catalog, months, mode, ct);
        await WritesAsync(pool, db, catalog, months, ct);
        await CleanupAsync(db, indexed, ct);
        await ExecuteAsync(db, "DROP SCHEMA bench CASCADE; CHECKPOINT", ct);
    }

    private async Task PrepareAsync(NpgsqlConnection db, bool indexed, int months, CancellationToken ct)
    {
        Assert.Equal(1, await ScalarAsync(db, """
            SELECT count(*) WHERE current_setting('fsync')='on' AND current_setting('synchronous_commit')='on'
                AND current_setting('full_page_writes')='on' AND current_setting('transaction_isolation')='read committed'
            """, ct));
        await ExecuteAsync(db, """
            CREATE SCHEMA bench; SET max_parallel_workers_per_gather=0; SET max_parallel_maintenance_workers=0;
            SET maintenance_work_mem='512MB'; SET work_mem='64MB'; SET temp_file_limit='2GB';
            """, ct);
        await ProvisionAsync(db, indexed, months, ct);
    }

    private static async Task<long> ScalarAsync(NpgsqlConnection db, string sql, CancellationToken ct)
    {
        await using var cmd = new NpgsqlCommand(sql, db);
        return (long)(await cmd.ExecuteScalarAsync(ct))!;
    }

    private static async Task<int> ExecuteAsync(NpgsqlConnection db, string sql, CancellationToken ct)
    {
        await using var cmd = new NpgsqlCommand(sql, db);
        return await cmd.ExecuteNonQueryAsync(ct);
    }
}
