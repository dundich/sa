namespace Sa.Media.FFmpeg;

/// <summary>Options for PCM S16 LE channel operations. A null sample rate preserves the source rate.</summary>
public record ChannelOptions
{
    /// <summary>Positive target sample rate in Hz.</summary>
    public int? SampleRate { get; init; }

    /// <summary>Replace existing files after validation.</summary>
    public bool Overwrite { get; init; } = true;

    /// <summary>A positive split timeout covers both probing and conversion.</summary>
    public TimeSpan? Timeout { get; init; }

    internal void Validate()
    {
        if (SampleRate is <= 0) throw new ArgumentOutOfRangeException(nameof(SampleRate));
    }
}

/// <summary>Split output naming and encoding settings.</summary>
public sealed record SplitOptions : ChannelOptions
{
    /// <summary>Inserted before the channel number and file extension.</summary>
    public string ChannelSuffix { get; init; } = "_channel_";
}

/// <summary>Split and join PCM S16 LE WAV files.</summary>
public interface IPcmS16LeChannelManipulator
{
    /// <summary>Validate both channels first. On failure publishing the second, attempt to restore the first.</summary>
    Task<IReadOnlyList<string>> SplitAsync(string inputFileName, string outputFileName,
        SplitOptions? options = null, CancellationToken cancellationToken = default);

    /// <summary>Merge two inputs into one stereo WAV and return its absolute path.</summary>
    Task<string> JoinAsync(string leftFileName, string rightFileName, string outputFileName,
        ChannelOptions? options = null, CancellationToken cancellationToken = default);
}
