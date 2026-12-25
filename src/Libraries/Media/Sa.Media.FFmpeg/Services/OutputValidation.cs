using System.Buffers.Binary;

namespace Sa.Media.FFmpeg.Services;

/// <summary>Cheap structural checks on the requested muxer, independent of the destination extension.</summary>
internal static class OutputValidation
{
    internal static bool IsValid(FileInfo file, string format)
    {
        long size = file.Length;
        if (size == 0) return false;
        if (format == "s16le") return size % 2 == 0;
        if (format == "f32le") return size % 4 == 0;
        if (size < 12) return false;

        using var stream = file.OpenRead();
        Span<byte> header = stackalloc byte[12];
        stream.ReadExactly(header);
        return format switch
        {
            "wav" => header.StartsWith("RIFF"u8) && header[8..].SequenceEqual("WAVE"u8) && HasWaveData(stream, BinaryPrimitives.ReadUInt32LittleEndian(header[4..])),
            "ogg" => header.StartsWith("OggS"u8) && header[4] == 0 && HasOggPage(stream),
            "mp3" => HasMp3Frame(stream, header),
            _ => false
        };
    }

    private static bool HasMp3Frame(FileStream stream, Span<byte> header)
    {
        if (header.StartsWith("ID3"u8))
        {
            // ID3v2 stores the tag size in four seven-bit bytes, excluding the header.
            int size = 0;
            foreach (byte value in header[6..10])
            {
                if (value >= 128) return false;
                size = (size << 7) | value;
            }
            stream.Position = 10 + size;
            if (stream.Length - stream.Position < header.Length) return false;
            stream.ReadExactly(header);
        }

        return header[0] == 0xff && (header[1] & 0xe6) == 0xe2 && (header[2] & 0xf0) != 0xf0;
    }

    private static bool HasOggPage(FileStream stream)
    {
        stream.Position = 26;
        int count = stream.ReadByte();
        if (count <= 0 || stream.Length - stream.Position < count) return false;
        Span<byte> segments = stackalloc byte[count];
        stream.ReadExactly(segments);
        int size = 0;
        foreach (byte segment in segments) size += segment;
        return size > 0 && size <= stream.Length - stream.Position;
    }

    private static bool HasWaveData(FileStream stream, uint riffSize)
    {
        if (riffSize != uint.MaxValue && riffSize != stream.Length - 8) return false;
        // FFmpeg can insert fmt extensions, fact or metadata before data. Skip their bodies.
        Span<byte> chunk = stackalloc byte[8];
        bool hasFormat = false;
        while (stream.Length - stream.Position >= chunk.Length)
        {
            stream.ReadExactly(chunk);
            long length = BinaryPrimitives.ReadUInt32LittleEndian(chunk[4..]);
            long remaining = stream.Length - stream.Position;
            if (chunk.StartsWith("data"u8))
                return hasFormat && length > 0 && (length <= remaining || (length == uint.MaxValue && remaining > 0));
            if (length > remaining) return false;
            if (chunk.StartsWith("fmt "u8)) hasFormat = length >= 16;
            stream.Position += length + (length & 1);
        }

        return false;
    }
}
