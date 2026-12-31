using Sa.HybridFileStorage.Domain;

namespace Sa.HybridFileStorage;

/// <summary>An immutable folder path. Creating a reference does not create a directory.</summary>
public readonly partial struct FolderReference : IEquatable<FolderReference>
{
    private readonly FileBasket _basket;
    private readonly string _path;

    internal FolderReference(FileBasket basket, string path)
    {
        _basket = basket;
        _path = path;
    }

    /// <inheritdoc/>
    public bool Equals(FolderReference other) => _basket == other._basket && _path == other._path;

    /// <inheritdoc/>
    public override bool Equals(object? obj) => obj is FolderReference other && Equals(other);

    /// <inheritdoc/>
    public override int GetHashCode() => HashCode.Combine(_basket, _path);

    /// <summary>Compares values within the same storage scope.</summary>
    public static bool operator ==(FolderReference left, FolderReference right) => left.Equals(right);

    /// <summary>Tests for different values or storage scopes.</summary>
    public static bool operator !=(FolderReference left, FolderReference right) => !left.Equals(right);

    /// <summary>Basket and tenant of this folder.</summary>
    public FileBasket Basket => _path is null ? throw new InvalidOperationException("Uninitialized reference.") : _basket;

    /// <summary>Normalized relative path. The empty string is the tenant root.</summary>
    public string Path => _path ?? throw new InvalidOperationException("Uninitialized reference.");

    /// <summary>Refers to a file relative to this folder.</summary>
    public FileReference File(string path) => Basket.File(Child(path));

    /// <summary>Refers to a nested folder.</summary>
    public FolderReference Folder(string path) => Basket.Folder(Child(path));

    private string Child(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        if (path[0] is '/' or '\\') throw new ArgumentException("Expected a relative path.", nameof(path));
        return Path.Length == 0 ? path : string.Concat(Path, "/", path);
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
