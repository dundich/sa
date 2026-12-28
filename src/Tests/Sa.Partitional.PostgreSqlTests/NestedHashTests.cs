using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Sa.Data.PostgreSql.Fixture;
using Sa.Partitional.PostgreSql;
using Sa.Partitional.PostgreSql.Configuration.Builder;
using Sa.Partitional.PostgreSql.SqlBuilder;
using System.Text;

namespace Sa.Partitional.PostgreSqlTests;

public sealed class NestedHashTests(NestedHashTests.Fixture fixture) : IClassFixture<NestedHashTests.Fixture>
{
    private static CancellationToken TestToken => TestContext.Current.CancellationToken;
    private static readonly DateTimeOffset Day = DateTimeOffset.UnixEpoch;
    private static readonly string Tenant = new('я', 38);
    private IPartRepository Repository => fixture.ServiceProvider.GetRequiredService<IPartRepository>();

    public sealed class Fixture : PgDataSourceFixture<IPartitionManager>
    {
        public Fixture()
        {
            Services.AddSaPartitional((_, builder) => builder.AddSchema(schema =>
            {
                schema.AddTable("metrics", "id int", "tenant int")
                    .PartitionByList("tenant").ThenByRange("ts", PgPartBy.Day)
                    .PreCreate(1).ThenByHash(4, "id").WithBranches([42], [57]);
                schema.AddTable("logs", "id int", "device int")
                    .PartitionByDay("ts").DropAfter(TimeSpan.Zero).WithAutovacuum(0.1m, 0.05m)
                    .ThenByHash(3, "device").WithFillFactor(75);
                schema.AddTable("items", "id int", "tenant int", "path text")
                    .PartitionByList("tenant").ThenByHash(4, "id", "path").WithBranches([1]);
                schema.AddTable("events", "id int", "tenant text", "day date")
                    .PartitionByList("tenant").ThenByRange("day", PgPartBy.Day)
                    .ArchiveAfter(TimeSpan.Zero).ToSchema("cold")
                    .ThenByHash(2, "id").WithBranches([Tenant], [Tenant + "а"]);
            })).AddDataSource(b => b.Options(o => o.Configure(x => x.ConnectionString = ConnectionString)));
        }
    }

    [Fact]
    public async Task MigrationBuildsAllBucketsForEachTenantAndPeriod()
    {
        var result = await fixture.Sub.MigrateAsync("metrics", TestToken);
        Assert.Equal(4, result.ExecutedBatches);
        Assert.Equal(16, (await fixture.Sub.GetStatisticsAsync("metrics", TestToken)).PartitionCount);
    }

    [Fact]
    public async Task RangeOwnsAllRemaindersAndCleanupChecksEachOne()
    {
        var db = fixture.DataSource;
        var ct = TestToken;
        await fixture.Sub.EnsureRangeAsync("logs", Day, ct);
        await fixture.Sub.EnsureRangeAsync("logs", Day.AddDays(1), ct);
        await db.ExecuteNonQueryAsync("""
            INSERT INTO logs SELECT n,n,0 FROM generate_series(1,500) n;
            INSERT INTO logs VALUES (1,1,86400);
            """, ct);
        Assert.Equal(3, await db.ExecuteScalarTypedAsync<long>("SELECT count(DISTINCT tableoid) FROM logs WHERE ts=0", cancellationToken: ct));
        Assert.Equal(6, await db.ExecuteScalarTypedAsync<long>("""
            SELECT count(*) FROM pg_partition_tree('logs') t JOIN pg_class c ON c.oid=t.relid
            WHERE t.isleaf AND 'fillfactor=75'=ANY(c.reloptions) AND 'autovacuum_analyze_scale_factor=0.05'=ANY(c.reloptions)
            """, cancellationToken: ct));
        Assert.Single(await Repository.GetPartsToDateAsync("logs", Day.AddDays(1), ct));
        const string leaf = "logs__y1970m01d01__h1";
        var stamp = await db.ExecuteScalarTypedAsync<string>($"SELECT obj_description('{leaf}'::regclass,'pg_class')", cancellationToken: ct);
        await db.ExecuteNonQueryAsync($"COMMENT ON TABLE {leaf} IS NULL", ct);
        Assert.Equal(0, await Repository.DropPartsToDateAsync("logs", Day.AddDays(1), ct));
        await db.ExecuteNonQueryAsync($"COMMENT ON TABLE {leaf} IS {SqlTemplate.QuoteLiteral(stamp!)}", ct);
        Assert.Equal(1, await Repository.DropPartsToDateAsync("logs", Day.AddDays(1), ct));
        Assert.Equal(1, await db.ExecuteScalarTypedAsync<long>("SELECT count(*) FROM logs", cancellationToken: ct));
    }

