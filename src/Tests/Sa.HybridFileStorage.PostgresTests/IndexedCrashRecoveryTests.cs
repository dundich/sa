using Npgsql;
using Sa.Data.PostgreSql;
using Sa.HybridFileStorage.Domain;
using Sa.HybridFileStorage.Postgres;
using Sa.HybridFileStorage.Providers;
using Sa.Partitional.PostgreSql;
using System.Diagnostics;
using System.Globalization;
using Testcontainers.PostgreSql;

namespace Sa.HybridFileStorage.PostgresTests;

public sealed partial class IndexedCrashRecoveryTests(IndexedCrashRecoveryTests.Server server) : IClassFixture<IndexedCrashRecoveryTests.Server>
{
    private static CancellationToken TestToken => TestContext.Current.CancellationToken;

    // Never use the fixture pool here. SIGKILL must only target this class's private postmaster.
    public sealed class Server : IAsyncDisposable
    {
        private readonly PostgreSqlContainer _container = new PostgreSqlBuilder("postgres:15")
            .WithAutoRemove(false).WithCommand("-c", "fsync=on", "-c", "full_page_writes=on", "-c", "synchronous_commit=on").Build();
        private bool _started;
        internal string CurrentConnection { get; private set; } = "";

        public async Task<IPgDataSource> ConnectAsync()
        {
            if (!_started)
            {
                await _container.StartAsync(TestToken);
                _started = true;
            }
            // Docker can assign a different port on restart.
            string mapping = await DockerAsync("port", _container.Id, "5432/tcp");
            var connection = new NpgsqlConnectionStringBuilder(_container.GetConnectionString())
            {
                Port = int.Parse(mapping.Split('\n')[0].Split(':')[^1], CultureInfo.InvariantCulture)
            };
            for (int i = 0; ; i++)
            {
                try
                {
                    await using var probe = new NpgsqlConnection(connection.ConnectionString);
                    await probe.OpenAsync(TestToken);
                    CurrentConnection = connection.ConnectionString;
                    return IPgDataSource.Create(CurrentConnection);
                }
                catch (NpgsqlException) when (i < 100)
                {
                    await Task.Delay(100, TestToken);
                }
            }
        }

        public async Task CrashAsync()
        {
            string id = _container.Id;
            Assert.Equal(64, id.Length);
            Assert.Equal(id, await DockerAsync("kill", "--signal=KILL", id));
            Assert.Equal("137", await DockerAsync("inspect", "-f", "{{.State.ExitCode}}", id));
            Assert.Equal(id, await DockerAsync("start", id));
        }

        private static async Task<string> DockerAsync(params string[] args)
        {
            var info = new ProcessStartInfo("docker") { RedirectStandardOutput = true, UseShellExecute = false };
            foreach (string arg in args) info.ArgumentList.Add(arg);
            using var process = Process.Start(info)!;
            string result = await process.StandardOutput.ReadToEndAsync(TestToken);
            await process.WaitForExitAsync(TestToken);
            Assert.Equal(0, process.ExitCode);
            return result.Trim();
        }

        public ValueTask DisposeAsync() => _container.DisposeAsync();
    }

    internal sealed class Clock : TimeProvider
    {
        internal DateTimeOffset Now { get; set; } = new(2030, 1, 2, 12, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => Now;
    }

    [Theory(Explicit = true)]
    [InlineData("data", true)]
    [InlineData("data", false)]
    [InlineData("meta", true)]
    [InlineData("meta", false)]
    public Task RecoverAfterPostmasterKill(string kind, bool pending)
        => RecoverAsync(kind, pending, Recovery.Single);

    [Theory(Explicit = true)]
    [InlineData("data", true)]
    [InlineData("data", false)]
    [InlineData("meta", true)]
    [InlineData("meta", false)]
    public Task ConcurrentRecoveryAfterPostmasterKill(string kind, bool pending)
        => RecoverAsync(kind, pending, Recovery.Concurrent);

    private enum Recovery { Single, Concurrent, BeforeDrop, BeforeCommit }

