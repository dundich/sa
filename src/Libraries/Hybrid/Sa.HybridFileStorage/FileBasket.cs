using Sa.HybridFileStorage.Domain;
using Sa.HybridFileStorage.Providers;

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

    /// <summary>Uploads from the current position. The caller owns the stream.</summary>
    public Task<StorageResult> UploadAsync(string fileName, Stream source, CancellationToken cancellationToken = default)
        => Storage.UploadAsync(_basket, new UploadFileInput { FileName = Normalize(fileName), TenantId = _tenantId }, source, cancellationToken);

    /// <summary>Downloads into the caller's stream, leaving it open.</summary>
    public Task DownloadAsync(string path, Stream destination, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(destination);
        return DownloadCoreAsync(Normalize(path), destination, null, cancellationToken);
    }

    internal async Task DownloadCoreAsync(string path, Stream destination, DownloadOptions? options, CancellationToken ct)
    {
        var id = await ResolveAsync(path, ct).ConfigureAwait(false);
        await Storage.Nested.DownloadRequiredAsync(id, options?.Locator, (source, token) => source.CopyToAsync(destination, token), ct).ConfigureAwait(false);
    }

    /// <summary>Returns false for missing files and confirmed expiry. Ambiguous paths and provider errors propagate.</summary>
    public async Task<bool> ExistsAsync(string path, CancellationToken cancellationToken = default)
    {
        var candidate = await ResolveCandidateAsync(Normalize(path), StoragePermissions.Read, cancellationToken).ConfigureAwait(false);
        return candidate is { } file && file.Metadata?.IsExpired != true;
    }

    /// <summary>Gets metadata for one unambiguous file.</summary>
    public Task<FileMetadata> GetInfoAsync(string path, CancellationToken cancellationToken = default)
        => GetInfoCoreAsync(path, null, cancellationToken);

    internal async Task<FileMetadata> GetInfoCoreAsync(string path, FileLocator? locator, CancellationToken cancellationToken)
    {
        var resolved = await ResolveWithInfoAsync(Normalize(path), cancellationToken).ConfigureAwait(false);
        return resolved.Metadata ?? await Storage.Nested.GetRequiredInfoAsync(resolved.Id, locator, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Deletes one unambiguous file. A missing path throws FileNotFoundException.</summary>
    public async Task DeleteAsync(string path, CancellationToken cancellationToken = default)
    {
        var id = await TryResolveAsync(Normalize(path), StoragePermissions.Delete, cancellationToken).ConfigureAwait(false)
            ?? throw new FileNotFoundException("File not found.", path);
        await Storage.Nested.DeleteAsync(id, cancellationToken).ConfigureAwait(false);
    }

    internal async Task<FileId> ResolveAsync(string path, CancellationToken ct)
        => await TryResolveAsync(path, StoragePermissions.Read, ct).ConfigureAwait(false) ?? throw new FileNotFoundException("File not found.", path);

    private async Task<FileId?> TryResolveAsync(string path, StoragePermissions permission, CancellationToken ct)
        => (await ResolveCandidateAsync(path, permission, ct).ConfigureAwait(false))?.Id;

    private async Task<StorageCandidate> ResolveWithInfoAsync(string path, CancellationToken ct)
        => await ResolveCandidateAsync(path, StoragePermissions.Read, ct).ConfigureAwait(false)
            ?? throw new FileNotFoundException("File not found.", path);

    private Task<StorageCandidate?> ResolveCandidateAsync(string path, StoragePermissions permission, CancellationToken ct)
        => Storage.Access is { } access
            ? ResolveWithAccessAsync(access, path, permission, ct)
            : TryResolveCoreAsync(path, permission, ct);

    private Task<StorageCandidate?> ResolveWithAccessAsync(AccessSession access, string path, StoragePermissions permission, CancellationToken ct)
    {
        var scope = this;
        return access.RunAsync(Storage.Action("resolve"), _tenantId, permission, _basket, path,
            token => scope.TryResolveCoreAsync(path, permission, token), ct);
    }

    private async Task<StorageCandidate?> TryResolveCoreAsync(string path, StoragePermissions permission, CancellationToken ct)
    {
        StorageCandidate? match = null;
        foreach (var (provider, browser) in Browsers(ct))
        {
            var candidate = browser is IResolveCandidate resolver && permission == StoragePermissions.Read
                ? await resolver.ResolveAsync(_tenantId, path, ct).ConfigureAwait(false)
                : null;
            var id = browser is IResolveCandidate && permission == StoragePermissions.Read ? candidate?.Id
                : await browser.TryResolveAsync(_tenantId, path, ct).ConfigureAwait(false);
            var metadata = candidate?.Metadata;
            ct.ThrowIfCancellationRequested();
            if (id is null) continue;
            if (!InScope(provider, id) || id.FileName != path)
                throw new InvalidDataException("Provider returned a key outside the requested path.");
            if (permission == StoragePermissions.Read && Storage.Access?.FileLimit(id) is { } limit
                && provider.Capabilities.HasFlag(StorageCapabilities.Metadata))
            {
                metadata ??= await provider.GetMetadataAsync(id.ToString(), ct).ConfigureAwait(false);
                if (metadata?.Length > limit) continue;
            }
            if (match is not null)
                throw new InvalidOperationException($"Multiple files match '{path}'. Select an explicit FileId.");
            match = new(id, metadata);
        }
        return match;
    }
}
