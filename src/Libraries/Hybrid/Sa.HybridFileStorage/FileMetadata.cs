namespace Sa.HybridFileStorage;

/// <summary>
/// Represents metadata for a file stored in the hybrid file storage system.
/// </summary>
public sealed class FileMetadata
{
    /// <summary>Optional UTC expiration, eligible for scheduled cleanup.</summary>
    public DateTimeOffset? ExpiresAt { get; init; }

    /// <summary>Optional location hint for subsequent reads.</summary>
    public FileLocator? Locator { get; init; }

    /// <summary>Metadata expiration when reported by the provider.</summary>
    public DateTimeOffset? MetadataExpiresAt { get; init; }

    /// <summary>True when the provider confirms the content expired. Set ExpiresAt in this case.
    /// A cleanup deadline by itself does not imply the content is unavailable.</summary>
    public bool IsExpired { get; init; }

    internal void EnsureAvailable(FileId id)
    {
        if (IsExpired)
            throw new FileExpiredException(id, ExpiresAt ?? throw new InvalidDataException("Missing content expiration."));
    }

    /// <summary>Optional JSON metadata. Provider must support the requested write.</summary>
    public string? MetadataJson { get; init; }

    /// <summary>Provider content type, falling back to the file extension or application/octet-stream.</summary>
    public string? ContentType
    {
        get => field ?? Sa.Classes.MimeTypeMap.GetMimeType(Path.GetExtension(FileName));
        init;
    }

    /// <summary>Opaque provider entity tag, including any quotes.</summary>
    public string? ETag { get; init; }

    /// <summary>Creation time if recorded by this provider.</summary>
    public DateTimeOffset? CreatedAt { get; init; }

    /// <summary>Last modification time if recorded by this provider.</summary>
    public DateTimeOffset? LastModifiedAt { get; init; }

    /// <summary>Size in bytes when reported by the provider.</summary>
    public long? Length { get; init; }

    /// <summary>
    /// Gets or sets the basket (container) name where the file is stored.
    /// </summary>
    public required string Basket { get; init; }

    /// <summary>
    /// Gets or sets the file name.
    /// </summary>
    public required string FileName { get; init; }

    /// <summary>
    /// Gets or sets the tenant identifier associated with the file.
    /// </summary>
    public int TenantId { get; init; }

    /// <summary>
    /// Gets the storage type identifier (e.g., "fs", "s3", "pg").
    /// </summary>
    public required string StorageType { get; init; }
}