    internal static PostgresFileStorageOptions Settings(string table) => new()
    {
        TableName = table,
        PartitionMode = FilePartitionMode.Indexed,
        DataRetention = new() { Days = 1 },
        MetadataRetention = new() { Months = 1 },
        RetirementStrategy = PartitionRetirementStrategy.DetachConcurrently,
        DropDelay = TimeSpan.Zero
    };

    private async Task RecoverAsync(string kind, bool pending, Recovery mode)
    {
        bool concurrent = mode != Recovery.Single;
        var clock = new Clock();
        string table = mode.ToString().ToLowerInvariant() + "_" + kind + (pending ? "_pending" : "_detached");
        var options = Settings(table);
        await using var db = await server.ConnectAsync();
        const string identity = "SELECT system_identifier::text FROM pg_control_system() WHERE current_setting('fsync')='on' AND current_setting('full_page_writes')='on' AND current_setting('synchronous_commit')='on'";
        var cluster = await db.ExecuteScalarTypedAsync<string>(identity, cancellationToken: TestToken);
        Assert.NotNull(cluster);
        var storage = new PostgresFileStorage(db, options, clock);
        var input = new UploadFileInput { TenantId = 42, FileName = "expired" };
        using var content = new MemoryStream([42]);
        await storage.UploadAsync(input, content, TestToken);
        var path = input with { FileName = "replace" };
        if (concurrent)
        {
            using var original = new MemoryStream([1]);
            await storage.UploadAsync(path, original, TestToken);
        }
        var keep = input with { FileName = "keep", NeverExpire = true };
        if (concurrent)
        {
            using var previous = new MemoryStream([72]);
            await storage.UploadAsync(keep, previous, TestToken);
        }
        using var permanent = new MemoryStream([73]);
        var saved = await storage.UploadAsync(keep, permanent, TestToken);
        clock.Now = clock.Now.AddDays(4);
        if (kind == "meta")
        {
            using var first = new ExpiryWorker(db, options, clock, null);
            await first.SweepAsync(TestToken);
            clock.Now = clock.Now.AddMonths(2);
        }

        string root = table + "_" + kind;
        string leaf = await db.ExecuteScalarTypedAsync<string>(
            $"SELECT id FROM public.__sa_partitions WHERE root='public.{root}' AND from_date IS NOT NULL",
            cancellationToken: TestToken) ?? throw new InvalidOperationException("Missing leaf");
        string state = $"""
            SELECT EXISTS(SELECT FROM public.__sa_partition_retirements j
                WHERE j.id='{leaf}' AND j.leaf_oid=to_regclass('{leaf}')
                  AND {(pending ? "j.drop_after IS NULL AND EXISTS" : "j.drop_after IS NOT NULL AND NOT EXISTS")}
                    (SELECT FROM pg_inherits WHERE inhrelid=j.leaf_oid {(pending ? "AND inhdetachpending" : "")}))
            """;
        await CrashDuringSweepAsync(db, options, clock, root, state, pending);
        await using var recovered = await server.ConnectAsync();
        Assert.Equal(cluster, await recovered.ExecuteScalarTypedAsync<string>(identity, cancellationToken: TestToken));
        Assert.True(await recovered.ExecuteScalarTypedAsync<bool>(state, cancellationToken: TestToken));
        if (concurrent)
        {
            await RaceAsync(recovered, options, clock, leaf, path, mode);
        }
        else
        {
            using var restart = new ExpiryWorker(recovered, options, clock, null);
            await restart.SweepAsync(TestToken);
            await restart.SweepAsync(TestToken);
        }
        int live = concurrent ? 2 : 1;
        int catalog = kind == "meta" ? live : live + 1;
        Assert.True(await recovered.ExecuteScalarTypedAsync<bool>($"""
            SELECT to_regclass('{leaf}') IS NULL
              AND NOT EXISTS(SELECT FROM public.__sa_partition_retirements WHERE id='{leaf}')
              AND NOT EXISTS(SELECT FROM public.__sa_partitions WHERE id='{leaf}')
              AND (SELECT count(*) FROM {table}_data)={live}
              AND (SELECT count(*) FROM {table}_meta)={catalog}
              AND (SELECT count(*) FROM {table}_index)={catalog}
            """, cancellationToken: TestToken));
        using var output = new MemoryStream();
        var reader = (IFileLocatorSource)new PostgresFileStorage(recovered, options, clock);
        Assert.True(await reader.TryDownloadAsync(saved.Id, Assert.IsType<FileLocator>(saved.Locator), CopyOutputAsync, TestToken));
        Assert.Equal(new byte[] { 73 }, output.ToArray());
        Task CopyOutputAsync(Stream source, CancellationToken token) => source.CopyToAsync(output, token);
    }

