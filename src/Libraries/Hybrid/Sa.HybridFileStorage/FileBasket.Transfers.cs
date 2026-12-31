using Sa.HybridFileStorage.Domain;

namespace Sa.HybridFileStorage;

// New overloads ship together. Keep the trailing cancellation token optional for each call shape.
#pragma warning disable RS0026

public sealed partial class FileBasket
{
    /// <summary>Lists all files under a folder recursively. An empty folder selects the tenant root.</summary>
    public IAsyncEnumerable<FileId> ListAsync(string folder = "", CancellationToken cancellationToken = default)
        => KeysAsync(Prefix(folder), cancellationToken);

    private bool InScope(IFileStorage provider, FileId id)
        => id.Basket == _basket && id.TenantId == _tenantId && provider.CanProcess(id.ToString());

    private IEnumerable<(IFileStorage Provider, IFileBrowser Browser)> Browsers(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var providers = _storage.Providers(_basket, _tenantId);
        if (providers.Count == 0) throw new HybridFileStorageNoAvailableException();
        foreach (var provider in providers)
        {
            if (provider is not IFileBrowser browser || !provider.Capabilities.HasFlag(StorageCapabilities.List))
                throw new NotSupportedException($"Provider '{provider.StorageType}' cannot list files.");
            yield return (provider, browser);
        }
    }

    private static readonly char[] InvalidChars = Path.GetInvalidFileNameChars();

    internal static string Normalize(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        string normalized = path.Replace('\\', '/');
        if (!IsValidPath(normalized))
        {
            throw new ArgumentException("Expected a relative file path without empty or dot segments.", nameof(path));
        }
        return normalized;
    }

    internal static bool IsValidPath(ReadOnlySpan<char> path)
    {
        foreach (var range in path.Split('/'))
        {
            var part = path[range];
            if (part.IsEmpty || part[^1] == '.' || char.IsWhiteSpace(part[0]) || char.IsWhiteSpace(part[^1])
                || part.Contains(':') || part.IndexOfAny(InvalidChars) >= 0)
            {
                return false;
            }
        }
        return true;
    }

    private static string Prefix(string folder) => folder is "" ? "" : NormalizeFolder(folder) + "/";

    private static string NormalizeFolder(string folder)
    {
        ArgumentNullException.ThrowIfNull(folder);
        return folder.Length == 0 ? "" : Normalize(folder.TrimEnd('/', '\\'));
    }

    private bool SharesScope(FileBasket target)
    {
        if (_storage != target._storage)
            throw new ArgumentException("Use baskets from the same storage.", nameof(target));
        return _tenantId == target._tenantId && _basket.Equals(target._basket, StringComparison.OrdinalIgnoreCase);
    }

    private void CheckTransfer(FileBasket target, string path, string destination, bool move)
    {
        if (_storage.Access is not { } access) return;
        string operation = move ? "move" : "copy";
        var rights = move ? StoragePermissions.Read | StoragePermissions.Delete : StoragePermissions.Read;
        access.Demand(_tenantId, rights, operation, _basket, path);
        access.Demand(target._tenantId, StoragePermissions.Write, operation, target._basket, destination);
    }

    private Task<FileId> ResolveSourceAsync(string path, FileReference destination, bool move, CancellationToken ct)
    {
        CheckDestination(path, destination, move);
        return ResolveAsync(path, ct);
    }

