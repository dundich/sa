using System.Buffers;
using System.Runtime.CompilerServices;

namespace Sa.Media.Echo.Core;

internal static class LinearMode
{
    private const long MaxInMemorySamples = 64_000_000;
    private const long HardInMemorySamples = 200_000_000;

    internal static bool UseInMemory(EchoProcessingMode mode, long frames)
        => mode switch
        {
            EchoProcessingMode.Auto => frames is > 0 and <= MaxInMemorySamples / 2,
            EchoProcessingMode.MaximumSpeed => frames is > 0 and <= HardInMemorySamples / 2,
            _ => false
        };

    internal static async Task WriteStreamingAsync(
        EchoInput input, EchoOutput output, EchoProcessingMode mode, int sampleRate,
        EchoAnalysis.EstimateResult estimate, CancellationToken cancellationToken)
    {
        float gain;
        if (mode == EchoProcessingMode.MinimumMemoryFastNormalize)
        {
            gain = ComputeFastGain(estimate.Alpha, estimate.Beta, estimate.PeakLeft, estimate.PeakRight);
        }
        else
        {
            float peak = await GetPeakAsync(input, estimate.Alpha, estimate.Beta, cancellationToken);
            gain = peak <= 1e-12f ? 1f : (float)(AudioConstants.NormalizationPeak / peak);
        }
        var audio = InvertWithGainAsync(input, estimate.Alpha, estimate.Beta, gain, cancellationToken);
        await output.WriteAsync(sampleRate, estimate.Frames, audio, cancellationToken);
    }

    internal static async Task WriteInMemoryAsync(
        AsyncWavReader reader, EchoOutput output, EchoAnalysis.HeadInfo head, double dominanceDb, CancellationToken cancellationToken)
    {
        var (data, count) = await WavIO.ReadInterleavedFloatsAsync(reader, cancellationToken);
        try
        {
            var estimate = EchoAnalysis.EstimateFromMemory(data.AsSpan(0, count), head.FrameSize, dominanceDb);
            AudioMath.InvertCrossFeedModel(data.AsSpan(0, count), estimate.Alpha, estimate.Beta);
            AudioMath.NormalizePeak(data.AsSpan(0, count));

            // Передаём ReadOnlyMemory прямо на арендованный пул-буфер: копия не нужна,
            // потому что возврат в пул произойдёт только после завершения async-записи.
            await output.WriteAsync(head.SampleRate, data.AsMemory(0, count), cancellationToken);
        }
        finally { ArrayPool<float>.Shared.Return(data); }
    }

    private static async Task<float> GetPeakAsync(EchoInput input, double alpha, double beta, CancellationToken cancellationToken)
    {
        var c = AudioMath.MakeCoefficients(alpha, beta);
        float peak = 0f;
        await using var reader = input.OpenReader();
        await foreach (var batch in reader.ReadInterleavedFloatChunksAsync(EchoAnalysis.BatchFrames, cancellationToken).ConfigureAwait(false))
        {
            var samples = batch.Span;
            for (int i = 0; i < samples.Length; i += 2)
            {
                float l = Math.Abs(c.CLL * samples[i] + c.CLR * samples[i + 1]);
                float r = Math.Abs(c.CRL * samples[i] + c.CRR * samples[i + 1]);
                if (l > peak) peak = l;
                if (r > peak) peak = r;
            }
        }
        return peak;
    }

    private static async IAsyncEnumerable<ReadOnlyMemory<float>> InvertWithGainAsync(
        EchoInput input, double alpha, double beta, float gain, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var c = AudioMath.MakeCoefficients(alpha, beta);
        await using var reader = input.OpenReader();
        await foreach (var batch in reader.ReadInterleavedFloatChunksAsync(EchoAnalysis.BatchFrames, cancellationToken).ConfigureAwait(false))
        {
            AudioMath.InvertCrossFeedModel(batch.Span, c, gain);
            yield return batch;
        }
    }

    private static float ComputeFastGain(double alpha, double beta, float peakLeft, float peakRight)
    {
        double denom = Math.Abs(1.0 - alpha * beta);
        if (!AudioMath.IsFinite(denom) || denom <= 1e-12) return 1f;
        double boundLeft = (peakLeft + Math.Abs(beta) * peakRight) / denom;
        double boundRight = (peakRight + Math.Abs(alpha) * peakLeft) / denom;
        double bound = Math.Max(boundLeft, boundRight);
        if (!AudioMath.IsFinite(bound) || bound <= 1e-12) return 1f;
        return (float)(AudioConstants.NormalizationPeak / bound);
    }
}
