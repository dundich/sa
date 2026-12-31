using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Sa.Outbox.Delivery;
using Sa.Outbox.PlugServices;
using Sa.Outbox.Telemetry;
using System.Collections.Concurrent;
using System.Diagnostics.Metrics;

namespace Sa.Outbox.Tests;

/// <summary>
/// The metric surface: the three recording instruments on the publish/delivery paths and the two
/// storage-backed gauges. The gauges are driven by <see cref="OutboxMetrics.RefreshAsync"/> directly,
/// so the assertions do not depend on the 30-second refresh timer.
/// </summary>
public sealed class OutboxMetricsTests
{
    private const string MeterName = "Test.App.Sa.Outbox";

    private static CancellationToken TestToken => TestContext.Current.CancellationToken;

    private sealed class Probe(params OutboxBacklogEntry[] entries) : IOutboxBacklogProbe
    {
        public IReadOnlyCollection<OutboxBacklogTarget>? LastTargets { get; private set; }

        /// <summary>What the next call returns; reassignable so one test can change the sample.</summary>
        public OutboxBacklogEntry[] Entries { get; set; } = entries;

        /// <summary>When set, every call throws it instead of reporting the entries.</summary>
        public Exception? Failure { get; set; }

        /// <summary>How many times the metrics asked for a sample.</summary>
        public int Calls { get; private set; }

        public ValueTask<IReadOnlyList<OutboxBacklogEntry>> GetBacklogAsync(
            IReadOnlyCollection<OutboxBacklogTarget> targets,
            CancellationToken cancellationToken = default)
        {
            LastTargets = targets;
            Calls++;

            return Failure is null
                ? new ValueTask<IReadOnlyList<OutboxBacklogEntry>>(Entries)
                : ValueTask.FromException<IReadOnlyList<OutboxBacklogEntry>>(Failure);
        }
    }

    /// <summary>Captures the event ids the metrics sink logs, so "once per outage" is assertable.</summary>
    private sealed class RecordingLogger : ILogger<OutboxMetrics>
    {
        public List<int> EventIds { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
            => EventIds.Add(eventId.Id);
    }

    private sealed class Catalog(params OutboxConsumerSettings[] settings) : IOutboxConsumerGroupCatalog
    {
        public IReadOnlyCollection<OutboxGroupKey> GetGroupKeys()
            => [.. settings.Select(item => new OutboxGroupKey(item.ProviderKey, item.ConsumerGroupId))];

        public OutboxConsumerSettings? GetSettings(OutboxGroupKey key)
            => settings.FirstOrDefault(item =>
                string.Equals(item.ConsumerGroupId, key.GroupId, StringComparison.Ordinal)
                && string.Equals(item.ProviderKey, key.ProviderKey, StringComparison.Ordinal));
    }

    private sealed record Recorded(string Instrument, double Value, Dictionary<string, object?> Tags);

    private sealed class Collector : IDisposable
    {
        private readonly MeterListener _listener = new();

        public ConcurrentQueue<Recorded> Measurements { get; } = new();

        public Collector(string meterName)
        {
            _listener.InstrumentPublished = (instrument, listener) =>
            {
                if (string.Equals(instrument.Meter.Name, meterName, StringComparison.Ordinal))
                {
                    listener.EnableMeasurementEvents(instrument);
                }
            };

            _listener.SetMeasurementEventCallback<long>((instrument, value, tags, _) =>
                Measurements.Enqueue(Encode(instrument, value, tags)));

            _listener.SetMeasurementEventCallback<double>((instrument, value, tags, _) =>
                Measurements.Enqueue(Encode(instrument, value, tags)));

            _listener.Start();
        }

        public Recorded[] Of(string instrument)
            => [.. Measurements.Where(item => string.Equals(item.Instrument, instrument, StringComparison.Ordinal))];

        public void Scrape()
        {
            Measurements.Clear();
            _listener.RecordObservableInstruments();
        }

        public void Dispose() => _listener.Dispose();

