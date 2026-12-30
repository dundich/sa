namespace Sa.Media.Speakers;

// Fallback for sub-second interjections whose embeddings are ambiguous. Only use
// pitch when the two medians learned from long solo turns are well separated.
internal readonly record struct PitchGuide(int First, int Second)
{
    public static PitchGuide Learn(double[] samples, int[] activity)
    {
        List<int> first = [], second = [];
        foreach (var (start, end) in Tracks.Runs(activity))
        {
            if (activity[start] is not (1 or 2) || end - start < 150) continue;
            for (int i = start; i + 4 < end; i += 10)
            {
                int hz = Estimate(samples.AsSpan(i * Wave.Frame, 4 * Wave.Frame));
                if (hz > 0) (activity[start] == 1 ? first : second).Add(hz);
            }
        }
        return new PitchGuide(Median(first), Median(second));
    }

    private static int Median(List<int> values)
    {
        if (values.Count < 8) return 0;
        values.Sort();
        return values[values.Count / 2];
    }

    public void Refine(ReadOnlySpan<double> samples, Span<int> activity)
    {
        if (Math.Min(First, Second) == 0 || Math.Max(First, Second) < 1.45 * Math.Min(First, Second))
            return;

        int previousEnd = 0;
        for (int frame = 0; frame < activity.Length; frame += 20)
        {
            int end = Math.Min(frame + 20, activity.Length);
            int median = LocalPitch(samples, frame, end);
            if (median == 0) continue;
            int speaker = Math.Abs(median - First) < Math.Abs(median - Second) ? 1 : 2;
            int reference = speaker == 1 ? First : Second;
            if (Math.Abs(median - reference) > 0.25 * reference) continue;
            int boundary = previousEnd == 0 ? 0 : (previousEnd + frame) / 2;
            activity[boundary..].Fill(speaker);
            previousEnd = end;
        }
    }

    private static int LocalPitch(ReadOnlySpan<double> samples, int frame, int end)
    {
        List<int> pitches = [];
        for (int i = frame; i + 4 <= end && (i + 4) * Wave.Frame <= samples.Length; ++i)
        {
            int hz = Estimate(samples.Slice(i * Wave.Frame, 4 * Wave.Frame));
            if (hz > 0) pitches.Add(hz);
        }
        return Median(pitches);
    }

    private static int Estimate(ReadOnlySpan<double> samples)
    {
        // Normalized autocorrelation over 40 ms, with a bias against octave errors.
        double best = 0.72;
        int hz = 0;
        for (int lag = 20; lag < 110; lag++)
        {
            double aa = 0, ab = 0, bb = 0;
            for (int i = lag; i < samples.Length; ++i)
            {
                double a = samples[i], b = samples[i - lag];
                aa += a * a;
                ab += a * b;
                bb += b * b;
            }
            double score = ab / Math.Sqrt(aa * bb + 1e-20) - lag * 0.0015;
            if (score > best)
            {
                best = score;
                hz = Wave.Rate / lag;
            }
        }
        return hz;
    }
}
