namespace Sa.Media.Speakers;

/// <summary>
/// Offline separation of an 8 kHz mono conversation into two time-aligned tracks.
/// Both speakers must have some solo speech. Track order is arbitrary.
/// </summary>
public sealed class TwoSpeakerSeparator
{
    private readonly ISpeakerModel _segmentation;
    private readonly ISpeakerModel _embedding;
    private readonly ISpeakerModel _separation;

    /// <summary>Creates a separator using three caller-owned models.</summary>
    /// <param name="segmentation">Pyannote 3.0, 160000 samples at 16 kHz to 589 × 7 powerset scores.</param>
    /// <param name="embedding">Speaker encoder, variable length at 16 kHz to a fixed-size voice vector.</param>
    /// <param name="separation">SepFormer, N samples at 8 kHz to 2N interleaved samples.</param>
    public TwoSpeakerSeparator(ISpeakerModel segmentation, ISpeakerModel embedding, ISpeakerModel separation)
    {
        _segmentation = segmentation ?? throw new ArgumentNullException(nameof(segmentation));
        _embedding = embedding ?? throw new ArgumentNullException(nameof(embedding));
        _separation = separation ?? throw new ArgumentNullException(nameof(separation));
    }

    /// <summary>
    /// Separates normalized mono samples at 8 kHz. Each output has the original sample count.
    /// Speech detection and voice assignment are estimates. Pauses can be silent in both tracks.
    /// </summary>
    public (double[] First, double[] Second) Separate(double[] samples, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(samples);
        cancellationToken.ThrowIfCancellationRequested();
        if (samples.Length == 0 || Array.Exists(samples, x => !double.IsFinite(x) || Math.Abs(x) > 1))
            throw new ArgumentException("Expected normalized samples in [-1, 1].", nameof(samples));

        var (activity, profiles) = Diarizer.Analyze(samples, _segmentation, _embedding, cancellationToken);
        var splitter = new OverlapSeparator(_separation, _embedding, profiles);
        return Tracks.Render(samples, activity, splitter.Split, cancellationToken);
    }

    /// <summary>
    /// Reads an 8 kHz mono WAV into memory and creates two new mono IEEE Float64 WAV files.
    /// Existing files are never overwritten. Inference is CPU-bound and runs synchronously.
    /// </summary>
    public async Task SeparateAsync(string inputPath, string firstPath, string secondPath, CancellationToken cancellationToken)
    {
        var samples = await Wave.ReadAsync(inputPath, cancellationToken).ConfigureAwait(false);
        var (first, second) = Separate(samples, cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        using var a = File.Open(firstPath, FileMode.CreateNew);
        try
        {
            using var b = File.Open(secondPath, FileMode.CreateNew);
            try
            {
                Wave.Write(a, first);
                Wave.Write(b, second);
            }
            catch
            {
                b.Dispose();
                File.Delete(secondPath);
                throw;
            }
        }
        catch
        {
            a.Dispose();
            File.Delete(firstPath);
            throw;
        }
    }
}
