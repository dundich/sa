namespace Sa.Media.Speakers.Fft.Core;

// The 2–3.5 kHz spectral envelope supplements pitch cues independently
// of gain. Store signed dB, not the waveform or the 512-bin magnitude spectrum.
internal sealed class VoicePrint
{
    internal const int Bands = 12;
    private readonly double[] _low = new double[Bands];
    private readonly double[] _high = new double[Bands];
    private readonly double[] _weights = new double[Bands];
    private double _bias;

    public static void Extract(ReadOnlySpan<double> spectrum, Span<sbyte> features)
    {
        Span<double> levels = stackalloc double[Bands];
        double mean = 0;
        for (int i = 0; i < Bands; i++)
        {
            double power = 1e-14;
            foreach (double value in spectrum.Slice((16 + i) * 16, 16)) power += value * value;
            levels[i] = 10 * Math.Log10(power);
            mean += levels[i];
        }
        mean /= Bands;
        for (int i = 0; i < Bands; ++i)
            features[i] = (sbyte)Math.Clamp(Math.Round(levels[i] - mean), -30, 30);
    }

    public void Learn(ReadOnlySpan<VoiceFrame> frames, ReadOnlySpan<sbyte> features, PitchRange range)
    {
        int low = 0, high = 0;
        for (int i = 0; i < frames.Length; ++i)
        {
            ref readonly var f = ref frames[i];
            if (f.Strength < 130 || f.Level < range.Gate + 10) continue;
            bool first = Math.Abs(f.Pitch - range.Low) < range.Low * 0.14;
            if (!first && Math.Abs(f.Pitch - range.High) >= range.High * 0.14) continue;
            if (first) low++;
            else high++;
            var sum = first ? _low : _high;
            for (int k = 0; k < Bands; k++) sum[k] += features[i * Bands + k];
        }

        SetWeights(low, high);
    }

    private void SetWeights(int low, int high)
    {
        if (low < 10 || high < 10) return;
        double scale = 32;
        for (int k = 0; k < Bands; k++)
        {
            double a = _low[k] / low, b = _high[k] / high;
            _weights[k] = b - a;
            _bias -= (a + b) * 0.5 * (b - a);
            scale += (b - a) * (b - a) * 0.5;
        }
        _bias /= scale;
        for (int k = 0; k < Bands; k++) _weights[k] /= scale;
    }

    public double Score(ReadOnlySpan<sbyte> features)
    {
        double score = _bias;
        for (int k = 0; k < Bands; k++) score += _weights[k] * features[k];
        return Math.Clamp(score, -2, 2);
    }
}
