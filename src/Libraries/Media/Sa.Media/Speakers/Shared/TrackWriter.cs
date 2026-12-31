using System.Buffers;
using System.Runtime.InteropServices;

namespace Sa.Media.Speakers.Shared;

internal readonly record struct SeparatedBlock(double[] A, double[] B, int Start, int End)
{
    public (double First, double Second) At(int sample, int rate, double original)
    {
        if (rate == Wave.Rate) return (A[sample - Start], B[sample - Start]);

        // Interpolate the difference of the two estimates. Reconstruct their sum
        // from the native sample, sharing frequencies outside the model band.
        long time = (long)sample * Wave.Rate;
        int i = (int)(time / rate) - Start;
        int next = Math.Min(i + 1, End - Start - 1);
        double fraction = (time % rate) / (double)rate;
        double difference = (1 - fraction) * (A[i] - B[i]) + fraction * (A[next] - B[next]);
        double first = (original + difference) * 0.5;
        return (first, original - first);
    }
}

// Input turns arrive in order. Only the two sides of the next fade can still
// change, so all earlier samples can be written even to a non-seekable stream.
internal sealed class TrackWriter : IDisposable
{
    private const int Block = 8192;
    private readonly SampleSource _input;
    private readonly Stream? _first;
    private readonly Stream? _second;
    private readonly int _fade;
    private readonly double[] _a;
    private readonly double[] _b;
    private bool _returned;
    private int _origin;
    private int _used;

    public TrackWriter(SampleSource input, Stream? first = null, Stream? second = null)
    {
        _input = input;
        _first = first;
        _second = second;
        _fade = input.SampleRate / 100;
        if (first == null || second == null)
        {
            _a = new double[input.Length];
            _b = new double[input.Length];
            return;
        }

        Wave.WriteHeader(first, input.Length, input.SampleRate);
        Wave.WriteHeader(second, input.Length, input.SampleRate);
        int capacity = Block + 2 * _fade;
        _a = ArrayPool<double>.Shared.Rent(capacity);
        _b = ArrayPool<double>.Shared.Rent(capacity);
        // Fades accumulate into both tracks, including silent regions.
        Array.Clear(_a);
        Array.Clear(_b);
    }

    public void Dispose()
    {
        if (_first == null || _second == null || _returned) return;
        _returned = true;
        ArrayPool<double>.Shared.Return(_a);
        ArrayPool<double>.Shared.Return(_b);
    }

    public (double[] First, double[] Second) Buffers => (_a, _b);

    public void Add(int from, int to, int mask, SeparatedBlock? split, CancellationToken cancellationToken)
    {
        int start = NativeIndex(from), end = NativeIndex(to);
        int limit = Math.Min(_input.Length, end + _fade);
        for (int i = Math.Max(0, start - _fade); i < limit; i += Block)
        {
            cancellationToken.ThrowIfCancellationRequested();
            FlushTo(Math.Min(i, Math.Max(0, end - _fade)), cancellationToken);
            int count = Math.Min(Block, limit - i);
            Mix(_input.Read(i, count), i, start, end, mask, split);
            _used = Math.Max(_used, i + count - _origin);
        }
    }

    public void Complete(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        FlushTo(_input.Length, cancellationToken);
    }

    private int NativeIndex(int position) =>
        (int)Math.Min(_input.Length, ((long)position * _input.SampleRate + Wave.Rate - 1) / Wave.Rate);

    private void Mix(ReadOnlySpan<double> samples, int offset, int start, int end, int mask, SeparatedBlock? split)
    {
        for (int j = 0; j < samples.Length; j++)
        {
            int i = offset + j;
            double gain = Math.Clamp(Math.Min(i - start + _fade, end - i + _fade) / (2.0 * _fade), 0, 1);
            var (a, b) = split?.At(i, _input.SampleRate, samples[j])
                ?? (mask == 1 ? (samples[j], 0d) : (0d, samples[j]));
            _a[i - _origin] = Math.Clamp(_a[i - _origin] + gain * a, -1, 1);
            _b[i - _origin] = Math.Clamp(_b[i - _origin] + gain * b, -1, 1);
        }
    }

    private void FlushTo(int position, CancellationToken cancellationToken)
    {
        if (_first == null || _second == null) return;
        while (position > _origin)
        {
            cancellationToken.ThrowIfCancellationRequested();
            int count = Math.Min(position - _origin, _a.Length);
            int keep = Math.Max(0, _used - count);
            Write(_first, _a, count, keep);
            Write(_second, _b, count, keep);
            _used = keep;
            _origin += count;
        }
    }

    private static void Write(Stream stream, double[] buffer, int count, int keep)
    {
        stream.Write(MemoryMarshal.AsBytes(buffer.AsSpan(0, count)));
        if (keep > 0) buffer.AsSpan(count, keep).CopyTo(buffer);
        buffer.AsSpan(keep, count).Clear();
    }
}
