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
    /// <param name="startupToken">Cancels startup only. Already started slots keep running.</param>
    /// <param name="lifetimeToken">Cancels startup and stops jobs started by this call.</param>
    /// <exception cref="OperationCanceledException">The caller cancelled the operation.</exception>
    /// <returns>The number of jobs started.</returns>
    Task<int> StartAsync(CancellationToken startupToken = default, CancellationToken lifetimeToken = default);

    /// <summary>
    /// Restarts the jobs that are currently running.
    /// </summary>
    /// <param name="startupToken">Cancels startup only. Already started slots keep running.</param>
    /// <param name="lifetimeToken">Cancels startup and stops jobs started by this call.</param>
    /// <exception cref="OperationCanceledException">The caller cancelled the operation.</exception>
    /// <returns>
    /// The number of jobs that were actually stopped and started again. Stopped jobs —
    /// including ones stopped by an error action or a consumed RunOnce — are not restarted.
    /// </returns>
    Task<int> RestartAsync(CancellationToken startupToken = default, CancellationToken lifetimeToken = default);

    /// <summary>
    /// Stops the scheduler.
    /// </summary>
    /// <returns>A task representing the asynchronous operation.</returns>
    /// <param name="cancellationToken">Cancels the wait only. Shutdown continues up to the configured timeout.</param>
    Task StopAsync(CancellationToken cancellationToken = default);


    /// <summary>
    /// Gets the scheduler of a registered job.
    /// </summary>
    /// <param name="jobId">The ID of the job.</param>
    /// <returns>The job scheduler, or <see langword="null"/> when the job is not registered.</returns>
    IJobScheduler? GetJob(Guid jobId) => Jobs.FirstOrDefault(c => c.JobId == jobId);
}
