using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Sa.Outbox.Delivery;
using Sa.Outbox.PlugServices;
using Sa.Outbox.Publication;
using Sa.Outbox.Redis.Configuration;
using Sa.Outbox.Redis.Poison;
using Sa.Outbox.Serialization;
using StackExchange.Redis;
using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using System.Text;

namespace Sa.Outbox.RedisTests;

/// <summary>Records what the provider hands to the poison handler so the tests can assert on it.</summary>
public sealed class RecordingPoisonHandler : IRedisOutboxPoisonHandler
{
    private readonly ConcurrentQueue<RedisOutboxPoisonMessage> _messages = new();

    /// <summary>When set, <see cref="Handle"/> throws so the provider must leave the entry pending.</summary>
    public bool Throw { get; set; }
    public Func<ValueTask>? BeforeAccept { get; set; }

    public RedisOutboxPoisonMessage[] Messages => [.. _messages];

    public void Reset()
    {
        _messages.Clear();
        Throw = false;
        BeforeAccept = null;
    }

    public ValueTask HandleAsync(RedisOutboxPoisonMessage message, CancellationToken cancellationToken)
    {
        if (Throw)
            throw new InvalidOperationException("poison handler failure");

        _messages.Enqueue(message);
        return BeforeAccept?.Invoke() ?? ValueTask.CompletedTask;
    }
}

/// <summary>
/// A fixture with a recording poison handler. The base fixture would register the default drop
/// handler; the derived constructor replaces it before the provider is built.
/// </summary>
public sealed class OutboxRedisPoisonFixture : OutboxRedisFixture
{
    public RecordingPoisonHandler Handler { get; } = new();

    internal RentClock Clock { get; } = new();
    internal HookSerializer Serializer { get; } = new();

    internal sealed class RentClock : TimeProvider
    {
        private long _ticks;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => Interlocked.Read(ref _ticks);
        public void Advance(TimeSpan duration) => Interlocked.Add(ref _ticks, duration.Ticks);
    }

    internal sealed class HookSerializer : IOutboxMessageSerializer
    {
        public Action? OnDeserialize { get; set; }
        public T? Deserialize<T>(Stream stream)
        {
            OnDeserialize?.Invoke();
            return JsonOutboxMessageSerializer.Instance.Deserialize<T>(stream);
        }

        public void Serialize<T>(Stream stream, T value) => JsonOutboxMessageSerializer.Instance.Serialize(stream, value);
    }

    public OutboxRedisPoisonFixture()
    {
        Services.AddSingleton<TimeProvider>(Clock);
        Services.AddSingleton<IOutboxMessageSerializer>(Serializer);
        Services.RemoveAll<IRedisOutboxPoisonHandler>();
        Services.AddSingleton<IRedisOutboxPoisonHandler>(Handler);
    }
}

public class OutboxRedisPoisonTests(OutboxRedisPoisonFixture fixture) : IClassFixture<OutboxRedisPoisonFixture>
{
    private static int s_tenant = 3000;

    private static int NextTenant() => Interlocked.Increment(ref s_tenant);

    private IServiceProvider Services => fixture.ServiceProvider;

    private IDatabase Database => Services.GetRequiredService<IDatabase>();

    private IOutboxDeliveryManager Manager => Services.GetRequiredService<IOutboxDeliveryManager>();

    private IOutboxMessagePublisher Publisher => Services.GetRequiredService<IOutboxMessagePublisher>();

    private RedisOutboxSettings Settings => Services.GetRequiredService<RedisOutboxSettings>();

