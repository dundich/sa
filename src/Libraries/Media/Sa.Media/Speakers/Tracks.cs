namespace Sa.Media.Speakers;

internal static class Tracks
{
    // Bit 0 and bit 1 denote active speakers. Keep context for unvoiced consonants
    // but do not extend a turn into the other speaker's turn.
    public static void Smooth(int[] activity)
    {
        int[] original = (int[])activity.Clone();
        for (int i = 0; i < activity.Length; ++i)
        {
            int a = 0, b = 0;
            for (int j = Math.Max(0, i - 5); j <= Math.Min(i + 5, activity.Length - 1); ++j)
            {
                a += original[j] & 1;
                b += original[j] >> 1;
            }
            int majority = (Math.Min(i, 5) + Math.Min(activity.Length - 1 - i, 5) + 1) / 2 + 1;
            activity[i] = (a >= majority ? 1 : 0) | (b >= majority ? 2 : 0);
        }
    }

    public static void PadSilence(int[] activity)
    {
        foreach (var (start, end) in Runs(activity))
        {
            if (activity[start] != 0) continue;
            int previous = start == 0 ? 0 : activity[start - 1];
            int next = end == activity.Length ? 0 : activity[end];
            for (int i = start; i < end; i++)
            {
                if (previous != 0 && i - start < 8 && (next == 0 || i - start < end - i)) activity[i] = previous;
                else if (end - i <= 8) activity[i] = next;
            }
        }
    }

    public static IEnumerable<(int Start, int End)> Runs(int[] activity)
    {
        for (int i = 0; i < activity.Length;)
        {
            int end = i + 1;
            // Runs are half-open and include a possible final partial frame.
            while (end < activity.Length && activity[end] == activity[i]) end++;
            yield return (i, end);
            i = end;
        }
    }

    public static (double[] First, double[] Second) Render(double[] input, int[] activity,
        Func<double[], CancellationToken, (double[] First, double[] Second)> separate, CancellationToken cancellationToken)
    {
        var first = new double[input.Length];
        var second = new double[input.Length];
        foreach (var (start, end) in Runs(activity))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (activity[start] == 0) continue;
            int from = start * Wave.Frame, to = Math.Min(input.Length, end * Wave.Frame);

            if (activity[start] == 3)
            {
                // Bound attention memory even on a long overlap.
                for (int i = from; i < to; i += 5 * Wave.Rate)
                {
                    int stop = Math.Min(to, i + 5 * Wave.Rate);
                    int contextStart = Math.Max(0, i - 75 * Wave.Frame);
                    int contextEnd = Math.Min(input.Length, stop + 75 * Wave.Frame);
                    var split = separate(input[contextStart..contextEnd], cancellationToken);
                    Copy(split.First, contextStart, first, i, stop);
                    Copy(split.Second, contextStart, second, i, stop);
                }
            }
            else
            {
                Copy(input, 0, activity[start] == 1 ? first : second, from, to);
            }
        }
        return (first, second);
    }

    private static void Copy(double[] source, int offset, double[] target, int from, int to)
    {
        const int fade = Wave.Frame;
        for (int i = Math.Max(0, from - fade); i < Math.Min(target.Length, to + fade); i++)
        {
            double gain = Math.Clamp(Math.Min(i - from + fade, to - i + fade) / (2.0 * fade), 0, 1);
            target[i] = Math.Clamp(target[i] + gain * source[i - offset], -1, 1);
        }
    }
}
