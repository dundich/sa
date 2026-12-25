using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Sa.Outbox.Delivery;
using Sa.Outbox.PlugServices;
using System.Diagnostics;
using System.Diagnostics.Metrics;

namespace Sa.Outbox.Telemetry;

/// <summary>
/// The outbox's <see cref="Meter"/>: publish and delivery counters, the batch delivery histogram and
/// the two storage-backed backlog gauges.
/// </summary>
/// <remarks>
/// <para>
/// Registered as a singleton by <c>AddSaOutbox</c> (through
/// <see cref="OutboxTelemetryExtensions.AddOutboxTelemetry"/>). Without a listener the instruments
/// cost a no-op method call and never touch the storage — the backlog refresh loop starts on the
/// first observation, so an application that never subscribes to
/// <see cref="OutboxTelemetryNames.MeterName"/> does not pay for the gauges either.
/// </para>
/// <para>
/// The backlog gauges are fed from <see cref="IOutboxBacklogProbe"/>: a provider that does not
/// register one gets no gauge series, rather than a permanent zero that reads as a healthy empty
/// queue. The sample is refreshed every 30 seconds and reused for every scrape in between, because
/// a gauge callback must be synchronous and an outbox backlog is a storage query.
/// </para>
/// <para>
/// Telemetry being switched off (<see cref="OutboxTelemetryOptions.Enabled"/>) affects the spans
/// only: metrics are controlled by the listener (<c>AddMeter</c>), and recording a measurement with
/// no listener is free.
/// </para>
/// </remarks>
internal sealed partial class OutboxMetrics : IDisposable
{
    internal const string PublishedInstrumentName = "outbox.publish.messages";
    internal const string DeliveredInstrumentName = "outbox.deliver.messages";
    internal const string UnconfirmedInstrumentName = "outbox.deliver.unconfirmed";
    internal const string DeliveryDurationInstrumentName = "outbox.deliver.duration";
    internal const string BacklogInstrumentName = "outbox.backlog.messages";
    internal const string DeliveryAgeInstrumentName = "outbox.delivery.age";

    /// <summary>
    /// How long one backlog sample stays valid. The number is a compromise: short enough that an
    /// alert sees a stalled queue within a scrape or two, long enough that a 15-second collector
    /// does not run one storage query per instrument per scrape.
    /// </summary>
    internal static readonly TimeSpan RefreshInterval = TimeSpan.FromSeconds(30);

    /// <summary>
    /// How long <see cref="Dispose"/> waits for the refresh loop to finish. The loop exits as soon as
    /// the token is cancelled; this bound only covers a provider that ignores its cancellation token,
    /// and must not hold up container disposal.
    /// </summary>
    internal static readonly TimeSpan ShutdownWait = TimeSpan.FromSeconds(5);

    private readonly IServiceProvider _services;
    private readonly OutboxProviderRegistration[] _providers;
    private readonly IOutboxConsumerGroupCatalog? _groups;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<OutboxMetrics>? _logger;

    private readonly Meter _meter;
    private readonly Counter<long> _published;
    private readonly Counter<long> _delivered;
    private readonly Counter<long> _unconfirmed;
    private readonly ObservableGauge<long> _backlog;
    private readonly ObservableGauge<double> _age;
    private readonly Histogram<double> _deliveryDuration;

    /// <summary>Resolved probe per provider key; <see langword="null"/> is cached as "no probe".</summary>
    private readonly Dictionary<string, IOutboxBacklogProbe?> _probes = new(StringComparer.Ordinal);

    /// <summary>Providers whose probe failed on the last refresh, so one outage is logged once.</summary>
    private readonly HashSet<string> _failing = new(StringComparer.Ordinal);

    private readonly Lock _probeLock = new();
    private readonly CancellationTokenSource _cts;
    private readonly CancellationToken _token;

