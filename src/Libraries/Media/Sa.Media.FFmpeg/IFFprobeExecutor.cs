namespace Sa.Media.FFmpeg;

/// <summary>Inspect the first audio stream and its container in one FFprobe invocation.</summary>
public interface IFFprobeExecutor
{
    /// <summary>Raw FFprobe commands.</summary>
    IFFRawExecutor Raw { get; }

#pragma warning disable RS0026 // Both source types ship together with the same optional timeout and cancellation.
    /// <summary>Inspect a local file. Missing audio or invalid JSON raises OutputValidationException.</summary>
    Task<AudioInfo> GetAudioInfoAsync(string filePath, TimeSpan? timeout = null, CancellationToken cancellationToken = default);

    /// <summary>Inspect a readable stream from its current position. The caller retains ownership.</summary>
    Task<AudioInfo> GetAudioInfoAsync(Stream audioStream, string inputFormat, TimeSpan? timeout = null,
        CancellationToken cancellationToken = default);
#pragma warning restore RS0026
}
