namespace Sa.HybridFileStorage;

/// <summary>Provider support for enumerating keys in one tenant by literal file name prefix.</summary>
public interface IFileBrowser
{
    /// <summary>Returns matching IDs, including nested names. An empty prefix selects the tenant root.</summary>
    Task<IReadOnlyList<FileId>> ListAsync(int tenantId, string prefix, CancellationToken cancellationToken = default);

    /// <summary>Returns the unique existing key at an exact relative path, or null for a miss.
    /// Multiple matching versions are ambiguous and throw InvalidOperationException.</summary>
    async Task<FileId?> TryResolveAsync(int tenantId, string path, CancellationToken cancellationToken = default)
    {
        var files = await ListAsync(tenantId, path, cancellationToken).ConfigureAwait(false);
        return files.SingleOrDefault(id => id.FileName == path);
    }
}
