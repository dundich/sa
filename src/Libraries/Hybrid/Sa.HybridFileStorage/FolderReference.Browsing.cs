namespace Sa.HybridFileStorage;

public readonly partial struct FolderReference
{
#pragma warning disable RS0026 // Query and cancellation overloads ship together.
    /// <summary>Streams files directly inside this folder.</summary>
    public IAsyncEnumerable<StorageEntry> EnumerateFilesAsync(CancellationToken cancellationToken = default)
        => EnumerateFilesAsync(new FolderQuery(), cancellationToken);

    /// <summary>Streams matching direct files.</summary>
    public IAsyncEnumerable<StorageEntry> EnumerateFilesAsync(FolderQuery query, CancellationToken cancellationToken = default)
        => Basket.StreamAsync(Path, FolderView.Files, query, cancellationToken);

    /// <summary>Streams immediate virtual subfolders.</summary>
    public IAsyncEnumerable<StorageEntry> EnumerateFoldersAsync(CancellationToken cancellationToken = default)
        => EnumerateFoldersAsync(new FolderQuery(), cancellationToken);

    /// <summary>Streams matching immediate virtual subfolders.</summary>
    public IAsyncEnumerable<StorageEntry> EnumerateFoldersAsync(FolderQuery query, CancellationToken cancellationToken = default)
        => Basket.StreamAsync(Path, FolderView.Folders, query, cancellationToken);

    /// <summary>Streams direct files and virtual subfolders.</summary>
    public IAsyncEnumerable<StorageEntry> EnumerateEntriesAsync(CancellationToken cancellationToken = default)
        => EnumerateEntriesAsync(new FolderQuery(), cancellationToken);

    /// <summary>Streams matching direct files and virtual subfolders.</summary>
    public IAsyncEnumerable<StorageEntry> EnumerateEntriesAsync(FolderQuery query, CancellationToken cancellationToken = default)
        => Basket.StreamAsync(Path, FolderView.Entries, query, cancellationToken);

    /// <summary>Recursively streams files matching a leaf name mask.</summary>
    public IAsyncEnumerable<StorageEntry> SearchStreamAsync(string pattern, CancellationToken cancellationToken = default)
        => SearchStreamAsync(new FolderQuery { Pattern = pattern }, cancellationToken);

    /// <summary>Recursively streams files matching a query.</summary>
    public IAsyncEnumerable<StorageEntry> SearchStreamAsync(FolderQuery query, CancellationToken cancellationToken = default)
        => Basket.StreamAsync(Path, FolderView.RecursiveFiles, query, cancellationToken);

    /// <summary>Streams pages of direct entries.</summary>
    public IAsyncEnumerable<FolderPage> EnumeratePagesAsync(CancellationToken cancellationToken = default)
        => EnumeratePagesAsync(new FolderQuery(), cancellationToken);

    /// <summary>Streams pages of the selected view. An explicit total requires a counting pass.</summary>
    public IAsyncEnumerable<FolderPage> EnumeratePagesAsync(FolderQuery query, CancellationToken cancellationToken = default)
        => Basket.PagesAsync(Path, query, cancellationToken);
    /// <summary>Release an unused page continuation immediately.</summary>
    public ValueTask ReleaseContinuationAsync(string token, CancellationToken ct = default)
        => Basket.ReleaseAsync(Path, token, ct);

#pragma warning restore RS0026
}