    [Theory]
    [InlineData("{", false)]
    [InlineData("null", false)]
    [InlineData("{", true)]
    [InlineData("{", true, true)]
    public async Task InvalidEntryDoesNotConsumeHealthyNeighborsAttempts(string payload, bool refuse, bool timeout = false)
    {
        var ct = TestContext.Current.CancellationToken;
        int tenant = NextTenant();
        var filter = OutboxRedisFixture.CreateFilter<TestMessage>(tenant, "mixed");
        var stream = StreamKey(tenant, filter);
        fixture.Handler.Reset();
        fixture.Handler.Throw = refuse && !timeout;
        if (timeout) fixture.Handler.BeforeAccept = () => throw new TaskCanceledException("local timeout");
        try
        {
            await Publisher.PublishAsync(new TestMessage("first"), tenant, ct);
            var badId = await Database.StreamAddAsync(stream,
                [new NameValueEntry("i", "bad"), new NameValueEntry("p", payload),
                 new NameValueEntry("c", filter.NowDate.ToUnixTimeMilliseconds())]);
            await Publisher.PublishAsync(new TestMessage("last"), tenant, ct);
            var buffer = new IOutboxContextOperations<TestMessage>[3];
            Assert.Equal(2, await Manager.RentDelivery<TestMessage>(buffer, TimeSpan.FromMinutes(1), filter, ct));
            Assert.Equal("first", buffer[0].PayloadId);
            Assert.Equal("last", buffer[1].PayloadId);
            buffer[0].Ok();
            buffer[1].Ok();
            Assert.Equal(2, await Manager.ReturnDelivery<TestMessage>(buffer.AsMemory(0, 2), filter, ct));
            var pending = await Database.StreamPendingAsync(stream, filter.ConsumerGroupId);
            Assert.Equal(refuse ? 1 : 0, pending.PendingMessageCount);
            if (refuse)
            {
                Assert.Equal(badId, pending.LowestPendingMessageId);
            }
            else
            {
                var failure = Assert.Single(fixture.Handler.Messages);
                Assert.Equal("bad", failure.PayloadId);
                Assert.Equal(payload, Encoding.UTF8.GetString(failure.Payload.Span));
                Assert.Equal(1, failure.Attempt);
                Assert.NotNull(failure.Exception);
            }
        }
        finally
        {
            fixture.Handler.Reset();
        }
    }

