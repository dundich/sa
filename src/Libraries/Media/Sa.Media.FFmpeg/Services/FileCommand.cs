namespace Sa.Media.FFmpeg.Services;

/// <summary>FFmpeg writes only to reserved siblings. Serialize the short publication step, never encoding.</summary>
internal readonly record struct FileCommand(string Arguments, StagedOutput First, StagedOutput? Second = null,
    StagedOutput? Overlap = null, bool RequireEqual = false)
{
    internal Task<(string Diagnostics, long Size)> ExecuteAsync(IFFRawExecutor executor, DecodingErrorPolicy policy,
        TimeSpan? timeout, CancellationToken ct)
    {
        string arguments = Arguments;
        return ExecuteCoreAsync(() => EncodeAsync(executor, arguments, timeout, ct), policy, ct);
    }

    internal Task<(string Diagnostics, long Size)> ExecuteAsync(FFRawExecutor executor, Stream? input,
        DecodingErrorPolicy policy, TimeSpan? timeout, CancellationToken ct)
    {
        if (input is null) return ExecuteAsync(executor, policy, timeout, ct);
        string arguments = Arguments;
        return ExecuteCoreAsync(() => executor.ExecutePipeAsync(arguments, input,
            static (output, token) => output.CopyToAsync(Stream.Null, token), timeout, ct), policy, ct);
    }

    private async Task<(string Diagnostics, long Size)> ExecuteCoreAsync(Func<Task<string>> encode,
        DecodingErrorPolicy policy, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        First.CheckDestination();
        Second?.CheckDestination();
        using var first = First.Reserve();
        using var second = Second?.Reserve();
        using var overlap = Overlap?.Reserve();
        string diagnostics = await encode().ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        long size = first.Validate(diagnostics);
        second?.Validate(diagnostics);
        long? overlapSize = overlap?.Validate(diagnostics);
        OutputValidation.CheckDiagnostics(policy, diagnostics);
        if (RequireEqual && size != overlapSize)
        {
            throw new OutputValidationException("The channels have different lengths at the output sample rate.");
        }

        await PublishAsync(first, second, ct).ConfigureAwait(false);
        return (diagnostics, size);
    }

    private static async Task<string> EncodeAsync(IFFRawExecutor executor, string arguments, TimeSpan? timeout, CancellationToken ct)
    {
        var result = await executor.ExecuteCommandAsync(arguments, throwOnError: true, timeout: timeout,
            cancellationToken: ct).ConfigureAwait(false);
        if (result.ExitCode != 0) throw new ProcessExecutionResultException(result, arguments);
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
