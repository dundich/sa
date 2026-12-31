namespace Sa.HybridFileStorage;

/// <summary>Optional hints for exact reads. Existing readers continue to work without provider support.</summary>
public static class FileDownloads
{
    /// <summary>Read the current file, or throw FileExpiredException for known expiry and FileNotFoundException on a miss.</summary>
    public static Task DownloadAsync(this IFileReader storage, FileId fileId, DownloadOptions options,
        Func<Stream, CancellationToken, Task> loadStream, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(storage);
        ArgumentNullException.ThrowIfNull(options);
        return storage is HybridFileStorage hybrid
            ? hybrid.DownloadRequiredAsync(fileId, options.Locator, loadStream, cancellationToken)
            : storage.DownloadAsync(fileId, loadStream, cancellationToken);
    }

    /// <summary>Return false on a miss or confirmed expiry. Consumer exceptions propagate.</summary>
    public static Task<bool> TryDownloadAsync(this IFileReader storage, FileId fileId, DownloadOptions options,
        Func<Stream, CancellationToken, Task> loadStream, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(storage);
        ArgumentNullException.ThrowIfNull(options);
        return storage is HybridFileStorage hybrid
            ? hybrid.DownloadWithLocatorAsync(fileId, options.Locator, loadStream, true, cancellationToken)
            : storage.TryDownloadAsync(fileId, loadStream, cancellationToken);
    }

    /// <summary>Download into a caller-owned stream using an optional location hint.</summary>
    public static Task DownloadToAsync(this IFileReader storage, FileId fileId, DownloadOptions options,
        Stream destination, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(destination);
        ArgumentNullException.ThrowIfNull(storage);
        ArgumentNullException.ThrowIfNull(options);
        return storage.DownloadToAsyncCore(fileId, options.Locator, destination, cancellationToken);
    }

    internal static Task DownloadToAsyncCore(this IFileReader storage, FileId id, FileLocator? locator, Stream destination, CancellationToken ct)
        => storage is HybridFileStorage hybrid
            ? hybrid.DownloadToAsync(id, locator, destination, ct)
            : storage.DownloadAsync(id, CopyTo(destination), ct);

    /// <summary>Copy to a caller-owned stream, returning false on a miss or confirmed expiry.</summary>
    public static Task<bool> TryDownloadToAsync(this IFileReader storage, FileId fileId, DownloadOptions options,
        Stream destination, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(destination);
        ArgumentNullException.ThrowIfNull(storage);
        ArgumentNullException.ThrowIfNull(options);
        return storage.TryDownloadToAsyncCore(fileId, options.Locator, destination, cancellationToken);
    }

    internal static Task<bool> TryDownloadToAsyncCore(this IFileReader storage, FileId id, FileLocator? locator, Stream destination, CancellationToken ct)
        => storage is HybridFileStorage hybrid
            ? hybrid.TryDownloadToAsync(id, locator, destination, ct)
            : storage.TryDownloadAsync(id, CopyTo(destination), ct);

    internal static Func<Stream, CancellationToken, Task> CopyTo(Stream destination)
        => (source, token) => source.CopyToAsync(destination, token);

    /// <summary>Read metadata, including retained metadata for expired content.</summary>
    public static Task<FileMetadata> GetInfoAsync(this IFileInfoProvider storage, FileId fileId,
        DownloadOptions options, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(storage);
        ArgumentNullException.ThrowIfNull(options);
        return storage is HybridFileStorage hybrid
            ? hybrid.GetRequiredInfoAsync(fileId, options.Locator, cancellationToken)
            : storage.GetInfoAsync(fileId, cancellationToken);
    }

    /// <summary>Read metadata, returning null when no metadata remains.</summary>
    public static Task<FileMetadata?> TryGetInfoAsync(this IFileInfoProvider storage, FileId fileId,
        DownloadOptions options, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(storage);
        ArgumentNullException.ThrowIfNull(options);
        return storage is HybridFileStorage hybrid
            ? hybrid.GetInfoWithLocatorAsync(fileId, options.Locator, cancellationToken)
            : storage.TryGetInfoAsync(fileId, cancellationToken);
    }
}

/// <summary>Read a relative path after ordinary basket resolution and access checks.</summary>
public static class BasketDownloads
{
    /// <summary>Download the current file into a caller-owned stream.</summary>
    public static Task DownloadAsync(this FileBasket basket, string path, Stream destination, DownloadOptions options,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(destination);
        ArgumentNullException.ThrowIfNull(options);
        return basket.File(path).DownloadCoreAsync(destination, options, cancellationToken);
    }

    /// <summary>Read the metadata of an unambiguous relative path.</summary>
    public static Task<FileMetadata> GetInfoAsync(this FileBasket basket, string path, DownloadOptions options,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        return basket.File(path).GetInfoCoreAsync(options.Locator, cancellationToken);
    }
}

/// <summary>Read the current version of a file reference with a location hint.</summary>
public static class FileReferenceDownloads
{
    /// <summary>Download the file into a caller-owned stream.</summary>
    public static Task DownloadAsync(this FileReference file, Stream destination, DownloadOptions options,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        return file.DownloadCoreAsync(destination, options, cancellationToken);
    }

    /// <summary>Read metadata after resolving the current path.</summary>
    public static Task<FileMetadata> GetInfoAsync(this FileReference file, DownloadOptions options,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        return file.GetInfoCoreAsync(options.Locator, cancellationToken);
    }
}
