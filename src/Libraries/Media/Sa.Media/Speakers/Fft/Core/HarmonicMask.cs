using Sa.Media.Shared;
using Sa.Media.Speakers.Shared;

namespace Sa.Media.Speakers.Fft.Core;

// Search for two persistent sets of peaks. A single residual peak can be a
// consonant or an octave error, so require support from neighbouring frames.
internal sealed class HarmonicMask(Spectrum spectrum)
{
    private const int Chunk = 50 * Spectrum.Hop;
    private const int Margin = Wave.Frame;
    private const int Step = Spectrum.Half / 2;
    private readonly double[] _first = new double[Chunk + 2 * Margin];
    private readonly double[] _second = new double[Chunk + 2 * Margin];

    public static void Detect(Span<VoiceFrame> frames, PitchRange range, CancellationToken cancellationToken)
    {
        for (int i = 0; i < frames.Length; ++i)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!IsPair(frames[i], range)) continue;
            int votes = 0;
            for (int j = Math.Max(0, i - 3); j <= Math.Min(frames.Length - 1, i + 3); ++j)
            {
                if (IsPair(frames[j], range)) votes++;
            }
            if (votes < 3) continue;
            for (int j = Math.Max(0, i - 3); j <= Math.Min(frames.Length - 1, i + 3); ++j)
            {
                frames[j].Mask = 3;
            }
        }
        FillPitches(frames, range);
    }

    private static bool IsPair(VoiceFrame f, PitchRange range)
    {
        if (f.Level <= range.Gate + 6 || f.Strength < 75 || f.Balance < 36) return false;
        int low = Math.Min(f.Pitch, f.Other), high = Math.Max(f.Pitch, f.Other);
        // Near an octave, one source's even harmonics explain the other comb.
        // Avoid splitting a solo vowel on that ambiguous evidence.
        return Math.Abs(high - 2 * low) > high * 0.08 && range.Vote(low) < -0.35 && range.Vote(high) > 0.35;
    }

    private static void FillPitches(Span<VoiceFrame> frames, PitchRange range)
    {
        int last = -1;
        for (int i = 0; i < frames.Length; ++i)
        {
            if (frames[i].Mask != 3)
            {
                last = -1;
                continue;
            }
            if (IsPair(frames[i], range)) last = i;
            int nearest = last;
            for (int j = i + 1; j <= Math.Min(frames.Length - 1, i + 3); j++)
            {
                if (IsPair(frames[j], range) && (nearest < 0 || j - i < i - nearest)) nearest = j;
            }
            if (nearest < 0) continue;
            var match = frames[nearest];
            frames[i].Pitch = Math.Min(match.Pitch, match.Other);
            frames[i].Other = Math.Max(match.Pitch, match.Other);
        }
    }

    internal void Render(AnalysisSource input, VoiceFrame[] frames, TrackWriter writer, int from, int to,
        CancellationToken cancellationToken)
    {
        for (int start = from; start < to; start += Chunk)
        {
            int stop = Math.Min(start + Chunk, to);
            int left = Math.Max(0, start - Margin), right = Math.Min(input.Length, stop + Margin);
            int origin = Math.Max(0, left - 2 * Spectrum.Half);
            int end = Math.Min(input.Length, right + 2 * Spectrum.Half);
            var samples = input.Read(origin, end - origin);
            Array.Clear(_first, 0, right - left);
            for (int center = left - Spectrum.Half; center < right + Spectrum.Half; center += Step)
            {
                cancellationToken.ThrowIfCancellationRequested();
                int index = Math.Clamp(center, from, to - 1) / Spectrum.Hop;
                Accumulate(samples, origin, center, frames[index], left, right);
            }
            for (int i = left; i < right; i++)
                _second[i - left] = samples[i - origin] - _first[i - left];
            writer.Add(start, stop, 3, new SeparatedBlock(_first, _second, left, right), cancellationToken);
        }
    }

    private void Accumulate(ReadOnlySpan<double> samples, int origin, int center, VoiceFrame frame, int left, int right)
    {
        int offset = center - Spectrum.Half;
        int start = Math.Max(origin, offset);
        int end = Math.Min(origin + samples.Length, center + Spectrum.Half);
        if (end <= start || spectrum.Forward(samples.Slice(start - origin, end - start), start - offset) <= 1e-14)
            return;

        for (int k = 0; k <= Spectrum.Size / 2; k++)
        {
            double hz = k * Spectrum.BinHz;
            double a = Weight(hz, frame.Pitch), b = Weight(hz, frame.Other);
            double gain = a / (a + b);
            ApplyGain(k, gain);
            if (k > 0 && k < Spectrum.Size / 2) ApplyGain(Spectrum.Size - k, gain);
        }
        Fourier.Transform(spectrum.Data, inverse: true);
        // Sum of four squared Hann windows at 75% overlap is 3/2.
        for (int i = Math.Max(start, left); i < Math.Min(end, right); i++)
        {
            int j = i - offset;
            _first[i - left] += spectrum.Data[2 * j] * spectrum.Window[j] * (2d / 3);
        }
    }

    private static double Weight(double hz, int pitch)
    {
        double distance = (hz - pitch * Math.Max(1, Math.Round(hz / pitch))) / (20 + hz * 0.006);
        return 0.015 + 1 / (1 + distance * distance * distance * distance);
    }

    private void ApplyGain(int bin, double gain)
    {
        spectrum.Data[2 * bin] *= gain;
        spectrum.Data[2 * bin + 1] *= gain;
    }
}
