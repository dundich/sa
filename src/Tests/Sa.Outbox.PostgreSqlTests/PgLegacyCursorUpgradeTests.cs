using Microsoft.Extensions.DependencyInjection;
using Sa.Data.PostgreSql;
using Sa.Data.PostgreSql.Fixture;
using Sa.Outbox.Delivery;
using Sa.Outbox.IdGen;
using Sa.Outbox.PostgreSql;
using Sa.Outbox.PostgreSql.Configuration;
using Sa.Outbox.PostgreSql.Services;
using Sa.Outbox.PostgreSql.SqlBuilder;
using Sa.Outbox.Publication;
using Sa.Partitional.PostgreSql;

namespace Sa.Outbox.PostgreSqlTests;

/// <summary>
/// Automatic translation of a pre-C2 UUID consumption cursor into the live <c>msg_seq</c> cursor,
/// performed by the migration post-hook.
/// </summary>
/// <remarks>
/// The schema statements only add columns (<c>group_offset_seq BIGINT DEFAULT 0</c>); without the
/// data step a populated deployment would start every group at 0 and replay its whole history. The
/// translation is guarded by <c>group_offset_seq = 0 AND group_offset &lt;&gt; empty</c>, so it does
/// work only while a legacy cursor is still untranslated — the same pass on a fresh or already
/// upgraded database matches no rows.
///
/// The translation is conservative: it takes the minimum <c>msg_seq</c> among the messages the old
/// binaries had <em>not</em> yet materialized and steps one below it. A message with a higher
/// <c>msg_id</c> but a lower <c>msg_seq</c> (backdated/skewed clocks and concurrent commits) is
/// therefore still delivered; already-processed messages may be delivered again, which the
/// at-least-once contract allows.
/// </remarks>
public sealed class PgLegacyCursorUpgradeTests(PgLegacyCursorUpgradeTests.Fixture fixture)
    : IClassFixture<PgLegacyCursorUpgradeTests.Fixture>
{
    private const string Schema = "legacy_cursor_upgrade";
    private const string PartName = "legacy_cursor_upgrade";
    private const int OrderedTenantId = 11;
    private const int SkewedTenantId = 12;
    private const int NoSeqTenantId = 13;
    private static readonly DateTimeOffset Day = new(DateTime.UtcNow.Date, TimeSpan.Zero);

    public sealed class Fixture : PgDataSourceFixture
    {
        internal SteerableIdGenerator IdGen { get; } = new();

        public Fixture()
        {
            Services.AddSingleton<IOutboxIdGenerator>(IdGen);

            Services
                .AddSaOutbox(builder => builder
                    .WithTenants((_, tenants) => tenants.WithTenantIds(OrderedTenantId, SkewedTenantId, NoSeqTenantId))
                    .WithMetadata((_, metadata) => metadata.AddMetadata<TestMessage>(PartName, m => m.PayloadId))
                    .WithDeliveries(deliveries =>
                        deliveries.AddBatchConsumer<NoopConsumer, TestMessage>("legacy_cursor_group",
                            (_, settings) => settings
                                .StartImmediately()
                                .WithNoBatchingWindow())))
                .AddSaOutboxUsingPostgreSql(cfg =>
                {
                    cfg.WithDataSource(b => b.Options(ob => ob.Configure(o => o.ConnectionString = ConnectionString)));
                    cfg.WithMessageSerializer(_ => OutboxMessageSerializer.Instance);
                    cfg.WithOutboxSettings((_, settings) =>
                    {
                        settings.TableSettings.WithSchema(Schema);
                        settings.MigrationSettings.AsBackgroundJob = false;
                        // The translation is what these tests exercise; no scheduled job may race it.
                        settings.CleanupSettings.AsBackgroundJob = false;
                    });
                });
        }
    }

    /// <summary>Returns ids whose timestamp has nothing to do with the write moment.</summary>
    internal sealed class SteerableIdGenerator : IOutboxIdGenerator
    {
        public DateTimeOffset IdTime { get; set; } = DateTimeOffset.UtcNow;

        public Guid GenId(DateTimeOffset timestamp) => Guid.CreateVersion7(IdTime);

        public void Reset() => IdTime = DateTimeOffset.UtcNow;
    }

    private IPgDataSource DataSource => fixture.DataSource;

    private IOutboxMessagePublisher Publisher =>
        fixture.ServiceProvider.GetRequiredService<IOutboxMessagePublisher>();

    private IOutboxTaskLoader Loader =>
        fixture.ServiceProvider.GetRequiredKeyedService<IOutboxTaskLoader>(OutboxScope.DefaultKey);

    private PgOutboxTableSettings Settings =>
        fixture.ServiceProvider.GetRequiredService<PgOutboxTableSettings>();

    private SqlOutboxBuilder Sql =>
        fixture.ServiceProvider.GetRequiredKeyedService<SqlOutboxBuilder>(OutboxScope.DefaultKey);

    private CancellationToken Token => TestContext.Current.CancellationToken;

    private async Task<int> MigrateAsync()
    {
        IPartitionMigrationService migration = fixture.ServiceProvider
            .GetRequiredKeyedService<IPartitionMigrationService>(OutboxScope.DefaultKey);

        var result = await migration.MigrateAsync([Day], Token);
        Assert.Equal(PartitionMigrationStatus.Completed, result.Status);
        return result.ExecutedBatches;
    }

    /// <summary>
    /// Simulates a pre-C2 offset table: the live cursor column does not exist yet, so the row can
    /// only carry the legacy UUID cursor.
    /// </summary>
    private Task DropLiveCursorColumnAsync()
        => DataSource.ExecuteNonQueryAsync(
            $"ALTER TABLE {Settings.GetQualifiedOffsetTableName()} " +
            $"DROP COLUMN {Settings.Offset.Fields.GroupOffsetSeq}",
            Token);

    /// <summary>Simulates a pre-C2 message table: there is no database-assigned sequence column.</summary>
    private Task DropMsgSeqColumnAsync()
        => DataSource.ExecuteNonQueryAsync(
            $"ALTER TABLE {Settings.GetQualifiedMsgTableName()} " +
            $"DROP COLUMN {Settings.Message.Fields.MsgSeq}",
            Token);

    private async Task<Guid> PublishOneAsync(int tenantId, string payloadId, DateTimeOffset idTime)
    {
        fixture.IdGen.IdTime = idTime;

        ulong sent = await Publisher.PublishBatchAsync(
            [new TestMessage { PayloadId = payloadId, Content = payloadId, TenantId = tenantId }],
            tenantId,
            Token);
        Assert.Equal(1UL, sent);

        return await DataSource.ExecuteReaderFirstAsync<Guid>(
            $"SELECT {Settings.Message.Fields.MsgId} FROM {Settings.GetQualifiedMsgTableName()} " +
            $"WHERE {Settings.Message.Fields.TenantId} = {tenantId} " +
            $"AND {Settings.Message.Fields.MsgPayloadId} = '{payloadId}'",
            Token);
    }

    private async Task<Guid[]> ReadIdsOrderedBySeqAsync(int tenantId)
        => [.. await DataSource.ExecuteReaderListAsync<Guid>(
            $"SELECT {Settings.Message.Fields.MsgId} FROM {Settings.GetQualifiedMsgTableName()} " +
            $"WHERE {Settings.Message.Fields.TenantId} = {tenantId} " +
            $"ORDER BY {Settings.Message.Fields.MsgSeq}",
            r => r.GetGuid(0),
            Token)];

    private async Task<Guid[]> ReadIdsOrderedByIdAsync(int tenantId)
        => [.. await DataSource.ExecuteReaderListAsync<Guid>(
            $"SELECT {Settings.Message.Fields.MsgId} FROM {Settings.GetQualifiedMsgTableName()} " +
            $"WHERE {Settings.Message.Fields.TenantId} = {tenantId} " +
            $"ORDER BY {Settings.Message.Fields.MsgId}",
            r => r.GetGuid(0),
            Token)];

    /// <summary>
    /// Creates the task leaf the loader inserts into. The delivery pipeline normally does this
    /// before the load; these tests call the loader directly and must do it themselves.
    /// </summary>
    private async Task EnsureTaskPartitionAsync(string groupId, int tenantId)
    {
        IOutboxPartRepository parts = fixture.ServiceProvider
            .GetRequiredKeyedService<IOutboxPartRepository>(OutboxScope.DefaultKey);

        int ensured = await parts.EnsureTaskPartsAsync(
            [new OutboxPartInfo(tenantId, groupId, DateTimeOffset.UtcNow)],
            Token);

        Assert.True(ensured >= 0);
    }

    /// <summary>
    /// Simulates a pre-C2 offset row: the UUID cursor is set, the live cursor is at its default 0.
    /// The <c>group_offset_seq</c> column is deliberately not named, so the insert also works on the
    /// pre-C2 shape where the migration has not added it yet (see <see cref="DropLiveCursorColumnAsync"/>).
    /// </summary>
    private Task SeedLegacyCursorAsync(string groupId, int tenantId, Guid msgId)
        => DataSource.ExecuteNonQueryAsync(
            $"INSERT INTO {Settings.GetQualifiedOffsetTableName()} " +
            $"({Settings.Offset.Fields.ConsumerGroup}, {Settings.Offset.Fields.TenantId}, " +
            $"{Settings.Offset.Fields.GroupOffset}) " +
            $"VALUES ('{groupId}', {tenantId}, '{msgId}')",
            Token);

    private Task<long> ReadSeqAsync(Guid msgId, int tenantId)
        => DataSource.ExecuteReaderFirstAsync<long>(
            $"SELECT {Settings.Message.Fields.MsgSeq} FROM {Settings.GetQualifiedMsgTableName()} " +
            $"WHERE {Settings.Message.Fields.TenantId} = {tenantId} " +
            $"AND {Settings.Message.Fields.MsgId} = '{msgId}'",
            Token);

    private async Task<(long Seq, Guid Legacy)> ReadCursorAsync(string groupId, int tenantId)
    {
        List<(long, Guid)> rows = await DataSource.ExecuteReaderListAsync(
            $"SELECT {Settings.Offset.Fields.GroupOffsetSeq}, {Settings.Offset.Fields.GroupOffset} " +
            $"FROM {Settings.GetQualifiedOffsetTableName()} " +
            $"WHERE {Settings.Offset.Fields.ConsumerGroup} = '{groupId}' " +
            $"AND {Settings.Offset.Fields.TenantId} = {tenantId}",
            r => (r.GetInt64(0), r.GetGuid(1)),
            Token);

        Assert.Single(rows);
        return rows[0];
    }

    private OutboxMessageFilter CreateFilter(string groupId, int tenantId) => new()
    {
        TransactId = Guid.NewGuid().ToString("N"),
        ConsumerGroupId = groupId,
        PayloadType = nameof(TestMessage),
        TenantId = tenantId,
        Part = PartName,
        FromDate = DateTimeOffset.UtcNow.AddHours(-1),
        ToDate = DateTimeOffset.UtcNow.AddHours(1),
        NowDate = DateTimeOffset.UtcNow,
    };

    [Fact]
    public async Task LegacyUuidCursor_IsTranslatedByTheMigrationPass_WithoutReplayingHistory()
    {
        await MigrateAsync();

        // The DB is a fresh schema right now; drop the live cursor so the offset table is genuinely
        // pre-C2 and the next pass has to add the column and translate in the same run.
        await DropLiveCursorColumnAsync();

        const string groupId = "legacy_ordered";

        // Distinct id timestamps, published one at a time: ids inside one v7 millisecond are
        // randomized, so a batch would not give a deterministic id order.
        var baseline = DateTimeOffset.UtcNow.AddMinutes(-5);
        _ = await PublishOneAsync(OrderedTenantId, "legacy-ordered-0", baseline);
        Guid legacy = await PublishOneAsync(OrderedTenantId, "legacy-ordered-1", baseline.AddMinutes(1));
        Guid pending = await PublishOneAsync(OrderedTenantId, "legacy-ordered-2", baseline.AddMinutes(2));

        Guid[] ids = await ReadIdsOrderedBySeqAsync(OrderedTenantId);
        Assert.Equal(new[] { ids[0], legacy, pending }, ids);

        // The old binaries had materialized the first two messages; the third was still pending.
        await SeedLegacyCursorAsync(groupId, OrderedTenantId, legacy);

        // The migration pass is the only thing that translates the cursor.
        int executed = await MigrateAsync();
        Assert.True(executed > 0);

        long pendingSeq = await ReadSeqAsync(pending, OrderedTenantId);

        (long seq, Guid storedLegacy) = await ReadCursorAsync(groupId, OrderedTenantId);
        // The conservative boundary is the seq just below the first message above the legacy cursor.
        Assert.Equal(pendingSeq - 1, seq);
        // The legacy column is left untouched: old binaries may still be running during a rollout.
        Assert.Equal(legacy, storedLegacy);

        // Idempotent: a later pass finds a translated row and changes nothing.
        await MigrateAsync();
        Assert.Equal((pendingSeq - 1, legacy), await ReadCursorAsync(groupId, OrderedTenantId));

        // End to end: only the message above the translated boundary is materialized.
        await EnsureTaskPartitionAsync(groupId, OrderedTenantId);
        LoadGroupResult loaded = await Loader.LoadNewTasksAsync(
            CreateFilter(groupId, OrderedTenantId), batchSize: 100, Token);

        Assert.Equal(1, loaded.CopiedRows);
        Assert.Equal(pendingSeq, loaded.NewOffset);
    }

    [Fact]
    public async Task LegacyUuidCursor_WhenIdOrderAndSeqOrderDisagree_DoesNotSkipUnprocessedMessages()
    {
        fixture.IdGen.Reset();
        try
        {
            await MigrateAsync();

            const string groupId = "legacy_skewed";
            var skew = DateTimeOffset.UtcNow.AddHours(2);

            // Already consumed by the old binaries: seq = 1, id below the legacy cursor. It exists
            // so the translated boundary is a non-zero value, which is what proves the data step
            // actually ran (a cursor that stayed at the seeded 0 would pass a weaker assertion too).
            Guid consumed = await PublishOneAsync(SkewedTenantId, "legacy-skewed-base", skew.AddHours(-5));

            // Inserted second (seq = 2) but its id sorts above both other ids.
            Guid unprocessed = await PublishOneAsync(SkewedTenantId, "legacy-skewed-0", skew);

            // Inserted third (seq = 3) with a backdated id, i.e. below the first two.
            Guid legacy = await PublishOneAsync(SkewedTenantId, "legacy-skewed-1", skew.AddHours(-3));

            Guid[] ids = await ReadIdsOrderedBySeqAsync(SkewedTenantId);
            Guid[] idsById = await ReadIdsOrderedByIdAsync(SkewedTenantId);

            Assert.Equal(new[] { consumed, unprocessed, legacy }, ids);
            // The ordering the fixture relies on: id order differs from insertion order.
            Assert.Equal(new[] { consumed, legacy, unprocessed }, idsById);

            // The legacy cursor points at the middle id. The unprocessed message has a higher msg_id
            // but a lower msg_seq than the message the cursor came from, so a naive
            // `MAX(msg_seq) WHERE msg_id <= cursor` translation would skip it — exactly the message
            // loss this test rules out.
            await SeedLegacyCursorAsync(groupId, SkewedTenantId, legacy);

            await MigrateAsync();

            long unprocessedSeq = await ReadSeqAsync(unprocessed, SkewedTenantId);
            long legacySeq = await ReadSeqAsync(legacy, SkewedTenantId);

            // Conservative translation: the boundary is one below the first message above the legacy
            // cursor, i.e. the unprocessed message (which was written first) stays above it.
            (long seq, _) = await ReadCursorAsync(groupId, SkewedTenantId);
            Assert.Equal(unprocessedSeq - 1, seq);
            Assert.True(seq > 0, $"the translation did not run (cursor={seq})");

            await EnsureTaskPartitionAsync(groupId, SkewedTenantId);
            LoadGroupResult loaded = await Loader.LoadNewTasksAsync(
                CreateFilter(groupId, SkewedTenantId), batchSize: 100, Token);

            // Both are delivered (the processed one again, the unprocessed one for the first time).
            // Duplicates are allowed; a skip is not. The already-consumed baseline is below the
            // boundary and is not replayed.
            Assert.Equal(2, loaded.CopiedRows);
            Assert.Equal(Math.Max(unprocessedSeq, legacySeq), loaded.NewOffset);

            long tasksForUnprocessed = await DataSource.ExecuteReaderFirstAsync<long>(
                $"SELECT COUNT(*) FROM {Settings.GetQualifiedTaskTableName()} " +
                $"WHERE {Settings.TaskQueue.Fields.ConsumerGroup} = '{groupId}' " +
                $"AND {Settings.TaskQueue.Fields.TenantId} = {SkewedTenantId} " +
                $"AND {Settings.TaskQueue.Fields.MsgId} = '{unprocessed}'",
                Token);

            Assert.Equal(1, tasksForUnprocessed);

            long tasksForConsumed = await DataSource.ExecuteReaderFirstAsync<long>(
                $"SELECT COUNT(*) FROM {Settings.GetQualifiedTaskTableName()} " +
                $"WHERE {Settings.TaskQueue.Fields.ConsumerGroup} = '{groupId}' " +
                $"AND {Settings.TaskQueue.Fields.TenantId} = {SkewedTenantId} " +
                $"AND {Settings.TaskQueue.Fields.MsgId} = '{consumed}'",
                Token);

            Assert.Equal(0, tasksForConsumed);
        }
        finally
        {
            fixture.IdGen.Reset();
        }
    }

    [Fact]
    public async Task Translation_IsANoOpWithoutTheSeqColumn_AndRunsOnTheNextPass()
    {
        await MigrateAsync();

        const string groupId = "legacy_no_seq";
        var baseline = DateTimeOffset.UtcNow.AddMinutes(-5);

        // The pre-C2 message table has no msg_seq at all. The publisher's COPY column list does not
        // name it (the database assigns the value), so publishing works against that shape.
        await DropMsgSeqColumnAsync();
        Guid consumed = await PublishOneAsync(NoSeqTenantId, "legacy-no-seq-0", baseline);
        Guid pending = await PublishOneAsync(NoSeqTenantId, "legacy-no-seq-1", baseline.AddMinutes(1));

        await SeedLegacyCursorAsync(groupId, NoSeqTenantId, consumed);

        // The message table's batch normally runs before the offset table's, so the guard matters
        // when that batch fails and the offset-table batch still runs: the hook has to be a no-op
        // instead of a "column does not exist" failure. Executing it directly pins that branch.
        await DataSource.ExecuteNonQueryAsync(Sql.SqlTranslateLegacyCursors, Token);
        Assert.Equal(0L, (await ReadCursorAsync(groupId, NoSeqTenantId)).Seq);

        // The next migration pass adds the column and translates in the same run.
        await MigrateAsync();

        long pendingSeq = await ReadSeqAsync(pending, NoSeqTenantId);
        Assert.True(pendingSeq > 1, $"the backfill did not order the messages (pending seq={pendingSeq})");
        Assert.Equal(pendingSeq - 1, (await ReadCursorAsync(groupId, NoSeqTenantId)).Seq);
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
