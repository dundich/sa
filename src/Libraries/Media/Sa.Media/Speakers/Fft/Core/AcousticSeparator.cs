using Microsoft.Extensions.Options;
using Sa.Media.Speakers.Shared;

namespace Sa.Media.Speakers.Fft.Core;

/// <summary>Offline separation of two voices with distinct pitch ranges, using only the supplied audio.</summary>
internal sealed class AcousticSeparator : ISpeakerSeparator
{
    private readonly FftOptions _options;
    private readonly Action<SampleSource, TrackWriter, CancellationToken> _process;

    /// <summary>Validates and snapshots one profile. Concurrent calls use independent audio buffers.</summary>
    /// <exception cref="OptionsValidationException">A setting is outside the ranges documented in <see cref="Setup"/>.</exception>
    public AcousticSeparator(IOptions<FftOptions> options)
    {
        ArgumentNullException.ThrowIfNull(options);
        _options = options.Value.Snapshot();
        _process = Process;
    }

    /// <summary>Creates two new time-aligned Float64 mono WAV files at the input rate.</summary>
    public Task SeparateAsync(string inputPath, string firstPath, string secondPath, CancellationToken cancellationToken)
        => SeparationIO.SeparateAsync(inputPath, firstPath, secondPath, _process, null, cancellationToken);

    /// <summary>
    /// Reads a mono WAV, spooling non-seekable input to disk. Streams stay open and must support
    /// synchronous block I/O. Discard partial output on error. Track order depends on pitch.
    /// </summary>
    public Task SeparateAsync(Stream input, Stream first, Stream second, CancellationToken cancellationToken)
        => SeparationIO.SeparateAsync(input, first, second, _process, null, cancellationToken);

    private void Process(SampleSource source, TrackWriter writer, CancellationToken cancellationToken)
    {
        using var input = new AnalysisSource(source);
        var spectrum = new Spectrum();
        var detector = new PitchDetector(spectrum, _options);
        var frames = new VoiceFrame[(input.Length + Spectrum.Hop - 1) / Spectrum.Hop];
        var features = _options.TimbreWeight > 0 ? new sbyte[checked(frames.Length * VoicePrint.Bands)] : [];
        for (int i = 0; i < frames.Length; ++i)
        {
            cancellationToken.ThrowIfCancellationRequested();
            frames[i] = detector.Measure(input, i * Spectrum.Hop + Spectrum.Hop / 2);
            if (features.Length > 0)
                VoicePrint.Extract(spectrum.Data, features.AsSpan(i * VoicePrint.Bands, VoicePrint.Bands));
        }
        var range = PitchRange.Estimate(frames, _options);
        Turns.Assign(frames, features, range, _options, cancellationToken);
        if (_options.SeparateOverlaps) HarmonicMask.Detect(frames, range, cancellationToken);
        Render(input, writer, frames, spectrum, cancellationToken);
    }

    private static void Render(AnalysisSource input, TrackWriter writer, VoiceFrame[] frames, Spectrum spectrum,
        CancellationToken cancellationToken)
    {
        HarmonicMask? mask = null;
        for (int start = 0; start < frames.Length;)
        {
            int end = start + 1;
            while (end < frames.Length && frames[end].Mask == frames[start].Mask) end++;
            int from = start * Spectrum.Hop, to = Math.Min(input.Length, end * Spectrum.Hop);
            if (frames[start].Mask == 3)
            {
                mask ??= new HarmonicMask(spectrum);
                mask.Render(input, frames, writer, from, to, cancellationToken);
            }
            else if (frames[start].Mask != 0)
            {
                writer.Add(from, to, frames[start].Mask, null, cancellationToken);
            }
            start = end;
        }
        writer.Complete(cancellationToken);
    }
}
