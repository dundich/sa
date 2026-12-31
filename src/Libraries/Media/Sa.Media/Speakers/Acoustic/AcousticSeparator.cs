using Microsoft.Extensions.Options;
using Sa.Media.Speakers.Fft;

namespace Sa.Media.Speakers.Acoustic;

/// <summary>Offline separation of two voices using the default <see cref="FftOptions"/>.</summary>
public static class AcousticSeparator
{
    private static readonly FftSeparator Default = new(Options.Create(new FftOptions()));

    /// <summary>Creates two new time-aligned Float64 mono WAV files at the input rate.</summary>
    public static Task SeparateAsync(string inputPath, string firstPath, string secondPath, CancellationToken cancellationToken)
        => Default.SeparateAsync(inputPath, firstPath, secondPath, cancellationToken);

    /// <summary>
    /// Reads a mono WAV, spooling non-seekable input to disk. Streams stay open and must support
    /// synchronous block I/O. Discard partial output on error. Track order depends on pitch.
    /// </summary>
    public static Task SeparateAsync(Stream input, Stream first, Stream second, CancellationToken cancellationToken)
        => Default.SeparateAsync(input, first, second, cancellationToken);
}
