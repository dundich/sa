using Microsoft.Extensions.DependencyInjection;
using Sa.Data.PostgreSql.Fixture;
using Sa.Partitional.PostgreSql;

namespace Sa.Partitional.PostgreSqlTests.Cleaning;

public class PartCleanupArchiveTests(PartCleanupArchiveTests.Fixture fixture) : IClassFixture<PartCleanupArchiveTests.Fixture>
{
    public class Fixture : PgDataSourceFixture<IPartitionCleanupService>
    {
        public Fixture()
        {
            Services.AddSaPartitional((_, builder) =>
            {
                builder.AddSchema(schema =>
                {
                    schema.AddTable("cleanup_archive",
                        "id INT NOT NULL",
                        "city TEXT NOT NULL",
                        "tenant_id INT NOT NULL",
                        "payload_id TEXT NOT NULL"
                    )
                    .PartitionByList("tenant_id", "city").ThenByRange("created_at", PgPartBy.Day).ArchiveAfter(TimeSpan.Zero).ToSchema("archive")
                    ;
                });
            })
            .AddDataSource(configure => configure.Options(ob => ob.Configure(o => o.ConnectionString = this.ConnectionString)))
            .AddPartCleanupSchedule()
            ;
        }
    }

    private IPartitionCleanupService Sub => fixture.Sub;

    private IPartRepository GetPartRep() => fixture.ServiceProvider.GetRequiredService<IPartRepository>();

    private async Task<DateTimeOffset> MigrateTest()
    {
        DateTimeOffset date = DateTimeOffset.UtcNow.AddDays(-2);

        await GetPartRep().MigrateAsync([date], table =>
        {
            StrOrNum[][] result = table switch
            {
                "public.cleanup_archive" => [[1, "New York"], [2, "Moscow"]],
                _ => []
            };
            return Task.FromResult(result);
        }, CancellationToken.None);

        await GetPartRep().MigrateAsync([date], CancellationToken.None);

        // ensure cache has parts
        await GetPartRep().GetPartsToDateAsync("cleanup_archive", DateTimeOffset.UtcNow.AddDays(10), CancellationToken.None);

        return date;
    }

    [Fact]
    public async Task ArchivePlanAndStatisticsRespectCollisionModeBeforeChargingTheBudget()
    {
        var ct = TestContext.Current.CancellationToken;
        var manager = fixture.ServiceProvider.GetRequiredService<IPartitionManager>();
        var settings = fixture.ServiceProvider.GetRequiredService<PartitionCleanupSettings>();
        const string table = "cleanup_archive";
        StrOrNum[] branch = [3, "repeat"];
        var day = DateTimeOffset.UnixEpoch;
        await manager.EnsureRangeAsync(table, day, branch, ct);
        Assert.Equal(1, (await manager.CleanAsync(table, ct)).Archived);
        await manager.EnsureRangeAsync(table, day, branch, ct);
        await manager.EnsureRangeAsync(table, day.AddDays(1), branch, ct);
        settings.MaxPartitionsPerRun = 1;
        try
        {
            var plan = await manager.PlanCleanupAsync(table, ct).ToListAsync(ct);
            Assert.Equal(2, plan.Count);
            Assert.Equal(PartitionCleanupAction.Blocked, plan[0].Action);
            Assert.Equal("archive_collision", plan[0].Reason);
            Assert.Equal(PartitionCleanupAction.Archive, plan[1].Action);
            var stats = await manager.GetStatisticsAsync(table, ct);
            Assert.Equal(1, stats.Blocked);
            Assert.Equal(plan[1].Bytes, stats.EligibleBytes);
            var result = await manager.CleanAsync(table, ct);
            Assert.Equal(1, result.Blocked);
            Assert.Equal(1, result.Archived);

            settings.ArchiveCollisionMode = ArchiveCollisionMode.RenameExisting;
            var rename = await manager.PlanCleanupAsync(table, ct).SingleAsync(ct);
            Assert.Equal(PartitionCleanupAction.Archive, rename.Action);
            Assert.Equal(0, (await manager.GetStatisticsAsync(table, ct)).Blocked);
            Assert.False(await fixture.DataSource.ExecuteScalarTypedAsync<bool>(
                "SELECT to_regclass('archive.cleanup_archive__3__repeat__y1970m01d01__prev$1') IS NOT NULL", cancellationToken: ct));
            Assert.Equal(1, (await manager.CleanAsync(table, ct)).Archived);
        }
        finally
        {
            settings.MaxPartitionsPerRun = null;
            settings.ArchiveCollisionMode = ArchiveCollisionMode.Fail;
        }
    }

    [Fact]
    public async Task ArchiveMode_MovesPartsToArchiveSchema_AndMarksArchived()
    {
        DateTimeOffset migrated = await MigrateTest();

        List<PartByRangeInfo> partsBefore = await GetPartRep().GetPartsFromDateAsync("cleanup_archive", DateTimeOffset.UtcNow.AddDays(-100), TestContext.Current.CancellationToken);
        Assert.NotEmpty(partsBefore);
        int totalBefore = partsBefore.Count;

        DateTimeOffset toDate = DateTimeOffset.UtcNow.AddDays(100);

        int archived = (await Sub.CleanAsync(toDate, TestContext.Current.CancellationToken)).Archived;
        Assert.Equal(totalBefore, archived);

        List<PartByRangeInfo> partsAfter = await GetPartsFromDateNow();
        Assert.Empty(partsAfter);

        // The leaf keeps its name and date suffix when it moves into the archive schema.
        string suffix = migrated.ToUniversalTime().ToString("yyyyMMdd");
        string sql = $"SELECT to_regclass('archive.\"cleanup_archive__1__New York__y{suffix[0..4]}m{suffix[4..6]}d{suffix[6..8]}\"') IS NOT NULL";
        object? exists = await fixture.DataSource.ExecuteScalarAsync(sql, CancellationToken.None);
        Assert.True(exists is bool b && b);
    }

    private Task<List<PartByRangeInfo>> GetPartsFromDateNow()
        => GetPartRep().GetPartsFromDateAsync("cleanup_archive", DateTimeOffset.UtcNow);
}
