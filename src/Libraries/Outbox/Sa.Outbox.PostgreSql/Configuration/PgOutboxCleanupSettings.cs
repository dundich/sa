namespace Sa.Outbox.PostgreSql.Configuration;

/// <summary>
/// Represents the settings for cleaning up old Outbox messages and parts in PostgreSQL.
/// This class contains configuration options for how and when the cleanup should occur.
/// </summary>
public sealed class PgOutboxCleanupSettings
{
    /// <summary>
    /// Gets or sets a value indicating whether the cleanup should be executed as a background job.
    /// Default is set to true, meaning the cleanup runs as a background job by default.
    /// </summary>
    public bool AsBackgroundJob { get; set; } = true;

    /// <summary>Combined drop and archive count limit.</summary>
    public int? MaxPartitionsPerRun { get; set; }
    /// <summary>Stop starting operations after this elapsed time. Null means unlimited.</summary>
    public TimeSpan? MaxRunDuration { get; set; }
    /// <summary>Combined byte limit including indexes and TOAST. Null for unlimited.</summary>
    public long? MaxBytesPerRun { get; set; }

    /// <summary>
    /// Gets or sets the interval at which the cleanup job will be executed.
    /// Default is set to every 4 hours.
    /// </summary>
    public TimeSpan ExecutionInterval { get; set; } = TimeSpan.FromHours(4);
}
