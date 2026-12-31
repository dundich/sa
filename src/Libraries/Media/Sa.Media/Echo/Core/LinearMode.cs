using System.Buffers;
using System.Runtime.CompilerServices;

namespace Sa.Media.Echo.Core;

internal static class LinearMode
{
    private const long MaxInMemorySamples = 64_000_000;
    private const long HardInMemorySamples = 200_000_000;

    public static Task ExecuteAsync(
        EchoInput input, EchoOutput output, AudioSeparationOptions options, EchoAnalysis.HeadInfo head,
        CancellationToken cancellationToken)
        => UseInMemory(options.Processing, head.TotalFrames)
            ? WriteInMemoryAsync(input, output, head, options.DominanceThresholdDb, cancellationToken)
            : WriteStreamingAsync(input, output, options, head, cancellationToken);

    internal static bool UseInMemory(EchoProcessingMode mode, long frames)
        => mode switch
        {
            EchoProcessingMode.Auto => frames is > 0 and <= MaxInMemorySamples / 2,
            EchoProcessingMode.MaximumSpeed => frames is > 0 and <= HardInMemorySamples / 2,
            _ => false
        };

    private static async Task WriteStreamingAsync(
        EchoInput input, EchoOutput output, AudioSeparationOptions options, EchoAnalysis.HeadInfo head,
        CancellationToken cancellationToken)
    {
        var estimate = await EchoAnalysis.EstimateLeakageStreamingAsync(input, head, options.DominanceThresholdDb, cancellationToken);
        float gain;
        if (options.Processing == EchoProcessingMode.MinimumMemoryFastNormalize)
        {
            gain = ComputeFastGain(estimate.Alpha, estimate.Beta, estimate.PeakLeft, estimate.PeakRight);
        }
        else
        {
            float peak = await GetPeakAsync(input, estimate.Alpha, estimate.Beta, cancellationToken);
            gain = peak <= 1e-12f ? 1f : (float)(AudioConstants.NormalizationPeak / peak);
        }
        var audio = InvertWithGainAsync(input, estimate.Alpha, estimate.Beta, gain, cancellationToken);
        await output.WriteAsync(head.SampleRate, estimate.Frames, audio, cancellationToken);
    }

    private static async Task WriteInMemoryAsync(
        EchoInput input, EchoOutput output, EchoAnalysis.HeadInfo head, double dominanceDb, CancellationToken cancellationToken)
    {
        int capacity = checked((int)(head.TotalFrames * 2));
        float[] data = ArrayPool<float>.Shared.Rent(capacity);
        try
        {
            int count = 0;
            await foreach (var packet in EchoAnalysis.ReadDataAsync(input, cancellationToken).WithCancellation(cancellationToken))
            {
                if (count + 1 >= capacity) break;
                data[count++] = packet.LeftSample;
                data[count++] = packet.RightSample;
            }
            count &= ~1;
            if (count == 0) throw new InvalidOperationException("No audio samples read");

            var (alpha, beta) = EstimateFromMemory(data.AsSpan(0, count), head.FrameSize, dominanceDb);
            AudioMath.InvertCrossFeedModel(data.AsSpan(0, count), alpha, beta);
            AudioMath.NormalizePeak(data.AsSpan(0, count));

            // Передаём ReadOnlyMemory прямо на арендованный пул-буфер: копия не нужна,
            // потому что возврат в пул произойдёт только после завершения async-записи.
            await output.WriteAsync(head.SampleRate, data.AsMemory(0, count), cancellationToken);
        }
        finally { ArrayPool<float>.Shared.Return(data); }
    }

    private static (double Alpha, double Beta) EstimateFromMemory(
        ReadOnlySpan<float> interleaved, int frameSize, double dominanceDb)
    {
        int stride = checked(frameSize * 2);
        int frameCount = interleaved.Length / stride;
        if (frameCount == 0) throw new InvalidOperationException("Recording is too short to analyze");

        var energyBuffers = new FrameEnergyBuffers(
            new double[frameCount],
            new double[frameCount],
            new double[frameCount]);

        AccumulateFrameEnergies(interleaved, stride, frameSize, energyBuffers);

        double activeThreshold = EchoAnalysis.ComputeActiveThreshold(energyBuffers.Loudness);

        var dominance = new byte[frameCount];
        var (leftCount, rightCount) = ClassifyDominantFrames(
            energyBuffers, frameSize, dominanceDb, activeThreshold, dominance);

        if (leftCount < 3 || rightCount < 3) throw new InvalidOperationException("Could not find enough single-speaker regions to estimate cross-talk. Try a lower --dominance-db value.");

        var (crossA, selfA, crossB, selfB) = AccumulateDominantProducts(interleaved, stride, dominance);

        if (selfA <= AudioConstants.RmsEpsilon || selfB <= AudioConstants.RmsEpsilon) throw new InvalidOperationException("Not enough energy in dominant frames to estimate cross-talk.");
        double alpha = crossA / selfA, beta = crossB / selfB;
        AudioMath.ThrowIfUnsafeCoefficients(alpha, beta);
        return (alpha, beta);
    }

