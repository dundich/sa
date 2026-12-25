using Microsoft.Extensions.DependencyInjection;
using Sa.Outbox.Delivery;
using Sa.Outbox.PlugServices;
using Sa.Outbox.Publication;
using Sa.Outbox.Redis.Commands;
using Sa.Outbox.Redis.Configuration;
using Sa.Outbox.Serialization;
using StackExchange.Redis;
using System.Diagnostics;

namespace Sa.Outbox.RedisTests;

public class OutboxRedisTests(OutboxRedisFixture fixture) : IClassFixture<OutboxRedisFixture>
{
    private static int s_tenant = 1000;

    private static int NextTenant() => Interlocked.Increment(ref s_tenant);

    private IServiceProvider Services => fixture.ServiceProvider;

    private IDatabase Database => Services.GetRequiredService<IDatabase>();

    private IOutboxDeliveryManager Manager => Services.GetRequiredService<IOutboxDeliveryManager>();

    private RedisOutboxSettings Settings => Services.GetRequiredService<RedisOutboxSettings>();

    [Theory]
    [InlineData("18446744073709551615-1")]
    [InlineData("9223372036854775808-18446744073709551615")]
    public async Task UnsignedStreamIdSurvivesRentRenewAndFinish(string id)
    {
        var ct = TestContext.Current.CancellationToken;
        var filter = OutboxRedisFixture.CreateFilter<TestMessage>(NextTenant(), "unsigned-id");
        var key = StreamKey(filter.TenantId, filter);
        await Database.StreamAddAsync(key,
            [new NameValueEntry("i", "large"), new NameValueEntry("p", """{"PayloadId":"large"}"""),
             new NameValueEntry("c", filter.NowDate.ToUnixTimeMilliseconds())], id);
        var buffer = new IOutboxContextOperations<TestMessage>[1];
        Assert.Equal(1, await Manager.RentDelivery<TestMessage>(buffer, TimeSpan.FromMinutes(1), filter, ct));
        Assert.Equal(id, RedisStreamId.ToStreamId(buffer[0].RentToken).ToString());
        Assert.Equal(1, await Redis.Services.OwnedEntries.RenewBatchAsync<TestMessage>(Database, key, filter, buffer, ct));
        buffer[0].Ok();
        Assert.Equal(1, await Manager.ReturnDelivery<TestMessage>(buffer, filter, ct));
        Assert.Equal(0, (await Database.StreamPendingAsync(key, filter.ConsumerGroupId)).PendingMessageCount);
    }

    [Fact]
    public async Task ThousandsOfSuccessfulRentsDoNotAccumulateConsumersBetweenSweeps()
    {
        var ct = TestContext.Current.CancellationToken;
        int tenant = NextTenant();
        var filter = OutboxRedisFixture.CreateFilter<TestMessage>(tenant, "long-running");
        var stream = StreamKey(tenant, filter);
        const int count = 2048;
        var messages = Enumerable.Range(0, count).Select(i => new TestMessage($"msg-{i}")).ToArray();
        var publisher = Services.GetRequiredService<IOutboxMessagePublisher>();
        Assert.Equal((ulong)count, await publisher.PublishBatchAsync(messages, tenant, ct));

        var buffer = new IOutboxContextOperations<TestMessage>[1];
        for (int i = 0; i < count; i++)
        {
            var owner = filter with { TransactId = $"worker-{Guid.CreateVersion7():N}" };
            Assert.Equal(1, await Manager.RentDelivery<TestMessage>(buffer, TimeSpan.FromMinutes(1), owner, ct));
            Assert.Equal(messages[i].PayloadId, buffer[0].PayloadId);
            buffer[0].Ok();
            Assert.Equal(1, await Manager.ReturnDelivery<TestMessage>(buffer, owner, ct));

            // Sample before each sweep so it cannot hide leaked consumers from successful finishes.
            if ((i + 1) % RedisOutboxGroupRegistry.SweepInterval == 0 || i == count - 1)
            {
                Assert.Empty(await Database.StreamConsumerInfoAsync(stream, filter.ConsumerGroupId));
                Assert.Equal(0, (await Database.StreamPendingAsync(stream, filter.ConsumerGroupId)).PendingMessageCount);
            }
        }
    }

