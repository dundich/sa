namespace Sa.Outbox.PostgreSql;

/// <summary>Read-only task loader offsets for one PostgreSQL provider.</summary>
public interface IOutboxCursorManager
{
    /// <summary>Read one existing offset without scanning messages or tasks.</summary>
    Task<OutboxCursor?> GetAsync(int tenantId, string consumerGroup, CancellationToken cancellationToken);
    /// <summary>Read one group with optional statistics. A conflicting tenant filter is invalid.</summary>
    Task<OutboxCursor?> GetAsync(int tenantId, string consumerGroup, OutboxCursorQuery query, CancellationToken cancellationToken);
    /// <summary>Stream existing offsets.</summary>
    IAsyncEnumerable<OutboxCursor> EnumerateAsync(CancellationToken cancellationToken);
    /// <summary>Stream filtered offsets with selected statistics.</summary>
    IAsyncEnumerable<OutboxCursor> EnumerateAsync(OutboxCursorQuery query, CancellationToken cancellationToken);
}

/// <summary>Optional diagnostics. Each statistic can add a scan.</summary>
public sealed record OutboxCursorQuery
{
    /// <summary>Restrict SQL to one tenant.</summary>
    public int? TenantId { get; init; }
    /// <summary>Count loadable messages above the offset.</summary>
    public bool IncludeMessageCount { get; init; }
    /// <summary>Count unfinished tasks, including scheduled retries.</summary>
    public bool IncludeTaskCount { get; init; }
    /// <summary>Compute ages from original creation times.</summary>
    public bool IncludeLagAge { get; init; }
    /// <summary>Read available bounds of active messages.</summary>
    public bool IncludeSequenceBounds { get; init; }
}

/// <summary>Offset tracks task formation. Unknown or unrequested values are null.</summary>
public sealed record OutboxCursor(int TenantId, string ConsumerGroup, long Offset, DateTimeOffset? UpdatedAt)
{
    /// <summary>Lowest available sequence in the loader window.</summary>
    public long? FirstAvailableSequence { get; init; }
    /// <summary>Highest available sequence in the loader window.</summary>
    public long? LastAvailableSequence { get; init; }
    /// <summary>Count of eligible messages past the offset.</summary>
    public long? PendingMessageCount { get; init; }
    /// <summary>Count of unfinished tasks.</summary>
    public long? PendingTaskCount { get; init; }
    /// <summary>Age since publication, clamped to zero for future messages.</summary>
    public TimeSpan? OldestPendingMessageAge { get; init; }
    /// <summary>Age since task creation, clamped to zero for future tasks.</summary>
    public TimeSpan? OldestPendingTaskAge { get; init; }
}
