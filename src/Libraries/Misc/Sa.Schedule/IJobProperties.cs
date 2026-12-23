namespace Sa.Schedule;

/// <summary>
/// Represents the properties of a job.
/// </summary>
public interface IJobProperties
{
    /// <summary>
    /// Gets the name of the job.
    /// </summary>
    string? JobName { get; }

    /// <summary>
    /// Gets a value indicating whether the job should be executed immediately.
    /// </summary>
    bool? Immediate { get; }

    /// <summary>
    /// Gets a value indicating whether the job should run only once.
    /// </summary>
    bool? IsRunOnce { get; }

    /// <summary>
    /// Gets a value indicating whether the job is disabled.
    /// </summary>
    bool? Disabled { get; }

    /// <summary>
    /// Gets the delay before the job starts.
    /// </summary>
    TimeSpan? InitialDelay { get; }

    /// <summary>
    /// Gets the timing configuration for the job.
    /// <para>
    /// <c>null</c> is a valid, intentional mode — it is not a misconfiguration: the job runs
    /// back-to-back, starting the next iteration as soon as the previous one finished, with no
    /// wait in between. It is meant for frequent operations that pace themselves with their own
    /// wait inside <see cref="IJob.ExecuteAsync"/> (draining a queue, polling a channel). Without such
    /// a self-wait the job spins and burns CPU — give it a timing (<c>Every*</c>/<c>WithCron</c>)
    /// or make the internal wait block.
    /// </para>
    /// </summary>
    IJobTiming? Timing { get; }

    /// <summary>
    /// Gets the time zone the job's cron expression is read in — the wall clock its fields
    /// ("0 9 * * *" = 09:00) refer to.
    /// <para>
    /// <c>null</c> means the scheduler's own clock (UTC). Applies to cron timings only:
    /// duration timings (<c>Every*</c>) and custom <see cref="IJobBuilder.WithTiming"/> timings
    /// are unaffected by the zone.
    /// </para>
    /// </summary>
    TimeZoneInfo? TimeZone { get; }

    /// <summary>
    /// Gets the snapshot limit per slot. Null and zero disable history.
    /// </summary>
    int? HistoryCapacity { get; }

    /// <summary>Scope policy for each slot. Null defaults to PerRun.</summary>
    JobScopeLifetime? ScopeLifetime { get; }

    /// <summary>
    /// Gets an optional tag associated with the job.
    /// </summary>
    object? Tag { get; }

    /// <summary>
    /// Gets the current concurrency limit for the job when it starts.
    /// This value cannot exceed <see cref="MaxConcurrency"/>.
    /// Null means use the default limit = 1.
    /// <para>
    /// Each active slot runs its own loop, so N slots means N executions per scheduled
    /// occurrence (a cron job with a limit of 3 fires three times at each match).
    /// </para>
    /// </summary>
    int? ConcurrencyLimit { get; }

    /// <summary>
    /// Gets the absolute maximum concurrency limit allowed for this job.
    /// Null means = ConcurrencyLimit.
    /// </summary>
    int? MaxConcurrency { get; }

    /// <summary>
    /// Gets the maximum time <see cref="IJobScheduler.StopAsync"/> waits for
    /// running iterations to finish before giving up.
    /// Null means the default (30 seconds).
    /// </summary>
    TimeSpan? ShutdownTimeout { get; }
}