    [Fact]
    public async Task CancellationDuringPoisonHandlingLeavesTheEntryPending()
    {
        using var source = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var filter = OutboxRedisFixture.CreateFilter<TestMessage>(NextTenant(), "cancel-poison");
        var stream = StreamKey(filter.TenantId, filter);
        var id = await Database.StreamAddAsync(stream, [new NameValueEntry("p", "{")]);
        fixture.Handler.Reset();
        try
        {
            fixture.Handler.BeforeAccept = () =>
            {
                source.Cancel();
                return ValueTask.CompletedTask;
            };
            var buffer = new IOutboxContextOperations<TestMessage>[1];
            var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                Manager.RentDelivery<TestMessage>(buffer, TimeSpan.FromMinutes(1), filter, source.Token));
            Assert.Equal(source.Token, error.CancellationToken);
            Assert.Equal(id, (await Database.StreamPendingAsync(stream, filter.ConsumerGroupId)).LowestPendingMessageId);
        }
        finally
        {
            fixture.Handler.Reset();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RentExcludesHealthyEntriesStolenDuringPoisonHandling(bool stealBoth)
    {
        var ct = TestContext.Current.CancellationToken;
        var filter = OutboxRedisFixture.CreateFilter<TestMessage>(NextTenant(), "mixed-owner");
        var stream = StreamKey(filter.TenantId, filter);
        fixture.Handler.Reset();
        try
        {
            await Publisher.PublishBatchAsync([new TestMessage("first"), new TestMessage("second")], filter.TenantId, ct);
            RedisValue[] stolen = [.. (await Database.StreamRangeAsync(stream)).Take(stealBoth ? 2 : 1).Select(e => e.Id)];
            await Database.StreamAddAsync(stream, [new NameValueEntry("p", "{")]);
            fixture.Handler.BeforeAccept = async () =>
            {
                await Database.StreamClaimIdsOnlyAsync(stream, filter.ConsumerGroupId, "competitor", 0, stolen);
                throw new TaskCanceledException("local handler timeout");
            };
            var buffer = new IOutboxContextOperations<TestMessage>[3];
            int rented = await Manager.RentDelivery<TestMessage>(buffer, TimeSpan.FromMinutes(1), filter, ct);
            Assert.Equal(2 - stolen.Length, rented);
            if (!stealBoth)
            {
                Assert.Equal("second", buffer[0].PayloadId);
                buffer[0].Ok();
                Assert.Equal(1, await Manager.ReturnDelivery<TestMessage>(buffer.AsMemory(0, rented), filter, ct));
            }
            var pending = await Database.StreamPendingMessagesAsync(stream, filter.ConsumerGroupId, 3, "competitor", null, null);
            Assert.Equal(stolen, pending.Select(row => row.MessageId));
            Assert.Equal(stolen.Length + 1, (await Database.StreamPendingAsync(stream, filter.ConsumerGroupId)).PendingMessageCount);
        }
        finally
        {
            fixture.Handler.Reset();
        }
    }

    [Fact]
    public async Task CancellationOnAttemptLimitLeavesFreshEntryUnread()
    {
        var ct = TestContext.Current.CancellationToken;
        using var source = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var filter = OutboxRedisFixture.CreateFilter<TestMessage>(NextTenant(), "cancel-limit");
        var stream = StreamKey(filter.TenantId, filter);
        var previous = Settings.ConsumeSettings.MaxDeliveryAttempts;
        fixture.Handler.Reset();
        try
        {
            Settings.ConsumeSettings.MaxDeliveryAttempts = 1;
            var buffer = new IOutboxContextOperations<TestMessage>[2];
            await Publisher.PublishAsync(new TestMessage("old"), filter.TenantId, ct);
            Assert.Equal(1, await Manager.RentDelivery<TestMessage>(buffer, TimeSpan.FromMinutes(1), filter, ct));
            var oldId = Assert.Single(await Database.StreamRangeAsync(stream)).Id;
            await Database.ExecuteAsync("XCLAIM", stream, filter.ConsumerGroupId, "abandoned", 0, oldId,
                "IDLE", (long)Settings.ConsumeSettings.PendingClaimIdle.TotalMilliseconds + 1000, "JUSTID");
            await Publisher.PublishAsync(new TestMessage("fresh"), filter.TenantId, ct);
            fixture.Handler.BeforeAccept = () =>
            {
                source.Cancel();
                return ValueTask.CompletedTask;
            };
            var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                Manager.RentDelivery<TestMessage>(buffer, TimeSpan.FromMinutes(1),
                    filter with { TransactId = "cancelled" }, source.Token));
            Assert.Equal(source.Token, error.CancellationToken);
            Assert.Equal("old", Assert.Single(fixture.Handler.Messages).PayloadId);
            var pending = await Database.StreamPendingAsync(stream, filter.ConsumerGroupId);
            Assert.Equal(1, pending.PendingMessageCount);
            Assert.Equal(oldId, pending.LowestPendingMessageId);

            fixture.Handler.Reset();
            var next = filter with { TransactId = "next" };
            Assert.Equal(1, await Manager.RentDelivery<TestMessage>(buffer, TimeSpan.FromMinutes(1), next, ct));
            Assert.Equal("fresh", buffer[0].PayloadId);
            Assert.Equal(0, buffer[0].DeliveryInfo.Attempt);
            buffer[0].Ok();
            Assert.Equal(1, await Manager.ReturnDelivery<TestMessage>(buffer.AsMemory(0, 1), next, ct));
        }
        finally
        {
            Settings.ConsumeSettings.MaxDeliveryAttempts = previous;
            fixture.Handler.Reset();
        }
    }

    [Fact]
    public async Task SlowCleanDeserializationExcludesReclaimedEntry()
    {
        var ct = TestContext.Current.CancellationToken;
        var filter = OutboxRedisFixture.CreateFilter<TestMessage>(NextTenant(), "slow-clean");
        var stream = StreamKey(filter.TenantId, filter);
        await Publisher.PublishBatchAsync([new TestMessage("first"), new TestMessage("second")], filter.TenantId, ct);
        var id = (await Database.StreamRangeAsync(stream))[0].Id;
        fixture.Serializer.OnDeserialize = () =>
        {
            fixture.Serializer.OnDeserialize = null;
            fixture.Clock.Advance(Settings.ConsumeSettings.PendingClaimIdle);
            Database.StreamClaimIdsOnly(stream, filter.ConsumerGroupId, "competitor", 0, [id]);
        };
        try
        {
            var buffer = new IOutboxContextOperations<TestMessage>[2];
            Assert.Equal(1, await Manager.RentDelivery<TestMessage>(buffer, TimeSpan.FromMinutes(1), filter, ct));
            Assert.Equal("second", buffer[0].PayloadId);
            buffer[0].Ok();
            Assert.Equal(1, await Manager.ReturnDelivery<TestMessage>(buffer.AsMemory(0, 1), filter, ct));
            Assert.Equal(id, Assert.Single(await Database.StreamPendingMessagesAsync(stream,
                filter.ConsumerGroupId, 2, "competitor", null, null)).MessageId);
        }
        finally
        {
            fixture.Serializer.OnDeserialize = null;
        }
    }

