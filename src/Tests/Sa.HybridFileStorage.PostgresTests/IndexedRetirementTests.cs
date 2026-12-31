using Npgsql;
using Sa.Data.PostgreSql;
using Sa.HybridFileStorage.Domain;
using Sa.HybridFileStorage.Postgres;
using Sa.Partitional.PostgreSql;

namespace Sa.HybridFileStorage.PostgresTests;

public sealed class IndexedRetirementTests(IndexedRetirementTests.Fixture fixture) : IClassFixture<IndexedRetirementTests.Fixture>
{
    public sealed class Fixture : PostgresFileStorageFixture
    {
        public Fixture() : base("retirement_fixture", o => o.PartitionMode = FilePartitionMode.Indexed) { }
    }

    private sealed class Clock : TimeProvider
    {
        internal DateTimeOffset Now { get; set; } = new(2030, 1, 2, 12, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private static CancellationToken TestToken => TestContext.Current.CancellationToken;
    private static PostgresFileStorageOptions Options(string table) => new()
    {
        TableName = table,
        PartitionMode = FilePartitionMode.Indexed,
        DataRetention = new() { Days = 1 },
        MetadataRetention = new() { Months = 1 },
        RetirementStrategy = PartitionRetirementStrategy.DetachConcurrently,
        DropDelay = TimeSpan.Zero
    };

    private static async Task PutAsync(PostgresFileStorage storage, string name, bool forever = false)
    {
        using var contents = new MemoryStream([42]);
        await storage.UploadAsync(new UploadFileInput { TenantId = 42, FileName = name, NeverExpire = forever }, contents, TestToken);
    }

    private async Task<long> CountAsync(string source)
        => await fixture.DataSource.ExecuteScalarTypedAsync<long>($"SELECT count(*) FROM {source}", cancellationToken: TestToken);

    [Theory]
    [InlineData("data", true)]
    [InlineData("data", false)]
    [InlineData("meta", true)]
    [InlineData("meta", false)]
    public async Task RestartResumesRetirementAndPreservesCurrentFiles(string kind, bool pending)
    {
        var clock = new Clock();
        string table = "resume_" + kind + (pending ? "_pending" : "_detached");
        var options = Options(table);
        // Provision through the original strategy, then switch without changing any tables.
        var storage = new PostgresFileStorage(fixture.DataSource, options with { RetirementStrategy = PartitionRetirementStrategy.Drop }, clock);
        await PutAsync(storage, "expired");
        await PutAsync(storage, "permanent", true);
        await PutAsync(storage, "overwrite");
        clock.Now = clock.Now.AddDays(4);
        if (kind == "meta")
        {
            using var first = new ExpiryWorker(fixture.DataSource, options, clock, null);
            await first.SweepAsync(TestToken);
            Assert.Equal(1, await CountAsync(table + "_data"));
            Assert.Equal(3, await CountAsync(table + "_meta"));
            clock.Now = clock.Now.AddMonths(2);
        }

        string root = table + "_" + kind;
        string leaf = await fixture.DataSource.ExecuteScalarTypedAsync<string>($"""
            SELECT id FROM public.__sa_partitions WHERE root='public.{root}' AND from_date IS NOT NULL
            """, cancellationToken: TestToken) ?? throw new InvalidOperationException("Missing leaf");
        await InterruptAsync(options, clock, root, leaf, pending);
        Assert.Equal(1, await CountAsync($"public.__sa_partition_retirements WHERE id='{leaf}'"));
        await PutAsync(storage, "overwrite");
        using var restarted = new ExpiryWorker(fixture.DataSource, options.Copy(), clock, null);
        await restarted.SweepAsync(TestToken);
        await restarted.SweepAsync(TestToken);
        Assert.Equal(0, await CountAsync($"public.__sa_partition_retirements WHERE id='{leaf}'"));
        Assert.Equal(0, await CountAsync($"public.__sa_partitions WHERE id='{leaf}'"));
        Assert.Equal(0, await CountAsync($"pg_class WHERE oid=to_regclass('{leaf}')"));
        Assert.Equal(2, await CountAsync(table + "_data"));
        Assert.Equal(kind == "data" ? 3 : 2, await CountAsync(table + "_meta"));
        Assert.Equal(kind == "data" ? 3 : 2, await CountAsync(table + "_index"));
        Assert.Equal(1, await CountAsync(table + "_data_never"));
        Assert.Equal(1, await CountAsync(table + "_meta_never"));
    }

    private async Task InterruptAsync(PostgresFileStorageOptions options, Clock clock, string root, string leaf, bool pending)
    {
        await using var reader = await fixture.DataSource.OpenDbConnectionAsync(TestToken);
        await using var hold = new NpgsqlCommand($"BEGIN; SELECT * FROM public.{root}", reader);
        if (pending) await hold.ExecuteNonQueryAsync(TestToken);
        var condition = pending
            ? $"SELECT EXISTS(SELECT FROM pg_inherits WHERE inhrelid=to_regclass('{leaf}') AND inhdetachpending)"
            : $"SELECT EXISTS(SELECT FROM public.__sa_partition_retirements WHERE id='{leaf}' AND drop_after IS NOT NULL)";
        using var worker = new ExpiryWorker(fixture.DataSource, options with { DropDelay = TimeSpan.FromSeconds(2) }, clock, null);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(TestToken);
        stop.CancelAfter(TimeSpan.FromSeconds(20));
        var sweep = worker.SweepAsync(stop.Token);
        bool observed = false;
        try
        {
            while (!sweep.IsCompleted)
            {
                try
                {
                    observed = await fixture.DataSource.ExecuteScalarTypedAsync<bool>(condition, cancellationToken: stop.Token);
                    if (observed) break;
                }
                catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.UndefinedTable)
                {
                    // The journal is created lazily in the first retirement transaction.
                }
                await Task.Delay(10, stop.Token);
            }
        }
        finally
        {
            await stop.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => sweep);
        }
        Assert.True(observed);
        if (pending)
        {
            hold.CommandText = "ROLLBACK";
            await hold.ExecuteNonQueryAsync(TestToken);
        }
    }

