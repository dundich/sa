using Microsoft.Extensions.DependencyInjection;
using Sa.Classes;
using Sa.Outbox.Delivery;
using Sa.Outbox.Metadata;
using Sa.Outbox.PlugServices;
using Sa.Outbox.Telemetry;
using System.Collections.Concurrent;
using System.Diagnostics.Metrics;

namespace Sa.Outbox.Tests;

/// <summary>
/// The lock renewer is the only thing standing between a slow batch and a second worker renting the
/// same rows. <see cref="LockRenewerHandle"/> fails only when the extension delegate throws, so a
/// provider that answers "nothing was renewed" used to be indistinguishable from a healthy renewal:
/// the batch kept running under a lease somebody else already owned.
/// <para>
/// The renewer is the only part of this pipeline that speaks to the storage in the background, so
/// these tests drive <see cref="DeliveryTenant"/> directly with fakes rather than through a
/// container — no database is involved and no timing window has to be won.
/// </para>
/// </summary>
public sealed class DeliveryTenantTests
{
    private sealed class TestMessage { }

    private static CancellationToken TestToken => TestContext.Current.CancellationToken;

    private static OutboxConsumerSettings CreateSettings(
        TimeSpan? lockRenewal = null,
        TimeSpan? lockDuration = null)
        => new OutboxConsumerSettings
        {
            ConsumerGroupId = "test-group",
            AsSingleton = false,
            Interval = TimeSpan.FromMinutes(1),
            InitialDelay = TimeSpan.Zero,
            ConcurrencyLimit = 1,
            MaxConcurrency = 1,
            MaxBatchSize = 16,
            MaxProcessingIterations = 1,
            IterationDelay = TimeSpan.Zero,
            LockDuration = lockDuration ?? TimeSpan.FromSeconds(10),
            LockRenewal = lockRenewal ?? TimeSpan.FromMilliseconds(20),
            LookbackInterval = TimeSpan.FromDays(7),
            MaxDeliveryAttempts = 3,
            BatchingWindow = TimeSpan.Zero,
            PerTenantTimeout = TimeSpan.Zero,
            PerTenantMaxDegreeOfParallelism = 1,
            Paused = false,
            Version = 0
        };

    private static DeliveryTenant CreateTenant(
        FakeManager manager,
        IDeliveryCourier courier,
        OutboxMetrics? metrics = null,
        FakeContextFactory? contexts = null)
        => new(new DeliveryBatchReader(new FakeStorage(manager), new FakeBatcher(),
            new FilterFactory(new FakeMetadataProvider()), contexts ?? new FakeContextFactory(), metrics: metrics), courier);

    [Theory]
    [InlineData(0, 0)]
    [InlineData(2, 1)]
    [InlineData(2, 2)]
    public async Task ScheduledPass_RecyclesOnlyRentedContextsAfterProviderCleanup(int rented, int confirmed)
    {
        var manager = new FakeManager(_ => Task.FromResult(rented)) { RentedCount = rented, ConfirmedCount = confirmed };
        var contexts = new FakeContextFactory(() => Assert.Equal(confirmed < rented ? rented : 0, manager.Discarded));
        var tenant = CreateTenant(manager, new FakeOkCourier(), contexts: contexts);

        Assert.Equal(rented, await tenant.ProcessInTenant<TestMessage>(1, CreateSettings(), TestToken));
        Assert.Equal(rented, manager.Returns);
        Assert.Equal(rented, contexts.Recycled);
        Assert.Equal(confirmed < rented ? rented : 0, manager.Discarded);
    }

