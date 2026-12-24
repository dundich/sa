namespace Sa.Outbox.PostgreSql.Configuration;

/// <summary>Fluent helpers for <see cref="PgOutboxCleanupSettings"/>.</summary>
public static class PgOutboxCleanupSettingsExtensions
{
    /// <summary>
    /// Configures cleanup to run as a background job.
    /// </summary>
    public static PgOutboxCleanupSettings RunAsJob(this PgOutboxCleanupSettings settings)
    {
        settings.AsBackgroundJob = true;
        return settings;
    }

    /// <summary>
    /// Configures cleanup to run immediately (not as a background job).
    /// </summary>
    public static PgOutboxCleanupSettings RunImmediately(this PgOutboxCleanupSettings settings)
    {
        settings.AsBackgroundJob = false;
        return settings;
    }

    /// <summary>
    /// Sets whether cleanup should run as a background job.
    /// </summary>
    public static PgOutboxCleanupSettings SetAsJob(
        this PgOutboxCleanupSettings settings,
        bool asJob)
    {
        settings.AsBackgroundJob = asJob;
        return settings;
    }

    /// <summary>
    /// Configures cleanup for testing purposes (no actual cleanup).
    /// </summary>
    /// <remarks>
    /// The job stays disabled, but the interval still has to be positive:
    /// <c>PartitionCleanupSettings.Validate()</c> runs at host start for every named instance
    /// regardless of <see cref="PgOutboxCleanupSettings.AsBackgroundJob"/>, and this used to set
    /// <c>ExecutionInterval</c> to zero, which failed validation on startup.
    /// </remarks>
    public static PgOutboxCleanupSettings UseTestSettings(
        this PgOutboxCleanupSettings settings)
    {
        settings.AsBackgroundJob = false;
        settings.ExecutionInterval = TimeSpan.FromHours(1); // Never used while the job is disabled.

        return settings;
    }

    /// <summary>
    /// Configures cleanup with recommended production settings.
    /// </summary>
    public static PgOutboxCleanupSettings UseProductionSettings(
        this PgOutboxCleanupSettings settings)
    {
        settings.AsBackgroundJob = true;
        settings.ExecutionInterval = TimeSpan.FromHours(4)
            .Add(TimeSpan.FromMinutes(Random.Shared.Next(1, 59)));

        return settings;
    }
}
