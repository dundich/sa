using Sa.Media.Shared;
using System.Buffers;
using System.Numerics;
using System.Runtime.CompilerServices;

namespace Sa.Media.Echo.Core;

internal static class AggressiveMode
{
    private const int HopRatio = 4;
    private const int WindowDurationMs = 32;

    public static async Task ExecuteAsync(
        AsyncWavReader reader, EchoOutput output, AudioSeparationOptions options, EchoAnalysis.HeadInfo head,
        CancellationToken cancellationToken)
    {
        int sampleRate = head.SampleRate;
        var (audio, count) = await WavIO.ReadInterleavedFloatsAsync(reader, cancellationToken);
        try
        {
            var span = audio.AsSpan(0, count);

            var estimate = EchoAnalysis.EstimateFromMemory(span, head.FrameSize, options.DominanceThresholdDb);
            AudioMath.InvertCrossFeedModel(span, estimate.Alpha, estimate.Beta);
            ApplySpectralMasking(span, sampleRate, options.SpectralMaskPower, options.MaskFloor);
            AudioMath.NormalizePeak(span);

            await output.WriteAsync(sampleRate, audio.AsMemory(0, count), cancellationToken);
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

        using var buffers = new SpectralBuffers();
        var fftSpan = buffers.Rent(windowSize * 2).AsSpan(0, windowSize * 2);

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
            Window = buffers.PeriodicHannWindow(windowSize),
            // Кольцевые буферы для 3 соседних кадров (нужно для 3x3 фильтра).
            SpecRingL = buffers.CreateRing(binCount * 2),
            SpecRingR = buffers.CreateRing(binCount * 2),
            HSharesRingL = buffers.CreateRing(binCount),
            HSharesRingR = buffers.CreateRing(binCount),
            AccumL = buffers.Rent(accLength, clear: true),
            NormL = buffers.Rent(accLength, clear: true),
            AccumR = buffers.Rent(accLength, clear: true),
            NormR = buffers.Rent(accLength, clear: true),
            RawSharesL = buffers.Rent(binCount),
            RawSharesR = buffers.Rent(binCount),
            // nextAccIndex — глобальный индекс аккумулятора, соответствующий accum[0].
            // Начинаем с -hop, чтобы первый кадр лег с ожидаемым смещением.
            NextAccIndex = -hop,
        };

        for (int i = 0; i < frameCount; i++)
            ProcessFrame(state, audio, fftSpan, i);

        ProcessAndWriteFrame(state, audio, fftSpan, frameCount - 1);
    }

    // One lifetime for all STFT scratch arrays, including failures during setup.
    private sealed class SpectralBuffers : IDisposable
    {
        private readonly List<double[]> _buffers = new(20);

        public double[] Rent(int length, bool clear = false)
        {
            var buffer = ArrayPool<double>.Shared.Rent(length);
            _buffers.Add(buffer);
            if (clear) buffer.AsSpan(0, length).Clear();
            return buffer;
        }

        public double[][] CreateRing(int length) => [Rent(length), Rent(length), Rent(length)];

        public double[] PeriodicHannWindow(int size)
        {
            var window = Rent(size);
            for (int i = 0; i < size; i++) window[i] = 0.5 * (1.0 - Math.Cos(2.0 * Math.PI * i / size));
            return window;
        }

        public void Dispose()
        {
            foreach (var buffer in _buffers) ArrayPool<double>.Shared.Return(buffer);
            _buffers.Clear();
        }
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

        Fourier.Transform(fftSpan, inverse: false);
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
        if (copyLength > 0 && offset + copyLength > state.AccumulatorLength)
        {
            int shift = offset + copyLength - state.AccumulatorLength;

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

        int length = state.AccumulatorLength;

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
        Fourier.Transform(fftSpan, inverse: true);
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

        // Pooled arrays may be longer than the logical overlap-add window.
        public int AccumulatorLength => WindowSize + Hop;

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
