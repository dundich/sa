using Microsoft.Extensions.DependencyInjection;
using Sa.Outbox.Delivery;
using Sa.Outbox.PlugServices;
using Sa.Outbox.Publication;
using Sa.Outbox.Redis.Commands;
using Sa.Outbox.Redis.Configuration;
using Sa.Outbox.Redis.Services;
using Sa.Outbox.Serialization;
using StackExchange.Redis;
using System.Reflection;

namespace Sa.Outbox.RedisTests;

/// <summary>
/// Retention tests use the same container shape as the provider tests but get their own Redis
/// instance, because they enable trimming globally for the fixture.
/// </summary>
public class OutboxRedisRetentionTests(OutboxRedisFixture fixture) : IClassFixture<OutboxRedisFixture>
{
    private static int s_tenant = 2000;

    private static int NextTenant() => Interlocked.Increment(ref s_tenant);

    private IServiceProvider Services => fixture.ServiceProvider;

    private IDatabase Database => Services.GetRequiredService<IDatabase>();

    private IOutboxDeliveryManager Manager => Services.GetRequiredService<IOutboxDeliveryManager>();

    private IOutboxMessagePublisher Publisher => Services.GetRequiredService<IOutboxMessagePublisher>();

    private RedisOutboxSettings Settings => Services.GetRequiredService<RedisOutboxSettings>();

    private RedisOutboxRetentionSettings Retention => Settings.RetentionSettings;

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TrimCancellationCannotUndoCommittedPublish(bool cancelCaller)
    {
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        int tenant = NextTenant();
        var proxy = DispatchProxy.Create<IDatabase, BeforeTrimDatabase>();
        var hook = (BeforeTrimDatabase)proxy;
        hook.Database = Database;
        bool attempted = false;
        hook.BeforeTrim = () =>
        {
            attempted = true;
            if (cancelCaller) caller.Cancel();
            throw new TaskCanceledException("trim cancelled");
        };
        EnableRetention(TimeSpan.Zero);
        try
        {
            var command = CreatePublisher(proxy, JsonOutboxMessageSerializer.Instance);
            Assert.Equal(1UL, await command.ExecuteAsync(Batch(tenant), caller.Token));
            Assert.True(attempted);
            Assert.Equal(1, await Database.StreamLengthAsync(StreamKey(tenant)));
            Assert.True(await Database.SetContainsAsync(Settings.KeySettings.TenantsKey(), tenant));
        }
        finally
        {
            DisableRetention();
        }
    }

