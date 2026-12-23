using System.Text;

namespace Sa.HybridFileStorage;

/// <summary>Stream-oriented operations over the hybrid provider chain.</summary>
public static class FileOperations
{
    /// <summary>Scopes uploads to a basket. Tenant defaults to zero.</summary>
    public static FileBasket GetBasket(this IHybridFileStorage storage, string basket)
    {
        ArgumentNullException.ThrowIfNull(storage);
        ArgumentNullException.ThrowIfNull(basket);
        if (basket.Length != 0) StorageNaming.ValidateBasket(basket, nameof(basket));
        return new(storage, basket, 0);
    }

    /// <summary>Checks presence at lookup time. Provider errors propagate.</summary>
    public static async Task<bool> ExistsAsync(this IHybridFileStorage storage, string fileId, CancellationToken cancellationToken = default)
        => await storage.GetMetadataAsync(fileId, cancellationToken).ConfigureAwait(false) is not null;

    /// <summary>Returns metadata or throws FileNotFoundException for a miss.</summary>
    public static async Task<FileMetadata> GetInfoAsync(this IHybridFileStorage storage, string fileId, CancellationToken cancellationToken = default)
        => await storage.GetMetadataAsync(fileId, cancellationToken).ConfigureAwait(false) ?? throw Missing(fileId);

    /// <summary>Copies to the current position without closing the destination. Returns false on a miss.</summary>
    public static Task<bool> TryDownloadToAsync(this IHybridFileStorage storage, string fileId, Stream destination, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(storage);
        ArgumentNullException.ThrowIfNull(destination);
        return storage.DownloadAsync(fileId, (source, ct) => source.CopyToAsync(destination, ct), cancellationToken);
    }

    /// <summary>Copies into a caller-owned stream. Throws FileNotFoundException on a miss.</summary>
    public static async Task DownloadToAsync(this IHybridFileStorage storage, string fileId, Stream destination, CancellationToken cancellationToken = default)
    {
        if (!await storage.TryDownloadToAsync(fileId, destination, cancellationToken).ConfigureAwait(false))
            throw Missing(fileId);
    }

    /// <summary>Writes a new file without overwriting an existing path. A failed transfer can leave a partial file.</summary>
    public static Task DownloadToFileAsync(this IHybridFileStorage storage, string fileId, string path, CancellationToken cancellationToken = default)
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
    public static Task<T> ReadAsync<T>(this IHybridFileStorage storage, string fileId,
        Func<Stream, CancellationToken, ValueTask<T>> reader, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(storage);
        ArgumentNullException.ThrowIfNull(reader);
        return ReadCoreAsync(storage, fileId, reader, cancellationToken);
    }

    private static async Task<T> ReadCoreAsync<T>(IHybridFileStorage storage, string fileId,
        Func<Stream, CancellationToken, ValueTask<T>> reader, CancellationToken cancellationToken)
    {
        T result = default!;
        bool consumed = false;
        bool found = await storage.DownloadAsync(fileId, async (stream, ct) =>
        {
            result = await reader(stream, ct).ConfigureAwait(false);
            consumed = true;
        }, cancellationToken).ConfigureAwait(false);
        if (!found) throw Missing(fileId);
        if (!consumed) throw new InvalidOperationException("Provider did not deliver the file.");
        return result;
    }

    /// <summary>Reads at most maxBytes into memory. Larger files cause an IOException.</summary>
    public static Task<byte[]> ReadAllBytesAsync(this IHybridFileStorage storage, string fileId, int maxBytes, CancellationToken cancellationToken = default)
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
    public static async Task<string> ReadAllTextAsync(this IHybridFileStorage storage, string fileId, int maxBytes, CancellationToken cancellationToken = default)
        => Encoding.UTF8.GetString(await storage.ReadAllBytesAsync(fileId, maxBytes, cancellationToken).ConfigureAwait(false));

    private static FileNotFoundException Missing(string fileId) => new("File not found.", fileId);
}
