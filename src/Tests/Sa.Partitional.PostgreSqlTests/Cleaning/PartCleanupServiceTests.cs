using Microsoft.Extensions.DependencyInjection;
using Sa.Data.PostgreSql.Fixture;
using Sa.Partitional.PostgreSql;

namespace Sa.Partitional.PostgreSqlTests.Cleaning;

public class PartCleanupServiceTests(PartCleanupServiceTests.Fixture fixture) : IClassFixture<PartCleanupServiceTests.Fixture>
{

    public class Fixture : PgDataSourceFixture<IPartitionCleanupService>
    {
        public Fixture()
        {
            Services.AddSaPartitional((_, builder) =>
            {
                builder.AddSchema(schema =>
                {
                    schema.AddTable("test_70",
                        "id INT NOT NULL",
                        "city TEXT NOT NULL",
                        "tenant_id INT NOT NULL",
                        "payload_id TEXT NOT NULL"
                    )
                    .PartitionByList("tenant_id", "city").ThenByRange("created_at", PgPartBy.Day).DropAfter(TimeSpan.FromDays(30))
                    .WithChildren(1, "New York", "London")
                    .WithChildren(2, "Moscow", "Kazan", "Yekaterinburg")
                    ;

                });
            })
            .AddDataSource(configure => configure.Options(ob => ob.Configure(o => o.ConnectionString = this.ConnectionString)))
            .AddPartCleanupSchedule()
            ;
        }
    }


    private IPartitionCleanupService Sub => fixture.Sub;

    private Task<List<PartByRangeInfo>> GetParts()
        => GetPartRep().GetPartsFromDateAsync("test_70", DateTimeOffset.UtcNow.AddDays(-40));

    private IPartRepository GetPartRep() => fixture.ServiceProvider.GetRequiredService<IPartRepository>();

    private async Task MigrateTest()
    {
        await GetPartRep().MigrateAsync([DateTimeOffset.UtcNow.AddDays(-40)], CancellationToken.None);
    }

    [Fact]
    public async Task Manager_ManualCleanupInvalidatesBackdatedMarkers()
    {
        var token = TestContext.Current.CancellationToken;
        var manager = fixture.ServiceProvider.GetRequiredService<IPartitionManager>();
        var day = DateTimeOffset.UtcNow.AddDays(-60);
        var result = await manager.MigrateAsync([day], token);
        Assert.Equal(PartitionMigrationStatus.Completed, result.Status);
        Assert.True(await manager.WaitMigrationAsync(TimeSpan.Zero, token));
        await manager.EnsureRangeAsync("test_70", day, [1, "London"], token);
        Assert.True((await manager.CleanAsync(token)).Dropped > 0);
        Assert.Empty(await GetPartRep().GetPartsToDateAsync("test_70", day.AddDays(1), token));
        await manager.EnsureRangeAsync("test_70", day, [1, "London"], token);
        Assert.Single(await GetPartRep().GetPartsToDateAsync("test_70", day.AddDays(1), token));
        Assert.Equal(1, (await manager.CleanAsync(day.AddDays(1), token)).Dropped);
    }

    [Fact]
    public async Task CleanTest()
    {
        await MigrateTest();

        List<PartByRangeInfo> list = await GetParts();
        Assert.NotEmpty(list);

        // Derived instead of the old hard-coded 5, which silently re-encoded the fixture's 2+3
        // branches: one leaf per declared branch for the migrated date.
        int branches = (await DeclaredBranches()).Length;
        Assert.Equal(branches, list.Count);

        DateTimeOffset toDate = DateTimeOffset.UtcNow.AddDays(1);

        int i = (await Sub.CleanAsync(toDate, TestContext.Current.CancellationToken)).Dropped;
        Assert.Equal(branches, i);

        int expected = list.Count - i;

        list = await GetParts();
        Assert.Equal(expected, list.Count);
    }

    /// <summary>The branches the fixture's single table declares through WithBranches.</summary>
    private async Task<StrOrNum[][]> DeclaredBranches()
        => await fixture.ServiceProvider
            .GetRequiredService<IPartitionSettingsBuilder>()
            .Build()
            .Tables
            .Single()
            .Migration
            .GetPartsAsync(CancellationToken.None);
}
