using Sa.Classes;
using Sa.Extensions;
using Sa.Partitional.PostgreSql.SqlBuilder;
using System.Collections.Concurrent;

namespace Sa.Partitional.PostgreSql.Cache;

internal interface ICatalogLookup
{
    Task<bool> ExistsAsync(ITableSettings table, StrOrNum[] values, DateTimeOffset? date, CancellationToken ct);
}

internal interface IPartitionRevision
{
    long Revision { get; }
    long Version(string table);
}

internal sealed class PartCache(
    IPartRepository repository
    , ISqlBuilder sqlBuilder
    , PartitionCacheSettings settings
    , TimeProvider? timeProvider = null) : IPartCache
{
    /// <summary>
    /// One cached partition-metadata snapshot for a single table.
    /// </summary>
    /// <param name="Load">
    /// The in-flight or completed database read. Wrapped in <see cref="Lazy{T}"/> so that
    /// concurrent callers share a single round-trip (single-flight), and so the terminal state can
    /// be inspected via <see cref="Lazy{T}.IsValueCreated"/> without forcing the load to start.
    /// </param>
    /// <param name="ExpiresAt">
    /// Lazy TTL deadline, evaluated against the <see cref="System.TimeProvider"/> on the read path.
    /// Deliberately not a timer, so the cache owns no timer and no disposable resource.
    /// </param>
    private sealed record CacheEntry(
        Lazy<Task<List<PartByRangeInfo>>> Load
        , DateTimeOffset ExpiresAt);

    private readonly ConcurrentDictionary<string, CacheEntry> _cache = new();

    /// <summary>
    /// Partitions this process has already ensured, with the deadline of that knowledge.
    /// </summary>
    /// <remarks>
    /// The snapshot starts at <see cref="SnapshotFloor"/> and only widens by a partition period, so a
    /// date older than the window is <i>never</i> in it: <see cref="InCacheAsync"/> keeps answering "not
    /// there", and <c>EnsureParts</c> re-ran the whole (idempotent) DDL batch on every call. Backdated
    /// writes are exactly the case where that matters, so an ensured partition is remembered here for
    /// <see cref="PartitionCacheSettings.CacheTtl"/> - the same staleness the snapshot itself accepts.
    /// The entries are dropped by <see cref="RemoveCacheAsync()"/>, which the migration and cleanup jobs
    /// call after they changed partitions behind the cache's back.
    /// </remarks>
    private readonly ConcurrentDictionary<EnsuredKey, DateTimeOffset> _ensured = new();

    private readonly Lock _gate = new();
    private readonly Queue<EnsuredKey> _order = new();
    private long _revision;
    private long _generation;

    // Each committed maintenance operation can retire leaves even if a later operation fails.
    private readonly ConcurrentDictionary<string, long> _versions = new(StringComparer.Ordinal);

    private void Refresh(ISqlTableBuilder? table)
    {
        if (table == null || repository is not IPartitionRevision source) return;
        RefreshModule();
        string name = table.FullName;
        if (_versions.GetValueOrDefault(name) == source.Version(name)) return;
        lock (_gate)
        {
            long version = source.Version(name);
            if (_versions.GetValueOrDefault(name) == version) return;
            Interlocked.Increment(ref _generation);
            if (_cache.TryRemove(name, out var removed)) Discard(removed);
            int count = _order.Count;
            while (count-- > 0)
            {
                var key = _order.Dequeue();
                if (key.Table == name) _ensured.TryRemove(key, out _);
                else _order.Enqueue(key);
            }
            _versions[name] = version;
        }
    }

    private void RefreshModule()
    {
        if (repository is not IPartitionRevision source || source.Revision == Volatile.Read(ref _revision)) return;

        lock (_gate)
        {
            long current = source.Revision;
            if (current == _revision) return;
            Clear();
            Volatile.Write(ref _revision, current);
        }
    }

    private readonly TimeProvider _timeProvider = timeProvider ?? TimeProvider.System;

    public Task EnsureListAsync(string table, StrOrNum[] values, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (sqlBuilder[table] is not { PartBy: null, Settings.Layout.ListColumns.Count: > 0 })
            throw new InvalidOperationException("EnsureListAsync requires LIST without RANGE.");
        return EnsureCacheAsync(table, null, values, ct);
    }

    public async Task<bool> InCacheAsync(
        string tableName,
        DateTimeOffset? date,
        StrOrNum[] partValues,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        // Resolve the builder once: this path runs for every EnsureParts call.
        ISqlTableBuilder? builder = sqlBuilder[tableName];
        if (builder is null) return false;
        Refresh(builder);
        if (repository is ICatalogLookup lookup)
            return await lookup.ExistsAsync(builder.Settings, partValues, date, cancellationToken).ConfigureAwait(false);
        if (builder.PartBy == null)
        {
            return _ensured.TryGetValue(EnsuredKeyOf(tableName, builder, date, partValues), out var until)
                && until > _timeProvider.GetUtcNow();
        }

        List<PartByRangeInfo> list = await GetPartsInCache(builder, tableName, cancellationToken).ConfigureAwait(false);

        if (list.Count == 0) return false;

        // A plain loop, not List.Exists with a capturing lambda: the closure and the
        // SequenceEqual enumerator were allocated per EnsureParts even on a cache hit.
        foreach (PartByRangeInfo cached in list)
        {
            if (SameValues(cached.PartValues, partValues)
                && cached.PartBy.GetRange(cached.FromDate).InRange(date ?? throw new InvalidOperationException("Missing RANGE date.")))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Compares a cached branch with the requested one element by element.
    /// </summary>
    /// <remarks>
    /// A hand-written loop because the cached values are an <see cref="IReadOnlyList{T}"/> now (the
    /// snapshot is read-only), and <c>AsSpan()</c> is not available on it - while this runs on every
    /// <c>EnsureParts</c> call and must not allocate an enumerator.
    /// </remarks>
    private static bool SameValues(IReadOnlyList<StrOrNum> cached, StrOrNum[] requested)
    {
        if (cached.Count != requested.Length) return false;

        for (int i = 0; i < requested.Length; i++)
        {
            if (!cached[i].Equals(requested[i])) return false;
        }

        return true;
    }

    /// <summary>
    /// Cache key of a table: the resolved fully qualified name when the builder knows the table, so
    /// <c>events</c> and <c>public.events</c> share one snapshot instead of loading the same table
    /// twice under two keys.
    /// </summary>
    private static string CacheKey(string tableName, ISqlTableBuilder? builder)
        => builder?.FullName ?? tableName;

    private async Task<List<PartByRangeInfo>> GetPartsInCache(
        ISqlTableBuilder builder,
        string tableName,
        CancellationToken cancellationToken)
    {
        DateTimeOffset now = _timeProvider.GetUtcNow();

        string key = CacheKey(tableName, builder);

        if (_cache.TryGetValue(key, out CacheEntry? entry) && IsUsable(entry, now))
        {
            return await AwaitLoad(entry, key, cancellationToken).ConfigureAwait(false);
        }

        // Expired, faulted or cancelled: drop it so the next read starts from a clean slate.
        if (entry is not null && _cache.TryRemove(new KeyValuePair<string, CacheEntry>(key, entry))) Discard(entry);

        CacheEntry fresh = new(
            new Lazy<Task<List<PartByRangeInfo>>>(
                () => SelectPartsInDb(builder, tableName),
                LazyThreadSafetyMode.ExecutionAndPublication),
            now + settings.CacheTtl);

        // Losers of the race adopt the winner's entry, so every caller awaits one single load.
        entry = _cache.GetOrAdd(key, fresh);

        return await AwaitLoad(entry, key, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Detaches an entry that is no longer cached, making sure a load that is still in flight stays
    /// observed: once the entry is gone, the only thing that could still read its failure is a
    /// continuation attached here. Without it a load that faults after every caller left (each one
    /// through <c>WaitAsync(token)</c>) becomes an unobserved task, and the database error behind it
    /// is reported nowhere.
    /// </summary>
    private static void Discard(CacheEntry? entry)
    {
        // IsValueCreated first: touching .Value on a not-yet-started Lazy would start the load.
        if (entry is null || !entry.Load.IsValueCreated) return;

        _ = entry.Load.Value.ContinueWith(
            static faulted => _ = faulted.Exception,
            CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }

    /// <summary>
    /// An entry is reusable while it has not expired and its load has neither faulted nor been
    /// cancelled. A load that is still in flight counts as reusable — sharing it is the whole point.
    /// </summary>
    private static bool IsUsable(CacheEntry entry, DateTimeOffset now)
    {
        if (entry.ExpiresAt <= now) return false;

        // IsValueCreated is checked first on purpose: touching .Value on a not-yet-started
        // Lazy<Task<T>> would start the load as a side effect of a mere status check.
        if (!entry.Load.IsValueCreated) return true;

        Task<List<PartByRangeInfo>> load = entry.Load.Value;
        return !load.IsFaulted && !load.IsCanceled;
    }

    private async Task<List<PartByRangeInfo>> AwaitLoad(
        CacheEntry entry,
        string cacheKey,
        CancellationToken cancellationToken)
    {
        Task<List<PartByRangeInfo>> load = entry.Load.Value;

        // Cache hit: the shared load has already completed. Returning the list directly avoids the
        // Task that WaitAsync allocates for an already-finished operation. A cancelled caller still
        // goes through WaitAsync below, preserving the token contract.
        if (load.IsCompletedSuccessfully && !cancellationToken.IsCancellationRequested)
        {
            // A completed task takes the synchronous branch of the await, so this still avoids the
            // Task that WaitAsync allocates for a finished operation.
            return await load.ConfigureAwait(false);
        }

        try
        {
            // WaitAsync rather than a bare await: the caller's token must cancel only this await and
            // never the shared load that other callers are already waiting on. Handing the caller's
            // token to the cached task instead would let one caller poison the entry for all.
            return await load.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch when (load.IsFaulted || load.IsCanceled)
        {
            // Evict — but only while this exact entry is still the current one (TryRemove matches
            // key AND value), so a concurrent reload is not thrown away. The original exception
            // reaches the caller, and the next call re-queries the database instead of replaying a
            // stale failure forever.
            //
            // It has to be the *cache key*, not the caller's table name: the entry was stored under
            // the resolved full name (see CacheKey), so removing by a bare name here would quietly
            // stop evicting for a caller that passes "events" instead of "public.events".
            if (_cache.TryRemove(new KeyValuePair<string, CacheEntry>(cacheKey, entry))) Discard(entry);
            throw;
        }
    }

    // search and set the cache duration based result set
    private async Task<List<PartByRangeInfo>> SelectPartsInDb(ISqlTableBuilder builder, string tableName)
    {
        try
        {
            DateTimeOffset from = SnapshotFloor(builder);

            // CancellationToken.None on purpose: this load is shared by every caller awaiting the
            // entry, so it must not be bound to any single caller's token. Npgsql's command and
            // connection timeouts are what bound it.
            return await repository.GetPartsFromDateAsync(tableName, from, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Npgsql.PostgresException ex) when (PgErrorCodes.IsUndefinedTable(ex))
        {
            return [];
        }
    }

    /// <summary>
    /// Lower bound of the snapshot loaded for a table.
    /// </summary>
    /// <remarks>
    /// The snapshot query keeps partitions whose range <i>starts</i> at or after this instant. The
    /// configured <see cref="PartitionCacheSettings.CachedFromDate"/> alone is not enough: it defaults to
    /// one day, while the partition currently being written to may have started much earlier — a
    /// monthly partition started on the 1st, a yearly one on 1 January. Such a partition would never
    /// be in the snapshot, so every <c>EnsureParts</c> for it looked like a miss and re-ran the whole
    /// partition DDL. The window is therefore widened to at least one full partition period of the
    /// table; a daily period equals the default <see cref="PartitionCacheSettings.CachedFromDate"/>, so
    /// nothing changes for day-partitioned tables.
    /// </remarks>
    private DateTimeOffset SnapshotFloor(ISqlTableBuilder builder)
    {
        TimeSpan lookback = settings.CachedFromDate;

        if (builder.PartBy is { } partBy)
        {
            TimeSpan period = partBy.PartByRange switch
            {
                PartByRange.Day => TimeSpan.FromDays(1),
                PartByRange.Month => TimeSpan.FromDays(31),
                PartByRange.Year => TimeSpan.FromDays(366),
                _ => TimeSpan.FromDays(1),
            };

            if (period > lookback) lookback = period;
        }

        return (_timeProvider.GetUtcNow() - lookback).StartOfDay();
    }

    public async Task EnsureCacheAsync(
        string tableName,
        DateTimeOffset? date,
        StrOrNum[] partValues,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ISqlTableBuilder? builder = sqlBuilder[tableName];
        Refresh(builder);
        long generation = Volatile.Read(ref _generation);
        DateTimeOffset now = _timeProvider.GetUtcNow();

        EnsuredKey ensuredKey = EnsuredKeyOf(tableName, builder, date, partValues);

        if (_ensured.TryGetValue(ensuredKey, out DateTimeOffset expiresAt) && expiresAt > now) return;

        if (repository is not ICatalogLookup && await InCacheAsync(tableName, date, partValues, cancellationToken).ConfigureAwait(false))
        {
            Remember(ensuredKey, now, generation);
            return;
        }

        await repository.CreatePartAsync(tableName, date, partValues, cancellationToken).ConfigureAwait(false);

        await RemoveCacheAsync(tableName, cancellationToken).ConfigureAwait(false);

        Remember(ensuredKey, now, generation);

        // The DDL just executed is `CREATE TABLE IF NOT EXISTS` for the leaf plus the cache row, so
        // when it returns the partition exists — re-reading the snapshot could only tell us whether
        // the *cache window* covers the date. It does not for a date older than
        // `PartitionCacheSettings.CachedFromDate`: the old second `InCache` therefore returned false for
        // every backdated write, driving a full DDL pass and a cache flush on each call, forever.
    }

    /// <summary>
    /// Identity of an ensured partition: its table, the <i>period</i> its date falls into (so every
    /// day of a monthly partition is the same key) and its list values.
    /// </summary>
    private static EnsuredKey EnsuredKeyOf(
        string tableName,
        ISqlTableBuilder? builder,
        DateTimeOffset? date,
        StrOrNum[] partValues)
    {
        if (builder == null) throw new KeyNotFoundException(tableName);
        if (date.HasValue != (builder.PartBy != null))
            throw new InvalidOperationException($"Date does not match partition layout for {tableName}.");

        return new EnsuredKey(
            CacheKey(tableName, builder),
            date is { } time ? (builder.PartBy ?? throw new InvalidOperationException("Missing range period.")).GetRange(time).Start.ToUnixTimeSeconds() : null,
            SqlTemplate.StrOrNumsToFmtString(partValues));
    }

    private void Remember(EnsuredKey key, DateTimeOffset now, long generation)
    {
        lock (_gate)
        {
            if (generation != _generation) return;
            if (!_ensured.ContainsKey(key))
            {
                if (_order.Count >= settings.MaxEnsuredEntries) _ensured.TryRemove(_order.Dequeue(), out _);
                _order.Enqueue(key);
            }
            _ensured[key] = now + settings.CacheTtl;
        }
    }

    public Task RemoveCacheAsync(string tableName, CancellationToken cancellationToken = default)
    {
        ISqlTableBuilder? builder = sqlBuilder[tableName];
        if (_cache.TryRemove(CacheKey(tableName, builder), out CacheEntry? removed)) Discard(removed);
        return Task.CompletedTask;
    }

    /// <summary>
    /// Drops every cached snapshot. Used after a bulk change — a migration that created partitions,
    /// or a cleanup that dropped them — which happened behind the cache's back.
    /// </summary>
    public Task RemoveCacheAsync()
    {
        lock (_gate) Clear();
        return Task.CompletedTask;
    }

    private void Clear()
    {
        Interlocked.Increment(ref _generation);
        foreach (KeyValuePair<string, CacheEntry> item in _cache)
        {
            if (_cache.TryRemove(item)) Discard(item.Value);
        }

        _ensured.Clear();
        _order.Clear();
    }

    /// <summary>
    /// Key of one "already ensured" partition. A record, not a joined string: the parts are compared
    /// by value, so no separator inside a table name or a value can merge two different keys.
    /// </summary>
    private readonly record struct EnsuredKey(string Table, long? PeriodStart, string Values);
}