    private BacklogSample[] _sample = [];
    private Task? _loop;
    private readonly Lock _loopLock = new();
    private Task? _shutdown;
    private int _disposed;

    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, OutboxInstruments> _instruments = new(StringComparer.Ordinal);

    internal OutboxInstruments For(string key) => _instruments.GetOrAdd(key, static (provider, owner) =>
        new OutboxInstruments(owner._meter, owner._services.GetKeyedService<OutboxMetricPolicy>(provider) ?? OutboxMetricPolicy.Default, provider), this);

    public OutboxMetrics(
        IServiceProvider services,
        IEnumerable<OutboxProviderRegistration> providers,
        OutboxTelemetry telemetry,
        IOutboxConsumerGroupCatalog? groups = null,
        TimeProvider? timeProvider = null,
        ILogger<OutboxMetrics>? logger = null)
    {
        _services = services;
        _providers = [.. providers
            .GroupBy(static provider => provider.ProviderKey, StringComparer.Ordinal)
            .Select(static group => group.First())];
        _groups = groups;
        _timeProvider = timeProvider ?? TimeProvider.System;
        _logger = logger;

        _cts = new CancellationTokenSource();
        _token = _cts.Token;

        _meter = new Meter(
            telemetry.Names.MeterName,
            typeof(OutboxMetrics).Assembly.GetName().Version?.ToString() ?? "0.0.0");

        _published = _meter.CreateCounter<long>(
            PublishedInstrumentName,
            unit: "{message}",
            description: "Messages written to the outbox by the publish path.");

        _delivered = _meter.CreateCounter<long>(
            DeliveredInstrumentName,
            unit: "{message}",
            description: "Messages the delivery pipeline finished, by final outcome.");

        _unconfirmed = _meter.CreateCounter<long>(
            UnconfirmedInstrumentName,
            unit: "{message}",
            description: "Messages whose final status was not confirmed by storage.");

        _deliveryDuration = _meter.CreateHistogram<double>(
            DeliveryDurationInstrumentName,
            unit: "s",
            description: "Time one delivery pass spends from the rent call to the persisted statuses.");

        _backlog = _meter.CreateObservableGauge(
            BacklogInstrumentName,
            ObserveBacklog,
            unit: "{message}",
            description: "Tasks the delivery loop would rent on its next poll.");

        _age = _meter.CreateObservableGauge(
            DeliveryAgeInstrumentName,
            ObserveDeliveryAge,
            unit: "s",
            description: "Age of the oldest rentable task, measured from the message's creation.");
        RegisterSamplers();
    }

    /// <summary>Records a successful publish chunk.</summary>
    /// <param name="providerKey">The provider key the writer belongs to.</param>
    /// <param name="part">The message part the chunk was written to.</param>
    /// <param name="count">The number of messages the provider reported as inserted.</param>
    public void RecordPublish(string providerKey, string part, long count)
    {
        if (count <= 0 || !For(providerKey).Policy.Publication) return;

        TagList tags = default;
        if (For(providerKey).Policy.Provider) tags.Add(OutboxTelemetryTags.OutboxProvider, providerKey);
        if (For(providerKey).Policy.Part) tags.Add(OutboxTelemetryTags.OutboxPart, part);

        AddMeasurement(_published, count, tags);
    }

    /// <summary>Records the final outcomes of one delivered batch.</summary>
    /// <param name="providerKey">The provider key the batch was rented from.</param>
    /// <param name="consumerGroup">The consumer group that handled the batch.</param>
    /// <param name="counts">The per-outcome tallies of the batch.</param>
    public void RecordDelivery(string providerKey, string consumerGroup, DeliveryOutcomeCounts counts)
    {
        if (!For(providerKey).Policy.Delivery) return;
        foreach (DeliveryOutcome outcome in DeliveryOutcomeCounts.Outcomes)
        {
            int count = counts[outcome];

            if (count == 0) continue;

            TagList tags = default;
            if (For(providerKey).Policy.Provider) tags.Add(OutboxTelemetryTags.OutboxProvider, providerKey);
            if (For(providerKey).Policy.Group) tags.Add(OutboxTelemetryTags.OutboxConsumerGroup, consumerGroup);
            if (For(providerKey).Policy.Outcome) tags.Add(OutboxTelemetryTags.OutboxOutcome, DeliveryOutcomeCounts.Tag(outcome));

            AddMeasurement(_delivered, count, tags);
        }
    }