    private async Task RaceAsync(IPgDataSource db, PostgresFileStorageOptions options, Clock clock,
        string leaf, UploadFileInput path, Recovery mode)
    {
        bool beforeCommit = mode == Recovery.BeforeCommit;
        string operation = beforeCommit ? "DELETE" : "UPDATE OF drop_after";
        // Count attempted DDL even on rollback. This database belongs exclusively to this test class.
        await db.ExecuteNonQueryAsync($"""
            CREATE TABLE IF NOT EXISTS committed_drops (pid int);
            TRUNCATE committed_drops;
            CREATE SEQUENCE IF NOT EXISTS drop_attempts;
            ALTER SEQUENCE drop_attempts RESTART WITH 1;
            CREATE OR REPLACE FUNCTION count_drops() RETURNS event_trigger LANGUAGE plpgsql AS $$
            BEGIN
                PERFORM nextval('drop_attempts');
                INSERT INTO committed_drops VALUES (pg_backend_pid());
            END $$;
            DROP EVENT TRIGGER IF EXISTS count_drops;
            CREATE EVENT TRIGGER count_drops ON ddl_command_start WHEN TAG IN ('DROP TABLE')
                EXECUTE FUNCTION count_drops();
            CREATE OR REPLACE FUNCTION pause_retirement() RETURNS trigger LANGUAGE plpgsql AS $$
            BEGIN
                -- Only the test barrier may outlive the production DDL lock timeout.
                PERFORM set_config('lock_timeout', '0', true);
                PERFORM pg_advisory_xact_lock(8101, 42);
                IF TG_OP='DELETE' THEN RETURN OLD; END IF;
                RETURN NEW;
            END $$;
            CREATE OR REPLACE TRIGGER pause_retirement BEFORE {operation} ON __sa_partition_retirements
                FOR EACH ROW WHEN (OLD.id='{leaf}') EXECUTE FUNCTION pause_retirement();
            """, TestToken);
        var storage = new PostgresFileStorage(db, options, clock);
        using var before = new MemoryStream([2]);
        var old = await storage.UploadAsync(path, before, TestToken);
        await using var second = await server.ConnectAsync();
        await using var third = await server.ConnectAsync();
        await using var fourth = await server.ConnectAsync();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(45));
        var ct = timeout.Token;
        var race = new Race(options, clock, storage, path);
        var latest = mode == Recovery.Concurrent
            ? await CompeteAsync(race, [db, second, third, fourth], ct)
            : await KillOwnerAsync(race, db, [second, third, fourth], beforeCommit, ct);
        Assert.True(await db.ExecuteScalarTypedAsync<bool>($"""
            SELECT is_called AND last_value={(beforeCommit ? 2 : 1)}
                AND (SELECT count(*) FROM committed_drops)=1 FROM drop_attempts
            """, cancellationToken: ct));
        await db.ExecuteNonQueryAsync("""
            DROP EVENT TRIGGER count_drops;
            DROP TRIGGER pause_retirement ON __sa_partition_retirements;
            """, ct);
        Assert.Equal(old.Id, latest.Id);
        Assert.NotEqual(old.Locator, latest.Locator);
        var current = Assert.IsType<FileMetadata>(await storage.GetMetadataAsync(old.Id.ToString(), ct));
        Assert.Equal(latest.Locator, current.Locator);
        var reader = (IFileLocatorSource)storage;
        using var output = new MemoryStream();
        Task CopyAsync(Stream source, CancellationToken token) => source.CopyToAsync(output, token);
        Assert.False(await reader.TryDownloadAsync(old.Id, Assert.IsType<FileLocator>(old.Locator), CopyAsync, ct));
        Assert.True(await reader.TryDownloadAsync(latest.Id, Assert.IsType<FileLocator>(latest.Locator), CopyAsync, ct));
        Assert.Equal(new byte[] { 3 }, output.ToArray());
    }

