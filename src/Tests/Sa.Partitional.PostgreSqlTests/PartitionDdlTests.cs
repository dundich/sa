using Npgsql;
using Sa.Data.PostgreSql.Fixture;
using Sa.Partitional.PostgreSql;

namespace Sa.Partitional.PostgreSqlTests;

public sealed class PartitionDdlTests(PartitionDdlTests.Fixture fixture) : IClassFixture<PartitionDdlTests.Fixture>
{
    public sealed class Fixture : PgDataSourceFixture<IPartitionManager>
    {
        public Fixture()
        {
            Services.AddSaPartitional((_, builder) => builder.AddSchema(schema =>
                schema.AddTable("events", "id int", "day date").PartitionByDay("day")))
                .AddDataSource(b => b.Options(o => o.Configure(x => x.ConnectionString = ConnectionString)));
        }
    }

    private static CancellationToken TestToken => TestContext.Current.CancellationToken;

    [Fact]
    public async Task TransactionalDdlChecksBoundsAndOwnership()
    {
        var db = fixture.DataSource;
        var day = DateTimeOffset.UnixEpoch;
        var ddl = new PartitionDdl("public", "files", t => t.AddFields("id int", "day date")
            .PartitionByRange("day", PgPartBy.Day).WithRangeKey(RangeKeyType.Date));
        string sql = ddl.CreateRootSql() + ddl.CreateRangeSql(day) + ddl.CreateRangeSql(day.AddDays(1));
        await db.ExecuteNonQueryAsync(sql, TestToken);
        await db.ExecuteNonQueryAsync(sql, TestToken);
        Assert.Throws<ArgumentOutOfRangeException>(() => ddl.DropRangeSql(day, day.AddHours(23)));
        var drop = ddl.DropRangeSql(day, day.AddDays(1));
        await db.ExecuteNonQueryAsync(drop, TestToken);
        await db.ExecuteNonQueryAsync(drop, TestToken);
        await db.ExecuteNonQueryAsync("COMMENT ON TABLE files__y1970m01d02 IS NULL", TestToken);
        await Assert.ThrowsAsync<PostgresException>(() =>
            db.ExecuteNonQueryAsync(ddl.DropRangeSql(day.AddDays(1), day.AddDays(2)), TestToken));
        Assert.Equal(1, await db.ExecuteScalarTypedAsync<long>(
            "SELECT count(*) FROM pg_inherits WHERE inhparent='files'::regclass", cancellationToken: TestToken));
    }

    [Fact]
    public async Task StandaloneRetirementRejectsBypassingRetentionAndChecksRealBounds()
    {
        var db = fixture.DataSource;
        var day = DateTimeOffset.UnixEpoch;
        var managed = new PartitionDdl("public", "managed", t => t.AddFields("id int", "day date")
            .PartitionByRange("day", PgPartBy.Day).WithRangeKey(RangeKeyType.Date).DropAfter(TimeSpan.FromDays(10)));
        await Assert.ThrowsAsync<NotSupportedException>(() =>
            managed.DetachCompletedRangesAsync(db, day, 1, TimeSpan.Zero, TestToken));
        var ddl = new PartitionDdl("public", "standalone", t => t.AddFields("id int", "day date")
            .PartitionByRange("day", PgPartBy.Day).WithRangeKey(RangeKeyType.Date));
        await db.ExecuteNonQueryAsync(ddl.CreateRootSql() + ddl.CreateRangeSql(day), TestToken);
        await db.ExecuteNonQueryAsync("UPDATE public.__sa_partitions SET to_date=1 WHERE root='public.standalone' AND from_date=0", TestToken);
        Assert.Equal(0, (await ddl.DetachCompletedRangesAsync(db, day.AddHours(12), 1, TimeSpan.Zero, TestToken)).Dropped);
        var result = await ddl.DetachCompletedRangesAsync(db, day.AddDays(1), 1, TimeSpan.Zero, TestToken);
        Assert.Equal(1, result.Dropped);
        Assert.True(result.LimitReached);
        Assert.Equal(0, (await ddl.DetachCompletedRangesAsync(db, day.AddDays(1), 1, TimeSpan.Zero, TestToken)).Dropped);
    }

    [Fact]
    public async Task FixedHashRootIncludesAllLeaves()
    {
        var hash = new PartitionDdl("public", "hashed", t => t.AddFields("tenant int", "path text")
            .PartitionByHash(4, "tenant", "path"));
        await fixture.DataSource.ExecuteNonQueryAsync(hash.CreateRootSql(), TestToken);
        Assert.Equal(4, await fixture.DataSource.ExecuteScalarTypedAsync<long>(
            "SELECT count(*) FROM pg_inherits WHERE inhparent='hashed'::regclass", cancellationToken: TestToken));
        Assert.Throws<InvalidOperationException>(() => hash.CreateRangeSql(DateTimeOffset.UnixEpoch));
        Assert.Throws<NotSupportedException>(() => new PartitionDdl("public", "listed", t =>
            t.AddFields("id int").PartitionByList("id")));
    }
}
