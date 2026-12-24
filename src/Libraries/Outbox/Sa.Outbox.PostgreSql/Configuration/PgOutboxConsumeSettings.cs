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
    private readonly Dictionary<FloorKey, (long Floor, LinkedListNode<FloorKey> Node)> _resolvedFloors = new();
    private readonly LinkedList<FloorKey> _floorLru = new();

    private readonly record struct FloorKey(string GroupId, int TenantId, string Part);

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
            if (!_resolvedFloors.TryGetValue(new FloorKey(consumerGroupId, tenantId, part), out var cached))
            {
                floor = default;
                return false;
            }

            Touch(cached.Node);
            floor = cached.Floor;
            return true;
        }
    }

    internal void SetResolvedFloor(string consumerGroupId, int tenantId, string part, long floor)
    {
        var key = new FloorKey(consumerGroupId, tenantId, part);
        lock (_floorLock)
        {
            if (_resolvedFloors.TryGetValue(key, out var cached))
            {
                Touch(cached.Node);
                _resolvedFloors[key] = (floor, cached.Node);
                return;
            }

            if (_resolvedFloors.Count >= MaxResolvedFloors && _floorLru.Last is { } last)
            {
                _resolvedFloors.Remove(last.Value);
                last.Value = key;
                Touch(last);
                _resolvedFloors[key] = (floor, last);
                return;
            }

            _resolvedFloors[key] = (floor, _floorLru.AddFirst(key));
        }
    }

    private void Touch(LinkedListNode<FloorKey> node)
    {
        if (node == _floorLru.First) return;
        _floorLru.Remove(node);
        _floorLru.AddFirst(node);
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
            var node = _floorLru.First;
            while (node is not null)
            {
                var next = node.Next;
                if (string.Equals(node.Value.GroupId, consumerGroupId, StringComparison.Ordinal))
                {
                    _resolvedFloors.Remove(node.Value);
                    _floorLru.Remove(node);
                }
                node = next;
            }
        }
    }
}
