using Sa.HybridFileStorage.Domain;

namespace Sa.HybridFileStorage;

// New overloads ship together. Keep the trailing cancellation token optional for each call shape.
#pragma warning disable RS0026

/// <summary>Copy and move operations with progress reporting.</summary>
public static class FileTransfers
{
    /// <summary>Copies a file, reporting whole percentages by byte count when the length is known.</summary>
    public static Task<StorageResult> CopyAsync(this IHybridFileStorage storage, FileId fileId, string basket,
        IProgress<int> progress, CancellationToken cancellationToken = default)
        => CopyCoreAsync(storage, fileId, basket, null, progress, cancellationToken);

    internal static async Task<StorageResult> CopyCoreAsync(IHybridFileStorage storage, FileId fileId, string basket,
        Func<FileMetadata, UploadFileInput>? configure, IProgress<int>? progress, CancellationToken cancellationToken)
    {
        var result = await HybridFileStorageCopyService.CopyToBasketAsync(storage, fileId, basket, configure,
            cancellationToken, progress).ConfigureAwait(false);
        progress?.Report(100);
        return result;
    }

    /// <summary>Moves a file, reporting 100 only after source deletion.</summary>
    public static Task<FileMoveResult> MoveAsync(this IHybridFileStorage storage, FileId fileId, string basket,
        IProgress<int> progress, CancellationToken cancellationToken = default)
        => FileOperations.MoveAsync(storage, fileId, basket, null, progress, cancellationToken);

    /// <summary>Copies a set of keys to a basket.</summary>
    public static Task<BatchResult<StorageResult>> CopyAsync(this IFileCopier storage, IEnumerable<FileId> files,
        string basket, CancellationToken cancellationToken = default)
        => storage.CopyAsync(files, basket, new BatchOptions(), cancellationToken);

    /// <summary>Copies a set of keys, reporting progress by completed file count.</summary>
    public static Task<BatchResult<StorageResult>> CopyAsync(this IFileCopier storage, IEnumerable<FileId> files,
        string basket, BatchOptions options, CancellationToken cancellationToken = default)
        => storage.CopyToScopeBatchAsync(files, basket, options: options, cancellationToken: cancellationToken);

    /// <summary>Moves a set of keys to a basket.</summary>
    public static Task<BatchResult<StorageResult>> MoveAsync(this IFileCopier storage, IEnumerable<FileId> files,
        string basket, CancellationToken cancellationToken = default)
        => storage.MoveAsync(files, basket, new BatchOptions(), cancellationToken);

    /// <summary>Moves distinct targets. Unconfirmed deletions count as failures.</summary>
    public static Task<BatchResult<StorageResult>> MoveAsync(this IFileCopier storage, IEnumerable<FileId> files,
        string basket, BatchOptions options, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(storage);
        if (storage is HybridFileStorage hybrid) hybrid.Access?.EnsureActive();
        ArgumentNullException.ThrowIfNull(files);
        ArgumentNullException.ThrowIfNull(basket);
        cancellationToken.ThrowIfCancellationRequested();
        var snapshot = files.ToArray();
        EnsureUnique(snapshot);
        return HybridFileStorageBatchCopier.RunAsync((storage as HybridFileStorage)?.Access, snapshot,
            (id, ct) => RequireDeletionAsync(storage.MoveAsync(id, basket, ct)), options, cancellationToken);
    }

    internal static void EnsureUnique(IEnumerable<FileId> files)
    {
        HashSet<(int, string)> targets = [];
        foreach (var file in files)
        {
            string path = FileBasket.Normalize(file.FileName);
            if (!targets.Add((file.TenantId, path.ToUpperInvariant())))
                throw new InvalidOperationException($"Ambiguous destination for '{path}'. Select distinct file names.");
        }
    }

    internal static async Task<StorageResult> RequireDeletionAsync(Task<FileMoveResult> operation)
    {
        var move = await operation.ConfigureAwait(false);
        if (move.SourceDeleted) return move.Destination;
        var error = new IOException("Destination written but source deletion was not confirmed.");
        error.Data[nameof(FileMoveResult.Destination)] = move.Destination;
        throw error;
    }
}
#pragma warning restore RS0026
