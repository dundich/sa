using System.Buffers.Binary;

namespace Sa.Media.FFmpeg.Services;

/// <summary>Cheap structural checks on the requested muxer, independent of the destination extension.</summary>
internal static class OutputValidation
{
    // Only built-in encoding commands use this check. They run with -loglevel error.
    // Demuxers can report a damaged packet (e.g. an Ogg CRC mismatch) and still exit zero.
    internal static void CheckDiagnostics(DecodingErrorPolicy policy, string diagnostics)
    {
        if (policy == DecodingErrorPolicy.Strict && !string.IsNullOrWhiteSpace(diagnostics))
            throw new ProcessExecutionException(0, $"FFmpeg reported errors during conversion.{Environment.NewLine}{diagnostics}");
    }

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

        if (header[0] != 0xff || (header[1] & 0xe6) != 0xe2 || (header[2] & 0xf0) == 0xf0)
            return false;

        return HasAudioFrames(stream, header);
    }

    private static bool HasAudioFrames(FileStream stream, Span<byte> header)
    {
        // A seekable MP3 may consist of just the muxer's Info/Xing frame with zero audio frames.
        bool mono = (header[3] & 0xc0) == 0xc0;
        bool mpeg1 = (header[1] & 0x18) == 0x18;
        int sideInfo = mpeg1 ? (mono ? 17 : 32) : (mono ? 9 : 17);
        stream.Position += 4 + sideInfo - header.Length;
        if (stream.Length - stream.Position < header.Length) return false;
        stream.ReadExactly(header);
        if (!header.StartsWith("Info"u8) && !header.StartsWith("Xing"u8)) return true;
        return (header[7] & 1) == 0 || BinaryPrimitives.ReadUInt32BigEndian(header[8..]) != 0;
    }

    private static bool HasOggPage(FileStream stream)
    {
        // A complete first page may contain only identification headers. Require a page
        // with a positive granule position (decoded audio) and a complete nonempty payload.
        stream.Position = 0;
        Span<byte> page = stackalloc byte[27];
        Span<byte> segments = stackalloc byte[255];
        while (stream.Length - stream.Position >= page.Length)
        {
            stream.ReadExactly(page);
            if (!page.StartsWith("OggS"u8) || page[4] != 0) return false;
            int count = page[26];
            if (stream.Length - stream.Position < count) return false;
            var table = segments[..count];
            stream.ReadExactly(table);
            int size = 0;
            foreach (byte segment in table) size += segment;
            if (size > stream.Length - stream.Position) return false;
            if (size > 0 && BinaryPrimitives.ReadInt64LittleEndian(page[6..]) > 0) return true;
            stream.Position += size;
        }
        return false;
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
