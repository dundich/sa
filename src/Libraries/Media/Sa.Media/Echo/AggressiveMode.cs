using System.Buffers;
using System.Numerics;
using System.Runtime.CompilerServices;

namespace Sa.Media.Echo;


internal static class AggressiveMode
{
    private const int HopRatio = 4;
    private const int WindowDurationMs = 32;

    public static async Task ExecuteAsync(
        AudioSeparationOptions options, int sampleRate, double alpha, double beta, CancellationToken cancellationToken = default)
    {
        var inputPath = options.InputPath;
        var (audio, count) = await WavIO.ReadInterleavedFloatsAsync(inputPath, cancellationToken);
        try
        {
            var span = audio.AsSpan(0, count);

            AudioMath.InvertCrossFeedModel(span, alpha, beta);
            ApplySpectralMasking(span, sampleRate, options.SpectralMaskPower, options.MaskFloor);
            AudioMath.NormalizePeak(span);

            string outputPath = Path.GetFullPath(options.OutputPath
                ?? Path.Combine(Path.GetDirectoryName(inputPath) ?? ".", $"{Path.GetFileNameWithoutExtension(inputPath)}_aggressive.wav"));

            Directory.CreateDirectory(Path.GetDirectoryName(outputPath) ?? ".");

            using Stream output = new FileStream(outputPath, new FileStreamOptions { Access = FileAccess.Write, Mode = FileMode.Create, Share = FileShare.None, BufferSize = 1 << 20, Options = FileOptions.SequentialScan | FileOptions.Asynchronous });
            await WavIO.WriteWavFileAsync(output, sampleRate, audio.AsMemory(0, count), cancellationToken);
        }
        finally
        {
            ArrayPool<float>.Shared.Return(audio);
        }
    }

    /// <summary>
    /// Потоковое спектральное маскирование.
    /// Использует кольцевой буфер на 3 кадра и скользящий overlap-add.
    /// </summary>
    private static void ApplySpectralMasking(
        Span<float> audio, int sampleRate, double maskPower, double floor)
    {
        int sampleCount = audio.Length / 2;
        if (sampleCount == 0)
        {
            return;
        }

        int windowSize = Math.Max(64, (int)Math.Round(sampleRate * WindowDurationMs / 1000.0));
        windowSize = (int)BitOperations.RoundUpToPowerOf2((uint)windowSize);

        int hop = windowSize / HopRatio;
        int half = windowSize / 2;
        int binCount = windowSize / 2 + 1;

        // Последний индекс аккумулятора, который нужен для последнего сэмпла:
        // output[i] читается из acc[i + half].
        long lastAccIndex = (long)sampleCount - 1 + half;

        // Нужен один запасной кадр, чтобы последний полезный индекс был полностью свернут.
        long frameCountLong = (lastAccIndex + hop - 1) / hop + 1;

        if (frameCountLong > int.MaxValue)
        {
            throw new InvalidOperationException("Recording is too long for STFT processing.");
        }

        int frameCount = (int)frameCountLong;

        // Важно: буфер должен вмещать окно и сдвиг.
        int accLength = windowSize + hop;

        double[] fftBuffer = ArrayPool<double>.Shared.Rent(windowSize * 2);
        var fftSpan = fftBuffer.AsSpan(0, windowSize * 2);

        var state = new FrameState
        {
            FrameCount = frameCount,
            SampleCount = sampleCount,
            Hop = hop,
            Half = half,
            WindowSize = windowSize,
            BinCount = binCount,
            MaskPower = maskPower,
            Floor = floor,
            Window = PeriodicHannWindow(windowSize),
            // Кольцевые буферы для 3 соседних кадров (нужно для 3x3 фильтра).
            SpecRingL = CreateRing(binCount * 2),
            SpecRingR = CreateRing(binCount * 2),
            HSharesRingL = CreateRing(binCount),
            HSharesRingR = CreateRing(binCount),
            AccumL = new double[accLength],
            NormL = new double[accLength],
            AccumR = new double[accLength],
            NormR = new double[accLength],
            RawSharesL = new double[binCount],
            RawSharesR = new double[binCount],
            // nextAccIndex — глобальный индекс аккумулятора, соответствующий accum[0].
            // Начинаем с -hop, чтобы первый кадр лег с ожидаемым смещением.
            NextAccIndex = -hop,
        };

        try
        {
            for (int i = 0; i < frameCount; i++)
            {
                ProcessFrame(state, audio, fftSpan, i);
            }

            // Обработка самого последнего кадра.
            ProcessAndWriteFrame(state, audio, fftSpan, frameCount - 1);
        }
        finally
        {
            ArrayPool<double>.Shared.Return(fftBuffer);
        }
    }

