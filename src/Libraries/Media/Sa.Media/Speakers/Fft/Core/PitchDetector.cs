using Sa.Media.Speakers.Shared;
using System.Numerics;

namespace Sa.Media.Speakers.Fft.Core;

internal struct VoiceFrame
{
    public ushort Pitch;
    public ushort Other;
    public byte Strength;
    public byte Balance;
    public byte Level;
    public byte Mask;
}

internal sealed class PitchDetector(Spectrum spectrum, FftOptions options)
{
    internal const int MinPitch = 72;
    internal const int MaxPitch = 360;
    internal const int Step = 2;
    private const int Count = (MaxPitch - MinPitch) / Step + 1;
    private const int Bins = 224;
    private readonly double[] _magnitudes = new double[Bins + 1];
    private readonly int _start = (options.MinPitchHz - MinPitch) / Step;
    private readonly int _count = (options.MaxPitchHz - options.MinPitchHz) / Step + 1;

    // Lookup by peak frequency at quarter-bin resolution. Subtract the expected
    // response to a uniformly distributed peak to avoid bias towards low F0.
    private static readonly float[] Comb = CreateComb();

    private static float[] CreateComb()
    {
        var table = new float[Bins * 4 * Count];
        for (int bin = 0; bin < Bins * 4; bin++)
        {
            double hz = bin * Spectrum.BinHz / 4;
            double width = 17 + 0.004 * hz;
            for (int k = 0; k < Count; ++k)
            {
                int pitch = MinPitch + k * Step;
                double distance = Math.Abs(hz - Math.Max(1, Math.Round(hz / pitch)) * pitch);
                double baseline = width / pitch;
                double hit = Math.Max(0, 1 - distance / width);
                table[bin * Count + k] = (float)((hit - baseline) / (1 - baseline));
            }
        }
        return table;
    }

    public VoiceFrame Measure(AnalysisSource source, int center)
    {
        int start = Math.Max(0, center - Spectrum.Half);
        int end = Math.Min(source.Length, center + Spectrum.Half);
        double energy = spectrum.Forward(source.Read(start, end - start), start + Spectrum.Half - center);
        if (energy <= 1e-14) return default;
        VoiceFrame frame = new() { Level = (byte)Math.Clamp(120 + 10 * Math.Log10(energy / 150), 0, 120) };
        Span<Peak> peaks = stackalloc Peak[Bins / 2];
        int count = FindPeaks(peaks);
        if (count < 2) return frame;
        peaks = peaks[..count];
        var first = Match(peaks, 0);
        if (first.Score < 0.18f) return frame;
        frame.Pitch = (ushort)first.Hz;
        frame.Strength = (byte)Math.Min(255, first.Score * 255);
        if (!options.SeparateOverlaps) return frame;
        var other = Match(peaks, first.Hz);
        if (other.Score > 0.25f && other.Weight > first.Weight * 0.14f)
        {
            frame.Other = (ushort)other.Hz;
            frame.Balance = (byte)Math.Min(255, 255 * other.Score * other.Weight / first.Weight);
        }
        return frame;
    }

    private readonly record struct Peak(int Bin, float Weight);

    private int FindPeaks(Span<Peak> peaks)
    {
        double max = 0;
        for (int k = 3; k <= Bins; ++k)
        {
            double re = spectrum.Data[2 * k], im = spectrum.Data[2 * k + 1];
            _magnitudes[k] = Math.Sqrt(re * re + im * im);
            max = Math.Max(max, _magnitudes[k]);
        }
        int count = 0;
        for (int k = 5; k < Bins; ++k)
        {
            double x = _magnitudes[k - 1], y = _magnitudes[k], z = _magnitudes[k + 1];
            if (y < max * 0.035 || y <= x || y < z) continue;
            double delta = (x - z) / (2 * (x - 2 * y + z));
            peaks[count++] = new Peak((int)Math.Round((k + delta) * 4), (float)Math.Sqrt(y));
        }
        return count;
    }

    // A lower fundamental can also explain every peak of a higher voice.
    // Prefer the higher candidate if it explains almost as much of the spectrum.
    private int ResolveSubharmonic(ReadOnlySpan<float> sums, int best)
    {
        int selected = best;
        for (int multiple = 2; multiple <= 3; multiple++)
        {
            int center = ((options.MinPitchHz + best * Step) * multiple - options.MinPitchHz) / Step;
            for (int k = center - 2; k <= Math.Min(sums.Length - 1, center + 2); k++)
            {
                if (sums[k] >= sums[best] * 0.6f && (selected == best || sums[k] > sums[selected]))
                    selected = k;
            }
        }
        return selected;
    }

    private (int Hz, float Score, float Weight) Match(ReadOnlySpan<Peak> peaks, int exclude)
    {
        Span<float> sums = stackalloc float[_count];
        sums.Clear();
        int used = 0;
        float weight = 0;
        foreach (var peak in peaks)
        {
            if (exclude > 0 && Comb[peak.Bin * Count + (exclude - MinPitch) / Step] > -0.02f) continue;
            used++;
            weight += peak.Weight;
            var row = Comb.AsSpan(peak.Bin * Count + _start, _count);
            int k = 0;
            var amplitude = new Vector<float>(peak.Weight);
            for (; k <= sums.Length - Vector<float>.Count; k += Vector<float>.Count)
            {
                var value = new Vector<float>(sums[k..]) + amplitude * new Vector<float>(row[k..]);
                value.CopyTo(sums[k..]);
            }
            for (; k < sums.Length; k++)
                sums[k] += peak.Weight * row[k];
        }
        if (used < 2) return default;
        int best = 0;
        for (int k = 1; k < sums.Length; k++)
            if (sums[k] > sums[best]) best = k;
        best = ResolveSubharmonic(sums, best);
        return (options.MinPitchHz + best * Step, sums[best] / weight, weight);
    }
}
