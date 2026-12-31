namespace Sa.HybridFileStorage.Domain;

/// <summary>
/// Interface for working with file storage.
/// </summary>
public interface IFileStorage
{
    /// <summary>Exact key layout for access checks. Timestamped providers must override the default.</summary>
    FileIdFormat IdFormat => FileIdFormat.WithoutTimestamp;

    /// <summary>Effective operations. Custom providers may narrow the default set.</summary>
    StorageCapabilities Capabilities => StorageCapabilities.Read | StorageCapabilities.Metadata
        | (IsReadOnly ? StorageCapabilities.None : StorageCapabilities.Write | StorageCapabilities.Delete);

    /// <summary>
    /// BL - scope domain
    /// </summary>
    string Basket { get; }

    /// <summary>
    /// Gets the type of the storage.
    /// </summary>
    string StorageType { get; }

    /// <summary>
    /// Indicates whether the storage is read-only.
    /// </summary>
    bool IsReadOnly { get; }

    /// <summary>
    /// Checks if the storage can process the specified file ID.
    /// </summary>
    /// <param name="fileId">File ID.</param>
    /// <returns>True if the file ID is recognized; otherwise, false.</returns>
    bool CanProcess(string fileId);

    /// <summary>
    /// Uploads a file to the storage.
    /// </summary>
    /// <param name="metadata">File metadata.</param>
    /// <param name="fileStream">Stream of the file to upload.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The result of the file upload.</returns>
    Task<StorageResult> UploadAsync(
        UploadFileInput metadata,
        Stream fileStream,
        CancellationToken cancellationToken);

    /// <summary>
    /// Downloads a file from the storage by its ID.
    /// </summary>
    /// <param name="fileId">pg://share/1/1773210911/test.txt</param>
    /// <param name="loadStream">Receives the downloaded content; awaited before the call returns.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>True after delivery, false on a miss.</returns>
    /// <exception cref="FileExpiredException">Content expired and the provider retains its metadata.</exception>
    Task<bool> DownloadAsync(
        string fileId,
        Func<Stream, CancellationToken, Task> loadStream,
        CancellationToken cancellationToken);

    /// <summary>
    /// Deletes a file from the storage by its ID.
    /// </summary>
    /// <param name="fileId">File ID.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>True if the file was successfully deleted; otherwise, false.</returns>
    Task<bool> DeleteAsync(string fileId, CancellationToken cancellationToken);


    /// <summary>Reads a file's metadata.</summary>
    /// <param name="fileId">File ID.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The metadata, or <see langword="null"/> when the file does not exist.</returns>
    Task<FileMetadata?> GetMetadataAsync(
        string fileId,
        CancellationToken cancellationToken = default);

    /// <summary>Deliver a borrowed stream once, returning false on a miss.</summary>
    Task<bool> DownloadAsync(FilePath address, Func<Stream, CancellationToken, Task> consume, CancellationToken cancellationToken);

    /// <summary>Delete the current entry, returning false on a miss.</summary>
    Task<bool> DeleteAsync(FilePath address, CancellationToken cancellationToken);

    /// <summary>Read metadata without opening the content stream.</summary>
    Task<FileMetadata?> GetPathMetadataAsync(FilePath address, CancellationToken cancellationToken);
}