    internal void RecordUnconfirmed(string providerKey, string consumerGroup, int count)
    {
        if (count <= 0 || !For(providerKey).Policy.Delivery) return;
        TagList tags = default;
        if (For(providerKey).Policy.Provider) tags.Add(OutboxTelemetryTags.OutboxProvider, providerKey);
        if (For(providerKey).Policy.Group) tags.Add(OutboxTelemetryTags.OutboxConsumerGroup, consumerGroup);
        AddMeasurement(_unconfirmed, count, tags);
    }

    /// <summary>Records how long one delivery pass took, rent query included.</summary>
    /// <param name="providerKey">The provider key the batch was rented from.</param>
    /// <param name="consumerGroup">The consumer group that handled the batch.</param>
    /// <param name="duration">The time from the start of the rent call to the persisted statuses.</param>
    public void RecordDeliveryDuration(string providerKey, string consumerGroup, TimeSpan duration)
    {
        if (!For(providerKey).Policy.Delivery || duration < TimeSpan.Zero) return;

        TagList tags = default;
        if (For(providerKey).Policy.Provider) tags.Add(OutboxTelemetryTags.OutboxProvider, providerKey);
        if (For(providerKey).Policy.Group) tags.Add(OutboxTelemetryTags.OutboxConsumerGroup, consumerGroup);

        try
        {
            _deliveryDuration.Record(duration.TotalSeconds, tags);
        }
        catch (Exception ex)
        {
            ListenerFailed(_deliveryDuration.Name, ex);
        }
    }

    // MeterListener callbacks run synchronously after the storage operation has succeeded.
    private void AddMeasurement(Counter<long> counter, long count, in TagList tags)
    {
        try
        {
            counter.Add(count, tags);
        }
        catch (Exception ex)
        {
            ListenerFailed(counter.Name, ex);
        }
    }

    private void ListenerFailed(string name, Exception error)
    {
        if (_logger is null) return;
        try
        {
            OutboxMetricsLogMessages.ListenerFailed(_logger, name, error);
        }
        catch (Exception)
        {
            // A failing diagnostics pipeline must never turn a committed write into a retry.
        }
    }

