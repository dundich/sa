namespace Sa.Media.FFmpeg.Services;

/// <summary>FFmpeg writes only to reserved siblings. Serialize the short publication step, never encoding.</summary>
internal readonly record struct FileCommand(string Arguments, StagedOutput First, StagedOutput? Second = null,
    StagedOutput? Overlap = null, bool RequireEqual = false)
{
    internal async Task<string> ExecuteAsync(IFFRawExecutor executor, DecodingErrorPolicy policy, TimeSpan? timeout, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        First.CheckDestination();
        Second?.CheckDestination();
        using var first = First.Reserve();
        using var second = Second?.Reserve();
        using var overlap = Overlap?.Reserve();
        var result = await executor.ExecuteCommandAsync(Arguments, throwOnError: true, timeout: timeout,
            cancellationToken: ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        if (result.ExitCode != 0) throw new ProcessExecutionResultException(result, Arguments);
        first.Validate(result.StandardError);
        second?.Validate(result.StandardError);
        overlap?.Validate(result.StandardError);
        OutputValidation.CheckDiagnostics(policy, result.StandardError);
        if (RequireEqual && overlap != null &&
            new FileInfo(first.TemporaryPath).Length != new FileInfo(overlap.TemporaryPath).Length)
        {
            throw new ProcessExecutionException(0, "The channels have different lengths at the output sample rate.");
        }

        await PublishAsync(first, second, ct).ConfigureAwait(false);
        return result.StandardError;
    }

    private static async Task PublishAsync(StagedOutput first, StagedOutput? second, CancellationToken ct)
    {
        // Acquire in a stable order even if another pair lists the same destinations in reverse.
        var lower = first.Destination;
        var upper = second?.Destination;
        if (upper != null)
        {
            int order = PublicationLock.Comparer.Compare(lower, upper);
            if (order == 0) throw new IOException("Channel destinations must be different.");
            if (order > 0) (lower, upper) = (upper, lower);
        }

        using var a = await PublicationLock.AcquireAsync(lower, ct).ConfigureAwait(false);
        using var b = upper is null ? null : await PublicationLock.AcquireAsync(upper, ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        // Keep both leases until commit or rollback finishes, even if cancellation arrives.
        if (second is null)
            first.Publish();
        else
            first.PublishPair(second);
    }
}
