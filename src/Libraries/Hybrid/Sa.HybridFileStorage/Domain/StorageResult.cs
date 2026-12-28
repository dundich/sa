namespace Sa.HybridFileStorage.Domain;

/// <summary>Committed write. Persist Id.ToString() and optionally cache Locator for later reads.</summary>
public sealed record StorageResult
{
    /// <summary>Validated key, including the layout selected by the provider.</summary>
    public required FileId Id { get; init; }

    /// <summary>Optional location of the committed destination, including after a copy or move.</summary>
    public FileLocator? Locator { get; init; }

    /// <summary>Content expiration if reported by the destination.</summary>
    public DateTimeOffset? ExpiresAt { get; init; }

    /// <summary>Metadata expiration if reported by the destination.</summary>
    public DateTimeOffset? MetadataExpiresAt { get; init; }

    /// <summary>Address of an HTTP object, which may require authentication.</summary>
    public Uri? DownloadUrl { get; init; }

    /// <summary>Physical path reported by a local filesystem provider.</summary>
    public string? LocalPath { get; init; }

    /// <summary>The provider scheme.</summary>
    public string StorageType => Id.StorageType;

    /// <summary>Time of upload.</summary>
    public DateTimeOffset UploadedAt { get; init; }
}