    [Fact]
    public async Task OwnershipRefreshCompactsAcrossPageBoundaryInStreamOrder()
    {
        var ct = TestContext.Current.CancellationToken;
        var filter = OutboxRedisFixture.CreateFilter<TestMessage>(NextTenant(), "paged-owner");
        var stream = StreamKey(filter.TenantId, filter);
        TestMessage[] messages = [.. Enumerable.Range(0, 515).Select(i => new TestMessage($"msg-{i}"))];
        await Publisher.PublishBatchAsync(messages, filter.TenantId, ct);
        var entries = await Database.StreamRangeAsync(stream);
        RedisValue[] stolen = [entries[511].Id, entries[512].Id];
        await Database.StreamAddAsync(stream, [new NameValueEntry("p", "{")]);
        fixture.Handler.Reset();
        fixture.Handler.BeforeAccept = async () =>
        {
            await Database.StreamClaimIdsOnlyAsync(stream, filter.ConsumerGroupId, "competitor", 0, stolen);
        };
        try
        {
            var buffer = new IOutboxContextOperations<TestMessage>[messages.Length + 1];
            int rented = await Manager.RentDelivery<TestMessage>(buffer, TimeSpan.FromMinutes(1), filter, ct);
            Assert.Equal(messages.Length - stolen.Length, rented);
            Assert.Equal(messages.Where((_, i) => i is not (511 or 512)).Select(m => m.PayloadId),
                buffer.Take(rented).Select(m => m.PayloadId));
            foreach (var context in buffer.Take(rented))
            {
                Assert.Equal(0, context.DeliveryInfo.Attempt);
                context.Ok();
            }
            Assert.Equal(rented, await Manager.ReturnDelivery<TestMessage>(buffer.AsMemory(0, rented), filter, ct));
            Assert.Equal(stolen, (await Database.StreamPendingMessagesAsync(stream,
                filter.ConsumerGroupId, messages.Length, RedisValue.Null, null, null)).Select(row => row.MessageId));
        }
        finally
        {
            fixture.Handler.Reset();
        }
    }

    [Fact]
    public async Task SlowPoisonHandlerKeepsHealthyLeaseAliveWithoutSpendingAttempts()
    {
        var ct = TestContext.Current.CancellationToken;
        var filter = OutboxRedisFixture.CreateFilter<TestMessage>(NextTenant(), "slow-poison");
        var stream = StreamKey(filter.TenantId, filter);
        var previous = Settings.ConsumeSettings.PendingClaimIdle;
        fixture.Handler.Reset();
        try
        {
            Settings.ConsumeSettings.PendingClaimIdle = TimeSpan.FromSeconds(1);
            await Publisher.PublishAsync(new TestMessage("healthy"), filter.TenantId, ct);
            await Database.StreamAddAsync(stream, [new NameValueEntry("p", "{")]);
            StreamEntry[]? claimed = null;
            fixture.Handler.BeforeAccept = async () =>
            {
                await Task.Delay(TimeSpan.FromMilliseconds(1500), ct);
                claimed = (await Database.StreamAutoClaimAsync(stream, filter.ConsumerGroupId, "competitor", 1000, "0-0", 2)).ClaimedEntries;
            };
            var buffer = new IOutboxContextOperations<TestMessage>[2];
            Assert.Equal(1, await Manager.RentDelivery<TestMessage>(buffer, TimeSpan.FromMinutes(1), filter, ct));
            Assert.NotNull(claimed);
            Assert.Empty(claimed);
            var pending = Assert.Single(await Database.StreamPendingMessagesAsync(stream, filter.ConsumerGroupId, 2,
                Redis.Commands.RedisOutboxGroupRegistry.ConsumerName(filter.TransactId), null, null));
            Assert.Equal(1, pending.DeliveryCount);
            buffer[0].Ok();
            Assert.Equal(1, await Manager.ReturnDelivery<TestMessage>(buffer.AsMemory(0, 1), filter, ct));
        }
        finally
        {
            Settings.ConsumeSettings.PendingClaimIdle = previous;
            fixture.Handler.Reset();
        }
    }

