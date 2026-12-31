namespace Sa.Media.Speakers.Fft.Core;

internal static class Turns
{
    // Two-state Viterbi decoder. The score difference is sufficient, and two
    // bits per frame record which predecessor wins in each state.
    public static void Assign(Span<VoiceFrame> frames, ReadOnlySpan<sbyte> features, PitchRange range, FftOptions options,
        CancellationToken cancellationToken)
    {
        var voice = features.IsEmpty ? null : new VoicePrint();
        voice?.Learn(frames, features, range);
        double difference = 0;
        for (int i = 0; i < frames.Length; ++i)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ref var f = ref frames[i];
            double strength = Math.Clamp((f.Strength - 80) / 85d, 0, 1);
            double volume = Math.Clamp((f.Level - range.Gate) / 15d, 0, 1);
            double cost = 2 + options.SwitchPenalty * volume;
            f.Mask = difference > cost ? (byte)2 : difference < -cost ? (byte)1 : (byte)0;
            double tone = range.Vote(f.Pitch) * strength;
            double timbre = voice?.Score(features.Slice(i * VoicePrint.Bands, VoicePrint.Bands)) ?? 0;
            difference = Math.Clamp(difference, -cost, cost) + volume * (tone + options.TimbreWeight * timbre);
        }

        Backtrack(frames, range, difference > 0 ? (byte)2 : (byte)1);
    }

    private static void Backtrack(Span<VoiceFrame> frames, PitchRange range, byte state)
    {
        int next = 30;
        for (int i = frames.Length - 1; i >= 0; i--)
        {
            ref var f = ref frames[i];
            byte previous = f.Mask;
            next = f.Level > range.Gate ? 0 : next + 1;
            f.Mask = next < 10 ? state : (byte)0;
            if (previous != 0) state = previous;
        }
        for (int i = 1, tail = 0; i < frames.Length; i++)
        {
            tail = frames[i - 1].Level > range.Gate ? 10 : tail - 1;
            if (tail > 0 && frames[i].Mask == 0) frames[i].Mask = frames[i - 1].Mask;
        }
    }
}
