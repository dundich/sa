namespace Sa.HybridFileStorage.Domain;

/// <summary>Committed upload. Persist Id.ToString(), not the optional provider location.</summary>
public sealed record StorageResult
{
    /// <summary>Validated key, including the layout selected by the provider.</summary>
    public required FileId Id { get; init; }

    /// <summary>Address of an HTTP object, which may require authentication.</summary>
    public Uri? DownloadUrl { get; init; }

    /// <summary>Physical path reported by a local filesystem provider.</summary>
    public string? LocalPath { get; init; }

    /// <summary>The provider scheme.</summary>
    public string StorageType => Id.StorageType;

    /// <summary>Time of upload.</summary>
    public DateTimeOffset UploadedAt { get; init; }
}
