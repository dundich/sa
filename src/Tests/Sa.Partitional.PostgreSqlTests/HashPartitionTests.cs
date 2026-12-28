using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Sa.Data.PostgreSql.Fixture;
using Sa.Partitional.PostgreSql;
using Sa.Partitional.PostgreSql.Configuration.Builder;
using Sa.Partitional.PostgreSql.SqlBuilder;

namespace Sa.Partitional.PostgreSqlTests;

public sealed class HashPartitionTests(HashPartitionTests.Fixture fixture) : IClassFixture<HashPartitionTests.Fixture>
{
    public sealed class Fixture : PgDataSourceFixture<IPartitionManager>
    {
        public Fixture()
        {
            Services.AddSaPartitional((_, builder) => builder.AddSchema(schema =>
            {
                schema.AddTable("catalog", "tenant int", "path text", "v int")
                    .PartitionByHash(4, "tenant", "path").WithFillFactor(75);
                schema.AddTable("events", "id bigint", "account int").PartitionByHash(3, "account");
            })).AddDataSource(b => b.Options(o => o.Configure(x => x.ConnectionString = ConnectionString)));
        }
    }

    private static CancellationToken TestToken => TestContext.Current.CancellationToken;

    [Fact]
    public async Task CompositeKeyRoutesAndSurvivesRepeatedProvisioningAndCleanup()
    {
        var ct = TestToken;
        var db = fixture.DataSource;
        var result = await fixture.Sub.MigrateAsync([DateTimeOffset.UnixEpoch, DateTimeOffset.UtcNow], ct);
        Assert.Equal(2, result.ExecutedBatches);
        await db.ExecuteNonQueryAsync("""
            INSERT INTO catalog SELECT 1,'file/'||n,0 FROM generate_series(1,1000) n;
            INSERT INTO catalog VALUES (1,'file/1',1),(2,'file/1',2)
                ON CONFLICT (tenant,path) DO UPDATE SET v=excluded.v;
            INSERT INTO events VALUES (1,1),(1,2);
            """, ct);
        await fixture.Sub.MigrateAsync("catalog", ct);
        await fixture.Sub.CleanAsync(DateTimeOffset.UtcNow, ct);
        Assert.Equal(4, (await fixture.Sub.GetStatisticsAsync("catalog", ct)).PartitionCount);
        Assert.Equal(4, await db.ExecuteScalarTypedAsync<long>("SELECT count(DISTINCT tableoid) FROM catalog", cancellationToken: ct));
        Assert.Equal(1001, await db.ExecuteScalarTypedAsync<long>("SELECT count(*) FROM catalog", cancellationToken: ct));
        Assert.Equal(3, await db.ExecuteScalarTypedAsync<long>("SELECT sum(v) FROM catalog", cancellationToken: ct));
        Assert.Equal(4, await db.ExecuteScalarTypedAsync<long>("""
            SELECT count(*) FROM pg_partition_tree('catalog') t JOIN pg_class c ON c.oid=t.relid
            WHERE t.isleaf AND 'fillfactor=75'=ANY(c.reloptions)
            """, cancellationToken: ct));
        await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.Sub.EnsureListAsync("catalog", [], ct));
    }

    [Fact]
    public async Task RepositoryRepairsMissingRemainderEvenWhenRootExists()
    {
        var repo = fixture.ServiceProvider.GetRequiredService<IPartRepository>();
        await repo.CreatePartAsync("events", null, [], TestToken);
        await fixture.DataSource.ExecuteNonQueryAsync("DROP TABLE events__2", TestToken);
        await repo.CreatePartAsync("events", null, [], TestToken);
        Assert.Equal(3, (await fixture.Sub.GetStatisticsAsync("events", TestToken)).PartitionCount);
    }

    [Fact]
    public async Task RejectsChangedModulusOrKeyAndForeignLeaf()
    {
        var db = fixture.DataSource;
        static string Sql(int count, params string[] keys)
            => new SqlTableBuilder(Table().PartitionByHash(count, keys).Build()).CreateSql(null);
        await db.ExecuteNonQueryAsync(Sql(2, "tenant", "path"), TestToken);
        await Assert.ThrowsAsync<PostgresException>(() => db.ExecuteNonQueryAsync(Sql(4, "tenant", "path"), TestToken));
        await Assert.ThrowsAsync<PostgresException>(() => db.ExecuteNonQueryAsync(Sql(2, "path", "tenant"), TestToken));
        await db.ExecuteNonQueryAsync("ALTER TABLE probe DETACH PARTITION probe__0", TestToken);
        await Assert.ThrowsAsync<PostgresException>(() => db.ExecuteNonQueryAsync(Sql(2, "tenant", "path"), TestToken));
    }

    private static ITableBuilder Table() => new TableBuilder("public", "probe").AddFields("tenant int", "path text");

    [Fact]
    public void InvalidLayoutsAreRejectedBeforeDdl()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => Table().PartitionByHash(0, "tenant"));
        Assert.Throws<ArgumentException>(() => Table().PartitionByHash(4));
        Assert.Throws<InvalidOperationException>(() => Table().PartitionByHash(4, "unknown").Build());
        Assert.Throws<InvalidOperationException>(() => Table().PartitionByHash(4, "tenant", "tenant").Build());
        Assert.Throws<InvalidOperationException>(() => Table().PartitionByHash(4, "tenant").WithDefaultPartition().Build());
        Assert.Throws<InvalidOperationException>(() => Table().PartitionByHash(4, "tenant").WithBranches([1]).Build());
        Assert.Throws<InvalidOperationException>(() => Table().PartitionByList("tenant").PartitionByHash(4, "tenant"));
        Assert.Throws<InvalidOperationException>(() => Table().PartitionByHash(4, "tenant").PartitionByMonth("created"));
        Assert.Throws<InvalidOperationException>(() => new SchemaBuilder("public").AdoptTable("t", "id int").PartitionByHash(2, "id").Build());
    }
}