        private static Recorded Encode(
            Instrument instrument,
            double value,
            ReadOnlySpan<KeyValuePair<string, object?>> tags)
            => new(instrument.Name, value, tags.ToArray().ToDictionary(pair => pair.Key, pair => pair.Value));
    }

    private static OutboxConsumerSettings Settings(string group = "g_test", string provider = OutboxScope.DefaultKey)
        => new()
        {
            ConsumerGroupId = group,
            ProviderKey = provider,
            AsSingleton = false,
            Interval = TimeSpan.FromMinutes(1),
            InitialDelay = TimeSpan.Zero,
            ConcurrencyLimit = 1,
            MaxConcurrency = 1,
            MaxBatchSize = 16,
            MaxProcessingIterations = 1,
            IterationDelay = TimeSpan.Zero,
            LockDuration = TimeSpan.FromSeconds(10),
            LockRenewal = TimeSpan.FromSeconds(5),
            LookbackInterval = TimeSpan.FromDays(7),
            MaxDeliveryAttempts = 3,
            BatchingWindow = TimeSpan.Zero,
            PerTenantTimeout = TimeSpan.Zero,
            PerTenantMaxDegreeOfParallelism = 1,
            Paused = false,
            Version = 0,
        };

    private static OutboxProviderRegistration Registration(string providerKey = OutboxScope.DefaultKey)
        => new(
            providerKey,
            new OutboxProviderDescriptor { Name = "Test" },
            HasDeliveryManager: true,
            HasTenantDetector: false);

    private static OutboxMetrics CreateMetrics(
        ServiceProvider services,
        IOutboxConsumerGroupCatalog? catalog,
        params OutboxProviderRegistration[] providers)
    {
        var telemetry = new OutboxTelemetry(new OutboxTelemetryOptions
        {
            ApplicationName = "Test.App",
            MeterName = MeterName,
        });

        return new OutboxMetrics(services, providers, telemetry, catalog);
    }

    private static ServiceProvider Services(IOutboxBacklogProbe? probe)
    {
        var services = new ServiceCollection();

        if (probe is not null)
        {
            services.AddKeyedSingleton(OutboxScope.DefaultKey, probe);
        }

        return services.BuildServiceProvider();
    }

    /// <summary>One probe per provider key, for the multi-provider refresh path.</summary>
    private static ServiceProvider ServicesWith(params (string Key, IOutboxBacklogProbe Probe)[] probes)
    {
        var services = new ServiceCollection();

        foreach ((string key, IOutboxBacklogProbe probe) in probes)
        {
            services.AddKeyedSingleton(key, probe);
        }

        return services.BuildServiceProvider();
    }

    [Fact]
    public async Task ProbeFactoryFailure_IsIsolatedAndRetried()
    {
        int attempts = 0;
        var healthy = new Probe(new OutboxBacklogEntry("g_b", 2, TimeSpan.Zero));
        var recovered = new Probe(new OutboxBacklogEntry("g_a", 1, TimeSpan.Zero));
        using var services = new ServiceCollection()
            .AddKeyedSingleton<IOutboxBacklogProbe>("a", (_, _) => ++attempts == 1
                ? throw new InvalidOperationException("offline") : recovered)
            .AddKeyedSingleton<IOutboxBacklogProbe>("b", healthy)
            .BuildServiceProvider();
        using var metrics = CreateMetrics(services, new Catalog(Settings("g_a", "a"), Settings("g_b", "b")),
            Registration("a"), Registration("b"));

        await metrics.RefreshAsync(TestToken);
        Assert.Equal(1, healthy.Calls);
        await metrics.RefreshAsync(TestToken);
        Assert.Equal(2, healthy.Calls);
        Assert.Equal(1, recovered.Calls);
    }

