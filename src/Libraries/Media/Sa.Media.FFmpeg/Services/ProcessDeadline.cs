namespace Sa.Media.FFmpeg.Services;

internal static class ProcessDeadline
{
    // Largest whole-second delay supported by the runtime timer.
    internal const int MaxSeconds = (int)((uint.MaxValue - 1) / 1000);

    internal static Task<T> RunAsync<T>(TimeSpan? timeout, Func<CancellationToken, Task<T>> run,
        Func<string> describe, CancellationToken cancellationToken)
    {
        if (timeout is { } delay && delay < TimeSpan.Zero && delay != Timeout.InfiniteTimeSpan)
            throw new ArgumentOutOfRangeException(nameof(timeout));

        return RunCoreAsync(timeout, run, describe, cancellationToken);
    }

    private static async Task<T> RunCoreAsync<T>(TimeSpan? timeout, Func<CancellationToken, Task<T>> run,
        Func<string> describe, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        // Construct the timer before starting a process. A failure during cleanup must never
        // be mistaken for an expired deadline, so keep the shutdown signal separate.
        using var timer = timeout is { } t && t > TimeSpan.Zero ? new CancellationTokenSource(t) : null;
        using var linked = timer is null ? null : CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timer.Token);
        var token = linked?.Token ?? cancellationToken;
        try
        {
            // The operation checks its token at the commit point. A late cancellation must
            // not report a failure after output files have already been published.
            return await run(token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            cancellationToken.ThrowIfCancellationRequested();
            throw;
        }
        catch (OperationCanceledException ex) when (timer?.IsCancellationRequested == true)
        {
            throw new ProcessTimeoutException($"Process execution timed out after {timeout}: {describe()}", ex);
        }
    }
}
