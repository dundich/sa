using Sa.Outbox.PostgreSql.Services;
using System.Collections.Concurrent;

namespace Sa.Outbox.PostgreSql.Configuration;

/// <summary>
/// Per-consumer-group floors for the consumption cursor.
/// </summary>
/// <remarks>
/// Since the C2 fix the cursor is a <c>msg_seq</c> (BIGINT, database-assigned insertion order),
/// so a floor configured as a v7 <see cref="Guid"/> or as a <see cref="DateTimeOffset"/> has to be
/// translated into a seq before it can be compared. The translation needs a database round trip,
/// which this settings object cannot perform on its own — <see cref="OutboxTaskLoader"/> resolves
/// the floor on first load per (consumer group, tenant, part) and caches the resolved seq here.
/// The cache key includes both columns used to isolate the publication sequence.
/// </remarks>
public sealed class PgOutboxConsumeSettings
{
    /// <summary>Entries kept in the resolved-floor cache before the least recently used one is evicted.</summary>
    internal const int MaxResolvedFloors = 1024;

    /// <summary>
    /// Resolved seq floors, keyed by (consumer group, tenant, part). Filled by the task loader only
    /// for groups that actually configure a floor; bounded so dynamically discovered tenants
    /// cannot grow the process forever.
    /// </summary>
    private readonly Lock _floorLock = new();
    private readonly Dictionary<(string GroupId, int TenantId, string Part), long> _resolvedFloors = new();
    private readonly LinkedList<(string GroupId, int TenantId, string Part)> _floorLru = new();

    /// <summary>Legacy floors given as a v7 message id, keyed by consumer group id.</summary>
    private readonly ConcurrentDictionary<string, Guid> _guidFloors = new();

    /// <summary>Floors given as a date, keyed by consumer group id.</summary>
    private readonly ConcurrentDictionary<string, DateTimeOffset> _dateFloors = new();

    /// <summary>Legacy overload, kept for API compatibility: "start consuming from this message onward".</summary>
    public PgOutboxConsumeSettings WithMinOffset(string consumerGroupId, Guid offset)
    {
        _guidFloors[consumerGroupId] = offset;
        InvalidateResolvedFloors(consumerGroupId);
        return this;
    }

    /// <summary>Sets the earliest message timestamp the consumer group reads for one group.</summary>
    /// <param name="consumerGroupId">The consumer group id.</param>
    /// <param name="offset">The earliest <c>msg_created_at</c> to read.</param>
    /// <returns>The same settings instance for chaining.</returns>
    public PgOutboxConsumeSettings WithMinOffset(string consumerGroupId, DateTimeOffset offset)
    {
        _dateFloors[consumerGroupId] = offset;
        InvalidateResolvedFloors(consumerGroupId);
        return this;
    }

    internal bool TryGetResolvedFloor(string consumerGroupId, int tenantId, string part, out long floor)
    {
        lock (_floorLock)
        {
            return _resolvedFloors.TryGetValue((consumerGroupId, tenantId, part), out floor);
        }
    }

    internal void SetResolvedFloor(string consumerGroupId, int tenantId, string part, long floor)
    {
        var key = (consumerGroupId, tenantId, part);

        lock (_floorLock)
        {
            if (_resolvedFloors.ContainsKey(key))
            {
                // Освежить позицию в LRU: активно используемый пол не должен вытесняться.
                _resolvedFloors[key] = floor;
                _floorLru.Remove(key);
                _floorLru.AddFirst(key);
                return;
            }

            while (_resolvedFloors.Count >= MaxResolvedFloors && _floorLru.Last is { } last)
            {
                _floorLru.RemoveLast();
                _resolvedFloors.Remove(last.Value);
            }

            _resolvedFloors[key] = floor;
            _floorLru.AddFirst(key);
        }
    }

    internal bool HasFloor(string consumerGroupId)
        => _guidFloors.ContainsKey(consumerGroupId) || _dateFloors.ContainsKey(consumerGroupId);

    internal bool TryGetGuidFloor(string consumerGroupId, out Guid floor)
        => _guidFloors.TryGetValue(consumerGroupId, out floor);

    internal bool TryGetDateFloor(string consumerGroupId, out DateTimeOffset floor)
        => _dateFloors.TryGetValue(consumerGroupId, out floor);

    private void InvalidateResolvedFloors(string consumerGroupId)
    {
        lock (_floorLock)
        {
            foreach (var key in _resolvedFloors.Keys.Where(k => string.Equals(k.GroupId, consumerGroupId, StringComparison.Ordinal)).ToArray())
            {
                _resolvedFloors.Remove(key);
                _floorLru.Remove(key);
            }
        }
    }
}