    [Theory]
    [InlineData(OutboxMetrics.BacklogInstrumentName)]
    [InlineData(OutboxMetrics.DeliveryAgeInstrumentName)]
    public async Task RefreshStopsWithoutListenersAndResumesWithEitherGauge(string name)
    {
        var probe = new Probe();
        using var services = Services(probe);
        using var metrics = CreateMetrics(services, new Catalog(Settings()), Registration());
        for (int i = 0; i < 2; i++)
        {
            await metrics.RefreshIfObservedAsync();
            Assert.Equal(i, probe.Calls);
            using var listener = new MeterListener();
            listener.InstrumentPublished = (instrument, current) =>
            {
                if (instrument.Meter.Name == MeterName && instrument.Name == name)
                    current.EnableMeasurementEvents(instrument);
            };
            listener.Start();
            await metrics.RefreshIfObservedAsync();
            Assert.Equal(i + 1, probe.Calls);
        }
    }

    private sealed class BlockingProbe : IOutboxBacklogProbe
    {
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Cancelled { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async ValueTask<IReadOnlyList<OutboxBacklogEntry>> GetBacklogAsync(
            IReadOnlyCollection<OutboxBacklogTarget> targets, CancellationToken cancellationToken = default)
        {
            using var registration = cancellationToken.Register(() => Cancelled.TrySetResult());
            Started.TrySetResult();
            await Release.Task.WaitAsync(TestToken);
            cancellationToken.ThrowIfCancellationRequested();
            return [];
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task HostStop_PreventsLateScrapesAndDrainsActiveProbe(bool scrapeBeforeStop)
    {
        string name = Guid.NewGuid().ToString();
        var probe = new BlockingProbe();
        var builder = Host.CreateApplicationBuilder();
        builder.Services.AddSingleton(Registration());
        builder.Services.AddSingleton<IOutboxConsumerGroupCatalog>(new Catalog(Settings()));
        builder.Services.AddKeyedSingleton<IOutboxBacklogProbe>(OutboxScope.DefaultKey, probe);
        builder.Services.AddOutboxTelemetry(o => o.MeterName = name);
        using var host = builder.Build();
        await host.StartAsync(TestToken);
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, current) =>
        {
            if (instrument.Meter.Name == name && instrument.Name == OutboxMetrics.BacklogInstrumentName)
                current.EnableMeasurementEvents(instrument);
        };
        listener.SetMeasurementEventCallback<long>((_, _, _, _) => { });
        listener.Start();

        try
        {
            if (scrapeBeforeStop)
            {
                listener.RecordObservableInstruments();
                await probe.Started.Task.WaitAsync(TimeSpan.FromSeconds(3), TestToken);
            }

            Task stop = host.StopAsync(TestToken);
            if (scrapeBeforeStop)
            {
                await probe.Cancelled.Task.WaitAsync(TimeSpan.FromSeconds(3), TestToken);
                Assert.False(stop.IsCompleted);
                probe.Release.TrySetResult();
            }

            await stop;
            listener.RecordObservableInstruments();
            if (!scrapeBeforeStop)
            {
                await Task.Delay(100, TestToken);
                Assert.False(probe.Started.Task.IsCompleted);
            }
        }
        finally
        {
            probe.Release.TrySetResult();
        }
    }

    [Fact]
    public void FailingListener_DoesNotInterruptDeliveryMetrics()
    {
        using var services = Services(probe: null);
        using var metrics = CreateMetrics(services, catalog: null);
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, current) =>
        {
            if (instrument.Meter.Name == MeterName && !instrument.IsObservable)
                current.EnableMeasurementEvents(instrument);
        };
        var calls = new List<string>();
        void Fail(Instrument instrument)
        {
            calls.Add(instrument.Name);
            throw new InvalidOperationException("Listener failed");
        }

        listener.SetMeasurementEventCallback<long>((instrument, _, _, _) => Fail(instrument));
        listener.SetMeasurementEventCallback<double>((instrument, _, _, _) => Fail(instrument));
        listener.Start();
        metrics.RecordDelivery("p", "g", new DeliveryOutcomeCounts { Ok = 1 });
        metrics.RecordUnconfirmed("p", "g", 1);
        metrics.RecordDeliveryDuration("p", "g", TimeSpan.FromSeconds(1));
        Assert.Equal([OutboxMetrics.DeliveredInstrumentName, OutboxMetrics.UnconfirmedInstrumentName,
            OutboxMetrics.DeliveryDurationInstrumentName], calls);
    }

