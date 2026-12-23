namespace Sa.Data.S3;

/// <summary>Optional access to object headers without downloading the body.</summary>
public interface IS3ObjectMetadataProvider
{
    /// <summary>Returns null on HTTP 404. Other failures propagate.</summary>
    Task<S3ObjectMetadata?> HeadObjectAsync(string fileName, CancellationToken ct = default);
}

/// <summary>Headers returned by a successful HEAD request. Missing headers remain null.</summary>
/// <param name="Length">Content length in bytes.</param>
/// <param name="ContentType">Content type including optional parameters.</param>
/// <param name="ETag">Opaque entity tag including quotes.</param>
/// <param name="LastModifiedAt">Last modification time.</param>
public readonly record struct S3ObjectMetadata(long? Length, string? ContentType, string? ETag, DateTimeOffset? LastModifiedAt);
