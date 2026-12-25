namespace Sa.Media.FFmpeg.Services;

internal static class AvailabilityCheck
{
    internal static async Task<FFmpegAvailability> RunAsync(FFmpegClient client, TimeSpan timeout, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var encoder = CheckAsync("ffmpeg", () => client.Encoder.Raw, timeout, ct);
        var probe = CheckAsync("ffprobe", () => client.Probe.Raw, timeout, ct);
        var tools = await Task.WhenAll(encoder, probe).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        return new FFmpegAvailability(tools[0], tools[1]);
    }

    private static async Task<ToolAvailability> CheckAsync(string name, Func<IFFRawExecutor> resolve,
        TimeSpan timeout, CancellationToken ct)
    {
        string? path = null;
        try
        {
            var raw = resolve();
            path = raw.ExecutablePath;
            var result = await ProcessDeadline.RunAsync(timeout,
                token => raw.ExecuteAsync(["-version"], throwOnError: true, timeout: Timeout.InfiniteTimeSpan,
                    cancellationToken: token), () => name, ct).ConfigureAwait(false);
            if (result.ExitCode != 0) throw new ProcessExecutionResultException(result);
            return new ToolAvailability(path, ParseVersion(name, result.StandardOutput), null);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or
            ProcessExecutionException or TimeoutException or ProcessQueueFullException or NotSupportedException)
        {
            ct.ThrowIfCancellationRequested();
            return new ToolAvailability(path, null, error);
        }
    }

    private static string ParseVersion(string name, string output)
    {
        using var reader = new StringReader(output);
        var parts = reader.ReadLine()?.Split(' ', 4, StringSplitOptions.RemoveEmptyEntries);
        if (parts is not [_, "version", _, ..] || !string.Equals(parts[0], name, StringComparison.OrdinalIgnoreCase))
            throw new OutputValidationException($"Expected a {name} version banner.");
        return parts[2];
    }
}
