using System.Buffers;
using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.InteropServices;

namespace Sa.Media;

// A null channel selects both interleaved stereo channels for Echo.
internal readonly struct WavBlock
{
    private readonly int? _channel;
    private readonly Memory<float> _samples;
    private readonly Memory<byte> _encoded;
    private readonly AudioEncoding _format;

    internal WavBlock(int? channel, Memory<float> samples)
    {
        _channel = channel;
        _samples = samples;
    }

    internal WavBlock(int channel, Memory<byte> encoded, AudioEncoding format)
    {
        _channel = channel;
        _encoded = encoded;
        _format = format;
    }

    internal void Validate(WavHeader header)
    {
        if (_channel is int channel)
            ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(channel, header.NumChannels);
        else if (!header.IsStereo)
            throw new NotSupportedException($"Expected stereo WAV, found {header.NumChannels} channel(s).");
    }

    internal void Decode(WavHeader header, ReadOnlySequence<byte> buffer, int offset)
    {
        if (buffer.IsSingleSegment)
        {
            DecodeSpan(header, buffer.FirstSpan, offset);
            return;
        }

        // Only a frame straddling a segment boundary needs a copy.
        int stride = header.BlockAlign;
        Span<byte> split = stackalloc byte[stride];
        var reader = new SequenceReader<byte>(buffer);
        while (!reader.End)
        {
            int frames = reader.UnreadSpan.Length / stride;
            if (frames == 0)
            {
                if (!reader.TryCopyTo(split)) throw new InvalidDataException("Incomplete WAV frame.");
                DecodeSpan(header, split, offset++);
                reader.Advance(stride);
            }
            else
            {
                int bytes = frames * stride;
                DecodeSpan(header, reader.UnreadSpan[..bytes], offset);
                offset += frames;
                reader.Advance(bytes);
            }
        }
    }

    private void DecodeSpan(WavHeader header, ReadOnlySpan<byte> source, int offset)
    {
        int sampleSize = header.SampleSize;
        int step = _channel.HasValue ? header.BlockAlign : sampleSize;
        int start = _channel.GetValueOrDefault() * sampleSize;
        int count = source.Length / step;
        if (!_samples.IsEmpty)
        {
            int index = _channel.HasValue ? offset : offset * 2;
            DecodeFloats(header, source[start..], step, _samples.Span.Slice(index, count));
            return;
        }

        int size = _format.GetBytesPerSample();
        var output = _encoded.Slice(offset * size, count * size);
        if (_format == AudioEncoding.Pcm16BitSigned && header.IsPcm && sampleSize == 2)
        {
            CopyPcm16(source[start..], step, output.Span);
        }
        else if (_format == AudioEncoding.IeeeFloat32Bit && sampleSize != 1 && BitConverter.IsLittleEndian)
        {
            // PCM8 uses the historical double rounding for encoded byte batches.
            DecodeFloats(header, source[start..], step, MemoryMarshal.Cast<byte, float>(output.Span));
        }
        else
        {
            var normalize = header.GetNormalizedConverter();
            var encode = SampleConverter.GetConverter(_format);
            for (int i = 0; i < count; i++)
                encode(normalize(source.Slice(start + i * step, sampleSize)), output.Slice(i * size, size));
        }
    }

    private static void CopyPcm16(ReadOnlySpan<byte> source, int step, Span<byte> output)
    {
        if (step == sizeof(short))
        {
            source.CopyTo(output);
            return;
        }
        var samples = MemoryMarshal.Cast<byte, short>(source);
        var target = MemoryMarshal.Cast<byte, short>(output);
        int stride = step / sizeof(short);
        for (int i = 0; i < target.Length; i++)
            target[i] = samples[i * stride];
    }

    private static void DecodeFloats(WavHeader header, ReadOnlySpan<byte> source, int step, Span<float> output)
    {
        if (header.IsPcm && header.BitsPerSample == 16)
        {
            DecodePcm16(source, step, output);
            return;
        }
        if (header.IsIeeeFloat && step == sizeof(float) && header.BitsPerSample == 32 && BitConverter.IsLittleEndian)
        {
            MemoryMarshal.Cast<byte, float>(source).CopyTo(output);
            return;
        }

        var decode = header.GetNormalizedFloatConverter();
        for (int i = 0; i < output.Length; i++)
            output[i] = decode(source[(i * step)..]);
    }

    private static void DecodePcm16(ReadOnlySpan<byte> source, int step, Span<float> output)
    {
        const float scale = 1f / 32768;
        int i = 0;
        // Mono recognition and interleaved stereo both consume contiguous PCM16.
        if (step == sizeof(short) && BitConverter.IsLittleEndian && Vector.IsHardwareAccelerated)
        {
            var samples = MemoryMarshal.Cast<byte, short>(source);
            for (; i <= output.Length - Vector<short>.Count; i += Vector<short>.Count)
            {
                Vector.Widen(new Vector<short>(samples[i..]), out var low, out var high);
                (Vector.ConvertToSingle(low) * scale).CopyTo(output[i..]);
                (Vector.ConvertToSingle(high) * scale).CopyTo(output[(i + Vector<float>.Count)..]);
            }
        }
        for (; i < output.Length; i++)
            output[i] = BinaryPrimitives.ReadInt16LittleEndian(source[(i * step)..]) * scale;
    }
}
