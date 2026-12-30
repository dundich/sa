using System.Runtime.InteropServices;

namespace Sa.Media.Speakers;

internal static class Wave
{
    public const int Rate = 8000;
    public const int Frame = Rate / 100; // 10 ms

    public static async Task<double[]> ReadAsync(string path, CancellationToken cancellationToken)
    {
        await using var reader = AsyncWavReader.CreateFromFile(path);
        var header = await reader.GetHeaderAsync(cancellationToken);
        if (header.NumChannels != 1 || header.SampleRate != Rate)
            throw new InvalidDataException("Expected a mono 8 kHz WAV.");
        if (header.DataSize == 0 || header.DataSize % header.BlockAlign != 0 ||
            header.DataSize > new FileInfo(path).Length - header.DataOffset)
        {
            throw new InvalidDataException("Empty or incomplete WAV.");
        }

        var data = new double[checked((int)(header.DataSize / header.BlockAlign))];
        int offset = 0;
        await foreach (var chunk in reader.ReadChannelChunksAsync(0, Rate, AudioEncoding.IeeeFloat64Bit, cancellationToken))
        {
            MemoryMarshal.Cast<byte, double>(chunk.Samples.Span).CopyTo(data.AsSpan(offset));
            offset += chunk.Samples.Length / sizeof(double);
        }
        if (offset != data.Length || Array.Exists(data, x => !double.IsFinite(x)))
            throw new InvalidDataException("Incomplete audio or non-finite samples.");
        return data;
    }

    public static void Write(Stream stream, double[] data)
    {
        int bytes = checked(data.Length * sizeof(double));
        using BinaryWriter writer = new(stream, System.Text.Encoding.UTF8, leaveOpen: true);
        writer.Write("RIFF"u8);
        writer.Write(checked(50 + bytes));
        writer.Write("WAVEfmt "u8);
        writer.Write(18);
        writer.Write((ushort)3); // IEEE float
        writer.Write((ushort)1);
        writer.Write(Rate);
        writer.Write(Rate * sizeof(double));
        writer.Write((ushort)sizeof(double));
        writer.Write((ushort)64);
        writer.Write((ushort)0);
        writer.Write("fact"u8);
        writer.Write(4);
        writer.Write(data.Length);
        writer.Write("data"u8);
        writer.Write(bytes);
        writer.Write(MemoryMarshal.AsBytes(data.AsSpan()));
    }

    // The call is 8 kHz. Only the two analysis models need a 16 kHz copy.
    public static float[] Upsample(ReadOnlySpan<double> samples)
    {
        var result = new float[2 * samples.Length];
        for (int i = 0; i < samples.Length; ++i)
        {
            result[2 * i] = (float)samples[i];
            result[2 * i + 1] = (float)((samples[i] + samples[Math.Min(i + 1, samples.Length - 1)]) * 0.5);
        }
        return result;
    }
}
