using Sa.HybridFileStorage.Domain;

namespace Sa.HybridFileStorage;

/// <summary>An immutable path in a basket. Operations resolve the current file each time.</summary>
public readonly partial struct FileReference : IEquatable<FileReference>
{
    private readonly HybridFileStorage _storage;
    private readonly PathOrigin _origin;
    private readonly PathSegments _path;

    internal FileReference(FileBasket basket, PathSegments path)
    {
        _storage = basket.Storage;
        _origin = new(basket.Name, basket.TenantId);
        _path = path;
    }

    internal FileReference(HybridFileStorage storage, FilePath address)
    {
        _storage = storage;
        _origin = address.Origin;
        _path = new PathSegments(address.PathSource, _origin.PathOffset);
    }

    /// <inheritdoc/>
    public bool Equals(FileReference other) =>
        _storage == other._storage && _origin.SameScope(other._origin) && _path.Matches(other._path);

    /// <inheritdoc/>
    public override bool Equals(object? obj) => obj is FileReference other && Equals(other);

    /// <inheritdoc/>
    public override int GetHashCode() => HashCode.Combine(_storage, _origin.ScopeHashCode(), _path.PathHashCode());

    /// <summary>Compares values within the same storage scope.</summary>
    public static bool operator ==(FileReference left, FileReference right) => left.Equals(right);

    /// <summary>Tests for different values or storage scopes.</summary>
    public static bool operator !=(FileReference left, FileReference right) => !left.Equals(right);

    /// <summary>Basket and tenant of this file.</summary>
    public FileBasket Basket => _path.IsDefault
        ? throw new InvalidOperationException("Uninitialized reference.")
        : new(_storage, _origin.Basket, _origin.TenantId);

    /// <summary>Normalized path relative to the tenant root.</summary>
    public string Path => _path.Materialize();

    /// <summary>Logical address independent of this storage instance and provider.</summary>
    public FilePath Address => new(_origin, _origin.Key is null ? Path : null);

    /// <summary>Formats basket/tenant/path directly without creating a separate relative path string.</summary>
    public string ToAddressString() => _origin.Key ?? FilePath.Format(Basket.Name, _origin.TenantId, _path);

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
        string path = Path;
        return Basket.CopyToAsync(path, destination.File(path), null, cancellationToken);
    }

    /// <summary>Copies the file to another scope, preserving its relative path.</summary>
    public Task<StorageResult> CopyToAsync(FileBasket destination, IProgress<int> progress, CancellationToken cancellationToken = default)
    {
        string path = Path;
        return Basket.CopyToAsync(path, destination.File(path), progress, cancellationToken);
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
        string path = Path;
        return Basket.MoveToAsync(path, destination.File(path), null, cancellationToken);
    }

    /// <summary>Moves the file to another scope, preserving its relative path.</summary>
    public Task<FileMoveResult> MoveToAsync(FileBasket destination, IProgress<int> progress, CancellationToken cancellationToken = default)
    {
        string path = Path;
        return Basket.MoveToAsync(path, destination.File(path), progress, cancellationToken);
    }

    /// <summary>Moves the file to an explicit destination path.</summary>
    public Task<FileMoveResult> MoveToAsync(FileReference destination, CancellationToken cancellationToken = default)
        => Basket.MoveToAsync(Path, destination, null, cancellationToken);

    /// <summary>Moves the file to an explicit destination path.</summary>
    public Task<FileMoveResult> MoveToAsync(FileReference destination, IProgress<int> progress, CancellationToken cancellationToken = default)
        => Basket.MoveToAsync(Path, destination, progress, cancellationToken);

#pragma warning restore RS0026
}
