namespace Sa.Media.Speakers;

internal static class Diarizer
{
    private const int WindowFrames = 1000; // 10 s
    private const int Step = 200;
    private sealed record Voice(int Label, int Frames, float[] Vector);
    private sealed record Window(int Start, int[] Labels, Voice[] Voices);

    public static (int[] Activity, VoiceProfiles Profiles) Analyze(
        double[] input, ISpeakerModel segmentation, ISpeakerModel embedding, CancellationToken cancellationToken)
    {
        int count = (input.Length + Wave.Frame - 1) / Wave.Frame;
        List<Window> windows = [];
        for (int start = 0; ; start += Step)
        {
            cancellationToken.ThrowIfCancellationRequested();
            start = Math.Min(start, Math.Max(0, count - WindowFrames));
            var block = new double[WindowFrames * Wave.Frame];
            int offset = start * Wave.Frame;
            input.AsSpan(offset, Math.Min(input.Length - offset, block.Length)).CopyTo(block);
            var logits = segmentation.Run(Wave.Upsample(block), cancellationToken);
            var labels = Decode(logits, Math.Min(count, WindowFrames));
            windows.Add(new Window(start, labels, ExtractVoices(block, labels, embedding, cancellationToken)));
            if (start + WindowFrames >= count) break;
        }

        var examples = windows.SelectMany(w => w.Voices).Where(v => v.Frames >= 80).Select(v => v.Vector);
        VoiceProfiles profiles = new(examples.ToArray());
        var activity = Vote(windows, profiles, count);
        Tracks.Smooth(activity);
        Refine(input, activity, profiles, embedding, cancellationToken);
        Tracks.PadSilence(activity);
        return (activity, profiles);
    }

    private static Voice[] ExtractVoices(double[] block, int[] labels, ISpeakerModel embedding, CancellationToken cancellationToken)
    {
        List<Voice> voices = [];
        for (int label = 1; label <= 3; ++label)
        {
            int frames = labels.Count(x => x == label);
            if (frames < 20) continue;

            var solo = new double[frames * Wave.Frame];
            int position = 0;
            for (int i = 0; i < labels.Length; ++i)
            {
                if (labels[i] != label) continue;
                block.AsSpan(i * Wave.Frame, Wave.Frame).CopyTo(solo.AsSpan(position));
                position += Wave.Frame;
            }
            var vector = embedding.Run(Wave.Upsample(solo), cancellationToken);
            voices.Add(new Voice(label, frames, VoiceProfiles.Normalize(vector)));
        }
        return [.. voices.OrderByDescending(x => x.Frames)];
    }

    private static int[] Vote(List<Window> windows, VoiceProfiles profiles, int count)
    {
        var votes = new int[count, 4];
        foreach (var window in windows)
        {
            int[] map = MapVoices(window.Voices, profiles);
            for (int i = 0; i < window.Labels.Length; ++i)
            {
                int local = window.Labels[i];
                // Pyannote classes 4..6 are the three pairs, all mean overlap in a two-person call.
                int mask = local >= 4 ? 3 : map[local];
                int weight = Math.Min(100, 1 + Math.Min(i, window.Labels.Length - 1 - i));
                votes[window.Start + i, mask] += weight;
            }
        }

        var activity = new int[count];
        for (int i = 0; i < count; ++i)
        {
            for (int mask = 1; mask <= 3; ++mask)
            {
                if (votes[i, mask] > votes[i, activity[i]]) activity[i] = mask;
            }
        }
        return activity;
    }

    private static int[] MapVoices(Voice[] voices, VoiceProfiles profiles)
    {
        int[] map = new int[4];
        foreach (var voice in voices)
            map[voice.Label] = profiles.Score(voice.Vector) > 0 ? 1 : 2;

        // A short interjection has an unreliable embedding. Use the other voice in this window.
        if (voices.Length == 2 && map[voices[0].Label] == map[voices[1].Label])
        {
            var weaker = voices.MinBy(v => Math.Abs(profiles.Score(v.Vector)) * Math.Sqrt(v.Frames))!;
            map[weaker.Label] = 3 - map[weaker.Label];
        }
        return map;
    }

    private static int[] Decode(float[] logits, int count)
    {
        if (logits.Length != 589 * 7 || Array.Exists(logits, x => !float.IsFinite(x)))
            throw new InvalidDataException("Expected 589 × 7 finite segmentation scores.");
        int[] labels = new int[count];
        for (int i = 0; i < count; ++i)
        {
            // Frame centres at 495 + 270*n on the 16 kHz waveform.
            int row = Math.Clamp((i * 160 + 80 - 495 + 135) / 270, 0, 588);
            var scores = logits.AsSpan(row * 7, 7);
            for (int j = 1; j < scores.Length; ++j)
            {
                if (scores[j] > scores[labels[i]]) labels[i] = j;
            }
        }
        return labels;
    }

    private static void Refine(double[] input, int[] activity, VoiceProfiles profiles,
        ISpeakerModel embedding, CancellationToken cancellationToken)
    {
        var pitch = PitchGuide.Learn(input, activity);
        foreach (var (start, end) in Tracks.Runs(activity))
        {
            if (activity[start] is not (1 or 2)) continue;
            if (end - start < 20)
            {
                if (start > 0 && end < activity.Length && activity[start - 1] == activity[end] && activity[end] is 1 or 2)
                    activity.AsSpan(start, end - start).Fill(activity[end]);
                continue;
            }

            int from = start * Wave.Frame;
            var samples = input.AsSpan(from, Math.Min(input.Length - from, (end - start) * Wave.Frame));
            if (IsTone(samples))
            {
                activity.AsSpan(start, end - start).Clear();
                continue;
            }

            // Check the turn independently in case the window grouped two different voices.
            var vector = embedding.Run(Wave.Upsample(samples[..Math.Min(samples.Length, 3 * Wave.Rate)]), cancellationToken);
            float score = profiles.Score(VoiceProfiles.Normalize(vector));
            if (Math.Abs(score) >= 0.18)
                activity.AsSpan(start, end - start).Fill(score > 0 ? 1 : 2);
            else if (Math.Abs(score) < 0.10 && samples.Length < Wave.Rate)
                pitch.Refine(samples, activity.AsSpan(start, end - start));
        }
    }

    private static bool IsTone(ReadOnlySpan<double> samples)
    {
        // For a steady sinusoid, x[n-1] + x[n+1] is proportional to x[n].
        double xx = 0, yy = 0, xy = 0;
        for (int i = 1; i < samples.Length - 1; ++i)
        {
            double x = samples[i], y = samples[i - 1] + samples[i + 1];
            xx += x * x;
            yy += y * y;
            xy += x * y;
        }
        return xy * xy > 0.998 * xx * yy;
    }
}
