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

    internal FileBasket Scope(FilePath address) => _storage.Scope(address);

    /// <summary>Resolves the current unique file ID for persistence or direct storage operations.</summary>
    public Task<FileId> ResolveAsync(CancellationToken cancellationToken = default)
    {
        var address = Address;
        return Scope(address).ResolveAsync(address, cancellationToken).AsTask();
    }

    /// <summary>Uploads the caller's stream from its current position.</summary>
    public Task<StorageResult> UploadAsync(Stream source, CancellationToken cancellationToken = default)
    {
        var address = Address;
        return Scope(address).WriteAsync(new UploadFileInput { TenantId = address.TenantId, Address = address }, source, cancellationToken);
    }

    /// <summary>Downloads into the caller's stream, leaving it open.</summary>
    public Task DownloadAsync(Stream destination, CancellationToken cancellationToken = default)
        => DownloadCoreAsync(destination, null, cancellationToken);

    internal Task DownloadCoreAsync(Stream destination, DownloadOptions? options, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(destination);
        var address = Address;
        return Scope(address).DownloadCoreAsync(address, destination, options, ct);
    }

    /// <summary>Checks whether the file exists.</summary>
    public Task<bool> ExistsAsync(CancellationToken cancellationToken = default)
    {
        var address = Address;
        return Scope(address).ExistsCoreAsync(address, cancellationToken);
    }

    /// <summary>Reads metadata for the current file.</summary>
    public Task<FileMetadata> GetInfoAsync(CancellationToken cancellationToken = default)
        => GetInfoCoreAsync(null, cancellationToken);

    internal Task<FileMetadata> GetInfoCoreAsync(FileLocator? locator, CancellationToken ct)
    {
        var address = Address;
        return Scope(address).GetInfoCoreAsync(address, locator, ct);
    }

    /// <summary>Deletes the current file.</summary>
    public Task DeleteAsync(CancellationToken cancellationToken = default)
    {
        var address = Address;
        return Scope(address).DeleteCoreAsync(address, cancellationToken);
    }

    // Both target types and their progress overloads ship together with optional cancellation.
#pragma warning disable RS0026
    /// <summary>Copies the file to another scope, preserving its relative path.</summary>
    public Task<StorageResult> CopyToAsync(FileBasket destination, CancellationToken cancellationToken = default)
    {
        var address = Address;
        return Scope(address).CopyToAsync(address, destination.File(address.Path), null, cancellationToken);
    }

    /// <summary>Copies the file to another scope, preserving its relative path.</summary>
    public Task<StorageResult> CopyToAsync(FileBasket destination, IProgress<int> progress, CancellationToken cancellationToken = default)
    {
        var address = Address;
        return Scope(address).CopyToAsync(address, destination.File(address.Path), progress, cancellationToken);
    }

    /// <summary>Copies the file to an explicit destination path.</summary>
    public Task<StorageResult> CopyToAsync(FileReference destination, CancellationToken cancellationToken = default)
    {
        var address = Address;
        return Scope(address).CopyToAsync(address, destination, null, cancellationToken);
    }

    /// <summary>Copies the file to an explicit destination path.</summary>
    public Task<StorageResult> CopyToAsync(FileReference destination, IProgress<int> progress, CancellationToken cancellationToken = default)
    {
        var address = Address;
        return Scope(address).CopyToAsync(address, destination, progress, cancellationToken);
    }

    /// <summary>Moves the file to another scope, preserving its relative path.</summary>
    public Task<FileMoveResult> MoveToAsync(FileBasket destination, CancellationToken cancellationToken = default)
    {
        var address = Address;
        return Scope(address).MoveToAsync(address, destination.File(address.Path), null, cancellationToken);
    }

    /// <summary>Moves the file to another scope, preserving its relative path.</summary>
    public Task<FileMoveResult> MoveToAsync(FileBasket destination, IProgress<int> progress, CancellationToken cancellationToken = default)
    {
        var address = Address;
        return Scope(address).MoveToAsync(address, destination.File(address.Path), progress, cancellationToken);
    }

    /// <summary>Moves the file to an explicit destination path.</summary>
    public Task<FileMoveResult> MoveToAsync(FileReference destination, CancellationToken cancellationToken = default)
    {
        var address = Address;
        return Scope(address).MoveToAsync(address, destination, null, cancellationToken);
    }

    /// <summary>Moves the file to an explicit destination path.</summary>
    public Task<FileMoveResult> MoveToAsync(FileReference destination, IProgress<int> progress, CancellationToken cancellationToken = default)
    {
        var address = Address;
        return Scope(address).MoveToAsync(address, destination, progress, cancellationToken);
    }

#pragma warning restore RS0026
}
