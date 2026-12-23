namespace Sa.HybridFileStorage;

/// <summary>Optional provider capability for expiring direct links. Authorize the caller before issuing one.</summary>
public interface IFileUrlProvider
{
    /// <summary>Returns a signed address or null if the object is missing or belongs to another provider.</summary>
    Task<Uri?> GetDownloadUrlAsync(string fileId, TimeSpan lifetime, CancellationToken cancellationToken = default);
}
