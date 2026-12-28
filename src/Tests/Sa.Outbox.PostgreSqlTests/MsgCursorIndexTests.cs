using Microsoft.Extensions.DependencyInjection;
using Sa.Data.PostgreSql;
using Sa.Data.PostgreSql.Fixture;
using Sa.Outbox.Delivery;
using Sa.Outbox.PostgreSql;
using Sa.Outbox.PostgreSql.Configuration;
using Sa.Partitional.PostgreSql;

namespace Sa.Outbox.PostgreSqlTests;

public sealed class MsgCursorIndexTests(MsgCursorIndexTests.Fixture fixture)
    : IClassFixture<MsgCursorIndexTests.Fixture>
{
    internal const string Schema = "idx_cursor";
    internal const int TenantId = 1;

    /// <summary>Today (UTC midnight) — the first range leaf the fixture migrates for.</summary>
    internal static readonly DateTimeOffset Day = new(DateTime.UtcNow.Date, TimeSpan.Zero);

    public sealed class Fixture : PgDataSourceFixture
    {
        public Fixture()
        {
            // One delivery + one tenant, so the migration resolves a non-empty parts list and
            // therefore builds the tenant/part/day levels — the index has to reach the leaves,
            // not just the root. Neither runs: no scheduler is started and nothing is published.
            Services
                .AddSaOutbox(builder => builder
                    .WithTenants((_, s) => s.WithTenantIds(TenantId))
                    .WithDeliveries(b =>
                        b.AddBatchConsumer<NoopConsumer, TestMessage>("g1",
                            (_, o) => o.StartImmediately().WithMaxBatchSize(1).WithNoBatchingWindow())))
                .AddSaOutboxUsingPostgreSql(cfg =>
                {
                    cfg.WithDataSource(b => b.Options(ob => ob.Configure(o => o.ConnectionString = ConnectionString)));
                    cfg.WithMessageSerializer(_ => OutboxMessageSerializer.Instance);
                    cfg.WithOutboxSettings((_, s) =>
                    {
                        s.TableSettings.WithSchema(Schema);
                        s.MigrationSettings.AsBackgroundJob = false;
                        s.CleanupSettings.AsBackgroundJob = false;
                    });
                });
        }
    }

    IPgDataSource DataSource => fixture.DataSource;

    CancellationToken Token => TestContext.Current.CancellationToken;

    PgOutboxTableSettings TableSettings => fixture.ServiceProvider.GetRequiredService<PgOutboxTableSettings>();

    async Task MigrateAsync(DateTimeOffset day)
    {
        IPartitionMigrationService migration = fixture.ServiceProvider
            .GetRequiredKeyedService<IPartitionMigrationService>(OutboxScope.DefaultKey);

        var result = await migration.MigrateAsync([day], Token);
        Assert.Equal(PartitionMigrationStatus.Completed, result.Status);
    }

    async Task<(int Relations, int Indexed)> CountMsgRelationsAndIndexesAsync()
    {
        string sql = $"""
            SELECT
              count(*)::int,
              count(*) FILTER (WHERE (
                SELECT count(*) = 1 AND bool_and(i.indisprimary AND i.indisvalid
                       AND pg_get_indexdef(i.indexrelid) LIKE '%(msg_seq, tenant_id, msg_part, msg_created_at)')
                  FROM pg_index i
                 WHERE i.indrelid = c.oid))::int
              FROM pg_partition_tree('{TableSettings.GetQualifiedMsgTableName()}'::regclass) t
              JOIN pg_class c ON c.oid = t.relid;
            """;

        List<(int, int)> rows = await DataSource.ExecuteReaderListAsync(
            sql, r => (r.GetInt32(0), r.GetInt32(1)), Token);

        return rows[0];
    }

    /// <summary>Diagnostics: every msg relation with the index definitions attached to it.</summary>
    async Task<string> DescribeMsgRelationsAsync()
    {
        string sql = $"""
            SELECT c.relname || ' [' || c.relkind::text || '] -> ' ||
                   COALESCE((SELECT string_agg(pg_get_indexdef(i.indexrelid), ' | ')
                               FROM pg_index i WHERE i.indrelid = c.oid), '<none>')
              FROM pg_partition_tree('{TableSettings.GetQualifiedMsgTableName()}'::regclass) t
              JOIN pg_class c ON c.oid = t.relid
             ORDER BY c.relname;
            """;

        List<string> rows = await DataSource.ExecuteReaderListAsync(sql, r => r.GetString(0), Token);
        return string.Join("\n", rows);
    }

    [Fact]
    public async Task Migration_CreatesOnlySequencePrimaryKey_OnTheRootAndOnEveryPartition()
    {
        await MigrateAsync(Day);

        long legacyColumns = await DataSource.ExecuteReaderFirstAsync<long>($"""
            SELECT count(*) FROM pg_attribute
            WHERE attrelid IN ('{TableSettings.GetQualifiedMsgTableName()}'::regclass,
                               '{TableSettings.GetQualifiedTaskTableName()}'::regclass)
              AND attname = 'msg_id' AND NOT attisdropped
            """, Token);
        Assert.Equal(0, legacyColumns);

        // The migration for `Day`
        //    builds root → tenant → part → day leaf, so there is more than the root to check.
        var (relations, indexed) = await CountMsgRelationsAndIndexesAsync();
        Assert.True(relations >= 4, $"expected root + tenant + part + day leaf, got {relations}");
        Assert.True(relations == indexed,
            $"relations={relations} indexed={indexed}\n{await DescribeMsgRelationsAsync()}");
    }

    [Fact]
    public async Task PartitionCreatedAfterTheIndex_InheritsIt()
    {
        await MigrateAsync(Day);
        var (before, indexedBefore) = await CountMsgRelationsAndIndexesAsync();
        Assert.True(before == indexedBefore,
            $"relations={before} indexed={indexedBefore}\n{await DescribeMsgRelationsAsync()}");

        // A new day's leaf is created by a migration that runs long after the index exists. The
        // index lives on the root, so PostgreSQL attaches it to the new partition automatically —
        // this is the property that keeps a daily rollover from reintroducing the Seq Scan.
        await MigrateAsync(Day.AddDays(1));

        var (after, indexedAfter) = await CountMsgRelationsAndIndexesAsync();
        Assert.True(after > before, $"expected a new leaf partition, {before} -> {after}");
        Assert.True(after == indexedAfter,
            $"relations={after} indexed={indexedAfter}\n{await DescribeMsgRelationsAsync()}");
    }

    private sealed class NoopConsumer : IBatchConsumer<TestMessage>
    {
        public ValueTask ConsumeAsync(
            OutboxConsumerSettings settings,
            OutboxMessageFilter filter,
            ReadOnlyMemory<IOutboxContextOperations<TestMessage>> messages,
            CancellationToken cancellationToken)
            => ValueTask.CompletedTask;
    }
}
