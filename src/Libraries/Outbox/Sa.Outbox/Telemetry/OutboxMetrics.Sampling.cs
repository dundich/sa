using Microsoft.Extensions.DependencyInjection;
using Sa.Outbox.PlugServices;
using System.Diagnostics.Metrics;

namespace Sa.Outbox.Telemetry;

/// <summary>Identifies a sampled outbox gauge by name and optional dimensions.</summary>
public readonly record struct OutboxMetricSeries(string Name, string? Provider = null, string? Group = null, int? Tenant = null, string? State = null)
{
    /// <summary>Meter tag identifying a provider.</summary>
    public const string ProviderTag = OutboxTelemetryTags.OutboxProvider;

    internal KeyValuePair<string, object?>[] Tags()
    {
        List<KeyValuePair<string, object?>> tags = [];
        if (Provider != null) tags.Add(new(OutboxTelemetryTags.OutboxProvider, Provider));
        if (Group != null) tags.Add(new(OutboxTelemetryTags.OutboxConsumerGroup, Group));
        if (Tenant != null) tags.Add(new(OutboxTelemetryTags.OutboxTenantId, Tenant));
        if (State != null) tags.Add(new("state", State));
        return [.. tags];
    }
}

/// <summary>Optional keyed provider sampler. Publish immutable snapshots for concurrent meter callbacks.</summary>
public interface IOutboxSampler
{
    /// <summary>Most recent sampled values without storage I/O.</summary>
    IReadOnlyDictionary<OutboxMetricSeries, long> Current { get; }
    /// <summary>Refresh only observed series for the active groups.</summary>
    Task RefreshAsync(Func<string, bool> observed, IReadOnlyCollection<OutboxBacklogTarget> groups, CancellationToken ct);
    /// <summary>Release leases and discard cached values when collection stops.</summary>
    ValueTask ReleaseAsync();
    /// <summary>Attach provider instruments to the shared meter without taking ownership.</summary>
    void Bind(Meter meter);
}

internal sealed partial class OutboxMetrics
{
    private readonly Dictionary<string, IOutboxSampler> _samplers = new(StringComparer.Ordinal);
    private readonly Dictionary<string, ObservableGauge<long>> _gauges = new(StringComparer.Ordinal);

    private void RegisterSamplers()
    {
        foreach (var provider in _providers)
        {
            if (_services.GetKeyedService<IOutboxSampler>(provider.ProviderKey) is not { } sampler) continue;
            _samplers.Add(provider.ProviderKey, sampler);
            sampler.Bind(_meter);
        }
        if (_samplers.Count == 0) return;
        string[] names = ["cursor.offset", "cursor.lag.messages", "cursor.lag.age", "cursor.idle.duration",
            "task.active", "task.expired_leases",
            "partitions.count", "partitions.bytes", "partitions.index.bytes",
            "partitions.index.count", "partitions.largest.bytes", "partitions.oldest.age", "partitions.blocked",
            "partitions.coverage", "partitions.eligible.bytes", "task.outside_lookback", "task.oldest.age", "probe.last_success", "probe.sample.age"];
        foreach (string name in names)
            _gauges.Add(name, _meter.CreateObservableGauge<long>("outbox." + name, () => ObserveSeries(name)));
    }

    private IEnumerable<Measurement<long>> ObserveSeries(string name)
    {
        EnsureRefreshing();
        var values = _samplers.Values.SelectMany(s => s.Current).Where(p => p.Key.Name == name);
        foreach (var group in values.GroupBy(p => p.Key))
        {
            if (name == "cursor.offset" && group.Skip(1).Any()) continue;
            long value = name switch
            {
                "partitions.count" or "partitions.bytes" or "partitions.index.bytes" or "partitions.index.count"
                    or "partitions.blocked" or "partitions.eligible.bytes" or "cursor.lag.messages" or "backlog.messages" or "task.active" or "task.expired_leases" or "task.outside_lookback" => group.Sum(x => x.Value),
                "probe.last_success" or "partitions.coverage" => group.Min(x => x.Value),
                _ => group.Max(x => x.Value)
            };
            yield return new(value, group.Key.Tags());
        }
    }

    private bool Observed(string name) => name switch
    {
        "backlog.messages" => _backlog.Enabled,
        "delivery.age" => _age.Enabled,
        _ => _gauges.TryGetValue(name, out var gauge) && gauge.Enabled
    };

    private long? _lastBacklog;

    private async Task RefreshObservedAsync()
    {
        if (!_backlog.Enabled && !_age.Enabled)
        {
            _lastBacklog = null;
        }
        else if (_lastBacklog is not { } last || _timeProvider.GetElapsedTime(last) >= RefreshInterval)
        {
            _lastBacklog = _timeProvider.GetTimestamp();
            await RefreshAsync(_token).ConfigureAwait(false);
        }
        if (_samplers.Count == 0) return;
        var targets = CollectTargets();
        foreach (var (provider, sampler) in _samplers)
        {
            _token.ThrowIfCancellationRequested();
            try
            {
                await sampler.RefreshAsync(Observed, targets.GetValueOrDefault(provider) ?? [], _token).ConfigureAwait(false);
            }
            catch (Exception ex) when (!_token.IsCancellationRequested)
            {
                SamplerFailed(provider, "refresh", ex);
            }
        }
    }

    private async Task ReleaseSamplersAsync()
    {
        foreach (var (provider, sampler) in _samplers)
        {
            try { await sampler.ReleaseAsync().ConfigureAwait(false); }
            catch (Exception ex) { SamplerFailed(provider, "release", ex); }
        }
    }

    private void SamplerFailed(string provider, string operation, Exception error)
    {
        if (_logger is null) return;
        try { OutboxMetricsLogMessages.SamplerFailed(_logger, provider, operation, error); }
        catch (Exception) { /* A broken logger must not interrupt the remaining providers. */ }
    }
}
