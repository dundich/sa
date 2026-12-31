using Sa.Media.Speakers.Shared;

namespace Sa.Media.Speakers.Onix.Core;

// One scratch tensor per separation, shared by sequential model calls.
internal sealed class ModelInput
{
    private readonly float[] _buffer = new float[2 * SampleSource.Capacity];

    public float[] Analyze(ISpeakerModel model, ReadOnlySpan<double> samples, CancellationToken cancellationToken)
    {
        for (int i = 0; i < samples.Length; ++i)
        {
            _buffer[2 * i] = (float)samples[i];
            _buffer[2 * i + 1] = (float)((samples[i] + samples[Math.Min(i + 1, samples.Length - 1)]) * 0.5);
        }
        return model.InferWindow(_buffer.AsMemory(0, 2 * samples.Length), cancellationToken);
    }

    public float[] Separate(ISpeakerModel model, ReadOnlySpan<double> samples, CancellationToken cancellationToken)
    {
        int length = (samples.Length + 7) / 8 * 8;
        for (int i = 0; i < samples.Length; ++i)
            _buffer[i] = (float)samples[i];
        _buffer.AsSpan(samples.Length, length - samples.Length).Clear();
        var output = model.InferWindow(_buffer.AsMemory(0, length), cancellationToken);
        if (output.Length != 2 * length) throw new InvalidDataException("Unexpected SepFormer shape.");
        return output;
    }
}
