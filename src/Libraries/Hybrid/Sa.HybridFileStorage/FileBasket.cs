using Sa.HybridFileStorage.Domain;

namespace Sa.HybridFileStorage;

/// <summary>Immutable basket and tenant scope. Tenant selection follows the configured storage policy.</summary>
public readonly partial struct FileBasket : IEquatable<FileBasket>
{
    private readonly HybridFileStorage _storage;
    internal HybridFileStorage Storage => _storage ?? throw new InvalidOperationException("Uninitialized file basket.");
    private readonly string _basket;
    private readonly int _tenantId;

    internal FileBasket(HybridFileStorage storage, string basket, int tenantId)
    {
        _storage = storage;
        _basket = basket;
        _tenantId = tenantId;
    }

    /// <inheritdoc/>
    public bool Equals(FileBasket other) => _storage == other._storage && _tenantId == other._tenantId && _basket == other._basket;

    /// <inheritdoc/>
    public override bool Equals(object? obj) => obj is FileBasket other && Equals(other);

    /// <inheritdoc/>
    public override int GetHashCode() => HashCode.Combine(_storage, _basket, _tenantId);

    /// <summary>Compares values within the same storage scope.</summary>
    public static bool operator ==(FileBasket left, FileBasket right) => left.Equals(right);

    /// <summary>Tests for different values or storage scopes.</summary>
    public static bool operator !=(FileBasket left, FileBasket right) => !left.Equals(right);

    /// <summary>The logical basket name.</summary>
    public string Name => _basket ?? throw new InvalidOperationException("Uninitialized file basket.");

    /// <summary>The tenant used for all relative paths in this scope.</summary>
    public int TenantId => _tenantId;

    /// <summary>Creates a file reference without contacting a provider.</summary>
    public FileReference File(string path)
    {
        Storage.Access?.EnsureActive();
        return new(this, new PathSegments(Normalize(path)));
    }

    internal FileReference ChildFile(in PathSegments parent, string path)
    {
        Storage.Access?.EnsureActive();
        return new(this, parent.Append(Normalize(path)));
    }

    /// <summary>Creates a folder reference. The empty path selects the tenant root.</summary>
    public FolderReference Folder(string path = "")
    {
        Storage.Access?.EnsureActive();
        return new(this, new PathSegments(NormalizeFolder(path)));
    }

    internal FolderReference ChildFolder(in PathSegments parent, string path)
    {
        Storage.Access?.EnsureActive();
        return new(this, parent.Append(NormalizeFolder(path)));
    }

    /// <summary>Returns a new scope for this tenant.</summary>
    public FileBasket ForTenant(int tenantId)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(tenantId);
        Storage.CheckTenant(tenantId);
        return new(Storage, _basket, tenantId);
    }

    private FilePath Address(string path) => new(new PathOrigin(Name, _tenantId), path);

    /// <summary>Uploads from the current position. The caller owns the stream.</summary>
    public Task<StorageResult> UploadAsync(string fileName, Stream source, CancellationToken cancellationToken = default)
        => File(fileName).UploadAsync(source, cancellationToken);

    /// <summary>Downloads into the caller's stream, leaving it open.</summary>
    public Task DownloadAsync(string path, Stream destination, CancellationToken cancellationToken = default)
        => File(path).DownloadAsync(destination, cancellationToken);

    internal async Task DownloadCoreAsync(FilePath address, Stream destination, DownloadOptions? options, CancellationToken ct)
    {
        var id = await ResolveAsync(address, ct).ConfigureAwait(false);
        await Storage.Nested.DownloadRequiredAsync(id, options?.Locator, (source, token) => source.CopyToAsync(destination, token), ct).ConfigureAwait(false);
    }

    /// <summary>Returns false for missing files and confirmed expiry. Ambiguous paths and provider errors propagate.</summary>
    public Task<bool> ExistsAsync(string path, CancellationToken cancellationToken = default)
        => File(path).ExistsAsync(cancellationToken);

    internal async Task<bool> ExistsCoreAsync(FilePath address, CancellationToken ct)
    {
        var candidate = await ResolveCandidateAsync(address, StoragePermissions.Read, ct).ConfigureAwait(false);
        return candidate is { } file && file.Metadata?.IsExpired != true;
    }

    /// <summary>Gets metadata for one unambiguous file.</summary>
    public Task<FileMetadata> GetInfoAsync(string path, CancellationToken cancellationToken = default)
        => File(path).GetInfoAsync(cancellationToken);

    internal async Task<FileMetadata> GetInfoCoreAsync(FilePath address, FileLocator? locator, CancellationToken ct)
    {
        var resolved = await ResolveWithInfoAsync(address, ct).ConfigureAwait(false);
        return resolved.Metadata ?? await Storage.Nested.GetRequiredInfoAsync(resolved.Id, locator, ct).ConfigureAwait(false);
    }

    /// <summary>Deletes one unambiguous file. A missing path throws FileNotFoundException.</summary>
    public Task DeleteAsync(string path, CancellationToken cancellationToken = default)
        => File(path).DeleteAsync(cancellationToken);

    internal async Task DeleteCoreAsync(FilePath address, CancellationToken ct)
    {
        var id = await TryResolveAsync(address, StoragePermissions.Delete, ct).ConfigureAwait(false)
            ?? throw new FileNotFoundException("File not found.", address.Path);
        await Storage.Nested.DeleteAsync(id, ct).ConfigureAwait(false);
    }

    internal async Task<FileId> ResolveAsync(FilePath address, CancellationToken ct)
        => await TryResolveAsync(address, StoragePermissions.Read, ct).ConfigureAwait(false) ?? throw new FileNotFoundException("File not found.", address.Path);

    private async ValueTask<FileId?> TryResolveAsync(FilePath address, StoragePermissions permission, CancellationToken ct)
        => (await ResolveCandidateAsync(address, permission, ct).ConfigureAwait(false))?.Id;

    private async Task<StorageCandidate> ResolveWithInfoAsync(FilePath address, CancellationToken ct)
        => await ResolveCandidateAsync(address, StoragePermissions.Read, ct).ConfigureAwait(false)
            ?? throw new FileNotFoundException("File not found.", address.Path);

    private ValueTask<StorageCandidate?> ResolveCandidateAsync(FilePath address, StoragePermissions permission, CancellationToken ct)
        => Storage.Access is { } access
            ? new(ResolveWithAccessAsync(access, address, permission, ct))
            : TryResolveCoreAsync(address, permission, ct);

    private Task<StorageCandidate?> ResolveWithAccessAsync(AccessSession access, FilePath address, StoragePermissions permission, CancellationToken ct)
    {
        var scope = this;
        return access.RunAsync(Storage.Action("resolve"), _tenantId, permission, _basket, address.Path,
            token => scope.TryResolveCoreAsync(address, permission, token).AsTask(), ct);
    }

    private async ValueTask<StorageCandidate?> TryResolveCoreAsync(FilePath address, StoragePermissions permission, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var providers = Storage.Providers(_basket, _tenantId);
        if (providers.Count == 0) throw new HybridFileStorageNoAvailableException();
        StorageCandidate? match = null;
        for (int i = 0; i < providers.Count; i++)
        {
            var provider = providers[i];
            var browser = Browser(provider);
            var candidate = await browser.ResolveAsync(address, permission == StoragePermissions.Delete, ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            if (candidate is not { } found) continue;
            var id = found.Id;
            if (!Matches(provider, id, address))
                throw new InvalidDataException("Provider returned a key outside the requested path.");
            var metadata = found.Metadata;
            if (permission == StoragePermissions.Read && Storage.Access?.FileLimit(id) is { } limit
                && (provider.Capabilities & StorageCapabilities.Metadata) != 0)
            {
                metadata ??= await HybridFileStorage.MetadataAsync(provider, id, ct).ConfigureAwait(false);
                if (metadata?.Length > limit) continue;
            }
            if (match is not null)
                throw new InvalidOperationException($"Multiple files match '{address.Path}'. Select an explicit FileId.");
            match = new(id, metadata);
        }
        return match;
    }

    private bool Matches(IFileStorage provider, FileId id, FilePath address)
        => id.Address is { } bound
            ? bound == address && provider.StorageType == id.StorageType
            : InScope(provider, id) && address.PathSpan.SequenceEqual(id.FileName);

    private static IFileBrowser Browser(IFileStorage provider)
        => provider is IFileBrowser browser && (provider.Capabilities & StorageCapabilities.List) != 0
            ? browser : throw new NotSupportedException($"Provider '{provider.StorageType}' cannot list files.");
}
