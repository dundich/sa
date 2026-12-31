using Sa.HybridFileStorage.Domain;

namespace Sa.HybridFileStorage;

/// <summary>An immutable path in a basket. Operations resolve the current file each time.</summary>
public sealed partial class FileReference
{
    internal FileReference(FileBasket basket, string path)
    {
        Basket = basket;
        Path = path;
    }

    /// <summary>Basket and tenant of this file.</summary>
    public FileBasket Basket { get; }

    /// <summary>Normalized path relative to the tenant root.</summary>
    public string Path { get; }

    /// <summary>Logical address independent of this storage instance and provider.</summary>
    public FilePath Address => new(this);

    /// <summary>Resolves the current unique file ID for persistence or direct storage operations.</summary>
    public Task<FileId> ResolveAsync(CancellationToken cancellationToken = default)
        => Basket.ResolveAsync(Path, cancellationToken);

    /// <summary>Uploads the caller's stream from its current position.</summary>
    public Task<StorageResult> UploadAsync(Stream source, CancellationToken cancellationToken = default)
        => Basket.UploadAsync(Path, source, cancellationToken);

    /// <summary>Downloads into the caller's stream, leaving it open.</summary>
    public Task DownloadAsync(Stream destination, CancellationToken cancellationToken = default)
        => Basket.DownloadAsync(Path, destination, cancellationToken);

    /// <summary>Checks whether the file exists.</summary>
    public Task<bool> ExistsAsync(CancellationToken cancellationToken = default)
        => Basket.ExistsAsync(Path, cancellationToken);

    /// <summary>Reads metadata for the current file.</summary>
    public Task<FileMetadata> GetInfoAsync(CancellationToken cancellationToken = default)
        => Basket.GetInfoAsync(Path, cancellationToken);

    /// <summary>Deletes the current file.</summary>
    public Task DeleteAsync(CancellationToken cancellationToken = default)
        => Basket.DeleteAsync(Path, cancellationToken);

    // Both target types and their progress overloads ship together with optional cancellation.
#pragma warning disable RS0026
    /// <summary>Copies the file to another scope, preserving its relative path.</summary>
    public Task<StorageResult> CopyToAsync(FileBasket destination, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(destination);
        return Basket.CopyToAsync(Path, destination.File(Path), null, cancellationToken);
    }

    /// <summary>Copies the file to another scope, preserving its relative path.</summary>
    public Task<StorageResult> CopyToAsync(FileBasket destination, IProgress<int> progress, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(destination);
        return Basket.CopyToAsync(Path, destination.File(Path), progress, cancellationToken);
    }

    /// <summary>Copies the file to an explicit destination path.</summary>
    public Task<StorageResult> CopyToAsync(FileReference destination, CancellationToken cancellationToken = default)
        => Basket.CopyToAsync(Path, destination, null, cancellationToken);

    /// <summary>Copies the file to an explicit destination path.</summary>
    public Task<StorageResult> CopyToAsync(FileReference destination, IProgress<int> progress, CancellationToken cancellationToken = default)
        => Basket.CopyToAsync(Path, destination, progress, cancellationToken);

    /// <summary>Moves the file to another scope, preserving its relative path.</summary>
    public Task<FileMoveResult> MoveToAsync(FileBasket destination, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(destination);
        return Basket.MoveToAsync(Path, destination.File(Path), null, cancellationToken);
    }

    /// <summary>Moves the file to another scope, preserving its relative path.</summary>
    public Task<FileMoveResult> MoveToAsync(FileBasket destination, IProgress<int> progress, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(destination);
        return Basket.MoveToAsync(Path, destination.File(Path), progress, cancellationToken);
    }

    /// <summary>Moves the file to an explicit destination path.</summary>
    public Task<FileMoveResult> MoveToAsync(FileReference destination, CancellationToken cancellationToken = default)
        => Basket.MoveToAsync(Path, destination, null, cancellationToken);

    /// <summary>Moves the file to an explicit destination path.</summary>
    public Task<FileMoveResult> MoveToAsync(FileReference destination, IProgress<int> progress, CancellationToken cancellationToken = default)
        => Basket.MoveToAsync(Path, destination, progress, cancellationToken);

#pragma warning restore RS0026
}
