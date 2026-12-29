using Microsoft.Extensions.DependencyInjection;
using Sa.Data.PostgreSql;
using Sa.Data.PostgreSql.Fixture;
using Sa.Outbox.Delivery;
using Sa.Outbox.PlugServices;
using Sa.Outbox.PostgreSql;
using Sa.Outbox.PostgreSql.Configuration;
using Sa.Outbox.PostgreSql.Tracking;
using Sa.Outbox.Publication;
using Sa.Partitional.PostgreSql;

namespace Sa.Outbox.PostgreSqlTests;

public sealed class PgTraceSchemaTests(PgTraceSchemaTests.Fixture fixture)
    : IClassFixture<PgTraceSchemaTests.Fixture>
{
    private const string Schema = "trace_schema";
    private const int TenantId = 1;
    private const string PartName = "trace_schema";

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
                        deliveries.AddBatchConsumer<NoopConsumer, TestMessage>("trace_schema_group",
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

    [Fact]
    public async Task FreshSchema_SupportsTracingAndRepeatedInitialization()
    {
        await MigrateAsync();
        await MigrateAsync();

        Guid traceId = Guid.CreateVersion7();
        string payloadId = "tracked";

        await Publisher.PublishBatchAsync(
            [new TestMessage { PayloadId = payloadId, Content = payloadId, TenantId = TenantId, TraceId = traceId }],
            TenantId,
            Token);

        PgOutboxMessageTrace trace = Assert.Single(
            await Tracker.GetByTraceIdAsync(traceId, TenantId, cancellationToken: Token));

        Assert.Equal(payloadId, trace.PayloadId);
        Assert.Equal(traceId, trace.TraceId);

        // Each provider initializes its own partition service before the scheduler starts.
        await using var producer = fixture.AutomaticProvider();
        var publisher = producer.GetRequiredService<IOutboxMessagePublisher>();
        Assert.Equal(1UL, await publisher.PublishAsync(
            new TestMessage { TenantId = TenantId, PayloadId = "auto", Content = "auto" }, TenantId, Token));
        Assert.True(producer.GetRequiredKeyedService<IPartitionMigrationService>(OutboxScope.DefaultKey)
            .OnMigrated.IsCancellationRequested);

        await using var consumer = fixture.AutomaticProvider();
        var manager = consumer.GetRequiredService<IOutboxDeliveryManager>();
        var now = DateTimeOffset.UtcNow;
        var filter = new OutboxMessageFilter
        {
            TenantId = TenantId,
            Part = PartName,
            ConsumerGroupId = "trace_schema_group",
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

        // A scheduled partition pass must leave existing columns and application triggers alone.
        string tasks = Settings.GetQualifiedTaskTableName();
        string gate = $"{Schema}.gate_{Settings.TaskQueue.TableName}";
        await DataSource.ExecuteNonQueryAsync($"""
            ALTER TABLE {Root} DROP COLUMN msg_span_id;
            CREATE FUNCTION {gate}() RETURNS trigger LANGUAGE plpgsql AS 'BEGIN RETURN NEW; END';
            CREATE TRIGGER __sa_task_gate BEFORE INSERT ON {tasks} FOR EACH ROW EXECUTE FUNCTION {gate}();
            """, Token);
        await MigrateAsync();
        var unchanged = await DataSource.ExecuteReaderListAsync($"""
            SELECT NOT EXISTS (SELECT FROM pg_attribute WHERE attrelid='{Root}'::regclass
                AND attname='msg_span_id' AND NOT attisdropped),
                EXISTS (SELECT FROM pg_trigger WHERE tgrelid='{tasks}'::regclass AND tgname='__sa_task_gate')
            """, r => (r.GetBoolean(0), r.GetBoolean(1)), Token);
        Assert.Equal((true, true), Assert.Single(unchanged));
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
