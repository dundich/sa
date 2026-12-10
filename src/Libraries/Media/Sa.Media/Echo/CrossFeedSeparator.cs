using System.Buffers;
using System.Runtime.CompilerServices;

namespace Sa.Media.Echo;


/// <summary>
/// Separates a stereo recording into per-speaker signals using cross-feed cancellation.
/// </summary>
public static class CrossFeedSeparator
{
    /// <summary>
    /// Strategies for processing the recording.
    /// </summary>
    public enum ProcessingMode
    {
        /// <summary>Picks a strategy from the input size.</summary>
        Auto,

        /// <summary>Favours speed over memory usage.</summary>
        MaximumSpeed,

        /// <summary>Favours low memory usage.</summary>
        MinimumMemory,

        /// <summary>Low memory usage with fast normalization.</summary>
        MinimumMemoryFastNormalize,

        /// <summary>Applies aggressive separation.</summary>
        Aggressive
    }

    private readonly record struct AudioPacket(int FrameIndex, float LeftSample, float RightSample, bool IsFrameEof);
    private sealed record HeadInfo(int FrameSize, int FrameCount, int SampleRate, long TotalFrames);
    private sealed record EstimateResult(double Alpha, double Beta, float PeakLeft, float PeakRight);

    private const long MaxInMemorySamples = 64_000_000;
    private const long HardInMemorySamples = 200_000_000;

    /// <summary>
    /// Runs the separation pipeline for the given options.
    /// </summary>
    /// <param name="options">The separation options.</param>
    /// <param name="cancellationToken">A token to cancel the operation.</param>
    /// <exception cref="ArgumentException">
    /// <see cref="AudioSeparationOptions.OutputPath"/> points at the input file itself.
    /// </exception>
    public static Task ExecuteAsync(AudioSeparationOptions options, CancellationToken cancellationToken = default)
    {
        // Аргументы проверяем до обращения к файловой системе: неверные опции должны падать
        // с ArgumentException/ArgumentNullException, а не с FileNotFoundException на чужом пути.
        // Проверки живут в не-async обёртке (S4457): асинхронная часть — ExecuteCoreAsync.
        ArgumentNullException.ThrowIfNull(options);
        ArgumentException.ThrowIfNullOrEmpty(options.InputPath);

        if (options.SpectralMaskPower <= 0)
            throw new ArgumentException("--spectral-mask-power must be greater than zero", nameof(options));

        if (options.MaskFloor is < 0 or > 1)
            throw new ArgumentException("--mask-floor must be between zero and one", nameof(options));

        return ExecuteCoreAsync(options, cancellationToken);
    }

    private static async Task ExecuteCoreAsync(AudioSeparationOptions options, CancellationToken cancellationToken)
    {
        string inputPath = Path.GetFullPath(options.InputPath);
        if (!File.Exists(inputPath)) throw new FileNotFoundException($"Input file not found: {inputPath}");

        HeadInfo head = await ReadHeadInfoAsync(inputPath, cancellationToken);
        if (head.TotalFrames == 0 || head.FrameCount == 0) throw new InvalidOperationException("Recording is too short to analyze");

        bool isAggressive = options.Processing == ProcessingMode.Aggressive;

        var modeName = isAggressive
            ? "aggressive"
            : "linear";

        string inputDirectory = Path.GetDirectoryName(inputPath) ?? Directory.GetCurrentDirectory();
        string outputPath = Path.GetFullPath(options.OutputPath
            ?? Path.Combine(inputDirectory, $"{Path.GetFileNameWithoutExtension(inputPath)}_{modeName}.wav"));

        // Проверяем до создания каталога и до любого чтения: выход, совпадающий с входом,
        // в потоковых режимах открывается на запись (FileMode.Create) до конца первого прохода
        // и обрезает запись, которую ещё читает InvertWithGainAsync. Наблюдаемый результат —
        // IOException «file is being used by another process» и вход, урезанный до заголовка.
        EnsureNotSameFile(inputPath, outputPath);

        var outputDirectory = Path.GetDirectoryName(outputPath);
        if (!string.IsNullOrEmpty(outputDirectory)) Directory.CreateDirectory(outputDirectory);

        if (isAggressive)
        {
            EstimateResult estimate = await EstimateLeakageStreamingAsync(
                inputPath, head, options.DominanceThresholdDb, cancellationToken);

            await AggressiveMode.ExecuteAsync(options, head.SampleRate, estimate.Alpha, estimate.Beta, cancellationToken);
            return;
        }

        ProcessingMode effectiveMode = ResolveMode(options.Processing, head);
        switch (effectiveMode)
        {
            case ProcessingMode.MaximumSpeed when TryGetInMemoryCapacity(head, effectiveMode, out _):
                await WriteLinearInMemoryAsync(inputPath, outputPath, head, options.DominanceThresholdDb, cancellationToken);
                break;
            case ProcessingMode.MinimumMemoryFastNormalize:
                EstimateResult fastEstimate = await EstimateLeakageStreamingAsync(inputPath, head, options.DominanceThresholdDb, cancellationToken);
                await WriteLinearStreamingFastNormalizeAsync(inputPath, outputPath, head.SampleRate, fastEstimate, cancellationToken);
                break;
            default:
                EstimateResult exactEstimate = await EstimateLeakageStreamingAsync(inputPath, head, options.DominanceThresholdDb, cancellationToken);
                await WriteLinearStreamingExactAsync(inputPath, outputPath, head.SampleRate, exactEstimate.Alpha, exactEstimate.Beta, cancellationToken);
                break;
        }
    }

