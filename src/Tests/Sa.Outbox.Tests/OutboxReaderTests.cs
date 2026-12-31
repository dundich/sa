using Microsoft.Extensions.DependencyInjection;
using Sa.Outbox.Delivery;
using Sa.Outbox.InMemory;
using Sa.Outbox.PlugServices;
using Sa.Outbox.Tests.InMemory;

namespace Sa.Outbox.Tests;

public sealed class OutboxReaderTests
{
    private static CancellationToken TestToken => TestContext.Current.CancellationToken;

    private static ServiceProvider Build(TestClock clock, Manager? manager = null, IDeliveryBatcher? batcher = null)
    {
        var services = new ServiceCollection();
        services.AddSingleton<TimeProvider>(clock);
        services.AddSaOutboxUsingInMemory(null, b => b
            .WithMetadata((_, types) => types.AddMetadata<TestMessage>("root", m => m.Value))
            .WithDeliveries(d => d.AddReader<TestMessage>("manual", (_, s) => s
                .WithMaxBatchSize(1).WithLockDuration(TimeSpan.FromSeconds(10))
                .WithLockRenewal(TimeSpan.FromMilliseconds(manager == null ? 5000 : 20)))));
        if (batcher != null) services.AddSingleton(batcher);
        if (manager != null) services.AddKeyedSingleton<IOutboxDeliveryManager>(OutboxScope.DefaultKey, manager);
        return services.BuildServiceProvider();
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(false, false)]
    public async Task Read_NormalizesOnlyCallerCancellation(bool duringSizing, bool cancelCaller)
    {
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(TestToken);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(caller.Token);
        var failure = new OperationCanceledException(linked.Token);
        void Cancel()
        {
            if (cancelCaller) caller.Cancel();
            else linked.Cancel();
            throw failure;
        }

        Manager manager = new() { OnRent = duringSizing ? null : Cancel };
        await using var provider = Build(new(InMemoryTestHost.Start), manager, duringSizing ? new CancelBatcher(Cancel) : null);
        var reader = provider.GetRequiredService<IOutboxReader<TestMessage>>();
        var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => reader.ReadAsync(1, cancellationToken: caller.Token).AsTask());
        Assert.Equal(cancelCaller ? caller.Token : linked.Token, error.CancellationToken);
        Assert.Same(failure, cancelCaller ? error.InnerException : error);
    }

    private sealed class CancelBatcher(Action cancel) : IDeliveryBatcher
    {
        public ValueTask<int> CalculateBatchSizeAsync(int maxBatchSize, OutboxMessageFilter filter, CancellationToken cancellationToken)
        {
            cancel();
            return new(maxBatchSize);
        }
    }

    [Fact]
    public async Task Read_RetriesFailedProviderInitializationBeforeRent()
    {
        var services = new ServiceCollection();
        var initializer = new FailOnceInitializer();
        services.AddSaOutboxUsingInMemory(null, b => b
            .WithMetadata((_, types) => types.AddMetadata<TestMessage>("root", m => m.Value))
            .WithDeliveries(d => d.AddReader<TestMessage>("manual")));
        services.AddKeyedSingleton<IOutboxProviderInitializer>(OutboxScope.DefaultKey, initializer);
        await using var provider = services.BuildServiceProvider();
        var reader = provider.GetRequiredService<IOutboxReader<TestMessage>>();

        await Assert.ThrowsAsync<IOException>(async () => await reader.ReadAsync(1, cancellationToken: TestToken));
        await using var retry = await reader.ReadAsync(1, cancellationToken: TestToken);
        await using var next = await reader.ReadAsync(1, cancellationToken: TestToken);
        Assert.Equal(2, initializer.Attempts);
    }

    private sealed class FailOnceInitializer : IOutboxProviderInitializer
    {
        public int Attempts { get; private set; }

        public ValueTask InitializeAsync()
            => ++Attempts == 1 ? ValueTask.FromException(new IOException("Unavailable")) : default;
    }

    [Fact]
    public async Task ManualAndScheduledGroups_ConfirmAndRetryIndependently()
    {
        TestClock clock = new(InMemoryTestHost.Start);
        var services = new ServiceCollection();
        services.AddSingleton<TimeProvider>(clock);
        var delivered = new List<string>();
        services.AddSaOutboxUsingInMemory(null, b => b
            .WithMetadata((_, types) => types.AddMetadata<TestMessage>("root", m => m.Value))
            .WithDeliveries(d => d.AddReader<TestMessage>("manual")
                .AddBatchConsumer<TestMessage>("scheduled")
                .Configure((_, settings) => settings.WithNoBatchingWindow())
                .Run((messages, _) =>
                {
                    foreach (var message in messages.Span) delivered.Add(message.Payload.Value);
                    if (messages.Length == 2) messages.Span[0].Postpone(TimeSpan.FromMinutes(1));
                    return ValueTask.CompletedTask;
                })));
        await using var provider = services.BuildServiceProvider();
        var reader = provider.GetRequiredService<IOutboxReader<TestMessage>>();
        var tenant = provider.GetRequiredService<IDeliveryTenant>();
        var groups = provider.GetRequiredService<IOutboxConsumerManager>();
        var settings = TestValue.Required(groups.GetSettings("scheduled"));
        await provider.Writer().InsertBulk(InMemoryTestHost.Batch<TestMessage>([new("a"), new("b")]), TestToken);
        await provider.Writer().InsertBulk(InMemoryTestHost.Batch<TestMessage>([new("a"), new("b")], tenantId: 2), TestToken);
        clock.Advance(TimeSpan.FromSeconds(1));

        groups.Apply("manual", s => s with { Paused = true });
        await using var paused = await reader.ReadAsync(1, 2, TestToken);
        Assert.True(paused.Messages.IsEmpty);
        Assert.Equal(2, await tenant.ProcessInTenant<TestMessage>(2, settings, TestToken));
        groups.Apply("manual", s => s with { Paused = false });
        await using var first = await reader.ReadAsync(1, 2, TestToken);
        Assert.Equal(2, first.Messages.Length);
        first.Messages.Span[1].Postpone(TimeSpan.FromMinutes(1));
        await first.AckAsync(TestToken);

        Assert.Equal(0, await tenant.ProcessInTenant<TestMessage>(2, settings, TestToken));
        clock.Advance(TimeSpan.FromMinutes(2));
        Assert.Equal(1, await tenant.ProcessInTenant<TestMessage>(2, settings, TestToken));
        Assert.Equal(new[] { "a", "b", "a" }, delivered);
        await using var retry = await reader.ReadAsync(1, 2, TestToken);
        Assert.Equal(1, retry.Messages.Length);
        Assert.Equal("b", retry.Messages.Span[0].Payload.Value);
        await retry.AckAsync(TestToken);
    }

    [Fact]
    public async Task AcquisitionToken_DoesNotCancelActiveManualLease()
    {
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(TestToken);
        TestClock clock = new(InMemoryTestHost.Start);
        await using var provider = Build(clock);
        await provider.Writer().InsertBulk(InMemoryTestHost.Batch<TestMessage>([new("a")]), TestToken);
        clock.Advance(TimeSpan.FromSeconds(1));
        var reader = provider.GetRequiredService<IOutboxReader<TestMessage>>();
        await using var batch = await reader.ReadAsync(1, cancellationToken: caller.Token);
        Assert.Equal(1, batch.Messages.Length);
        await caller.CancelAsync();
        Assert.False(batch.LeaseToken.IsCancellationRequested);
        await batch.AckAsync(TestToken);
        await using var empty = await reader.ReadAsync(1, cancellationToken: TestToken);
        Assert.True(empty.Messages.IsEmpty);
    }

    [Fact]
    public async Task Ack_PreservesPostponeAndConfirmsUntouched()
    {
        TestClock clock = new(InMemoryTestHost.Start);
        await using var provider = Build(clock);
        var reader = provider.GetRequiredService<IOutboxReader<TestMessage>>();
        await provider.Writer().InsertBulk(InMemoryTestHost.Batch<TestMessage>([new("a"), new("b")]), TestToken);
        clock.Advance(TimeSpan.FromSeconds(1));
        await using var batch = await reader.ReadAsync(1, 2, TestToken);
        Assert.Equal(2, batch.Messages.Length);
        batch.Messages.Span[0].Postpone(TimeSpan.FromMinutes(1));
        await batch.AckAsync(TestToken);
        await Assert.ThrowsAsync<InvalidOperationException>(async () => await batch.AckAsync(TestToken));
        Assert.Throws<ObjectDisposedException>(() => batch.Messages);
        await using var empty = await reader.ReadAsync(1, cancellationToken: TestToken);
        Assert.True(empty.Messages.IsEmpty);
        await empty.AckAsync(TestToken);
        clock.Advance(TimeSpan.FromMinutes(2));
        await using var retry = await reader.ReadAsync(1, 2, TestToken);
        Assert.Equal(1, retry.Messages.Length);
        Assert.Equal("a", retry.Messages.Span[0].Payload.Value);
        await retry.AckAsync(TestToken);
    }

    [Fact]
    public async Task DisposeWithoutAck_LeavesMessageForRedelivery()
    {
        TestClock clock = new(InMemoryTestHost.Start);
        await using var provider = Build(clock);
        var reader = provider.GetRequiredService<IOutboxReader<TestMessage>>();
        await provider.Writer().InsertBulk(InMemoryTestHost.Batch<TestMessage>([new("a"), new("b")]), TestToken);
        clock.Advance(TimeSpan.FromSeconds(1));
        await using (var batch = await reader.ReadAsync(1, cancellationToken: TestToken))
        {
            Assert.Equal(1, batch.Messages.Length);
            batch.Messages.Span[0].Ok();
        }
        await using var other = await reader.ReadAsync(1, 2, TestToken);
        Assert.Equal(1, other.Messages.Length);
        Assert.Equal("b", other.Messages.Span[0].Payload.Value);
        await other.AckAsync(TestToken);
        clock.Advance(TimeSpan.FromSeconds(11));
        await using var retry = await reader.ReadAsync(1, 2, TestToken);
        Assert.Equal(1, retry.Messages.Length);
        Assert.Equal("a", retry.Messages.Span[0].Payload.Value);
        await retry.AckAsync(TestToken);
    }

    [Fact]
    public async Task Read_RejectsInvalidSizeAndCancellation()
    {
        await using var provider = Build(new(InMemoryTestHost.Start));
        var reader = provider.GetRequiredService<IOutboxReader<TestMessage>>();
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(async () => await reader.ReadAsync(1, 0, TestToken));
        CancellationToken cancelled = new(true);
        var error = await Assert.ThrowsAsync<OperationCanceledException>(async () => await reader.ReadAsync(1, 1, cancelled));
        Assert.Equal(cancelled, error.CancellationToken);
    }

    [Fact]
    public async Task MultipleGroups_RequireExplicitKey()
    {
        var services = new ServiceCollection();
        services.AddSaOutboxUsingInMemory(null, b => b.WithDeliveries(d =>
            d.AddReader<TestMessage>("one").AddReader<TestMessage>("two")));
        await using var provider = services.BuildServiceProvider();
        Assert.Throws<InvalidOperationException>(() => provider.GetRequiredService<IOutboxReader<TestMessage>>());
        var first = provider.GetRequiredKeyedService<IOutboxReader<TestMessage>>(new OutboxGroupKey(OutboxScope.DefaultKey, "one"));
        var second = provider.GetRequiredKeyedService<IOutboxReader<TestMessage>>(new OutboxGroupKey(OutboxScope.DefaultKey, "two"));
        Assert.NotSame(first, second);
    }

    [Fact]
    public void ScheduledGroup_CannotShareReaderIdentity()
    {
        var services = new ServiceCollection();
        Assert.Throws<InvalidOperationException>(() => services.AddSaOutboxUsingInMemory(null, b => b.WithDeliveries(d =>
            d.AddReader<TestMessage>("manual").AddConsumer<TestMessage>("manual").Run((_, _) => ValueTask.CompletedTask))));
    }

    [Fact]
    public async Task Ack_WaitsForRenewalAndRejectsLostLease()
    {
        Manager manager = new();
        await using var provider = Build(new(InMemoryTestHost.Start), manager);
        await using var batch = await provider.GetRequiredService<IOutboxReader<TestMessage>>().ReadAsync(1, 2, TestToken);
        await manager.Renewing.Task.WaitAsync(TimeSpan.FromSeconds(5), TestToken);
        var ack = batch.AckAsync(TestToken).AsTask();
        Assert.False(ack.IsCompleted);
        manager.Renewed.SetResult(1);
        await Assert.ThrowsAsync<InvalidOperationException>(() => ack);
        Assert.True(batch.LeaseToken.IsCancellationRequested);
        Assert.False(manager.Writing.Task.IsCompleted);
        Assert.Equal(1, manager.Discards);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Dispose_WaitsForAckAndDoesNotRepeatPartialWrites(bool partial)
    {
        Manager manager = new();
        await using var provider = Build(new(InMemoryTestHost.Start), manager);
        await using var batch = await provider.GetRequiredService<IOutboxReader<TestMessage>>().ReadAsync(1, 2, TestToken);
        manager.Renewed.SetResult(2);
        await manager.Renewing.Task.WaitAsync(TimeSpan.FromSeconds(5), TestToken);
        var ack = batch.AckAsync(TestToken).AsTask();
        await manager.Writing.Task.WaitAsync(TimeSpan.FromSeconds(5), TestToken);
        await manager.ReleaseRenewing.Task.WaitAsync(TimeSpan.FromSeconds(5), TestToken);
        Assert.False(batch.LeaseToken.IsCancellationRequested);
        var dispose = batch.DisposeAsync().AsTask();
        Assert.False(dispose.IsCompleted);
        manager.Written.SetResult(partial ? 1 : 2);
        if (partial) await Assert.ThrowsAsync<InvalidOperationException>(() => ack);
        else await ack;
        await dispose;
        await Assert.ThrowsAsync<InvalidOperationException>(async () => await batch.AckAsync(TestToken));
        Assert.Equal(1, manager.Writes);
        Assert.Equal(partial ? 1 : 0, manager.Discards);
    }

    [Fact]
    public async Task CancellationDuringAck_PreservesTokenAndClosesBatch()
    {
        Manager manager = new();
        await using var provider = Build(new(InMemoryTestHost.Start), manager);
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(TestToken);
        manager.Renewed.SetResult(2);
        await using var batch = await provider.GetRequiredService<IOutboxReader<TestMessage>>().ReadAsync(1, 2, TestToken);
        var ack = batch.AckAsync(cancel.Token).AsTask();
        await manager.Writing.Task.WaitAsync(TimeSpan.FromSeconds(5), TestToken);
        await cancel.CancelAsync();
        var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => ack);
        Assert.Equal(cancel.Token, error.CancellationToken);
        Assert.Throws<ObjectDisposedException>(() => batch.Messages);
        Assert.Equal(1, manager.Writes);
        Assert.Equal(1, manager.Discards);
    }

    private sealed class Manager : IOutboxDeliveryManager, IBatchLeaseRenewer
    {
        public TaskCompletionSource Renewing { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ReleaseRenewing { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource<int> Renewed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Writing { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource<int> Written { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Action? OnRent { get; init; }
        public int Writes { get; private set; }
        public int Discards { get; private set; }

        public void DiscardDelivery<T>(ReadOnlyMemory<IOutboxContextOperations<T>> messages)
        {
            Assert.Equal(2, messages.Length);
            Discards++;
        }

        public Task<int> RentDelivery<T>(Memory<IOutboxContextOperations<T>> writeBuffer, TimeSpan lockDuration,
            OutboxMessageFilter filter, CancellationToken cancellationToken)
        {
            OnRent?.Invoke();
            foreach (ref var item in writeBuffer.Span) item = new FakeOutboxContext<T>();
            return Task.FromResult(writeBuffer.Length);
        }

        public Task<int> RenewBatchAsync<T>(ReadOnlyMemory<IOutboxContextOperations<T>> messages,
            TimeSpan duration, OutboxMessageFilter filter, CancellationToken cancellationToken)
        {
            if (filter.IsReleasing)
            {
                ReleaseRenewing.TrySetResult();
                return Task.FromResult(0);
            }
            Renewing.TrySetResult();
            return Renewed.Task.WaitAsync(cancellationToken);
        }

        public Task<int> ReturnDelivery<T>(ReadOnlyMemory<IOutboxContextOperations<T>> messages,
            OutboxMessageFilter filter, CancellationToken cancellationToken)
        {
            Writes++;
            Writing.SetResult();
            return Written.Task.WaitAsync(cancellationToken);
        }

        public Task<int> ExtendDeliveryAsync(TimeSpan lockExpiration, OutboxMessageFilter filter,
            CancellationToken cancellationToken) => throw new NotSupportedException();
    }
}
