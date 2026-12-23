using Sa.HybridFileStorage.Domain;

namespace Sa.HybridFileStorage;

/// <summary>
/// Provides extension methods for common file storage operations on <see cref="IHybridFileStorage"/>.
/// </summary>
/// <remarks>
/// The implementation lives in <see cref="HybridFileStorageCopyService"/> (single-file copy) and
/// <see cref="HybridFileStorageBatchCopier"/> (parallel batch copy); this class keeps the public
/// extension surface and its documentation.
/// </remarks>
public static class HybridFileStorageExtensions
{
    /// <summary>
    /// Copies a file from the local filesystem into the hybrid file storage.
    /// </summary>
    /// <param name="storage">The hybrid file storage instance.</param>
    /// <param name="filePath">The path to the local file to upload.</param>
    /// <param name="basket">The target basket (container) name.</param>
    /// <param name="input">Metadata about the file being uploaded.</param>
    /// <param name="bufferSize">The size of the buffer used when reading the file. Defaults to 81920 bytes.</param>
    /// <param name="ct">A cancellation token to cancel the operation if needed.</param>
    /// <returns>A <see cref="StorageResult"/> containing the result of the upload operation.</returns>
    public static Task<StorageResult> CopyFromFileAsync(
        this IFileWriter storage,
        string filePath,
        string basket,
        UploadFileInput input,
        int bufferSize = 81920,
        CancellationToken ct = default)
        => HybridFileStorageCopyService.CopyFromFileAsync(storage, filePath, basket, input, bufferSize, ct);

    /// <summary>
    /// Copies multiple files from various storage scopes to a target basket in parallel.
    /// </summary>
    /// <param name="storage">The hybrid file storage instance.</param>
    /// <param name="fileIds">The collection of file IDs to copy.</param>
    /// <param name="basket">The target basket (container) name.</param>
    /// <param name="configure">An optional callback to customize the upload metadata based on each source file's metadata.</param>
    /// <param name="options">Optional settings controlling parallelism, timeout, error handling, and progress reporting.</param>
    /// <param name="cancellationToken">A cancellation token to cancel the entire batch operation.</param>
    /// <returns>A <see cref="BatchResult{T}"/> containing lists of succeeded results and failed errors.</returns>
    public static Task<BatchResult<StorageResult>> CopyToScopeBatchAsync(
        this IFileCopier storage,
        IEnumerable<FileId> fileIds,
        string basket,
        Func<FileMetadata, UploadFileInput>? configure = null,
        BatchOptions? options = default,
        CancellationToken cancellationToken = default)
        => HybridFileStorageBatchCopier.CopyToScopeBatchAsync(
            storage,
            fileIds,
            basket,
            configure,
            options,
            cancellationToken);
}
