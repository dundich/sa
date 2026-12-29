using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Sa.Data.PostgreSql.Fixture;
using Sa.Partitional.PostgreSql;
using Sa.Partitional.PostgreSql.Cleaning;

namespace Sa.Partitional.PostgreSqlTests.Cleaning;

public sealed class ArchiveCollisionTests(ArchiveCollisionTests.Fixture fixture) : IClassFixture<ArchiveCollisionTests.Fixture>
{
    public sealed class Fixture : PgDataSourceFixture<IPartitionManager>
    {
        public Fixture()
        {
            Services.AddSaPartitional((_, builder) => builder.AddSchema(schema =>
            {
                foreach (string name in new[] { "outsider", "stamped", "indexed", "retry", "generations", "buckets" })
                {
                    var table = schema.AddTable(name, "id int").PartitionByDay("ts").ArchiveAfter(TimeSpan.Zero).ToSchema("cold");
                    if (name == "buckets") table.ThenByHash(2, "id");
                }
            })).AddDataSource(b => b.Options(o => o.Configure(x => x.ConnectionString = ConnectionString)))
                .AddPartCleanupSchedule();
        }
    }

    private static CancellationToken TestToken => TestContext.Current.CancellationToken;
    private static readonly DateTimeOffset Day = DateTimeOffset.UnixEpoch;
    private IPartitionManager Manager => fixture.Sub;
    private PartitionCleanupSettings Settings => fixture.ServiceProvider.GetRequiredService<PartitionCleanupSettings>();

    private async Task CreateAsync(string name, string setup)
    {
        await Manager.EnsureRangeAsync(name, Day, TestToken);
        await fixture.DataSource.ExecuteNonQueryAsync($"""
            CREATE SCHEMA IF NOT EXISTS cold;
            INSERT INTO {name} VALUES (7,0);
            {setup}
            """, TestToken);
    }

    private Task<bool> CheckAsync(string sql)
        => fixture.DataSource.ExecuteScalarTypedAsync<bool>(sql, cancellationToken: TestToken);

    private async Task AssertBlockedAsync(string name)
    {
        foreach (var mode in new[] { ArchiveCollisionMode.Fail, ArchiveCollisionMode.RenameExisting })
        {
            Settings.ArchiveCollisionMode = mode;
            var item = await Manager.PlanCleanupAsync(name, TestToken).SingleAsync(TestToken);
            Assert.Equal(PartitionCleanupAction.Blocked, item.Action);
            Assert.Equal("archive_collision", item.Reason);
            var statistics = await Manager.GetStatisticsAsync(name, TestToken);
            Assert.Equal(0, statistics.EligibleBytes);
            Assert.Equal(1, statistics.Blocked);
            var result = await Manager.CleanAsync(name, TestToken);
            Assert.Equal(1, result.Blocked);
            Assert.Equal(0, result.Archived);
            Assert.True(await CheckAsync($"SELECT count(*)=1 FROM {name} WHERE id=7"));
        }
    }

    [Fact]
    public async Task ForeignTableIsNeverRenamed()
    {
        await CreateAsync("outsider", """
            CREATE TABLE cold.outsider__y1970m01d01(other text);
            INSERT INTO cold.outsider__y1970m01d01 VALUES ('foreign');
            """);
        await AssertBlockedAsync("outsider");
        Assert.True(await CheckAsync("SELECT other='foreign' FROM cold.outsider__y1970m01d01"));
    }

    [Fact]
    public async Task CopiedArchiveCommentDoesNotAuthorizeReplacement()
    {
        await CreateAsync("stamped", "");
        Assert.Equal(1, (await Manager.CleanAsync("stamped", TestToken)).Archived);
        await CreateAsync("stamped", """
            ALTER TABLE cold.stamped__y1970m01d01 RENAME TO original;
            CREATE TABLE cold.stamped__y1970m01d01(id int);
            DO $$ BEGIN
              EXECUTE format('COMMENT ON TABLE cold.stamped__y1970m01d01 IS %L',
                obj_description('cold.original'::regclass,'pg_class'));
            END $$;
            """);
        await AssertBlockedAsync("stamped");
    }

