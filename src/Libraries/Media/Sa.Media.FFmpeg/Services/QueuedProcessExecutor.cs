using System.Diagnostics;

namespace Sa.Media.FFmpeg.Services;

/// <summary>One gate per binary role, shared by all raw and typed commands of a factory.</summary>
[System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "CA1001", Justification = "Client lifetime gate never creates a wait handle and must outlive all waiters.")]
internal sealed class QueuedProcessExecutor(IProcessExecutor inner, string role, int capacity, FFmpegOptions options)
    : IProcessExecutor
{
    // Never dispose a semaphore under a waiter. These gates have the lifetime of the client.
    private readonly SemaphoreSlim _slots = new(capacity, capacity);
    private int _waiting;

    public Task<int> ExecuteAsync(ProcessStartInfo startInfo,
        Action<string>? outputDataReceived = null, Action<string>? errorDataReceived = null,
        TimeSpan? timeout = null, CancellationToken cancellationToken = default)
        => RunAsync(() => inner.ExecuteAsync(startInfo, outputDataReceived, errorDataReceived, timeout, cancellationToken),
            cancellationToken);

    public Task<string> ExecuteStdOutAsync(ProcessStartInfo startInfo, Stream inputStream,
        Func<Stream, CancellationToken, Task> onOutput, TimeSpan? timeout = null,
        CancellationToken cancellationToken = default)
        => RunAsync(() => inner.ExecuteStdOutAsync(startInfo, inputStream, onOutput, timeout, cancellationToken),
            cancellationToken);

    private async Task<T> RunAsync<T>(Func<Task<T>> run, CancellationToken cancellationToken)
    {
        if (!_slots.Wait(0, cancellationToken))
            await EnqueueAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            return await run().ConfigureAwait(false);
        }
        finally
        {
            _slots.Release();
        }
    }

    private async Task EnqueueAsync(CancellationToken cancellationToken)
    {
        int waiting = Interlocked.Increment(ref _waiting);
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (waiting > options.MaxQueuedProcesses)
                throw new ProcessQueueFullException($"{role} queue full ({options.MaxQueuedProcesses} waiting, limit {capacity} running).");

            if (!await _slots.WaitAsync(options.QueueTimeout, cancellationToken).ConfigureAwait(false))
            {
                cancellationToken.ThrowIfCancellationRequested();
                throw new ProcessQueueTimeoutException($"Waited {options.QueueTimeout} for a {role} process slot (limit {capacity}).");
            }
        }
        finally
        {
            Interlocked.Decrement(ref _waiting);
        }
    }
}
