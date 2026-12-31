namespace Sa.Media.Echo;

/// <summary>Suppresses cross-feed in a stereo WAV, preserving its sample rate and writing stereo PCM16.</summary>
public interface IEchoSeparator
{
    /// <summary>Writes a different file. A null output selects a sibling ending in _linear.wav or _aggressive.wav.</summary>
    Task SeparateAsync(string inputPath, string? outputPath, CancellationToken cancellationToken);

    /// <summary>
    /// Reads and writes from the current positions and leaves both streams open.
    /// Non-seekable input is spooled to disk. Discard partial output on failure.
    /// </summary>
    Task SeparateAsync(Stream input, Stream output, CancellationToken cancellationToken);
}