    [Fact]
    public void Publish_RecordsTheInsertedCountWithProviderAndPart()
    {
        using ServiceProvider services = Services(probe: null);
        using var metrics = CreateMetrics(services, catalog: null);
        using var collector = new Collector(MeterName);

        metrics.RecordPublish(OutboxScope.DefaultKey, "orders", 3);

        Recorded measured = Assert.Single(collector.Of(OutboxMetrics.PublishedInstrumentName));

        Assert.Equal(3, measured.Value);
        Assert.Equal(OutboxScope.DefaultKey, measured.Tags["outbox.provider"]);
        Assert.Equal("orders", measured.Tags["outbox.part"]);
    }

    [Fact]
    public void Publish_IgnoresANonPositiveCount()
    {
        using ServiceProvider services = Services(probe: null);
        using var metrics = CreateMetrics(services, catalog: null);
        using var collector = new Collector(MeterName);

        metrics.RecordPublish(OutboxScope.DefaultKey, "orders", 0);

        Assert.Empty(collector.Of(OutboxMetrics.PublishedInstrumentName));
    }

    [Fact]
    public void Delivery_RecordsOneCounterPerOutcome()
    {
        using ServiceProvider services = Services(probe: null);
        using var metrics = CreateMetrics(services, catalog: null);
        using var collector = new Collector(MeterName);

        var counts = new DeliveryOutcomeCounts { Ok = 2, Aborted = 1, Retry = 1, Dead = 1 };
        metrics.RecordDelivery(OutboxScope.DefaultKey, "g_test", counts);

        Recorded[] measured = collector.Of(OutboxMetrics.DeliveredInstrumentName);

        Assert.Equal(4, measured.Length);
        Assert.Equal(2, measured.Single(item => Equals(item.Tags["outbox.outcome"], "ok")).Value);
        Assert.Equal(1, measured.Single(item => Equals(item.Tags["outbox.outcome"], "aborted")).Value);
        Assert.Equal(1, measured.Single(item => Equals(item.Tags["outbox.outcome"], "retry")).Value);
        Assert.Equal(1, measured.Single(item => Equals(item.Tags["outbox.outcome"], "dead")).Value);
        Assert.All(measured, item => Assert.Equal("g_test", item.Tags["outbox.consumer_group"]));
    }

    [Theory]
    [InlineData(DeliveryStatusCode.Ok, (int)DeliveryOutcome.Ok)]
    [InlineData(DeliveryStatusCode.Aborted, (int)DeliveryOutcome.Aborted)]
    [InlineData(DeliveryStatusCode.Postpone, (int)DeliveryOutcome.Postponed)]
    [InlineData(DeliveryStatusCode.Retry, (int)DeliveryOutcome.Retry)]
    [InlineData(DeliveryStatusCode.Warn, (int)DeliveryOutcome.Retry)]
    [InlineData(DeliveryStatusCode.Error, (int)DeliveryOutcome.Dead)]
    [InlineData(DeliveryStatusCode.MaximumAttemptsError, (int)DeliveryOutcome.Dead)]
    [InlineData(DeliveryStatusCode.MovedPermanently, (int)DeliveryOutcome.Skipped)]
    public void Delivery_ClassifiesEveryStatusIntoABoundedOutcome(
        DeliveryStatusCode code,
        int expected)
    {
        Assert.Equal((DeliveryOutcome)expected, DeliveryOutcomeCounts.Classify(code));
    }