    /// <summary>Создаёт кольцевой буфер на три кадра.</summary>
    private static double[][] CreateRing(int length)
    {
        var ring = new double[3][];
        for (int k = 0; k < ring.Length; k++)
        {
            ring[k] = new double[length];
        }

        return ring;
    }

    /// <summary>
    /// Прямые FFT обоих каналов, доли каналов и их горизонтальное (по частотам) сглаживание;
    /// предыдущий кадр сворачивается, когда текущий уже готов для 3x3 сглаживания.
    /// </summary>
    private static void ProcessFrame(FrameState state, Span<float> audio, Span<double> fftSpan, int frame)
    {
        int start = frame * state.Hop - state.Half;
        int ringIndex = frame % 3;

        // Forward FFT Left
        ForwardTransform(state, audio, fftSpan, start, ringIndex, channel: 0, state.SpecRingL);

        // Forward FFT Right
        ForwardTransform(state, audio, fftSpan, start, ringIndex, channel: 1, state.SpecRingR);

        UpdateShares(state, ringIndex);
        SmoothShares(state, ringIndex);

        // Обрабатываем предыдущий кадр, когда уже есть текущий для 3x3 сглаживания.
        if (frame >= 1)
        {
            ProcessAndWriteFrame(state, audio, fftSpan, frame - 1);
        }
    }

    /// <summary>Оконное прямое FFT одного канала с записью спектра в кольцевой буфер кадра.</summary>
    private static void ForwardTransform(
        FrameState state,
        Span<float> audio,
        Span<double> fftSpan,
        int start,
        int ringIndex,
        int channel,
        double[][] destination)
    {
        for (int j = 0; j < state.WindowSize; j++)
        {
            int index = start + j;
            double sample = (index >= 0 && index < state.SampleCount)
                ? audio[index * 2 + channel]
                : 0.0;

            fftSpan[j * 2] = sample * state.Window[j];
            fftSpan[j * 2 + 1] = 0.0;
        }

        Fft(fftSpan, inverse: false);
        fftSpan[..(state.BinCount * 2)].CopyTo(destination[ringIndex]);
    }

    /// <summary>Доли каналов по энергии текущего кадра — до горизонтального сглаживания.</summary>
    private static void UpdateShares(FrameState state, int ringIndex)
    {
        // Вычисление масок и горизонтальный фильтр (по частотам).
        for (int c = 0; c < state.BinCount; c++)
        {
            double reL = state.SpecRingL[ringIndex][c * 2];
            double imL = state.SpecRingL[ringIndex][c * 2 + 1];
            double magL = Math.Sqrt(reL * reL + imL * imL);

            double reR = state.SpecRingR[ringIndex][c * 2];
            double imR = state.SpecRingR[ringIndex][c * 2 + 1];
            double magR = Math.Sqrt(reR * reR + imR * imR);

            double wL = Math.Pow(magL + 1e-10, state.MaskPower);
            double wR = Math.Pow(magR + 1e-10, state.MaskPower);
            double total = wL + wR;

            state.RawSharesL[c] = wL / total;
            state.RawSharesR[c] = wR / total;
        }
    }

    /// <summary>Горизонтальный (по частотам) 3-точечный фильтр долей каналов.</summary>
    private static void SmoothShares(FrameState state, int ringIndex)
    {
        for (int c = 0; c < state.BinCount; c++)
        {
            int cPrev = Math.Max(0, c - 1);
            int cNext = Math.Min(state.BinCount - 1, c + 1);

            state.HSharesRingL[ringIndex][c] =
                (state.RawSharesL[cPrev] + state.RawSharesL[c] + state.RawSharesL[cNext]) / 3.0;

            state.HSharesRingR[ringIndex][c] =
                (state.RawSharesR[cPrev] + state.RawSharesR[c] + state.RawSharesR[cNext]) / 3.0;
        }
    }

