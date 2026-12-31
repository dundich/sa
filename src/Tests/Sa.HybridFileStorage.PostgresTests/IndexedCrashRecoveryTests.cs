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

public sealed class IndexedCrashRecoveryTests(IndexedCrashRecoveryTests.Server server) : IClassFixture<IndexedCrashRecoveryTests.Server>
{
    private static CancellationToken TestToken => TestContext.Current.CancellationToken;

    // Never use the fixture pool here. SIGKILL must only target this class's private postmaster.
    public sealed class Server : IAsyncDisposable
    {
        private readonly PostgreSqlContainer _container = new PostgreSqlBuilder("postgres:15")
            .WithAutoRemove(false).WithCommand("-c", "fsync=on", "-c", "full_page_writes=on", "-c", "synchronous_commit=on").Build();
        private bool _started;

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
                    return IPgDataSource.Create(connection.ConnectionString);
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

    private sealed class Clock : TimeProvider
    {
        internal DateTimeOffset Now { get; set; } = new(2030, 1, 2, 12, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => Now;
    }

    [Theory(Explicit = true)]
    [InlineData("data", true)]
    [InlineData("data", false)]
    [InlineData("meta", true)]
    [InlineData("meta", false)]
    public async Task RecoverAfterPostmasterKill(string kind, bool pending)
    {
        var clock = new Clock();
        string table = "crash_" + kind + (pending ? "_pending" : "_detached");
        var options = new PostgresFileStorageOptions
        {
            TableName = table,
            PartitionMode = FilePartitionMode.Indexed,
            DataRetention = new() { Days = 1 },
            MetadataRetention = new() { Months = 1 },
            RetirementStrategy = PartitionRetirementStrategy.DetachConcurrently,
            DropDelay = TimeSpan.Zero
        };
        await using var db = await server.ConnectAsync();
        const string identity = "SELECT system_identifier::text FROM pg_control_system() WHERE current_setting('fsync')='on' AND current_setting('full_page_writes')='on' AND current_setting('synchronous_commit')='on'";
        var cluster = await db.ExecuteScalarTypedAsync<string>(identity, cancellationToken: TestToken);
        Assert.NotNull(cluster);
        var storage = new PostgresFileStorage(db, options, clock);
        var input = new UploadFileInput { TenantId = 42, FileName = "expired" };
        using var content = new MemoryStream([42]);
        await storage.UploadAsync(input, content, TestToken);
        using var permanent = new MemoryStream([73]);
        var saved = await storage.UploadAsync(input with { FileName = "keep", NeverExpire = true }, permanent, TestToken);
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
        using var restart = new ExpiryWorker(recovered, options, clock, null);
        await restart.SweepAsync(TestToken);
        await restart.SweepAsync(TestToken);
        Assert.True(await recovered.ExecuteScalarTypedAsync<bool>($"""
            SELECT to_regclass('{leaf}') IS NULL
              AND NOT EXISTS(SELECT FROM public.__sa_partition_retirements WHERE id='{leaf}')
              AND NOT EXISTS(SELECT FROM public.__sa_partitions WHERE id='{leaf}')
              AND (SELECT count(*) FROM {table}_data)=1
              AND (SELECT count(*) FROM {table}_meta)={(kind == "meta" ? 1 : 2)}
              AND (SELECT count(*) FROM {table}_index)={(kind == "meta" ? 1 : 2)}
            """, cancellationToken: TestToken));
        using var output = new MemoryStream();
        var reader = (IFileLocatorSource)new PostgresFileStorage(recovered, options, clock);
        Assert.True(await reader.TryDownloadAsync(saved.Id, Assert.IsType<FileLocator>(saved.Locator), CopyOutputAsync, TestToken));
        Assert.Equal(new byte[] { 73 }, output.ToArray());
        Task CopyOutputAsync(Stream source, CancellationToken token) => source.CopyToAsync(output, token);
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
