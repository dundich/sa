using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Sa.Data.PostgreSql.Fixture;
using Sa.Partitional.PostgreSql;
using Sa.Partitional.PostgreSql.Repositories;

namespace Sa.Partitional.PostgreSqlTests.Cleaning;

/// <summary>
/// Cleanup after the archive has already run: a window that is written to again (the leaf is
/// re-created in the live schema), and a partition that was dropped outside the library while its
/// metadata row stayed behind.
/// </summary>
public class PartCleanupRepairTests(PartCleanupRepairTests.Fixture fixture)
    : IClassFixture<PartCleanupRepairTests.Fixture>
{
    private const string ArchiveSchema = "archive_repair";

    /// <summary>
    /// 50 characters: with it the one-level parent name <c>repair_prune_long__{tenant}</c> is 69 bytes,
    /// over the identifier limit, so <c>WithLongPartitionName</c> renames the parent too.
    /// </summary>
    private static readonly string LongTenant = new('t', 50);

    public class Fixture : PgDataSourceFixture<IPartRepository>
    {
        public Fixture()
        {
            Services.AddSaPartitional((_, builder) =>
            {
                builder.AddSchema(schema =>
                {
                    schema.AddTable("repair_live", "id INT NOT NULL")
                        .PartitionByRange("created_at", PgPartBy.Day).ArchiveAfter(TimeSpan.Zero).ToSchema(ArchiveSchema).WithDefaultPartition();

                    schema.AddTable("repair_ghost", "id INT NOT NULL")
                        .PartitionByRange("created_at", PgPartBy.Day).ArchiveAfter(TimeSpan.Zero).ToSchema(ArchiveSchema);

                    schema.AddTable("repair_rename", "id INT NOT NULL")
                        .PartitionByRange("created_at", PgPartBy.Day).ArchiveAfter(TimeSpan.Zero).ToSchema(ArchiveSchema);

                    schema.AddTable("auto_prune", "id int", "tenant int")
                        .PartitionByList("tenant").ThenByRange("ts", PgPartBy.Day)
                        .DropAfter(TimeSpan.Zero).WithBranches([1]);

                    schema.AddTable("repair_prune", "id INT NOT NULL", "tenant TEXT NOT NULL")
                        .PartitionByList("tenant").ThenByRange("created_at", PgPartBy.Day).ArchiveAfter(TimeSpan.Zero).ToSchema(ArchiveSchema)
                        .WithBranches(["kept"]);

                    // A declared one-level branch whose *parent* name is over 63 bytes, so the
                    // callback renames the parent as well (root 17 + sep 2 + tenant 50 > 63).
                    schema.AddTable("repair_prune_long", "id INT NOT NULL", "tenant TEXT NOT NULL")
                        .PartitionByList("tenant").ThenByRange("created_at", PgPartBy.Day).ArchiveAfter(TimeSpan.Zero).ToSchema(ArchiveSchema)
                        .WithBranches([LongTenant])
                        .WithLongPartitionName(ctx => ctx.RangeSuffix is null
                            ? $"{ctx.RootTableName}__h$parent"
                            : $"{ctx.RootTableName}__h$leaf");
                });
            })
            .AddDataSource(configure => configure.Options(ob => ob.Configure(o => o.ConnectionString = this.ConnectionString)))
            .AddPartCleanupSchedule();
        }
    }

    /// <summary>A day in the past, so the cleanup window always covers it.</summary>
    private static readonly DateTimeOffset Day = new(DateTime.UtcNow.Date.AddDays(-2), TimeSpan.Zero);

    private static string Suffix => PgPartBy.Day.Fmt(Day);

    private IPartRepository Rep => fixture.Sub;

    private IPartitionManager Manager => fixture.ServiceProvider.GetRequiredService<IPartitionManager>();

    private CancellationToken Ct => TestContext.Current.CancellationToken;

    private Task<long> Count(string qualified)
        => fixture.DataSource.ExecuteScalarTypedAsync<long>($"SELECT count(*) FROM {qualified};", cancellationToken: Ct);

    private Task<long> ScalarLong(string sql)
        => fixture.DataSource.ExecuteScalarTypedAsync<long>(sql, cancellationToken: Ct);

    private Task<bool> Exists(string qualified)
        => fixture.DataSource.ExecuteScalarTypedAsync<bool>(
            "SELECT to_regclass(@name) IS NOT NULL;",
            [new NpgsqlParameter<string>("name", qualified)], Ct);

    private Task<bool> Attached(string qualified)
        => fixture.DataSource.ExecuteScalarTypedAsync<bool>(
            "SELECT EXISTS (SELECT 1 FROM pg_inherits WHERE inhrelid = to_regclass(@t));",
            [new NpgsqlParameter<string>("t", qualified)], Ct);

    [Fact]
    public async Task ReCreatedPartition_IsVisibleAgain_AfterItWasArchived()
    {
        await Rep.MigrateAsync([Day], Ct);

        Assert.Equal(1, await Rep.ArchivePartsToDateAsync("repair_live", DateTimeOffset.UtcNow.AddDays(30), ArchiveSchema, Ct));
        Assert.True(await Exists($"\"{ArchiveSchema}\".\"repair_live__{Suffix}\""));

        // The archived window is written to again: the leaf is re-created in the live schema. The
        // cache row must follow (`archived` back to FALSE), otherwise it stays invisible to
        // EnsureParts and to every later cleanup pass.
        await Rep.MigrateAsync([Day], Ct);

        Assert.True(await Exists($"public.\"repair_live__{Suffix}\""));
        Assert.Single(await Rep.GetPartsFromDateAsync("repair_live", Day.AddDays(-1), Ct));

        // The archived copy still holds the same name, so archiving the re-created leaf would fail
        // with duplicate_table *after* the detach. The pass leaves it attached instead.
        Assert.Equal(0, await Rep.ArchivePartsToDateAsync("repair_live", DateTimeOffset.UtcNow.AddDays(30), ArchiveSchema, Ct));
        Assert.True(await Exists($"public.\"repair_live__{Suffix}\""));
        Assert.True(await Attached($"public.\"repair_live__{Suffix}\""));
    }

    [Fact]
    public async Task GhostCacheRow_IsRemoved_WhenThePartitionIsGoneEverywhere()
    {
        await Rep.MigrateAsync([Day], Ct);

        // Someone drops the partition by hand; the cache row stays behind.
        await fixture.DataSource.ExecuteNonQueryAsync($"DROP TABLE public.\"repair_ghost__{Suffix}\";", Ct);

        await Rep.ArchivePartsToDateAsync("repair_ghost", DateTimeOffset.UtcNow.AddDays(30), ArchiveSchema, Ct);

        // The stale row is gone, so the next pass does not warn about the same ghost partition again.
        Assert.Equal(0, await Count("pg_partition_tree('public.repair_ghost') WHERE isleaf AND relid::text NOT LIKE '%def$'"));
    }

    [Fact]
    public async Task Collision_RenameExisting_ArchivesTheNewCopyUnderTheCanonicalName()
    {
        DateTimeOffset cutoff = DateTimeOffset.UtcNow.AddDays(30);

        await Rep.MigrateAsync([Day], Ct);
        await fixture.DataSource.ExecuteNonQueryAsync(
            $"INSERT INTO public.repair_rename (id, created_at) VALUES (1, {Day.ToUnixTimeSeconds()});", Ct);

        Assert.Equal(1, await Rep.ArchivePartsToDateAsync(
            "repair_rename", cutoff, ArchiveSchema, ArchiveCollisionMode.RenameExisting, Ct));

        // The window is written to again and expires a second time.
        await Rep.MigrateAsync([Day], Ct);
        await fixture.DataSource.ExecuteNonQueryAsync(
            $"INSERT INTO public.repair_rename (id, created_at) VALUES (2, {Day.ToUnixTimeSeconds()});", Ct);

        Assert.True(await Exists($"public.\"repair_rename__{Suffix}\""));
        Assert.Single(await Rep.GetPartsFromDateAsync("repair_rename", Day.AddDays(-1), Ct));

        Assert.Equal(1, await Rep.ArchivePartsToDateAsync(
            "repair_rename", cutoff, ArchiveSchema, ArchiveCollisionMode.RenameExisting, Ct));

        string canonical = $"\"{ArchiveSchema}\".\"repair_rename__{Suffix}\"";
        string previous = $"\"{ArchiveSchema}\".\"repair_rename__{Suffix}__prev$1\"";

        // The canonical name now holds the new data; the older copy was preserved under a derived name.
        Assert.Equal(2, await ScalarLong($"SELECT id FROM {canonical};"));
        Assert.Equal(1, await ScalarLong($"SELECT id FROM {previous};"));
    }

    [Fact]
    public async Task CleanupPrunesOnlyWhenEnabledAndPreservesDeclaredTenants()
    {
        var settings = fixture.ServiceProvider.GetRequiredService<PartitionCleanupSettings>();
        Assert.False(settings.PruneEmptyListParts);
        await Manager.EnsureRangeAsync("auto_prune", Day, [1], Ct);
        await Manager.EnsureRangeAsync("auto_prune", Day, [2], Ct);
        await Manager.CleanAsync("auto_prune", Ct);
        Assert.True(await Exists("public.auto_prune__2"));

        settings.PruneEmptyListParts = true;
        try
        {
            await Manager.EnsureRangeAsync("auto_prune", Day, [3], Ct);
            await Manager.EnsureRangeAsync("auto_prune", DateTimeOffset.UtcNow.AddDays(1), [4], Ct);
            await fixture.DataSource.ExecuteNonQueryAsync($"INSERT INTO auto_prune VALUES (1,3,{Day.ToUnixTimeSeconds()})", Ct);
            await Manager.PlanCleanupAsync("auto_prune", Ct).ToListAsync(Ct);
            Assert.True(await Exists("public.auto_prune__2"));
            await using var connection = await fixture.DataSource.OpenDbConnectionAsync(Ct);
            await using var tx = await connection.BeginTransactionAsync(Ct);
            await using var cmd = new NpgsqlCommand("LOCK TABLE public.auto_prune__2 IN ACCESS SHARE MODE", connection, tx);
            await cmd.ExecuteNonQueryAsync(Ct);
            settings.MaxPartitionsPerRun = 2;
            Assert.Equal(2, (await Manager.CleanAsync("auto_prune", Ct)).Dropped);
            Assert.True(await Exists("public.auto_prune__2"));
            await tx.RollbackAsync(Ct);
            Assert.Equal(1, (await Manager.CleanAsync("auto_prune", Ct)).Dropped);
            Assert.True(await Exists("public.auto_prune__1"));
            Assert.True(await Exists("public.auto_prune__4"));
            Assert.False(await Exists("public.auto_prune__2"));
            Assert.False(await Exists("public.auto_prune__3"));
        }
        finally
        {
            settings.MaxPartitionsPerRun = null;
            settings.PruneEmptyListParts = false;
        }
    }

    [Fact]
    public async Task PruneEmptyListParts_DropsEmptyUndeclaredBranches_Only()
    {
        await Rep.MigrateAsync([Day], Ct);                                  // creates the declared "kept" branch
        await Manager.EnsureRangeAsync("repair_prune", Day, ["transient"], Ct);
        await Manager.EnsureRangeAsync("repair_prune", Day, ["busy"], Ct);

        await fixture.DataSource.ExecuteNonQueryAsync(
            $"INSERT INTO public.repair_prune (id, tenant, created_at) VALUES (3, 'busy', {Day.ToUnixTimeSeconds()});", Ct);

        Assert.True(await Exists("public.\"repair_prune__kept\""));
        Assert.True(await Exists("public.\"repair_prune__transient\""));
        Assert.True(await Exists("public.\"repair_prune__busy\""));

        int pruned = await Rep.PruneEmptyListPartsAsync("repair_prune", Ct);

        // "transient" is empty and not declared; "kept" is declared (migration would recreate it);
        // "busy" holds a row.
        Assert.Equal(1, pruned);
        Assert.DoesNotContain(await Rep.GetPartsFromDateAsync("repair_prune", Day, Ct),
            part => part.Id.Contains("transient", StringComparison.Ordinal));
        Assert.True(await Exists("public.\"repair_prune__kept\""));
        Assert.False(await Exists("public.\"repair_prune__transient\""));
        await Manager.EnsureRangeAsync("repair_prune", Day, ["transient"], Ct);
        await fixture.DataSource.ExecuteNonQueryAsync(
            $"INSERT INTO public.repair_prune (id, tenant, created_at) VALUES (4, 'transient', {Day.ToUnixTimeSeconds()});", Ct);
        Assert.True(await Exists("public.\"repair_prune__busy\""));
    }

    [Fact]
    public async Task PruneEmptyListParts_WaitsForTheRepositoryDdlGate()
    {
        await Rep.MigrateAsync([Day], Ct);
        await Manager.EnsureRangeAsync("repair_prune", Day, ["gated"], Ct);

        var gate = Assert.IsAssignableFrom<SemaphoreSlim>(typeof(PartRepository)
            .GetField("_migrationSemaphore", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)
            ?.GetValue(Rep));

        await gate.WaitAsync(Ct);
        bool held = true;
        try
        {
            Task<int> pruning = Rep.PruneEmptyListPartsAsync("repair_prune", Ct);

            await Task.Delay(250, Ct);
            Assert.False(
                pruning.IsCompleted,
                "Prune ran its DDL without taking the repository's migration gate.");

            held = false;
            gate.Release();
            Assert.Equal(1, await pruning);
        }
        finally
        {
            if (held) gate.Release();
        }
    }

    [Fact]
    public async Task PruneEmptyListParts_DoesNotDropABranchThatReceivesARowDuringTheCheck()
    {
        await Rep.MigrateAsync([Day], Ct);
        await Manager.EnsureRangeAsync("repair_prune", Day, ["racing"], Ct);

        // Hold an uncommitted row in the branch. The emptiness check cannot see it, so a check and a
        // DROP in separate units of work would drop the table - and with it the row - as soon as this
        // transaction commits. The lock taken by the prune makes it wait here instead.
        await using NpgsqlConnection connection = await fixture.DataSource.OpenDbConnectionAsync(Ct);
        await using NpgsqlTransaction tx = await connection.BeginTransactionAsync(Ct);

        await using (NpgsqlCommand insert = connection.CreateCommand())
        {
            insert.Transaction = tx;
            insert.CommandText =
                $"INSERT INTO public.repair_prune (id, tenant, created_at) VALUES (7, 'racing', {Day.ToUnixTimeSeconds()});";
            await insert.ExecuteNonQueryAsync(Ct);
        }

        Task<int> pruning = Rep.PruneEmptyListPartsAsync("repair_prune", Ct);

        // Wait until the prune is actually blocked on the partition lock, so the commit below lands
        // after its emptiness check would have run in the racy implementation.
        for (int attempt = 0; attempt < 100; attempt++)
        {
            long waiting = await ScalarLong(
                "SELECT count(*) FROM pg_stat_activity WHERE datname = current_database() AND wait_event_type = 'Lock';");
            if (waiting > 0) break;
            if (attempt == 99) Assert.Fail("The prune never waited on the partition lock.");
            await Task.Delay(50, Ct);
        }

        await tx.CommitAsync(Ct);

        Assert.Equal(0, await pruning);
        Assert.True(await Exists("public.\"repair_prune__racing\""));
        Assert.Equal(1, await Count("public.\"repair_prune__racing\""));
    }

    [Fact]
    public async Task Archive_IntoTheSourceSchema_IsRejected()
    {
        await Rep.MigrateAsync([Day], Ct);

        await Assert.ThrowsAsync<ArgumentException>(
            () => Rep.ArchivePartsToDateAsync("repair_live", DateTimeOffset.UtcNow.AddDays(30), "public", Ct));

        // Rejected before any DDL: the live partition is still attached and still in the cache.
        Assert.True(await Exists($"public.\"repair_live__{Suffix}\""));
        Assert.True(await Attached($"public.\"repair_live__{Suffix}\""));
        Assert.Single(await Rep.GetPartsFromDateAsync("repair_live", Day.AddDays(-1), Ct));
    }

    [Fact]
    public async Task PruneEmptyListParts_LeavesARenamedDeclaredBranchAlone()
    {
        await Rep.MigrateAsync([Day], Ct);

        Assert.True(await Exists("public.\"repair_prune_long__h$parent\""));

        int pruned = await Rep.PruneEmptyListPartsAsync("repair_prune_long", Ct);

        // The renamed parent cannot be parsed back into a value, so the value comparison does not
        // recognize it. It used to be treated as an unknown (undeclared) branch and dropped once its
        // subtree was empty - and re-created on the next migration tick, on every cleanup tick.
        Assert.Equal(0, pruned);
        Assert.True(await Exists("public.\"repair_prune_long__h$parent\""));
    }
}
