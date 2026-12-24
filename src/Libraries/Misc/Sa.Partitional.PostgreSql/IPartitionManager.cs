namespace Sa.Partitional.PostgreSql;

/// <summary>
/// interface for managing partitions in the database
/// </summary>
public interface IPartitionManager
{
    /// <summary>Ensure one branch of a LIST-only table without a timestamp.</summary>
    Task EnsureListAsync(string tableName, StrOrNum[] partValues, CancellationToken cancellationToken = default)
        => throw new NotSupportedException();

    /// <summary>Ensures the configured window. Returns Busy if the lock wait expires.
    /// Caller cancellation interrupts both the wait and execution.</summary>
    Task<PartitionMigrationResult> MigrateAsync() => MigrateAsync(CancellationToken.None);

    /// <summary>Runs the configured policy with caller cancellation.</summary>
    Task<PartitionMigrationResult> MigrateAsync(CancellationToken cancellationToken);

    /// <summary>Waits for the lock and ensures explicit dates. Caller cancellation interrupts
    /// both the wait and execution. RunTimeout limits execution only.</summary>
    Task<PartitionMigrationResult> MigrateAsync(DateTimeOffset[] dates, CancellationToken cancellationToken = default);


    /// <summary>Waits for the first successful migration. Returns false on timeout.</summary>
    Task<bool> WaitMigrationAsync(TimeSpan timeout, CancellationToken cancellationToken = default);

    /// <summary>Applies the configured retention policy.</summary>
    Task<int> CleanAsync() => CleanAsync(CancellationToken.None);

    /// <summary>Runs the configured policy with caller cancellation.</summary>
    Task<int> CleanAsync(CancellationToken cancellationToken);

    /// <summary>Retires partitions ending at or before the cutoff.</summary>
    Task<int> CleanAsync(DateTimeOffset toDate, CancellationToken cancellationToken = default);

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
    Task EnsurePartsAsync(
        string tableName,
        DateTimeOffset periodStart,
        StrOrNum[] partValues,
        CancellationToken cancellationToken = default);
}

