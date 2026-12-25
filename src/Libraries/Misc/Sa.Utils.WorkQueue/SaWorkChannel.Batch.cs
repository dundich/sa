namespace Sa.Utils.WorkQueue;

public sealed partial class SaWorkChannel<TInput, TResult>
{
    private sealed class BatchRequest(TInput input, CancellationToken caller) : Request(input, caller)
    {
        internal Task? Admission { get; private set; }

        internal ValueTask<bool> ShareAdmission(ValueTask<bool> write)
        {
            if (write.IsCompletedSuccessfully) return write;
            // Consume a suspended ValueTask only once. The submitting loop and
            // the result task can then both observe the same admission.
            var pending = write.AsTask();
            Admission = pending;
            return new ValueTask<bool>(pending);
        }
    }

    /// <inheritdoc/>
    public Task<TResult[]> ExecuteManyAsync(ReadOnlyMemory<TInput> inputs, TimeSpan? startTimeout = null,
        CancellationToken cancellationToken = default)
    {
        ValidateStartTimeout(startTimeout);
        return ExecuteManyCoreAsync(inputs, startTimeout, cancellationToken);
    }

    private async Task<TResult[]> ExecuteManyCoreAsync(ReadOnlyMemory<TInput> inputs, TimeSpan? startTimeout,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!IsEnabled) throw new InvalidOperationException("The work queue has stopped.");
        if (inputs.IsEmpty) return [];

        var requests = new BatchRequest[inputs.Length];
        var results = new Task<TResult>[inputs.Length];
        int submitted = 0;
        try
        {
            for (int i = 0; i < inputs.Length; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var request = new BatchRequest(inputs.Span[i], cancellationToken);
                requests[i] = request;
                results[i] = Submit(request, startTimeout, cancellationToken);
                submitted++;
                if (request.Admission is { } admission)
                {
                    // On failure the result translates linked-token cancellation
                    // into the caller's token, a start timeout or shutdown.
                    await admission.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
                    if (!admission.IsCompletedSuccessfully) await results[i].ConfigureAwait(false);
                }
            }
        }
        catch
        {
            // Do not strand accepted requests in a paused pool on partial rejection.
            // A reader that already claimed its input must finish using it first.
            for (int i = 0; i < submitted; i++) requests[i].StopWaiting();
            for (int i = 0; i < submitted; i++)
                await ((Task)results[i]).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            cancellationToken.ThrowIfCancellationRequested();
            throw;
        }

        return await Task.WhenAll(results).ConfigureAwait(false);
    }
}
