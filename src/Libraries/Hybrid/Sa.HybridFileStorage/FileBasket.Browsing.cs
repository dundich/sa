using System.Runtime.CompilerServices;

namespace Sa.HybridFileStorage;

public sealed partial class FileBasket
{
    internal IAsyncEnumerable<StorageEntry> StreamAsync(string folder, FolderView view, FolderQuery query, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(query);
        string prefix = Prefix(folder);
        query.Validate();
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
        string prefix = Prefix(folder);
        return Protect(prefix, PageCoreAsync(prefix, query, ct), ct);
    }

    private IAsyncEnumerable<T> Protect<T>(string prefix, IAsyncEnumerable<T> items, CancellationToken ct)
        => _storage.Access is { } access ? access.StreamAsync(_tenantId, _basket, prefix, items, ct) : items;

    private async IAsyncEnumerable<StorageEntry> BrowseAsync(string prefix, FolderQuery query, bool keysOnly,
        [EnumeratorCancellation] CancellationToken ct)
    {
        // Each enumerator gets its own window, shared across providers in registration order.
        var scan = new StorageScan(_tenantId, prefix, query);
        foreach (var (provider, browser) in Browsers(ct))
        {
            await foreach (var entry in scan.ReadAsync(provider, browser, _storage.Access, keysOnly, ct).ConfigureAwait(false))
                yield return entry;
            if (scan.Complete) yield break;
        }
    }

    private async IAsyncEnumerable<FolderPage> PageCoreAsync(string prefix, FolderQuery query,
        [EnumeratorCancellation] CancellationToken ct)
    {
        int? total = null;
        if (query.IncludeTotalCount)
        {
            var all = query with { Offset = 0, Limit = null };
            total = await BrowseAsync(prefix, all, false, ct).CountAsync(ct).ConfigureAwait(false);
        }

        int offset = query.Offset;
        List<StorageEntry> page = [];
        await foreach (var entry in BrowseAsync(prefix, query, false, ct).ConfigureAwait(false))
        {
            if (page.Count == query.PageSize)
            {
                offset = checked(offset + page.Count);
                yield return new(page.AsReadOnly(), offset, total);
                page = [];
            }
            page.Add(entry);
        }
        ct.ThrowIfCancellationRequested();
        if (page.Count != 0 || (total.HasValue && offset == query.Offset))
            yield return new(page.AsReadOnly(), null, total);
    }
}
