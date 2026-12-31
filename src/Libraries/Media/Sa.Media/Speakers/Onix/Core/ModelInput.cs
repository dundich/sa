using Sa.Media.Speakers.Shared;
using System.Buffers;

namespace Sa.Media.Speakers.Onix.Core;

// One scratch tensor per separation, shared by sequential model calls.
internal sealed class ModelInput : IDisposable
{
    private readonly IMemoryOwner<float> _buffer = MemoryPool<float>.Shared.Rent(2 * SampleSource.Capacity);

    public void Dispose() => _buffer.Dispose();

    public float[] Analyze(ISpeakerModel model, ReadOnlySpan<double> samples, CancellationToken cancellationToken)
        => Analyze(model, samples, samples.Length, cancellationToken);

    public float[] Analyze(ISpeakerModel model, ReadOnlySpan<double> samples, int paddedLength, CancellationToken cancellationToken)
    {
        var input = _buffer.Memory[..(2 * paddedLength)];
        var span = input.Span;
        for (int i = 0; i < samples.Length; ++i)
        {
            double next = i + 1 < samples.Length ? samples[i + 1] : samples.Length < paddedLength ? 0 : samples[i];
            span[2 * i] = (float)samples[i];
            span[2 * i + 1] = (float)((samples[i] + next) * 0.5);
        }
        span[(2 * samples.Length)..].Clear();
        return model.InferWindow(input, cancellationToken);
    }

    public float[] Separate(ISpeakerModel model, ReadOnlySpan<double> samples, CancellationToken cancellationToken)
    {
        int length = (samples.Length + 7) / 8 * 8;
        var input = _buffer.Memory[..length];
        var span = input.Span;
        for (int i = 0; i < samples.Length; ++i)
            span[i] = (float)samples[i];
        span[samples.Length..].Clear();
        var output = model.InferWindow(input, cancellationToken);
        if (output.Length != 2 * length) throw new InvalidDataException("Unexpected SepFormer shape.");
        return output;
    }
}
