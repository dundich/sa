namespace Sa.Schedule.Engine;

internal sealed partial class JobScheduler
{
    // CancelAsync marks the source cancelled before returning but dispatches callbacks
    // outside the scheduler lock. Concurrent stop/dispose must await the same callbacks.
    private Task? _cancellation;

    private Task _stop = Task.CompletedTask;

    public Task StopAsync(CancellationToken cancellationToken = default)
    {
        Task stop;
        lock (_lock)
        {
            if (_disposed) return Task.CompletedTask;
            if (_started is null)
            {
                _stopRequested = true;
                return Task.CompletedTask;
            }
            // Lifetime cancellation can mark the job stopped before its final scope is released.
            if (_started == true || (!_stopping && _cancellation is null && !_queue.IsIdle()))
            {
                _started = false;
                _stopping = true;
                stop = _stop = StopCoreAsync(_cancellation ??= _stoppingTokenSource.CancelAsync());
            }
            else
            {
                stop = _stopping ? _stop : Task.CompletedTask;
            }
        }

        return cancellationToken.CanBeCanceled ? WaitForStopAsync(stop, cancellationToken) : stop;
    }

    private static async Task WaitForStopAsync(Task stop, CancellationToken cancellationToken)
    {
        try
        {
            await stop.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            _ = stop.ContinueWith(static task => _ = task.Exception, CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
            throw;
        }
    }

    private async Task StopCoreAsync(Task cancellation)
    {
        try
        {
            await DrainAsync(cancellation).ConfigureAwait(false);
        }
        catch (ObjectDisposedException) when (_disposed)
        {
            // Concurrent disposal owns the remaining teardown.
        }
        finally
        {
            lock (_lock) _stopping = false;
        }
    }

    private async Task DrainAsync(Task cancellation)
    {
        using var deadline = new CancellationTokenSource(_shutdownTimeout);
        var drain = Task.WhenAll(cancellation, _queue.WaitForIdleAsync(cancellationToken: deadline.Token));
        try
        {
            await drain.WaitAsync(deadline.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested)
        {
            // The caller can stop waiting, but an eventual callback fault must be observed.
            _ = drain.ContinueWith(static task => _ = task.Exception, CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
        }
    }

    private Task? BeginDispose()
    {
        lock (_lock)
        {
            if (_disposed) return null;
            _disposed = true;
            return _cancellation ??= _stoppingTokenSource.CancelAsync();
        }
    }

    public void Dispose()
    {
        if (BeginDispose() is not { } cancellation) return;
        List<Exception>? exceptions = null;
        try
        {
#pragma warning disable S4462 // synchronous Dispose waits only until the configured deadline
            DrainAsync(cancellation).GetAwaiter().GetResult();
#pragma warning restore S4462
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

        ReleaseSource(cancellation);
        ThrowIfAny(exceptions);
    }

    public async ValueTask DisposeAsync()
    {
        if (BeginDispose() is not { } cancellation) return;
        List<Exception>? exceptions = null;
        try
        {
            await DrainAsync(cancellation).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            (exceptions ??= []).Add(ex);
        }

        ShutdownControllers(ref exceptions);
        try
        {
            await _queue.DisposeAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            (exceptions ??= []).Add(ex);
        }

        ReleaseSource(cancellation);
        ThrowIfAny(exceptions);
    }

    private void ReleaseSource(Task cancellation)
    {
        if (cancellation.IsCompleted)
        {
            _stoppingTokenSource.Dispose();
            return;
        }

        // A callback outlived the deadline. Dispose the linked source only after it exits.
        _ = cancellation.ContinueWith(static (_, state) => ((CancellationTokenSource)(state ?? throw new InvalidOperationException("Missing callback state."))).Dispose(),
            _stoppingTokenSource, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
    }

    private void ShutdownControllers(ref List<Exception>? exceptions)
    {
        // A timeout cannot transfer ownership of a live scope. The runner releases it
        // in finally. Slots that never ran have not opened a scope.
        if (!_queue.IsIdle()) return;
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
