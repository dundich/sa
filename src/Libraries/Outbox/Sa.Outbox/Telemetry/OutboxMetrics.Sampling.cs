using Microsoft.Extensions.DependencyInjection;
using Sa.Outbox.PlugServices;
using System.Diagnostics.Metrics;

namespace Sa.Outbox.Telemetry;

internal readonly record struct Series(string Name, string? Provider = null, string? Group = null, int? Tenant = null, string? State = null)
{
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

internal interface IOutboxSampler
{
    IReadOnlyDictionary<Series, long> Current { get; }
    Task RefreshAsync(Func<string, bool> observed, IReadOnlyCollection<OutboxBacklogTarget> groups, CancellationToken ct);
    ValueTask ReleaseAsync();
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
            await sampler.RefreshAsync(Observed, targets.GetValueOrDefault(provider) ?? [], _token).ConfigureAwait(false);
    }
}
