namespace Sa.HybridFileStorage.Providers;

/// <summary>Optional exact count for one storage.</summary>
public interface IStorageCounter
{
    /// <summary>Count all matching entries before pagination, or return null to enumerate instead.</summary>
    ValueTask<int?> CountAsync(StorageScan scan, CancellationToken ct);
}
