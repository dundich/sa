namespace Sa.HybridFileStorage.Providers;

/// <summary>Optional fast lookup on an existing storage. Treat the locator as untrusted.
/// Verify the tenant, basket, current path, content key and availability in the same read.
/// A miss retries the ordinary lookup on this provider. Throw FileExpiredException for known expiry.</summary>
public interface IFileLocatorSource
{
    /// <summary>Return false before calling the consumer if the hint cannot be used. Await the consumer exactly once on success.</summary>
    Task<bool> TryDownloadAsync(FileId id, FileLocator locator, Func<Stream, CancellationToken, Task> consume, CancellationToken ct);

    /// <summary>Return null to fall back to ordinary metadata lookup.</summary>
    Task<FileMetadata?> TryGetMetadataAsync(FileId id, FileLocator locator, CancellationToken ct)
        => Task.FromResult<FileMetadata?>(null);
}
