using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Sa.Data.PostgreSql;
using Sa.Data.PostgreSql.Fixture;
using Sa.Outbox.Delivery;
using Sa.Outbox.PostgreSql;
using Sa.Outbox.PostgreSql.Configuration;
using Sa.Outbox.PostgreSql.SqlBuilder;
using Sa.Outbox.PostgreSql.Tracking;
using Sa.Outbox.Publication;

namespace Sa.Outbox.PostgreSqlTests.Tracking;

/// <summary>
/// Verifies the read-only tracking surface against the real storage: the message row, one state per
/// retained task, the exception detail from <c>__error$</c> and the attempt
/// timeline from <c>__log$</c>.
/// </summary>
public class PgOutboxMessageTrackerTests(PgOutboxMessageTrackerTests.Fixture fixture)
    : IClassFixture<PgOutboxMessageTrackerTests.Fixture>
{
    private const string Schema = "tracking";
    private const int TenantId = 1;

    private static readonly PermanentException s_permanent = new("boom");

    /// <summary>What each consumed message saw as <see cref="IOutboxContext.TraceId"/>.</summary>
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, Guid> s_seenTraceIds
        = new(StringComparer.Ordinal);

    private sealed class PermanentException(string message) : Exception(message);

    private enum PlanKind
    {
        Ok,
        Retry,
        Error,
    }

    private readonly record struct Plan(PlanKind Kind, TimeSpan Delay)
    {
        public void Apply(IOutboxContextOperations<TestMessage> message)
        {
            switch (Kind)
            {
                case PlanKind.Ok: message.Ok("ok"); break;
                case PlanKind.Retry: message.Retry(Delay, "retry"); break;
                case PlanKind.Error: message.Error501(s_permanent, "permanent"); break;
                default: message.Ok("ok"); break;
            }
        }
    }

    private static class Plans
    {
        private static readonly Dictionary<string, Plan> s_plans = [];

        public static void Set(string payloadId, Plan plan)
        {
            lock (s_plans) s_plans[payloadId] = plan;
        }

        public static bool TryGet(string payloadId, out Plan plan)
        {
            lock (s_plans) return s_plans.TryGetValue(payloadId, out plan);
        }
    }

    private static class Groups
    {
        public const string Ok = "g_ok";
        public const string Error = "g_err";

        public static IReadOnlyList<string> All { get; } = [Ok, Error];
    }

    /// <summary>
    /// The consumer reports what the plan says, or a group-specific default: <see cref="Groups.Ok"/>
    /// succeeds and <see cref="Groups.Error"/> fails. The defaults are what let one test observe two
    /// different states of the same message.
    /// </summary>
    private sealed class TrackingConsumer : IBatchConsumer<TestMessage>
    {
        public ValueTask ConsumeAsync(
            OutboxConsumerSettings settings,
            OutboxMessageFilter filter,
            ReadOnlyMemory<IOutboxContextOperations<TestMessage>> messages,
            CancellationToken cancellationToken)
        {
            foreach (IOutboxContextOperations<TestMessage> message in messages.Span)
            {
                s_seenTraceIds[message.Payload.PayloadId] = message.TraceId;

                if (Plans.TryGet(message.Payload.PayloadId, out Plan plan))
                {
                    plan.Apply(message);
                }
                else if (string.Equals(filter.ConsumerGroupId, Groups.Error, StringComparison.Ordinal))
                {
                    message.Error501(s_permanent, "permanent");
                }
                else
                {
                    message.Ok("ok");
                }
            }

            return ValueTask.CompletedTask;
        }
    }

    /// <remarks>
    /// Derives from <see cref="PgDataSourceFixture{TSub}"/> rather than the outbox helper: the latter
    /// already registers the PostgreSQL provider in its constructor, and registering it twice rebuilds
    /// the partitioned tables with a duplicated partition key.
    /// </remarks>
    public class Fixture : PgDataSourceFixture<IDeliveryProcessor>
    {

        public Fixture() : base()
        {
            Services
                .AddSaOutbox(builder => builder
                    .WithTenants((_, tenants) => tenants.WithTenantIds(TenantId))
                    // TestMessage is not IOutboxPublishable, so without this every row would carry an
                    // empty msg_payload_id and the tracker would have nothing to look up.
                    .WithMetadata((_, metadata) => metadata.AddMetadata<TestMessage>(
                        "status",
                        m => m.PayloadId,
                        m => m.TraceId))
                    .WithDeliveries(deliveries =>
                    {
                        foreach (string group in Groups.All)
                        {
                            deliveries.AddBatchConsumer<TrackingConsumer, TestMessage>(group, (_, settings) =>
                                settings
                                    .WithNoBatchingWindow()
                                    .WithSingleIteration()
                                    .WithMaxBatchSize(32)
                                    .WithMaxDeliveryAttempts(100));
                        }
                    }))
                .AddSaOutboxUsingPostgreSql(configuration => configuration
                    .WithDataSource(b => b.Options(ob => ob.Configure(o => o.ConnectionString = ConnectionString)))
                    .WithMessageSerializer(_ => OutboxMessageSerializer.Instance)
                    .WithOutboxSettings((_, pg) => pg.TableSettings.WithSchema(Schema)));
        }

        public OutboxConsumerSettings SettingsFor(string groupId)
            => TestValue.Required(ServiceProvider.GetRequiredService<IOutboxConsumerManager>().GetSettings(groupId));
    }

    private IPgOutboxMessageTracker Tracker =>
        fixture.ServiceProvider.GetRequiredService<IPgOutboxMessageTracker>();

    private IPgOutboxMessageMaintenance Maintenance =>
        fixture.ServiceProvider.GetRequiredService<IPgOutboxMessageMaintenance>();

    private PgOutboxTableSettings Settings =>
        fixture.ServiceProvider.GetRequiredService<PgOutboxTableSettings>();

    private CancellationToken Ct => TestContext.Current.CancellationToken;

    private static string PayloadId(string test) => $"{test}_{Guid.NewGuid():N}";

    private async Task PublishAsync(string payloadId, Guid traceId = default)
    {
        ulong published = await fixture.ServiceProvider
            .GetRequiredService<IOutboxMessagePublisher>()
            .PublishBatchAsync(
                [new TestMessage
                {
                    PayloadId = payloadId,
                    Content = payloadId,
                    TenantId = TenantId,
                    TraceId = traceId,
                }],
                m => m.TenantId,
                Ct);

        Assert.True(published > 0);
    }

    private Task<long> ProcessAsync(string group)
        => fixture.Sub.ProcessMessages<TestMessage>(fixture.SettingsFor(group), Ct);

    /// <summary>
    /// Consumes whatever earlier tests in this class left rentable, so the count one test gets back
    /// belongs to its own message. Messages that are deliberately non-terminal are left alone by the
    /// bounded loop — their payload ids are unique, so they cannot collide with an assertion.
    /// </summary>
    private async Task DrainAsync()
    {
        foreach (string group in Groups.All)
        {
            for (int i = 0; i < 20 && await ProcessAsync(group) > 0; i++)
                await Task.Delay(10, Ct);
        }
    }

    private async Task ForceRentableAsync(string payloadId, string group)
    {
        await fixture.DataSource.ExecuteNonQueryAsync(
            $"""
            UPDATE {Settings.GetQualifiedTaskTableName()}
            SET {Settings.TaskQueue.Fields.TaskLockExpiresOn} = 0
            WHERE {Settings.TaskQueue.Fields.MsgPayloadId} = @payload_id
              AND {Settings.TaskQueue.Fields.ConsumerGroup} = @group
            """,
            [
                new NpgsqlParameter("payload_id", payloadId),
                new NpgsqlParameter("group", group),
            ],
            Ct);
    }

    [Fact]
    public async Task Get_NotLoaded_ReturnsTheStoredMessageWithoutDeliveries()
    {
        string payloadId = PayloadId(nameof(Get_NotLoaded_ReturnsTheStoredMessageWithoutDeliveries));

        await PublishAsync(payloadId);

        PgOutboxMessageTrace trace = Assert.Single(
            await Tracker.GetAsync(payloadId, TenantId, cancellationToken: Ct));

        Assert.Equal(payloadId, trace.PayloadId);
        Assert.Equal(TenantId, trace.TenantId);
        Assert.True(trace.MsgSeq > 0);
        Assert.Empty(trace.Deliveries);
        Assert.False(trace.IsLoaded);
        Assert.Equal(PgOutboxMessageStage.NotLoaded, trace.Stage);
        Assert.Equal(new[] { Groups.Ok, Groups.Error }, trace.GetMissingGroups(Groups.All));

        // The part filter is a real predicate, not decoration: no message lives in this part.
        Assert.Empty(await Tracker.GetAsync(payloadId, TenantId, part: "no_such_part", cancellationToken: Ct));
    }

    [Fact]
    public async Task Get_AfterOk_ReportsTheGroupState()
    {
        string payloadId = PayloadId(nameof(Get_AfterOk_ReportsTheGroupState));

        await DrainAsync();
        Plans.Set(payloadId, new Plan(PlanKind.Ok, TimeSpan.Zero));
        await PublishAsync(payloadId);

        Assert.Equal(1L, await ProcessAsync(Groups.Ok));

        PgOutboxMessageTrace trace = Assert.Single(
            await Tracker.GetAsync(payloadId, TenantId, cancellationToken: Ct));

        PgOutboxDeliveryState state = Assert.Single(trace.Deliveries);

        Assert.Equal(Groups.Ok, state.ConsumerGroup);
        Assert.NotNull(state.TaskId);
        Assert.Equal(DeliveryStatusCode.Ok, state.StatusCode);
        Assert.Equal("ok", state.StatusMessage);
        Assert.Equal(1, state.Attempt);
        Assert.NotNull(state.DeliveredAt);
        Assert.True(state.IsTerminal);
        Assert.False(state.IsStuck);
        Assert.Equal(PgOutboxMessageStage.Settled, trace.Stage);
        Assert.Equal(new[] { Groups.Error }, trace.GetMissingGroups(Groups.All));
        Assert.Null(state.ErrorId);
        Assert.Null(state.ErrorType);
        Assert.Null(state.ErrorMessage);

        // The same message is addressable by its persistent id.
        PgOutboxMessageTrace? byId = await Tracker.GetBySequenceAsync(trace.MsgSeq, TenantId, cancellationToken: Ct);

        Assert.NotNull(byId);
        Assert.Equal(trace.MsgSeq, byId.MsgSeq);
        Assert.Null(await Tracker.GetBySequenceAsync(trace.MsgSeq, TenantId + 1, cancellationToken: Ct));
        Assert.Equal(payloadId, byId.PayloadId);
    }

    [Fact]
    public async Task GetByTraceId_AfterOk_ReturnsTheSameMessageAndTheConsumerSeesTheId()
    {
        string payloadId = PayloadId(nameof(GetByTraceId_AfterOk_ReturnsTheSameMessageAndTheConsumerSeesTheId));
        Guid traceId = Guid.CreateVersion7();

        await DrainAsync();
        Plans.Set(payloadId, new Plan(PlanKind.Ok, TimeSpan.Zero));
        await PublishAsync(payloadId, traceId);

        Assert.Equal(1L, await ProcessAsync(Groups.Ok));

        PgOutboxMessageTrace trace = Assert.Single(
            await Tracker.GetByTraceIdAsync(traceId, TenantId, cancellationToken: Ct));

        Assert.Equal(traceId, trace.TraceId);
        Assert.Equal(payloadId, trace.PayloadId);
        Assert.Equal(DeliveryStatusCode.Ok, Assert.Single(trace.Deliveries).StatusCode);

        // The delivery path reads the same column: the consumer must see the publishing-side id.
        Assert.Equal(traceId, s_seenTraceIds[payloadId]);

        // The zero GUID is the "no trace id" value, not a wildcard.
        await Assert.ThrowsAsync<ArgumentException>(async () =>
            await Tracker.GetByTraceIdAsync(Guid.Empty, TenantId, cancellationToken: Ct));
    }

    [Fact]
    public async Task Get_AfterPermanentError_ReturnsTheExceptionDetail()
    {
        string payloadId = PayloadId(nameof(Get_AfterPermanentError_ReturnsTheExceptionDetail));

        await DrainAsync();
        Plans.Set(payloadId, new Plan(PlanKind.Error, TimeSpan.Zero));
        await PublishAsync(payloadId);

        Assert.Equal(1L, await ProcessAsync(Groups.Ok));

        PgOutboxMessageTrace trace = Assert.Single(
            await Tracker.GetAsync(payloadId, TenantId, cancellationToken: Ct));

        PgOutboxDeliveryState state = Assert.Single(trace.Deliveries);

        Assert.Equal(DeliveryStatusCode.Error501, state.StatusCode);
        Assert.True(state.IsTerminal);
        Assert.Equal(PgOutboxMessageStage.Failed, trace.Stage);
        Assert.NotNull(state.ErrorId);
        Assert.Equal(nameof(PermanentException), state.ErrorType);
        Assert.Contains(nameof(PermanentException), state.ErrorMessage, StringComparison.Ordinal);
        Assert.Contains("boom", state.ErrorMessage, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Get_TwoGroups_ReportsOneStatePerGroup()
    {
        string payloadId = PayloadId(nameof(Get_TwoGroups_ReportsOneStatePerGroup));

        await DrainAsync();
        await PublishAsync(payloadId);

        // No plan: the group-specific defaults decide the outcome.
        Assert.Equal(1L, await ProcessAsync(Groups.Ok));
        Assert.Equal(1L, await ProcessAsync(Groups.Error));

        PgOutboxMessageTrace trace = Assert.Single(
            await Tracker.GetAsync(payloadId, TenantId, cancellationToken: Ct));

        Assert.Equal(2, trace.Deliveries.Count);

        PgOutboxDeliveryState ok = trace.Deliveries.Single(d => d.ConsumerGroup == Groups.Ok);
        PgOutboxDeliveryState error = trace.Deliveries.Single(d => d.ConsumerGroup == Groups.Error);

        Assert.Equal(DeliveryStatusCode.Ok, ok.StatusCode);
        Assert.Equal(DeliveryStatusCode.Error501, error.StatusCode);
        Assert.Null(ok.ErrorType);
        Assert.Equal(nameof(PermanentException), error.ErrorType);
    }

    [Fact]
    public async Task GetHistory_ReturnsTheAttemptsInOrder()
    {
        string payloadId = PayloadId(nameof(GetHistory_ReturnsTheAttemptsInOrder));

        await DrainAsync();
        Plans.Set(payloadId, new Plan(PlanKind.Retry, TimeSpan.FromSeconds(1)));
        await PublishAsync(payloadId);

        Assert.Equal(1L, await ProcessAsync(Groups.Ok));
        Assert.Equal(DeliveryStatusCode.Retry, (await Tracker.GetAsync(payloadId, TenantId, cancellationToken: Ct))
            .Single().Deliveries.Single().StatusCode);

        // Make the lease expire without waiting for the second-granularity timestamp.
        await ForceRentableAsync(payloadId, Groups.Ok);
        Plans.Set(payloadId, new Plan(PlanKind.Ok, TimeSpan.Zero));

        Assert.Equal(1L, await ProcessAsync(Groups.Ok));

        IReadOnlyList<PgOutboxDeliveryAttempt> history = await Tracker.GetHistoryAsync(
            payloadId, TenantId, consumerGroup: Groups.Ok, cancellationToken: Ct);

        Assert.Equal(2, history.Count);
        Assert.Equal(DeliveryStatusCode.Retry, history[0].StatusCode);
        Assert.Equal(DeliveryStatusCode.Ok, history[1].StatusCode);
        Assert.True(history[0].CreatedAt <= history[1].CreatedAt);
        Assert.All(history, attempt => Assert.Equal(Groups.Ok, attempt.ConsumerGroup));
        Assert.All(history, attempt => Assert.Null(attempt.ErrorType));

        // The consumer-group filter is optional; without it the same two rows are returned.
        IReadOnlyList<PgOutboxDeliveryAttempt> allGroups =
            await Tracker.GetHistoryAsync(payloadId, TenantId, cancellationToken: Ct);

        Assert.Equal(2, allGroups.Count);
    }

    [Fact]
    public async Task Get_ProcessingWithExpiredLease_IsReportedAsStuck()
    {
        string payloadId = PayloadId(nameof(Get_ProcessingWithExpiredLease_IsReportedAsStuck));

        await DrainAsync();
        Plans.Set(payloadId, new Plan(PlanKind.Retry, TimeSpan.FromSeconds(30)));
        await PublishAsync(payloadId);

        Assert.Equal(1L, await ProcessAsync(Groups.Ok));

        // What a crashed worker leaves behind: still Processing, lease already in the past.
        await fixture.DataSource.ExecuteNonQueryAsync(
            $"""
            UPDATE {Settings.GetQualifiedTaskTableName()}
            SET {Settings.TaskQueue.Fields.DeliveryStatusCode} = {(int)DeliveryStatusCode.Processing},
                {Settings.TaskQueue.Fields.TaskLockExpiresOn} = 0
            WHERE {Settings.TaskQueue.Fields.MsgPayloadId} = @payload_id
              AND {Settings.TaskQueue.Fields.ConsumerGroup} = @group
            """,
            [
                new NpgsqlParameter("payload_id", payloadId),
                new NpgsqlParameter("group", Groups.Ok),
            ],
            Ct);

        PgOutboxDeliveryState state = (await Tracker.GetAsync(payloadId, TenantId, cancellationToken: Ct))
            .Single().Deliveries.Single();

        Assert.Equal(DeliveryStatusCode.Processing, state.StatusCode);
        Assert.True(state.IsStuck);
        Assert.False(state.IsTerminal);
    }


    [Fact]
    public async Task Get_Retry_IsReportedAsInFlight()
    {
        string payloadId = PayloadId(nameof(Get_Retry_IsReportedAsInFlight));

        await DrainAsync();
        Plans.Set(payloadId, new Plan(PlanKind.Retry, TimeSpan.FromSeconds(30)));
        await PublishAsync(payloadId);

        Assert.Equal(1L, await ProcessAsync(Groups.Ok));

        PgOutboxMessageTrace trace = Assert.Single(
            await Tracker.GetAsync(payloadId, TenantId, cancellationToken: Ct));

        PgOutboxDeliveryState state = Assert.Single(trace.Deliveries);

        Assert.Equal(DeliveryStatusCode.Retry, state.StatusCode);
        Assert.False(state.IsTerminal);
        Assert.Equal(PgOutboxMessageStage.InFlight, trace.Stage);
    }

    [Fact]
    public async Task GetConsumerGroups_ReturnsTheGroupsThatStarted()
    {
        string payloadId = PayloadId(nameof(GetConsumerGroups_ReturnsTheGroupsThatStarted));

        await DrainAsync();
        Plans.Set(payloadId, new Plan(PlanKind.Ok, TimeSpan.Zero));
        await PublishAsync(payloadId);
        await ProcessAsync(Groups.Ok);

        IReadOnlyList<PgOutboxConsumerGroup> groups = await Tracker.GetConsumerGroupsAsync(TenantId, Ct);

        PgOutboxConsumerGroup ok = Assert.Single(groups, g => g.ConsumerGroup == Groups.Ok);

        Assert.Equal(TenantId, ok.TenantId);
        Assert.True(ok.OffsetSeq > 0);
        Assert.NotNull(ok.UpdatedAt);
        Assert.All(groups, g => Assert.Equal(TenantId, g.TenantId));
    }

    [Fact]
    public async Task Requeue_SettledMessage_DeliversItAgain()
    {
        string payloadId = PayloadId(nameof(Requeue_SettledMessage_DeliversItAgain));

        await DrainAsync();
        Plans.Set(payloadId, new Plan(PlanKind.Ok, TimeSpan.Zero));
        await PublishAsync(payloadId);
        Assert.Equal(1L, await ProcessAsync(Groups.Ok));

        Assert.Equal(
            1,
            (await Maintenance.RequeueAsync(payloadId, TenantId, consumerGroup: Groups.Ok, cancellationToken: Ct)).Created);

        PgOutboxMessageTrace reset = Assert.Single(
            await Tracker.GetAsync(payloadId, TenantId, cancellationToken: Ct));

        PgOutboxDeliveryState state = Assert.Single(reset.Deliveries, x => x.ParentTaskId is not null);

        Assert.Equal(DeliveryStatusCode.Pending, state.StatusCode);
        Assert.Equal(0, state.Attempt);
        Assert.Null(state.ErrorId);
        Assert.Null(state.DeliveredAt);
        Assert.False(state.IsTerminal);
        Assert.Equal(PgOutboxMessageStage.InFlight, reset.Stage);

        // The successor is rentable: the same message is delivered a second time.
        Assert.Equal(1L, await ProcessAsync(Groups.Ok));

        IReadOnlyList<PgOutboxDeliveryAttempt> history = await Tracker.GetHistoryAsync(
            payloadId, TenantId, consumerGroup: Groups.Ok, cancellationToken: Ct);

        Assert.Equal(2, history.Count);
        Assert.Equal(DeliveryStatusCode.Ok, history[1].StatusCode);
    }

    [Fact]
    public async Task SuccessfulReplayRetainsFailedParentAndItsStageInTheSameGroup()
    {
        string payloadId = PayloadId(nameof(SuccessfulReplayRetainsFailedParentAndItsStageInTheSameGroup));
        Guid traceId = Guid.NewGuid();
        await DrainAsync();
        await PublishAsync(payloadId, traceId);
        Assert.Equal(1L, await ProcessAsync(Groups.Error));
        Assert.Equal(1, (await Maintenance.RequeueAsync(payloadId, TenantId, Groups.Error, cancellationToken: Ct)).Created);

        Plans.Set(payloadId, new Plan(PlanKind.Ok, TimeSpan.Zero));
        Assert.Equal(1L, await ProcessAsync(Groups.Error));

        var trace = Assert.Single(await Tracker.GetByTraceIdAsync(traceId, TenantId, cancellationToken: Ct));
        Assert.Equal(2, trace.Deliveries.Count);
        Assert.All(trace.Deliveries, delivery => Assert.Equal(Groups.Error, delivery.ConsumerGroup));
        var parent = Assert.Single(trace.Deliveries, delivery => delivery.ParentTaskId is null);
        var replay = Assert.Single(trace.Deliveries, delivery => delivery.ParentTaskId is not null);
        Assert.Equal(parent.TaskId, replay.ParentTaskId);
        Assert.Equal(DeliveryStatusCode.Error501, parent.StatusCode);
        Assert.Equal(DeliveryStatusCode.Ok, replay.StatusCode);
        Assert.Equal(PgOutboxMessageStage.Failed, trace.Stage);
    }

    [Fact]
    public async Task Requeue_NonTerminalTask_IsLeftAlone()
    {
        string payloadId = PayloadId(nameof(Requeue_NonTerminalTask_IsLeftAlone));

        await DrainAsync();
        Plans.Set(payloadId, new Plan(PlanKind.Retry, TimeSpan.FromSeconds(30)));
        await PublishAsync(payloadId);
        Assert.Equal(1L, await ProcessAsync(Groups.Ok));

        // Retry is still owned by the pipeline: resetting it would cancel the scheduled attempt.
        Assert.Equal(
            0,
            (await Maintenance.RequeueAsync(payloadId, TenantId, consumerGroup: Groups.Ok, cancellationToken: Ct)).Created);

        PgOutboxDeliveryState state = (await Tracker.GetAsync(payloadId, TenantId, cancellationToken: Ct))
            .Single().Deliveries.Single();

        Assert.Equal(DeliveryStatusCode.Retry, state.StatusCode);
    }

    [Fact]
    public async Task Requeue_WithoutGroup_CreatesOneSuccessorPerSettledTask()
    {
        string payloadId = PayloadId(nameof(Requeue_WithoutGroup_CreatesOneSuccessorPerSettledTask));

        await DrainAsync();
        await PublishAsync(payloadId);

        // No plan: g_ok succeeds, g_err fails permanently. Both are terminal.
        Assert.Equal(1L, await ProcessAsync(Groups.Ok));
        Assert.Equal(1L, await ProcessAsync(Groups.Error));

        Assert.Equal(2, (await Maintenance.RequeueAsync(payloadId, TenantId, cancellationToken: Ct)).Created);

        PgOutboxMessageTrace trace = Assert.Single(
            await Tracker.GetAsync(payloadId, TenantId, cancellationToken: Ct));

        Assert.Equal(4, trace.Deliveries.Count);
        Assert.Equal(2, trace.Deliveries.Count(d => d.ParentTaskId is not null && d.StatusCode == DeliveryStatusCode.Pending && d.ErrorId == null));
        // The original failed task is still visible. Stage prioritizes terminal errors.
        Assert.Contains(trace.Deliveries, d => d.ParentTaskId is null && d.ErrorId != null);
        Assert.Equal(PgOutboxMessageStage.Failed, trace.Stage);
    }

    [Fact]
    public async Task RequeueBySequence_CreatesASuccessor()
    {
        string payloadId = PayloadId(nameof(RequeueBySequence_CreatesASuccessor));

        await DrainAsync();
        Plans.Set(payloadId, new Plan(PlanKind.Ok, TimeSpan.Zero));
        await PublishAsync(payloadId);
        Assert.Equal(1L, await ProcessAsync(Groups.Ok));

        PgOutboxMessageTrace trace = Assert.Single(
            await Tracker.GetAsync(payloadId, TenantId, cancellationToken: Ct));

        Assert.Equal(
            1,
            (await Maintenance.RequeueBySequenceAsync(
                trace.MsgSeq, TenantId, consumerGroup: Groups.Ok, cancellationToken: Ct)).Created);

        PgOutboxDeliveryState state = (await Tracker.GetAsync(payloadId, TenantId, cancellationToken: Ct))
            .Single().Deliveries.Single(d => d.ParentTaskId is not null);

        Assert.Equal(DeliveryStatusCode.Pending, state.StatusCode);
        Assert.Equal(0, state.Attempt);
    }

    [Fact]
    public void GetMissingGroups_PreservesOrderAndDeduplicates()
    {
        var trace = new PgOutboxMessageTrace
        {
            MsgSeq = 1,
            PayloadId = "payload",
            TraceId = Guid.NewGuid(),
            TenantId = TenantId,
            Part = "part",
            CreatedAt = DateTimeOffset.UtcNow,
            Deliveries =
            [
                new PgOutboxDeliveryState
                {
                    ConsumerGroup = "b",
                    StatusCode = DeliveryStatusCode.Ok,
                    StatusMessage = "ok",
                    TaskCreatedAt = DateTimeOffset.UtcNow,
                },
            ],
        };

        Assert.Equal(PgOutboxMessageStage.Settled, trace.Stage);
        Assert.Equal(
            new[] { "a", "c" },
            trace.GetMissingGroups(["a", "b", "a", "c", " "]));
    }

    [Fact]
    public async Task GetMany_ReturnsEveryMatchingMessage()
    {
        string first = PayloadId($"{nameof(GetMany_ReturnsEveryMatchingMessage)}_a");
        string second = PayloadId($"{nameof(GetMany_ReturnsEveryMatchingMessage)}_b");

        await PublishAsync(first);
        await PublishAsync(second);

        IReadOnlyList<PgOutboxMessageTrace> traces = await Tracker.GetManyAsync(
            [first, second, first, " "],
            TenantId,
            cancellationToken: Ct);

        Assert.Equal(2, traces.Count);
        Assert.Equal(new[] { first, second }, traces.Select(t => t.PayloadId));

        Assert.Empty(await Tracker.GetManyAsync(Array.Empty<string>(), TenantId, cancellationToken: Ct));
    }

    [Fact]
    public async Task Count_ReportsStatusesAndStuck()
    {
        string payloadId = PayloadId(nameof(Count_ReportsStatusesAndStuck));

        await DrainAsync();
        Plans.Set(payloadId, new Plan(PlanKind.Ok, TimeSpan.Zero));
        await PublishAsync(payloadId);
        Assert.Equal(1L, await ProcessAsync(Groups.Ok));

        // Turn the delivered task into a crashed-worker shape: Processing with an expired lease.
        await fixture.DataSource.ExecuteNonQueryAsync(
            $"""
            UPDATE {Settings.GetQualifiedTaskTableName()}
            SET {Settings.TaskQueue.Fields.DeliveryStatusCode} = {(int)DeliveryStatusCode.Processing},
                {Settings.TaskQueue.Fields.TaskLockExpiresOn} = 0
            WHERE {Settings.TaskQueue.Fields.MsgPayloadId} = @payload_id
              AND {Settings.TaskQueue.Fields.ConsumerGroup} = @group
            """,
            [
                new NpgsqlParameter("payload_id", payloadId),
                new NpgsqlParameter("group", Groups.Ok),
            ],
            Ct);

        IReadOnlyList<PgOutboxStatusCount> counts = await Tracker.CountAsync(
            TenantId, consumerGroup: Groups.Ok, cancellationToken: Ct);

        Assert.NotEmpty(counts);
        Assert.All(counts, count => Assert.Equal(Groups.Ok, count.ConsumerGroup));

        PgOutboxStatusCount processing = Assert.Single(
            counts, count => count.StatusCode == DeliveryStatusCode.Processing);

        Assert.True(processing.Count >= 1);
        Assert.True(processing.Stuck >= 1);
    }

    [Fact]
    public async Task GetPayload_ReturnsTheStoredBytesAndType()
    {
        string payloadId = PayloadId(nameof(GetPayload_ReturnsTheStoredBytesAndType));

        await PublishAsync(payloadId);

        PgOutboxMessageTrace trace = Assert.Single(
            await Tracker.GetAsync(payloadId, TenantId, cancellationToken: Ct));

        PgOutboxMessagePayload? payload = await Tracker.GetPayloadAsync(
            trace.MsgSeq, TenantId, cancellationToken: Ct);

        Assert.NotNull(payload);
        Assert.Equal(trace.MsgSeq, payload.MsgSeq);
        Assert.Equal(nameof(TestMessage), payload.PayloadType);
        Assert.True(payload.PayloadTypeId != 0);
        Assert.True(payload.Size > 0);
        Assert.Equal(payload.Size, payload.Payload.Length);

        Assert.Null(await Tracker.GetPayloadAsync(long.MaxValue, TenantId, cancellationToken: Ct));
    }

    [Fact]
    public async Task RequeueTask_CreatesASuccessor()
    {
        string payloadId = PayloadId(nameof(RequeueTask_CreatesASuccessor));

        await DrainAsync();
        Plans.Set(payloadId, new Plan(PlanKind.Ok, TimeSpan.Zero));
        await PublishAsync(payloadId);
        Assert.Equal(1L, await ProcessAsync(Groups.Ok));

        PgOutboxDeliveryState delivered = (await Tracker.GetAsync(payloadId, TenantId, cancellationToken: Ct))
            .Single().Deliveries.Single();

        Assert.NotNull(delivered.TaskId);

        Assert.Equal(
            1,
            (await Maintenance.RequeueTaskAsync(delivered.TaskId.Value, TenantId, cancellationToken: Ct)).Created);

        PgOutboxDeliveryState reset = (await Tracker.GetAsync(payloadId, TenantId, cancellationToken: Ct))
            .Single().Deliveries.Single(d => d.ParentTaskId is not null);

        Assert.Equal(DeliveryStatusCode.Pending, reset.StatusCode);
        Assert.Equal(0, reset.Attempt);
        Assert.NotEqual(delivered.TaskId, reset.TaskId);
        Assert.True(reset.TaskId > delivered.TaskId);
        Assert.Equal(delivered.TaskId, reset.ParentTaskId);
        var page = await Tracker.SearchAsync(new PgOutboxTaskQuery
        {
            TenantId = TenantId,
            Statuses = [DeliveryStatusCode.Pending],
            Limit = PgOutboxTaskQuery.MaxLimit,
        }, Ct);
        Assert.Equal(delivered.TaskId, Assert.Single(page, x => x.TaskId == reset.TaskId).ParentTaskId);
    }

    [Fact]
    public async Task Search_ReturnsTheTasksOfTheGroupAndStatus()
    {
        string first = PayloadId($"{nameof(Search_ReturnsTheTasksOfTheGroupAndStatus)}_a");
        string second = PayloadId($"{nameof(Search_ReturnsTheTasksOfTheGroupAndStatus)}_b");

        await DrainAsync();
        Plans.Set(first, new Plan(PlanKind.Ok, TimeSpan.Zero));
        Plans.Set(second, new Plan(PlanKind.Ok, TimeSpan.Zero));
        await PublishAsync(first);
        await PublishAsync(second);
        await ProcessAsync(Groups.Ok);

        IReadOnlyList<PgOutboxTaskEntry> page = await Tracker.SearchAsync(
            new PgOutboxTaskQuery
            {
                TenantId = TenantId,
                ConsumerGroup = Groups.Ok,
                Statuses = [DeliveryStatusCode.Ok],
                Limit = PgOutboxTaskQuery.MaxLimit,
            },
            Ct);

        Assert.Contains(page, entry => entry.PayloadId == first && entry.StatusCode == DeliveryStatusCode.Ok);
        Assert.Contains(page, entry => entry.PayloadId == second && entry.StatusCode == DeliveryStatusCode.Ok);
        Assert.All(page, entry => Assert.Equal(Groups.Ok, entry.ConsumerGroup));
        Assert.All(page, entry => Assert.Equal(DeliveryStatusCode.Ok, entry.StatusCode));
        Assert.All(page, entry => Assert.True(entry.IsTerminal));
        Assert.All(page, entry => Assert.True(entry.TaskCreatedAt > DateTimeOffset.UnixEpoch));

        // Ordered by message sequence, then task id.
        for (int i = 1; i < page.Count; i++)
        {
            Assert.True(
                page[i - 1].MsgSeq < page[i].MsgSeq
                || (page[i - 1].MsgSeq == page[i].MsgSeq && page[i - 1].TaskId <= page[i].TaskId));
        }
    }

    [Fact]
    public async Task Search_PagesWithTheCursor()
    {
        string payloadId = PayloadId(nameof(Search_PagesWithTheCursor));

        await DrainAsync();
        Plans.Set(payloadId, new Plan(PlanKind.Ok, TimeSpan.Zero));
        await PublishAsync(payloadId);
        await ProcessAsync(Groups.Ok);

        PgOutboxTaskQuery query = new()
        {
            TenantId = TenantId,
            ConsumerGroup = Groups.Ok,
            Limit = 1,
        };

        PgOutboxTaskEntry? previous = null;
        int seen = 0;

        while (seen < 5)
        {
            IReadOnlyList<PgOutboxTaskEntry> page = await Tracker.SearchAsync(
                previous is null ? query : query with { After = previous.Cursor },
                Ct);

            if (page.Count == 0) break;

            PgOutboxTaskEntry entry = Assert.Single(page);

            if (previous is not null)
            {
                Assert.True(
                    entry.MsgSeq > previous.MsgSeq
                    || (entry.MsgSeq == previous.MsgSeq && entry.TaskId > previous.TaskId));
            }

            previous = entry;
            seen++;
        }

        Assert.True(seen > 0, "The queue must contain at least the message this test published.");
    }

    [Fact]
    public async Task Search_ByTraceId_ReturnsOnlyTheTasksOfThatTrace()
    {
        string first = PayloadId($"{nameof(Search_ByTraceId_ReturnsOnlyTheTasksOfThatTrace)}_a");
        string second = PayloadId($"{nameof(Search_ByTraceId_ReturnsOnlyTheTasksOfThatTrace)}_b");
        string other = PayloadId($"{nameof(Search_ByTraceId_ReturnsOnlyTheTasksOfThatTrace)}_other");
        Guid traceId = Guid.CreateVersion7();

        await DrainAsync();
        Plans.Set(first, new Plan(PlanKind.Ok, TimeSpan.Zero));
        Plans.Set(second, new Plan(PlanKind.Ok, TimeSpan.Zero));
        Plans.Set(other, new Plan(PlanKind.Ok, TimeSpan.Zero));

        await PublishAsync(first, traceId);
        await PublishAsync(second, traceId);
        await PublishAsync(other);

        await ProcessAsync(Groups.Ok);

        IReadOnlyList<PgOutboxTaskEntry> page = await Tracker.SearchAsync(
            new PgOutboxTaskQuery
            {
                TenantId = TenantId,
                ConsumerGroup = Groups.Ok,
                TraceId = traceId,
                Limit = PgOutboxTaskQuery.MaxLimit,
            },
            Ct);

        Assert.Equal(2, page.Count);
        Assert.Contains(page, entry => entry.PayloadId == first);
        Assert.Contains(page, entry => entry.PayloadId == second);
        Assert.DoesNotContain(page, entry => entry.PayloadId == other);
    }

    [Fact]
    public async Task Search_EmptyTraceId_Throws()
    {
        await Assert.ThrowsAsync<ArgumentException>(async () =>
            await Tracker.SearchAsync(
                new PgOutboxTaskQuery { TenantId = TenantId, TraceId = Guid.Empty },
                Ct));
    }

    [Fact]
    public async Task Search_EmptyStatuses_MatchesNothing()
    {
        await DrainAsync();

        Assert.Empty(await Tracker.SearchAsync(
            new PgOutboxTaskQuery
            {
                TenantId = TenantId,
                Statuses = [],
            },
            Ct));
    }

    [Fact]
    public async Task Get_AnotherTenant_ReturnsNothing()
    {
        string payloadId = PayloadId(nameof(Get_AnotherTenant_ReturnsNothing));

        await PublishAsync(payloadId);

        // The lookup is tenant-scoped by construction: the message table is list-partitioned by
        // (tenant, part), so another tenant's leaves cannot contain this row.
        Assert.Empty(await Tracker.GetAsync(payloadId, TenantId + 100, cancellationToken: Ct));
        Assert.Empty(await Tracker.GetHistoryAsync(payloadId, TenantId + 100, cancellationToken: Ct));
    }

    [Fact]
    public async Task GetHistory_Limit_KeepsTheNewestAttempts()
    {
        string payloadId = PayloadId(nameof(GetHistory_Limit_KeepsTheNewestAttempts));

        await DrainAsync();
        Plans.Set(payloadId, new Plan(PlanKind.Retry, TimeSpan.FromSeconds(1)));
        await PublishAsync(payloadId);
        Assert.Equal(1L, await ProcessAsync(Groups.Ok));

        await ForceRentableAsync(payloadId, Groups.Ok);
        Plans.Set(payloadId, new Plan(PlanKind.Ok, TimeSpan.Zero));
        Assert.Equal(1L, await ProcessAsync(Groups.Ok));

        Assert.Equal(
            1,
            (await Maintenance.RequeueAsync(payloadId, TenantId, consumerGroup: Groups.Ok, cancellationToken: Ct)).Created);
        Assert.Equal(1L, await ProcessAsync(Groups.Ok));

        IReadOnlyList<PgOutboxDeliveryAttempt> all = await Tracker.GetHistoryAsync(
            payloadId, TenantId, consumerGroup: Groups.Ok, cancellationToken: Ct);

        Assert.Equal(3, all.Count);

        IReadOnlyList<PgOutboxDeliveryAttempt> newest = await Tracker.GetHistoryAsync(
            payloadId, TenantId, consumerGroup: Groups.Ok, limit: 2, cancellationToken: Ct);

        Assert.Equal(2, newest.Count);
        Assert.Equal(all[^2].DeliveryId, newest[0].DeliveryId);
        Assert.Equal(all[^1].DeliveryId, newest[1].DeliveryId);
    }

    [Fact]
    public async Task GetHistory_WithError_ReusesOneConnectionAndDisposesReader()
    {
        string payloadId = PayloadId(nameof(GetHistory_WithError_ReusesOneConnectionAndDisposesReader));

        await DrainAsync();
        await PublishAsync(payloadId);
        Assert.Equal(1L, await ProcessAsync(Groups.Error));

        // A private single-connection pool proves the history read does not borrow another
        // connection for the error lookup, and a reader still open on the history query would
        // surface as NpgsqlOperationInProgressException on the same connection.
        var poolOne = new NpgsqlConnectionStringBuilder(fixture.ConnectionString)
        {
            MaxPoolSize = 1,
            MinPoolSize = 0,
        };
        IPgDataSource dataSource = IPgDataSource.Create(poolOne.ConnectionString);
        SqlOutboxBuilder sql = fixture.ServiceProvider.GetRequiredKeyedService<SqlOutboxBuilder>(OutboxScope.DefaultKey);
        PgOutboxTableSettings settings = Settings;

        try
        {
            var tracker = new PgOutboxMessageTracker(
                dataSource,
                sql,
                new PgOutboxStorageTablesProbe(dataSource, sql, settings));

            IReadOnlyList<PgOutboxDeliveryAttempt> history = await tracker.GetHistoryAsync(
                payloadId,
                TenantId,
                consumerGroup: Groups.Error,
                cancellationToken: Ct);

            PgOutboxDeliveryAttempt attempt = Assert.Single(history);
            Assert.Equal(DeliveryStatusCode.Error501, attempt.StatusCode);
            Assert.NotNull(attempt.ErrorId);
            Assert.Equal(nameof(PermanentException), attempt.ErrorType);
            Assert.Contains("boom", attempt.ErrorMessage, StringComparison.Ordinal);
        }
        finally
        {
            if (dataSource is IAsyncDisposable disposable)
                await disposable.DisposeAsync();
        }
    }

    [Fact]
    public async Task InvalidArguments_AreRejected()
    {
        await Assert.ThrowsAsync<ArgumentException>(
            () => Tracker.GetAsync(" ", TenantId, cancellationToken: Ct).AsTask());

        DateTimeOffset now = DateTimeOffset.UtcNow;

        ArgumentOutOfRangeException inverted = await Assert.ThrowsAsync<ArgumentOutOfRangeException>(
            () => Tracker.GetAsync(
                "payload",
                TenantId,
                fromDate: now,
                toDate: now.AddDays(-1),
                cancellationToken: Ct).AsTask());

        // `toDate` was supplied, so it is the one blamed.
        Assert.Equal("toDate", inverted.ParamName);

        // No `toDate`: the window ends at "now", so the mistake is the `fromDate` in the future —
        // and the error must name it rather than a parameter the caller never passed.
        ArgumentOutOfRangeException future = await Assert.ThrowsAsync<ArgumentOutOfRangeException>(
            () => Tracker.GetAsync(
                "payload",
                TenantId,
                fromDate: now.AddDays(1),
                cancellationToken: Ct).AsTask());

        Assert.Equal("fromDate", future.ParamName);

        ArgumentOutOfRangeException negativeLimit = await Assert.ThrowsAsync<ArgumentOutOfRangeException>(
            () => Tracker.GetHistoryAsync("payload", TenantId, limit: 0, cancellationToken: Ct).AsTask());

        Assert.Equal("limit", negativeLimit.ParamName);

        ArgumentOutOfRangeException oversizedLimit = await Assert.ThrowsAsync<ArgumentOutOfRangeException>(
            () => Tracker.GetHistoryAsync(
                "payload",
                TenantId,
                limit: TrackingLimits.MaxRows + 1,
                cancellationToken: Ct).AsTask());

        Assert.Equal("limit", oversizedLimit.ParamName);

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(
            () => Tracker.SearchAsync(
                new PgOutboxTaskQuery { TenantId = TenantId, Limit = 0 },
                Ct).AsTask());
    }
}