    [Fact]
    public async Task FinishedTransactionsLeaveNoConsumersAndPartialFinishPreservesOwnership()
    {
        var ct = TestContext.Current.CancellationToken;
        var tenant = NextTenant();
        var filter = OutboxRedisFixture.CreateFilter<TestMessage>(tenant, "cleanup");
        var stream = StreamKey(tenant, filter);
        var publisher = Services.GetRequiredService<IOutboxMessagePublisher>();
        await publisher.PublishBatchAsync(Enumerable.Range(0, 256).Select(i => new TestMessage($"msg-{i}")).ToArray(), tenant, ct);
        var buffer = new IOutboxContextOperations<TestMessage>[2];
        for (int i = 0; i < 128; i++)
        {
            var owner = filter with { TransactId = Guid.CreateVersion7().ToString("N") };
            Assert.Equal(2, await Manager.RentDelivery<TestMessage>(buffer, TimeSpan.FromMinutes(1), owner, ct));
            buffer[0].Ok();
            buffer[1].Ok();
            Assert.Equal(1, await Manager.ReturnDelivery<TestMessage>(buffer.AsMemory(0, 1), owner, ct));
            Assert.Equal(1, await Manager.ExtendDeliveryAsync(TimeSpan.FromMinutes(1), owner, ct));
            Assert.Equal(1, await Manager.ReturnDelivery<TestMessage>(buffer.AsMemory(1, 1), owner, ct));
        }

        Assert.Empty(await Database.StreamConsumerInfoAsync(stream, filter.ConsumerGroupId));
        Assert.Equal(0, (await Database.StreamPendingAsync(stream, filter.ConsumerGroupId)).PendingMessageCount);
    }

    [Fact]
    public async Task EmptyPollsPruneAbandonedConsumersWithoutDroppingPendingOrForeignConsumers()
    {
        var ct = TestContext.Current.CancellationToken;
        var tenant = NextTenant();
        var filter = OutboxRedisFixture.CreateFilter<TestMessage>(tenant, "sweep");
        var stream = StreamKey(tenant, filter);
        await Services.GetRequiredService<IOutboxMessagePublisher>().PublishAsync(new TestMessage("keep"), tenant, ct);
        var buffer = new IOutboxContextOperations<TestMessage>[1];
        Assert.Equal(1, await Manager.RentDelivery<TestMessage>(buffer, TimeSpan.FromMinutes(1), filter, ct));
        var id = RedisStreamId.ToStreamId(buffer[0].RentToken);
        var successor = filter with { TransactId = $"worker-{Guid.CreateVersion7():N}" };
        Assert.Single(await Database.StreamClaimIdsOnlyAsync(stream, filter.ConsumerGroupId, RedisOutboxGroupRegistry.ConsumerName(successor.TransactId), 0, [id]));
        string[] foreign = ["external", $"external-{Guid.CreateVersion7():N}", Guid.CreateVersion7().ToString("N")];
        foreach (var name in foreign)
            await Database.ExecuteAsync("XGROUP", "CREATECONSUMER", stream, filter.ConsumerGroupId, name);

        for (int i = 0; i < RedisOutboxGroupRegistry.SweepInterval * 2; i++)
        {
            var poll = filter with { TransactId = $"worker-{Guid.CreateVersion7():N}" };
            Assert.Equal(0, await Manager.RentDelivery<TestMessage>(buffer, TimeSpan.FromMinutes(1), poll, ct));
        }

        var consumers = await Database.StreamConsumerInfoAsync(stream, filter.ConsumerGroupId);
        Assert.DoesNotContain(consumers, item => item.Name == RedisOutboxGroupRegistry.ConsumerName(filter.TransactId));
        Assert.All(foreign, name => Assert.Contains(consumers, item => item.Name == name));
        Assert.Contains(consumers, item => item.Name == RedisOutboxGroupRegistry.ConsumerName(successor.TransactId) && item.PendingMessageCount == 1);
        Assert.InRange(consumers.Length, foreign.Length + 1, foreign.Length + 2);
        buffer[0].Ok();
        Assert.Equal(0, await Manager.ReturnDelivery<TestMessage>(buffer, filter, ct));
        Assert.Equal(1, await Manager.ReturnDelivery<TestMessage>(buffer, successor, ct));
    }

