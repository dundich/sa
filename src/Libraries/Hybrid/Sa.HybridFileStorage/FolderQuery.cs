namespace Sa.HybridFileStorage;

/// <summary>Kind of a visible folder entry.</summary>
public enum StorageEntryKind
{
    /// <summary>A provider key.</summary>
    File,
    /// <summary>A virtual folder inferred from visible descendants.</summary>
    Folder
}

/// <summary>Basket-relative path and available metadata. Folders have no file ID or metadata.</summary>
public sealed record StorageEntry(StorageEntryKind Kind, string Name, string Path, FileId? FileId, FileMetadata? Metadata)
{
    /// <summary>Size in bytes, when known.</summary>
    public long? Length => Metadata?.Length;
    /// <summary>Creation time, when known.</summary>
    public DateTimeOffset? CreatedAt => Metadata?.CreatedAt;
    /// <summary>Last modification, when known.</summary>
    public DateTimeOffset? LastModifiedAt => Metadata?.LastModifiedAt;
    /// <summary>Opaque provider entity tag, when available.</summary>
    public string? ETag => Metadata?.ETag;
    /// <summary>Reported or inferred media type, when available.</summary>
    public string? ContentType => Metadata?.ContentType;
}

/// <summary>Detail returned for visible files. Filters and session limits apply at every level.</summary>
public enum MetadataLevel
{
    /// <summary>Keys and paths only.</summary>
    None,
    /// <summary>Inline provider information.</summary>
    Basic,
    /// <summary>Request extra provider lookups when available.</summary>
    Extended
}

/// <summary>Filters and window applied after access checks. Unknown values fail the corresponding filter.</summary>
public sealed record FolderQuery
{
    /// <summary>Single-use local continuation from a previous page with the same query.</summary>
    public string? ContinuationToken { get; init; }
    /// <summary>Request provider-specific extended metadata, such as S3 Content-Type via HEAD.</summary>
    public MetadataLevel Metadata { get; init; } = MetadataLevel.Basic;
    /// <summary>View for EnumeratePagesAsync. Named streams choose their own view.</summary>
    public FolderView View { get; init; }
    /// <summary>Page size and preferred provider fetch size.</summary>
    public int PageSize { get; init; } = 100;
    /// <summary>Request a count of visible matches before the first page. May require an additional scan.</summary>
    public bool IncludeTotalCount { get; init; }
    /// <summary>Case-insensitive leaf name mask using * and ?.</summary>
    public string Pattern { get; init; } = "*";
    /// <summary>Inclusive minimum file size.</summary>
    public long? MinBytes { get; init; }
    /// <summary>Inclusive maximum file size.</summary>
    public long? MaxBytes { get; init; }
    /// <summary>Exact media type, case-insensitive.</summary>
    public string? ContentType { get; init; }
    /// <summary>Inclusive lower bound on creation time.</summary>
    public DateTimeOffset? CreatedFrom { get; init; }
    /// <summary>Exclusive upper bound on creation time.</summary>
    public DateTimeOffset? CreatedBefore { get; init; }
    /// <summary>Inclusive lower bound on modification time.</summary>
    public DateTimeOffset? ModifiedFrom { get; init; }
    /// <summary>Exclusive upper bound on modification time.</summary>
    public DateTimeOffset? ModifiedBefore { get; init; }
    /// <summary>Number of visible matches to skip.</summary>
    public int Offset { get; init; }
    /// <summary>Maximum number of results. Null selects the remaining matches.</summary>
    public int? Limit { get; init; }

    internal void Validate()
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(Pattern);
        if (Pattern.Contains('/') || Pattern.Contains('\\')) throw new ArgumentException("Expected a name mask.", nameof(Pattern));
        if (!Enum.IsDefined(Metadata)) throw new ArgumentOutOfRangeException(nameof(Metadata));
        if (!Enum.IsDefined(View)) throw new ArgumentOutOfRangeException(nameof(View));
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(PageSize);
        ArgumentOutOfRangeException.ThrowIfNegative(Offset);
        if (Limit <= 0) throw new ArgumentOutOfRangeException(nameof(Limit));
        if (MinBytes < 0 || MaxBytes < 0 || MinBytes > MaxBytes) throw new ArgumentOutOfRangeException(nameof(MaxBytes));
        if (CreatedFrom >= CreatedBefore) throw new ArgumentOutOfRangeException(nameof(CreatedBefore));
        if (ModifiedFrom >= ModifiedBefore) throw new ArgumentOutOfRangeException(nameof(ModifiedBefore));
    }

    /// <summary>Whether filtering depends on file metadata, even for a keys-only response.</summary>
    public bool NeedsMetadata => CreatedFrom != null || CreatedBefore != null || MinBytes != null || MaxBytes != null || ModifiedFrom != null
        || ModifiedBefore != null || ContentType != null;

    internal bool Matches(StorageEntry entry)
        => (MinBytes == null || entry.Length >= MinBytes)
            && (MaxBytes == null || entry.Length <= MaxBytes)
            && (CreatedFrom == null || entry.CreatedAt >= CreatedFrom)
            && (CreatedBefore == null || entry.CreatedAt < CreatedBefore)
            && (ModifiedFrom == null || entry.LastModifiedAt >= ModifiedFrom)
            && (ModifiedBefore == null || entry.LastModifiedAt < ModifiedBefore)
            && (ContentType == null || string.Equals(ContentType, entry.ContentType, StringComparison.OrdinalIgnoreCase));
}

/// <summary>View used for paged enumeration.</summary>
public enum FolderView
{
    /// <summary>Direct files and folders.</summary>
    Entries,
    /// <summary>Direct files.</summary>
    Files,
    /// <summary>Immediate virtual subfolders.</summary>
    Folders,
    /// <summary>Files at any depth.</summary>
    RecursiveFiles
}

/// <summary>One bounded page of visible matches in provider order.</summary>
public sealed record FolderPage(IReadOnlyList<StorageEntry> Items, int? NextOffset, int? TotalCount)
{
    /// <summary>Resume the same enumeration on this storage instance. Null on the last page.</summary>
    public string? ContinuationToken { get; init; }
}
