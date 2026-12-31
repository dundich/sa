namespace Sa.Media.Speakers.Fft.Core;

internal readonly record struct PitchRange(int Low, int High, int Gate)
{
    internal const double LowerRatio = 0.78;

    public static PitchRange Estimate(ReadOnlySpan<VoiceFrame> frames, FftOptions options)
    {
        Span<int> levels = stackalloc int[121];
        levels.Clear();
        foreach (ref readonly var f in frames) levels[f.Level]++;
        int loud = 120, rank = frames.Length / 10;
        while (loud > 0 && rank >= levels[loud]) rank -= levels[loud--];
        int gate = Math.Max(1, loud - options.GateDepthDb);

        Span<int> histogram = stackalloc int[PitchDetector.MaxPitch + 1];
        histogram.Clear();
        foreach (ref readonly var f in frames)
            if (f.Level > gate + 7 && f.Strength >= 110) histogram[f.Pitch]++;

        // Look for two distinct modes. A fixed male/female threshold would fail
        // for two low or two high voices. A sliding band tolerates pitch drift.
        int a = Mode(histogram, 0, options), b = Mode(histogram, a, options);
        if (a == 0 || b == 0) throw new InvalidDataException("Could not detect two distinct pitch ranges.");
        return new PitchRange(Math.Min(a, b), Math.Max(a, b), gate);
    }

    private static int Mode(ReadOnlySpan<int> histogram, int exclude, FftOptions options)
    {
        int best = 0;
        long max = 499;
        for (int hz = options.MinPitchHz; hz <= options.MaxPitchHz; ++hz)
        {
            if (hz > exclude * LowerRatio && hz < exclude * 1.28) continue;
            int width = hz / 8;
            long score = 0;
            for (int j = Math.Max(options.MinPitchHz, hz - width); j <= Math.Min(options.MaxPitchHz, hz + width); j++)
                score += (long)histogram[j] * (width + 1 - Math.Abs(hz - j)) * 100 / width;
            if (score <= max) continue;
            best = hz;
            max = score;
        }
        return best;
    }

    public double Vote(int pitch)
    {
        if (pitch < Low * 0.81 || pitch > High * 1.55) return 0;
        double middle = Low + (High - Low) * 0.55;
        return Math.Clamp((pitch - middle) * 3 / (High - Low), -1, 1);
    }
}
