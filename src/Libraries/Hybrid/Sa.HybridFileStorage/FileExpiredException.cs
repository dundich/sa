namespace Sa.HybridFileStorage;

/// <summary>The stored file is known, but its content is no longer available because its lifetime ended.</summary>
public sealed class FileExpiredException : FileNotFoundException
{
    /// <summary>Identifies the expired file and its content deadline.</summary>
    public FileExpiredException(FileId fileId, DateTimeOffset expiresAt)
        : base(FormattableString.Invariant($"File content expired at {expiresAt.UtcDateTime:O}."),
            (fileId ?? throw new ArgumentNullException(nameof(fileId))).ToString())
        => ExpiresAt = expiresAt.ToUniversalTime();

    /// <summary>Content expiration in UTC.</summary>
    public DateTimeOffset ExpiresAt { get; }
}
