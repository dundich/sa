using System.Runtime.CompilerServices;

namespace Sa.Media.Echo.Core;

/// <summary>Shared stereo frame reading and leakage estimation for both processing modes.</summary>
internal static class EchoAnalysis
{
    internal readonly record struct AudioPacket(int FrameIndex, float LeftSample, float RightSample, bool IsFrameEof);
    internal sealed record HeadInfo(int FrameSize, int FrameCount, int SampleRate, long TotalFrames);
    internal sealed record EstimateResult(double Alpha, double Beta, float PeakLeft, float PeakRight, long Frames);

    internal static async Task<HeadInfo> ReadHeadInfoAsync(EchoInput input, CancellationToken cancellationToken)
    {
        await using var reader = input.OpenReader();
        var wavHeader = await reader.GetHeaderAsync(cancellationToken);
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

    internal static async IAsyncEnumerable<AudioPacket> ReadDataAsync(
        EchoInput input, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        await using AsyncWavReader reader = input.OpenReader();
        WavHeader wavHeader = await reader.GetHeaderAsync(cancellationToken);
        int sampleRate = (int)wavHeader.SampleRate;
        long totalFrames = wavHeader.ResolveDataSize() / wavHeader.BlockAlign;
        int frameSize = Math.Max(1, (int)Math.Round(sampleRate * 0.1));
        int frameCount = (int)Math.Min((long)int.MaxValue, totalFrames / frameSize);
        if (frameCount == 0) throw new InvalidOperationException("Recording is too short to analyze");

        int frameOffset = frameSize;
        int frameIndex = 0;
        float leftSample = 0f;

        // Внутренний чанковый ридер: raw-байты конвертируются в float напрямую,
        // без double-прослойки и без per-sample пакетов.
        await foreach (ReadOnlyMemory<float> chunk in reader
            .ReadInterleavedFloatChunksAsync(framesPerBatch: 4096, cancellationToken: cancellationToken)
            .WithCancellation(cancellationToken))
        {
            // Span нельзя хранить в итераторе через yield — обращаемся к чанку по индексу.
            for (int i = 0; i + 1 < chunk.Length; i += 2)
            {
                leftSample = chunk.Span[i];
                float rightSample = chunk.Span[i + 1];

                frameOffset--;
                bool isEof = frameOffset == 0;
                yield return new AudioPacket(frameIndex, leftSample, rightSample, isEof);

                if (isEof)
                {
                    frameIndex++;
                    frameOffset = frameSize;
                }
            }
        }
    }

    /// <summary>
    /// Порог активности кадра: нижний перцентиль громкости либо 2% от 90-го перцентиля.
    /// </summary>
    internal static double ComputeActiveThreshold(double[] loudness)
    {
        var sortedLoudness = (double[])loudness.Clone();
        Array.Sort(sortedLoudness);
        return Math.Max(AudioMath.Percentile(sortedLoudness, 20), AudioMath.Percentile(sortedLoudness, 90) * 0.02);
    }

    internal static async Task<EstimateResult> EstimateLeakageStreamingAsync(
        EchoInput input, HeadInfo head, double dominanceDb, CancellationToken cancellationToken)
    {
        if (head.FrameCount == 0) throw new InvalidOperationException("Recording is too short to analyze");

        StreamingFrameStats stats = await AccumulateStreamingStatsAsync(input, head, cancellationToken);

        double activeThreshold = ComputeActiveThreshold(stats.Loudness);

        // Не-доминантные кадры в оценку не входят, поэтому порог применяется здесь,
        // а не на этапе накопления (он зависит от распределения по всему файлу).
        double crossLeft = 0.0, selfLeft = 0.0, crossRight = 0.0, selfRight = 0.0;
        int leftCount = 0, rightCount = 0;

        for (int f = 0; f < head.FrameCount; f++)
        {
            if (stats.Loudness[f] <= activeThreshold) continue;

            double rmsL = Math.Sqrt(stats.EnergyL[f] / head.FrameSize + AudioConstants.RmsEpsilon);
            double rmsR = Math.Sqrt(stats.EnergyR[f] / head.FrameSize + AudioConstants.RmsEpsilon);
            double ratioDb = 20.0 * Math.Log10((rmsL + 1e-10) / (rmsR + 1e-10));

            if (ratioDb > dominanceDb)
            {
                leftCount++;
                crossLeft += stats.Cross[f];
                selfLeft += stats.EnergyL[f];
            }
            else if (ratioDb < -dominanceDb)
            {
                rightCount++;
                crossRight += stats.Cross[f];
                selfRight += stats.EnergyR[f];
            }
        }

        if (leftCount < 3 || rightCount < 3)
            throw new InvalidOperationException("Could not find enough single-speaker regions to estimate cross-talk. Try a lower --dominance-db value.");

        if (selfLeft <= AudioConstants.RmsEpsilon || selfRight <= AudioConstants.RmsEpsilon)
            throw new InvalidOperationException("Not enough energy in dominant frames to estimate cross-talk.");

        double alpha = crossLeft / selfLeft;
        double beta = crossRight / selfRight;
        AudioMath.ThrowIfUnsafeCoefficients(alpha, beta);

        return new EstimateResult(alpha, beta, stats.PeakLeft, stats.PeakRight, stats.Frames);
    }

    /// <summary>
    /// Один проход по файлу: энергия каналов, взаимная корреляция и пики по кадрам.
    /// </summary>
    private static async Task<StreamingFrameStats> AccumulateStreamingStatsAsync(
        EchoInput input, HeadInfo head, CancellationToken cancellationToken)
    {
        var energyL = new double[head.FrameCount];
        var energyR = new double[head.FrameCount];
        var cross = new double[head.FrameCount];
        var loudness = new double[head.FrameCount];
        double sumL = 0.0, sumR = 0.0, sumLR = 0.0;
        float peakLeft = 0f, peakRight = 0f;
        long frames = 0;

        await foreach (var packet in ReadDataAsync(input, cancellationToken).WithCancellation(cancellationToken))
        {
            frames++;
            float l = packet.LeftSample, r = packet.RightSample;
            float absL = Math.Abs(l); if (absL > peakLeft) peakLeft = absL;
            float absR = Math.Abs(r); if (absR > peakRight) peakRight = absR;
            if (packet.FrameIndex >= head.FrameCount) continue;

            // Энергии и взаимная корреляция копятся по кадру: второй проход по файлу
            // за Σl·r больше не нужен (раньше это делал ComputeLeakageGainAsync).
            sumL += (double)l * l;
            sumR += (double)r * r;
            sumLR += (double)l * r;

            if (!packet.IsFrameEof) continue;

            int f = packet.FrameIndex;
            energyL[f] = sumL; energyR[f] = sumR; cross[f] = sumLR;
            double rmsL = Math.Sqrt(sumL / head.FrameSize + AudioConstants.RmsEpsilon);
            double rmsR = Math.Sqrt(sumR / head.FrameSize + AudioConstants.RmsEpsilon);
            loudness[f] = Math.Max(rmsL, rmsR);
            sumL = 0.0; sumR = 0.0; sumLR = 0.0;
        }

        return new StreamingFrameStats(energyL, energyR, cross, loudness, peakLeft, peakRight, frames);
    }

    private readonly struct StreamingFrameStats(
        double[] energyL,
        double[] energyR,
        double[] cross,
        double[] loudness,
        float peakLeft,
        float peakRight,
        long frames)
    {
        public double[] EnergyL { get; } = energyL;
        public double[] EnergyR { get; } = energyR;
        public double[] Cross { get; } = cross;
        public double[] Loudness { get; } = loudness;
        public float PeakLeft { get; } = peakLeft;
        public float PeakRight { get; } = peakRight;
        public long Frames { get; } = frames;
    }
}
