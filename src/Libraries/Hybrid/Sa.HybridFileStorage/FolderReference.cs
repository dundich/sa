using Sa.HybridFileStorage.Domain;

namespace Sa.HybridFileStorage;

/// <summary>An immutable folder path. Creating a reference does not create a directory.</summary>
public readonly partial struct FolderReference : IEquatable<FolderReference>
{
    private readonly FileBasket _basket;
    private readonly PathSegments _path;

    internal FolderReference(FileBasket basket, PathSegments path)
    {
        _basket = basket;
        _path = path;
    }

    /// <inheritdoc/>
    public bool Equals(FolderReference other) => _basket == other._basket && _path.Matches(other._path);

    /// <inheritdoc/>
    public override bool Equals(object? obj) => obj is FolderReference other && Equals(other);

    /// <inheritdoc/>
    public override int GetHashCode() => HashCode.Combine(_basket, _path.PathHashCode());

    /// <summary>Compares values within the same storage scope.</summary>
    public static bool operator ==(FolderReference left, FolderReference right) => left.Equals(right);

    /// <summary>Tests for different values or storage scopes.</summary>
    public static bool operator !=(FolderReference left, FolderReference right) => !left.Equals(right);

    /// <summary>Basket and tenant of this folder.</summary>
    public FileBasket Basket => _path.IsDefault ? throw new InvalidOperationException("Uninitialized reference.") : _basket;

    /// <summary>Normalized relative path. The empty string is the tenant root.</summary>
    public string Path => _path.Materialize();

    /// <summary>Refers to a file relative to this folder.</summary>
    public FileReference File(string path) => Basket.ChildFile(_path, path);

    /// <summary>Refers to a nested folder.</summary>
    public FolderReference Folder(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        return Basket.ChildFolder(_path, path);
    }

    /// <summary>Lists all file IDs under this folder recursively.</summary>
    public IAsyncEnumerable<FileId> ListAsync(CancellationToken cancellationToken = default)
        => Basket.ListAsync(Path, cancellationToken);

    // Both overloads ship together with optional cancellation.
#pragma warning disable RS0026
    /// <summary>Copies the folder recursively, preserving relative paths.</summary>
    public Task<BatchResult<StorageResult>> CopyToAsync(FolderReference destination, CancellationToken cancellationToken = default)
        => Basket.CopyFolderAsync(Path, destination.Basket, destination.Path, cancellationToken);

    /// <summary>Copies the folder recursively, preserving relative paths.</summary>
    public Task<BatchResult<StorageResult>> CopyToAsync(FolderReference destination, BatchOptions options, CancellationToken cancellationToken = default)
        => Basket.CopyFolderAsync(Path, destination.Basket, destination.Path, options, cancellationToken);

    /// <summary>Moves the folder recursively, preserving relative paths.</summary>
    public Task<BatchResult<StorageResult>> MoveToAsync(FolderReference destination, CancellationToken cancellationToken = default)
        => Basket.MoveFolderAsync(Path, destination.Basket, destination.Path, cancellationToken);

    /// <summary>Moves the folder recursively, preserving relative paths.</summary>
    public Task<BatchResult<StorageResult>> MoveToAsync(FolderReference destination, BatchOptions options, CancellationToken cancellationToken = default)
        => Basket.MoveFolderAsync(Path, destination.Basket, destination.Path, options, cancellationToken);

#pragma warning restore RS0026
}
