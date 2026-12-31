namespace Sa.Media.Speakers;

/// <summary>
/// Separates a mono WAV into two aligned Float64 WAVs at the rate in the input header.
/// FFT puts the lower voice first. The ONNX separator uses arbitrary track order.
/// </summary>
public interface ISpeakerSeparator
{
    /// <summary>Creates two new files at the input sample rate. Existing files are preserved.</summary>
    Task SeparateAsync(string inputPath, string firstPath, string secondPath, CancellationToken cancellationToken);

    /// <summary>
    /// Reads a WAV at the current position and leaves all streams open. A non-seekable input is spooled to disk.
    /// Streams must support synchronous block I/O. Discard partial output on failure.
    /// </summary>
    Task SeparateAsync(Stream input, Stream first, Stream second, CancellationToken cancellationToken);
}