    [Fact]
    public async Task PoisonAcknowledgementCannotRemoveAReclaimedEntry()
    {
        var ct = TestContext.Current.CancellationToken;
        int tenant = NextTenant();
        var filter = OutboxRedisFixture.CreateFilter<TestMessage>(tenant, "poison-owner");
        var stream = StreamKey(tenant, filter);
        var id = await Database.StreamAddAsync(stream, [new NameValueEntry("p", "{")]);
        fixture.Handler.Reset();
        try
        {
            fixture.Handler.BeforeAccept = async () =>
            {
                await Database.StreamClaimIdsOnlyAsync(stream, filter.ConsumerGroupId, "next", 0, [id]);
            };
            var buffer = new IOutboxContextOperations<TestMessage>[1];
            Assert.Equal(0, await Manager.RentDelivery<TestMessage>(buffer, TimeSpan.FromMinutes(1), filter, ct));
            Assert.Single(fixture.Handler.Messages);
            Assert.Single(await Database.StreamPendingMessagesAsync(stream, filter.ConsumerGroupId, 1, "next", null, null));
        }
        finally
        {
            fixture.Handler.Reset();
        }
    }

    [Theory]
    [InlineData(0, false)]
    [InlineData(1, false)]
    [InlineData(2, false)]
    [InlineData(0, true)]
    public async Task DeadMetric_OnlyCountsNewAcknowledgements(int alreadyAcked, bool refuse)
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        int tenant = NextTenant();
        var filter = OutboxRedisFixture.CreateFilter<TestMessage>(tenant, $"dead-metric-{tenant}");
        var stream = StreamKey(tenant, filter);
        var recorded = new List<(long Count, object? Provider, object? Outcome)>();
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, current) =>
        {
            if (instrument.Name == "outbox.deliver.messages") current.EnableMeasurementEvents(instrument);
        };
        listener.SetMeasurementEventCallback<long>((_, count, tags, _) =>
        {
            var values = tags.ToArray().ToDictionary(pair => pair.Key, pair => pair.Value);
            if (Equals(values["outbox.consumer_group"], filter.ConsumerGroupId))
                recorded.Add((count, values["outbox.provider"], values["outbox.outcome"]));
        });
        listener.Start();
        fixture.Handler.Reset();
        try
        {
            Settings.ConsumeSettings.PendingClaimIdle = TimeSpan.FromMilliseconds(50);
            Settings.ConsumeSettings.MaxDeliveryAttempts = 1;
            await Publisher.PublishBatchAsync([new TestMessage("first"), new TestMessage("second")], tenant, ct);
            var buffer = new IOutboxContextOperations<TestMessage>[2];
            Assert.Equal(2, await Manager.RentDelivery<TestMessage>(buffer, TimeSpan.FromMinutes(1), filter, ct));
            fixture.Handler.Throw = refuse;
            long competing = 0;
            if (alreadyAcked > 0)
            {
                var entries = await Database.StreamRangeAsync(stream);
                RedisValue[] ids = [.. entries.Take(alreadyAcked).Select(entry => entry.Id)];
                fixture.Handler.BeforeAccept = async () =>
                {
                    fixture.Handler.BeforeAccept = null;
                    competing = await Database.StreamAcknowledgeAsync(stream, filter.ConsumerGroupId, ids);
                };
            }

            await Task.Delay(250, ct);
            var later = OutboxRedisFixture.CreateFilter<TestMessage>(tenant, filter.ConsumerGroupId, DateTimeOffset.UtcNow);
            Assert.Equal(0, await Manager.RentDelivery<TestMessage>(buffer, TimeSpan.FromMinutes(1), later, ct));
            Assert.Equal(alreadyAcked, competing);
            var pending = await Database.StreamPendingAsync(stream, filter.ConsumerGroupId);
            Assert.Equal(refuse ? 2 : 0, pending.PendingMessageCount);
            if (refuse || alreadyAcked == 2) Assert.Empty(recorded);
            else Assert.Equal((2L - alreadyAcked, OutboxScope.DefaultKey, "dead"), Assert.Single(recorded));
        }
        finally
        {
            Settings.ConsumeSettings.PendingClaimIdle = RedisOutboxConsumeSettings.Defaults.PendingClaimIdle;
            Settings.ConsumeSettings.MaxDeliveryAttempts = RedisOutboxConsumeSettings.Defaults.MaxDeliveryAttempts;
            fixture.Handler.Reset();
        }
    }

    [Fact]
    public async Task MaxAttempts_InvokesHandlerAndAcknowledges()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        int tenant = NextTenant();

        fixture.Handler.Reset();

        Guid traceId = Guid.CreateVersion7();

        try
        {
            Settings.ConsumeSettings.PendingClaimIdle = TimeSpan.FromMilliseconds(50);
            Settings.ConsumeSettings.MaxDeliveryAttempts = 1;

            await Publisher.PublishBatchAsync([new TestMessage("poison", TraceId: traceId)], tenant, ct);

            OutboxMessageFilter filter = OutboxRedisFixture.CreateFilter<TestMessage>(tenant, "poison-handler-group");
            IOutboxContextOperations<TestMessage>[] buffer = new IOutboxContextOperations<TestMessage>[4];

            Assert.Equal(1, await Manager.RentDelivery<TestMessage>(buffer, TimeSpan.FromMinutes(1), filter, ct));

            await Task.Delay(250, ct);

            OutboxMessageFilter later = OutboxRedisFixture.CreateFilter<TestMessage>(
                tenant, filter.ConsumerGroupId, DateTimeOffset.UtcNow);

            Assert.Equal(0, await Manager.RentDelivery<TestMessage>(buffer, TimeSpan.FromMinutes(1), later, ct));

            RedisOutboxPoisonMessage message = Assert.Single(fixture.Handler.Messages);

            Assert.Equal("poison", message.PayloadId);
            Assert.Equal(traceId, message.TraceId);
            Assert.Equal(tenant, message.TenantId);
            Assert.Equal(filter.ConsumerGroupId, message.ConsumerGroup);
            Assert.Equal(filter.Part, message.Part);
            Assert.Equal(2, message.Attempt);
            Assert.Equal(DeliveryStatusCode.MaximumAttemptsError, message.StatusCode);
            Assert.Null(message.Exception);
            Assert.Contains("poison", Encoding.UTF8.GetString(message.Payload.Span));

            StreamPendingInfo pending = await Database.StreamPendingAsync(
                StreamKey(tenant, filter), filter.ConsumerGroupId);
            Assert.Equal(0, pending.PendingMessageCount);
        }
        finally
        {
            Settings.ConsumeSettings.PendingClaimIdle = RedisOutboxConsumeSettings.Defaults.PendingClaimIdle;
            Settings.ConsumeSettings.MaxDeliveryAttempts = RedisOutboxConsumeSettings.Defaults.MaxDeliveryAttempts;
            fixture.Handler.Reset();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PermanentOutcomeUsesOriginalBytesOnlyWhileOwned(bool reclaimed)
    {
        fixture.Handler.Reset();
        var ct = TestContext.Current.CancellationToken;
        int tenant = NextTenant();
        var filter = OutboxRedisFixture.CreateFilter<Dictionary<string, string>>(tenant, "raw");
        var key = StreamKey(tenant, filter);
        const string original = """{ "value": "original" }""";
        var id = await Database.StreamAddAsync(key,
            [new NameValueEntry("i", "raw"), new NameValueEntry("p", original),
             new NameValueEntry("c", filter.NowDate.ToUnixTimeMilliseconds())]);
        var buffer = new IOutboxContextOperations<Dictionary<string, string>>[1];
        Assert.Equal(1, await Manager.RentDelivery<Dictionary<string, string>>(buffer, TimeSpan.FromMinutes(1), filter, ct));
        buffer[0].Payload["value"] = "changed";
        buffer[0].Fail(new InvalidOperationException("failed"), "permanent");
        if (reclaimed) await Database.StreamClaimAsync(key, filter.ConsumerGroupId, "other", 0, [id]);
        Assert.Equal(reclaimed ? 0 : 1, await Manager.ReturnDelivery<Dictionary<string, string>>(buffer, filter, ct));
        if (reclaimed) Assert.Empty(fixture.Handler.Messages);
        else Assert.Equal(original, Encoding.UTF8.GetString(Assert.Single(fixture.Handler.Messages).Payload.Span));
    }

    [Fact]
    public async Task PermanentOutcome_InvokesHandlerWithTheConsumerException()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        int tenant = NextTenant();

        fixture.Handler.Reset();

        Guid traceId = Guid.CreateVersion7();

        await Publisher.PublishBatchAsync([new TestMessage("broken", 42, traceId)], tenant, ct);

        OutboxMessageFilter filter = OutboxRedisFixture.CreateFilter<TestMessage>(tenant, "permanent-handler-group");
        IOutboxContextOperations<TestMessage>[] buffer = new IOutboxContextOperations<TestMessage>[4];

        Assert.Equal(1, await Manager.RentDelivery<TestMessage>(buffer, TimeSpan.FromMinutes(1), filter, ct));

        buffer[0].Fail(new InvalidOperationException("boom"), "permanent");
        Assert.Equal(1, await Manager.ReturnDelivery<TestMessage>(buffer.AsMemory(0, 1), filter, ct));

        RedisOutboxPoisonMessage message = Assert.Single(fixture.Handler.Messages);

        Assert.Equal("broken", message.PayloadId);
        Assert.Equal(traceId, message.TraceId);
        Assert.Equal(DeliveryStatusCode.Error, message.StatusCode);
        Assert.Equal("permanent", message.StatusMessage);
        Assert.NotNull(message.Exception);
        Assert.Contains("boom", message.Exception.Message);
        Assert.Contains("broken", Encoding.UTF8.GetString(message.Payload.Span));

        StreamPendingInfo pending = await Database.StreamPendingAsync(
            StreamKey(tenant, filter), filter.ConsumerGroupId);
        Assert.Equal(0, pending.PendingMessageCount);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FinishDistinguishesLocalTimeoutFromCallerCancellation(bool cancelCaller)
    {
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var filter = OutboxRedisFixture.CreateFilter<TestMessage>(NextTenant(), "finish-timeout");
        var stream = StreamKey(filter.TenantId, filter);
        fixture.Handler.Reset();
        try
        {
            await Publisher.PublishBatchAsync([new TestMessage("bad"), new TestMessage("good")], filter.TenantId, caller.Token);
            var buffer = new IOutboxContextOperations<TestMessage>[2];
            Assert.Equal(2, await Manager.RentDelivery<TestMessage>(buffer, TimeSpan.FromMinutes(1), filter, caller.Token));
            buffer[0].Fail(new InvalidOperationException("bad"));
            buffer[1].Ok();
            fixture.Handler.BeforeAccept = () =>
            {
                if (cancelCaller) caller.Cancel();
                throw new TaskCanceledException("handler timeout");
            };
            var finish = Manager.ReturnDelivery<TestMessage>(buffer, filter, caller.Token);
            if (cancelCaller)
            {
                var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => finish);
                Assert.Equal(caller.Token, error.CancellationToken);
            }
            else
            {
                Assert.Equal(1, await finish);
            }
            var pending = await Database.StreamPendingAsync(stream, filter.ConsumerGroupId);
            Assert.Equal(cancelCaller ? 2 : 1, pending.PendingMessageCount);
            Assert.Equal(Redis.Commands.RedisStreamId.ToStreamId(buffer[0].RentToken), pending.LowestPendingMessageId);
        }
        finally
        {
            fixture.Handler.Reset();
        }
    }

    [Fact]
    public async Task HandlerFailure_LeavesTheEntryPending()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        int tenant = NextTenant();

        fixture.Handler.Reset();
        fixture.Handler.Throw = true;

        try
        {
            await Publisher.PublishBatchAsync([new TestMessage("keep-me")], tenant, ct);

            OutboxMessageFilter filter = OutboxRedisFixture.CreateFilter<TestMessage>(tenant, "failing-handler-group");
            IOutboxContextOperations<TestMessage>[] buffer = new IOutboxContextOperations<TestMessage>[4];

            Assert.Equal(1, await Manager.RentDelivery<TestMessage>(buffer, TimeSpan.FromMinutes(1), filter, ct));

            buffer[0].Fail(new InvalidOperationException("boom"), "permanent");
            Assert.Equal(0, await Manager.ReturnDelivery<TestMessage>(buffer.AsMemory(0, 1), filter, ct));

            // The handler threw, so the provider must not acknowledge: the message stays available.
            Assert.Empty(fixture.Handler.Messages);

            StreamPendingInfo pending = await Database.StreamPendingAsync(
                StreamKey(tenant, filter), filter.ConsumerGroupId);
            Assert.Equal(1, pending.PendingMessageCount);
        }
        finally
        {
            fixture.Handler.Reset();
        }
    }

    private RedisKey StreamKey(int tenant, OutboxMessageFilter filter)
        => Settings.KeySettings.StreamKey(tenant, filter.Part, filter.PayloadType);
}