    private void CheckDestination(string path, FileReference destination, bool move)
    {
        ArgumentNullException.ThrowIfNull(destination);
        if (SharesScope(destination.Basket) && path.Equals(destination.Path, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Source and destination must be different.");
        CheckTransfer(destination.Basket, path, destination.Path, move);
    }

    private UploadFileInput Target(string path, FileMetadata metadata)
        => new() { TenantId = _tenantId, FileName = path, ContentType = metadata.ContentType };

    /// <summary>Copies a file to a new relative path.</summary>
    public Task<StorageResult> CopyAsync(string source, string destination, CancellationToken cancellationToken = default)
        => CopyAsync(source, destination, null, cancellationToken);

    /// <summary>Copies a file with byte progress, reporting 100 after the upload commits.</summary>
    public Task<StorageResult> CopyAsync(string source, string destination, IProgress<int>? progress,
        CancellationToken cancellationToken = default)
        => CopyToAsync(Normalize(source), File(destination), progress, cancellationToken);

    internal async Task<StorageResult> CopyToAsync(string path, FileReference destination, IProgress<int>? progress, CancellationToken ct)
    {
        if (progress == null && _storage.Direct)
        {
            var result = await TransferAsync(path, destination, new TransferOptions(), false, ct).ConfigureAwait(false);
            return result.Destination ?? throw new IOException("Copy returned no destination.");
        }
        var id = await ResolveSourceAsync(path, destination, false, ct).ConfigureAwait(false);
        var target = destination.Basket;
        return await FileTransfers.CopyCoreAsync(_storage.Nested, id, target._basket,
            m => target.Target(destination.Path, m), progress, ct).ConfigureAwait(false);
    }

    /// <summary>Moves a file to a new relative path.</summary>
    public Task<FileMoveResult> MoveAsync(string source, string destination, CancellationToken cancellationToken = default)
        => MoveAsync(source, destination, null, cancellationToken);

    /// <summary>Moves a file with byte progress, reporting 100 after source deletion.</summary>
    public Task<FileMoveResult> MoveAsync(string source, string destination, IProgress<int>? progress,
        CancellationToken cancellationToken = default)
        => MoveToAsync(Normalize(source), File(destination), progress, cancellationToken);

    internal async Task<FileMoveResult> MoveToAsync(string path, FileReference destination, IProgress<int>? progress, CancellationToken ct)
    {
        if (progress == null && _storage.Direct)
        {
            var result = await TransferAsync(path, destination, new TransferOptions(), true, ct).ConfigureAwait(false);
            return new(result.Destination ?? throw new IOException("Move returned no destination."), result.SourceDeleted);
        }
        var id = await ResolveSourceAsync(path, destination, true, ct).ConfigureAwait(false);
        var target = destination.Basket;
        return await FileOperations.MoveAsync(_storage.Nested, id, target._basket,
            m => target.Target(destination.Path, m), progress, ct).ConfigureAwait(false);
    }

    /// <summary>Copies a folder recursively, preserving relative paths.</summary>
    public Task<BatchResult<StorageResult>> CopyFolderAsync(string source, string destination,
        CancellationToken cancellationToken = default)
        => TransferFolderAsync(source, this, destination, null, move: false, cancellationToken);

    /// <summary>Copies a folder recursively, preserving relative paths.</summary>
    public Task<BatchResult<StorageResult>> CopyFolderAsync(string source, string destination,
        BatchOptions options, CancellationToken cancellationToken = default)
        => TransferFolderAsync(source, this, destination, options, move: false, cancellationToken);

    /// <summary>Copies a folder recursively, preserving relative paths.</summary>
    public Task<BatchResult<StorageResult>> CopyFolderAsync(string source, FileBasket target, string destination,
        CancellationToken cancellationToken = default)
        => TransferFolderAsync(source, target, destination, null, move: false, cancellationToken);

    /// <summary>Copies a folder recursively, preserving relative paths.</summary>
    public Task<BatchResult<StorageResult>> CopyFolderAsync(string source, FileBasket target, string destination,
        BatchOptions options, CancellationToken cancellationToken = default)
        => TransferFolderAsync(source, target, destination, options, move: false, cancellationToken);

    /// <summary>Moves a folder recursively, preserving relative paths.</summary>
    public Task<BatchResult<StorageResult>> MoveFolderAsync(string source, string destination,
        CancellationToken cancellationToken = default)
        => TransferFolderAsync(source, this, destination, null, move: true, cancellationToken);

    /// <summary>Moves a folder recursively, preserving relative paths.</summary>
    public Task<BatchResult<StorageResult>> MoveFolderAsync(string source, string destination,
        BatchOptions options, CancellationToken cancellationToken = default)
        => TransferFolderAsync(source, this, destination, options, move: true, cancellationToken);

    /// <summary>Moves a folder recursively, preserving relative paths.</summary>
    public Task<BatchResult<StorageResult>> MoveFolderAsync(string source, FileBasket target, string destination,
        CancellationToken cancellationToken = default)
        => TransferFolderAsync(source, target, destination, null, move: true, cancellationToken);

    /// <summary>Moves a folder recursively, preserving relative paths.</summary>
    public Task<BatchResult<StorageResult>> MoveFolderAsync(string source, FileBasket target, string destination,
        BatchOptions options, CancellationToken cancellationToken = default)
        => TransferFolderAsync(source, target, destination, options, move: true, cancellationToken);

    private Task<BatchResult<StorageResult>> TransferFolderAsync(string source, FileBasket target, string destination,
        BatchOptions? options, bool move, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(target);
        options?.Validate();
        string from = Prefix(source);
        string to = Prefix(destination);
        CheckFolders(target, from, to, move);
        return TransferCoreAsync(from, target, to, options, move, ct);
    }

    private void CheckFolders(FileBasket target, string from, string to, bool move)
    {
        if (SharesScope(target)
            && (from.StartsWith(to, StringComparison.OrdinalIgnoreCase) || to.StartsWith(from, StringComparison.OrdinalIgnoreCase)))
        {
            throw new InvalidOperationException("Source and destination folders overlap.");
        }
        CheckTransfer(target, from, to, move);
    }

    private async Task<BatchResult<StorageResult>> TransferCoreAsync(string from, FileBasket target, string to,
        BatchOptions? options, bool move, CancellationToken ct)
    {
        var files = await KeysAsync(from, ct).ToListAsync(ct).ConfigureAwait(false);
        FileTransfers.EnsureUnique(files);
        Task<StorageResult> Transfer(FileId id, CancellationToken token)
        {
            string path = to + Normalize(id.FileName[from.Length..]);
            UploadFileInput Configure(FileMetadata metadata) => target.Target(path, metadata);
            return move
                ? FileTransfers.RequireDeletionAsync(FileOperations.MoveAsync(_storage, id, target._basket, Configure, null, token))
                : _storage.CopyToBasketAsync(id, target._basket, Configure, token);
        }
        return await HybridFileStorageBatchCopier.RunAsync(_storage.Access, files, Transfer, options, ct).ConfigureAwait(false);
    }
}
#pragma warning restore RS0026