    [Fact]
    public async Task MoreThanSixteenDaysRequestsAnotherSweep()
    {
        const string table = "many_expiry_days";
        var options = Options(table) with { CleanupBatchSize = 3 };
        var clock = new Clock();
        var storage = new PostgresFileStorage(fixture.DataSource, options, clock);
        for (int day = 0; day < 17; day++)
        {
            await PutAsync(storage, FormattableString.Invariant($"file{day}"));
            clock.Now = clock.Now.AddDays(1);
        }
        using var worker = new ExpiryWorker(fixture.DataSource, options, clock, null);
        Assert.Equal(options.CleanupBatchSize, await worker.SweepAsync(TestToken));
        // The last file has expired but its UTC day is still open.
        Assert.Equal(1, await CountAsync(table + "_data"));
        Assert.Equal(0, await worker.SweepAsync(TestToken));
        clock.Now = clock.Now.AddDays(1);
        Assert.Equal(0, await worker.SweepAsync(TestToken));
        Assert.Equal(0, await CountAsync(table + "_data"));
        Assert.Equal(17, await CountAsync(table + "_meta"));
        Assert.Equal(17, await CountAsync(table + "_index"));
    }

    [Fact]
    public async Task RestartNeverDropsAReplacementWithTheSameName()
    {
        var clock = new Clock();
        var options = Options("replaced_leaf");
        var storage = new PostgresFileStorage(fixture.DataSource, options, clock);
        await PutAsync(storage, "expired");
        clock.Now = clock.Now.AddDays(4);
        string leaf = await fixture.DataSource.ExecuteScalarTypedAsync<string>("""
            SELECT id FROM public.__sa_partitions WHERE root='public.replaced_leaf_data' AND from_date IS NOT NULL
            """, cancellationToken: TestToken) ?? throw new InvalidOperationException("Missing leaf");
        await InterruptAsync(options, clock, "replaced_leaf_data", leaf, false);
        await fixture.DataSource.ExecuteNonQueryAsync($"DROP TABLE {leaf}; CREATE TABLE {leaf}(id int); INSERT INTO {leaf} VALUES(42)", TestToken);
        using var restarted = new ExpiryWorker(fixture.DataSource, options, clock, null);
        Assert.Equal(0, await restarted.SweepAsync(TestToken));
        Assert.Equal(1, await CountAsync($"{leaf} WHERE id=42"));
        Assert.Equal(1, await CountAsync($"public.__sa_partition_retirements WHERE id='{leaf}'"));
    }

    [Theory]
    [InlineData(FilePartitionPeriod.None, FilePartitionPeriod.Day)]
    [InlineData(FilePartitionPeriod.Month, FilePartitionPeriod.None)]
    public async Task PlainAndPartitionedTablesKeepIndependentCleanup(FilePartitionPeriod data, FilePartitionPeriod meta)
    {
        var clock = new Clock();
        var table = data == FilePartitionPeriod.None ? "plain_data" : "plain_meta";
        var options = Options(table) with { DataPartition = data, MetadataPartition = meta };
        var storage = new PostgresFileStorage(fixture.DataSource, options, clock);
        await PutAsync(storage, "expired");
        await PutAsync(storage, "permanent", true);
        clock.Now = clock.Now.AddMonths(2);
        using var worker = new ExpiryWorker(fixture.DataSource, options, clock, null);
        await worker.SweepAsync(TestToken);
        foreach (var suffix in new[] { "_data", "_meta", "_index" })
            Assert.Equal(1, await CountAsync(table + suffix));
    }
}
