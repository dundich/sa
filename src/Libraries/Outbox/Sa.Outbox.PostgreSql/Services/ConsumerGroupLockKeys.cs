namespace Sa.Outbox.PostgreSql.Services;

/// <summary>
/// Advisory-lock keys by (consumer group, tenant), remembered so the key does not have to be
/// recomputed on every poll.
/// </summary>
/// <remarks>
/// <para>
/// <see cref="OutboxTaskLoader.CalculateLockKey"/> renders the pair's <c>ToString()</c> and walks it
/// byte by byte, and the key is stable for the pair, so caching it keeps that string off the poll
/// path entirely.
/// </para>
/// <para>
/// The cache is bounded on purpose. "Configured groups × tenants" is only a bound while the tenant
/// set is fixed: a deployment that discovers tenants dynamically keeps producing pairs, and an
/// unbounded map would hold one entry per pair ever seen for the life of the process. At the cap
/// the least recently used pair is evicted one at a time, so a dynamic tenant set does not discard
/// every other group's cached key on every miss. The key is a pure function of the pair, so a miss
/// only costs the recomputation.
/// </para>
/// </remarks>
internal sealed class ConsumerGroupLockKeys(int maxKeys = ConsumerGroupLockKeys.DefaultMaxKeys)
{
    /// <summary>Entries kept before the least recently used one is evicted.</summary>
    public const int DefaultMaxKeys = 1024;

    private readonly Lock _sync = new();
    private readonly Dictionary<OutboxTaskLoader.ConsumerGroupIdentifier, (int Key, LinkedListNode<OutboxTaskLoader.ConsumerGroupIdentifier> Node)> _keys = new();
    private readonly LinkedList<OutboxTaskLoader.ConsumerGroupIdentifier> _lru = new();

    /// <summary>How many keys are cached right now, for the bound's regression test.</summary>
    internal int Count
    {
        get
        {
            lock (_sync)
            {
                return _keys.Count;
            }
        }
    }

    /// <summary>Whether <paramref name="group"/> is currently cached, for the eviction tests.</summary>
    internal bool Contains(OutboxTaskLoader.ConsumerGroupIdentifier group)
    {
        lock (_sync)
        {
            return _keys.ContainsKey(group);
        }
    }

    public int Get(OutboxTaskLoader.ConsumerGroupIdentifier group)
    {
        if (maxKeys <= 0)
        {
            return OutboxTaskLoader.CalculateLockKey(group);
        }

        lock (_sync)
        {
            if (_keys.TryGetValue(group, out var cached))
            {
                _lru.Remove(cached.Node);
                _lru.AddFirst(cached.Node);
                return cached.Key;
            }

            while (_keys.Count >= maxKeys && _lru.Last is { } last)
            {
                _lru.RemoveLast();
                _keys.Remove(last.Value);
            }

            int key = OutboxTaskLoader.CalculateLockKey(group);
            var node = _lru.AddFirst(group);
            _keys[group] = (key, node);
            return key;
        }
    }
}
