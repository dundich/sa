namespace Sa.Media.FFmpeg.Services;

/// <summary>FFmpeg writes only to reserved siblings. Serialize the short publication step, never encoding.</summary>
internal readonly record struct FileCommand(string Arguments, StagedOutput First, StagedOutput? Second = null)
{
    private static readonly Lock Publication = new();

    internal async Task<string> ExecuteAsync(IFFRawExecutor executor, TimeSpan? timeout, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        First.CheckDestination();
        Second?.CheckDestination();
        using var first = First.Reserve();
        using var second = Second?.Reserve();
        var result = await executor.ExecuteCommandAsync(Arguments, throwOnError: true, timeout: timeout,
            cancellationToken: ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        if (result.ExitCode != 0) throw new ProcessExecutionResultException(result, Arguments);
        first.Validate(result.StandardError);
        second?.Validate(result.StandardError);

        lock (Publication)
        {
            ct.ThrowIfCancellationRequested();
            // After this point finish publishing or rolling back even if cancellation arrives.
            if (second is null)
                first.Publish();
            else
                first.PublishPair(second);
        }

        return result.StandardError;
    }
}
