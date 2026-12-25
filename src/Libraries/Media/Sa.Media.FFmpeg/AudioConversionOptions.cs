namespace Sa.Media.FFmpeg;

/// <summary>Container and audio encoding for file and stream conversion.</summary>
public enum AudioOutputFormat
{
    /// <summary>WAV with signed 16-bit PCM.</summary>
    WavS16Le,
    /// <summary>WAV with signed 32-bit PCM.</summary>
    WavS32Le,
    /// <summary>WAV with floating-point PCM.</summary>
    WavF32Le,
    /// <summary>Headerless signed 16-bit PCM.</summary>
    RawS16Le,
    /// <summary>Headerless floating-point PCM.</summary>
    RawF32Le,
    /// <summary>MP3 encoded by libmp3lame at 128 kbps.</summary>
    Mp3,
    /// <summary>Ogg with Vorbis audio.</summary>
    OggVorbis,
    /// <summary>Ogg with Opus audio.</summary>
    OggOpus
}

/// <summary>Controls how FFmpeg handles decoding errors.</summary>
public enum DecodingErrorPolicy
{
    /// <summary>Stop on decoding errors.</summary>
    Strict,
    /// <summary>Allow FFmpeg to recover usable audio. Empty output still fails.</summary>
    BestEffort
}

/// <summary>Audio settings shared by file and stream conversions.</summary>
public sealed record AudioConversionOptions
{
    /// <summary>Defaults to 16 kHz for PCM and MP3. Ogg lets the encoder choose the rate.</summary>
    public AudioConversionOptions(AudioOutputFormat format = AudioOutputFormat.WavS16Le)
    {
        Format = format;
        SampleRate = format is AudioOutputFormat.OggOpus or AudioOutputFormat.OggVorbis ? null : 16000;
    }

    /// <summary>Container and codec, independent of the file extension.</summary>
    public AudioOutputFormat Format { get; }

    /// <summary>Positive sample rate in Hz. Null omits resampling instructions.</summary>
    public int? SampleRate { get; init; }

    /// <summary>Positive output channel count. Null keeps the input layout where supported.</summary>
    public ushort? Channels { get; init; }

    /// <summary>Stop on decoding errors unless recovery is explicitly requested.</summary>
    public DecodingErrorPolicy DecodingErrorPolicy { get; init; }

    /// <summary>Command timeout override. Null uses the configured default.</summary>
    public TimeSpan? Timeout { get; init; }

    internal (string Codec, string Muxer) GetEncoding()
    {
        if (SampleRate is <= 0) throw new ArgumentOutOfRangeException(nameof(SampleRate));
        if (Channels is 0) throw new ArgumentOutOfRangeException(nameof(Channels));
        return Format switch
        {
            AudioOutputFormat.WavS16Le => ("pcm_s16le", "wav"),
            AudioOutputFormat.WavS32Le => ("pcm_s32le", "wav"),
            AudioOutputFormat.WavF32Le => ("pcm_f32le", "wav"),
            AudioOutputFormat.RawS16Le => ("pcm_s16le", "s16le"),
            AudioOutputFormat.RawF32Le => ("pcm_f32le", "f32le"),
            AudioOutputFormat.Mp3 => ("libmp3lame", "mp3"),
            AudioOutputFormat.OggVorbis => ("libvorbis", "ogg"),
            AudioOutputFormat.OggOpus => ("libopus", "ogg"),
            _ => throw new ArgumentOutOfRangeException(nameof(Format))
        };
    }
}

/// <summary>Published file and diagnostics from a successful conversion.</summary>
/// <param name="OutputPath">Absolute path after resolving the configured writable directory.</param>
/// <param name="StandardError">Captured FFmpeg diagnostics.</param>
public sealed record FileConversionResult(string OutputPath, string StandardError);
