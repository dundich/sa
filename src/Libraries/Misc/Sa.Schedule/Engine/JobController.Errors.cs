using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Sa.Schedule.Settings;

namespace Sa.Schedule.Engine;

internal sealed partial class JobController
{
    public void ExecutionFailed(Exception exception)
    {
        // Increment first: the snapshot attached to the JobException must describe the
        // context *including* this failure (LastError is assigned afterwards on purpose —
        // JobSnapshot.LastErrorMessage is documented as the previous failure).
        _context.FailedIterations++;

        JobException error = new(_context, exception);
        _context.LastError = error;
        _retryOwed = false;

        IJobErrorHandling errorHandling = settings.ErrorHandling;

        if (errorHandling.HasSuppressError
            && errorHandling.SuppressError?.Invoke(exception) == true)
        {
            LogJobWasSuppressed(
                _context.Logger,
                _context.JobName,
                exception.GetType().Name,
                exception.Message);
            return;
        }

        int retryCount = errorHandling.RetryCount ?? JobErrorHandling.Default.RetryCount;

        // Track retry count. The scheduler decides whether to re-enqueue the job
        // based on FailedRetries < RetryCount.
        if (_context.FailedRetries < retryCount)
        {
            _context.FailedRetries++;
            _retryOwed = true;
            LogFailedRetryAttempts(
                _context.Logger,
                _context.JobName,
                _context.FailedRetries,
                retryCount,
                exception.GetType().Name,
                exception.Message);
            return;
        }

        // All retries exhausted — delegate to the registered error handler.
        // Returning normally means the global handler consumed the error and
        // the job continues; throwing means the configured action was applied
        // (abort job / stop all jobs / close application) and this job must stop.
        //
        // The handler receives the ORIGINAL exception: retry/suppress already see it,
        // and the wrapped JobException (with its ContextSnapshot) stays available as
        // IJobContext.LastError.
        //
        // A keyed (named) schedule registers its handler keyed: the job scope can resolve it
        // because the schedule key was stamped onto the merged JobSettings.
        //
        // Resolution is separated from handling: a handler whose *factory* throws cannot
        // apply the policy at all, so the job is aborted (same contract as a throwing
        // handler) but the failure is logged — otherwise the job just stops and nobody
        // learns that the configured action was silently bypassed.
        string? scheduleKey = (settings as JobSettings)?.ScheduleKey;

        // The run's scope is opened on the first execution (see EnsureExecutor). A failure
        // that happens before that — a throwing timing, a failed pause gate — still has to
        // apply the configured policy, so it gets a scope of its own for as long as the
        // handling takes.
        IServiceScope? transientScope = null;

        if (_executor is null)
        {
            transientScope = scopeFactory.CreateScope();
            _context.ServiceProvider = transientScope.ServiceProvider;
        }

        try
        {
            IJobErrorHandler? errorHandler;

            try
            {
                errorHandler = scheduleKey is null
                    ? _context.ServiceProvider.GetService<IJobErrorHandler>()
                    : _context.ServiceProvider.GetKeyedService<IJobErrorHandler>(scheduleKey);
            }
            catch (Exception ex)
            {
                LogErrorHandlerUnavailable(
                    _context.Logger,
                    _context.JobName,
                    ex.GetType().Name,
                    ex.Message);
                _abortedByError = true;
                return;
            }

            try
            {
                errorHandler?.HandleError(_context, exception);
            }
            catch
            {
                // DoHandleError always rethrows to signal "the configured action was applied".
                _abortedByError = true;
                return;
            }

            // The handler consumed the error and the job continues. The retry budget
            // belongs to one failure, so it is reset here: leaving it at RetryCount would
            // make every later failure skip its retries and go straight to the handler for
            // the rest of the slot's life.
            _context.FailedRetries = 0;
        }
        finally
        {
            if (transientScope is not null)
            {
                _context.ServiceProvider = NullJobServices.Instance;
                transientScope.Dispose();
            }
        }
    }


    [LoggerMessage(
        EventId = 401,
        Level = LogLevel.Warning,
        Message = "[{JobName}] the error: {Type} “{Error}” on job was suppressed to continue.")]
    static partial void LogJobWasSuppressed(ILogger logger, string jobName, string type, string error);

    [LoggerMessage(
        EventId = 402,
        Level = LogLevel.Warning,
        Message = "[{JobName}] {FailedRetryAttempts} out of {RetryCount} reps when the job failed due to an error: {Type} “{Error}”")]
    static partial void LogFailedRetryAttempts(
        ILogger logger, string jobName, int failedRetryAttempts, int retryCount, string type, string error);

    [LoggerMessage(
        EventId = 403,
        Level = LogLevel.Error,
        Message = "[{JobName}] the job error handler could not be resolved — the configured error policy was NOT applied: {Type} “{Error}”")]
    static partial void LogErrorHandlerUnavailable(ILogger logger, string jobName, string type, string error);

    public void Dispose() => Shutdown();
}
