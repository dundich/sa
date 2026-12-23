using Microsoft.Extensions.Primitives;

namespace Sa.Schedule;

/// <summary>
/// This individual task scheduler is responsible for managing specific tasks.
/// </summary>
public interface IJobScheduler : IDisposable, IAsyncDisposable
{
    /// <summary>
    /// Gets the unique identifier of the job.
    /// </summary>
    Guid JobId { get; }

    /// <summary>
    /// Gets a value indicating whether the job scheduler is currently active.
    /// </summary>
    bool IsStarted { get; }

    /// <summary>
    /// Number of slots enabled to run, including those waiting for their next occurrence.
    /// A slot finishing an iteration after being paused is excluded.
    /// </summary>
    int ActiveSlots { get; }

    /// <summary>Outstanding slots, including paused and draining slots.</summary>
    int AllocatedSlots { get; }

    /// <summary>
    /// Gets or sets the number of slots that run the job concurrently.
    /// <para>
    /// Each slot runs its own loop, so a timing-based job with a limit of 3 executes
    /// three times per occurrence. Changing the value pauses or resumes the
    /// pre-allocated slots — it never recreates them: a slot that is running when the
    /// limit drops finishes its current iteration and then waits, and raising the
    /// limit again resumes it. <c>0</c> pauses the whole job without stopping it
    /// (<see cref="IsStarted"/> stays <see langword="true"/>). Values outside
    /// <c>[0, MaxConcurrency]</c> are clamped to that range.
    /// </para>
    /// </summary>
    int ConcurrencyLimit { get; set; }

    /// <summary>
    /// Gets a change token that can be used to track changes to the active state of the scheduler.
    /// <para>
    /// The token fires when the currently <b>running</b> job stops. When the job is already
    /// stopped (or a start is still in flight) the returned token never fires — there is no
    /// pending transition — so a subscriber gets no spuriously fired token for a change that
    /// happened before it subscribed. Poll <see cref="IsStarted"/> to observe a later start.
    /// </para>
    /// </summary>
    IChangeToken GetStoppedToken();

    /// <summary>
    /// Starts the job scheduler asynchronously.
    /// </summary>
    /// <param name="startupToken">Cancels startup only. Already started slots keep running.</param>
    /// <param name="lifetimeToken">Cancels startup and stops jobs started by this call.</param>
    /// <exception cref="OperationCanceledException">The caller cancelled startup.</exception>
    Task<bool> StartAsync(CancellationToken startupToken = default, CancellationToken lifetimeToken = default);

    /// <summary>
    /// Stops the job scheduler asynchronously.
    /// </summary>
    /// <param name="cancellationToken">Cancels the wait only. Shutdown continues up to the configured timeout.</param>
    Task StopAsync(CancellationToken cancellationToken = default);
}
