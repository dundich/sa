namespace Sa.Partitional.PostgreSql;

/// <summary>Committed changes and skipped candidates. FreedBytes estimates pre-drop physical sizes including indexes and TOAST.</summary>
public sealed record PartitionCleanupResult(int Dropped, int Archived, int Blocked, int Skipped, int Failed,
    bool LimitReached, long FreedBytes, TimeSpan Duration)
{
    /// <summary>Retrieve the partial report attached to an exception, including cancellation.</summary>
    public static PartitionCleanupResult? FromException(Exception exception)
        => exception.Data[nameof(PartitionCleanupResult)] as PartitionCleanupResult;
}

/// <summary>Proposed or observed outcome of one partition.</summary>
public enum PartitionCleanupAction
{
    /// <summary>No mutation.</summary>
    Skip,
    /// <summary>Guard refused retirement.</summary>
    Blocked,
    /// <summary>Drop the leaf.</summary>
    Drop,
    /// <summary>Move the leaf into the archive schema.</summary>
    Archive
}

/// <summary>One advisory decision. Execution always rechecks eligibility.</summary>
public sealed record PartitionCleanupItem(string Table, string Partition, long? Bytes, PartitionCleanupAction Action, string Reason);

/// <summary>Physical leaf totals. Oldest is the first managed range start. Counts exclude partitioned parents.</summary>
public sealed record PartitionStatistics(long PartitionCount, long DataBytes, long IndexBytes, long IndexCount,
    long LargestPartitionBytes, long LargestIndexBytes, int Blocked, DateTimeOffset? Oldest)
{
    /// <summary>Estimated total bytes passing retention and guards, before per-run limits.</summary>
    public long EligibleBytes { get; init; }
    /// <summary>Shortest continuous remaining RANGE window over managed branches, or null without managed ranges.</summary>
    public TimeSpan? Coverage { get; init; }
}
