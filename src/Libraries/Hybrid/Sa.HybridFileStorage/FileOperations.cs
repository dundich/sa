using Sa.HybridFileStorage.Domain;
using System.Text;

namespace Sa.HybridFileStorage;

/// <summary>Stream-oriented operations over the hybrid provider chain.</summary>
public static class FileOperations
{
    /// <summary>Binds a logical address to the current tenant policy without contacting providers.</summary>
    public static FileReference File(this IHybridFileStorage storage, FilePath address)
    {
        ArgumentNullException.ThrowIfNull(storage);
        if (address.Path is null) throw new ArgumentException("Uninitialized file path.", nameof(address));
        if (storage is not HybridFileStorage hybrid)
            return storage.GetBasket(address.Basket).ForTenant(address.TenantId).File(address.Path);

        // The address is already normalized. Avoid creating a temporary default-tenant basket.
        hybrid.CheckTenant(address.TenantId);
        hybrid.Access?.EnsureActive();
        return new(new FileBasket(hybrid, address.Basket, address.TenantId), new PathSegments(address.Path));
    }

    /// <summary>Copies to the current position without closing the destination. Returns false on a miss.</summary>
    public static Task<bool> TryDownloadToAsync(this IFileReader storage, FileId fileId, Stream destination, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(storage);
        ArgumentNullException.ThrowIfNull(destination);
        return storage.TryDownloadAsync(fileId, (source, ct) => source.CopyToAsync(destination, ct), cancellationToken);
    }

    /// <summary>Copies into a caller-owned stream. Throws FileNotFoundException on a miss.</summary>
    public static Task DownloadToAsync(this IFileReader storage, FileId fileId, Stream destination, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(storage);
        ArgumentNullException.ThrowIfNull(destination);
        return storage.DownloadAsync(fileId, (source, ct) => source.CopyToAsync(destination, ct), cancellationToken);
    }

    /// <summary>Writes a new file without overwriting an existing path. A failed transfer can leave a partial file.</summary>
    public static Task DownloadToFileAsync(this IFileReader storage, FileId fileId, string path, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        return storage.ReadAsync(fileId, async (source, ct) =>
        {
            await using var target = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, true);
            await source.CopyToAsync(target, ct).ConfigureAwait(false);
            return true;
        }, cancellationToken);
    }

    /// <summary>Consumes a borrowed stream once and returns the computed value. The stream cannot escape the callback.</summary>
    public static Task<T> ReadAsync<T>(this IFileReader storage, FileId fileId,
        Func<Stream, CancellationToken, ValueTask<T>> reader, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(storage);
        ArgumentNullException.ThrowIfNull(reader);
        return ReadCoreAsync(storage, fileId, reader, cancellationToken);
    }

    private static async Task<T> ReadCoreAsync<T>(IFileReader storage, FileId fileId,
        Func<Stream, CancellationToken, ValueTask<T>> reader, CancellationToken cancellationToken)
    {
        ValueTuple<T>? result = null;
        await storage.DownloadAsync(fileId, async (stream, ct) =>
        {
            result = ValueTuple.Create(await reader(stream, ct).ConfigureAwait(false));
        }, cancellationToken).ConfigureAwait(false);
        return result is { } read ? read.Item1 : throw new InvalidOperationException("Provider did not deliver the file.");
    }

    /// <summary>Reads at most maxBytes into memory. Larger files cause an IOException.</summary>
    public static Task<byte[]> ReadAllBytesAsync(this IFileReader storage, FileId fileId, int maxBytes, CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(maxBytes);
        return storage.ReadAsync(fileId, async (stream, ct) =>
        {
            using var output = new MemoryStream();
            byte[] buffer = new byte[Math.Min(81920, Math.Max(1, maxBytes))];
            while (true)
            {
                int count = await stream.ReadAsync(buffer.AsMemory(0, (int)Math.Min(buffer.Length, maxBytes - output.Length + 1)), ct).ConfigureAwait(false);
                if (count == 0) return output.ToArray();
                if (output.Length + count > maxBytes) throw new IOException("File exceeds the configured byte limit.");
                output.Write(buffer, 0, count);
            }
        }, cancellationToken);
    }

    /// <summary>Reads UTF-8 text with a mandatory byte limit.</summary>
    public static async Task<string> ReadAllTextAsync(this IFileReader storage, FileId fileId, int maxBytes, CancellationToken cancellationToken = default)
        => Encoding.UTF8.GetString(await storage.ReadAllBytesAsync(fileId, maxBytes, cancellationToken).ConfigureAwait(false));

    /// <summary>Copies then deletes a single unambiguous source. Callers must exclude concurrent writes.
    /// After a successful copy a failed delete leaves the destination intact.</summary>
    internal static Task<FileMoveResult> MoveAsync(IHybridFileStorage storage, FileId fileId, string basket,
        Func<FileMetadata, UploadFileInput>? configure, IProgress<int>? progress, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(storage);
        ArgumentNullException.ThrowIfNull(fileId);
        ArgumentNullException.ThrowIfNull(basket);
        cancellationToken.ThrowIfCancellationRequested();
        // Memory providers recognize the whole scheme, but their dictionaries are per basket.
        string sourceBasket = fileId.Basket;
        var candidates = storage is HybridFileStorage hybrid ? hybrid.MoveCandidates(fileId) : storage.Storages;
        var sources = candidates
            .Where(s => s.CanProcess(fileId.ToString()) && (s is not InMemoryFileStorage || s.Basket == sourceBasket))
            .Take(2).ToArray();
        if (sources.Length > 1)
            throw new InvalidOperationException("Multiple providers recognize the source. Move requires an unambiguous source.");
        if (sources.Length == 0) throw new HybridFileStorageNoAvailableException();
        if (sources[0].IsReadOnly || !sources[0].Capabilities.HasFlag(StorageCapabilities.Delete))
            throw new HybridFileStorageWritableException();
        if (storage is HybridFileStorage { Access: { } access } scoped)
        {
            var source = sources[0];
            return access.RunAsync(scoped.Action("move"), fileId.TenantId, StoragePermissions.Read | StoragePermissions.Delete,
                fileId.Basket, fileId.FileName, token => scoped.AccessRoute(source, basket, move: true) is { } route
                    ? route.MoveByIdAsync(fileId, configure, progress, token)
                    : MoveCoreAsync(scoped.Nested, fileId, basket, configure, progress, token), cancellationToken);
        }
        return MoveCoreAsync(storage, fileId, basket, configure, progress, cancellationToken);
    }

    private static async Task<FileMoveResult> MoveCoreAsync(IHybridFileStorage storage, FileId fileId, string basket,
        Func<FileMetadata, UploadFileInput>? configure, IProgress<int>? progress, CancellationToken ct)
    {
        var copy = await HybridFileStorageCopyService.CopyToBasketAsync(storage, fileId, basket, configure, progress, ct).ConfigureAwait(false);
        if (copy.Id == fileId)
            return new(copy, false);

        try
        {
            ct.ThrowIfCancellationRequested();
            bool deleted = await storage.TryDeleteAsync(fileId, ct).ConfigureAwait(false);
            if (deleted) progress?.Report(100);
            return new(copy, deleted);
        }
        catch (Exception error)
        {
            // Recover the committed destination even on cancellation without changing the exception type.
            error.Data[nameof(FileMoveResult.Destination)] = copy;
            throw;
        }
    }
}
