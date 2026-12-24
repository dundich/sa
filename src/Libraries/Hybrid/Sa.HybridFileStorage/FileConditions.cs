using Sa.HybridFileStorage.Domain;

namespace Sa.HybridFileStorage;

internal interface IVersionedStorage
{
    Task<bool> DeleteVersionAsync(FileId id, string tag, CancellationToken ct);
}

/// <summary>File-specific write options. Unsupported policies fail before consuming the upload.</summary>
public sealed record UploadOptions
{
    /// <summary>Conflict mode.</summary>
    public FileWriteMode Mode { get; init; }
    /// <summary>Content media type.</summary>
    public string? ContentType { get; init; }
    /// <summary>Optional JSON properties.</summary>
    public string? MetadataJson { get; init; }
    /// <summary>Optional expiration timestamp.</summary>
    public DateTimeOffset? ExpiresAt { get; init; }
    /// <summary>Explicitly request an unlimited lifetime.</summary>
    public bool NeverExpire { get; init; }
    /// <summary>Require this ETag on the existing file.</summary>
    public string? IfMatch { get; init; }
}

/// <summary>Require a version match when removing a file.</summary>
public sealed record DeleteOptions
{
    /// <summary>ETag from a previous metadata lookup.</summary>
    public required string IfMatch { get; init; }
}

/// <summary>Conditional operations on exact IDs.</summary>
public static class FileConditions
{
    /// <summary>Uploads with explicit metadata and version constraints.</summary>
    public static Task<StorageResult> UploadAsync(this FileReference file, Stream source, UploadOptions options, CancellationToken ct = default)
        => file.WriteAsync(source, options, ct);

    /// <summary>Deletes an exact version of a file.</summary>
    public static Task DeleteAsync(this FileReference file, DeleteOptions options, CancellationToken ct = default)
        => file.DeleteVersionAsync(options, ct);

}

/// <summary>Conditional operations by stable identifier.</summary>
public static class StorageConditions
{
    /// <summary>Deletes the specified file version.</summary>
    public static Task DeleteAsync(this IHybridFileStorage storage, FileId id, DeleteOptions options, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentException.ThrowIfNullOrWhiteSpace(options.IfMatch);
        if (storage is not HybridFileStorage hybrid) throw new NotSupportedException();
        return DeleteCoreAsync(hybrid, id, options.IfMatch, ct);
    }

    private static async Task DeleteCoreAsync(HybridFileStorage storage, FileId id, string tag, CancellationToken ct)
    {
        if (!await storage.DeleteVersionAsync(id, tag, ct).ConfigureAwait(false))
            throw new IOException("Missing file or changed version.");
    }
}

public sealed partial class FileReference
{
    /// <summary>Write with explicit retention, metadata or concurrency options.</summary>
    internal Task<StorageResult> WriteAsync(Stream source, UploadOptions options, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(options);
        return Basket.WriteAsync(new UploadFileInput
        {
            TenantId = Basket.TenantId,
            FileName = Path,
            ContentType = options.ContentType,
            Mode = options.Mode,
            ExpiresAt = options.ExpiresAt,
            NeverExpire = options.NeverExpire,
            MetadataJson = options.MetadataJson,
            IfMatch = options.IfMatch
        }, source, ct);
    }

    /// <summary>Delete only the inspected version.</summary>
    internal Task DeleteVersionAsync(DeleteOptions options, CancellationToken ct)
        => Basket.DeleteVersionAsync(Path, options, ct);
}

public sealed partial class FileBasket
{
    internal Task<StorageResult> WriteAsync(UploadFileInput input, Stream stream, CancellationToken ct)
        => _storage.UploadAsync(Name, input, stream, ct);

    internal async Task DeleteVersionAsync(string path, DeleteOptions options, CancellationToken ct)
    {
        var id = await TryResolveAsync(path, StoragePermissions.Delete, ct).ConfigureAwait(false)
            ?? throw new FileNotFoundException("File not found.", path);
        await _storage.Nested.DeleteAsync(id, options, ct).ConfigureAwait(false);
    }
}
