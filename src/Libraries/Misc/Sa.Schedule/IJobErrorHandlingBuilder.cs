namespace Sa.Schedule;

/// <summary>
/// Configures how errors raised by a job are handled.
/// </summary>
public interface IJobErrorHandlingBuilder
{
    /// <summary>
    /// Specifies that the application should be closed if an error occurs.
    /// </summary>
    /// <returns>The current IJobErrorHandlingBuilder instance.</returns>
    IJobErrorHandlingBuilder ThenCloseApplication();

    /// <summary>
    /// Specifies that the current job should be aborted (stopped) if an error occurs.
    /// </summary>
    /// <returns>The current IJobErrorHandlingBuilder instance.</returns>
    IJobErrorHandlingBuilder ThenAbortJob();

    /// <summary>
    /// Specifies that all jobs should be stopped if an error occurs.
    /// </summary>
    /// <returns>The current IJobErrorHandlingBuilder instance.</returns>
    IJobErrorHandlingBuilder ThenStopAllJobs();

    /// <summary>
    /// Specifies a custom error suppression policy.
    /// </summary>
    /// <param name="suppressError">A function that determines whether an error should be suppressed.</param>
    /// <returns>The current IJobErrorHandlingBuilder instance.</returns>
    IJobErrorHandlingBuilder DoSuppressError(Func<Exception, bool>? suppressError = null);
}