    /// <summary>
    /// Считает суммарную энергию каждого канала и громкость по кадрам.
    /// </summary>
    private static void AccumulateFrameEnergies(
        ReadOnlySpan<float> interleaved, int stride, int frameSize, in FrameEnergyBuffers buffers)
    {
        for (int f = 0; f < buffers.EnergyL.Length; f++)
        {
            int start = f * stride;
            double sumL = 0.0, sumR = 0.0;
            for (int i = 0; i < stride; i += 2)
            {
                float l = interleaved[start + i], r = interleaved[start + i + 1];
                sumL += (double)l * l;
                sumR += (double)r * r;
            }

            buffers.EnergyL[f] = sumL;
            buffers.EnergyR[f] = sumR;
            double rmsL = Math.Sqrt(sumL / frameSize + AudioConstants.RmsEpsilon);
            double rmsR = Math.Sqrt(sumR / frameSize + AudioConstants.RmsEpsilon);
            buffers.Loudness[f] = Math.Max(rmsL, rmsR);
        }
    }

    /// <summary>
    /// Помечает кадры, где один канал доминирует над другим, и возвращает число таких кадров.
    /// </summary>
    private static (int LeftCount, int RightCount) ClassifyDominantFrames(
        in FrameEnergyBuffers buffers,
        int frameSize,
        double dominanceDb,
        double activeThreshold,
        byte[] dominance)
    {
        int leftCount = 0, rightCount = 0;
        for (int f = 0; f < buffers.Loudness.Length; f++)
        {
            if (buffers.Loudness[f] <= activeThreshold) continue;
            double rmsL = Math.Sqrt(buffers.EnergyL[f] / frameSize + AudioConstants.RmsEpsilon);
            double rmsR = Math.Sqrt(buffers.EnergyR[f] / frameSize + AudioConstants.RmsEpsilon);
            double ratioDb = 20.0 * Math.Log10((rmsL + 1e-10) / (rmsR + 1e-10));
            if (ratioDb > dominanceDb) { dominance[f] = 1; leftCount++; }
            else if (ratioDb < -dominanceDb) { dominance[f] = 2; rightCount++; }
        }

        return (leftCount, rightCount);
    }

    /// <summary>
    /// Суммирует Σl·r и Σl·l / Σr·r только по доминантным кадрам.
    /// </summary>
    private static (double CrossA, double SelfA, double CrossB, double SelfB) AccumulateDominantProducts(
        ReadOnlySpan<float> interleaved, int stride, byte[] dominance)
    {
        double crossA = 0.0, selfA = 0.0, crossB = 0.0, selfB = 0.0;
        for (int f = 0; f < dominance.Length; f++)
        {
            if (dominance[f] == 0) continue;
            int start = f * stride;
            if (dominance[f] == 1)
            {
                for (int i = 0; i < stride; i += 2) { float l = interleaved[start + i], r = interleaved[start + i + 1]; crossA += (double)l * r; selfA += (double)l * l; }
            }
            else
            {
                for (int i = 0; i < stride; i += 2) { float l = interleaved[start + i], r = interleaved[start + i + 1]; crossB += (double)l * r; selfB += (double)r * r; }
            }
        }

        return (crossA, selfA, crossB, selfB);
    }

    private readonly struct FrameEnergyBuffers(double[] energyL, double[] energyR, double[] loudness)
    {
        public double[] EnergyL { get; } = energyL;
        public double[] EnergyR { get; } = energyR;
        public double[] Loudness { get; } = loudness;
    }

    private static async Task<float> GetPeakAsync(EchoInput input, double alpha, double beta, CancellationToken cancellationToken)
    {
        var c = AudioMath.MakeCoefficients(alpha, beta);
        float peak = 0f;
        await foreach (var packet in EchoAnalysis.ReadDataAsync(input, cancellationToken).WithCancellation(cancellationToken))
        {
            float l = c.CLL * packet.LeftSample + c.CLR * packet.RightSample;
            float r = c.CRL * packet.LeftSample + c.CRR * packet.RightSample;
            float abs = Math.Abs(l); if (abs > peak) peak = abs;
            abs = Math.Abs(r); if (abs > peak) peak = abs;
        }
        return peak;
    }

    private static async IAsyncEnumerable<float> InvertWithGainAsync(
        EchoInput input, double alpha, double beta, float gain, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        await Task.CompletedTask;
        var c = AudioMath.MakeCoefficients(alpha, beta);
        await foreach (var packet in EchoAnalysis.ReadDataAsync(input, cancellationToken).WithCancellation(cancellationToken))
        {
            yield return (c.CLL * packet.LeftSample + c.CLR * packet.RightSample) * gain;
            yield return (c.CRL * packet.LeftSample + c.CRR * packet.RightSample) * gain;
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