    /// <summary>
    /// Refreshes the backlog sample once and swaps it in. Exposed for tests; the refresh loop calls
    /// it on every tick.
    /// </summary>
    /// <param name="cancellationToken">A token to cancel the measurement.</param>
    /// <returns>A task that completes when the sample has been replaced.</returns>
    internal async Task RefreshAsync(CancellationToken cancellationToken)
    {
        Dictionary<string, List<OutboxBacklogTarget>> targets = CollectTargets();

        BacklogSample[] previous = Volatile.Read(ref _sample);
        List<BacklogSample> samples = [];

        foreach (OutboxProviderRegistration provider in _providers)
        {
            if (_samplers.ContainsKey(provider.ProviderKey) || !For(provider.ProviderKey).Policy.Backlog || !targets.TryGetValue(provider.ProviderKey, out List<OutboxBacklogTarget>? groups)
                || groups.Count == 0)
            {
                continue;
            }

            try
            {
                IOutboxBacklogProbe? probe = ResolveProbe(provider.ProviderKey);
                if (probe is null) continue;

                IReadOnlyList<OutboxBacklogEntry> entries = await probe
                    .GetBacklogAsync(groups, cancellationToken)
                    .ConfigureAwait(false);

                MarkSucceeded(provider.ProviderKey);

                foreach (OutboxBacklogEntry entry in entries)
                {
                    samples.Add(CreateSample(provider.ProviderKey, entry));
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                // The last good sample for this provider stays published: a storage hiccup must
                // not turn a real backlog into "no data", and the next successful refresh replaces
                // it. The failure is logged once per outage, not once per tick.
                MarkFailed(provider.ProviderKey, ex);

                samples.AddRange(previous.Where(sample =>
                    string.Equals(sample.ProviderKey, provider.ProviderKey, StringComparison.Ordinal)));
            }
        }

        Volatile.Write(ref _sample, [.. samples]);
    }

    private Task BeginShutdown()
    {
        lock (_loopLock)
        {
            // Publish the shutdown state under the same lock as the first scrape. CancelAsync
            // keeps provider callbacks outside the lock and inside the bounded wait.
            return _shutdown ??= _loop is null
                ? Task.CompletedTask
                : Task.WhenAll(_cts.CancelAsync(), _loop);
        }
    }

    internal async Task StopAsync(CancellationToken cancellationToken)
    {
        Task shutdown = BeginShutdown();
        try
        {
            await shutdown.WaitAsync(ShutdownWait, TimeProvider.System, cancellationToken).ConfigureAwait(false);
        }
        catch (TimeoutException) when (!shutdown.IsCompleted)
        {
            // A probe that ignores cancellation must not block the host indefinitely.
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && shutdown.IsCanceled)
        {
            // Stop raced Task.Run before the refresh delegate started.
        }
    }

    /// <summary>Also stops the loop for containers running without a generic host.</summary>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;

        try
        {
#pragma warning disable S4462 // synchronous Dispose() with a bounded wait
            StopAsync(CancellationToken.None).GetAwaiter().GetResult();
#pragma warning restore S4462
        }
        catch (Exception)
        {
            // A faulted probe must not prevent meter cleanup during container disposal.
        }

        // A late probe may still register callbacks. Leave its token source to the GC.
        _meter.Dispose();
        GC.SuppressFinalize(this);
    }

    /// <summary>
    /// Groups the registered consumer groups by provider. A container without the delivery side (a
    /// publish-only deployment) has no targets, and therefore no gauge series.
    /// </summary>
    private Dictionary<string, List<OutboxBacklogTarget>> CollectTargets()
    {
        Dictionary<string, List<OutboxBacklogTarget>> targets = new(StringComparer.Ordinal);

        if (_groups is null) return targets;

        foreach (OutboxGroupKey key in _groups.GetGroupKeys())
        {
            OutboxConsumerSettings? settings = _groups.GetSettings(key);

            // A group unregistered between the enumeration and the read is simply skipped: the next
            // refresh sees the final set.
            if (settings is null) continue;

            if (!targets.TryGetValue(settings.ProviderKey, out List<OutboxBacklogTarget>? list))
            {
                targets[settings.ProviderKey] = list = [];
            }

            list.Add(new OutboxBacklogTarget(
                settings.ConsumerGroupId,
                settings.LookbackInterval,
                settings.BatchingWindow));
        }

        return targets;
    }

    private IOutboxBacklogProbe? ResolveProbe(string providerKey)
    {
        lock (_probeLock)
        {
            // The resolution is cached, including "no probe": a keyed GetService runs at most once
            // per provider, and a provider without a backlog probe never pays for one.
            if (_probes.TryGetValue(providerKey, out IOutboxBacklogProbe? cached)) return cached;

            IOutboxBacklogProbe? probe = _services.GetKeyedService<IOutboxBacklogProbe>(providerKey);
            _probes[providerKey] = probe;

            return probe;
        }
    }

    private void MarkFailed(string providerKey, Exception exception)
    {
        bool firstFailure;

        lock (_probeLock)
        {
            firstFailure = _failing.Add(providerKey);
        }

        if (firstFailure)
        {
            if (_logger is not null)
            {
                OutboxMetricsLogMessages.BacklogProbeFailed(_logger, providerKey, exception);
            }
        }
        else if (_logger is not null)
        {
            OutboxMetricsLogMessages.BacklogProbeStillFailing(_logger, providerKey, exception);
        }
    }