    /// <summary>
    /// Вход и выход обязаны быть разными файлами: потоковые режимы открывают выход на запись
    /// (<see cref="FileMode.Create"/>) ещё до того, как дочитан вход, поэтому «выход поверх входа»
    /// уничтожает запись, а не разделяет её. Сравнение учитывает регистр только там, где его
    /// учитывает файловая система: на Linux <c>A.wav</c> и <c>a.wav</c> — разные файлы.
    /// </summary>
    private static void EnsureNotSameFile(string inputPath, string outputPath)
    {
        var comparison = OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;

        if (!string.Equals(inputPath, outputPath, comparison))
            return;

        throw new ArgumentException(
            $"{nameof(AudioSeparationOptions)}.{nameof(AudioSeparationOptions.OutputPath)} must point at a " +
            $"different file: input and output are both '{inputPath}'. The streaming modes create the " +
            "output before the input is fully read, so the recording would be truncated mid-pass.");
    }

    private static ProcessingMode ResolveMode(ProcessingMode mode, HeadInfo head)
    {
        if (mode != ProcessingMode.Auto) return mode;
        return head.TotalFrames > 0 && head.TotalFrames <= MaxInMemorySamples / 2 ? ProcessingMode.MaximumSpeed : ProcessingMode.MinimumMemory;
    }

    private static bool TryGetInMemoryCapacity(HeadInfo head, ProcessingMode effectiveMode, out int capacity)
    {
        long limit = effectiveMode == ProcessingMode.MaximumSpeed ? HardInMemorySamples : MaxInMemorySamples;
        if (head.TotalFrames > 0 && head.TotalFrames <= limit / 2 && head.TotalFrames <= int.MaxValue / 2)
        {
            capacity = checked((int)(head.TotalFrames * 2));
            return true;
        }
        capacity = 0;
        return false;
    }

    private static async Task<HeadInfo> ReadHeadInfoAsync(string path, CancellationToken cancellationToken)
    {
        WavHeader wavHeader = await WavHeaderReader.ReadHeaderAsync(path, cancellationToken);
        if (wavHeader.NumChannels != 2)
            throw new InvalidOperationException($"Expected a stereo recording, found {wavHeader.NumChannels} channel(s)");
        int sampleRate = (int)wavHeader.SampleRate;

        // Для потоковых записей (data size == 0xFFFFFFFF) реальный размер берём из файла,
        // иначе TotalFrames = 1_073_741_823 и выбор режима/буферы уезжают в космос.
        // Делим на BlockAlign (байт на кадр), а не на зашитое 4: для 24-bit/float входа
        // «4 байта на стерео-кадр» завышало оценку в 1.5–2 раза.
        long totalFrames = wavHeader.ResolveDataSize(new FileInfo(path).Length) / wavHeader.BlockAlign;
        int frameSize = Math.Max(1, (int)Math.Round(sampleRate * 0.1));
        int frameCount = (int)Math.Min((long)int.MaxValue, totalFrames / frameSize);
        return new HeadInfo(frameSize, frameCount, sampleRate, totalFrames);
    }

