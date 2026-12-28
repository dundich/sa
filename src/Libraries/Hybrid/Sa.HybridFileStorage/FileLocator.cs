namespace Sa.HybridFileStorage;

/// <summary>Opaque provider hint for a particular file. Keep the FileId as the authoritative address.
/// A locator may become stale after a write. It grants no access and never selects a historical version.</summary>
public sealed record FileLocator
{
    /// <summary>Provider-specific physical content key. This is not an ETag.</summary>
    public required string Key { get; init; }

    /// <summary>Optional provider-specific content partition.</summary>
    public string? DataPartition { get; init; }

    /// <summary>Optional provider-specific metadata partition.</summary>
    public string? MetadataPartition { get; init; }
}

/// <summary>Optional read hints. Unsupported and stale hints fall back to ordinary lookup.</summary>
public sealed record DownloadOptions
{
    /// <summary>Location returned by an earlier write or metadata lookup.</summary>
    public FileLocator? Locator { get; init; }
}
