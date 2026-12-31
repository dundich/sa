using Sa.Media.Speakers.Shared;

namespace Sa.Media.Speakers.Onnx.Core;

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

    private const int Chunk = 5 * Wave.Rate;
    private const int Context = 75 * Wave.Frame;
    internal const int MaxMixture = Chunk + 2 * Context;

    public delegate (double[] First, double[] Second) Splitter(ReadOnlySpan<double> samples, CancellationToken cancellationToken);

    public static void Render(AnalysisSource input, int[] activity, Splitter separate, TrackWriter writer,
        CancellationToken cancellationToken)
    {
        foreach (var (start, end) in Runs(activity))
        {
            cancellationToken.ThrowIfCancellationRequested();
            int mask = activity[start];
            if (mask == 0) continue;
            int from = start * Wave.Frame, to = Math.Min(input.Length, end * Wave.Frame);
            if (mask != 3)
            {
                writer.Add(from, to, mask, null, cancellationToken);
                continue;
            }

            for (int i = from; i < to; i += Chunk)
            {
                int stop = Math.Min(to, i + Chunk);
                int left = Math.Max(0, i - Context), right = Math.Min(input.Length, stop + Context);
                var (a, b) = separate(input.Read(left, right - left), cancellationToken);
                writer.Add(i, stop, mask, new SeparatedBlock(a, b, left, right), cancellationToken);
            }
        }
        writer.Complete(cancellationToken);
    }
}
