using System.Buffers;

namespace Sa.HybridFileStorage;

internal interface IRangeSource
{
    Task ReadRangeAsync(FileId id, long offset, long length, Func<Stream, long?, CancellationToken, Task> consume, CancellationToken ct);
}

/// <summary>Reads a zero-based byte window, stopping at EOF. The destination remains open.</summary>
public static class FileRanges
{
    /// <summary>Read at most length bytes. A start at or beyond EOF produces no output.</summary>
    public static Task DownloadRangeAsync(this IHybridFileStorage storage, FileId fileId, long offset, long length,
        Stream destination, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(storage);
        ArgumentNullException.ThrowIfNull(fileId);
        Validate(offset, length, destination);
        return storage is HybridFileStorage hybrid
            ? hybrid.RangeAsync(fileId, offset, length, destination, ct)
            : storage.DownloadAsync(fileId, (stream, token) => CopyAsync(stream, offset, length, destination, token), ct);
    }

    internal static void Validate(long offset, long length, Stream destination)
    {
        ArgumentNullException.ThrowIfNull(destination);
        ArgumentOutOfRangeException.ThrowIfNegative(offset);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(length);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(length - 1, long.MaxValue - offset);
        if (!destination.CanWrite) throw new ArgumentException("Expected a writable stream.", nameof(destination));
    }

    internal static async Task CopyAsync(Stream source, long skip, long left, Stream destination, CancellationToken ct)
    {
        if (source.CanSeek && skip > 0)
        {
            if (skip >= source.Length - source.Position) return;
            source.Seek(skip, SeekOrigin.Current);
            skip = 0;
        }
        byte[] buffer = ArrayPool<byte>.Shared.Rent((int)Math.Min(Math.Max(skip, left), 65536));
        try
        {
            while (left > 0)
            {
                ct.ThrowIfCancellationRequested();
                int count = await source.ReadAsync(buffer.AsMemory(0, (int)Math.Min(buffer.Length, skip > 0 ? skip : left)), ct).ConfigureAwait(false);
                if (count == 0) break;
                if (skip > 0)
                {
                    skip -= count;
                }
                else
                {
                    await destination.WriteAsync(buffer.AsMemory(0, count), ct).ConfigureAwait(false);
                    left -= count;
                }
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }
}

public sealed partial class FileReference
{
    /// <summary>Copy a zero-based byte range to a borrowed destination.</summary>
    public Task DownloadRangeAsync(long offset, long length, Stream destination, CancellationToken ct = default)
    {
        FileRanges.Validate(offset, length, destination);
        return Basket.RangeAsync(Path, offset, length, destination, ct);
    }
}

public sealed partial class FileBasket
{
    internal async Task RangeAsync(string path, long offset, long length, Stream destination, CancellationToken ct)
    {
        var id = await ResolveAsync(path, ct).ConfigureAwait(false);
        await _storage.Nested.RangeAsync(id, offset, length, destination, ct).ConfigureAwait(false);
    }
}

internal partial class HybridFileStorage
{
    internal Task RangeAsync(FileId id, long offset, long length, Stream destination, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var provider = UniqueSource(id);
        if (!runtime.Interceptors.Empty || provider is not IRangeSource range || !provider.Capabilities.HasFlag(StorageCapabilities.RangeRead))
            return DownloadAsync(id, (stream, token) => FileRanges.CopyAsync(stream, offset, length, destination, token), ct);
        if (Access == null)
            return range.ReadRangeAsync(id, offset, length, (stream, _, token) => FileRanges.CopyAsync(stream, 0, length, destination, token), ct);
        return Access.RunAsync(Action("range"), id.TenantId, StoragePermissions.Read, id.Basket, id.FileName, async token =>
        {
            await range.ReadRangeAsync(id, offset, length, (stream, size, lifetime) =>
            {
                if (Access.FileLimit(id) is { } max && (size == null || size < 0 || size > max))
                    throw new UnauthorizedAccessException("Full file size exceeds the access limit or is unknown.");
                return Access.Budget.ConsumeAsync(id, stream,
                    (input, inner) => FileRanges.CopyAsync(input, 0, length, destination, inner), lifetime);
            }, token).ConfigureAwait(false);
            return true;
        }, ct);
    }
}
