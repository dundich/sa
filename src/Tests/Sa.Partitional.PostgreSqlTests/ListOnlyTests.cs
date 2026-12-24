using Sa.Data.PostgreSql.Fixture;
using Sa.Partitional.PostgreSql;
using Sa.Partitional.PostgreSql.Configuration.Builder;

namespace Sa.Partitional.PostgreSqlTests;

public sealed class ListOnlyTests(ListOnlyTests.Fixture fixture) : IClassFixture<ListOnlyTests.Fixture>
{
    public sealed class Fixture : PgDataSourceFixture<IPartitionManager>
    {
        public Fixture()
        {
            Services.AddSaPartitional((_, builder) => builder.AddSchema(schema =>
            {
                schema.AddTable("catalog", "path text", "tenant int", "area text")
                    .PartitionByList("tenant").ThenByList("area").WithDefaultPartition()
                    .WithBranches([42, "a"]);
            })).AddDataSource(b => b.Options(o => o.Configure(x => x.ConnectionString = ConnectionString)));
        }
    }

    [Fact]
    public async Task ListLeafWorksWithoutDateAndSurvivesRetention()
    {
        var ct = TestContext.Current.CancellationToken;
        var db = fixture.DataSource;
        DateTimeOffset day = DateTimeOffset.UnixEpoch;
        await fixture.Sub.MigrateAsync([day, day.AddYears(12)], ct);
        await db.ExecuteNonQueryAsync("INSERT INTO catalog VALUES ('foo',42,'a'),('foo',42,'b')", ct);
        await fixture.Sub.EnsureListAsync("catalog", [42, "b"], ct);
        await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.Sub.EnsureRangeAsync("catalog", day.AddYears(40), [42, "b"], ct));
        await fixture.Sub.CleanAsync(day.AddYears(100), ct);
        Assert.Equal(2, await db.ExecuteScalarTypedAsync<long>("SELECT count(*) FROM catalog", cancellationToken: ct));
        Assert.Equal(1, await db.ExecuteScalarTypedAsync<long>("SELECT count(*) FROM catalog__42__b", cancellationToken: ct));
        Assert.Equal(3, await db.ExecuteScalarTypedAsync<long>("SELECT count(*) FROM information_schema.columns WHERE table_name='catalog'", cancellationToken: ct));
    }

    [Fact]
    public void RequiresListAndRejectsRangeOptions()
    {
        Assert.Throws<InvalidOperationException>(() => new TableBuilder("public", "t").AddFields("id int").Build());
        Assert.Throws<InvalidOperationException>(() => new TableBuilder("public", "t").AddFields("id int")
            .PartitionByList("id").PartitionByMonth("created_at").Build());
    }
}