    [Fact]
    public void Delivery_RecordsTheBatchDuration()
    {
        using ServiceProvider services = Services(probe: null);
        using var metrics = CreateMetrics(services, catalog: null);
        using var collector = new Collector(MeterName);

        metrics.RecordDeliveryDuration(OutboxScope.DefaultKey, "g_test", TimeSpan.FromMilliseconds(250));

        Recorded measured = Assert.Single(collector.Of(OutboxMetrics.DeliveryDurationInstrumentName));

        Assert.Equal(0.25, measured.Value, precision: 6);
    }

    [Fact]
    public async Task Backlog_IsReportedFromTheProbe()
    {
        var probe = new Probe(
            new OutboxBacklogEntry("g_test", ReadyCount: 5, OldestAge: TimeSpan.FromSeconds(42)));

        using ServiceProvider services = Services(probe);
        using var metrics = CreateMetrics(services, new Catalog(Settings()), Registration());
        using var collector = new Collector(MeterName);

        await metrics.RefreshAsync(TestToken);
        collector.Scrape();

        Recorded backlog = Assert.Single(collector.Of(OutboxMetrics.BacklogInstrumentName));
        Recorded age = Assert.Single(collector.Of(OutboxMetrics.DeliveryAgeInstrumentName));

        Assert.Equal(5, backlog.Value);
        Assert.Equal(42, age.Value, precision: 3);
        Assert.Equal("g_test", backlog.Tags["outbox.consumer_group"]);
        Assert.Equal(OutboxScope.DefaultKey, backlog.Tags["outbox.provider"]);

        OutboxBacklogTarget target = Assert.Single(TestValue.Required(probe.LastTargets));
        Assert.Equal("g_test", target.ConsumerGroup);
        Assert.Equal(TimeSpan.FromDays(7), target.LookbackInterval);
        Assert.Equal(TimeSpan.Zero, target.BatchingWindow);
    }

    [Fact]
    public async Task Backlog_IsAbsentWhenTheProviderHasNoProbe()
    {
        using ServiceProvider services = Services(probe: null);
        using var metrics = CreateMetrics(services, new Catalog(Settings()), Registration());
        using var collector = new Collector(MeterName);

        await metrics.RefreshAsync(TestToken);
        collector.Scrape();

        Assert.Empty(collector.Of(OutboxMetrics.BacklogInstrumentName));
        Assert.Empty(collector.Of(OutboxMetrics.DeliveryAgeInstrumentName));
    }

    [Fact]
    public async Task Backlog_IsAbsentWhenNoGroupIsRegistered()
    {
        var probe = new Probe(new OutboxBacklogEntry("g_test", ReadyCount: 1, OldestAge: TimeSpan.Zero));

        using ServiceProvider services = Services(probe);
        using var metrics = CreateMetrics(services, catalog: null, Registration());
        using var collector = new Collector(MeterName);

        await metrics.RefreshAsync(TestToken);
        collector.Scrape();

        Assert.Empty(collector.Of(OutboxMetrics.BacklogInstrumentName));
        Assert.Empty(collector.Of(OutboxMetrics.DeliveryAgeInstrumentName));
        Assert.Equal(0, probe.Calls);
    }

    [Fact]
    public async Task Backlog_KeepsTheLastSampleWhenTheProbeFails()
    {
        var probe = new Probe(new OutboxBacklogEntry("g_test", ReadyCount: 5, OldestAge: TimeSpan.FromSeconds(42)));

        using ServiceProvider services = Services(probe);
        using var metrics = CreateMetrics(services, new Catalog(Settings()), Registration());
        using var collector = new Collector(MeterName);

        await metrics.RefreshAsync(TestToken);

        probe.Failure = new InvalidOperationException("storage is down");
        await metrics.RefreshAsync(TestToken);
        // The first scrape starts a background refresh, so only count manual calls before it.
        Assert.Equal(2, probe.Calls);
        collector.Scrape();

        Assert.Equal(5, Assert.Single(collector.Of(OutboxMetrics.BacklogInstrumentName)).Value);
        Assert.Equal(42, Assert.Single(collector.Of(OutboxMetrics.DeliveryAgeInstrumentName)).Value, precision: 3);
    }

