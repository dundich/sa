namespace Sa.Media.FFmpeg;

/// <summary>First audio stream and its container, reported by a single FFprobe command.</summary>
/// <param name="Channels">Audio channel count, if reported.</param>
/// <param name="SampleRate">Samples per second per channel, if reported.</param>
public sealed record AudioInfo(int? Channels, int? SampleRate)
{
    /// <summary>Audio duration, falling back to the container duration when available.</summary>
    public TimeSpan? Duration { get; init; }

    /// <summary>Container format names as reported by FFprobe.</summary>
    public string? FormatName { get; init; }

    /// <summary>Audio codec identifier.</summary>
    public string? CodecName { get; init; }

    /// <summary>Decoded sample format, for example s16 or fltp.</summary>
    public string? SampleFormat { get; init; }

    /// <summary>Significant bits per sample, when known.</summary>
    public int? BitsPerSample { get; init; }

    /// <summary>Audio bit rate, falling back to the container bit rate, in bits per second.</summary>
    public long? BitRate { get; init; }

    /// <summary>Container size in bytes. Often unavailable on a pipe.</summary>
    public long? SizeBytes { get; init; }
}
