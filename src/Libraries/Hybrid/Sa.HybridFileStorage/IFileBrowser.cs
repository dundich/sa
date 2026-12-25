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
