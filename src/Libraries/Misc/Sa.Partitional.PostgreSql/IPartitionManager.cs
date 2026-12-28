namespace Sa.Partitional.PostgreSql;

/// <summary>
/// interface for managing partitions in the database
/// </summary>
public interface IPartitionManager
{
    /// <summary>Read-only streaming plan. No decision grants permission for a later run.</summary>
    IAsyncEnumerable<PartitionCleanupItem> PlanCleanupAsync(CancellationToken cancellationToken);
    /// <summary>Read-only plan for one table.</summary>
    IAsyncEnumerable<PartitionCleanupItem> PlanCleanupAsync(string tableName, CancellationToken cancellationToken);
    /// <summary>Physical leaf sizes and blocked candidates for the current module.</summary>
    Task<PartitionStatistics> GetStatisticsAsync(CancellationToken cancellationToken);
    /// <summary>Physical leaf sizes and blocked candidates for one table.</summary>
    Task<PartitionStatistics> GetStatisticsAsync(string tableName, CancellationToken cancellationToken);

    /// <summary>Run the configured window for exactly one table.</summary>
    Task<PartitionMigrationResult> MigrateAsync(string tableName, CancellationToken cancellationToken)
        => throw new NotSupportedException();

    /// <summary>Apply retention to one table. No action without a policy.</summary>
    Task<PartitionCleanupResult> CleanAsync(string tableName, CancellationToken cancellationToken);

    /// <summary>Ensure one LIST branch, including any HASH children, without a timestamp.</summary>
    Task EnsureListAsync(string tableName, StrOrNum[] partValues, CancellationToken cancellationToken = default);

    /// <summary>Ensures the configured window. Returns Busy if the lock wait expires.
    /// Caller cancellation interrupts both the wait and execution.</summary>
    Task<PartitionMigrationResult> MigrateAsync() => MigrateAsync(CancellationToken.None);

    /// <summary>Runs the configured policy with caller cancellation.</summary>
    Task<PartitionMigrationResult> MigrateAsync(CancellationToken cancellationToken);

    /// <summary>Waits for the lock and ensures explicit dates. Caller cancellation interrupts
    /// both the wait and execution. RunTimeout limits execution only.</summary>
    Task<PartitionMigrationResult> MigrateAsync(DateTimeOffset[] dates, CancellationToken cancellationToken);

    /// <summary>Migrate explicit dates without cancellation.</summary>
    Task<PartitionMigrationResult> MigrateAsync(DateTimeOffset[] dates) => MigrateAsync(dates, CancellationToken.None);


    /// <summary>Waits for the first successful migration. Returns false on timeout.</summary>
    Task<bool> WaitMigrationAsync(TimeSpan timeout, CancellationToken cancellationToken = default);

    /// <summary>Applies the configured retention policy.</summary>
    Task<PartitionCleanupResult> CleanAsync() => CleanAsync(CancellationToken.None);

    /// <summary>Runs the configured policy with caller cancellation.</summary>
    Task<PartitionCleanupResult> CleanAsync(CancellationToken cancellationToken);

    /// <summary>Retires partitions ending at or before the cutoff.</summary>
    Task<PartitionCleanupResult> CleanAsync(DateTimeOffset toDate, CancellationToken cancellationToken);

    /// <summary>Apply a cutoff to tables with retention policies.</summary>
    Task<PartitionCleanupResult> CleanAsync(DateTimeOffset toDate) => CleanAsync(toDate, CancellationToken.None);

    /// <summary>Ensure a RANGE period and any HASH children on a table without LIST levels.</summary>
    Task EnsureRangeAsync(string tableName, DateTimeOffset periodStart, CancellationToken cancellationToken);

    /// <summary>
    /// Ensures that the specified partition exists for a given table and date, creating it when it is
    /// missing from the partition cache.
    /// </summary>
    /// <remarks>
    /// The generated DDL is idempotent (<c>CREATE TABLE IF NOT EXISTS</c> plus the cache upsert), so a
    /// cache miss costs one statement batch and never duplicates a partition. Completion means the
    /// partition exists; everything else is reported as an exception, so there is no result to inspect.
    /// The method used to return <c>Task&lt;bool&gt;</c>, but that bool was <c>false</c> whenever the
    /// partition was merely outside the cache's look-back window — which read as a failure and made
    /// callers either ignore the result or reject a perfectly valid write.
    /// </remarks>
    /// <param name="tableName">The name of the table for which the partition is being ensured.</param>
    /// <param name="periodStart">The date associated with the partition.</param>
    /// <param name="partValues">An array of values that define the partitions (could be strings or numbers).</param>
    /// <param name="cancellationToken">A token to monitor for cancellation requests.</param>
    Task EnsureRangeAsync(
        string tableName,
        DateTimeOffset periodStart,
        StrOrNum[] partValues,
        CancellationToken cancellationToken = default);
}

