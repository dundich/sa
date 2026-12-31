using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Sa.Data.PostgreSql.Fixture;
using Sa.Outbox.Delivery;
using Sa.Outbox.Partitional;
using Sa.Outbox.PlugServices;
using Sa.Outbox.PostgreSql;
using Sa.Outbox.PostgreSql.Commands;
using Sa.Outbox.PostgreSql.Configuration;
using Sa.Outbox.PostgreSql.Partitional;
using Sa.Outbox.PostgreSql.SqlBuilder;
using Sa.Outbox.PostgreSql.Tracking;
using Sa.Outbox.Publication;

namespace Sa.Outbox.PostgreSqlTests.Tracking;

/// <summary>
/// The PostgreSQL backlog probe behind the OpenTelemetry gauges: the same rentability rules as the
/// delivery loop (status set, lookback, batching window), terminal outcomes excluded, and a lazily
/// created task table treated as "no backlog" rather than an error.
/// </summary>
public class PgOutboxBacklogProbeTests(PgOutboxBacklogProbeTests.Fixture fixture)
    : IClassFixture<PgOutboxBacklogProbeTests.Fixture>
{
    private const string Schema = "backlog";
    private const int TenantId = 1;
    private const string Group = "g_backlog";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>Defers every message: the task row is created and stays non-terminal.</summary>
    private sealed class PostponingConsumer : IBatchConsumer<TestMessage>
    {
        public ValueTask ConsumeAsync(
            OutboxConsumerSettings settings,
            OutboxMessageFilter filter,
            ReadOnlyMemory<IOutboxContextOperations<TestMessage>> messages,
            CancellationToken cancellationToken)
        {
            foreach (IOutboxContextOperations<TestMessage> message in messages.Span)
            {
                message.Postpone(TimeSpan.Zero, "later");
            }

            return ValueTask.CompletedTask;
        }
    }

    public class Fixture : PgDataSourceFixture<IDeliveryProcessor>
    {
        public Fixture() : base()
        {
            Services
                .AddSaOutbox(builder => builder
                    .WithTenants((_, tenants) => tenants.WithTenantIds(TenantId))
                    .WithMetadata((_, metadata) => metadata.AddMetadata<TestMessage>(
                        "backlog",
                        message => message.PayloadId,
                        message => message.TraceId))
                    .WithDeliveries(deliveries =>
                        deliveries.AddBatchConsumer<PostponingConsumer, TestMessage>(Group, (_, settings) =>
                        {
                            settings
                                .WithNoBatchingWindow()
                                .WithSingleIteration()
                                .WithMaxBatchSize(32);
                        })))
                .AddSaOutboxUsingPostgreSql(configuration => configuration
                    .WithDataSource(b => b.Options(o => o.Configure(connection => connection.ConnectionString = ConnectionString)))
                    .WithMessageSerializer(_ => OutboxMessageSerializer.Instance)
                    .WithOutboxSettings((_, pg) => pg.TableSettings.WithSchema(Schema)));
        }

        public OutboxConsumerSettings ConsumerSettings
            => TestValue.Required(ServiceProvider.GetRequiredService<IOutboxConsumerManager>().GetSettings(Group));
    }

    private IOutboxBacklogProbe Probe =>
        fixture.ServiceProvider.GetRequiredKeyedService<IOutboxBacklogProbe>(OutboxScope.DefaultKey);

    /// <summary>The same probe the provider registers, with the partitional support under test.</summary>
    private PgOutboxBacklogProbe ProbeWith(
        IOutboxPartitionalSupport? partitionalSupport,
        PgOutboxBacklogSettings? backlogSettings = null)
        => new(
            fixture.DataSource,
            fixture.ServiceProvider.GetRequiredKeyedService<SqlOutboxBuilder>(OutboxScope.DefaultKey),
            fixture.ServiceProvider.GetRequiredKeyedService<PgOutboxStorageTablesProbe>(OutboxScope.DefaultKey),
            partitionalSupport,
            backlogSettings);

    /// <summary>Stands in for the provider's partitional support: a fixed tenant list.</summary>
    private sealed class FixedTenants(params int[] tenantIds) : IOutboxPartitionalSupport
    {
        public ValueTask<int[]> GetTenantIdsAsync(CancellationToken cancellationToken) => new(tenantIds);

        public Task<IReadOnlyCollection<OutboxTenantPartPair>> GetMsgParts(CancellationToken cancellationToken)
            => Task.FromResult<IReadOnlyCollection<OutboxTenantPartPair>>([]);

        public Task<IReadOnlyCollection<OutboxTenantPartPair>> GetTaskParts(CancellationToken cancellationToken)
            => Task.FromResult<IReadOnlyCollection<OutboxTenantPartPair>>([]);
    }

    private PgOutboxTableSettings TableSettings =>
        fixture.ServiceProvider.GetRequiredService<PgOutboxTableSettings>();

    private string TaskTable => TableSettings.GetQualifiedTaskTableName();

    [Fact]
    public async Task BacklogCountsOnlyTheRegisteredPartAndType()
    {
        await ClearTasksAsync();
        await PublishAsync("route-ok", "route-part", "route-type");
        await ProcessAsync();
        await SetTasksAsync(0, 120, "route-");
        var t = TableSettings.TaskQueue.Fields;
        await fixture.DataSource.ExecuteNonQueryAsync($"""
            UPDATE {TaskTable} SET {t.MsgPart} = 'previous' WHERE {t.MsgPayloadId} = 'route-part';
            UPDATE {TaskTable} SET {t.MsgPayloadType} = {t.MsgPayloadType} + 1 WHERE {t.MsgPayloadId} = 'route-type';
            """, Ct);

        var probe = Assert.IsType<PgOutboxBacklogProbe>(Probe);
        Assert.False(probe.DetectTenantsFromMessages);
        Assert.Equal(1, Assert.Single(await probe.GetBacklogAsync([Target()], Ct)).ReadyCount);
        Assert.Equal(1, Assert.Single(await probe.ByTenantAsync([Target()], Ct)).Entry.ReadyCount);
        Assert.Equal(3, Assert.Single(await ProbeWith(new FixedTenants(TenantId)).GetBacklogAsync([Target()], Ct)).ReadyCount);
    }

    [Fact]
    public async Task AutomaticTenantDiscoverySkipsConflictingMessageDdl()
    {
        await using var services = TestOutboxHost.Build(fixture.ConnectionString, Schema);
        var probe = Assert.IsType<PgOutboxBacklogProbe>(
            services.GetRequiredKeyedService<IOutboxBacklogProbe>(OutboxScope.DefaultKey));
        await ClearTasksAsync();
        await PublishAsync("detect-ready");
        await ProcessAsync();
        await SetTasksAsync(0, 120, "detect-");
        await using var tx = await fixture.DataSource.BeginTransactionAsync(Ct);
        await using var cmd = new NpgsqlCommand(
            $"LOCK TABLE {TableSettings.GetQualifiedMsgTableName()} IN ACCESS EXCLUSIVE MODE", tx.Connection, tx.Transaction);
        await cmd.ExecuteNonQueryAsync(Ct);
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        limit.CancelAfter(TimeSpan.FromSeconds(5));
        var error = await Assert.ThrowsAsync<PostgresException>(
            () => probe.GetBacklogAsync([Target()], limit.Token).AsTask());
        Assert.Equal(PostgresErrorCodes.LockNotAvailable, error.SqlState);
        await tx.RollbackAsync(Ct);
        Assert.Equal(1, Assert.Single(await probe.ByTenantAsync([Target()], Ct)).Entry.ReadyCount);
    }

    [Fact]
    public async Task ReportsReadyTasksAndTheOldestAge()
    {
        await ClearTasksAsync();

        await PublishAsync("ready-1", "ready-2");
        await ProcessAsync();
        await SetTasksAsync(lockExpiresOn: 0, ageSeconds: 120, payloadPrefix: "ready-");

        IReadOnlyList<OutboxBacklogEntry> entries = await Probe.GetBacklogAsync([Target()], Ct);

        OutboxBacklogEntry entry = Assert.Single(entries);

        Assert.Equal(Group, entry.ConsumerGroup);
        Assert.Equal(2, entry.ReadyCount);
        Assert.InRange(entry.OldestAge, TimeSpan.FromSeconds(110), TimeSpan.FromSeconds(180));
    }

    [Fact]
    public async Task GroupedTenantBacklog_ReturnsZerosAndSkipsConflictingDdl()
    {
        await ClearTasksAsync();
        await PublishAsync("tenant-ready");
        await ProcessAsync();
        await SetTasksAsync(lockExpiresOn: 0, ageSeconds: 120, payloadPrefix: "tenant-");
        var probe = ProbeWith(new FixedTenants(TenantId, 42));
        var entries = await probe.ByTenantAsync([Target()], Ct);
        Assert.Equal(1, Assert.Single(entries, row => row.Tenant == TenantId).Entry.ReadyCount);
        Assert.Equal(0, Assert.Single(entries, row => row.Tenant == 42).Entry.ReadyCount);

        await using var tx = await fixture.DataSource.BeginTransactionAsync(Ct);
        await using var cmd = new NpgsqlCommand($"LOCK TABLE {TaskTable} IN ACCESS EXCLUSIVE MODE", tx.Connection, tx.Transaction);
        await cmd.ExecuteNonQueryAsync(Ct);
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        limit.CancelAfter(TimeSpan.FromSeconds(5));
        var error = await Assert.ThrowsAsync<PostgresException>(() => probe.ByTenantAsync([Target()], limit.Token));
        Assert.Equal(PostgresErrorCodes.LockNotAvailable, error.SqlState);
        await tx.RollbackAsync(Ct);
        Assert.Equal(1, Assert.Single(await probe.GetBacklogAsync([Target()], Ct)).ReadyCount);
    }

    [Fact]
    public async Task IgnoresTerminalTasks()
    {
        await ClearTasksAsync();

        await PublishAsync("terminal");
        await ProcessAsync();
        await SetTasksAsync(lockExpiresOn: 0, ageSeconds: 0, payloadPrefix: "terminal");
        await fixture.DataSource.ExecuteNonQueryAsync(
            $"""
            UPDATE {TaskTable}
            SET {TableSettings.TaskQueue.Fields.DeliveryStatusCode} = {(int)DeliveryStatusCode.Ok}
            WHERE {TableSettings.TaskQueue.Fields.MsgPayloadId} = @payload
            """,
            [new NpgsqlParameter("payload", "terminal")],
            Ct);

        IReadOnlyList<OutboxBacklogEntry> entries = await Probe.GetBacklogAsync([Target()], Ct);

        OutboxBacklogEntry entry = Assert.Single(entries);
        Assert.Equal(0, entry.ReadyCount);
        Assert.Equal(TimeSpan.Zero, entry.OldestAge);
    }

    [Fact]
    public async Task AppliesTheGroupsLookbackInsteadOfAFixedWindow()
    {
        await ClearTasksAsync();

        await PublishAsync("stale");
        await ProcessAsync();

        // Two days old: outside a lookback measured from the start of today, inside a three-day one.
        await SetTasksAsync(lockExpiresOn: 0, ageSeconds: 2 * 24 * 3600 + 3600, payloadPrefix: "stale");

        // Outside a one-minute lookback: the group would never rent it, so it is not backlog.
        OutboxBacklogEntry outside = Assert.Single(
            await Probe.GetBacklogAsync([Target(lookback: TimeSpan.FromMinutes(1))], Ct));

        Assert.Equal(0, outside.ReadyCount);

        // The same row is back in scope once the target widens the window.
        OutboxBacklogEntry inside = Assert.Single(
            await Probe.GetBacklogAsync([Target(lookback: TimeSpan.FromDays(3))], Ct));

        Assert.Equal(1, inside.ReadyCount);
    }

    [Fact]
    public async Task ReportsAZeroEntryPerGroupWhenTheTaskTableDoesNotExistYet()
    {
        // A schema nothing has ever created: the task table is lazily created on the first
        // consumer-group load, so a fresh deployment must read as "empty", not as "no series".
        PgOutboxTableSettings settings = new() { DatabaseSchemaName = "backlog_missing" };
        var sql = new SqlOutboxBuilder(settings);

        var probe = new PgOutboxBacklogProbe(
            fixture.DataSource,
            sql,
            new PgOutboxStorageTablesProbe(fixture.DataSource, sql, settings),
            new FixedTenants(TenantId));

        var byTenant = await probe.ByTenantAsync([Target()], Ct);
        Assert.Equal((TenantId, new OutboxBacklogEntry(Group, 0, TimeSpan.Zero)), Assert.Single(byTenant));

        IReadOnlyList<OutboxBacklogEntry> entries = await probe.GetBacklogAsync([Target()], Ct);

        OutboxBacklogEntry entry = Assert.Single(entries);
        Assert.Equal(Group, entry.ConsumerGroup);
        Assert.Equal(0, entry.ReadyCount);
        Assert.Equal(TimeSpan.Zero, entry.OldestAge);
    }

    [Fact]
    public async Task ReportsAZeroEntryPerGroupWhenTheSchemaDoesNotExistYet()
    {
        // Auto-detect reads __msg$ before the task table is checked, so a schema that has never
        // been created (or was dropped under a live process) surfaces as invalid_schema_name there.
        // It must still read as an empty queue, not fail the probe.
        PgOutboxTableSettings settings = new() { DatabaseSchemaName = "backlog_missing_schema" };
        var sql = new SqlOutboxBuilder(settings);
        var probe = new PgOutboxBacklogProbe(
            fixture.DataSource,
            sql,
            new PgOutboxStorageTablesProbe(fixture.DataSource, sql, settings),
            new SelectingTenants(new SelectTenantCommand(fixture.DataSource, sql)));

        IReadOnlyList<OutboxBacklogEntry> entries = await probe.GetBacklogAsync([Target()], Ct);

        OutboxBacklogEntry entry = Assert.Single(entries);
        Assert.Equal(Group, entry.ConsumerGroup);
        Assert.Equal(0, entry.ReadyCount);
        Assert.Equal(TimeSpan.Zero, entry.OldestAge);
    }

    [Fact]
    public async Task ReportsAZeroEntryPerGroupWhenTheProviderHasNoTenants()
    {
        // No tenant detector: the delivery loop rents nothing, so the probe reports the group as
        // empty instead of dropping its series.
        PgOutboxBacklogProbe probe = ProbeWith(partitionalSupport: null);

        IReadOnlyList<OutboxBacklogEntry> entries = await probe.GetBacklogAsync([Target()], Ct);

        OutboxBacklogEntry entry = Assert.Single(entries);
        Assert.Equal(Group, entry.ConsumerGroup);
        Assert.Equal(0, entry.ReadyCount);
    }

    /// <summary>Runs the real auto-detect command, like the provider's tenant support does.</summary>
    private sealed class SelectingTenants(SelectTenantCommand command) : IOutboxPartitionalSupport
    {
        public async ValueTask<int[]> GetTenantIdsAsync(CancellationToken cancellationToken)
            => [.. await command.ExecuteAsync(cancellationToken)];

        public Task<IReadOnlyCollection<OutboxTenantPartPair>> GetMsgParts(CancellationToken cancellationToken)
            => Task.FromResult<IReadOnlyCollection<OutboxTenantPartPair>>([]);

        public Task<IReadOnlyCollection<OutboxTenantPartPair>> GetTaskParts(CancellationToken cancellationToken)
            => Task.FromResult<IReadOnlyCollection<OutboxTenantPartPair>>([]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task HonoursTheConfiguredMaxTaskAge(bool replay)
    {
        await ClearTasksAsync();

        await PublishAsync("capped");
        await ProcessAsync();
        await SetTasksAsync(lockExpiresOn: 0, ageSeconds: 2 * 3600, payloadPrefix: "capped");

        if (replay)
        {
            await fixture.DataSource.ExecuteNonQueryAsync(
                $"UPDATE {TaskTable} SET parent_task_id=1 WHERE msg_payload_id='capped'", Ct);
        }

        // Two hours old against a one-hour limit: too old to count, so the gauge must not report it.
        // This is the documented trade-off of the option.
        OutboxBacklogEntry capped = Assert.Single(await ProbeWith(
                new FixedTenants(TenantId),
                new PgOutboxBacklogSettings { MaxTaskAge = TimeSpan.FromHours(1) })
            .GetBacklogAsync([Target(lookback: TimeSpan.FromDays(3))], Ct));

        Assert.Equal(0, capped.ReadyCount);

        // The same row is counted again once the limit is gone.
        OutboxBacklogEntry uncapped = Assert.Single(await ProbeWith(new FixedTenants(TenantId))
            .GetBacklogAsync([Target(lookback: TimeSpan.FromDays(3))], Ct));

        Assert.Equal(1, uncapped.ReadyCount);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReportsZerosWhenTheTaskTableIsDroppedAfterTheFirstMeasurement(bool perTenant)
    {
        // A schema of its own: the shared `backlog` schema is what the other tests measure, and this
        // one drops its table on purpose.
        string schema = perTenant ? "backlog_drop_tenant" : "backlog_drop";
        PgOutboxTableSettings settings = new() { DatabaseSchemaName = schema };
        var sql = new SqlOutboxBuilder(settings);

        await fixture.DataSource.ExecuteNonQueryAsync($"DROP SCHEMA IF EXISTS {schema} CASCADE", Ct);
        await fixture.DataSource.ExecuteNonQueryAsync(
            $"""
            CREATE SCHEMA {schema};
            CREATE TABLE {settings.GetQualifiedMsgTableName()} (msg_seq bigint);
            CREATE TABLE {settings.GetQualifiedTaskTableName()} (
              {settings.TaskQueue.Fields.TaskId} bigserial,
              {settings.TaskQueue.Fields.ParentTaskId} bigint,
              {settings.TaskQueue.Fields.MsgPart} text,
              {settings.TaskQueue.Fields.MsgPayloadType} bigint,
              {settings.TaskQueue.Fields.MsgSeq} bigint,
              {settings.TaskQueue.Fields.TenantId} integer NOT NULL,
              {settings.TaskQueue.Fields.ConsumerGroup} text NOT NULL,
              {settings.TaskQueue.Fields.MsgCreatedAt} bigint NOT NULL DEFAULT 0,
              {settings.TaskQueue.Fields.TaskCreatedAt} bigint NOT NULL DEFAULT 0,
              {settings.TaskQueue.Fields.DeliveryStatusCode} integer NOT NULL DEFAULT 0,
              {settings.TaskQueue.Fields.TaskLockExpiresOn} bigint NOT NULL DEFAULT 0
            )
            """,
            Ct);

        var probe = new PgOutboxBacklogProbe(
            fixture.DataSource,
            sql,
            new PgOutboxStorageTablesProbe(fixture.DataSource, sql, settings),
            new FixedTenants(TenantId));

        // The first read confirms the table, so the probe now remembers "the task table exists".
        Assert.Equal(0, Assert.Single(await probe.GetBacklogAsync([Target()], Ct)).ReadyCount);

        await fixture.DataSource.ExecuteNonQueryAsync($"DROP SCHEMA {schema} CASCADE", Ct);

        // That confirmation is stale now. Without the storage probe's retry every refresh from here on
        // fails with 42P01 and the gauges freeze on their last sample; a table that is really gone must
        // read as "nothing to rent", exactly like one that was never created.
        if (perTenant)
        {
            var byTenant = await probe.ByTenantAsync([Target()], Ct);
            Assert.Equal((TenantId, new OutboxBacklogEntry(Group, 0, TimeSpan.Zero)), Assert.Single(byTenant));
        }
        OutboxBacklogEntry entry = Assert.Single(await probe.GetBacklogAsync([Target()], Ct));

        Assert.Equal(0, entry.ReadyCount);
        Assert.Equal(TimeSpan.Zero, entry.OldestAge);
    }

    private OutboxBacklogTarget Target(TimeSpan? lookback = null)
        => new(
            Group,
            lookback ?? fixture.ConsumerSettings.LookbackInterval,
            fixture.ConsumerSettings.BatchingWindow);

    private async Task PublishAsync(params string[] payloadIds)
    {
        ulong published = await fixture.ServiceProvider
            .GetRequiredService<IOutboxMessagePublisher>()
            .PublishBatchAsync(
                [.. payloadIds.Select(id => new TestMessage
                {
                    PayloadId = id,
                    Content = id,
                    TenantId = TenantId,
                })],
                message => message.TenantId,
                Ct);

        Assert.Equal((ulong)payloadIds.Length, published);
    }

    private Task ProcessAsync()
        => fixture.Sub.ProcessMessages<TestMessage>(fixture.ConsumerSettings, Ct);

    private async Task ClearTasksAsync()
    {
        // The task table is created lazily on the first delivery, so the very first test of the
        // class runs before it exists. to_regclass answers that without a failed statement.
        bool exists = await fixture.DataSource.ExecuteScalarTypedAsync<bool>(
            "SELECT to_regclass(@name) IS NOT NULL",
            command => command.Parameters.Add(new NpgsqlParameter("name", $"{Schema}.outbox")),
            Ct);

        if (!exists) return;

        await fixture.DataSource.ExecuteNonQueryAsync(
            $"""
            DELETE FROM {TaskTable}
            WHERE {TableSettings.TaskQueue.Fields.TenantId} = @tenant
              AND {TableSettings.TaskQueue.Fields.ConsumerGroup} = @group
            """,
            [
                new NpgsqlParameter("tenant", TenantId),
                new NpgsqlParameter("group", Group),
            ],
            Ct);
    }

    /// <summary>
    /// Makes the group's tasks rentable immediately and backdates their message time, so one
    /// assertion can see both the ready count and a known age.
    /// </summary>
    private Task SetTasksAsync(long lockExpiresOn, long ageSeconds, string payloadPrefix)
        => fixture.DataSource.ExecuteNonQueryAsync(
            $"""
            UPDATE {TaskTable}
            SET {TableSettings.TaskQueue.Fields.TaskLockExpiresOn} = @lock,
                {TableSettings.TaskQueue.Fields.MsgCreatedAt} =
                    EXTRACT(EPOCH FROM NOW())::bigint - @age
            WHERE {TableSettings.TaskQueue.Fields.TenantId} = @tenant
              AND {TableSettings.TaskQueue.Fields.ConsumerGroup} = @group
              AND {TableSettings.TaskQueue.Fields.MsgPayloadId} LIKE @prefix
            """,
            [
                new NpgsqlParameter("lock", lockExpiresOn),
                new NpgsqlParameter("age", ageSeconds),
                new NpgsqlParameter("tenant", TenantId),
                new NpgsqlParameter("group", Group),
                new NpgsqlParameter("prefix", $"{payloadPrefix}%"),
            ],
            Ct);
}
