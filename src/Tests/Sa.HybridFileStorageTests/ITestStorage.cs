using Sa.HybridFileStorage;
using Sa.HybridFileStorage.Domain;

namespace Sa.HybridFileStorageTests;

// Test doubles concerned only with raw IDs keep a single set of counters and fault injections.
internal interface ITestStorage : IFileStorage
{
    Task<bool> IFileStorage.DownloadAsync(FilePath address, Func<Stream, CancellationToken, Task> consume, CancellationToken cancellationToken)
        => DownloadAsync(FileId.FromPath(this, address).ToString(), consume, cancellationToken);

    Task<bool> IFileStorage.DeleteAsync(FilePath address, CancellationToken cancellationToken)
        => DeleteAsync(FileId.FromPath(this, address).ToString(), cancellationToken);

    Task<FileMetadata?> IFileStorage.GetPathMetadataAsync(FilePath address, CancellationToken cancellationToken)
        => GetMetadataAsync(FileId.FromPath(this, address).ToString(), cancellationToken);
}
