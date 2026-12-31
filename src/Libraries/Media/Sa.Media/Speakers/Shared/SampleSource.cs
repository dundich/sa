using System.Buffers;
using System.Runtime.InteropServices;

namespace Sa.Media.Speakers.Shared;

// Borrowed spans are valid until the next Read. Reuse the overlap between
// neighbouring windows instead of decoding ten seconds at every two-second hop.
internal sealed class SampleSource : IDisposable
{
    internal const int Capacity = 10 * Wave.Rate;
    private readonly Memory<double> _samples;
    private readonly IMemoryOwner<double>? _owner;
    private readonly Stream? _stream;
    private readonly long _dataStart;
    private readonly int _stride;
    private readonly Func<ReadOnlySpan<byte>, double>? _convert;
    private int _start;
    private int _valid;

    public int Length { get; }
    public int SampleRate { get; }

    public SampleSource(double[] samples, int sampleRate = Wave.Rate)
    {
        _samples = samples;
        SampleRate = sampleRate;
        Length = samples.Length;
    }

    private SampleSource(Stream stream, long origin, WavHeader header)
    {
        _stream = stream;
        _dataStart = origin + header.DataOffset;
        _stride = header.BlockAlign;
        long bytes = header.HasDataSize ? header.DataSize : stream.Length - _dataStart;
        if (header.NumChannels != 1)
            throw new InvalidDataException("Expected a mono WAV.");
        if (bytes <= 0 || bytes % _stride != 0 || bytes > stream.Length - _dataStart)
            throw new InvalidDataException("Empty or incomplete WAV.");
        if (bytes / _stride > (uint.MaxValue - 50) / sizeof(double))
            throw new InvalidDataException("Float64 output exceeds the RIFF size limit.");

        SampleRate = checked((int)header.SampleRate);
        Length = (int)(bytes / _stride);
        if (!header.IsIeeeFloat || _stride != sizeof(double) || !BitConverter.IsLittleEndian)
            _convert = header.GetNormalizedConverter();

        int capacity = Math.Min(Capacity, Length);
        _owner = MemoryPool<double>.Shared.Rent(capacity);
        _samples = _owner.Memory[..capacity];
    }

    public void Dispose() => _owner?.Dispose();

    public static async Task<SampleSource> OpenAsync(Stream stream, CancellationToken cancellationToken)
    {
        long origin = stream.Position;
        await using var reader = AsyncWavReader.Create(stream);
        var header = await reader.GetHeaderAsync(cancellationToken).ConfigureAwait(false);
        return new SampleSource(stream, origin, header);
    }

    public ReadOnlySpan<double> Read(int position, int count)
    {
        if (_stream == null) return _samples.Span.Slice(position, count);
        if (count > _samples.Length || position < 0 || count < 0 || position > Length - count)
            throw new ArgumentOutOfRangeException(nameof(count));
        if (position < _start || position + count > _start + _valid)
            Refill(_stream, position);
        return _samples.Span.Slice(position - _start, count);
    }

    private void Refill(Stream stream, int position)
    {
        int keep = position < _start ? 0 : Math.Max(0, _start + _valid - position);
        if (keep > 0) _samples.Span.Slice(position - _start, keep).CopyTo(_samples.Span);
        _start = position;
        _valid = Math.Min(Length - position, _samples.Length);
        stream.Position = _dataStart + (long)(position + keep) * _stride;
        var tail = _samples.Span.Slice(keep, _valid - keep);
        // Read into the end of the destination. Each decoded double is at most
        // eight bytes, so forward expansion never overwrites the next encoded sample.
        var encoded = MemoryMarshal.AsBytes(tail)[^(tail.Length * _stride)..];
        stream.ReadExactly(encoded);
        if (_convert != null)
        {
            for (int i = 0; i < tail.Length; ++i)
                tail[i] = _convert(encoded.Slice(i * _stride, _stride));
        }

        foreach (double value in tail)
        {
            if (!double.IsFinite(value) || Math.Abs(value) > 1)
                throw new InvalidDataException("Expected normalized samples in [-1, 1].");
        }
    }
}