    private void MarkSucceeded(string providerKey)
    {
        lock (_probeLock)
        {
            _failing.Remove(providerKey);
        }
    }

    private static BacklogSample CreateSample(string providerKey, OutboxBacklogEntry entry)
        => new(
            providerKey,
            entry.ReadyCount,
            Math.Max(0, entry.OldestAge.TotalSeconds),
            [
                new KeyValuePair<string, object?>(OutboxTelemetryTags.OutboxProvider, providerKey),
                new KeyValuePair<string, object?>(OutboxTelemetryTags.OutboxConsumerGroup, entry.ConsumerGroup),
            ]);

    private IEnumerable<Measurement<long>> ObserveBacklog()
    {
        EnsureRefreshing();

        BacklogSample[] sample = Volatile.Read(ref _sample);
        Measurement<long>[] values = new Measurement<long>[sample.Length];

        for (int index = 0; index < sample.Length; index++)
        {
            values[index] = new Measurement<long>(sample[index].ReadyCount, sample[index].Tags);
        }

        return _samplers.Count == 0 ? values : values.Concat(ObserveSeries("backlog.messages"));
    }

    private IEnumerable<Measurement<double>> ObserveDeliveryAge()
    {
        EnsureRefreshing();

        BacklogSample[] sample = Volatile.Read(ref _sample);
        Measurement<double>[] values = new Measurement<double>[sample.Length];

        for (int index = 0; index < sample.Length; index++)
        {
            values[index] = new Measurement<double>(sample[index].OldestAgeSeconds, sample[index].Tags);
        }

        return _samplers.Count == 0 ? values : values.Concat(ObserveSeries("delivery.age")
            .Select(x => new Measurement<double>(x.Value, x.Tags)));
    }

    /// <summary>
    /// Starts the refresh loop on the first observation. A gauge callback is synchronous and must
    /// not block on storage, so the first scrape returns whatever the current sample holds (empty)
    /// and the loop fills it in immediately afterwards.
    /// </summary>
    private void EnsureRefreshing()
    {
        // A concurrent Dispose must see the task as soon as the first scrape starts it.
        lock (_loopLock)
        {
            if (_shutdown is not null || _loop is not null) return;
            _loop = Task.Run(RefreshLoopAsync, _token);
        }
    }

    internal Task RefreshIfObservedAsync()
        => RefreshObservedAsync();

    private async Task RefreshLoopAsync()
    {
        using PeriodicTimer timer = new(_samplers.Count == 0 ? RefreshInterval : TimeSpan.FromSeconds(1), _timeProvider);

        try
        {
            do
            {
                try
                {
                    await RefreshIfObservedAsync().ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (_token.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception ex)
                {
                    // RefreshAsync already isolates a failing provider; this catch keeps an
                    // unexpected failure (a bug in the loop itself) from silently stopping the
                    // gauges for the rest of the process lifetime.
                    if (_logger is not null)
                    {
                        OutboxMetricsLogMessages.BacklogRefreshFailed(_logger, ex);
                    }
                }
            }
            while (await timer.WaitForNextTickAsync(_token).ConfigureAwait(false));
        }
        catch (OperationCanceledException) when (_token.IsCancellationRequested)
        {
            // Disposed: the sample is no longer read.
        }
        finally
        {
            foreach (var sampler in _samplers.Values) await sampler.ReleaseAsync().ConfigureAwait(false);
        }
    }

    /// <summary>One published backlog value with the tags both gauges share.</summary>
    private sealed record BacklogSample(
        string ProviderKey,
        long ReadyCount,
        double OldestAgeSeconds,
        KeyValuePair<string, object?>[] Tags);
}
