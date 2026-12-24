namespace Sa.Partitional.PostgreSql;

/// <summary>
/// Represents a service interface for cleaning up Outbox message parts.
/// This interface defines methods for performing cleanup operations on message parts.
/// </summary>
public interface IPartitionCleanupService
{
    /// <summary>Read-only streaming plan. No decision grants permission for a later run.</summary>
    IAsyncEnumerable<PartitionCleanupItem> PlanCleanupAsync(CancellationToken cancellationToken);
    /// <summary>Read-only plan for one table.</summary>
    IAsyncEnumerable<PartitionCleanupItem> PlanCleanupAsync(string tableName, CancellationToken cancellationToken);
    /// <summary>Physical leaf sizes and blocked candidates for the current module.</summary>
    Task<PartitionStatistics> GetStatisticsAsync(CancellationToken cancellationToken);
    /// <summary>Physical leaf sizes and blocked candidates for one table.</summary>
    Task<PartitionStatistics> GetStatisticsAsync(string tableName, CancellationToken cancellationToken);

    /// <summary>Apply retention to one table. No action without a policy.</summary>
    Task<PartitionCleanupResult> CleanAsync(string tableName, CancellationToken cancellationToken);

    /// <summary>Use the per-table policy.</summary>
    Task<PartitionCleanupResult> CleanAsync(CancellationToken cancellationToken);
    /// <summary>Restrict the policy to an earlier cutoff.</summary>
    Task<PartitionCleanupResult> CleanAsync(DateTimeOffset toDate, CancellationToken cancellationToken);
}
