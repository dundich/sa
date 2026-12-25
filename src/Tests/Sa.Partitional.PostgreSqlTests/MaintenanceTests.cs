using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Sa.Data.PostgreSql.Fixture;
using Sa.Partitional.PostgreSql;
using Sa.Partitional.PostgreSql.Configuration.Builder;
using System.Diagnostics.Metrics;

namespace Sa.Partitional.PostgreSqlTests;

public sealed class MaintenanceTests(MaintenanceTests.Fixture fixture) : IClassFixture<MaintenanceTests.Fixture>
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private static readonly DateTimeOffset Now = new(2026, 12, 31, 23, 45, 0, TimeSpan.Zero);

    private sealed class Clock : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class Guard : IPartitionCleanupGuard
    {
        internal bool Deny { get; set; }
        internal TaskCompletionSource? Hold { get; set; }
        internal TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public async ValueTask<PartitionCleanupDecision> EvaluateAsync(PartitionCleanupContext context, CancellationToken cancellationToken)
        {
            if (context.Partition.RootTableName == "public.guarded" && !context.IsPlan)
            {
                Entered.TrySetResult();
                if (Hold != null) await Hold.Task.WaitAsync(cancellationToken);
                return new(!Deny, "rechecked");
            }
            return new(true, "ok");
        }
    }

    public sealed class Fixture : PgDataSourceFixture<IPartitionManager>
    {
        public Fixture()
        {
            Services.AddSingleton<TimeProvider>(new Clock());
            Services.AddSingleton<IPartitionCleanupGuard>(new Guard());
            Services.AddSaPartitional((_, builder) =>
            {
                builder.AddSchema("public", schema =>
                {
                    schema.AddTable("registry_a", "id int").PartitionByDay("ts").DropAfter(TimeSpan.Zero);
                    schema.AddTable("registry_b", "id int").PartitionByDay("ts").DropAfter(TimeSpan.Zero);
                    schema.AddTable("active", "id int", "tenant int").PartitionByList("tenant")
                        .ThenByRange("ts", PgPartBy.Month).PreCreate(2).ForActiveBranches(branch => (long)branch.Span[0] == 42)
                        .WithAutovacuum(0.1m, 0.02m).WithBranches([42], [100]);
                    schema.AddTable("daily", "id int").PartitionByDay("ts").PreCreate(7);
                    schema.AddTable("monthly", "id int", "tenant int").PartitionByList("tenant")
                        .ThenByRange("ts", PgPartBy.Month).PreCreate(2).WithBranches([42], [100]);
                    schema.AddTable("forever", "id int").PartitionByYear("ts").PreCreate(0);
                    schema.AddTable("swapped", "id int").PartitionByDay("ts").DropAfter(TimeSpan.Zero);
                    schema.AddTable("guarded", "id int").PartitionByDay("ts").DropAfter(TimeSpan.Zero);
                    schema.AddTable("purge", "id int").PartitionByDay("ts").DropAfter(TimeSpan.FromDays(3));
                    schema.AddTable("history", "id int").PartitionByDay("ts").ArchiveAfter(TimeSpan.FromDays(3)).ToSchema("cold");
                    schema.AddTable("same", "id int").PartitionByDay("ts");
                });
                builder.AddSchema("other", schema => schema.AddTable("same", "id int").PartitionByDay("ts").PreCreate(0));
            }).AddDataSource(b => b.Options(o => o.Configure(x => x.ConnectionString = ConnectionString)));
        }
    }

    [Fact]
    public async Task RegistryIsSharedRebuildableAndDoesNotAuthorizeEarlierRetirement()
    {
        var day = Now.AddDays(-20);
        var manager = fixture.Sub;
        await Task.WhenAll(manager.EnsureRangeAsync("registry_a", day, Ct), manager.EnsureRangeAsync("registry_b", day, Ct));
        await using var db = await fixture.DataSource.OpenDbConnectionAsync(Ct);
        await using var cmd = new NpgsqlCommand(null, db);
        async Task<long> Count()
        {
            cmd.CommandText = "SELECT count(*) FROM public.__sa_partitions WHERE root IN ('public.registry_a','public.registry_b') AND from_date IS NOT NULL AND from_date<@today";
            return (long)TestValue.Required((await cmd.ExecuteScalarAsync(Ct)));
        }
        cmd.Parameters.AddWithValue("today", PgPartBy.Day.GetRange(Now).Start.ToUnixTimeSeconds());
        try
        {
            Assert.Equal(2, await Count());
            cmd.CommandText = "DELETE FROM public.__sa_partitions WHERE root='public.registry_a'";
            await cmd.ExecuteNonQueryAsync(Ct);
            Assert.Equal(1, await Count());
            await manager.MigrateAsync("registry_a", Ct);
            Assert.Equal(2, await Count());
            cmd.CommandText = "UPDATE public.__sa_partitions SET to_date=1 WHERE root='public.registry_a' AND from_date>=@today";
            Assert.True(await cmd.ExecuteNonQueryAsync(Ct) > 0);
            Assert.Equal(1, (await manager.CleanAsync("registry_a", Ct)).Dropped);
            Assert.Equal(1, await Count());
            Assert.Single(await manager.PlanCleanupAsync("registry_b", Ct).ToListAsync(Ct));
        }
        finally
        {
            await manager.CleanAsync("registry_b", Ct);
        }
    }

    [Fact]
    public async Task ColdEnsureRejectsManualRecreationEvenWithCopiedComment()
    {
        var day = Now.AddDays(-55);
        var manager = fixture.Sub;
        await manager.EnsureRangeAsync("swapped", day, Ct);
        var leaf = (await manager.PlanCleanupAsync("swapped", Ct).SingleAsync(Ct)).Partition;
        await using var db = await fixture.DataSource.OpenDbConnectionAsync(Ct);
        await using var cmd = new NpgsqlCommand($"SELECT obj_description('{leaf}'::regclass,'pg_class')", db);
        string stamp = (string)TestValue.Required((await cmd.ExecuteScalarAsync(Ct)));
        var range = PgPartBy.Day.GetRange(day);
        cmd.CommandText = $"""
            DROP TABLE {leaf};
            CREATE TABLE {leaf} PARTITION OF public.swapped
              FOR VALUES FROM ({range.Start.ToUnixTimeSeconds()}) TO ({range.End.ToUnixTimeSeconds()});
            COMMENT ON TABLE {leaf} IS '{stamp}'
            """;
        await cmd.ExecuteNonQueryAsync(Ct);
        var cache = fixture.ServiceProvider.GetRequiredService<Sa.Partitional.PostgreSql.Cache.IPartCache>();
        await cache.RemoveCacheAsync();
        try
        {
            await Assert.ThrowsAsync<PostgresException>(() => manager.EnsureRangeAsync("swapped", day, Ct));
            Assert.Empty(await manager.PlanCleanupAsync("swapped", Ct).ToListAsync(Ct));
            Assert.Equal(0, (await manager.CleanAsync("swapped", Ct)).Dropped);
        }
        finally
        {
            cmd.CommandText = $"DROP TABLE {leaf}";
            await cmd.ExecuteNonQueryAsync(Ct);
        }
    }

    [Fact]
    public async Task ReplacementCannotInheritPermissionToDrop()
    {
        var day = Now.AddDays(-40);
        var manager = fixture.Sub;
        await manager.EnsureRangeAsync("swapped", day, Ct);
        var leaf = (await manager.PlanCleanupAsync("swapped", Ct).SingleAsync(Ct)).Partition;
        await using var db = await fixture.DataSource.OpenDbConnectionAsync(Ct);
        async Task Execute(string sql)
        {
            await using var cmd = new NpgsqlCommand(sql, db);
            await cmd.ExecuteNonQueryAsync(Ct);
        }
        try
        {
            await Execute($"""
                ALTER TABLE public.swapped DETACH PARTITION {leaf};
                ALTER TABLE {leaf} RENAME TO original;
                CREATE TABLE {leaf} PARTITION OF public.swapped FOR VALUES FROM (0) TO (100);
                INSERT INTO {leaf} (id,ts) VALUES(1,1)
                """);
            Assert.Equal(0, (await manager.CleanAsync("swapped", Ct)).Dropped);
            var repository = fixture.ServiceProvider.GetRequiredService<IPartRepository>();
            Assert.Equal(0, await repository.DropPartsToDateAsync("swapped", Now, Ct));
            await Execute($"""
                DROP TABLE {leaf};
                ALTER TABLE public.original RENAME TO "swapped__{PgPartBy.Day.Fmt(day)}";
                ALTER TABLE public.swapped ATTACH PARTITION {leaf} FOR VALUES FROM (0) TO (100)
                """);
            Assert.Empty(await manager.PlanCleanupAsync("swapped", Ct).ToListAsync(Ct));
            Assert.Equal(0, (await manager.CleanAsync("swapped", Ct)).Dropped);
        }
        finally
        {
            await Execute($"DROP TABLE IF EXISTS {leaf};");
        }
    }

    [Fact]
    public async Task IsolatedWindowsUseActualPeriods()
    {
        var manager = fixture.Sub;
        long created = 0;
        var scope = new AsyncLocal<bool> { Value = true };
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, meter) =>
        {
            if (instrument.Meter.Name == PartitionTelemetry.MeterName && instrument.Name == "partition.created")
                meter.EnableMeasurementEvents(instrument);
        };
        listener.SetMeasurementEventCallback<long>((_, n, _, _) =>
        {
            if (scope.Value) Interlocked.Add(ref created, n);
        });
        listener.Start();
        Assert.Equal(4, (await manager.MigrateAsync("active", Ct)).ExecutedBatches);
        Assert.Equal(4, created);
        await manager.MigrateAsync("active", Ct);
        Assert.Equal(4, created);
        Assert.Equal(TimeSpan.FromMinutes(15), (await manager.GetStatisticsAsync("active", Ct)).Coverage);
        Assert.Equal(8, (await manager.MigrateAsync("daily", Ct)).ExecutedBatches);
        Assert.Equal(6, (await manager.MigrateAsync("monthly", Ct)).ExecutedBatches);
        Assert.Equal(1, (await manager.MigrateAsync("other.same", Ct)).ExecutedBatches);
        Assert.Equal(1, (await manager.MigrateAsync("forever", Ct)).ExecutedBatches);
        Assert.Equal(0, (await manager.GetStatisticsAsync("public.same", Ct)).PartitionCount);
        Assert.Equal(6, (await manager.GetStatisticsAsync("monthly", Ct)).PartitionCount);
        await Assert.ThrowsAsync<KeyNotFoundException>(async () => await manager.MigrateAsync("unknown", Ct));
        await Assert.ThrowsAsync<InvalidOperationException>(async () => await manager.CleanAsync("same", Ct));
        await Assert.ThrowsAsync<InvalidOperationException>(() => manager.EnsureListAsync("monthly", [42], Ct));
        await manager.EnsureRangeAsync("forever", Now.AddYears(-10), Ct);
        Assert.Equal(0, (await manager.CleanAsync("forever", Ct)).Dropped);
        Assert.Equal(2, (await manager.GetStatisticsAsync("forever", Ct)).PartitionCount);
        Assert.Throws<ArgumentOutOfRangeException>(() => new TableBuilder("public", "t").PartitionByDay("ts").PreCreate(-1));
    }

    [Fact]
    public async Task PlanAndExecutionRecheckAndSerialize()
    {
        var manager = fixture.Sub;
        var guard = (Guard)fixture.ServiceProvider.GetRequiredService<IPartitionCleanupGuard>();
        await manager.EnsureRangeAsync("guarded", Now.AddDays(-10), Ct);
        var planned = await manager.PlanCleanupAsync("guarded", Ct).FirstAsync(Ct);
        Assert.Equal(PartitionCleanupAction.Drop, planned.Action);
        Assert.False(guard.Entered.Task.IsCompleted);
        guard.Deny = true;
        Assert.Equal(1, (await manager.CleanAsync("guarded", Ct)).Blocked);
        Assert.Equal(1, (await manager.GetStatisticsAsync("guarded", Ct)).PartitionCount);
        guard.Deny = false;
        guard.Hold = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var first = manager.CleanAsync("guarded", Ct);
        try
        {
            Assert.True((await manager.CleanAsync(Ct)).LimitReached);
        }
        finally
        {
            guard.Hold.SetResult();
        }
        Assert.Equal(1, (await first).Dropped);
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await manager.PlanCleanupAsync(cts.Token).ToListAsync(Ct));
    }

    [Fact]
    public async Task SharedBudgetsAndPermanentData()
    {
        var manager = fixture.Sub;
        var settings = fixture.ServiceProvider.GetRequiredService<PartitionCleanupSettings>();
        try
        {
            await manager.EnsureRangeAsync("forever", Now.AddYears(-10), Ct);
            await manager.EnsureRangeAsync("purge", Now.AddDays(-10), Ct);
            await manager.EnsureRangeAsync("history", Now.AddDays(-10), Ct);
            var plan = await manager.PlanCleanupAsync(Ct).ToListAsync(Ct);
            Assert.Equal(2, plan.Count);
            long bytes = TestValue.Required(plan[0].Bytes);
            Assert.True(bytes > 0);
            Assert.Null(settings.MaxRunDuration);
            Assert.Null(settings.MaxPartitionsPerRun);
            Assert.Null(settings.MaxBytesPerRun);
            settings.MaxRunDuration = TimeSpan.Zero;
            Assert.Throws<System.ComponentModel.DataAnnotations.ValidationException>(settings.Validate);
            settings.MaxRunDuration = TimeSpan.FromTicks(1);
            Assert.True((await manager.CleanAsync(Ct)).LimitReached);
            settings.MaxRunDuration = null;
            settings.MaxBytesPerRun = bytes - 1;
            var none = await manager.CleanAsync("purge", Ct);
            Assert.True(none.LimitReached);
            Assert.Equal(1, none.Skipped);
            settings.MaxBytesPerRun = bytes;
            settings.MaxPartitionsPerRun = 1;
            var one = await manager.CleanAsync(Ct);
            Assert.True(one.LimitReached);
            Assert.Equal(1, one.Dropped);
            Assert.Equal(bytes, one.FreedBytes);
            var archived = await manager.CleanAsync("history", Ct);
            Assert.Equal(1, archived.Archived);
            Assert.Equal(0, archived.FreedBytes);
            Assert.True((await manager.GetStatisticsAsync("forever", Ct)).PartitionCount > 0);
        }
        finally
        {
            settings.MaxPartitionsPerRun = null;
            settings.MaxBytesPerRun = null;
            settings.MaxRunDuration = null;
        }
    }
}
