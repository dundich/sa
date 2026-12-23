namespace Sa.HybridFileStorage;

/// <summary>Optional provider capability for expiring direct links. Authorize the caller before issuing one.</summary>
public interface IFileUrlProvider
{
    /// <summary>Returns a signed address or throws FileNotFoundException for a missing object.</summary>
    async Task<Uri> GetDownloadUrlAsync(FileId fileId, TimeSpan lifetime, CancellationToken cancellationToken = default)
        => await TryGetDownloadUrlAsync(fileId, lifetime, cancellationToken).ConfigureAwait(false)
            ?? throw new FileNotFoundException("File not found.", fileId.ToString());

    /// <summary>Returns a signed address or null if the object is missing or belongs to another provider.</summary>
    Task<Uri?> TryGetDownloadUrlAsync(FileId fileId, TimeSpan lifetime, CancellationToken cancellationToken = default);
}
