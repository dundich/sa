namespace Sa.HybridFileStorage.Providers;

/// <summary>Optional exact lookup with metadata for a browsable storage.
/// Providers retaining expired entries should include their metadata so relative paths report expiry.</summary>
public interface IResolveCandidate
{
    /// <summary>Return a unique match within the tenant, null if absent, or throw if ambiguous.</summary>
    Task<StorageCandidate?> ResolveAsync(int tenant, string path, CancellationToken ct);
}