    [Theory]
    [InlineData(RedisOutboxGroupStart.Beginning, false)]
    [InlineData(RedisOutboxGroupStart.Beginning, true)]
    [InlineData(RedisOutboxGroupStart.Lookback, false)]
    [InlineData(RedisOutboxGroupStart.Lookback, true)]
    [InlineData(RedisOutboxGroupStart.Now, true)]
    [InlineData(RedisOutboxGroupStart.Now, false)]
    public async Task MissingGroupIsRecreatedWithConfiguredStart(RedisOutboxGroupStart start, bool deleteStream)
    {
        var ct = TestContext.Current.CancellationToken;
        var tenant = NextTenant();
        var filter = OutboxRedisFixture.CreateFilter<TestMessage>(tenant, "recovery");
        var stream = StreamKey(tenant, filter);
        var publisher = Services.GetRequiredService<IOutboxMessagePublisher>();
        var buffer = new IOutboxContextOperations<TestMessage>[1];
        var original = Settings.ConsumeSettings.StartFrom;
        try
        {
            Settings.ConsumeSettings.StartFrom = start;
            Assert.Equal(0, await Manager.RentDelivery<TestMessage>(buffer, TimeSpan.FromMinutes(1), filter, ct));
            Assert.True(deleteStream
                ? await Database.KeyDeleteAsync(stream)
                : await Database.StreamDeleteConsumerGroupAsync(stream, filter.ConsumerGroupId));
            await publisher.PublishAsync(new TestMessage("before"), tenant, ct);
            var next = filter with { TransactId = "recovered" };
            int rented = await Manager.RentDelivery<TestMessage>(buffer, TimeSpan.FromMinutes(1), next, ct);
            if (start == RedisOutboxGroupStart.Now)
            {
                Assert.Equal(0, rented);
                await publisher.PublishAsync(new TestMessage("after"), tenant, ct);
                Assert.Equal(1, await Manager.RentDelivery<TestMessage>(buffer, TimeSpan.FromMinutes(1), next, ct));
                Assert.Equal("after", buffer[0].PayloadId);
            }
            else
            {
                Assert.Equal(1, rented);
                Assert.Equal("before", buffer[0].PayloadId);
            }
            buffer[0].Ok();
            Assert.Equal(1, await Manager.ReturnDelivery<TestMessage>(buffer, next, ct));
        }
        finally
        {
            Settings.ConsumeSettings.StartFrom = original;
        }
    }

