namespace Sa.HybridFileStorage;

/// <summary>Provider support for enumerating keys in one tenant by literal file name prefix.</summary>
public interface IFileBrowser
{
    /// <summary>Returns matching IDs, including nested names. An empty prefix selects the tenant root.</summary>
    Task<IReadOnlyList<FileId>> ListAsync(int tenantId, string prefix, CancellationToken cancellationToken = default);
}
