namespace Sa.Schedule;

/// <summary>
/// This scheduler that manages multiple job schedulers.
/// </summary>
public interface IScheduler
{
    /// <summary>
    /// Gets the schedule settings.
    /// </summary>
    IScheduleSettings Settings { get; }

    /// <summary>
    /// Gets the collection of job schedulers.
    /// </summary>
    IReadOnlyCollection<IJobScheduler> Jobs { get; }

    /// <summary>
    /// Starts the scheduler.
    /// </summary>
    /// <param name="cancellationToken">Controls startup and the lifetime of the jobs started by this call.</param>
    /// <exception cref="OperationCanceledException">The caller cancelled the operation.</exception>
    /// <returns>The number of jobs started.</returns>
    Task<int> StartAsync(CancellationToken cancellationToken);

    /// <summary>
    /// Restarts the jobs that are currently running.
    /// </summary>
    /// <param name="cancellationToken">Controls startup and the lifetime of the jobs started by this call.</param>
    /// <exception cref="OperationCanceledException">The caller cancelled the operation.</exception>
    /// <returns>
    /// The number of jobs that were actually stopped and started again. Stopped jobs —
    /// including ones stopped by an error action or a consumed RunOnce — are not restarted.
    /// </returns>
    Task<int> RestartAsync(CancellationToken cancellationToken);

    /// <summary>
    /// Stops the scheduler.
    /// </summary>
    /// <returns>A task representing the asynchronous operation.</returns>
    Task StopAsync();


    /// <summary>
    /// Gets the scheduler of a registered job.
    /// </summary>
    /// <param name="jobId">The ID of the job.</param>
    /// <returns>The job scheduler, or <see langword="null"/> when the job is not registered.</returns>
    IJobScheduler? GetSchedule(Guid jobId) => Jobs.FirstOrDefault(c => c.JobId == jobId);
}
