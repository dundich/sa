using Sa.Outbox.Delivery;
using System.Diagnostics;
using System.Diagnostics.Metrics;

namespace Sa.Outbox.Telemetry;

/// <summary>Keyed provider switches for publication, delivery, database and backlog telemetry.</summary>
public sealed record OutboxMetricPolicy
{
    /// <summary>Enable publication metrics.</summary>
    public bool Publication { get; init; } = true;
    /// <summary>Enable delivery metrics.</summary>
    public bool Delivery { get; init; } = true;
    /// <summary>Enable database metrics.</summary>
    public bool Database { get; init; } = true;
    /// <summary>Enable backlog metrics.</summary>
    public bool Backlog { get; init; } = true;
    /// <summary>Enable tenant tags.</summary>
    public bool Tenant { get; init; }
    /// <summary>Include the provider tag.</summary>
    public bool Provider { get; init; } = true;
    /// <summary>Include the group tag.</summary>
    public bool Group { get; init; } = true;
    /// <summary>Include the outcome tag.</summary>
    public bool Outcome { get; init; } = true;
    /// <summary>Include the part tag.</summary>
    public bool Part { get; init; } = true;
    /// <summary>Include the operation tag.</summary>
    public bool Operation { get; init; } = true;
    internal static readonly OutboxMetricPolicy Default = new();
}

internal sealed class OutboxInstruments(Meter meter, OutboxMetricPolicy policy, string provider)
{
    private readonly Histogram<double> _publish = meter.CreateHistogram<double>("outbox.publish.duration", "s");
    private readonly Histogram<double> _store = meter.CreateHistogram<double>("outbox.store.duration", "s");
    private readonly Counter<long> _publishErrors = meter.CreateCounter<long>("outbox.publish.errors");
    private readonly Counter<long> _storeErrors = meter.CreateCounter<long>("outbox.store.errors");
    private readonly Histogram<long> _size = meter.CreateHistogram<long>("outbox.store.batch.size");
    private readonly Histogram<long> _bytes = meter.CreateHistogram<long>("outbox.store.bytes", "By");
    private readonly Histogram<long> _batch = meter.CreateHistogram<long>("outbox.deliver.batch.size");
    private readonly Histogram<long> _attempts = meter.CreateHistogram<long>("outbox.deliver.attempts");
    private readonly Histogram<double> _handler = meter.CreateHistogram<double>("outbox.deliver.handler.duration", "s");
    private readonly Histogram<double> _age = meter.CreateHistogram<double>("outbox.deliver.end_to_end.duration", "s");
    private readonly UpDownCounter<long> _inflight = meter.CreateUpDownCounter<long>("outbox.deliver.inflight");
    private readonly Counter<long> _lost = meter.CreateCounter<long>("outbox.deliver.lease_lost");
    private readonly Histogram<double> _database = meter.CreateHistogram<double>("outbox.pg.operation.duration", "s");
    private readonly Counter<long> _timeouts = meter.CreateCounter<long>("outbox.pg.lock.timeouts");
    private readonly Counter<long> _empty = meter.CreateCounter<long>("outbox.pg.poll.empty");
    internal OutboxMetricPolicy Policy => policy;

    private TagList Tags(int? tenant = null)
    {
        TagList tags = default;
        if (policy.Provider) tags.Add(OutboxTelemetryTags.OutboxProvider, provider);
        if (policy.Tenant && tenant.HasValue) tags.Add(OutboxTelemetryTags.OutboxTenantId, tenant.Value);
        return tags;
    }

    private TagList Group(OutboxMessageFilter filter)
    {
        var tags = Tags(filter.TenantId);
        if (policy.Group) tags.Add(OutboxTelemetryTags.OutboxConsumerGroup, filter.ConsumerGroupId);
        return tags;
    }

    internal Timing Publish(int tenant) => policy.Publication ? new(_publish, Tags(tenant)) : default;

    internal Timing Store(OutboxWriteTarget part, int count)
    {
        if (!policy.Publication) return default;
        var tags = Tags(part.TenantId);
        if (policy.Part) tags.Add(OutboxTelemetryTags.OutboxPart, part.Part);
        try { _size.Record(count, tags); }
        catch (Exception) { /* Observers must not change delivery. */ }
        return new(_store, tags);
    }

    internal void Failure(Exception error, bool store)
    {
        if (!policy.Publication || error is OperationCanceledException) return;
        var tags = Tags();
        tags.Add("error.type", error.GetType().Name);
        try { (store ? _storeErrors : _publishErrors).Add(1, tags); }
        catch (Exception) { /* Preserve the storage exception. */ }
    }

    internal Timing Handler<T>(OutboxMessageFilter filter, ReadOnlyMemory<IOutboxContextOperations<T>> batch)
    {
        if (!policy.Delivery) return default;
        var tags = Group(filter);
        // A broken histogram listener must not suppress the matching inflight increment.
        try { _batch.Record(batch.Length, tags); }
        catch (Exception) { /* Isolate listeners. */ }
        try
        {
            if (_attempts.Enabled)
                foreach (var item in batch.Span) _attempts.Record(item.DeliveryInfo.Attempt + 1, tags);
        }
        catch (Exception) { /* Isolate listeners. */ }
        try { _inflight.Add(batch.Length, tags); }
        catch (Exception) { /* Isolate listeners. */ }
        return new(_handler, tags, _inflight, batch.Length);
    }

    internal void Confirmed<T>(OutboxMessageFilter filter, ReadOnlyMemory<IOutboxContextOperations<T>> batch, DateTimeOffset now)
    {
        if (!policy.Delivery || !_age.Enabled) return;
        var tags = Group(filter);
        try
        {
            foreach (var item in batch.Span)
            {
                if (item.DeliveryResult.Code.IsSuccess() && !item.DeliveryResult.Code.IsAborted())
                    _age.Record(Math.Max(0, (now - item.PartInfo.CreatedAt).TotalSeconds), tags);
            }
        }
        catch (Exception) { /* Isolate listeners. */ }
    }

    internal Timing Database(string operation)
    {
        if (!policy.Database || !_database.Enabled) return default;
        var tags = Tags();
        if (policy.Operation) tags.Add("operation", operation);
        return new(_database, tags);
    }

    internal void LeaseLost(OutboxMessageFilter filter) => Add(_lost, policy.Delivery, Group(filter));
    internal void Empty() => Add(_empty, policy.Database, Tags());
    internal void Timeout() => Add(_timeouts, policy.Database, Tags());
    internal void Bytes(long bytes, int tenant)
    {
        if (!policy.Publication || !_bytes.Enabled) return;
        try { _bytes.Record(bytes, Tags(tenant)); }
        catch (Exception) { /* Isolate listeners. */ }
    }

    private static void Add(Counter<long> counter, bool enabled, TagList tags)
    {
        if (!enabled) return;
        try { counter.Add(1, tags); }
        catch (Exception) { /* Isolate listeners. */ }
    }

    internal readonly struct Timing(Histogram<double> duration, TagList tags, UpDownCounter<long>? inflight = null, int count = 0) : IDisposable
    {
        private readonly long _start = Stopwatch.GetTimestamp();
        public void Dispose()
        {
            if (duration == null) return;
            try { inflight?.Add(-count, tags); }
            catch (Exception) { /* Isolate listeners. */ }
            try { duration.Record(Stopwatch.GetElapsedTime(_start).TotalSeconds, tags); }
            catch (Exception) { /* Metrics are best effort. */ }
        }
    }
}
