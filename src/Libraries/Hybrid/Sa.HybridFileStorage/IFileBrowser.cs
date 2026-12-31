namespace Sa.HybridFileStorage;

/// <summary>A streamed provider key with optional inline metadata.</summary>
public readonly record struct StorageCandidate(FileId Id, FileMetadata? Metadata = null)
{
    /// <summary>True if inline metadata may be enriched by a metadata lookup for detailed queries.</summary>
    public bool CanEnrich { get; init; }
}

/// <summary>Provider support for streaming keys by literal prefix in one tenant.</summary>
public interface IFileBrowser
{
    /// <summary>Stream candidates in stable provider order. Do not apply a raw offset or limit before visibility checks.</summary>
    IAsyncEnumerable<StorageCandidate> EnumerateAsync(StorageScan scan, CancellationToken cancellationToken = default);

    /// <summary>Return the unique path match. Include retained metadata on reads to report expiry.
    /// Override this method for direct path lookup. The default adapts string-based browsers.</summary>
    async ValueTask<StorageCandidate?> ResolveAsync(FilePath address, bool forDelete, CancellationToken cancellationToken)
    {
        if (!forDelete && this is Providers.IResolveCandidate resolver)
            return await resolver.ResolveAsync(address.TenantId, address.Path, cancellationToken).ConfigureAwait(false);
        var id = await TryResolveAsync(address.TenantId, address.Path, cancellationToken).ConfigureAwait(false);
        return id == null ? null : new(id);
    }

    /// <summary>Returns the unique existing key at an exact path, or null. Ambiguous versions throw.</summary>
    async Task<FileId?> TryResolveAsync(int tenantId, string path, CancellationToken cancellationToken = default)
    {
        var scan = new StorageScan(tenantId, path, new FolderQuery { View = FolderView.RecursiveFiles });
        FileId? match = null;
        await foreach (var file in EnumerateAsync(scan, cancellationToken).ConfigureAwait(false))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (file.Id.FileName != path) continue;
            if (match != null) throw new InvalidOperationException("Multiple versions match the path.");
            match = file.Id;
        }
        return match;
    }
}
