using Sa.HybridFileStorage.Domain;

namespace Sa.HybridFileStorage;

// New overloads ship together. Keep the trailing cancellation token optional for each call shape.
#pragma warning disable RS0026

public sealed partial class FileBasket
{
    /// <summary>Lists all files under a folder recursively. An empty folder selects the tenant root.</summary>
    public Task<IReadOnlyList<FileId>> ListAsync(string folder = "", CancellationToken cancellationToken = default)
        => FindAsync(Prefix(folder), cancellationToken);

    private async Task<IReadOnlyList<FileId>> FindAsync(string prefix, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var providers = _storage.Providers(_basket);
        if (providers.Count == 0) throw new HybridFileStorageNoAvailableException();
        List<FileId> files = [];
        foreach (var provider in providers)
        {
            if (provider is not IFileBrowser browser || !provider.Capabilities.HasFlag(StorageCapabilities.List))
                throw new NotSupportedException($"Provider '{provider.StorageType}' cannot list files.");
            foreach (var id in await browser.ListAsync(_tenantId, prefix, ct).ConfigureAwait(false))
            {
                ct.ThrowIfCancellationRequested();
                if (id.Basket != _basket || id.TenantId != _tenantId || !provider.CanProcess(id.ToString())
                    || !id.FileName.StartsWith(prefix, StringComparison.Ordinal))
                {
                    throw new InvalidDataException("Provider returned a key outside the requested scope.");
                }
                files.Add(id);
            }
        }
        return files;
    }

    private static readonly char[] InvalidChars = Path.GetInvalidFileNameChars();

    internal static string Normalize(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        string normalized = path.Replace('\\', '/');
        if (normalized.Split('/').Any(static part => part is "" or "." or ".." || part.EndsWith('.')
            || part.Trim() != part || part.Contains(':') || part.IndexOfAny(InvalidChars) >= 0))
        {
            throw new ArgumentException("Expected a relative file path without empty or dot segments.", nameof(path));
        }
        return normalized;
    }

    private static string Prefix(string folder)
    {
        ArgumentNullException.ThrowIfNull(folder);
        return folder.Length == 0 ? "" : Normalize(folder.TrimEnd('/', '\\')) + "/";
    }

    private async Task<FileId> ResolveAsync(string source, string destination, CancellationToken ct)
    {
        string path = Normalize(source);
        if (path.Equals(destination, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Source and destination must be different.");
        var files = await FindAsync(path, ct).ConfigureAwait(false);
        return files.SingleOrDefault(id => id.FileName == path) ?? throw new FileNotFoundException("File not found.", path);
    }

    private UploadFileInput Target(string path, FileMetadata metadata)
        => new() { TenantId = _tenantId, FileName = path, ContentType = metadata.ContentType };

    /// <summary>Copies a file to a new relative path.</summary>
    public Task<StorageResult> CopyAsync(string source, string destination, CancellationToken cancellationToken = default)
        => CopyAsync(source, destination, null, cancellationToken);

    /// <summary>Copies a file with byte progress, reporting 100 after the upload commits.</summary>
    public async Task<StorageResult> CopyAsync(string source, string destination, IProgress<int>? progress,
        CancellationToken cancellationToken = default)
    {
        string path = Normalize(destination);
        var id = await ResolveAsync(source, path, cancellationToken).ConfigureAwait(false);
        return await FileTransfers.CopyCoreAsync(_storage, id, _basket, m => Target(path, m), progress, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Moves a file to a new relative path.</summary>
    public Task<FileMoveResult> MoveAsync(string source, string destination, CancellationToken cancellationToken = default)
        => MoveAsync(source, destination, null, cancellationToken);

    /// <summary>Moves a file with byte progress, reporting 100 after source deletion.</summary>
    public async Task<FileMoveResult> MoveAsync(string source, string destination, IProgress<int>? progress,
        CancellationToken cancellationToken = default)
    {
        string path = Normalize(destination);
        var id = await ResolveAsync(source, path, cancellationToken).ConfigureAwait(false);
        return await FileOperations.MoveAsync(_storage, id, _basket, m => Target(path, m), progress, cancellationToken).ConfigureAwait(false);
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
        if (_storage != target._storage)
            throw new ArgumentException("Use baskets from the same storage.", nameof(target));
        string from = Prefix(source);
        string to = Prefix(destination);
        if (_tenantId == target._tenantId && _basket.Equals(target._basket, StringComparison.OrdinalIgnoreCase)
            && (from.StartsWith(to, StringComparison.OrdinalIgnoreCase) || to.StartsWith(from, StringComparison.OrdinalIgnoreCase)))
        {
            throw new InvalidOperationException("Source and destination folders overlap.");
        }
        return TransferCoreAsync(from, target, to, options, move, ct);
    }

    private async Task<BatchResult<StorageResult>> TransferCoreAsync(string from, FileBasket target, string to,
        BatchOptions? options, bool move, CancellationToken ct)
    {
        var files = await FindAsync(from, ct).ConfigureAwait(false);
        FileTransfers.EnsureUnique(files);
        Task<StorageResult> Transfer(FileId id, CancellationToken token)
        {
            string path = to + Normalize(id.FileName[from.Length..]);
            UploadFileInput Configure(FileMetadata metadata) => target.Target(path, metadata);
            return move
                ? FileTransfers.RequireDeletionAsync(FileOperations.MoveAsync(_storage, id, target._basket, Configure, null, token))
                : _storage.CopyToBasketAsync(id, target._basket, Configure, token);
        }
        return await HybridFileStorageBatchCopier.RunAsync(files, Transfer, options, ct).ConfigureAwait(false);
    }
}
#pragma warning restore RS0026