    [Fact]
    public async Task CancellationAfterRent_DiscardsBeforeRecyclingWithoutCallingHandler()
    {
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(TestToken);
        var manager = new FakeManager(_ => Task.FromResult(1)) { AfterRent = caller.Cancel };
        var contexts = new FakeContextFactory(() => Assert.Equal(1, manager.Discarded));
        bool invoked = false;
        var tenant = CreateTenant(manager, new FakeCourier(_ =>
        {
            invoked = true;
            return Task.CompletedTask;
        }), contexts: contexts);

        var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            tenant.ProcessInTenant<TestMessage>(1, CreateSettings(), caller.Token));
        Assert.Equal(caller.Token, error.CancellationToken);
        Assert.False(invoked);
        Assert.Equal(0, manager.Returns);
        Assert.Equal(1, contexts.Recycled);
    }

    [Theory]
    [InlineData(0, false)]
    [InlineData(1, false)]
    [InlineData(1, true)]
    [InlineData(-1, false)]
    public async Task LostLeaseCancelsConsumerAndPreventsRelease(int renewed, bool ignoreCancellation)
    {
        var manager = new FakeManager(_ => renewed < 0
            ? Task.FromException<int>(new IOException("renewal failed"))
            : Task.FromResult(renewed))
        { RentedCount = 2 };
        bool observed = false;
        var courier = new FakeCourier(async ct =>
        {
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(5), ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                observed = true;
                if (!ignoreCancellation) throw;
            }
        });

        await Assert.ThrowsAsync<LockRenewalException>(() =>
            CreateTenant(manager, courier).ProcessInTenant<TestMessage>(1, CreateSettings(), TestToken));

        Assert.True(observed);
        Assert.Equal(0, manager.Returns);
        Assert.Equal(2, manager.Discarded);
        Assert.False(TestToken.IsCancellationRequested);
    }

    [Fact]
    public async Task ReleaseWaitsForOutstandingRenewal()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var result = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var manager = new FakeManager(_ =>
        {
            started.TrySetResult();
            return result.Task;
        });
        var courier = new FakeCourier(ct => started.Task.WaitAsync(TimeSpan.FromSeconds(5), ct));
        var pass = CreateTenant(manager, courier).ProcessInTenant<TestMessage>(1, CreateSettings(), TestToken);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5), TestToken);
        result.SetResult(0);
        await Assert.ThrowsAsync<LockRenewalException>(() => pass);
        Assert.Equal(0, manager.Returns);
    }

    [Fact]
    public async Task ConsumerCancellationPreservesCallerToken()
    {
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(TestToken);
        var manager = new FakeManager(_ => Task.FromResult(1));
        var courier = new FakeCourier(async ct =>
        {
            await caller.CancelAsync();
            ct.ThrowIfCancellationRequested();
        });
        var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            CreateTenant(manager, courier).ProcessInTenant<TestMessage>(1, CreateSettings(), caller.Token));
        Assert.Equal(caller.Token, error.CancellationToken);
        Assert.Equal(0, manager.Returns);
    }

    /// <summary>
    /// The counter-test: a provider that renews the batch keeps it alive for as long as the consumer
    /// needs, and the pass returns the delivered count.
    /// </summary>
    [Fact]
    public async Task RenewalThatRenewsTheBatch_KeepsThePassAlive()
    {
        var manager = new FakeManager(_ => Task.FromResult(1));
        var courier = new FakeCourier(async ct => await Task.Delay(120, ct));
        var tenant = CreateTenant(manager, courier);

        int delivered = await tenant.ProcessInTenant<TestMessage>(1, CreateSettings(), TestToken);

        Assert.Equal(1, delivered);
        Assert.True(manager.Renewals > 0, "a slow batch must actually be renewed");
    }

    /// <summary>
    /// The renewer keeps ticking while the statuses are written, and by then the rows are no longer
    /// <c>Processing</c> — a zero in that window must not abort a batch that has already been
    /// delivered. This is the race the check above would otherwise introduce: against PostgreSQL a
    /// 20 ms renewal against a 50 ms lease lands right after <c>ReturnDelivery</c> often enough to
    /// turn a delivered batch into an "empty" pass.
    /// </summary>
    [Fact]
    public async Task RenewalDuringRelease_IsNotALostLock()
    {
        var releasing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var renewed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var manager = new FakeManager(_ =>
        {
            if (!releasing.Task.IsCompleted) return Task.FromResult(1);
            renewed.TrySetResult();
            return Task.FromResult(0);
        })
        {
            OnReturn = ct =>
            {
                releasing.SetResult();
                return renewed.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
            },
        };
        var courier = new FakeCourier(_ => Task.CompletedTask);
        var tenant = CreateTenant(manager, courier);

        int delivered = await tenant.ProcessInTenant<TestMessage>(1, CreateSettings(), TestToken);

        Assert.Equal(1, delivered);
        Assert.True(manager.RenewedDuringRelease);
    }

    [Theory]
    [InlineData(1, false)]
    [InlineData(2, false)]
    [InlineData(1, true)]
    [InlineData(2, true)]
    public async Task RenewalFailureDuringRelease_PreservesConfirmationResult(int parallelism, bool failWrite)
    {
        const string meterName = "Delivery.Tenant.Release";
        using ServiceProvider services = new ServiceCollection().BuildServiceProvider();
        using var metrics = CreateMetrics(services, meterName);
        using var collector = new MetricCollector(meterName);
        var releasing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var renewed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var manager = new FakeManager(_ =>
        {
            if (!releasing.Task.IsCompleted) return Task.FromResult(1);
            renewed.TrySetResult();
            return Task.FromException<int>(new IOException("renewal failed"));
        })
        {
            OnReturn = ct =>
            {
                releasing.SetResult();
                return renewed.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
            },
            ReturnFailure = failWrite ? new InvalidOperationException("confirmation failed") : null,
        };
        var processor = new DeliveryProcessor(CreateTenant(manager, new FakeOkCourier(), metrics),
            new DeliveryProcessorTests.FakeTenantProvider([1]));
        var settings = CreateSettings() with { PerTenantMaxDegreeOfParallelism = parallelism };
        var pass = processor.ProcessMessages<TestMessage>(settings, TestToken);
        if (failWrite)
        {
            Assert.Same(manager.ReturnFailure, await Assert.ThrowsAsync<InvalidOperationException>(() => pass));
            Assert.Empty(collector.Of(OutboxMetrics.DeliveredInstrumentName));
            Assert.Empty(collector.Of(OutboxMetrics.DeliveryDurationInstrumentName));
        }
        else
        {
            Assert.Equal(1, await pass);
            Assert.Equal(1, Assert.Single(collector.Of(OutboxMetrics.DeliveredInstrumentName)).Value);
            Assert.Single(collector.Of(OutboxMetrics.DeliveryDurationInstrumentName));
        }
    }

    /// <summary>
    /// The delivery counters describe the pass, so they are reported once the statuses are actually
    /// persisted: the provider key (not the provider name) identifies the storage, the group identifies
    /// the consumer, and the outcome is the message's final status.
    /// </summary>
    [Fact]
    public async Task ACompletedPass_RecordsTheOutcomeAndTheDuration()
    {
        const string meterName = "Delivery.Tenant.Pass";
        using ServiceProvider services = new ServiceCollection().BuildServiceProvider();
        using var metrics = CreateMetrics(services, meterName);
        using var collector = new MetricCollector(meterName);

        var manager = new FakeManager(_ => Task.FromResult(1));
        var tenant = CreateTenant(manager, new FakeOkCourier(), metrics);

        await tenant.ProcessInTenant<TestMessage>(1, CreateSettings(), TestToken);

        Recorded delivered = Assert.Single(collector.Of(OutboxMetrics.DeliveredInstrumentName));

        Assert.Equal(1, delivered.Value);
        Assert.Equal("ok", delivered.Tags["outbox.outcome"]);
        Assert.Equal(OutboxScope.DefaultKey, delivered.Tags["outbox.provider"]);
        Assert.Equal("test-group", delivered.Tags["outbox.consumer_group"]);
        Assert.Single(collector.Of(OutboxMetrics.DeliveryDurationInstrumentName));
    }

    /// <summary>
    /// A failed <c>ReturnDelivery</c> is not a delivery: the statuses never landed, so the batch will be
    /// rented again. Counting it here is what makes <c>outbox.deliver.messages</c> lie about the work the
    /// consumers actually completed.
    /// </summary>
    [Fact]
    public async Task AFailedRelease_RecordsNoDeliveryMetrics()
    {
        const string meterName = "Delivery.Tenant.FailedRelease";
        using ServiceProvider services = new ServiceCollection().BuildServiceProvider();
        using var metrics = CreateMetrics(services, meterName);
        using var collector = new MetricCollector(meterName);

        var manager = new FakeManager(_ => Task.FromResult(1))
        {
            ReturnFailure = new InvalidOperationException("statuses were not written"),
        };
        var tenant = CreateTenant(manager, new FakeOkCourier(), metrics);

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => tenant.ProcessInTenant<TestMessage>(1, CreateSettings(), TestToken));

        Assert.Empty(collector.Of(OutboxMetrics.DeliveredInstrumentName));
        Assert.Empty(collector.Of(OutboxMetrics.DeliveryDurationInstrumentName));
        Assert.Equal(1, manager.Discarded);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public async Task PartialRelease_ReportsOnlyUnconfirmedCount(int confirmed)
    {
        const string meterName = "Delivery.Tenant.Partial";
        using ServiceProvider services = new ServiceCollection().BuildServiceProvider();
        using var metrics = CreateMetrics(services, meterName);
        using var collector = new MetricCollector(meterName);
        var manager = new FakeManager(_ => Task.FromResult(1)) { RentedCount = 2, ConfirmedCount = confirmed };
        var tenant = CreateTenant(manager, new FakeOkCourier(), metrics);

        Assert.Equal(2, await tenant.ProcessInTenant<TestMessage>(1, CreateSettings(), TestToken));
        Assert.Empty(collector.Of(OutboxMetrics.DeliveredInstrumentName));
        Assert.Equal(2 - confirmed, Assert.Single(collector.Of(OutboxMetrics.UnconfirmedInstrumentName)).Value);
        Assert.Single(collector.Of(OutboxMetrics.DeliveryDurationInstrumentName));
    }

    private static OutboxMetrics CreateMetrics(IServiceProvider services, string meterName)
        => new(
            services,
            [
                new OutboxProviderRegistration(
                    OutboxScope.DefaultKey,
                    new OutboxProviderDescriptor { Name = "Test" },
                    HasDeliveryManager: true,
                    HasTenantDetector: false),
            ],
            new OutboxTelemetry(new OutboxTelemetryOptions
            {
                ApplicationName = "Test.App",
                MeterName = meterName,
            }));

    private sealed record Recorded(string Instrument, double Value, IReadOnlyDictionary<string, object?> Tags);

    /// <summary>Collects the instruments of one meter name, so both signals of a pass are assertable.</summary>
    private sealed class MetricCollector : IDisposable
    {
        private readonly MeterListener _listener = new();
        private readonly ConcurrentQueue<Recorded> _values = new();

        public MetricCollector(string meterName)
        {
            _listener.InstrumentPublished = (instrument, listener) =>
            {
                if (string.Equals(instrument.Meter.Name, meterName, StringComparison.Ordinal))
                    listener.EnableMeasurementEvents(instrument);
            };

            _listener.SetMeasurementEventCallback<long>((instrument, value, tags, _) =>
                _values.Enqueue(Encode(instrument, value, tags)));

            _listener.SetMeasurementEventCallback<double>((instrument, value, tags, _) =>
                _values.Enqueue(Encode(instrument, value, tags)));

            _listener.Start();
        }

        public Recorded[] Of(string instrument)
            => [.. _values.Where(item => string.Equals(item.Instrument, instrument, StringComparison.Ordinal))];

        public void Dispose() => _listener.Dispose();

        private static Recorded Encode(
            Instrument instrument,
            double value,
            ReadOnlySpan<KeyValuePair<string, object?>> tags)
            => new(instrument.Name, value, tags.ToArray().ToDictionary(pair => pair.Key, pair => pair.Value));
    }

    private sealed class FakeManager(Func<CancellationToken, Task<int>> extendDelivery)
        : IOutboxDeliveryManager
    {
        public Func<CancellationToken, Task>? OnReturn { get; init; }

        /// <summary>When set, the statuses are never persisted and the pass fails after consuming.</summary>
        public Exception? ReturnFailure { get; init; }

        public int RentedCount { get; init; } = 1;
        public int? ConfirmedCount { get; init; }

        public int Renewals { get; private set; }
        public bool RenewedDuringRelease { get; private set; }

        public int Returns { get; private set; }
        public Action? AfterRent { get; init; }
        public int Discarded { get; private set; }

        public void DiscardDelivery<TMessage>(ReadOnlyMemory<IOutboxContextOperations<TMessage>> messages)
            => Discarded += messages.Length;

        public Task<int> RentDelivery<TMessage>(
            Memory<IOutboxContextOperations<TMessage>> writeBuffer,
            TimeSpan lockDuration,
            OutboxMessageFilter filter,
            CancellationToken cancellationToken)
        {
            for (int i = 0; i < RentedCount; i++)
                writeBuffer.Span[i] = new FakeOutboxContext<TMessage>(payloadId: $"msg-{i + 1}");
            AfterRent?.Invoke();
            return Task.FromResult(RentedCount);
        }

        public async Task<int> ReturnDelivery<TMessage>(
            ReadOnlyMemory<IOutboxContextOperations<TMessage>> messages,
            OutboxMessageFilter filter,
            CancellationToken cancellationToken)
        {
            if (OnReturn is not null)
                await OnReturn(cancellationToken);

            if (ReturnFailure is not null)
                throw ReturnFailure;

            Returns += messages.Length;
            return ConfirmedCount ?? messages.Length;
        }

        public Task<int> ExtendDeliveryAsync(
            TimeSpan lockExpiration,
            OutboxMessageFilter filter,
            CancellationToken cancellationToken)
        {
            Renewals++;
            RenewedDuringRelease |= filter.IsReleasing;
            return extendDelivery(cancellationToken);
        }
    }

    private sealed class FakeCourier(Func<CancellationToken, Task> deliver) : IDeliveryCourier
    {
        public async ValueTask<int> Deliver<TMessage>(
            OutboxConsumerSettings settings,
            OutboxMessageFilter filter,
            ReadOnlyMemory<IOutboxContextOperations<TMessage>> messages,
            CancellationToken cancellationToken)
        {
            await deliver(cancellationToken);
            return messages.Length;
        }
    }

    /// <summary>Marks every message as handled, the way the post-handle policy finalises an untouched one.</summary>
    private sealed class FakeOkCourier : IDeliveryCourier
    {
        public ValueTask<int> Deliver<TMessage>(
            OutboxConsumerSettings settings,
            OutboxMessageFilter filter,
            ReadOnlyMemory<IOutboxContextOperations<TMessage>> messages,
            CancellationToken cancellationToken)
        {
            foreach (IOutboxContextOperations<TMessage> message in messages.Span)
            {
                message.Ok();
            }

            return ValueTask.FromResult(messages.Length);
        }
    }

    private sealed class FakeBatcher : IDeliveryBatcher
    {
        public ValueTask<int> CalculateBatchSizeAsync(
            int maxBatchSize,
            OutboxMessageFilter filter,
            CancellationToken cancellationToken)
            => ValueTask.FromResult(maxBatchSize);
    }

    private sealed class FakeMetadataProvider : IOutboxMessageMetadataProvider
    {
        public OutboxMessageMetadata GetMetadata(Type messageType) => OutboxMessageMetadata.Empty;
    }

    private sealed class FakeContextFactory(Action? beforeRecycle = null) : IOutboxContextFactory
    {
        public int Recycled { get; private set; }

        public void ReturnToPool<TMessage>(IOutboxContextOperations<TMessage> context)
        {
            beforeRecycle?.Invoke();
            Recycled++;
        }

        public IOutboxContextOperations<TMessage> Create<TMessage>(OutboxDeliveryMessage<TMessage> deliveryMessage)
            => new FakeOutboxContext<TMessage>(deliveryMessage.PayloadId);
    }

    private sealed class FakeStorage(IOutboxDeliveryManager manager) : IOutboxStorage
    {
        public IOutboxBulkWriter Writer(string providerKey) => throw new NotSupportedException();

        public IOutboxDeliveryManager DeliveryManager(string providerKey) => manager;

        public IOutboxTenantDetector? TenantDetector(string providerKey) => null;

        public Sa.Outbox.Partitional.TenantSettings TenantSettings(string providerKey)
            => throw new NotSupportedException();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ScheduledLeaseEndsWithoutDisposingTheHandlerToken(bool fail)
    {
        CancellationToken token = default;
        var manager = new FakeManager(_ => Task.FromResult(1));
        var courier = new FakeCourier(ct =>
        {
            token = ct;
            ct.Register(static () => throw new InvalidOperationException("callback"));
            return fail ? Task.FromException(new IOException("handler")) : Task.CompletedTask;
        });
        var pass = CreateTenant(manager, courier).ProcessInTenant<TestMessage>(1, CreateSettings(), TestToken);
        if (fail) await Assert.ThrowsAsync<IOException>(() => pass);
        else Assert.Equal(1, await pass);
        Assert.True(token.IsCancellationRequested);
        Assert.True(token.WaitHandle.WaitOne(0));
        Assert.False(TestToken.IsCancellationRequested);
    }
}
