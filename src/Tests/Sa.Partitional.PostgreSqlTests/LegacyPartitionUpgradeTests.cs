using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Sa.Data.PostgreSql.Fixture;
using Sa.Partitional.PostgreSql;
using Sa.Partitional.PostgreSql.Repositories;

namespace Sa.Partitional.PostgreSqlTests;

public sealed class LegacyPartitionUpgradeTests(LegacyPartitionUpgradeTests.Fixture fixture)
    : IClassFixture<LegacyPartitionUpgradeTests.Fixture>
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private static readonly DateTimeOffset Day = new(2024, 1, 1, 0, 0, 0, TimeSpan.Zero);

    public sealed class Fixture : PgDataSourceFixture<IPartitionManager>
    {
        public Fixture()
        {
            Services.AddSaPartitional((_, builder) => builder.AddSchema(schema =>
            {
                foreach (string name in new[] { "legacy", "bounds", "conflict", "detached", "retry", "race" })
                {
                    schema.AddTable(name, "id INT NOT NULL", "tenant_id INT NOT NULL", "part TEXT NOT NULL")
                        .PartitionByList("tenant_id", "part").ThenByRange("ts", PgPartBy.Day).DropAfter(TimeSpan.Zero);
                }
                schema.AddTable("atomic", "id INT NOT NULL").PartitionByDay("ts")
                    .AddPostSql(() => "SELECT 1 FROM public.upgrade_ready;");
                schema.AddTable("marked", "id INT NOT NULL").PartitionByDay("ts");
                schema.AddTable("ranges", "id INT NOT NULL").PartitionByDay("ts").DropAfter(TimeSpan.Zero);
            })).AddDataSource(b => b.Options(o => o.Configure(s => s.ConnectionString = ConnectionString)));
        }
    }

    private PartTableAdopter Restart() => new(fixture.DataSource, fixture.ServiceProvider.GetRequiredService<ISqlBuilder>(),
        NullLogger<PartTableAdopter>.Instance);

    private async Task<object?> Sql(string sql)
    {
        await using var db = await fixture.DataSource.OpenDbConnectionAsync(Ct);
        await using var cmd = new NpgsqlCommand(sql, db);
        return await cmd.ExecuteScalarAsync(Ct);
    }

    [Fact]
    public async Task MigrationDiscoversHistoricalBranchesWithoutConfiguredTenants()
    {
        await Sql(ListTree);
        await Sql("INSERT INTO legacy VALUES(1,42,'foo,bar',1704067201)");
        var oid = await Sql("SELECT tableoid FROM legacy");
        Assert.Equal(PartitionMigrationStatus.Completed, (await fixture.Sub.MigrateAsync("legacy", Ct)).Status);
        Assert.Equal(oid, await Sql("SELECT tableoid FROM legacy"));
        Assert.Equal(2, (await fixture.Sub.PlanCleanupAsync("legacy", Ct).ToListAsync(Ct)).Count);
        Assert.Equal(5L, await Sql("SELECT count(*) FROM pg_partition_tree('legacy') WHERE obj_description(relid,'pg_class') LIKE 'sa1:%'"));
        await Sql("UPDATE legacy__part$ SET to_date=0");
        await Restart().EnsureAdoptedAsync("legacy", Ct);
        await fixture.Sub.EnsureRangeAsync("legacy", Day.AddDays(2), [42, "foo,bar"], Ct);
        Assert.Equal(3, (await fixture.Sub.CleanAsync("legacy", Ct)).Dropped);
        Assert.Equal(2L, await Sql("SELECT count(*) FROM legacy__part$ WHERE to_date=0"));
    }

    [Fact]
    public async Task FirstEnsureUpgradesRangeOnlyAndIgnoresArchivedRecords()
    {
        await Sql(RangeTree);
        await Sql("INSERT INTO ranges__part$ VALUES ('gone','public.ranges','','Day',0,86400,true)");
        await fixture.Sub.EnsureRangeAsync("ranges", Day, Ct);
        Assert.Single(await fixture.Sub.PlanCleanupAsync("ranges", Ct).ToListAsync(Ct));
        Assert.Equal(1L, await Sql("SELECT count(*) FROM __sa_partitions WHERE root='public.ranges' AND from_date IS NOT NULL"));
    }

    [Fact]
    public async Task TwoHostsShareTheUpgrade()
    {
        await Sql(ListTree.Replace("legacy", "race", StringComparison.Ordinal));
        await Task.WhenAll(Restart().EnsureAdoptedAsync("race", Ct), Restart().EnsureAdoptedAsync("race", Ct));
        Assert.Equal(3L, await Sql("SELECT count(*) FROM __sa_partitions WHERE root='public.race'"));
    }

    [Fact]
    public async Task PostHookFailureRollsBackOwnershipAndAllowsRetry()
    {
        await Sql(RangeTree.Replace("ranges", "atomic", StringComparison.Ordinal));
        var adopter = Restart();
        var error = await Assert.ThrowsAsync<PostgresException>(() => adopter.EnsureAdoptedAsync("atomic", Ct));
        Assert.Equal(PostgresErrorCodes.UndefinedTable, error.SqlState);
        Assert.Equal(0L, await Sql("SELECT count(*) FROM pg_partition_tree('atomic') WHERE obj_description(relid,'pg_class') IS NOT NULL"));
        await Sql("CREATE TABLE public.upgrade_ready(id int)");
        await adopter.EnsureAdoptedAsync("atomic", Ct);
        Assert.Equal(2L, await Sql("SELECT count(*) FROM __sa_partitions WHERE root='public.atomic'"));
    }

    [Fact]
    public async Task RemovedOwnershipCannotBeRestoredFromAnObsoleteCache()
    {
        await Sql(RangeTree.Replace("ranges", "marked", StringComparison.Ordinal));
        await fixture.Sub.EnsureRangeAsync("marked", Day, Ct);
        await Sql("COMMENT ON TABLE marked IS NULL; COMMENT ON TABLE marked__y2024m01d01 IS NULL");
        await Assert.ThrowsAsync<InvalidOperationException>(() => Restart().EnsureAdoptedAsync("marked", Ct));
        Assert.Null(await Sql("SELECT obj_description('marked'::regclass,'pg_class')") as string);
    }

    [Theory]
    [InlineData("bounds", "ALTER TABLE bounds DETACH PARTITION bounds__42; ALTER TABLE bounds ATTACH PARTITION bounds__42 FOR VALUES IN (43)")]
    [InlineData("conflict", "COMMENT ON TABLE conflict__42 IS 'user comment'")]
    [InlineData("detached", "ALTER TABLE \"detached__42__foo,bar\" DETACH PARTITION \"detached__42__foo,bar__y2024m01d01\"")]
    [InlineData("retry", "UPDATE retry__part$ SET to_date=to_date+1")]
    public async Task UnverifiedTreesAreNeverPartiallyClaimed(string table, string damage)
    {
        await Sql(ListTree.Replace("legacy", table, StringComparison.Ordinal));
        await Sql(damage);
        var adopter = Restart();
        await Assert.ThrowsAsync<InvalidOperationException>(() => adopter.EnsureAdoptedAsync(table, Ct));
        Assert.Equal(0L, await Sql($"SELECT count(*) FROM pg_partition_tree('{table}') WHERE obj_description(relid,'pg_class') LIKE 'sa1:%'"));
        if (table == "retry")
        {
            await Sql("UPDATE retry__part$ SET to_date=to_date-1");
            await adopter.EnsureAdoptedAsync(table, Ct);
            Assert.Equal(3L, await Sql("SELECT count(*) FROM __sa_partitions WHERE root='public.retry'"));
        }
    }

    // DDL captured from Sa.Partitional.PostgreSql 0.22.0 ISqlTableBuilder.CreateSql and
    // CreatePartSql. Keep these snapshots independent of the current DDL generator.
    private const string ListTree = """
        CREATE SCHEMA IF NOT EXISTS "public";
        CREATE TABLE IF NOT EXISTS "public"."legacy" (
          id INT NOT NULL,
          tenant_id INT NOT NULL,
          part TEXT NOT NULL,
          "ts" bigint NOT NULL,
          CONSTRAINT "pk_legacy" PRIMARY KEY ("id","tenant_id","part","ts")
        ) PARTITION BY LIST ("tenant_id");
        CREATE TABLE IF NOT EXISTS "public"."legacy__part$" (
          id TEXT PRIMARY KEY,
          root TEXT NOT NULL,
          part_values TEXT NOT NULL,
          part_by TEXT NOT NULL,
          from_date bigint NOT NULL,
          to_date bigint NOT NULL,
          archived boolean NOT NULL DEFAULT FALSE
        )
        ;
        ALTER TABLE IF EXISTS "public"."legacy__part$" ADD COLUMN IF NOT EXISTS archived boolean NOT NULL DEFAULT FALSE;
        CREATE TABLE IF NOT EXISTS "public"."legacy__42"
        PARTITION OF "public"."legacy"
        FOR VALUES IN (42)
        PARTITION BY LIST ("part")
        ;
        CREATE TABLE IF NOT EXISTS "public"."legacy__42__foo,bar"
        PARTITION OF "public"."legacy__42"
        FOR VALUES IN ('foo,bar')
        PARTITION BY RANGE ("ts")
        ;
        CREATE TABLE IF NOT EXISTS "public"."legacy__42__foo,bar__y2024m01d01"
        PARTITION OF "public"."legacy__42__foo,bar"
        FOR VALUES FROM (1704067200) TO (1704153600)
        ;
        INSERT INTO "public"."legacy__part$" (id,root,part_values,part_by,from_date,to_date)
        VALUES ('"public"."legacy__42__foo,bar__y2024m01d01"','public.legacy',E'n:42,s:foo\\,bar','Day',1704067200,1704153600)
        ON CONFLICT (id) DO UPDATE SET
          root = EXCLUDED.root,
          part_values = EXCLUDED.part_values,
          part_by = EXCLUDED.part_by,
          from_date = EXCLUDED.from_date,
          to_date = EXCLUDED.to_date,
          archived = FALSE
        ;
        CREATE TABLE IF NOT EXISTS "public"."legacy__42"
        PARTITION OF "public"."legacy"
        FOR VALUES IN (42)
        PARTITION BY LIST ("part")
        ;
        CREATE TABLE IF NOT EXISTS "public"."legacy__42__foo,bar"
        PARTITION OF "public"."legacy__42"
        FOR VALUES IN ('foo,bar')
        PARTITION BY RANGE ("ts")
        ;
        CREATE TABLE IF NOT EXISTS "public"."legacy__42__foo,bar__y2024m01d02"
        PARTITION OF "public"."legacy__42__foo,bar"
        FOR VALUES FROM (1704153600) TO (1704240000)
        ;
        INSERT INTO "public"."legacy__part$" (id,root,part_values,part_by,from_date,to_date)
        VALUES ('"public"."legacy__42__foo,bar__y2024m01d02"','public.legacy',E'n:42,s:foo\\,bar','Day',1704153600,1704240000)
        ON CONFLICT (id) DO UPDATE SET
          root = EXCLUDED.root,
          part_values = EXCLUDED.part_values,
          part_by = EXCLUDED.part_by,
          from_date = EXCLUDED.from_date,
          to_date = EXCLUDED.to_date,
          archived = FALSE
        ;
        """;
    private const string RangeTree = """
        CREATE SCHEMA IF NOT EXISTS "public";
        CREATE TABLE IF NOT EXISTS "public"."ranges" (
          id INT NOT NULL,
          "ts" bigint NOT NULL,
          CONSTRAINT "pk_ranges" PRIMARY KEY ("id","ts")
        ) PARTITION BY RANGE ("ts");
        CREATE TABLE IF NOT EXISTS "public"."ranges__part$" (
          id TEXT PRIMARY KEY,
          root TEXT NOT NULL,
          part_values TEXT NOT NULL,
          part_by TEXT NOT NULL,
          from_date bigint NOT NULL,
          to_date bigint NOT NULL,
          archived boolean NOT NULL DEFAULT FALSE
        )
        ;
        ALTER TABLE IF EXISTS "public"."ranges__part$" ADD COLUMN IF NOT EXISTS archived boolean NOT NULL DEFAULT FALSE;
        CREATE TABLE IF NOT EXISTS "public"."ranges__y2024m01d01"
        PARTITION OF "public"."ranges"
        FOR VALUES FROM (1704067200) TO (1704153600)
        ;
        INSERT INTO "public"."ranges__part$" (id,root,part_values,part_by,from_date,to_date)
        VALUES ('"public"."ranges__y2024m01d01"','public.ranges','','Day',1704067200,1704153600)
        ON CONFLICT (id) DO UPDATE SET
          root = EXCLUDED.root,
          part_values = EXCLUDED.part_values,
          part_by = EXCLUDED.part_by,
          from_date = EXCLUDED.from_date,
          to_date = EXCLUDED.to_date,
          archived = FALSE
        ;
        """;
}
