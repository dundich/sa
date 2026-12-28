using Sa.HybridFileStorage.Domain;

namespace Sa.HybridFileStorage;

/// <summary>Logical file operations. Store the exact key with FileId.ToString and restore it with FileId.Parse.</summary>
public interface IHybridFileStorage : IFileReader, IFileWriter, IFileInfoProvider, IFileCopier
{
    /// <summary>Raw providers in registration order. Throws UnauthorizedAccessException on a tenant-restricted facade.</summary>
    IEnumerable<IFileStorage> Storages { get; }
}

/// <summary>Streaming reads. The stream is borrowed only for the duration of the callback.</summary>
public interface IFileReader
{
    /// <summary>Calls the consumer once. Throws FileExpiredException for confirmed expiry or FileNotFoundException on a miss.</summary>
    Task DownloadAsync(FileId fileId, Func<Stream, CancellationToken, Task> loadStream, CancellationToken cancellationToken = default);

    /// <summary>Returns false on a miss or confirmed expiry. Consumer failures propagate without replay.</summary>
    Task<bool> TryDownloadAsync(FileId fileId, Func<Stream, CancellationToken, Task> loadStream, CancellationToken cancellationToken = default);
}

/// <summary>Writes and deletions through the configured chain.</summary>
public interface IFileWriter
{
    /// <summary>Scopes uploads to a basket.</summary>
    FileBasket GetBasket(string basket);

    /// <summary>Uploads from the current position. The caller retains stream ownership.</summary>
    Task<StorageResult> UploadAsync(string basket, UploadFileInput input, Stream fileStream, CancellationToken cancellationToken = default);

    /// <summary>Opens and disposes a fresh stream per attempted provider.</summary>
    Task<StorageResult> UploadFromFactoryAsync(string basket, UploadFileInput input,
        Func<CancellationToken, ValueTask<Stream>> openStream, CancellationToken cancellationToken = default);

    /// <summary>Deletes an existing file or throws FileNotFoundException.</summary>
    Task DeleteAsync(FileId fileId, CancellationToken cancellationToken = default);

    /// <summary>Returns false if the file is absent. Provider failures propagate.</summary>
    Task<bool> TryDeleteAsync(FileId fileId, CancellationToken cancellationToken = default);
}

/// <summary>Metadata lookups without downloading content.</summary>
public interface IFileInfoProvider
{
    /// <summary>Returns metadata or throws FileNotFoundException.</summary>
    Task<FileMetadata> GetInfoAsync(FileId fileId, CancellationToken cancellationToken = default);

    /// <summary>Returns null on a miss.</summary>
    Task<FileMetadata?> TryGetInfoAsync(FileId fileId, CancellationToken cancellationToken = default);

    /// <summary>Reports presence at lookup time.</summary>
    Task<bool> ExistsAsync(FileId fileId, CancellationToken cancellationToken = default);
}

/// <summary>Copies and moves between logical baskets.</summary>
public interface IFileCopier
{
    /// <summary>Copies while preserving tenant and name.</summary>
    Task<StorageResult> CopyAsync(FileId fileId, string basket, CancellationToken cancellationToken = default);

    /// <summary>Copies with an optional metadata transformation.</summary>
    Task<StorageResult> CopyToBasketAsync(FileId fileId, string basket, Func<FileMetadata, UploadFileInput>? configure = null, CancellationToken ct = default);

    /// <summary>Copies then deletes. Exclude concurrent writes. A deletion exception carries the copy in Data["Destination"].</summary>
    Task<FileMoveResult> MoveAsync(FileId fileId, string basket, CancellationToken cancellationToken = default);
}
