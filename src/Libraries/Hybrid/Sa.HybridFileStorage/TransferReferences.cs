using Sa.HybridFileStorage.Domain;

namespace Sa.HybridFileStorage;

#pragma warning disable RS0026 // All options overloads have a trailing optional cancellation token.
public sealed partial class FileBasket
{
    internal Task<TransferResult> TransferAsync(string path, FileReference destination, TransferOptions options,
        bool move, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(options);
        options.Validate();
        ArgumentNullException.ThrowIfNull(destination);
        CheckDestination(path, destination, move);
        return TransferResolvedAsync(path, destination, options, move, ct);
    }

    private async Task<TransferResult> TransferResolvedAsync(string path, FileReference destination, TransferOptions options,
        bool move, CancellationToken ct)
    {
        var resolved = await ResolveWithInfoAsync(path, ct).ConfigureAwait(false);
        return await new TransferPipeline(_storage.Nested, options, _ => destination.Basket.Target(destination.Path, move))
            .SingleAsync(resolved.Id, resolved.Metadata, ct).ConfigureAwait(false);
    }

    private TransferTarget Target(string path, bool move)
        => new(_basket, new() { TenantId = _tenantId, FileName = Normalize(path) }, move);

    internal (TransferPipeline Pipeline, IAsyncEnumerable<FileId> Files) Plan(string path, FolderReference destination,
        TransferOptions options, bool move, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(destination);
        options.Validate();
        var target = destination.Basket;
        string from = Prefix(path);
        string to = Prefix(destination.Path);
        CheckFolders(target, from, to, move);
        return (new(_storage, options, id => target.Target(to + id.FileName[from.Length..], move)), KeysAsync(from, ct));
    }
}

public sealed partial class FileReference
{
    /// <summary>Copy using the requested conflict and progress policy.</summary>
    public Task<TransferResult> CopyToAsync(FileReference destination, TransferOptions options, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(destination);
        return Basket.TransferAsync(Path, destination, options, false, ct);
    }

    /// <summary>Copy using the requested conflict and progress policy.</summary>
    public Task<TransferResult> CopyToAsync(FileBasket destination, TransferOptions options, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(destination);
        return Basket.TransferAsync(Path, destination.File(Path), options, false, ct);
    }

    /// <summary>Move using the requested conflict and progress policy.</summary>
    public Task<TransferResult> MoveToAsync(FileReference destination, TransferOptions options, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(destination);
        return Basket.TransferAsync(Path, destination, options, true, ct);
    }

    /// <summary>Move using the requested conflict and progress policy.</summary>
    public Task<TransferResult> MoveToAsync(FileBasket destination, TransferOptions options, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(destination);
        return Basket.TransferAsync(Path, destination.File(Path), options, true, ct);
    }

}

public sealed partial class FolderReference
{
    /// <summary>Copy recursively with bounded buffering, in completion order.</summary>
    public IAsyncEnumerable<TransferResult> CopyStreamAsync(FolderReference destination, TransferOptions options, CancellationToken ct = default)
    {
        var (pipeline, files) = Basket.Plan(Path, destination, options, false, ct);
        return pipeline.StreamAsync(files, null, ct);
    }

    /// <summary>Copy in completion order with default options.</summary>
    public IAsyncEnumerable<TransferResult> CopyStreamAsync(FolderReference destination, CancellationToken ct = default)
        => CopyStreamAsync(destination, new TransferOptions(), ct);

    /// <summary>Copy recursively after checking all target names.</summary>
    public Task<BatchResult<StorageResult>> CopyToAsync(FolderReference destination, TransferOptions options, CancellationToken ct = default)
    {
        var (pipeline, files) = Basket.Plan(Path, destination, options, false, ct);
        return pipeline.CollectAsync(files, ct);
    }

    /// <summary>Move recursively with bounded buffering, in completion order.</summary>
    public IAsyncEnumerable<TransferResult> MoveStreamAsync(FolderReference destination, TransferOptions options, CancellationToken ct = default)
    {
        var (pipeline, files) = Basket.Plan(Path, destination, options, true, ct);
        return pipeline.StreamAsync(files, null, ct);
    }

    /// <summary>Move in completion order with default options.</summary>
    public IAsyncEnumerable<TransferResult> MoveStreamAsync(FolderReference destination, CancellationToken ct = default)
        => MoveStreamAsync(destination, new TransferOptions(), ct);

    /// <summary>Move recursively after checking all target names.</summary>
    public Task<BatchResult<StorageResult>> MoveToAsync(FolderReference destination, TransferOptions options, CancellationToken ct = default)
    {
        var (pipeline, files) = Basket.Plan(Path, destination, options, true, ct);
        return pipeline.CollectAsync(files, ct);
    }

}

/// <summary>Transfer exact provider keys without resolving relative paths.</summary>
public static class KeyTransfers
{
    /// <summary>Copy by exact file ID.</summary>
    public static Task<TransferResult> CopyAsync(this IHybridFileStorage storage,
        FileId fileId, string basket, TransferOptions options, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(fileId);
        return Pipeline(storage, basket, options, false).SingleAsync(fileId, null, ct);
    }

    /// <summary>Copy by exact file ID.</summary>
    public static IAsyncEnumerable<TransferResult> CopyStreamAsync(this IHybridFileStorage storage,
        IAsyncEnumerable<FileId> files, string basket, TransferOptions options, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(files);
        return Pipeline(storage, basket, options, false).StreamAsync(files, null, ct);
    }

    /// <summary>Move by exact file ID.</summary>
    public static Task<TransferResult> MoveAsync(this IHybridFileStorage storage,
        FileId fileId, string basket, TransferOptions options, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(fileId);
        return Pipeline(storage, basket, options, true).SingleAsync(fileId, null, ct);
    }

    /// <summary>Move by exact file ID.</summary>
    public static IAsyncEnumerable<TransferResult> MoveStreamAsync(this IHybridFileStorage storage,
        IAsyncEnumerable<FileId> files, string basket, TransferOptions options, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(files);
        return Pipeline(storage, basket, options, true).StreamAsync(files, null, ct);
    }

    /// <summary>Move a snapshot after checking for duplicate targets.</summary>
    public static Task<BatchResult<StorageResult>> MoveAsync(this IHybridFileStorage storage,
        IEnumerable<FileId> files, string basket, TransferOptions options, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(files);
        return Pipeline(storage, basket, options, true).CollectAsync(files.ToAsyncEnumerable(), ct);
    }

    /// <summary>Copy a snapshot after checking for duplicate targets.</summary>
    public static Task<BatchResult<StorageResult>> CopyAsync(this IHybridFileStorage storage,
        IEnumerable<FileId> files, string basket, TransferOptions options, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(files);
        return Pipeline(storage, basket, options, false).CollectAsync(files.ToAsyncEnumerable(), ct);
    }

    private static TransferPipeline Pipeline(IHybridFileStorage storage, string basket, TransferOptions options, bool move)
    {
        ArgumentNullException.ThrowIfNull(storage);
        ArgumentException.ThrowIfNullOrWhiteSpace(basket);
        ArgumentNullException.ThrowIfNull(options);
        if (storage is not HybridFileStorage hybrid) throw new NotSupportedException("Requires a Hybrid facade.");
        return new(hybrid, options, id => new(basket, new() { TenantId = id.TenantId, FileName = id.FileName }, move));
    }
}
#pragma warning restore RS0026
