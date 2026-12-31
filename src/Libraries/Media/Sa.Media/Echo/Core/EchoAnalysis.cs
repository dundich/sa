using System.Buffers;

namespace Sa.Media.Echo.Core;

/// <summary>Shared stereo frame reading and leakage estimation for both processing modes.</summary>
internal static class EchoAnalysis
{
    internal const int BatchFrames = 16384;
    private readonly record struct Frame(double Left, double Right, double Cross, double Loudness);
    internal readonly record struct HeadInfo(int FrameSize, int FrameCount, int SampleRate, long TotalFrames);
    internal readonly record struct EstimateResult(double Alpha, double Beta, float PeakLeft, float PeakRight, long Frames);

    internal static HeadInfo ReadHeadInfo(WavHeader wavHeader)
    {
        if (wavHeader.NumChannels != 2)
            throw new InvalidOperationException($"Expected a stereo recording, found {wavHeader.NumChannels} channel(s)");
        int sampleRate = (int)wavHeader.SampleRate;

        // Для потоковых записей (data size == 0xFFFFFFFF) реальный размер берём из файла,
        // иначе TotalFrames = 1_073_741_823 и выбор режима/буферы уезжают в космос.
        // Делим на BlockAlign (байт на кадр), а не на зашитое 4: для 24-bit/float входа
        // «4 байта на стерео-кадр» завышало оценку в 1.5–2 раза.
        long totalFrames = wavHeader.ResolveDataSize() / wavHeader.BlockAlign;
        int frameSize = Math.Max(1, (int)Math.Round(sampleRate * 0.1));
        int frameCount = (int)Math.Min((long)int.MaxValue, totalFrames / frameSize);
        return new HeadInfo(frameSize, frameCount, sampleRate, totalFrames);
    }

    internal static async Task<EstimateResult> EstimateLeakageStreamingAsync(
        AsyncWavReader reader, HeadInfo head, double dominanceDb, CancellationToken cancellationToken)
    {
        using var buffer = MemoryPool<Frame>.Shared.Rent(head.FrameCount);
        var stats = new FrameStats(head.FrameSize, buffer.Memory[..head.FrameCount]);
        await foreach (var batch in reader.ReadInterleavedFloatChunksAsync(BatchFrames, cancellationToken).ConfigureAwait(false))
            stats.Append(batch.Span);
        return stats.Estimate(dominanceDb);
    }

    internal static EstimateResult EstimateFromMemory(ReadOnlySpan<float> samples, int frameSize, double dominanceDb)
    {
        int count = samples.Length / 2 / frameSize;
        if (count == 0) throw new InvalidOperationException("Recording is too short to analyze");
        using var buffer = MemoryPool<Frame>.Shared.Rent(count);
        var stats = new FrameStats(frameSize, buffer.Memory[..count]);
        stats.Append(samples);
        return stats.Estimate(dominanceDb);
    }

    // A 100 ms analysis window can cross a batch boundary. The last partial window
    // contributes to peak normalization and output length, but not to leakage.
    private sealed class FrameStats(int frameSize, Memory<Frame> frames)
    {
        private int _count;
        private int _pending;
        private double _left, _right, _cross;
        private float _peakLeft, _peakRight;
        private long _total;

        public void Append(ReadOnlySpan<float> samples)
        {
            _total += samples.Length / 2;
            for (int i = 0; i < samples.Length; i += 2)
            {
                float l = samples[i], r = samples[i + 1];
                if (Math.Abs(l) > _peakLeft) _peakLeft = Math.Abs(l);
                if (Math.Abs(r) > _peakRight) _peakRight = Math.Abs(r);
                _left += (double)l * l;
                _right += (double)r * r;
                _cross += (double)l * r;
                if (++_pending != frameSize) continue;

                if (_count == frames.Length) throw new InvalidDataException("WAV length changed during analysis.");
                double loudness = Math.Max(Rms(_left), Rms(_right));
                frames.Span[_count++] = new Frame(_left, _right, _cross, loudness);
                _left = _right = _cross = 0;
                _pending = 0;
            }
        }

        private double Rms(double energy) => Math.Sqrt(energy / frameSize + AudioConstants.RmsEpsilon);

        public EstimateResult Estimate(double dominanceDb)
        {
            var data = frames.Span[.._count];
            double threshold = ActiveThreshold(data);
            double crossLeft = 0, selfLeft = 0, crossRight = 0, selfRight = 0;
            int leftCount = 0, rightCount = 0;
            foreach (var frame in data)
            {
                if (frame.Loudness <= threshold) continue;
                double ratioDb = 20 * Math.Log10((Rms(frame.Left) + 1e-10) / (Rms(frame.Right) + 1e-10));
                if (ratioDb > dominanceDb)
                {
                    leftCount++;
                    crossLeft += frame.Cross;
                    selfLeft += frame.Left;
                }
                else if (ratioDb < -dominanceDb)
                {
                    rightCount++;
                    crossRight += frame.Cross;
                    selfRight += frame.Right;
                }
            }

            if (leftCount < 3 || rightCount < 3)
                throw new InvalidOperationException("Could not find enough single-speaker regions to estimate cross-talk. Try a lower --dominance-db value.");
            if (selfLeft <= AudioConstants.RmsEpsilon || selfRight <= AudioConstants.RmsEpsilon)
                throw new InvalidOperationException("Not enough energy in dominant frames to estimate cross-talk.");

            double alpha = crossLeft / selfLeft;
            double beta = crossRight / selfRight;
            AudioMath.ThrowIfUnsafeCoefficients(alpha, beta);
            return new EstimateResult(alpha, beta, _peakLeft, _peakRight, _total);
        }
    }

    private static double ActiveThreshold(ReadOnlySpan<Frame> frames)
    {
        var buffer = ArrayPool<double>.Shared.Rent(frames.Length);
        try
        {
            var sorted = buffer.AsSpan(0, frames.Length);
            for (int i = 0; i < frames.Length; i++) sorted[i] = frames[i].Loudness;
            sorted.Sort();
            return Math.Max(AudioMath.Percentile(sorted, 20), AudioMath.Percentile(sorted, 90) * 0.02);
        }
        finally { ArrayPool<double>.Shared.Return(buffer); }
    }
}