    /// <summary>Применяет вертикальный (по времени) фильтр 3x3 и сворачивает кадр в выходной буфер.</summary>
    private static void ProcessAndWriteFrame(
        FrameState state, Span<float> audio, Span<double> fftSpan, int k)
    {
        int kRing = k % 3;

        int prevFrame = Math.Max(0, k - 1);
        int nextFrame = Math.Min(state.FrameCount - 1, k + 1);

        int prevRing = prevFrame % 3;
        int nextRing = nextFrame % 3;

        int binCount = state.BinCount;

        // Вертикальный фильтр (по времени) и применение маски.
        for (int c = 0; c < binCount; c++)
        {
            double maskL =
                (state.HSharesRingL[prevRing][c]
                 + state.HSharesRingL[kRing][c]
                 + state.HSharesRingL[nextRing][c]) / 3.0;

            double maskR =
                (state.HSharesRingR[prevRing][c]
                 + state.HSharesRingR[kRing][c]
                 + state.HSharesRingR[nextRing][c]) / 3.0;

            maskL = state.Floor + (1.0 - state.Floor) * maskL;
            maskR = state.Floor + (1.0 - state.Floor) * maskR;

            state.SpecRingL[kRing][c * 2] *= maskL;
            state.SpecRingL[kRing][c * 2 + 1] *= maskL;

            state.SpecRingR[kRing][c * 2] *= maskR;
            state.SpecRingR[kRing][c * 2 + 1] *= maskR;
        }

        int start = k * state.Hop;
        int offset = start - state.NextAccIndex;
        int srcSkip = 0;

        if (offset < 0)
        {
            srcSkip = -offset;
            offset = 0;
        }

        int copyLength = state.WindowSize - srcSkip;

        // Защита на случай рассинхронизации.
        // В нормальном режиме сюда попадать не должно, потому что длина буфера = windowSize + hop.
        if (copyLength > 0 && offset + copyLength > state.AccumL.Length)
        {
            int shift = offset + copyLength - state.AccumL.Length;

            FlushAndShift(state, audio, shift);

            offset = start - state.NextAccIndex;
            srcSkip = 0;

            if (offset < 0)
            {
                srcSkip = -offset;
                offset = 0;
            }

            copyLength = state.WindowSize - srcSkip;
        }

        if (copyLength > 0)
        {
            InverseFftFrame(state.SpecRingL[kRing], fftSpan, state.WindowSize);
            AddWindowedReal(
                fftSpan,
                state.Window,
                srcSkip,
                copyLength,
                offset,
                state.AccumL,
                state.NormL);

            InverseFftFrame(state.SpecRingR[kRing], fftSpan, state.WindowSize);
            AddWindowedReal(
                fftSpan,
                state.Window,
                srcSkip,
                copyLength,
                offset,
                state.AccumR,
                state.NormR);
        }

        // После каждого кадра сдвигаем окно на hop.
        FlushAndShift(state, audio, state.Hop);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void AddWindowedReal(
    Span<double> fftSpan,
    double[] window,
    int srcSkip,
    int copyLength,
    int dstOffset,
    double[] accum,
    double[] norm)
    {
        for (int j = 0; j < copyLength; j++)
        {
            int src = srcSkip + j;
            double w = window[src];

            accum[dstOffset + j] += fftSpan[src * 2] * w;
            norm[dstOffset + j] += w * w;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void FlushAndShift(FrameState state, Span<float> audio, int count)
    {
        if (count <= 0)
        {
            return;
        }

        int length = state.AccumL.Length;

        if (count > length)
        {
            count = length;
        }

        WriteAccumulated(state, audio, count);
        ShiftAccumulated(state, count, length);

        state.NextAccIndex += count;
    }

    /// <summary>Записывает готовые сэмплы аккумулятора в выходной буфер.</summary>
    private static void WriteAccumulated(FrameState state, Span<float> audio, int count)
    {
        for (int j = 0; j < count; j++)
        {
            int accIndex = state.NextAccIndex + j;
            int sampleIndex = accIndex - state.Half;

            // Проверяет одновременно:
            // sampleIndex >= 0 && sampleIndex < sampleCount
            if ((uint)sampleIndex < (uint)state.SampleCount)
            {
                double nL = state.NormL[j];
                audio[sampleIndex * 2] = (float)(nL > 1e-10 ? state.AccumL[j] / nL : 0.0);

                double nR = state.NormR[j];
                audio[sampleIndex * 2 + 1] = (float)(nR > 1e-10 ? state.AccumR[j] / nR : 0.0);
            }
        }
    }

    /// <summary>Сдвигает аккумуляторы на записанное количество сэмплов и обнуляет хвост.</summary>
    private static void ShiftAccumulated(FrameState state, int count, int length)
    {
        int remaining = length - count;

        if (remaining > 0)
        {
            Array.Copy(state.AccumL, count, state.AccumL, 0, remaining);
            Array.Copy(state.NormL, count, state.NormL, 0, remaining);
            Array.Copy(state.AccumR, count, state.AccumR, 0, remaining);
            Array.Copy(state.NormR, count, state.NormR, 0, remaining);
        }

        Array.Clear(state.AccumL, remaining, count);
        Array.Clear(state.NormL, remaining, count);
        Array.Clear(state.AccumR, remaining, count);
        Array.Clear(state.NormR, remaining, count);
    }

    private static void InverseFftFrame(double[] spec, Span<double> fftSpan, int windowSize)
    {
        fftSpan[0] = spec[0]; fftSpan[1] = spec[1];
        fftSpan[windowSize] = spec[(windowSize / 2) * 2]; fftSpan[windowSize + 1] = spec[(windowSize / 2) * 2 + 1];
        for (int bin = 1; bin < windowSize / 2; bin++)
        {
            int src = bin * 2;
            fftSpan[bin * 2] = spec[src]; fftSpan[bin * 2 + 1] = spec[src + 1];
            fftSpan[(windowSize - bin) * 2] = spec[src]; fftSpan[(windowSize - bin) * 2 + 1] = -spec[src + 1];
        }
        Fft(fftSpan, inverse: true);
    }

    private static double[] PeriodicHannWindow(int size)
    {
        var window = new double[size];
        for (int i = 0; i < size; i++) window[i] = 0.5 * (1.0 - Math.Cos(2.0 * Math.PI * i / size));
        return window;
    }

    private static void Fft(Span<double> values, bool inverse)
    {
        BitReversePermutation(values);
        ButterflyStages(values, inverse);

        if (inverse)
        {
            ScaleInverse(values);
        }
    }

    /// <summary>Перестановка значений в бит-реверсном порядке перед бабочками.</summary>
    private static void BitReversePermutation(Span<double> values)
    {
        int n = values.Length / 2;
        for (int i = 1, j = 0; i < n; i++)
        {
            int bit = n >> 1;
            for (; (j & bit) != 0; bit >>= 1) j ^= bit;
            j ^= bit;
            if (i < j) { (values[i * 2], values[j * 2]) = (values[j * 2], values[i * 2]); (values[i * 2 + 1], values[j * 2 + 1]) = (values[j * 2 + 1], values[i * 2 + 1]); }
        }
    }

    /// <summary>Каскад бабочек radix-2 (прямое или обратное преобразование).</summary>
    private static void ButterflyStages(Span<double> values, bool inverse)
    {
        int n = values.Length / 2;
        for (int length = 2; length <= n; length <<= 1)
        {
            double angle = 2.0 * Math.PI / length * (inverse ? 1.0 : -1.0);
            double realRoot = Math.Cos(angle), imagRoot = Math.Sin(angle);
            for (int i = 0; i < n; i += length)
            {
                double wRe = 1.0, wIm = 0.0;
                for (int j = 0; j < length / 2; j++)
                {
                    int idx1 = i + j, idx2 = i + j + length / 2;
                    double evenRe = values[idx1 * 2], evenIm = values[idx1 * 2 + 1];
                    double oddRe = values[idx2 * 2] * wRe - values[idx2 * 2 + 1] * wIm;
                    double oddIm = values[idx2 * 2] * wIm + values[idx2 * 2 + 1] * wRe;
                    values[idx1 * 2] = evenRe + oddRe; values[idx1 * 2 + 1] = evenIm + oddIm;
                    values[idx2 * 2] = evenRe - oddRe; values[idx2 * 2 + 1] = evenIm - oddIm;
                    double newWRe = wRe * realRoot - wIm * imagRoot;
                    wIm = wRe * imagRoot + wIm * realRoot; wRe = newWRe;
                }
            }
        }
    }

    /// <summary>Масштабирование обратного преобразования на 1/n.</summary>
    private static void ScaleInverse(Span<double> values)
    {
        double invN = 1.0 / (values.Length / 2);
        for (int i = 0; i < values.Length; i++) values[i] *= invN;
    }

    /// <summary>
    /// Неизменяемые параметры одного прохода STFT плюс изменяемый курсор аккумулятора.
    /// Упакованы в один объект, чтобы покадровые помощники не принимали полтора десятка
    /// позиционных аргументов (и не нарушали предел в 7 параметров).
    /// </summary>
    private sealed class FrameState
    {
        public required int FrameCount { get; init; }

        public required int SampleCount { get; init; }

        public required int Hop { get; init; }

        public required int Half { get; init; }

        public required int WindowSize { get; init; }

        public required int BinCount { get; init; }

        public required double MaskPower { get; init; }

        public required double Floor { get; init; }

        public required double[] Window { get; init; }

        public required double[][] SpecRingL { get; init; }

        public required double[][] SpecRingR { get; init; }

        public required double[][] HSharesRingL { get; init; }

        public required double[][] HSharesRingR { get; init; }

        public required double[] AccumL { get; init; }

        public required double[] NormL { get; init; }

        public required double[] AccumR { get; init; }

        public required double[] NormR { get; init; }

        public required double[] RawSharesL { get; init; }

        public required double[] RawSharesR { get; init; }

        /// <summary>Глобальный индекс аккумулятора, соответствующий <c>accum[0]</c>.</summary>
        public int NextAccIndex { get; set; }
    }
}
