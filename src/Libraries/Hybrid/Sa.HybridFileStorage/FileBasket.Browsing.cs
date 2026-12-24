using System.Runtime.CompilerServices;

namespace Sa.HybridFileStorage;

public sealed partial class FileBasket
{
    internal IAsyncEnumerable<StorageEntry> StreamAsync(string folder, FolderView view, FolderQuery query, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(query);
        string prefix = Prefix(folder);
        query.Validate();
        if (query.ContinuationToken != null) throw new ArgumentException("Continuations require EnumeratePagesAsync.", nameof(query));
        return Protect(prefix, BrowseAsync(prefix, query with { View = view }, false, ct), ct);
    }

    private IAsyncEnumerable<FileId> KeysAsync(string prefix, CancellationToken ct)
    {
        var query = new FolderQuery { View = FolderView.RecursiveFiles };
        return Protect(prefix, BrowseAsync(prefix, query, true, ct).Select(static e => e.FileId!), ct);
    }

    internal IAsyncEnumerable<FolderPage> PagesAsync(string folder, FolderQuery query, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(query);
        query.Validate();
        _storage.Cursors.Validate(query);
        string prefix = Prefix(folder);
        return Protect(prefix, PageCoreAsync(prefix, query, ct), ct);
    }

    internal ValueTask ReleaseAsync(string path, string token, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(token);
        ct.ThrowIfCancellationRequested();
        _storage.CheckTenant(_tenantId);
        return _storage.Cursors.ReleaseAsync(token, _tenantId, _basket, Prefix(path));
    }

    private IAsyncEnumerable<T> Protect<T>(string prefix, IAsyncEnumerable<T> items, CancellationToken ct)
        => _storage.Access is { } access ? access.StreamAsync(_tenantId, _basket, prefix, items, ct) : items;

    private async IAsyncEnumerable<StorageEntry> BrowseAsync(string prefix, FolderQuery query, bool keysOnly,
        [EnumeratorCancellation] CancellationToken ct)
    {
        // Each enumerator gets its own window, shared across providers in registration order.
        var scan = new StorageScan(_tenantId, prefix, query)
        {
            KeysOnly = keysOnly,
            Unfiltered = _storage.Access?.Unfiltered(_tenantId, _basket, prefix) != false
        };
        foreach (var (provider, browser) in Browsers(ct))
        {
            await foreach (var entry in scan.ReadAsync(provider, browser, _storage.Access, keysOnly, ct).ConfigureAwait(false))
            {
                _storage.CheckBasket(_tenantId, _basket);
                yield return entry;
            }
            if (scan.Complete) yield break;
        }
    }

    private async IAsyncEnumerable<FolderPage> PageCoreAsync(string prefix, FolderQuery query,
        [EnumeratorCancellation] CancellationToken ct)
    {
        _storage.CheckTenant(_tenantId);
        var scope = new PageScope(_tenantId, _basket, prefix, query with { ContinuationToken = null });
        var cursors = _storage.Cursors;
        var reader = query.ContinuationToken is { } continuation ? cursors.Take(continuation, scope)
            : await OpenReaderAsync(scope, ct).ConfigureAwait(false);
        bool parked = false;
        try
        {
            while (await reader.ReadAsync(ct).ConfigureAwait(false) is { } page)
            {
                _storage.CheckBasket(_tenantId, _basket);
                if (page.NextOffset == null)
                {
                    yield return page;
                    yield break;
                }
                string token = cursors.Park(reader);
                parked = true;
                yield return page with { ContinuationToken = token };
                ct.ThrowIfCancellationRequested();
                _storage.CheckTenant(_tenantId);
                reader = cursors.Take(token, scope);
                parked = false;
            }
        }
        finally
        {
            if (!parked) await reader.DisposeAsync().ConfigureAwait(false);
        }
    }

    private async ValueTask<PageReader> OpenReaderAsync(PageScope scope, CancellationToken ct)
    {
        int? total = null;
        if (scope.Query.IncludeTotalCount)
        {
            var all = scope.Query with { Offset = 0, Limit = null };
            total = await CountAsync(scope.Prefix, all, ct).ConfigureAwait(false);
        }
        return new(scope, BrowseAsync(scope.Prefix, scope.Query, false, CancellationToken.None), total);
    }

    private async ValueTask<int> CountAsync(string prefix, FolderQuery query, CancellationToken ct)
    {
        var providers = _storage.Providers(_basket, _tenantId);
        if (providers.Count == 1 && providers[0] is IStorageCounter counter
            && (_storage.Access == null || (_storage.Access.Unfiltered(_tenantId, _basket, prefix) && !query.NeedsMetadata)))
        {
            var count = await counter.CountAsync(new StorageScan(_tenantId, prefix, query), ct).ConfigureAwait(false);
            if (count.HasValue) return count.Value;
        }
        return await BrowseAsync(prefix, query, !query.NeedsMetadata, ct).CountAsync(ct).ConfigureAwait(false);
    }
}

internal interface IStorageCounter
{
    ValueTask<int?> CountAsync(StorageScan scan, CancellationToken ct);
}