    [Fact]
    public async Task IndexCollisionIsDetectedBeforeLockingLiveParent()
    {
        await CreateAsync("indexed", """
            CREATE INDEX occupied ON indexed__y1970m01d01(id);
            CREATE TABLE cold.occupied(other int);
            """);
        await AssertBlockedAsync("indexed");
        var store = Assert.IsAssignableFrom<IMaintenanceStore>(fixture.ServiceProvider.GetRequiredService<IPartRepository>());
        var table = fixture.ServiceProvider.GetRequiredService<ISqlBuilder>().ResolveTable("indexed").Settings;
        var part = await store.Candidates(table, Day.AddDays(1), TestToken).SingleAsync(TestToken);
        await using var tx = await fixture.DataSource.BeginTransactionAsync(TestToken);
        await using var cmd = new NpgsqlCommand("LOCK TABLE ONLY indexed IN ACCESS SHARE MODE", tx.Connection, tx.Transaction);
        await cmd.ExecuteNonQueryAsync(TestToken);
        var item = await store.InspectAsync(table, part, new(Settings, false), TestToken);
        Assert.Equal("archive_collision", item.Reason);
    }

    [Fact]
    public async Task HashChildAndItsIndexAreCheckedEvenWhenParentNameIsFree()
    {
        await CreateAsync("buckets", "CREATE TABLE cold.buckets__y1970m01d01__h1(other int);");
        await AssertBlockedAsync("buckets");
        await fixture.DataSource.ExecuteNonQueryAsync("""
            DROP TABLE cold.buckets__y1970m01d01__h1;
            CREATE INDEX busy_bucket ON buckets__y1970m01d01__h0(id);
            CREATE TABLE cold.busy_bucket(other int);
            """, TestToken);
        await AssertBlockedAsync("buckets");
        await fixture.DataSource.ExecuteNonQueryAsync("DROP TABLE cold.busy_bucket", TestToken);
        Assert.Equal(1, (await Manager.CleanAsync("buckets", TestToken)).Archived);
        Assert.True(await CheckAsync("SELECT count(*)=1 FROM cold.buckets__y1970m01d01 WHERE id=7"));
    }

    [Fact]
    public async Task PreviousGenerationsAndTheirIndexesKeepDistinctNames()
    {
        Settings.ArchiveCollisionMode = ArchiveCollisionMode.RenameExisting;
        for (int i = 0; i < 3; i++)
        {
            await CreateAsync("generations", "CREATE INDEX historical ON generations__y1970m01d01(id)");
            Assert.Equal(1, (await Manager.CleanAsync("generations", TestToken)).Archived);
        }
        Assert.True(await CheckAsync("""
            SELECT count(*)=3 FROM pg_index
            WHERE indexrelid IN ('cold.historical'::regclass,'cold.historical__prev$1'::regclass,'cold.historical__prev$2'::regclass)
            """));
    }

    [Fact]
    public async Task FailureAfterDetachRollsBackMoveRenameAndRegistryThenRetrySucceeds()
    {
        Settings.ArchiveCollisionMode = ArchiveCollisionMode.RenameExisting;
        await CreateAsync("retry", "");
        Assert.Equal(1, (await Manager.CleanAsync("retry", TestToken)).Archived);
        await CreateAsync("retry", """
            UPDATE retry SET id=8;
            CREATE FUNCTION refuse_retirement() RETURNS trigger LANGUAGE plpgsql AS $$
            BEGIN
              IF to_regclass('public.retry__y1970m01d01') IS NULL THEN RAISE EXCEPTION 'after move'; END IF;
              RETURN OLD;
            END $$;
            CREATE TRIGGER refuse BEFORE DELETE ON __sa_partitions FOR EACH ROW
              WHEN (OLD.root='public.retry') EXECUTE FUNCTION refuse_retirement();
            """);
        var ex = await Assert.ThrowsAsync<PostgresException>(() => Manager.CleanAsync("retry", TestToken));
        Assert.Equal("after move", ex.MessageText);
        Assert.True(await CheckAsync("""
            SELECT (SELECT id FROM retry)=8 AND (SELECT id FROM cold.retry__y1970m01d01)=7
              AND to_regclass('cold.retry__y1970m01d01__prev$1') IS NULL
              AND EXISTS(SELECT FROM __sa_partitions WHERE leaf_oid='retry__y1970m01d01'::regclass)
            """));
        await fixture.DataSource.ExecuteNonQueryAsync("DROP TRIGGER refuse ON __sa_partitions", TestToken);
        Assert.Equal(1, (await Manager.CleanAsync("retry", TestToken)).Archived);
        Assert.True(await CheckAsync("""
            SELECT (SELECT id FROM cold.retry__y1970m01d01)=8 AND (SELECT id FROM cold.retry__y1970m01d01__prev$1)=7
              AND NOT EXISTS(SELECT FROM __sa_partitions WHERE root='public.retry' AND from_date IS NOT NULL)
            """));
    }
}
