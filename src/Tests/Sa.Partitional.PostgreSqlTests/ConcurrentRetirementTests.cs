using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Sa.Data.PostgreSql.Fixture;
using Sa.Partitional.PostgreSql;
using Sa.Partitional.PostgreSql.Configuration.Builder;

namespace Sa.Partitional.PostgreSqlTests;

public sealed class ConcurrentRetirementTests(ConcurrentRetirementTests.Fixture fixture)
    : IClassFixture<ConcurrentRetirementTests.Fixture>
{
    private static CancellationToken TestToken => TestContext.Current.CancellationToken;
    private static readonly DateTimeOffset Day = DateTimeOffset.UnixEpoch;
    private IPartitionManager Manager => fixture.Sub;
    private PartitionCleanupSettings Settings => fixture.ServiceProvider.GetRequiredService<PartitionCleanupSettings>();

    private sealed class Deny : IPartitionCleanupGuard
    {
        public ValueTask<PartitionCleanupDecision> EvaluateAsync(PartitionCleanupContext context, CancellationToken cancellationToken)
            => ValueTask.FromResult(new PartitionCleanupDecision(false, "protected"));
    }

    public sealed class Fixture : PgDataSourceFixture<IPartitionManager>
    {
        public Fixture()
        {
            Services.AddSaPartitional((_, builder) => builder.AddSchema("public", schema =>
            {
                foreach (string name in new[] { "pending", "delay", "changed", "normal", "other", "external", "serial" })
                    schema.AddTable(name, "id int").PartitionByDay("ts").DropAfter(TimeSpan.Zero);
                schema.AddTable("protected_leaf", "id int").PartitionByDay("ts").DropAfter(TimeSpan.Zero).GuardWith(new Deny());
                schema.AddTable("history", "id int").PartitionByDay("ts").ArchiveAfter(TimeSpan.Zero).ToSchema("cold");
                schema.AddTable("branches", "id int", "tenant int").PartitionByList("tenant")
                    .ThenByRange("ts", PgPartBy.Day).DropAfter(TimeSpan.Zero);
                schema.AddTable("buckets", "id int").PartitionByDay("ts").DropAfter(TimeSpan.Zero).ThenByHash(2, "id");
                schema.AddTable("fallback", "id int").PartitionByDay("ts").DropAfter(TimeSpan.Zero).WithDefaultPartition();
            })).WithCleanup(c =>
            {
                c.RetirementStrategy = PartitionRetirementStrategy.DetachConcurrently;
                c.DropDelay = TimeSpan.Zero;
            }).AddDataSource(b => b.Options(o => o.Configure(x => x.ConnectionString = ConnectionString)));
        }
    }

    private async Task<string> CreateAsync(string table)
    {
        await Manager.EnsureRangeAsync(table, Day, TestToken);
        var item = await Manager.PlanCleanupAsync(table, TestToken).SingleAsync(TestToken);
        Assert.Equal(PartitionCleanupAction.Drop, item.Action);
        return item.Partition;
    }

    [Theory]
    [InlineData("normal")]
    [InlineData("buckets")]
    public async Task DropsOnlyEligibleRangesAndHonorsBudgets(string table)
    {
        await Manager.EnsureRangeAsync(table, Day, TestToken);
        await Manager.EnsureRangeAsync(table, Day.AddDays(1), TestToken);
        Settings.MaxPartitionsPerRun = 1;
        try
        {
            Assert.Equal(1, (await Manager.CleanAsync(table, TestToken)).Dropped);
            Assert.Single(await Manager.PlanCleanupAsync(table, TestToken).ToListAsync(TestToken));
            Assert.Equal(1, (await Manager.CleanAsync(table, TestToken)).Dropped);
            Assert.Equal(0, (await Manager.CleanAsync(table, TestToken)).Dropped);
        }
        finally
        {
            Settings.MaxPartitionsPerRun = null;
        }
    }

    [Fact]
    public async Task GuardAndArchiveRemainTransactional()
    {
        await Manager.EnsureRangeAsync("protected_leaf", Day, TestToken);
        await Manager.EnsureRangeAsync("history", Day, TestToken);
        Assert.Equal(1, (await Manager.CleanAsync("protected_leaf", TestToken)).Blocked);
        Assert.Equal("protected", (await Manager.PlanCleanupAsync("protected_leaf", TestToken).SingleAsync(TestToken)).Reason);
        Assert.Equal(1, (await Manager.CleanAsync("history", TestToken)).Archived);
    }

    [Fact]
    public async Task DetachedRangeProtectsItsListParentUntilDrop()
    {
        await Manager.EnsureRangeAsync("branches", Day, [18], TestToken);
        var leaf = (await Manager.PlanCleanupAsync("branches", TestToken).SingleAsync(TestToken)).Partition;
        var repository = fixture.ServiceProvider.GetRequiredService<IPartRepository>();
        Settings.DropDelay = TimeSpan.FromSeconds(1);
        try
        {
            await CancelAtAsync("branches", $"""
                SELECT EXISTS(SELECT FROM public.__sa_partition_retirements
                    WHERE id='{leaf}' AND drop_after IS NOT NULL)
                """);
            Assert.Equal(0, await repository.PruneEmptyListPartsAsync("public.branches", TestToken));
            Assert.Equal(1, (await Manager.CleanAsync("branches", TestToken)).Dropped);
            Assert.Equal(1, await repository.PruneEmptyListPartsAsync("public.branches", TestToken));
        }
        finally
        {
            Settings.DropDelay = TimeSpan.Zero;
        }
    }

    [Fact]
    public async Task DefaultIsBlockedWithoutFallingBackToExclusiveDrop()
    {
        await Manager.EnsureRangeAsync("fallback", Day, TestToken);
        Assert.Equal(1, (await Manager.CleanAsync("fallback", TestToken)).Blocked);
    }

    [Fact]
    public async Task DoesNotClaimExternallyDetachedTable()
    {
        string leaf = await CreateAsync("external");
        await using var db = await fixture.DataSource.OpenDbConnectionAsync(TestToken);
        await using var cmd = new NpgsqlCommand($"ALTER TABLE public.external DETACH PARTITION {leaf}", db);
        await cmd.ExecuteNonQueryAsync(TestToken);
        Assert.Equal(1, (await Manager.CleanAsync("external", TestToken)).Blocked);
        cmd.CommandText = $"SELECT to_regclass('{leaf}') IS NOT NULL";
        Assert.Equal(true, await cmd.ExecuteScalarAsync(TestToken));
    }

    [Fact]
    public async Task CancelWhileWaitingForReaderThenFinalize()
    {
        string leaf = await CreateAsync("pending");
        await using var db = await fixture.DataSource.OpenDbConnectionAsync(TestToken);
        await using var cmd = new NpgsqlCommand("BEGIN; SELECT * FROM public.pending", db);
        await cmd.ExecuteNonQueryAsync(TestToken);
        await CancelAtAsync("pending", $"SELECT EXISTS(SELECT FROM pg_inherits WHERE inhrelid='{leaf}'::regclass AND inhdetachpending)");
        cmd.CommandText = "COMMIT";
        await cmd.ExecuteNonQueryAsync(TestToken);
        Assert.Equal("pending", (await Manager.PlanCleanupAsync("pending", TestToken).SingleAsync(TestToken)).Reason);
        Assert.Equal(1, (await Manager.CleanAsync("pending", TestToken)).Dropped);
    }

    [Theory]
    [InlineData("delay", false)]
    [InlineData("changed", true)]
    public async Task CancelDuringDelayThenRecheckIdentity(string table, bool replace)
    {
        string leaf = await CreateAsync(table);
        Settings.DropDelay = TimeSpan.FromSeconds(1);
        try
        {
            await CancelAtAsync(table, $"""
                SELECT EXISTS(SELECT FROM public.__sa_partition_retirements
                    WHERE id='{leaf}' AND drop_after IS NOT NULL)
                """);
            // The live registry is a cache. Losing this row must not orphan the detached table.
            await fixture.DataSource.ExecuteNonQueryAsync($"DELETE FROM public.__sa_partitions WHERE id='{leaf}'", TestToken);
            var item = await Manager.PlanCleanupAsync(table, TestToken).SingleAsync(TestToken);
            Assert.Equal("detached", item.Reason);
            await using var db = await fixture.DataSource.OpenDbConnectionAsync(TestToken);
            await using var cmd = new NpgsqlCommand(null, db);
            if (replace)
            {
                cmd.CommandText = $"DROP TABLE {leaf}; CREATE TABLE {leaf}(id int)";
                await cmd.ExecuteNonQueryAsync(TestToken);
                Assert.Equal(1, (await Manager.CleanAsync(table, TestToken)).Blocked);
            }
            else
            {
                Assert.Equal(1, (await Manager.CleanAsync(table, TestToken)).Dropped);
            }
            cmd.CommandText = $"SELECT to_regclass('{leaf}') IS NOT NULL";
            Assert.Equal(replace, await cmd.ExecuteScalarAsync(TestToken));
        }
        finally
        {
            Settings.DropDelay = TimeSpan.Zero;
        }
    }

    [Fact]
    public async Task SecondExecutorCannotRetireAnotherLeafDuringTheDelay()
    {
        string leaf = await CreateAsync("serial");
        await CreateAsync("other");
        var repository = fixture.ServiceProvider.GetRequiredService<IPartRepository>();
        Settings.DropDelay = TimeSpan.FromSeconds(2);
        try
        {
            await CancelAtAsync("serial", $"""
                SELECT EXISTS(SELECT FROM public.__sa_partition_retirements
                    WHERE id='{leaf}' AND drop_after IS NOT NULL)
                """, async () =>
                {
                    Assert.Equal(0, await repository.DropPartsToDateAsync("public.other", Day.AddDays(1), TestToken));
                    Assert.Single(await Manager.PlanCleanupAsync("other", TestToken).ToListAsync(TestToken));
                });
        }
        finally
        {
            Settings.DropDelay = TimeSpan.Zero;
        }
        Assert.Equal(1, (await Manager.CleanAsync("other", TestToken)).Dropped);
        Assert.Equal(1, (await Manager.CleanAsync("serial", TestToken)).Dropped);
    }

    private async Task CancelAtAsync(string table, string condition, Func<Task>? beforeCancel = null)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(12));
        await using var db = await fixture.DataSource.OpenDbConnectionAsync(TestToken);
        await using var cmd = new NpgsqlCommand(condition, db);
        var cleanup = Manager.CleanAsync(table, timeout.Token);
        try
        {
            while (!cleanup.IsCompleted)
            {
                try
                {
                    if (await cmd.ExecuteScalarAsync(timeout.Token) is true) break;
                }
                catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.UndefinedTable)
                {
                    // The journal is created on first use.
                }
                await Task.Delay(10, timeout.Token);
            }
            if (beforeCancel != null) await beforeCancel();
        }
        finally
        {
            await timeout.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cleanup);
        }
    }
}
