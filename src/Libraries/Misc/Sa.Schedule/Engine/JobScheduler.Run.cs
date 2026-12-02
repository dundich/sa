namespace Sa.Schedule.Engine;

internal sealed partial class JobScheduler
{
    /// <summary>
    /// Processes a job slot on a queue reader: runs the slot's loop until it exits.
    /// </summary>
    private async Task RunJobAsync(IJobController controller, CancellationToken ct)
    {
        JobRunResult result;

        try
        {
            result = await _runner.RunAsync(controller, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // A normal stop: the token was cancelled while the slot was still waiting
            // on its initial delay or pause gate. No fault, no teardown to run.
            return;
        }
        catch (Exception ex)
        {
            // A fault outside the iteration loop (the job could not be constructed, a
            // custom IJobTiming threw, ...) must not be left to the queue's
            // faulted-item strategy alone: that drops the reader but keeps IsStarted
            // true over a dead slot. The controller is already shut down by the
            // runner's finally, so only the scheduler state is left to fix.
            if (_logger is not null)
            {
                JobSchedulerLog.LogSlotFaulted(_logger, JobId, controller.Index, ex);
            }

            AbortJob(faulted: true);
            return;
        }

        switch (result)
        {
            case JobRunResult.Finished:
                // The loop ended because there is no more work: the run-once job
                // completed, the schedule can never fire again (unsatisfiable cron),
                // or the error handling requested an abort. In every such case the
                // scheduler must reflect the stopped state and release the slot
                // readers — otherwise IsStarted would stay true over a dead job.
                if (!controller.AbortedByError && _isRunOnce)
                {
                    lock (_lock)
                    {
                        // A naturally completed run-once is consumed permanently:
                        // per the RunOnce contract the job must not start again.
                        _runOnceCompleted = true;
                    }
                }

                AbortJob();
                break;

            case JobRunResult.Faulted:
                // A fault is not a natural completion, so the RunOnce budget stays
                // intact and the job can be started again once the cause is fixed.
                // The slot is still torn down: the queue's faulted-item strategy alone
                // would leave IsStarted true over a dead slot.
                AbortJob(faulted: true);
                break;

            default:
                // Stopped: the caller cancelled the token. Normally Stop/Dispose already
                // moved the scheduler to the stopped state and this is a no-op. If it is
                // still marked started, the run ended because the caller's own token (for
                // example the host's startup token) was cancelled — reflect that in the
                // state as well.
                if (ct.IsCancellationRequested)
                {
                    AbortJob();
                }
                break;
        }
    }

    /// <summary>
    /// Stops the whole job after its loop ended on its own (run-once completed,
    /// unsatisfiable schedule) or after its error handling requested an abort:
    /// interrupts the running iterations, force-cancels all readers, and marks
    /// the job as stopped. The queue stays active, so the job can be started
    /// again with <see cref="StartAsync"/> (unless it was a RunOnce job, which
    /// refuses to run again).
    /// </summary>
    /// <param name="faulted">
    /// <see langword="true"/> when the loop ended because a slot faulted rather than
    /// because it ran out of work. The distinction matters in two places: while a start
    /// is in flight (a fault fails that start, a normal completion does not) and for a
    /// RunOnce job (only a normal completion consumes its single run).
    /// </param>
    private void AbortJob(bool faulted = false)
    {
        CancellationTokenSource stoppingTokenSource;

        lock (_lock)
        {
            if (_disposed) return;

            // A Start() is still spawning slots: the brand-new source must not be
            // cancelled out from under it. Record the end instead — Start()'s
            // completion consumes it, so IsStarted never reports a dead job.
            if (_started is null)
            {
                _jobEndedDuringStart = true;
                if (faulted)
                {
                    _faultedDuringStart = true;
                }
                return;
            }

            // Only interrupt a job that is actually running. After a Stop there is
            // nothing left to tear down.
            if (!_started.GetValueOrDefault()) return;

            _started = false;

            // Read under the lock: Start() replaces this field, and cancelling
            // a stale read could hit a just-created source.
            stoppingTokenSource = _stoppingTokenSource;
        }

        try
        {
            stoppingTokenSource.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // ignore
        }

        // Fire and forget: this runs on a queue reader thread, and
        // ForceCancelReadersAsync waits for every reader — including this one —
        // so it must not be awaited here.
        _ = Task.Run(async () =>
        {
            try
            {
                await _queue.ForceCancelReadersAsync();
            }
            catch
            {
                // The queue may already be disposed
            }
        });
    }

}