    private sealed record Race(PostgresFileStorageOptions Options, Clock Clock, PostgresFileStorage Storage, UploadFileInput Path);

    private static async Task<StorageResult> CompeteAsync(Race race, IPgDataSource[] pools, CancellationToken token)
    {
        var db = pools[0];
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        var ct = timeout.Token;
        async Task SweepAsync(IPgDataSource pool, Task start)
        {
            using var worker = new ExpiryWorker(pool, race.Options, race.Clock, null);
            await start;
            await worker.SweepAsync(ct);
        }

        // Hold the winner at UPDATE drop_after, after FINALIZE but before the physical DROP.
        // A transaction holding the journal row would itself keep FINALIZE waiting for a snapshot.
        await using var connection = await db.OpenDbConnectionAsync(ct);
        await using var gate = new NpgsqlCommand("SELECT pg_advisory_lock(8101, 42)", connection);
        await gate.ExecuteNonQueryAsync(ct);
        int blocker = connection.ProcessID;
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var sweeps = pools.Select(pool => SweepAsync(pool, start.Task)).ToArray();
        start.SetResult();
        StorageResult latest;
        try
        {
            while (sweeps.Count(task => task.IsCompleted) < pools.Length - 1 ||
                !await db.ExecuteScalarTypedAsync<bool>($"""
                    SELECT count(*)=1 FROM pg_stat_activity WHERE {blocker}=ANY(pg_blocking_pids(pid))
                    AND query LIKE '%UPDATE%__sa_partition_retirements%drop_after%'
                    """, cancellationToken: ct))
            {
                if (sweeps.All(task => task.IsCompleted)) Assert.Fail("No worker resumed the journal entry.");
                await Task.Delay(20, ct);
            }
            Assert.Equal(3, sweeps.Count(task => task.IsCompletedSuccessfully));
            Assert.False(await db.ExecuteScalarTypedAsync<bool>("SELECT is_called FROM drop_attempts", cancellationToken: ct));
            using var during = new MemoryStream([3]);
            latest = await race.Storage.UploadAsync(race.Path, during, ct);
            gate.CommandText = "SELECT pg_advisory_unlock(8101, 42)";
            Assert.True(Assert.IsType<bool>(await gate.ExecuteScalarAsync(ct)));
        }
        catch
        {
            await timeout.CancelAsync();
            await Record.ExceptionAsync(() => Task.WhenAll(sweeps));
            throw;
        }
        await Task.WhenAll(sweeps);
        await Task.WhenAll(pools.Select(pool => SweepAsync(pool, Task.CompletedTask)));
        return latest;
    }

    private async Task CrashDuringSweepAsync(IPgDataSource db, PostgresFileStorageOptions options,
        Clock clock, string root, string state, bool pending)
    {
        await using var reader = await db.OpenDbConnectionAsync(TestToken);
        await using var hold = new NpgsqlCommand($"BEGIN; SELECT * FROM {root}", reader);
        if (pending) await hold.ExecuteNonQueryAsync(TestToken);
        using var worker = new ExpiryWorker(db, options with { DropDelay = TimeSpan.FromSeconds(5) }, clock, null);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        var sweep = worker.SweepAsync(timeout.Token);
        try
        {
            while (!sweep.IsCompleted)
            {
                try
                {
                    if (await db.ExecuteScalarTypedAsync<bool>(state, cancellationToken: timeout.Token)) break;
                }
                catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.UndefinedTable)
                {
                    // Journal creation is lazy.
                }
                await Task.Delay(20, timeout.Token);
            }
            Assert.False(sweep.IsCompleted);
            await server.CrashAsync();
            await Assert.ThrowsAnyAsync<NpgsqlException>(() => sweep);
            if (pending)
            {
                // Observe the dead reader socket before the pool tries to reset its transaction.
                hold.CommandText = "ROLLBACK";
                await Assert.ThrowsAnyAsync<NpgsqlException>(() => hold.ExecuteNonQueryAsync(TestToken));
            }
        }
        finally
        {
            await timeout.CancelAsync();
            if (!sweep.IsCompleted) await Record.ExceptionAsync(() => sweep);
        }
    }
}
