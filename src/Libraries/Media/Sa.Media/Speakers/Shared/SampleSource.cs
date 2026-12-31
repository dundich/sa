using System.IO.Pipelines;
using System.Runtime.InteropServices;

namespace Sa.Media.Speakers.Shared;

// Borrowed spans are valid until the next Read. Reuse the overlap between
// neighbouring windows instead of decoding ten seconds at every two-second hop.
internal sealed class SampleSource
{
    internal const int Capacity = 10 * Wave.Rate;
    private readonly double[] _samples;
    private readonly Stream? _stream;
    private readonly long _dataStart;
    private readonly byte[]? _encoded;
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
        long bytes = header.ResolveDataSize(stream.Length - origin);
        if (header.NumChannels != 1)
            throw new InvalidDataException("Expected a mono WAV.");
        if (bytes <= 0 || bytes % _stride != 0 || bytes > stream.Length - _dataStart)
            throw new InvalidDataException("Empty or incomplete WAV.");
        if (bytes / _stride > (uint.MaxValue - 50) / sizeof(double))
            throw new InvalidDataException("Float64 output exceeds the RIFF size limit.");

        SampleRate = checked((int)header.SampleRate);
        Length = (int)(bytes / _stride);
        _samples = new double[Math.Min(Capacity, Length)];
        if (!header.IsIeeeFloat || _stride != sizeof(double))
        {
            _encoded = new byte[4096 * _stride];
            _convert = header.GetNormalizedConverter();
        }
    }

    public static async Task<SampleSource> OpenAsync(Stream stream, CancellationToken cancellationToken)
    {
        long origin = stream.Position;
        // Resolve unknown data lengths relative to the WAV origin, even for an embedded WAV.
        var pipe = PipeReader.Create(stream, new StreamPipeReaderOptions(leaveOpen: true));
        await using var reader = new AsyncWavReader(pipe, ownsReader: true);
        var header = await reader.GetHeaderAsync(cancellationToken).ConfigureAwait(false);
        return new SampleSource(stream, origin, header);
    }

    public ReadOnlySpan<double> Read(int position, int count)
    {
        if (_stream == null) return _samples.AsSpan(position, count);
        if (position < _start || position + count > _start + _valid)
            Refill(_stream, position);
        return _samples.AsSpan(position - _start, count);
    }

    private void Refill(Stream stream, int position)
    {
        int keep = position < _start ? 0 : Math.Max(0, _start + _valid - position);
        if (keep > 0) _samples.AsSpan(position - _start, keep).CopyTo(_samples);
        _start = position;
        _valid = Math.Min(Length - position, _samples.Length);
        stream.Position = _dataStart + (long)(position + keep) * _stride;
        var tail = _samples.AsSpan(keep, _valid - keep);
        if (_encoded == null)
            stream.ReadExactly(MemoryMarshal.AsBytes(tail));
        else
            Decode(stream, tail, _encoded);

        foreach (double value in tail)
        {
            if (!double.IsFinite(value) || Math.Abs(value) > 1)
                throw new InvalidDataException("Expected normalized samples in [-1, 1].");
        }
    }

    private void Decode(Stream stream, Span<double> tail, byte[] buffer)
    {
        while (!tail.IsEmpty)
        {
            int count = Math.Min(tail.Length, buffer.Length / _stride);
            stream.ReadExactly(buffer.AsSpan(0, count * _stride));
            for (int i = 0; i < count; ++i)
                tail[i] = _convert!(buffer.AsSpan(i * _stride, _stride));
            tail = tail[count..];
        }
    }
}
