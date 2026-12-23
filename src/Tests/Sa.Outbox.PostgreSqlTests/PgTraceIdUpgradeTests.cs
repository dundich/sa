using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Sa.Data.PostgreSql;
using Sa.Data.PostgreSql.Fixture;
using Sa.Outbox.Delivery;
using Sa.Outbox.Exceptions;
using Sa.Outbox.PlugServices;
using Sa.Outbox.PostgreSql;
using Sa.Outbox.PostgreSql.Configuration;
using Sa.Outbox.PostgreSql.Tracking;
using Sa.Outbox.Publication;
using Sa.Partitional.PostgreSql;

namespace Sa.Outbox.PostgreSqlTests;

/// <summary>
/// The 0.22 upgrade path for an existing database: the message table gains <c>msg_trace_id</c> from
/// the Partitional post-hook, not from <c>CREATE TABLE</c>. These tests drive that migration
/// explicitly and pin both halves of the deployment rule:
/// <list type="number">
/// <item>before the pass, the new binary fails on <c>COPY</c> because the column is missing — the
/// column is part of every write, delivery and tracking projection, not just
/// <c>GetByTraceIdAsync</c>;</item>
/// <item>after the pass, the column exists on every relation of the message
/// hierarchy, and publishing plus the trace lookup work.</item>
/// </list>
/// </summary>
/// <remarks>
/// Exactly one <c>[Fact]</c> on purpose: the test drops <c>msg_trace_id</c> from the fixture database
/// and re-migrates it. A second test in this class could interleave with the drop, so extend this
/// test rather than adding another one.
/// </remarks>
public sealed class PgTraceIdUpgradeTests(PgTraceIdUpgradeTests.Fixture fixture)
    : IClassFixture<PgTraceIdUpgradeTests.Fixture>
{
    private const string Schema = "trace_upgrade";
    private const int TenantId = 1;
    private const string PartName = "trace_upgrade";

    /// <summary>Today (UTC midnight) — the first range leaf the fixture migrates for.</summary>
    private static readonly DateTimeOffset Day = new(DateTime.UtcNow.Date, TimeSpan.Zero);

    public sealed class Fixture : PgDataSourceFixture
    {
        public Fixture() => Configure(Services, false);

        public ServiceProvider AutomaticProvider()
        {
            var services = new ServiceCollection();
            services.AddLogging();
            Configure(services, true);
            return services.BuildServiceProvider();
        }

        private void Configure(IServiceCollection services, bool automatic)
        {
            services
                .AddSaOutbox(builder => builder
                    .WithTenants((_, tenants) => tenants.WithTenantIds(TenantId))
                    .WithMetadata((_, metadata) => metadata.AddMetadata<TestMessage>(
                        PartName,
                        m => m.PayloadId,
                        m => m.TraceId))
                    .WithDeliveries(deliveries =>
                        deliveries.AddBatchConsumer<NoopConsumer, TestMessage>("trace_upgrade_group",
                            (_, settings) => settings
                                .StartImmediately()
                                .WithMaxBatchSize(1)
                                .WithNoBatchingWindow())))
                .AddSaOutboxUsingPostgreSql(cfg =>
                {
                    cfg.WithDataSource(b => b.Options(ob => ob.Configure(o => o.ConnectionString = ConnectionString)));
                    cfg.WithMessageSerializer(_ => OutboxMessageSerializer.Instance);
                    cfg.WithOutboxSettings((_, settings) =>
                    {
                        settings.TableSettings.WithSchema(Schema);
                        settings.MigrationSettings.AsBackgroundJob = automatic;
                        settings.CleanupSettings.AsBackgroundJob = false;
                    });
                });
        }
    }

    private IPgDataSource DataSource => fixture.DataSource;

    private IOutboxMessagePublisher Publisher =>
        fixture.ServiceProvider.GetRequiredService<IOutboxMessagePublisher>();

    private IPgOutboxMessageTracker Tracker =>
        fixture.ServiceProvider.GetRequiredService<IPgOutboxMessageTracker>();

    private PgOutboxTableSettings Settings =>
        fixture.ServiceProvider.GetRequiredService<PgOutboxTableSettings>();

    private CancellationToken Token => TestContext.Current.CancellationToken;

    private string Root => Settings.GetQualifiedMsgTableName();

    private async Task MigrateAsync()
    {
        IPartitionMigrationService migration = fixture.ServiceProvider
            .GetRequiredKeyedService<IPartitionMigrationService>(OutboxScope.DefaultKey);

        var result = await migration.MigrateAsync([Day], Token);
        Assert.Equal(PartitionMigrationStatus.Completed, result.Status);
    }

    /// <summary>Drops the column from the root; PostgreSQL recurses into every partition.</summary>
    private Task DropTraceColumnAsync()
        => DataSource.ExecuteNonQueryAsync($"ALTER TABLE {Root} DROP COLUMN msg_trace_id, DROP COLUMN msg_span_id, DROP COLUMN msg_trace_flags", Token);

    private async Task<(int Relations, int WithColumn)> CountRelationsWithColumnAsync()
    {
        string sql = $"""
            SELECT
              count(*)::int,
              count(*) FILTER (WHERE EXISTS (
                SELECT 1
                  FROM pg_attribute a
                 WHERE a.attrelid = c.oid
                   AND a.attname = 'msg_trace_id'
                   AND a.attnum > 0
                   AND NOT a.attisdropped))::int
              FROM pg_partition_tree('{Root}'::regclass) t
              JOIN pg_class c ON c.oid = t.relid;
            """;

        List<(int, int)> rows = await DataSource.ExecuteReaderListAsync(
            sql, r => (r.GetInt32(0), r.GetInt32(1)), Token);

        return rows[0];
    }

    [Fact]
    public async Task ExistingSchema_GainsTheColumn_AndPublishingWorksAfterTheMigrationPass()
    {
        await MigrateAsync();

        // Simulate the 0.21 schema: the root exists, partitions exist, the trace column does not.
        await DropTraceColumnAsync();

        var (relationsBefore, columnBefore) = await CountRelationsWithColumnAsync();
        Assert.True(relationsBefore > 1, $"expected root + partitions, got {relationsBefore}");
        Assert.Equal(0, columnBefore);

        // The new binaries write the column unconditionally. Without the migration pass this is a
        // real failure on COPY, not merely a missing lookup — the deployment note in the readme.
        OutboxPublishException failure = await Assert.ThrowsAsync<OutboxPublishException>(async () =>
            await Publisher.PublishBatchAsync(
                [new TestMessage { PayloadId = "before_upgrade", Content = "before_upgrade", TenantId = TenantId, TraceId = Guid.CreateVersion7() }],
                TenantId,
                Token));

        PostgresException inner = Assert.IsType<PostgresException>(failure.InnerException);
        Assert.Equal(PostgresErrorCodes.UndefinedColumn, inner.SqlState);

        // The same idempotent post-hook the scheduled job runs on every pass.
        await MigrateAsync();

        var (relationsAfter, columnAfter) = await CountRelationsWithColumnAsync();
        Assert.Equal(relationsAfter, columnAfter);
        Assert.True(relationsAfter >= relationsBefore);

        // Publishing and the lookup the feature exists for both work after the pass.
        Guid traceId = Guid.CreateVersion7();
        string payloadId = "after_upgrade";

        await Publisher.PublishBatchAsync(
            [new TestMessage { PayloadId = payloadId, Content = payloadId, TenantId = TenantId, TraceId = traceId }],
            TenantId,
            Token);

        PgOutboxMessageTrace trace = Assert.Single(
            await Tracker.GetByTraceIdAsync(traceId, TenantId, cancellationToken: Token));

        Assert.Equal(payloadId, trace.PayloadId);
        Assert.Equal(traceId, trace.TraceId);

        // A fresh provider must upgrade an existing schema even before the scheduler starts.
        await DropTraceColumnAsync();
        await using var producer = fixture.AutomaticProvider();
        var publisher = producer.GetRequiredService<IOutboxMessagePublisher>();
        Assert.Equal(1UL, await publisher.PublishAsync(
            new TestMessage { TenantId = TenantId, PayloadId = "auto", Content = "auto" }, TenantId, Token));
        Assert.True(producer.GetRequiredKeyedService<IPartitionMigrationService>(OutboxScope.DefaultKey)
            .OnMigrated.IsCancellationRequested);

        await DropTraceColumnAsync();
        await using var consumer = fixture.AutomaticProvider();
        var manager = consumer.GetRequiredService<IOutboxDeliveryManager>();
        var now = DateTimeOffset.UtcNow;
        var filter = new OutboxMessageFilter
        {
            TenantId = TenantId,
            Part = PartName,
            ConsumerGroupId = "trace_upgrade_group",
            PayloadType = nameof(TestMessage),
            TransactId = Guid.CreateVersion7().ToString("N"),
            FromDate = now.AddDays(-1),
            ToDate = now,
            NowDate = now
        };
        var buffer = new IOutboxContextOperations<TestMessage>[1];
        Assert.Equal(1, await manager.RentDelivery<TestMessage>(buffer, TimeSpan.FromSeconds(30), filter, Token));
        Assert.True(consumer.GetRequiredKeyedService<IPartitionMigrationService>(OutboxScope.DefaultKey)
            .OnMigrated.IsCancellationRequested);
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
