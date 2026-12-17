namespace Sa.Schedule.Engine;

internal sealed partial class JobScheduler
{
    public async Task StopAsync()
    {
        CancellationTokenSource stoppingTokenSource;
        bool? started;

        lock (_lock)
        {
            if (_disposed) return;

            started = _started;

            if (started is null)
            {
                // A Start() is in flight — the job has not settled yet, but the
                // stop request must not be lost: Start()'s completion sees the
                // flag and cancels itself.
                _stopRequested = true;
                return;
            }

            if (!started.Value) return;

            // Cancelled under the lock on purpose: this closes the race with Dispose(),
            // which disposes the same source outside the lock — Cancel() on a disposed
            // source throws ObjectDisposedException. System.Threading.Lock is reentrant,
            // so a callback cannot deadlock on this lock from the same thread.
            stoppingTokenSource = _stoppingTokenSource;
            stoppingTokenSource.Cancel();
            _started = false;
        }

        using var timeoutCts = new CancellationTokenSource(_shutdownTimeout);

        try
        {
            await _queue.WaitForIdleAsync(cancellationToken: timeoutCts.Token);
        }
        catch (OperationCanceledException)
        {
            // Timeout or cancellation — jobs didn't finish within the shutdown timeout
        }
    }

    public void Dispose()
    {
        CancellationTokenSource ctsStopping;

        lock (_lock)
        {
            if (_disposed) return;
            _disposed = true;
            ctsStopping = _stoppingTokenSource;
        }

        List<Exception>? exceptions = null;

        try
        {
            ctsStopping.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // ignore
        }
        catch (Exception ex)
        {
            (exceptions ??= []).Add(ex);
        }

        // Give in-flight iterations a bounded chance to observe the cancellation
        // and unwind on their own — their runners shut the controllers down as
        // they exit. Only the leftovers get their DI scope force-disposed by
        // ShutdownControllers below, so a cooperative iteration is never
        // used-after-dispose.
        using var timeoutCts = new CancellationTokenSource(_shutdownTimeout);

        try
        {
            // Stop() is synchronous and the wait is bounded by timeoutCts, so this block cannot
            // outlive the shutdown timeout.
#pragma warning disable S4462 // synchronous Stop() with a bounded wait
            _queue.WaitForIdleAsync(cancellationToken: timeoutCts.Token)
                .GetAwaiter().GetResult();
#pragma warning restore S4462
        }
        catch (OperationCanceledException)
        {
            // Timeout — this iteration ignores cancellation; force-dispose below
        }
        catch (Exception ex)
        {
            (exceptions ??= []).Add(ex);
        }

        ShutdownControllers(ref exceptions);

        try
        {
            _queue.Dispose();
        }
        catch (Exception ex)
        {
            (exceptions ??= []).Add(ex);
        }

        try
        {
            ctsStopping.Dispose();
        }
        catch (Exception ex)
        {
            (exceptions ??= []).Add(ex);
        }

        ThrowIfAny(exceptions);
    }

    public async ValueTask DisposeAsync()
    {
        CancellationTokenSource ctsStopping;

        lock (_lock)
        {
            if (_disposed) return;
            _disposed = true;
            ctsStopping = _stoppingTokenSource;
        }

        List<Exception>? exceptions = null;

        // Cancelling wakes slots parked on the pause gate and interrupts
        // running iterations; without it the controllers would never be
        // released (and their DI scopes would leak).
        try
        {
            await ctsStopping.CancelAsync();
        }
        catch (ObjectDisposedException)
        {
            // ignore
        }
        catch (Exception ex)
        {
            (exceptions ??= []).Add(ex);
        }

        // Drain before tearing the scopes down: after the cancellation lands the
        // runners unwind on their own and each disposes its controller (and DI
        // scope) in its finally. Waiting here (bounded by the shutdown timeout)
        // means a cooperative iteration finishes inside a live scope instead of
        // having it disposed from underneath it by ShutdownControllers.
        using var timeoutCts = new CancellationTokenSource(_shutdownTimeout);

        try
        {
            await _queue.WaitForIdleAsync(cancellationToken: timeoutCts.Token);
        }
        catch (OperationCanceledException)
        {
            // Timeout — this iteration ignores cancellation; force-dispose below
        }
        catch (Exception ex)
        {
            (exceptions ??= []).Add(ex);
        }

        ShutdownControllers(ref exceptions);

        try
        {
            await _queue.DisposeAsync();
        }
        catch (Exception ex)
        {
            (exceptions ??= []).Add(ex);
        }

        try
        {
            ctsStopping.Dispose();
        }
        catch (Exception ex)
        {
            (exceptions ??= []).Add(ex);
        }

        ThrowIfAny(exceptions);
    }

    private void ShutdownControllers(ref List<Exception>? exceptions)
    {
        IReadOnlyList<IJobController> controllers;

        lock (_lock)
        {
            controllers = _jobControllers;
        }

        ShutdownControllers(controllers, ref exceptions);
    }

    private static void ThrowIfAny(List<Exception>? exceptions)
    {
        if (exceptions is { Count: > 0 })
        {
            throw new AggregateException("One or more job resources failed to dispose.", exceptions);
        }
    }
}
