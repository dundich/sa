using System.Buffers;

namespace Sa.Media.Speakers.Onnx.Core;

internal sealed class OverlapSeparator(ISpeakerModel separator, ISpeakerModel embedding, VoiceProfiles profiles, ModelInput tensor) : IDisposable
{
    private double[]? _first;
    private double[]? _second;

    public void Dispose()
    {
        if (_first != null) ArrayPool<double>.Shared.Return(_first);
        if (_second != null) ArrayPool<double>.Shared.Return(_second);
        _first = _second = null;
    }

    public (double[] First, double[] Second) Split(ReadOnlySpan<double> mixture, CancellationToken cancellationToken)
    {
        var sources = tensor.Separate(separator, mixture, cancellationToken);
        _first ??= ArrayPool<double>.Shared.Rent(Tracks.MaxMixture);
        _second ??= ArrayPool<double>.Shared.Rent(Tracks.MaxMixture);
        var first = _first.AsSpan(0, mixture.Length);
        var second = _second.AsSpan(0, mixture.Length);
        for (int i = 0; i < mixture.Length; ++i)
        {
            first[i] = sources[2 * i];
            second[i] = sources[2 * i + 1];
        }

        RestoreLevels(mixture, first, second);
        float score = Score(first, cancellationToken) - Score(second, cancellationToken);
        return score >= 0 ? (_first, _second) : (_second, _first);
    }

    private float Score(ReadOnlySpan<double> source, CancellationToken cancellationToken)
    {
        var vector = tensor.Analyze(embedding, source, cancellationToken);
        return profiles.Score(VoiceProfiles.Normalize(vector));
    }

    // SepFormer may invert polarity and rescale either source. Solve the two-variable
    // least-squares fit to the original before comparing or crossfading waveforms.
    internal static void RestoreLevels(ReadOnlySpan<double> mixture, Span<double> a, Span<double> b)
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
