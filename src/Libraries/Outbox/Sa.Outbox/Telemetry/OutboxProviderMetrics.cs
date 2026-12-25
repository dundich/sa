using Microsoft.Extensions.DependencyInjection;

namespace Sa.Outbox.Telemetry;

/// <summary>Provider-specific instruments backed by the shared outbox meter.</summary>
public sealed class OutboxProviderMetrics
{
    private readonly OutboxMetrics _metrics;
    private readonly string _key;
    private readonly OutboxInstruments _instruments;

    private OutboxProviderMetrics(OutboxMetrics metrics, string providerKey)
    {
        _metrics = metrics;
        _key = providerKey;
        _instruments = metrics.For(providerKey);
    }

    /// <summary>Resolve once when constructing a provider. Returns null when telemetry is absent.</summary>
    public static OutboxProviderMetrics? Resolve(IServiceProvider services, string providerKey)
    {
        ArgumentNullException.ThrowIfNull(services);
        OutboxScope.EnsureValid(providerKey);
        return services.GetService<OutboxMetrics>() is { } metrics ? new(metrics, providerKey) : null;
    }

    /// <summary>Measure a named database operation until disposal.</summary>
    public Measurement Database(string operation) => new(_instruments.Database(operation));

    /// <summary>Record an empty poll.</summary>
    public void Empty() => _instruments.Empty();

    /// <summary>Record a lock timeout.</summary>
    public void Timeout() => _instruments.Timeout();

    /// <summary>Record serialized payload bytes.</summary>
    public void Bytes(long bytes, int tenant) => _instruments.Bytes(bytes, tenant);

    /// <summary>Record confirmed permanent failures handled outside the ordinary delivery pipeline.</summary>
    public void RecordDead(string consumerGroup, int count)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(count);
        _metrics.RecordDelivery(_key, consumerGroup, new DeliveryOutcomeCounts { Dead = count });
    }

    /// <summary>Allocation-free duration scope. Dispose once.</summary>
    public readonly struct Measurement : IDisposable
    {
        private readonly OutboxInstruments.Timing _timing;

        internal Measurement(OutboxInstruments.Timing timing) => _timing = timing;

        /// <inheritdoc/>
        public void Dispose() => _timing.Dispose();
    }
}