    [Fact]
    public async Task CancellationDuringSerializationStopsBeforeFirstAppend()
    {
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        int tenant = NextTenant();
        var command = CreatePublisher(Database, new CancellingSerializer(caller));
        var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            command.ExecuteAsync(Batch(tenant), caller.Token).AsTask());
        Assert.Equal(caller.Token, error.CancellationToken);
        Assert.False(await Database.KeyExistsAsync(StreamKey(tenant)));
        Assert.False(await Database.SetContainsAsync(Settings.KeySettings.TenantsKey(), tenant));
    }

    [Fact]
    public async Task PartialAppendLeavesNewTenantDiscoverable()
    {
        var ct = TestContext.Current.CancellationToken;
        int tenant = NextTenant();
        var key = StreamKey(tenant);
        // Only one auto-generated id remains. The second XADD must fail.
        await Database.StreamAddAsync(key, "seed", "seed", "18446744073709551615-18446744073709551614");
        var command = CreatePublisher(Database, JsonOutboxMessageSerializer.Instance);
        var batch = new OutboxMessageBatch<TestMessage>(
            new OutboxMessageBatchItem<TestMessage>[] { new("one", new("one")), new("two", new("two")) },
            new OutboxWriteTarget(tenant, OutboxRedisFixture.PartName));
        await Assert.ThrowsAsync<RedisServerException>(() => command.ExecuteAsync(batch, ct).AsTask());
        Assert.Equal(2, await Database.StreamLengthAsync(key));
        Assert.True(await Database.SetContainsAsync(Settings.KeySettings.TenantsKey(), tenant));
    }

    [Fact]
    public async Task FailedTenantRegistrationPreventsAppend()
    {
        var ct = TestContext.Current.CancellationToken;
        int tenant = NextTenant();
        var settings = new RedisOutboxSettings { KeySettings = { Prefix = "invalid-registry" } };
        await Database.StringSetAsync(settings.KeySettings.TenantsKey(), "wrong type");
        var command = new PublishMessagesCommand(Database, settings, JsonOutboxMessageSerializer.Instance,
            new RedisOutboxTrimmer(Database, settings, TimeProvider.System), TimeProvider.System);
        await Assert.ThrowsAsync<RedisServerException>(() => command.ExecuteAsync(Batch(tenant), ct).AsTask());
        Assert.False(await Database.KeyExistsAsync(settings.KeySettings.StreamKey(
            tenant, OutboxRedisFixture.PartName, nameof(TestMessage))));
    }

    private PublishMessagesCommand CreatePublisher(IDatabase trimDatabase, IOutboxMessageSerializer serializer)
        => new(Database, Settings, serializer,
            new RedisOutboxTrimmer(trimDatabase, Settings, TimeProvider.System), TimeProvider.System);

    private static OutboxMessageBatch<TestMessage> Batch(int tenant)
        => new(new OutboxMessageBatchItem<TestMessage>[] { new("one", new TestMessage("one")) },
            new OutboxWriteTarget(tenant, OutboxRedisFixture.PartName));

    private sealed class CancellingSerializer(CancellationTokenSource caller) : IOutboxMessageSerializer
    {
        public T? Deserialize<T>(Stream stream) => throw new NotSupportedException();

        public void Serialize<T>(Stream stream, T value)
        {
            JsonOutboxMessageSerializer.Instance.Serialize(stream, value);
            caller.Cancel();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TrimProtectsGroupCreatedImmediatelyBeforeDeletion(bool rentFirst)
    {
        var ct = TestContext.Current.CancellationToken;
        int tenant = NextTenant();
        var stream = StreamKey(tenant);
        await PublishAsync(tenant, ct, "a", "b", "c");
        await Database.StreamCreateConsumerGroupAsync(stream, "caught-up", "$");
        var proxy = DispatchProxy.Create<IDatabase, BeforeTrimDatabase>();
        var hook = (BeforeTrimDatabase)proxy;
        hook.Database = Database;
        hook.BeforeTrim = () =>
        {
            Database.StreamCreateConsumerGroup(stream, "late", "0-0");
            if (rentFirst) Database.StreamReadGroup(stream, "late", "reader", ">", 1);
        };

        EnableRetention(TimeSpan.Zero);
        try
        {
            await new RedisOutboxTrimmer(proxy, Settings, TimeProvider.System).TrimAfterPublishAsync(stream, ct);
            Assert.Null(hook.BeforeTrim);
            Assert.Equal(["a", "b", "c"], (await Database.StreamRangeAsync(stream)).Select(e => (string?)e["i"]));
            Assert.Equal(rentFirst ? 1 : 0, (await Database.StreamPendingAsync(stream, "late")).PendingMessageCount);

            // Prove the same trim path actually deletes records once the blocking group leaves.
            await Database.StreamDeleteConsumerGroupAsync(stream, "late");
            await new RedisOutboxTrimmer(proxy, Settings, TimeProvider.System).TrimAfterPublishAsync(stream, ct);
            Assert.Equal(1, await Database.StreamLengthAsync(stream));
        }
        finally
        {
            DisableRetention();
        }
    }

    // Inject the group at the last client-side boundary before the mutating Redis command.
    public class BeforeTrimDatabase : DispatchProxy
    {
        public IDatabase? Database { get; set; }
        public Action? BeforeTrim { get; set; }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            ArgumentNullException.ThrowIfNull(targetMethod);
            if (targetMethod.Name is "StreamTrimByMinIdAsync" or "ScriptEvaluateAsync")
            {
                BeforeTrim?.Invoke();
                BeforeTrim = null;
            }
            return targetMethod.Invoke(Database, args);
        }
    }

    [Fact]
    public async Task StreamTrim_KeepsPendingEntriesAndRemovesAcknowledgedOnes()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        int tenant = NextTenant();

        EnableRetention(streamMaxAge: TimeSpan.Zero);

        try
        {
            RedisKey stream = StreamKey(tenant);
            await PublishAsync(tenant, ct, "a", "b", "c");

            OutboxMessageFilter filter = OutboxRedisFixture.CreateFilter<TestMessage>(tenant, "retention-group");
            IOutboxContextOperations<TestMessage>[] buffer = new IOutboxContextOperations<TestMessage>[8];

            // All three entries are pending now: the oldest pending id is the safe floor, so the
            // publish below must not remove anything.
            Assert.Equal(3, await Manager.RentDelivery<TestMessage>(buffer, TimeSpan.FromMinutes(1), filter, ct));

            await Task.Delay(20, ct);
            await PublishAsync(tenant, ct, "d");

            Assert.Equal(4, await Database.StreamLengthAsync(stream));

            foreach (IOutboxContextOperations<TestMessage> context in buffer.Take(3))
            {
                context.Ok();
            }

            Assert.Equal(3, await Manager.ReturnDelivery<TestMessage>(buffer.AsMemory(0, 3), filter, ct));

            // No pending entries remain, so the group cursor (c) is the floor: everything before it
            // is delivered and acknowledged and can be dropped.
            await Task.Delay(20, ct);
            await PublishAsync(tenant, ct, "e");

            Assert.Equal(3, await Database.StreamLengthAsync(stream));

            StreamEntry[] remaining = await Database.StreamRangeAsync(stream);
            Assert.Equal(["c", "d", "e"], remaining.Select(e => (string?)e["i"]));
        }
        finally
        {
            DisableRetention();
        }
    }

    [Fact]
    public async Task RetentionDisabled_NeverTrims()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        int tenant = NextTenant();

        Assert.False(Retention.Enabled);

        await PublishAsync(tenant, ct, "a", "b", "c");

        OutboxMessageFilter filter = OutboxRedisFixture.CreateFilter<TestMessage>(tenant, "disabled-group");
        IOutboxContextOperations<TestMessage>[] buffer = new IOutboxContextOperations<TestMessage>[8];

        Assert.Equal(3, await Manager.RentDelivery<TestMessage>(buffer, TimeSpan.FromMinutes(1), filter, ct));

        foreach (IOutboxContextOperations<TestMessage> context in buffer.Take(3))
        {
            context.Ok();
        }

        await Manager.ReturnDelivery<TestMessage>(buffer.AsMemory(0, 3), filter, ct);

        // Acknowledged entries stay in the stream when retention is off; the publish only appends.
        await PublishAsync(tenant, ct, "d");

        Assert.Equal(4, await Database.StreamLengthAsync(StreamKey(tenant)));
    }

    private Task PublishAsync(int tenant, CancellationToken ct, params string[] ids)
        => Publisher.PublishBatchAsync(ids.Select(id => new TestMessage(id)).ToArray(), tenant, ct).AsTask();

    private RedisKey StreamKey(int tenant)
        => Settings.KeySettings.StreamKey(tenant, OutboxRedisFixture.PartName, typeof(TestMessage).Name);

    private void EnableRetention(TimeSpan streamMaxAge)
    {
        Retention.Enabled = true;
        Retention.StreamMaxAge = streamMaxAge;
        Retention.TrimInterval = TimeSpan.FromMilliseconds(1);
        // Exact trimming makes the assertions deterministic; the approximate mode would be allowed
        // to leave entries behind.
        Retention.Approximate = false;
        Retention.TrimLimit = 0;
    }

    private void DisableRetention()
    {
        Retention.Enabled = false;
        Retention.StreamMaxAge = RedisOutboxRetentionSettings.Defaults.StreamMaxAge;
        Retention.TrimInterval = RedisOutboxRetentionSettings.Defaults.TrimInterval;
        Retention.Approximate = true;
        Retention.TrimLimit = RedisOutboxRetentionSettings.Defaults.TrimLimit;
    }
}
