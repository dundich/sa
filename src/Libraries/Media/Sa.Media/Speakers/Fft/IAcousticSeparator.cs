namespace Sa.Media.Speakers.Fft;

/// <summary>Separates two voices in a mono WAV into aligned Float64 WAVs, lower pitch first.</summary>
public interface IAcousticSeparator
{
    /// <summary>Creates two new files at the input sample rate. Existing files are preserved.</summary>
    Task SeparateAsync(string inputPath, string firstPath, string secondPath, CancellationToken cancellationToken);

    /// <summary>
    /// Leaves the three streams open. A non-seekable input is spooled to disk.
    /// Streams must support synchronous block I/O. Discard partial output on failure.
    /// </summary>
    Task SeparateAsync(Stream input, Stream first, Stream second, CancellationToken cancellationToken);
}
