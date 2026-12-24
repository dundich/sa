using Microsoft.Extensions.Logging;
using Sa.Extensions;

namespace Sa.Partitional.PostgreSql.Migration;

/// <summary>
/// Runs partition migrations under their own deadline, one run at a time.
/// </summary>
/// <remarks>
/// Caller cancellation interrupts execution independently of the run deadline.
/// </remarks>
internal sealed partial class PartMigrationService(
    IPartRepository repository
    , TimeProvider timeProvider
    , PartitionMigrationSettings settings
    // Required, not optional: the [LoggerMessage] methods dereference it, so a null logger
    // turned every call into a NullReferenceException before the migration even started.
    , ILogger<PartMigrationService> logger) : IPartitionMigrationService, IDisposable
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

    public Task<PartitionMigrationResult> MigrateAsync(DateTimeOffset[] dates, CancellationToken cancellationToken = default)
    {
        // Validation stays on the non-async path so a bad argument reaches the caller as a
        // synchronous throw instead of being captured in the returned task.
        ArgumentNullException.ThrowIfNull(dates);

        return MigrateCoreAsync(dates, cancellationToken);
    }

    private async Task<PartitionMigrationResult> MigrateCoreAsync(DateTimeOffset[] dates, CancellationToken cancellationToken)
    {
        // A manual call is an explicit request, so it waits for the lock without a timeout of its
        // own - and it is serialized against the background job instead of running beside it.
        await _migrationLock.WaitAsync(cancellationToken).ConfigureAwait(false);

        try
        {
            return await RunAsync(dates, default, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            ReleaseLock();
        }
    }

    public Task<PartitionMigrationResult> MigrateAsync(CancellationToken cancellationToken = default)
        => MigrateWindowAsync(null, cancellationToken);

    public Task<PartitionMigrationResult> MigrateAsync(string tableName, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tableName);
        return MigrateWindowAsync(tableName, cancellationToken);
    }

    private async Task<PartitionMigrationResult> MigrateWindowAsync(string? tableName, CancellationToken cancellationToken)
    {
        // Bounded wait: a tick that cannot get the lock is skipped, not queued.
        if (!await _migrationLock.WaitAsync(settings.WaitMigrationTimeout, cancellationToken).ConfigureAwait(false))
        {
            LogSkippedBusy(settings.WaitMigrationTimeout);
            return new(PartitionMigrationStatus.Busy, 0);
        }

        try
        {
            DateTimeOffset now = timeProvider.GetUtcNow().StartOfDay();
            var dates = new DateTimeOffset[settings.ForwardDays];

            for (int i = 0; i < dates.Length; i++)
            {
                dates[i] = now.AddDays(i);
            }

            return await RunAsync(dates, new MigrationWindow(true, tableName), cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            ReleaseLock();
        }
    }

    private async Task<PartitionMigrationResult> RunAsync(DateTimeOffset[] dates, MigrationWindow window, CancellationToken callerToken)
    {
        using var deadlineCts = new CancellationTokenSource(settings.RunTimeout, timeProvider);
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(deadlineCts.Token, callerToken);
        long started = System.Diagnostics.Stopwatch.GetTimestamp();
        int? batches = null;
        LogMigrating(dates.Length, settings.RunTimeout);

        try
        {
            int result = await RunRepositoryAsync(dates, window, linkedCts.Token).ConfigureAwait(false);
            linkedCts.Token.ThrowIfCancellationRequested();
            if (window.Table == null) SignalMigrated();
            batches = result;
            LogMigrated(result);
            return new(PartitionMigrationStatus.Completed, result);
        }
        catch (OperationCanceledException ex) when (callerToken.IsCancellationRequested)
        {
            throw new OperationCanceledException(ex.Message, ex, callerToken);
        }
        catch (OperationCanceledException ex) when (deadlineCts.IsCancellationRequested)
        {
            LogNotCompleted(true, ex);
            return new(PartitionMigrationStatus.TimedOut, 0);
        }
        catch (Exception ex)
        {
            LogMigrationFailed(ex);
            throw;
        }
        finally
        {
            PartitionTelemetry.Migration(settings.Module, started, batches, timeProvider.GetUtcNow());
        }
    }

    /// <summary>
    /// Releases the run lock. The semaphore is never disposed (see <see cref="Dispose"/>), so this
    /// cannot fail.
    /// </summary>
    private Task<int> RunRepositoryAsync(DateTimeOffset[] dates, MigrationWindow window, CancellationToken ct)
    {
        if (repository is Repositories.PartRepository builtIn) return builtIn.MigrateCoreAsync(dates, window, ct);
        if (window.Table != null) throw new NotSupportedException("Repository does not support table selection.");
        return repository.MigrateAsync(dates, ct);
    }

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
        Message = "Migration did not complete. DeadlineElapsed: {DeadlineElapsed}.")]
    partial void LogNotCompleted(bool deadlineElapsed, Exception exception);

    [LoggerMessage(
        EventId = 604,
        Level = LogLevel.Error,
        Message = "Migration failed.")]
    partial void LogMigrationFailed(Exception exception);

    [LoggerMessage(
        EventId = 605,
        Level = LogLevel.Debug,
        Message = "Migration skipped: the previous run still holds the lock after {WaitTimeout}.")]
    partial void LogSkippedBusy(TimeSpan waitTimeout);
}