    private static async IAsyncEnumerable<AudioPacket> ReadDataAsync(
        string path, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        await using AsyncWavReader reader = AsyncWavReader.CreateFromFile(path);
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

    private static async Task WriteLinearInMemoryAsync(
        string inputPath, string outputPath, HeadInfo head, double dominanceDb, CancellationToken cancellationToken)
    {
        if (!TryGetInMemoryCapacity(head, ProcessingMode.MaximumSpeed, out int capacity))
            throw new InvalidOperationException("File is too large for in-memory processing");

        float[] data = ArrayPool<float>.Shared.Rent(capacity);
        try
        {
            int count = 0;
            await foreach (var packet in ReadDataAsync(inputPath, cancellationToken).WithCancellation(cancellationToken))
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

            using Stream output = new FileStream(outputPath, new FileStreamOptions { Access = FileAccess.Write, Mode = FileMode.Create, Share = FileShare.None, BufferSize = 1 << 20, Options = FileOptions.SequentialScan | FileOptions.Asynchronous });
            // Передаём ReadOnlyMemory прямо на арендованный пул-буфер: копия не нужна,
            // потому что возврат в пул произойдёт только после завершения async-записи.
            await WavIO.WriteWavFileAsync(output, head.SampleRate, data.AsMemory(0, count), cancellationToken);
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

        double activeThreshold = ComputeActiveThreshold(energyBuffers.Loudness);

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

    /// <summary>
    /// Порог активности кадра: нижний перцентиль громкости либо 2% от 90-го перцентиля.
    /// </summary>
    private static double ComputeActiveThreshold(double[] loudness)
    {
        var sortedLoudness = (double[])loudness.Clone();
        Array.Sort(sortedLoudness);
        return Math.Max(AudioMath.Percentile(sortedLoudness, 20), AudioMath.Percentile(sortedLoudness, 90) * 0.02);
    }

    private static async Task<EstimateResult> EstimateLeakageStreamingAsync(
        string path, HeadInfo head, double dominanceDb, CancellationToken cancellationToken)
    {
        if (head.FrameCount == 0) throw new InvalidOperationException("Recording is too short to analyze");

        StreamingFrameStats stats = await AccumulateStreamingStatsAsync(path, head, cancellationToken);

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

        return new EstimateResult(alpha, beta, stats.PeakLeft, stats.PeakRight);
    }

    /// <summary>
    /// Один проход по файлу: энергия каналов, взаимная корреляция и пики по кадрам.
    /// </summary>
    private static async Task<StreamingFrameStats> AccumulateStreamingStatsAsync(
        string path, HeadInfo head, CancellationToken cancellationToken)
    {
        var energyL = new double[head.FrameCount];
        var energyR = new double[head.FrameCount];
        var cross = new double[head.FrameCount];
        var loudness = new double[head.FrameCount];
        double sumL = 0.0, sumR = 0.0, sumLR = 0.0;
        float peakLeft = 0f, peakRight = 0f;

        await foreach (var packet in ReadDataAsync(path, cancellationToken).WithCancellation(cancellationToken))
        {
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

        return new StreamingFrameStats(energyL, energyR, cross, loudness, peakLeft, peakRight);
    }

    private readonly struct FrameEnergyBuffers(double[] energyL, double[] energyR, double[] loudness)
    {
        public double[] EnergyL { get; } = energyL;
        public double[] EnergyR { get; } = energyR;
        public double[] Loudness { get; } = loudness;
    }

    private readonly struct StreamingFrameStats(
        double[] energyL,
        double[] energyR,
        double[] cross,
        double[] loudness,
        float peakLeft,
        float peakRight)
    {
        public double[] EnergyL { get; } = energyL;
        public double[] EnergyR { get; } = energyR;
        public double[] Cross { get; } = cross;
        public double[] Loudness { get; } = loudness;
        public float PeakLeft { get; } = peakLeft;
        public float PeakRight { get; } = peakRight;
    }

    private static async Task WriteLinearStreamingExactAsync(
        string inputPath, string outputPath, int sampleRate, double alpha, double beta, CancellationToken cancellationToken)
    {
        float peak = await GetPeakAsync(inputPath, alpha, beta, cancellationToken);
        float gain = peak <= 1e-12f ? 1f : (float)(AudioConstants.NormalizationPeak / peak);
        using Stream output = new FileStream(outputPath, new FileStreamOptions { Access = FileAccess.Write, Mode = FileMode.Create, Share = FileShare.None, BufferSize = 1 << 20, Options = FileOptions.SequentialScan | FileOptions.Asynchronous });
        await WavIO.WriteWavStreamAsync(output, sampleRate, InvertWithGainAsync(inputPath, alpha, beta, gain, cancellationToken), cancellationToken);
    }

    private static async Task WriteLinearStreamingFastNormalizeAsync(
        string inputPath, string outputPath, int sampleRate, EstimateResult estimate, CancellationToken cancellationToken)
    {
        float gain = ComputeFastGain(estimate.Alpha, estimate.Beta, estimate.PeakLeft, estimate.PeakRight);
        using Stream output = new FileStream(outputPath, new FileStreamOptions { Access = FileAccess.Write, Mode = FileMode.Create, Share = FileShare.None, BufferSize = 1 << 20, Options = FileOptions.SequentialScan | FileOptions.Asynchronous });
        await WavIO.WriteWavStreamAsync(output, sampleRate, InvertWithGainAsync(inputPath, estimate.Alpha, estimate.Beta, gain, cancellationToken), cancellationToken);
    }

    private static async Task<float> GetPeakAsync(string path, double alpha, double beta, CancellationToken cancellationToken)
    {
        var c = AudioMath.MakeCoefficients(alpha, beta);
        float peak = 0f;
        await foreach (var packet in ReadDataAsync(path, cancellationToken).WithCancellation(cancellationToken))
        {
            float l = c.CLL * packet.LeftSample + c.CLR * packet.RightSample;
            float r = c.CRL * packet.LeftSample + c.CRR * packet.RightSample;
            float abs = Math.Abs(l); if (abs > peak) peak = abs;
            abs = Math.Abs(r); if (abs > peak) peak = abs;
        }
        return peak;
    }

    private static async IAsyncEnumerable<float> InvertWithGainAsync(
        string path, double alpha, double beta, float gain, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        await Task.CompletedTask;
        var c = AudioMath.MakeCoefficients(alpha, beta);
        await foreach (var packet in ReadDataAsync(path, cancellationToken).WithCancellation(cancellationToken))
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
