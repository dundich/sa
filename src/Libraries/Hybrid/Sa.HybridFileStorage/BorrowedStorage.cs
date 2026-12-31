using Sa.HybridFileStorage.Domain;

namespace Sa.HybridFileStorage;

/// <summary>
/// DI tracks disposable factory results for each descriptor. The keyed descriptor owns the
/// provider, so its unkeyed alias must not expose disposal. Hybrid unwraps the alias at startup
/// to retain optional interfaces such as IFileBrowser.
/// </summary>
internal sealed class BorrowedStorage(IFileStorage provider) : IFileStorage
{
    internal IFileStorage Provider { get; } = provider;

    public FileIdFormat IdFormat => Provider.IdFormat;
    public StorageCapabilities Capabilities => Provider.Capabilities;
    public string Basket => Provider.Basket;
    public string StorageType => Provider.StorageType;
    public bool IsReadOnly => Provider.IsReadOnly;

    public bool CanProcess(string fileId) => Provider.CanProcess(fileId);

    public Task<StorageResult> UploadAsync(UploadFileInput metadata, Stream fileStream, CancellationToken cancellationToken)
        => Provider.UploadAsync(metadata, fileStream, cancellationToken);

    public Task<bool> DownloadAsync(string fileId, Func<Stream, CancellationToken, Task> loadStream, CancellationToken cancellationToken)
        => Provider.DownloadAsync(fileId, loadStream, cancellationToken);

    public Task<bool> DeleteAsync(string fileId, CancellationToken cancellationToken)
        => Provider.DeleteAsync(fileId, cancellationToken);

    public Task<FileMetadata?> GetMetadataAsync(string fileId, CancellationToken cancellationToken = default)
        => Provider.GetMetadataAsync(fileId, cancellationToken);

    public Task<bool> DownloadAsync(FilePath address, Func<Stream, CancellationToken, Task> consume, CancellationToken cancellationToken)
        => Provider.DownloadAsync(address, consume, cancellationToken);

    public Task<bool> DeleteAsync(FilePath address, CancellationToken cancellationToken)
        => Provider.DeleteAsync(address, cancellationToken);

    public Task<FileMetadata?> GetPathMetadataAsync(FilePath address, CancellationToken cancellationToken)
        => Provider.GetPathMetadataAsync(address, cancellationToken);
}
