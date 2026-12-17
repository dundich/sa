using Microsoft.Extensions.Logging;
using Sa.Extensions;

namespace Sa.Partitional.PostgreSql.Migration;

/// <summary>
/// Runs partition migrations under their own deadline, one run at a time.
/// </summary>
/// <remarks>
/// A run that has obtained the lock is driven by <see cref="MigrationScheduleSettings.RunTimeout"/>,
/// not by the caller's token: the DDL emitted by the migration is idempotent, so finishing a run
/// is cheaper than restarting it, and a started run must not be cut in half by somebody else's
/// cancellation. The caller's token is honoured while waiting for the lock.
/// </remarks>
internal sealed partial class PartMigrationService(
    IPartRepository repository
    , TimeProvider timeProvider
    , MigrationScheduleSettings settings
    // Required, not optional: the [LoggerMessage] methods dereference it, so a null logger
    // turned every call into a NullReferenceException before the migration even started.
    , ILogger<PartMigrationService> logger) : IMigrationService, IDisposable
{
    private readonly SemaphoreSlim _migrationLock = new(1, 1);

    /// <summary>
    /// One-shot "a migration has completed" signal for <see cref="OnMigrated"/>.
    /// </summary>
    /// <remarks>
    /// Never disposed - see <see cref="Dispose"/>.
    /// </remarks>
    private readonly CancellationTokenSource _migratedCts = new();

    public CancellationToken OnMigrated => _migratedCts.Token;

    /// <summary>
    /// Intentionally releases nothing: the lock and the completion signal must outlive the service.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Neither member is disposed. The one-shot cancellation source: <see cref="OnMigrated"/> hands its
    /// token out and <c>WaitMigrationAsync</c> registers on it; a token of a disposed source throws
    /// <see cref="ObjectDisposedException"/> as soon as it is registered on, which would turn an orderly
    /// shutdown into a failure for whoever is still waiting for the signal.
    /// </para>
    /// <para>
    /// The run lock: the host disposes singletons while a manual call may already be queued on
    /// <see cref="MigrateAsync(DateTimeOffset[], CancellationToken)"/> behind a background run.
    /// Disposing the <see cref="SemaphoreSlim"/> fails that waiting call with
    /// <see cref="ObjectDisposedException"/> instead of letting it run or wait for its own token.
    /// Neither type owns a timer or an unmanaged resource while <c>AvailableWaitHandle</c> is unused,
    /// so leaving both to the GC is safe. The method stays because DI disposes singletons that
    /// implement <see cref="IDisposable"/>.
    /// </para>
    /// </remarks>
    public void Dispose()
    {
        // Nothing to release - see the remarks.
    }

    public Task<int> MigrateAsync(DateTimeOffset[] dates, CancellationToken cancellationToken = default)
    {
        // Validation stays on the non-async path so a bad argument reaches the caller as a
        // synchronous throw instead of being captured in the returned task.
        ArgumentNullException.ThrowIfNull(dates);

        return MigrateCoreAsync(dates, cancellationToken);
    }

    private async Task<int> MigrateCoreAsync(DateTimeOffset[] dates, CancellationToken cancellationToken)
    {
        // A manual call is an explicit request, so it waits for the lock without a timeout of its
        // own - and it is serialized against the background job instead of running beside it.
        await _migrationLock.WaitAsync(cancellationToken).ConfigureAwait(false);

        try
        {
            return await RunAsync(dates, honorCallerToken: true, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            ReleaseLock();
        }
    }

    public async Task<int> MigrateAsync(CancellationToken cancellationToken = default)
    {
        // Bounded wait: a tick that cannot get the lock is skipped, not queued.
        if (!await _migrationLock.WaitAsync(settings.WaitMigrationTimeout, cancellationToken).ConfigureAwait(false))
        {
            LogSkippedBusy(settings.WaitMigrationTimeout);
            return -1;
        }

        try
        {
            DateTimeOffset now = timeProvider.GetUtcNow().StartOfDay();
            var dates = new DateTimeOffset[settings.ForwardDays];

            for (int i = 0; i < dates.Length; i++)
            {
                dates[i] = now.AddDays(i);
            }

            // The background job owns no token of its own: the scheduler's token is the host's,
            // and a started run has to reach the end.
            return await RunAsync(dates, honorCallerToken: false, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            ReleaseLock();
        }
    }

    /// <summary>
    /// Executes the migration for <paramref name="dates"/> and reports how many statements were run.
    /// </summary>
    /// <param name="dates">The dates to ensure partitions for.</param>
    /// <param name="callerToken">The caller's token.</param>
    /// <param name="honorCallerToken">
    /// <see langword="true"/> for a manual call, where the caller explicitly asked for a token;
    /// <see langword="false"/> for the background job, where the token belongs to the host.
    /// </param>
    /// <returns>
    /// The number of statements executed, or <c>-1</c> when the run did not finish
    /// (the deadline elapsed or it was cancelled) - never "a negative number of partitions".
    /// </returns>
    private async Task<int> RunAsync(
        DateTimeOffset[] dates
        , bool honorCallerToken
        , CancellationToken callerToken)
    {
        using var deadlineCts = new CancellationTokenSource(settings.RunTimeout);

        // The repository (and through it user IPartTableMigrationSupport.GetParts code) only ever
        // sees a token owned by this library. A manual run additionally honours the caller's token,
        // which needs a second source; it is disposed below rather than by a second `using` on the
        // same variable, so the deadline source is never disposed twice.
        using CancellationTokenSource? linkedCts = honorCallerToken
            ? CancellationTokenSource.CreateLinkedTokenSource(deadlineCts.Token, callerToken)
            : null;

        CancellationToken runToken = linkedCts?.Token ?? deadlineCts.Token;

        LogMigrating(dates.Length, settings.RunTimeout);

        try
        {
            int result = await repository.MigrateAsync(dates, runToken).ConfigureAwait(false);

            SignalMigrated();

            LogMigrated(result);
            return result;
        }
        catch (OperationCanceledException ex)
        {
            // The source state, not the token carried by the exception: a run that honours the
            // caller's token is driven by a *linked* source, so Npgsql reports the linked token and
            // an elapsed deadline would otherwise be logged as "not the deadline".
            LogNotCompleted(deadlineCts.IsCancellationRequested, ex);
            return -1;
        }
        catch (Exception ex)
        {
            LogMigrationFailed(ex);
            throw;
        }
    }

    /// <summary>
    /// Releases the run lock. The semaphore is never disposed (see <see cref="Dispose"/>), so this
    /// cannot fail.
    /// </summary>
    private void ReleaseLock() => _migrationLock.Release();

    /// <summary>
    /// Raises the one-shot <see cref="OnMigrated"/> signal.
    /// </summary>
    /// <remarks>
    /// The source is never disposed (see <see cref="Dispose"/>), so this cannot fail: a manual
    /// <see cref="MigrateAsync(CancellationToken)"/> finishing while the host shuts down is the normal
    /// end of a run, not a migration error.
    /// </remarks>
    private void SignalMigrated()
    {
        _migratedCts.Cancel();
    }

    [LoggerMessage(
        EventId = 601,
        Level = LogLevel.Debug,
        Message = "Migration started for {DatesCount} date(s), run deadline {RunTimeout}.")]
    partial void LogMigrating(int datesCount, TimeSpan runTimeout);

    [LoggerMessage(
        EventId = 602,
        Level = LogLevel.Information,
        Message = "Migration completed, {Statements} statement(s) executed.")]
    partial void LogMigrated(int statements);

    [LoggerMessage(
        EventId = 603,
        Level = LogLevel.Warning,
        Message = "Migration did not complete and returned -1. DeadlineElapsed: {DeadlineElapsed}.")]
    partial void LogNotCompleted(bool deadlineElapsed, Exception exception);

    [LoggerMessage(
        EventId = 604,
        Level = LogLevel.Error,
        Message = "Migration failed.")]
    partial void LogMigrationFailed(Exception exception);

    [LoggerMessage(
        EventId = 605,
        Level = LogLevel.Debug,
        Message = "Migration skipped: the previous run still holds the lock after {WaitTimeout}, returning -1.")]
    partial void LogSkippedBusy(TimeSpan waitTimeout);
}
