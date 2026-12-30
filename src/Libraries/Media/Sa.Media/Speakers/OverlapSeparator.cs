namespace Sa.Media.Speakers;

internal sealed class OverlapSeparator(ISpeakerModel separator, ISpeakerModel embedding, VoiceProfiles profiles)
{
    public (double[] First, double[] Second) Split(double[] mixture, CancellationToken cancellationToken)
    {
        // The encoder has stride eight. Pad even the last partial frame.
        var padded = new float[(mixture.Length + 7) / 8 * 8];
        for (int i = 0; i < mixture.Length; ++i)
            padded[i] = (float)mixture[i];
        var sources = separator.Run(padded, cancellationToken);
        if (sources.Length != 2 * padded.Length)
            throw new InvalidDataException("Unexpected SepFormer shape.");

        var first = new double[mixture.Length];
        var second = new double[mixture.Length];
        for (int i = 0; i < mixture.Length; ++i)
        {
            first[i] = sources[2 * i];
            second[i] = sources[2 * i + 1];
        }

        RestoreLevels(mixture, first, second);
        float score = Score(first, cancellationToken) - Score(second, cancellationToken);
        return score >= 0 ? (first, second) : (second, first);
    }

    private float Score(double[] source, CancellationToken cancellationToken)
    {
        var vector = embedding.Run(Wave.Upsample(source), cancellationToken);
        return profiles.Score(VoiceProfiles.Normalize(vector));
    }

    // SepFormer may invert polarity and rescale either source. Solve the two-variable
    // least-squares fit to the original before comparing or crossfading waveforms.
    internal static void RestoreLevels(double[] mixture, double[] a, double[] b)
    {
        double aa = 0, ab = 0, bb = 0, ax = 0, bx = 0;
        for (int i = 0; i < mixture.Length; ++i)
        {
            aa += a[i] * a[i];
            ab += a[i] * b[i];
            bb += b[i] * b[i];
            ax += a[i] * mixture[i];
            bx += b[i] * mixture[i];
        }

        double ridge = (aa + bb) * 1e-6 + 1e-20;
        aa += ridge;
        bb += ridge;
        double det = aa * bb - ab * ab;
        double gainA = (bb * ax - ab * bx) / det;
        double gainB = (aa * bx - ab * ax) / det;
        if (!double.IsFinite(gainA) || !double.IsFinite(gainB))
            throw new InvalidDataException("Non-finite separator output.");
        for (int i = 0; i < mixture.Length; ++i)
        {
            // Split the residual evenly. Equivalently, average A with (mixture - B).
            a[i] = 0.5 * (a[i] * gainA + mixture[i] - b[i] * gainB);
            b[i] = mixture[i] - a[i];
        }
    }
}
