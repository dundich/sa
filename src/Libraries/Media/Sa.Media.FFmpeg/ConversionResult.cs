namespace Sa.Media.FFmpeg;

/// <summary>Successful conversion, including queue wait and final output handling.</summary>
/// <param name="Format">Requested output encoding.</param>
/// <param name="BytesWritten">Encoded bytes delivered by this call, including any container headers.</param>
/// <param name="Elapsed">Wall time including queuing, execution and output handling.</param>
/// <param name="StandardError">Bounded diagnostic tail from FFmpeg.</param>
public record ConversionResult(AudioOutputFormat Format, long BytesWritten, TimeSpan Elapsed, string StandardError);

/// <summary>Successful file conversion. OutputPath is the absolute published path.</summary>
public sealed record FileConversionResult(string OutputPath, AudioOutputFormat Format, long BytesWritten,
    TimeSpan Elapsed, string StandardError) : ConversionResult(Format, BytesWritten, Elapsed, StandardError);