    [Fact]
    public async Task CanceledRentRenewAndFinishPreserveCallerToken()
    {
        using var source = new CancellationTokenSource();
        source.Cancel();
        var ct = source.Token;
        var filter = OutboxRedisFixture.CreateFilter<TestMessage>(NextTenant(), "cancel");
        var buffer = new IOutboxContextOperations<TestMessage>[1];
        var lease = TimeSpan.FromSeconds(10);
        var rent = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Manager.RentDelivery<TestMessage>(buffer, lease, filter, ct));
        var renew = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Manager.ExtendDeliveryAsync(lease, filter, ct));
        var finish = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Manager.ReturnDelivery<TestMessage>(buffer, filter, ct));
        Assert.Equal(ct, rent.CancellationToken);
        Assert.Equal(ct, renew.CancellationToken);
        Assert.Equal(ct, finish.CancellationToken);
        Assert.False(await Database.KeyExistsAsync(StreamKey(filter.TenantId, filter)));
    }

    [Fact]
    public async Task RenewAndFinishOnlyTouchOwnedEntriesAcrossPages()
    {
        var ct = TestContext.Current.CancellationToken;
        int tenant = NextTenant();
        const int count = 1026;
        var filter = OutboxRedisFixture.CreateFilter<TestMessage>(tenant, "owners");
        var next = filter with { TransactId = "new-owner" };
        var stream = StreamKey(tenant, filter);
        var publisher = Services.GetRequiredService<IOutboxMessagePublisher>();
        await publisher.PublishBatchAsync(Enumerable.Range(0, count).Select(i => new TestMessage($"id-{i}")).ToArray(), tenant, ct);
        var buffer = new IOutboxContextOperations<TestMessage>[count];
        var lease = TimeSpan.FromMinutes(1);
        Assert.Equal(count, await Manager.RentDelivery<TestMessage>(buffer, lease, filter, ct));
        var id = RedisStreamId.ToStreamId(buffer[0].RentToken);
        Assert.Single(await Database.StreamClaimIdsOnlyAsync(stream, filter.ConsumerGroupId, RedisOutboxGroupRegistry.ConsumerName(next.TransactId), 0, [id]));
        Assert.Equal(count - 1, await Manager.ExtendDeliveryAsync(lease, filter, ct));
        Assert.Equal(count - 1, await Redis.Services.OwnedEntries.RenewBatchAsync<TestMessage>(
            Database, stream, filter, buffer, ct));
        foreach (var item in buffer) item.Ok();
        Assert.Equal(count - 1, await Manager.ReturnDelivery<TestMessage>(buffer, filter, ct));
        Assert.Equal(0, await Manager.ExtendDeliveryAsync(lease, filter, ct));
        var remaining = Assert.Single(await Database.StreamPendingMessagesAsync(stream, filter.ConsumerGroupId, 2, RedisOutboxGroupRegistry.ConsumerName(next.TransactId), null, null));
        Assert.Equal(id, remaining.MessageId);
        Assert.Equal(1, await Manager.ReturnDelivery<TestMessage>(buffer.AsMemory(0, 1), next, ct));
    }

    [Fact]
    public async Task Health_ReportsTheProviderHealthy()
    {
        IReadOnlyList<OutboxProviderHealthReport> reports =
            await Services.GetRequiredService<IOutboxHealth>().CheckAsync(TestContext.Current.CancellationToken);

        OutboxProviderHealthReport report = Assert.Single(reports);
        Assert.True(report.Healthy, report.Reason);
        Assert.Equal(Sa.Outbox.OutboxScope.DefaultKey, report.ProviderKey);
    }

    [Theory]
    [InlineData(ActivityTraceFlags.None)]
    [InlineData(ActivityTraceFlags.Recorded)]
    public async Task Publish_RoundTripsAmbientSpan(ActivityTraceFlags flags)
    {
        var ct = TestContext.Current.CancellationToken;
        int tenant = NextTenant();
        var publisher = Services.GetRequiredService<IOutboxMessagePublisher>();
        using var request = new Activity("request").SetIdFormat(ActivityIdFormat.W3C).Start();
        request.ActivityTraceFlags = flags;
        await publisher.PublishAsync(new TestMessage("span"), tenant, ct);
        var filter = OutboxRedisFixture.CreateFilter<TestMessage>(tenant, "span-group");
        var buffer = new IOutboxContextOperations<TestMessage>[1];
        Assert.Equal(1, await Manager.RentDelivery<TestMessage>(buffer, TimeSpan.FromMinutes(1), filter, ct));
        Assert.Equal(request.SpanId.ToHexString(), buffer[0].ParentSpanId.ToString("x16", System.Globalization.CultureInfo.InvariantCulture));
        Assert.Equal((byte)flags, buffer[0].TraceFlags);
    }

    [Fact]
    public async Task Publish_WithTraceId_DeliversTheCallerSuppliedTraceId()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        int tenant = NextTenant();
        Guid traceId = Guid.CreateVersion7();

        IOutboxMessagePublisher publisher = Services.GetRequiredService<IOutboxMessagePublisher>();
        await publisher.PublishBatchAsync([new TestMessage("traced", TraceId: traceId)], tenant, ct);

        OutboxMessageFilter filter = OutboxRedisFixture.CreateFilter<TestMessage>(tenant, "trace-group");
        IOutboxContextOperations<TestMessage>[] buffer = new IOutboxContextOperations<TestMessage>[4];

        int rented = await Manager.RentDelivery<TestMessage>(buffer, TimeSpan.FromMinutes(1), filter, ct);

        Assert.Equal(1, rented);
        Assert.Equal(traceId, buffer[0].TraceId);
    }

    [Fact]
    public async Task Rent_EntryWrittenBeforeTheTraceField_ReportsEmptyTraceId()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        int tenant = NextTenant();

        OutboxMessageFilter filter = OutboxRedisFixture.CreateFilter<TestMessage>(tenant, "legacy-group");

        // What a producer of an older version wrote: every field the provider needs except the trace
        // id. The fallback is the only reason a delivery can report an empty id, so it must be
        // covered explicitly — an upgraded deployment keeps old entries until retention trims them.
        IOutboxMessageSerializer serializer = Services.GetRequiredService<IOutboxMessageSerializer>();
        using var payload = new MemoryStream();
        serializer.Serialize(payload, new TestMessage("legacy"));

        await Database.StreamAddAsync(
            StreamKey(tenant, filter),
            [
                new NameValueEntry(RedisOutboxFields.PayloadId, "legacy"),
                new NameValueEntry(RedisOutboxFields.PayloadType, typeof(TestMessage).Name),
                new NameValueEntry(RedisOutboxFields.CreatedAt, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()),
                new NameValueEntry(RedisOutboxFields.Payload, payload.ToArray()),
            ]);

        IOutboxContextOperations<TestMessage>[] buffer = new IOutboxContextOperations<TestMessage>[4];

        Assert.Equal(1, await Manager.RentDelivery<TestMessage>(buffer, TimeSpan.FromMinutes(1), filter, ct));

        Assert.Equal("legacy", buffer[0].Payload.PayloadId);
        Assert.Equal(Guid.Empty, buffer[0].TraceId);
        Assert.Equal(0, buffer[0].ParentSpanId);
    }

    [Fact]
    public async Task PublishRentFinish_Success_AcknowledgesMessages()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        int tenant = NextTenant();

        IOutboxMessagePublisher publisher = Services.GetRequiredService<IOutboxMessagePublisher>();
        ulong published = await publisher.PublishBatchAsync(
            [new TestMessage("a", 1), new TestMessage("b", 2), new TestMessage("c", 3)], tenant, ct);

        Assert.Equal(3UL, published);

        OutboxMessageFilter filter = OutboxRedisFixture.CreateFilter<TestMessage>(tenant, "success-group");
        IOutboxContextOperations<TestMessage>[] buffer = new IOutboxContextOperations<TestMessage>[8];

        int rented = await Manager.RentDelivery<TestMessage>(buffer, TimeSpan.FromMinutes(1), filter, ct);

        Assert.Equal(3, rented);
        Assert.Equal(["a", "b", "c"], buffer.Take(rented).Select(m => m.Payload.PayloadId));
        Assert.All(buffer.Take(rented), m => Assert.Equal(0, m.DeliveryInfo.Attempt));
        Assert.All(buffer.Take(rented), m => Assert.NotEqual(Guid.Empty, m.TraceId));
        Assert.Equal(rented, buffer.Take(rented).Select(m => m.TraceId).Distinct().Count());

        foreach (IOutboxContextOperations<TestMessage> context in buffer.Take(rented))
            context.Ok();

        int finished = await Manager.ReturnDelivery<TestMessage>(buffer.AsMemory(0, rented), filter, ct);
        Assert.Equal(3, finished);
        Assert.Equal(0, await Manager.ReturnDelivery<TestMessage>(buffer.AsMemory(0, rented), filter, ct));

        // The group cursor has moved past every entry and none is due, so a second poll finds nothing.
        OutboxMessageFilter next = filter with { TransactId = Guid.CreateVersion7().ToString("N"), NowDate = DateTimeOffset.UtcNow };
        int again = await Manager.RentDelivery<TestMessage>(buffer, TimeSpan.FromMinutes(1), next, ct);
        Assert.Equal(0, again);

        // Acknowledged entries leave no pending messages behind.
        StreamPendingInfo pending = await Database.StreamPendingAsync(StreamKey(tenant, filter), filter.ConsumerGroupId);
        Assert.Equal(0, pending.PendingMessageCount);
    }

    [Fact]
    public async Task Postpone_LeavesTheEntryPendingUntilClaimIdle()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        int tenant = NextTenant();

        IOutboxMessagePublisher publisher = Services.GetRequiredService<IOutboxMessagePublisher>();
        await publisher.PublishBatchAsync([new TestMessage("later")], tenant, ct);

        try
        {
            Settings.ConsumeSettings.PendingClaimIdle = TimeSpan.FromMilliseconds(100);

            OutboxMessageFilter filter = OutboxRedisFixture.CreateFilter<TestMessage>(tenant, "postpone-group");
            IOutboxContextOperations<TestMessage>[] buffer = new IOutboxContextOperations<TestMessage>[4];

            int rented = await Manager.RentDelivery<TestMessage>(buffer, TimeSpan.FromMinutes(1), filter, ct);
            Assert.Equal(1, rented);

            buffer[0].Postpone(TimeSpan.FromMinutes(5), "not yet");
            int finished = await Manager.ReturnDelivery<TestMessage>(buffer.AsMemory(0, rented), filter, ct);
            Assert.Equal(1, finished);

            // Postponing writes nothing: the entry simply stays in the pending entries list.
            StreamPendingInfo pending = await Database.StreamPendingAsync(StreamKey(tenant, filter), filter.ConsumerGroupId);
            Assert.Equal(1, pending.PendingMessageCount);

            // A poll right away must not claim it — the entry has not been idle long enough yet.
            OutboxMessageFilter immediate = OutboxRedisFixture.CreateFilter<TestMessage>(
                tenant, filter.ConsumerGroupId, DateTimeOffset.UtcNow);

            Assert.Equal(0, await Manager.RentDelivery<TestMessage>(buffer, TimeSpan.FromMinutes(1), immediate, ct));

            await Task.Delay(250, ct);

            // Once the idle threshold passes, XAUTOCLAIM hands it to the next delivery call and the
            // delivery counter (not a provider-side hash) reports the new attempt.
            OutboxMessageFilter later = OutboxRedisFixture.CreateFilter<TestMessage>(
                tenant, filter.ConsumerGroupId, DateTimeOffset.UtcNow);

            rented = await Manager.RentDelivery<TestMessage>(buffer, TimeSpan.FromMinutes(1), later, ct);
            Assert.Equal(1, rented);
            Assert.Equal(1, buffer[0].DeliveryInfo.Attempt);
        }
        finally
        {
            Settings.ConsumeSettings.PendingClaimIdle = RedisOutboxConsumeSettings.Defaults.PendingClaimIdle;
        }
    }

    [Fact]
    public async Task Warn_LeavesTheEntryPendingAndIncrementsTheAttemptOnTheNextClaim()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        int tenant = NextTenant();

        IOutboxMessagePublisher publisher = Services.GetRequiredService<IOutboxMessagePublisher>();
        await publisher.PublishBatchAsync([new TestMessage("flaky")], tenant, ct);

        try
        {
            Settings.ConsumeSettings.PendingClaimIdle = TimeSpan.FromMilliseconds(100);

            OutboxMessageFilter filter = OutboxRedisFixture.CreateFilter<TestMessage>(tenant, "warn-group");
            IOutboxContextOperations<TestMessage>[] buffer = new IOutboxContextOperations<TestMessage>[4];

            int rented = await Manager.RentDelivery<TestMessage>(buffer, TimeSpan.FromMinutes(1), filter, ct);
            Assert.Equal(1, rented);
            Assert.Equal(0, buffer[0].DeliveryInfo.Attempt);

            buffer[0].Warn(new InvalidOperationException("temporary"), null, TimeSpan.Zero);
            await Manager.ReturnDelivery<TestMessage>(buffer.AsMemory(0, rented), filter, ct);

            await Task.Delay(250, ct);

            // A warning is a failed delivery, so the next claim reports attempt 1.
            OutboxMessageFilter later = OutboxRedisFixture.CreateFilter<TestMessage>(
                tenant, filter.ConsumerGroupId, DateTimeOffset.UtcNow);

            rented = await Manager.RentDelivery<TestMessage>(buffer, TimeSpan.FromMinutes(1), later, ct);
            Assert.Equal(1, rented);
            Assert.Equal(1, buffer[0].DeliveryInfo.Attempt);
        }
        finally
        {
            Settings.ConsumeSettings.PendingClaimIdle = RedisOutboxConsumeSettings.Defaults.PendingClaimIdle;
        }
    }

    [Fact]
    public async Task AbandonedBatch_IsClaimedAfterPendingClaimIdle()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        int tenant = NextTenant();

        IOutboxMessagePublisher publisher = Services.GetRequiredService<IOutboxMessagePublisher>();
        await publisher.PublishBatchAsync([new TestMessage("orphan")], tenant, ct);

        try
        {
            Settings.ConsumeSettings.PendingClaimIdle = TimeSpan.FromMilliseconds(100);

            OutboxMessageFilter filter = OutboxRedisFixture.CreateFilter<TestMessage>(tenant, "orphan-group");
            IOutboxContextOperations<TestMessage>[] buffer = new IOutboxContextOperations<TestMessage>[4];

            // The worker that rents this message never finishes, exactly like a crashed instance.
            Assert.Equal(1, await Manager.RentDelivery<TestMessage>(buffer, TimeSpan.FromMinutes(1), filter, ct));

            await Task.Delay(250, ct);

            OutboxMessageFilter later = OutboxRedisFixture.CreateFilter<TestMessage>(
                tenant, filter.ConsumerGroupId, DateTimeOffset.UtcNow);

            int rented = await Manager.RentDelivery<TestMessage>(buffer, TimeSpan.FromMinutes(1), later, ct);

            Assert.Equal(1, rented);
            Assert.Equal("orphan", buffer[0].Payload.PayloadId);
            Assert.Equal(1, buffer[0].DeliveryInfo.Attempt);
        }
        finally
        {
            Settings.ConsumeSettings.PendingClaimIdle = RedisOutboxConsumeSettings.Defaults.PendingClaimIdle;
        }
    }

    [Fact]
    public async Task PoisonMessage_IsDroppedAfterMaxDeliveryAttempts()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        int tenant = NextTenant();

        IOutboxMessagePublisher publisher = Services.GetRequiredService<IOutboxMessagePublisher>();
        await publisher.PublishBatchAsync([new TestMessage("poison")], tenant, ct);

        try
        {
            Settings.ConsumeSettings.PendingClaimIdle = TimeSpan.FromMilliseconds(50);
            Settings.ConsumeSettings.MaxDeliveryAttempts = 1;

            OutboxMessageFilter filter = OutboxRedisFixture.CreateFilter<TestMessage>(tenant, "poison-group");
            IOutboxContextOperations<TestMessage>[] buffer = new IOutboxContextOperations<TestMessage>[4];
            RedisKey streamKey = StreamKey(tenant, filter);

            // First delivery. The worker never calls ReturnDelivery — a consumer that crashes on
            // this payload would leave it pending forever.
            Assert.Equal(1, await Manager.RentDelivery<TestMessage>(buffer, TimeSpan.FromMinutes(1), filter, ct));

            await Task.Delay(250, ct);

            // The second claim sees delivery count 2 > MaxDeliveryAttempts 1: the default poison
            // handler logs and the provider acknowledges, never handing it to the consumer again.
            OutboxMessageFilter later = OutboxRedisFixture.CreateFilter<TestMessage>(
                tenant, filter.ConsumerGroupId, DateTimeOffset.UtcNow);

            Assert.Equal(0, await Manager.RentDelivery<TestMessage>(buffer, TimeSpan.FromMinutes(1), later, ct));

            StreamPendingInfo pending = await Database.StreamPendingAsync(streamKey, filter.ConsumerGroupId);
            Assert.Equal(0, pending.PendingMessageCount);

            // No dead-letter stream: the entry itself stays in the message stream until retention
            // trims it, so it is still available for inspection.
            Assert.Equal(1, await Database.StreamLengthAsync(streamKey));
        }
        finally
        {
            Settings.ConsumeSettings.PendingClaimIdle = RedisOutboxConsumeSettings.Defaults.PendingClaimIdle;
            Settings.ConsumeSettings.MaxDeliveryAttempts = RedisOutboxConsumeSettings.Defaults.MaxDeliveryAttempts;
        }
    }

    [Fact]
    public async Task PermanentError_IsDroppedAndAcknowledged()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        int tenant = NextTenant();

        IOutboxMessagePublisher publisher = Services.GetRequiredService<IOutboxMessagePublisher>();
        await publisher.PublishBatchAsync([new TestMessage("broken", 42)], tenant, ct);

        OutboxMessageFilter filter = OutboxRedisFixture.CreateFilter<TestMessage>(tenant, "dropped-group");
        IOutboxContextOperations<TestMessage>[] buffer = new IOutboxContextOperations<TestMessage>[4];

        int rented = await Manager.RentDelivery<TestMessage>(buffer, TimeSpan.FromMinutes(1), filter, ct);
        Assert.Equal(1, rented);

        buffer[0].Fail(new InvalidOperationException("boom"), "permanent");
        int finished = await Manager.ReturnDelivery<TestMessage>(buffer.AsMemory(0, rented), filter, ct);
        Assert.Equal(1, finished);

        // The default poison handler drops it; the entry is acknowledged, never re-delivered.
        StreamPendingInfo pending = await Database.StreamPendingAsync(StreamKey(tenant, filter), filter.ConsumerGroupId);
        Assert.Equal(0, pending.PendingMessageCount);

        OutboxMessageFilter later = OutboxRedisFixture.CreateFilter<TestMessage>(
            tenant, filter.ConsumerGroupId, DateTimeOffset.UtcNow.AddSeconds(1));
        Assert.Equal(0, await Manager.RentDelivery<TestMessage>(buffer, TimeSpan.FromMinutes(1), later, ct));
    }

    [Fact]
    public async Task ExtendDelivery_ResetsIdleTimeWithoutConsumingAnAttempt()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        int tenant = NextTenant();

        IOutboxMessagePublisher publisher = Services.GetRequiredService<IOutboxMessagePublisher>();
        await publisher.PublishBatchAsync([new TestMessage("slow")], tenant, ct);

        OutboxMessageFilter filter = OutboxRedisFixture.CreateFilter<TestMessage>(tenant, "extend-group");
        IOutboxContextOperations<TestMessage>[] buffer = new IOutboxContextOperations<TestMessage>[4];

        Assert.Equal(1, await Manager.RentDelivery<TestMessage>(buffer, TimeSpan.FromSeconds(5), filter, ct));

        await Task.Delay(500, ct);

        // The renewal addresses the same consumer (TransactId), resets the idle time and must not
        // count as another delivery.
        int extended = await Manager.ExtendDeliveryAsync(TimeSpan.FromMinutes(10), filter, ct);
        Assert.Equal(1, extended);

        StreamPendingMessageInfo[] pending = await Database.StreamPendingMessagesAsync(
            StreamKey(tenant, filter),
            filter.ConsumerGroupId,
            count: 10,
            consumerName: RedisOutboxGroupRegistry.ConsumerName(filter.TransactId),
            minId: null,
            maxId: null);

        Assert.Single(pending);
        Assert.Equal(1, pending[0].DeliveryCount);
        Assert.True(
            pending[0].IdleTimeInMilliseconds < 400,
            "the renewal must reset the idle clock, not merely leave it where it was");
    }

    [Fact]
    public async Task TenantDetector_ReportsEveryPublishedTenant()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        int first = NextTenant();
        int second = NextTenant();

        IOutboxMessagePublisher publisher = Services.GetRequiredService<IOutboxMessagePublisher>();
        await publisher.PublishBatchAsync([new TestMessage("1")], first, ct);
        await publisher.PublishBatchAsync([new TestMessage("2")], second, ct);

        IOutboxTenantDetector detector = Services.GetRequiredService<IOutboxTenantDetector>();
        int[] tenants = await detector.GetTenantIdsAsync(ct);

        Assert.Contains(first, tenants);
        Assert.Contains(second, tenants);
    }

    [Fact]
    public async Task PublishWithContext_IsRejected()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;

        IOutboxMessagePublisher publisher = Services.GetRequiredService<IOutboxMessagePublisher>();

        await Assert.ThrowsAsync<NotSupportedException>(async () =>
            await publisher.PublishBatchAsync([new TestMessage("x")], NextTenant(), new(Context: new object()), ct));
    }

    private RedisKey StreamKey(int tenant, OutboxMessageFilter filter)
        => Settings.KeySettings.StreamKey(tenant, filter.Part, filter.PayloadType);
}
