namespace Sa.Partitional.PostgreSql;

/// <summary>Outcome of one migration attempt. Caller cancellation throws.</summary>
public enum PartitionMigrationStatus
{
    /// <summary>The migration ran to completion.</summary>
    Completed,
    /// <summary>Another migration held the lock for the entire wait interval.</summary>
    Busy,
    /// <summary>The execution deadline elapsed. Some DDL may already have committed.</summary>
    TimedOut
}

/// <summary>ExecutedBatches counts idempotent DDL batches on completion and is zero otherwise.</summary>
public readonly record struct PartitionMigrationResult(PartitionMigrationStatus Status, int ExecutedBatches);