    [Fact]
    public async Task Backlog_RefreshesTheHealthyProviderWhileAnotherFails()
    {
        var healthy = new Probe(new OutboxBacklogEntry("g_a", ReadyCount: 1, OldestAge: TimeSpan.Zero));
        var flaky = new Probe(new OutboxBacklogEntry("g_b", ReadyCount: 2, OldestAge: TimeSpan.Zero));

        using ServiceProvider services = ServicesWith(("a", healthy), ("b", flaky));
        using var metrics = CreateMetrics(
            services,
            new Catalog(Settings("g_a", "a"), Settings("g_b", "b")),
            Registration("a"),
            Registration("b"));
        using var collector = new Collector(MeterName);

        await metrics.RefreshAsync(TestToken);

        healthy.Entries = [new OutboxBacklogEntry("g_a", ReadyCount: 11, OldestAge: TimeSpan.Zero)];
        flaky.Failure = new InvalidOperationException("storage is down");

        await metrics.RefreshAsync(TestToken);
        collector.Scrape();

        Recorded[] backlog = collector.Of(OutboxMetrics.BacklogInstrumentName);

        Assert.Equal(2, backlog.Length);
        Assert.Equal(11, backlog.Single(item => Equals(item.Tags["outbox.consumer_group"], "g_a")).Value);
        Assert.Equal(2, backlog.Single(item => Equals(item.Tags["outbox.consumer_group"], "g_b")).Value);
    }

    [Fact]
    public async Task Backlog_LogsTheOutageOnceAndTheRepeatAtDebug()
    {
        var probe = new Probe(new OutboxBacklogEntry("g_test", ReadyCount: 0, OldestAge: TimeSpan.Zero))
        {
            Failure = new InvalidOperationException("storage is down"),
        };

        using ServiceProvider services = Services(probe);
        var logger = new RecordingLogger();

        using var metrics = new OutboxMetrics(
            services,
            [Registration()],
            new OutboxTelemetry(new OutboxTelemetryOptions
            {
                ApplicationName = "Test.App",
                MeterName = MeterName,
            }),
            new Catalog(Settings()),
            logger: logger);

        await metrics.RefreshAsync(TestToken);
        await metrics.RefreshAsync(TestToken);

        Assert.Equal([2103, 2104], logger.EventIds);
    }

    private sealed class Sampler(bool failRefresh, bool failRelease) : IOutboxSampler
    {
        public TaskCompletionSource Refreshed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool Released { get; private set; }
        public IReadOnlyDictionary<OutboxMetricSeries, long> Current { get; } = new Dictionary<OutboxMetricSeries, long>();
        public void Bind(Meter meter) { }

        public Task RefreshAsync(Func<string, bool> observed, IReadOnlyCollection<OutboxBacklogTarget> groups,
            CancellationToken ct)
        {
            Refreshed.TrySetResult();
            return failRefresh ? Task.FromException(new IOException()) : Task.CompletedTask;
        }

        public ValueTask ReleaseAsync()
        {
            Released = true;
            return failRelease ? ValueTask.FromException(new IOException()) : ValueTask.CompletedTask;
        }
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task SamplerFailureDoesNotSkipLaterProviders(bool refresh, bool release)
    {
        var first = new Sampler(refresh, release);
        var second = new Sampler(false, false);
        using var services = new ServiceCollection()
            .AddKeyedSingleton<IOutboxSampler>("a", first)
            .AddKeyedSingleton<IOutboxSampler>("b", second)
            .BuildServiceProvider();
        using var metrics = CreateMetrics(services, null, Registration("a"), Registration("b"));
        using var collector = new Collector(MeterName);
        collector.Scrape();
        await second.Refreshed.Task.WaitAsync(TimeSpan.FromSeconds(5), TestToken);
        await metrics.StopAsync(TestToken);
        Assert.True(first.Refreshed.Task.IsCompletedSuccessfully);
        Assert.True(first.Released);
        Assert.True(second.Released);
    }
}
