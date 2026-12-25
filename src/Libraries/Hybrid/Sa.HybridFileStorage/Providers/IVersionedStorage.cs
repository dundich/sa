namespace Sa.HybridFileStorage.Providers;

/// <summary>Supports conditional deletes and uploads with version, expiry and metadata options.</summary>
public interface IVersionedStorage
{
    /// <summary>Delete only if the stored version matches the supplied tag.</summary>
    Task<bool> DeleteVersionAsync(FileId id, string tag, CancellationToken ct);
}
