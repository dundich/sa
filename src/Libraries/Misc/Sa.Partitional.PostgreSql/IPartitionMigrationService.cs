
namespace Sa.Partitional.PostgreSql;

/// <summary>
/// Service responsible for creating missing PostgreSQL partitions ahead of data arrival.
/// </summary>
public interface IPartitionMigrationService
{
    /// <summary>Run the configured window for exactly one table.</summary>
    Task<PartitionMigrationResult> MigrateAsync(string tableName, CancellationToken cancellationToken)
        => throw new NotSupportedException();

    /// <summary>
    /// Gets a cancellation token that is triggered after a successful migration cycle completes.
    /// </summary>
    /// <remarks>The signal is one-shot: it stays triggered once a migration has completed, so it
    /// answers "has a migration ever completed", not "is one running right now".</remarks>
    CancellationToken OnMigrated { get; }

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


    /// <summary>
    /// Waits asynchronously (up to <paramref name="timeout"/>) for an in-progress migration to complete.
    /// Returns immediately if a migration has already finished.
    /// </summary>
    /// <param name="timeout">Maximum time to wait.</param>
    /// <param name="cancellationToken">A token that stops waiting.</param>
    /// <returns><c>true</c> if migration completed within the timeout; <c>false</c> otherwise.</returns>
    Task<bool> WaitMigrationAsync(TimeSpan timeout, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (OnMigrated.IsCancellationRequested) return Task.FromResult(true);

        return WaitAsync();

        async Task<bool> WaitAsync()
        {
            TaskCompletionSource completion = new(TaskCreationOptions.RunContinuationsAsynchronously);

            // The registration is disposed on every exit path. Leaving it alive would keep this
            // waiter subscribed to the migration's one-shot signal (and its task) for the lifetime
            // of the service, no matter whether the migration or the timeout won the race.
            using CancellationTokenRegistration registration = OnMigrated.Register(
                static state => ((TaskCompletionSource)(state ?? throw new InvalidOperationException("Missing callback state."))).TrySetResult(),
                completion);

            try
            {
                await completion.Task.WaitAsync(timeout, cancellationToken).ConfigureAwait(false);
                return true;
            }
            catch (TimeoutException)
            {
                return false;
            }
        }
    }
}
