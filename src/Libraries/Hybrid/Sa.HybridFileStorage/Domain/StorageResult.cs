namespace Sa.HybridFileStorage.Domain;

/// <summary>
/// Represents the result of a file upload operation.
/// Persist FileId. The optional download URL and physical path are provider-specific.
/// </summary>
public sealed record StorageResult
{
    /// <summary>The provider file id.</summary>
    public required string FileId { get; init; }

    /// <summary>Layout used by this provider.</summary>
    public FileIdFormat Format { get; init; }

    /// <summary>Parsed storage key.</summary>
    public FileId Id => global::Sa.HybridFileStorage.FileId.Parse(FileId, Format);

    /// <summary>HTTP(S) address for providers that expose one. It may require authentication.</summary>
    public Uri? DownloadUrl => Uri.TryCreate(AbsoluteUrl, UriKind.Absolute, out var uri)
        && uri.Scheme is "http" or "https" ? uri : null;

    /// <summary>Provider-specific location. May be a path, an identifier or a URL.</summary>
    public required string AbsoluteUrl { get; init; }

    /// <summary>The storage type that produced the result.</summary>
    public required string StorageType { get; init; }

    /// <summary>When the file was stored.</summary>
    public DateTimeOffset UploadedAt { get; init; }
}
