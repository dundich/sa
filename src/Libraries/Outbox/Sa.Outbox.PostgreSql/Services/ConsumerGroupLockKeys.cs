namespace Sa.Outbox.PostgreSql.Services;

/// <summary>
/// Provider-local advisory keys and committed task floors by (consumer group, tenant).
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
internal sealed class ConsumerGroupLockKeys(int maxKeys = ConsumerGroupLockKeys.DefaultMaxKeys, TimeProvider? timeProvider = null)
{
    /// <summary>Entries kept before the least recently used one is evicted.</summary>
    public const int DefaultMaxKeys = 1024;

    private readonly TimeProvider _clock = timeProvider ?? TimeProvider.System;
    private readonly Lock _sync = new();
    private readonly Dictionary<OutboxTaskLoader.ConsumerGroupIdentifier, Entry> _keys = new();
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

    internal readonly record struct IdleProbe(TaskCursor Cursor, uint Generation, long Offset);

    // Shares the loader's bounded LRU. An evicted entry can finish an in-flight load
    // without repopulating the cache or changing its replacement.
    internal sealed class Entry(OutboxTaskLoader.ConsumerGroupIdentifier group, Lock sync, TimeProvider clock)
    {
        internal readonly int Key = OutboxTaskLoader.CalculateLockKey(group);
        internal readonly LinkedListNode<OutboxTaskLoader.ConsumerGroupIdentifier> Node = new(group);
        private const int RefreshInterval = 8;
        private const int IdleThreshold = 3;
        private static readonly TimeSpan SafetyInterval = TimeSpan.FromSeconds(30);
        private uint _generation;
        private TaskCursor _cursor;
        private int _remaining;
        private long? _offsetAtRefresh;
        private long _refreshedAt;
        private int _emptyPolls;
        private long _lastHigh;
        private long _lastOffset;

        internal void ReportRent(bool empty)
        {
            lock (sync)
            {
                _emptyPolls = empty ? Math.Min(_emptyPolls + 1, IdleThreshold) : 0;
            }
        }

        private bool CanProbe => _emptyPolls == IdleThreshold && _generation != 0
            && _cursor.Floor > 0 && _cursor.Floor == _lastHigh && _offsetAtRefresh == _lastOffset
            && clock.GetElapsedTime(_refreshedAt) < SafetyInterval;

        internal bool TryGetIdleProbe(out IdleProbe probe)
        {
            lock (sync)
            {
                probe = new(_cursor, _generation, _lastOffset);
                return CanProbe;
            }
        }

        internal bool ConfirmIdle(IdleProbe probe)
        {
            lock (sync)
            {
                // Another poll may have replaced the cursor or rented work during the SELECT.
                if (!CanProbe || probe != new IdleProbe(_cursor, _generation, _lastOffset)) return false;
                if (_remaining > 0) _remaining--;
                return true;
            }
        }

        internal (TaskCursor Cursor, bool Refresh) BeginPoll(uint generation, long high, bool replaying, long offset)
        {
            lock (sync)
            {
                // A sequence restart rewrites its relfilenode. Disable the hint for
                // unsupported sequences and forget it if the counter moved backwards.
                if (generation != _generation || high < _cursor.Floor)
                {
                    _generation = generation;
                    _cursor = default;
                    _emptyPolls = 0;
                    _offsetAtRefresh = null;
                    _remaining = 0;
                }

                _lastHigh = high;
                _lastOffset = offset;
                // Reconfirm even an unchanged, retry-free head. Otherwise the idle probe
                // would stay disabled after the first safety interval until new work arrived.
                bool progressed = _remaining == 0 && (_offsetAtRefresh is null || offset > _offsetAtRefresh);
                bool refresh = !replaying && high > 0
                    && (progressed || clock.GetElapsedTime(_refreshedAt) >= SafetyInterval);
                if (_remaining > 0) _remaining--;
                return (_cursor, refresh);
            }
        }

        internal void Advance(uint generation, TaskCursor next, long offset)
        {
            lock (sync)
            {
                // COMMIT can resume its caller after another worker has advanced.
                if (generation != _generation || next.Floor < _cursor.Floor) return;
                _cursor = next;
                _offsetAtRefresh = offset;
                _refreshedAt = clock.GetTimestamp();
                _remaining = RefreshInterval - 1;
            }
        }
    }

    public Entry Get(OutboxTaskLoader.ConsumerGroupIdentifier group)
    {
        if (maxKeys <= 0)
        {
            return new Entry(group, _sync, _clock);
        }

        lock (_sync)
        {
            if (_keys.TryGetValue(group, out var cached))
            {
                _lru.Remove(cached.Node);
                _lru.AddFirst(cached.Node);
                return cached;
            }

            while (_keys.Count >= maxKeys && _lru.Last is { } last)
            {
                _lru.RemoveLast();
                _keys.Remove(last.Value);
            }

            var entry = new Entry(group, _sync, _clock);
            _lru.AddFirst(entry.Node);
            _keys[group] = entry;
            return entry;
        }
    }
}