    [Fact]
    public async Task ListMigrationAndDynamicBranchRepair()
    {
        var ct = TestToken;
        var db = fixture.DataSource;
        await fixture.Sub.MigrateAsync("items", ct);
        await fixture.Sub.EnsureListAsync("items", [2], ct);
        await db.ExecuteNonQueryAsync("DROP TABLE items__2__h3", ct);
        await Repository.CreatePartAsync("items", null, [2], ct);
        await db.ExecuteNonQueryAsync("""
            INSERT INTO items SELECT 1,tenant,n::text FROM generate_series(1,500) n CROSS JOIN generate_series(1,2) tenant
            ON CONFLICT (id,tenant,path) DO NOTHING;
            """, ct);
        Assert.Equal(8, await db.ExecuteScalarTypedAsync<long>("SELECT count(DISTINCT tableoid) FROM items", cancellationToken: ct));
        await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.Sub.EnsureRangeAsync("items", Day, [2], ct));
    }

    [Fact]
    public async Task TenantPeriodsSurviveRediscoveryAndArchiveAsTrees()
    {
        var db = fixture.DataSource;
        var ct = TestToken;
        await fixture.Sub.EnsureRangeAsync("events", Day, [Tenant], ct);
        await fixture.Sub.EnsureRangeAsync("events", Day, [Tenant + "а"], ct);
        await db.ExecuteNonQueryAsync($"""
            INSERT INTO events SELECT n,'{Tenant}',date '1970-01-01' FROM generate_series(1,500) n;
            DELETE FROM public.__sa_partitions WHERE root='public.events';
            """, ct);
        await Repository.CreatePartAsync("events", Day.AddDays(1), [Tenant], ct);
        Assert.Equal(2, (await Repository.GetPartsToDateAsync("events", Day.AddDays(1), ct)).Count);
        Assert.Equal(6, (await fixture.Sub.GetStatisticsAsync("events", ct)).PartitionCount);
        Assert.Equal(2, await Repository.ArchivePartsToDateAsync("events", Day.AddDays(1), "cold", ct));
        Assert.Equal(6, await db.ExecuteScalarTypedAsync<long>("""
            SELECT count(*) FROM pg_class WHERE relnamespace='cold'::regnamespace AND relkind IN ('r','p')
            """, cancellationToken: ct));
        Assert.Equal(2, (await fixture.Sub.GetStatisticsAsync("events", ct)).PartitionCount);
        await Repository.CreatePartAsync("events", Day, [Tenant], ct);
        Assert.Equal(0, await Repository.ArchivePartsToDateAsync("events", Day.AddDays(1), "cold", ct));
        Assert.Equal(1, await Repository.ArchivePartsToDateAsync("events", Day.AddDays(1), "cold", ArchiveCollisionMode.RenameExisting, ct));
        Assert.Equal(9, await db.ExecuteScalarTypedAsync<long>("""
            SELECT count(*) FROM pg_class WHERE relnamespace='cold'::regnamespace AND relkind IN ('r','p')
            """, cancellationToken: ct));
    }

    [Fact]
    public async Task RepeatedRangeDdlChecksModulusAndKeyBeforeCreatingAnotherPeriod()
    {
        static PartitionDdl Layout(int count, string column) => new("public", "probe", t =>
            t.AddFields("id int", "device int").PartitionByDay("ts").ThenByHash(count, column));
        var db = fixture.DataSource;
        var ddl = Layout(2, "id");
        string sql = ddl.CreateRootSql() + ddl.CreateRangeSql(Day);
        await db.ExecuteNonQueryAsync(sql, TestToken);
        await db.ExecuteNonQueryAsync(sql, TestToken);
        await Assert.ThrowsAsync<PostgresException>(() => db.ExecuteNonQueryAsync(Layout(3, "id").CreateRootSql(), TestToken));
        await Assert.ThrowsAsync<PostgresException>(() => db.ExecuteNonQueryAsync(Layout(2, "device").CreateRangeSql(Day.AddDays(1)), TestToken));
        await db.ExecuteNonQueryAsync(ddl.DropRangeSql(Day, Day.AddDays(1)), TestToken);
    }

    [Fact]
    public void NamesFitUtf8AndPreserveDateAndRemainder()
    {
        var table = new TableBuilder("public", "events").AddFields("id int", "tenant text")
            .PartitionByList("tenant").ThenByRange("ts", PgPartBy.Day).ThenByHash(4, "id").Build();
        Assert.Equal("\"public\".\"events__42__y1970m01d01__h3\"", table.HashLeafName([42], Day, 3));
        string name = table.HashLeafName([Tenant], Day, 3);
        Assert.Equal(name, table.HashLeafName([Tenant], Day.AddHours(1), 3));
        Assert.NotEqual(name, table.HashLeafName([Tenant + "а"], Day, 3));
        Assert.NotEqual(name, table.HashLeafName([Tenant], Day, 2));
        Assert.EndsWith("__y1970m01d01__h3\"", name, StringComparison.Ordinal);
        Assert.True(SqlTemplate.TrySplitQualifiedName(name, out var parts));
        Assert.InRange(Encoding.UTF8.GetByteCount(parts[1]), 1, 63);
        Assert.DoesNotContain("\uFFFD", name, StringComparison.Ordinal);

        var custom = new TableBuilder("public", "events").AddFields("id int", "tenant text")
            .PartitionByList("tenant").ThenByHash(4, "id")
            .WithLongPartitionName(ctx => $"custom_{ctx.RangeSuffix}").Build();
        Assert.Equal("\"public\".\"custom_h2\"", custom.HashLeafName([Tenant], null, 2));
    }

    [Fact]
    public void RejectsInvalidOrderAndLayoutDrift()
    {
        static ITableBuilder Table() => new TableBuilder("public", "t").AddFields("id int", "tenant int");
        Assert.Throws<InvalidOperationException>(() => Table().ThenByHash(4, "id"));
        var list = Table().PartitionByList("tenant");
        list.ThenByHash(2, "id");
        Assert.Throws<InvalidOperationException>(() => list.ThenByRange("ts", PgPartBy.Day));
        Assert.Throws<InvalidOperationException>(() => list.ThenByList("id"));
        Assert.Throws<InvalidOperationException>(() => list.ThenByHash(2, "id"));
        Assert.Throws<InvalidOperationException>(() => list.WithDefaultPartition().Build());
    }
}
