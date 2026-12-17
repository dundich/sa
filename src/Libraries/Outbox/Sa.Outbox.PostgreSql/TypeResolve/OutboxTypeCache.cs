using Sa.Classes;
using Sa.Outbox.PostgreSql.Services;

namespace Sa.Outbox.PostgreSql.TypeResolve;

internal sealed class OutboxTypeCache : IOutboxTypeCache
{
    private readonly IOutboxMsgTypeRepository _repository;

    private readonly ResetLazy<Task<Storage>> _cache;

    /// <summary>
    /// The last successfully loaded snapshot, published for the synchronous fast path.
    /// <see cref="ResetAsync"/> clears it so the next lookup cannot keep answering from the map
    /// that was just invalidated; a load still in flight may republish an older append-only
    /// snapshot, which only makes a lookup for a newly added type fall back to the slow path.
    /// </summary>
    private volatile Storage? _ready;

    public OutboxTypeCache(IOutboxMsgTypeRepository repository)
    {
        _repository = repository;
        _cache = new(LoadAsync);
    }

    internal class Storage
    {
        private readonly Dictionary<long, string> _hashType = [];
        private readonly Dictionary<string, long> _typeHash = [];

        internal Storage(IReadOnlyCollection<(long id, string typeName)> hashCodes)
        {
            foreach (var (id, typeName) in hashCodes)
            {
                _hashType[id] = typeName;
                _typeHash[typeName] = id;
            }
        }

        public long? GetCode(string typeName)
            => _typeHash.TryGetValue(typeName, out var code) ? code : null;

        public string? GetType(long code)
        {
            if (_hashType.TryGetValue(code, out var name)) return name;
            return default;
        }
    }

    public bool TryGetCode(string typeName, out long code)
    {
        Storage? storage = _ready;

        if (storage is not null && storage.GetCode(typeName) is { } found)
        {
            code = found;
            return true;
        }

        code = 0;
        return false;
    }

    public bool TryGetTypeName(long code, out string? typeName)
    {
        Storage? storage = _ready;
        typeName = storage?.GetType(code);
        return typeName is not null;
    }

    public async Task<long?> GetCodeAsync(string typeName, CancellationToken cancellationToken)
    {
        Storage storage = await GetStorageAsync(cancellationToken).ConfigureAwait(false);
        return storage.GetCode(typeName);
    }

    public async Task<string?> GetTypeNameAsync(long code, CancellationToken cancellationToken)
    {
        Storage storage = await GetStorageAsync(cancellationToken).ConfigureAwait(false);
        return storage.GetType(code);
    }

    public Task ResetAsync(CancellationToken cancellationToken)
    {
        // Reset is not cancellable on purpose: the caller has already written the row, and
        // honouring a cancel here would leave the in-process map stale forever. The token is
        // part of the interface for symmetry with the async members.
        _ = cancellationToken;

        // Clear the fast-path snapshot before invalidating the lazy: a concurrent lookup must
        // not resolve against the map that is being dropped.
        _ready = null;
        _cache.Reset();
        return Task.CompletedTask;
    }

    private Task<Storage> GetStorageAsync(CancellationToken cancellationToken)
    {
        // Starting the shared load is not cancellable, so an already-cancelled caller must not
        // trigger it: there may be nobody left to use the snapshot, and the query would hold a
        // connection until its command timeout. A completed cache value is still served through
        // ObserveAsync/WaitAsync above this check.
        if (!_cache.IsValueCreated && cancellationToken.IsCancellationRequested)
        {
            return Task.FromCanceled<Storage>(cancellationToken);
        }

        return ObserveAsync(_cache.Value, cancellationToken);
    }

    /// <summary>
    /// Waits for the shared load on the caller's token, and forgets a load that failed so the next
    /// lookup asks the database again instead of replaying the same failure forever.
    /// </summary>
    /// <remarks>
    /// The load itself runs untied to any one caller (<see cref="CancellationToken.None"/> in
    /// <see cref="LoadAsync"/>): it belongs to the cache. Handing it the first caller's token meant
    /// that caller's cancellation — an aborted publish, a poll ending with the host — faulted the
    /// shared task, so every concurrent caller whose own token was still live failed with it, and
    /// the reset below made them retry a load nobody had cancelled. A caller that gives up waiting
    /// still returns promptly; the read in flight finishes on the data source's command timeout and
    /// publishes its snapshot for the next lookup.
    /// </remarks>
    private async Task<Storage> ObserveAsync(Task<Storage> load, CancellationToken cancellationToken)
    {
        try
        {
            return await load.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Only this caller stopped waiting: the shared load is neither faulted nor reset.
            throw;
        }
        catch
        {
            _cache.Reset();
            throw;
        }
    }

    private async Task<Storage> LoadAsync()
    {
        var hashCodes = await _repository.SelectAll(CancellationToken.None).ConfigureAwait(false);

        // The snapshot is immutable and fully built before the volatile publish, so a reader
        // that sees _ready sees a consistent pair of maps.
        var storage = new Storage(hashCodes);
        _ready = storage;
        return storage;
    }
}
