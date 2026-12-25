namespace Sa.HybridFileStorage.Providers;

/// <summary>Optional provider support for StorageCapabilities.RangeRead.</summary>
public interface IRangeSource
{
    /// <summary>Await consume with a bounded window at the zero-based offset and the full object size, or null if unknown. An offset beyond EOF yields an empty stream.</summary>
    Task ReadRangeAsync(FileId id, long offset, long length, Func<Stream, long?, CancellationToken, Task> consume, CancellationToken ct);
}
