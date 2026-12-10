using System.IO.Pipelines;

namespace Sa.Media;

internal static class WavHeaderReader
{
    static class Constants
    {
        public const uint Subchunk1IdJunk = 0x4B4E554A; // "JUNK"
        public const uint Subchunk1IdFmt = 0x20746D66; // "fmt "
        public const uint DataSubchunkId = 0x61746164; // "data"
        public const uint RiffChunkId = 0x46464952; // RIFF
        public const uint FormatWave = 0x45564157; //WAVE
    }

    public static async Task<WavHeader> ReadHeaderAsync(
        PipeReader pipe,
        CancellationToken cancellationToken = default)
    {
        BinaryPipeReader reader = new(pipe);

        RiffHeader riff = await ReadRiffHeaderAsync(reader, cancellationToken).ConfigureAwait(false);
        BaseFormat format = await ReadBaseFormatAsync(reader, cancellationToken).ConfigureAwait(false);

        // Расширения fmt-чанка: WAVE_FORMAT_EXTENSIBLE и произвольные хвосты (cbSize и т.п.).
        FormatExtension extension = await ReadFormatExtensionAsync(
            reader, format.AudioFormat, riff.Subchunk1Size, cancellationToken).ConfigureAwait(false);

        // Skip extra fmt data (e.g., for WAVE_FORMAT_EXTENSIBLE)
        var (dataOffset, dataSize) = await FindDataChunkAsync(reader, cancellationToken).ConfigureAwait(false);

        var header = new WavHeader
        {
            ChunkId = riff.ChunkId,
            ChunkSize = riff.ChunkSize,
            Format = riff.Format,
            Subchunk1Id = riff.Subchunk1Id,
            Subchunk1Size = riff.Subchunk1Size,
            AudioFormat = format.AudioFormat,
            NumChannels = format.NumChannels,
            SampleRate = format.SampleRate,
            ByteRate = format.ByteRate,
            BlockAlign = format.BlockAlign,
            BitsPerSample = format.BitsPerSample,
            ExtensionSize = extension.ExtensionSize,
            ValidBitsPerSample = extension.ValidBitsPerSample,
            ChannelMask = extension.ChannelMask,
            SubFormatGuid = extension.SubFormatGuid,
            // calculated
            DataOffset = (uint)dataOffset,
            DataSize = dataSize,
        };

        header.Validate();
        return header;
    }

    /// <summary>
    /// Читает RIFF/WAVE-обёртку, пропускает JUNK-чанки и находит заголовок "fmt ".
    /// </summary>
    private static async Task<RiffHeader> ReadRiffHeaderAsync(
        BinaryPipeReader reader,
        CancellationToken cancellationToken)
    {
        uint chunkId = await reader.ReadUInt32Async(cancellationToken).ConfigureAwait(false);
        uint chunkSize = await reader.ReadUInt32Async(cancellationToken).ConfigureAwait(false);
        uint format = await reader.ReadUInt32Async(cancellationToken).ConfigureAwait(false);

        if (chunkId != Constants.RiffChunkId || format != Constants.FormatWave)
            throw new NotSupportedException("ERROR: File is not a WAV file");

        uint subchunk1Id = await reader.ReadUInt32Async(cancellationToken).ConfigureAwait(false);

        // Skip JUNK chunks
        while (subchunk1Id == Constants.Subchunk1IdJunk)
        {
            uint junkSize = await reader.ReadUInt32Async(cancellationToken).ConfigureAwait(false);
            if (junkSize % 2 == 1) junkSize++; // align to even size
            await reader.SkipBytesAsync(junkSize, cancellationToken).ConfigureAwait(false);
            subchunk1Id = await reader.ReadUInt32Async(cancellationToken).ConfigureAwait(false);
        }

        // После JUNK-пропуска обязан идти "fmt " — иначе мы приняли бы чужой чанк за формат.
        if (subchunk1Id != Constants.Subchunk1IdFmt)
            throw new InvalidDataException($"Invalid WAV file: expected 'fmt ' chunk, found 0x{subchunk1Id:X8}");

        uint subchunk1Size = await reader.ReadUInt32Async(cancellationToken).ConfigureAwait(false);
        if (subchunk1Size < 16)
            throw new InvalidDataException($"Invalid WAV file: fmt chunk is too small ({subchunk1Size} bytes)");

        return new RiffHeader(chunkId, chunkSize, format, subchunk1Id, subchunk1Size);
    }

    /// <summary>
    /// Читает обязательные поля fmt-чанка (audioFormat, каналы, частоту, выравнивание).
    /// </summary>
    private static async Task<BaseFormat> ReadBaseFormatAsync(
        BinaryPipeReader reader,
        CancellationToken cancellationToken)
    {
        ushort audioFormatValue = await reader.ReadUInt16Async(cancellationToken).ConfigureAwait(false);
        WaveFormatType audioFormat = (WaveFormatType)audioFormatValue;

        if (audioFormat is not (WaveFormatType.Pcm or WaveFormatType.IeeeFloat or WaveFormatType.Extensible))
            throw new NotSupportedException($"Unsupported audio format: {audioFormat}");

        ushort numChannels = await reader.ReadUInt16Async(cancellationToken).ConfigureAwait(false);
        uint sampleRate = await reader.ReadUInt32Async(cancellationToken).ConfigureAwait(false);
        uint byteRate = await reader.ReadUInt32Async(cancellationToken).ConfigureAwait(false);
        ushort blockAlign = await reader.ReadUInt16Async(cancellationToken).ConfigureAwait(false);
        ushort bitsPerSample = await reader.ReadUInt16Async(cancellationToken).ConfigureAwait(false);

        return new BaseFormat(audioFormat, numChannels, sampleRate, byteRate, blockAlign, bitsPerSample);
    }

    private static async Task<FormatExtension> ReadFormatExtensionAsync(
        BinaryPipeReader reader,
        WaveFormatType audioFormat,
        uint subchunk1Size,
        CancellationToken cancellationToken)
    {
        if (subchunk1Size <= 16)
            return default;

        if (audioFormat == WaveFormatType.Extensible)
            return await ReadExtensibleFormatAsync(reader, subchunk1Size, cancellationToken).ConfigureAwait(false);

        // Обычный WAVEFORMATEX с лишними байтами в fmt — пропускаем.
        await reader.SkipBytesAsync(subchunk1Size - 16, cancellationToken).ConfigureAwait(false);
        return default;
    }

    /// <summary>
    /// WAVEFORMATEXTENSIBLE: cbSize(2) + wValidBitsPerSample(2) + dwChannelMask(4) + SubFormat(16).
    /// </summary>
    private static async Task<FormatExtension> ReadExtensibleFormatAsync(
        BinaryPipeReader reader,
        uint subchunk1Size,
        CancellationToken cancellationToken)
    {
        if (subchunk1Size < 40)
            throw new InvalidDataException($"Invalid WAV file: WAVE_FORMAT_EXTENSIBLE requires fmt size >= 40, got {subchunk1Size}");

        ushort extensionSize = await reader.ReadUInt16Async(cancellationToken).ConfigureAwait(false);
        ushort validBitsPerSample = await reader.ReadUInt16Async(cancellationToken).ConfigureAwait(false);
        int channelMask = await reader.ReadInt32Async(cancellationToken).ConfigureAwait(false);
        Guid subFormatGuid = await reader.ReadGuidAsync(cancellationToken).ConfigureAwait(false);

        if (subFormatGuid != WavHeader.PcmSubtypeGuid && subFormatGuid != WavHeader.IeeeFloatSubtypeGuid)
            throw new NotSupportedException($"WAVE_FORMAT_EXTENSIBLE with unsupported subformat: {subFormatGuid}");

        const int extensiblePayload = 2 + 2 + 4 + 16;
        if (subchunk1Size > 16 + extensiblePayload)
        {
            await reader.SkipBytesAsync(subchunk1Size - 16 - extensiblePayload, cancellationToken).ConfigureAwait(false);
        }

        return new FormatExtension(extensionSize, validBitsPerSample, channelMask, subFormatGuid);
    }

    private readonly record struct RiffHeader(
        uint ChunkId,
        uint ChunkSize,
        uint Format,
        uint Subchunk1Id,
        uint Subchunk1Size);

    private readonly record struct BaseFormat(
        WaveFormatType AudioFormat,
        ushort NumChannels,
        uint SampleRate,
        uint ByteRate,
        ushort BlockAlign,
        ushort BitsPerSample);

    private readonly record struct FormatExtension(
        ushort ExtensionSize,
        ushort ValidBitsPerSample,
        int ChannelMask,
        Guid SubFormatGuid);

    public static async Task<WavHeader> ReadHeaderAsync(
        string filePath,
        CancellationToken cancellationToken = default)
    {
        await using Stream stream = File.OpenRead(filePath);
        PipeReader pipe = PipeReader.Create(stream);
        try
        {
            return await ReadHeaderAsync(pipe, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            await pipe.CompleteAsync().ConfigureAwait(false);
        }
    }


    private static async Task<(long, uint dataSize)> FindDataChunkAsync(
        BinaryPipeReader reader, CancellationToken cancellationToken = default)
    {
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var chunkId = await reader.ReadUInt32Async(cancellationToken).ConfigureAwait(false);
            var chunkSize = await reader.ReadUInt32Async(cancellationToken).ConfigureAwait(false);

            if (chunkId == Constants.DataSubchunkId) // "data"
            {
                return (reader.Position, chunkSize); // возвращаем смещение и размер данных
            }

            // Пропускаем чанк (с выравниванием на чётную границу).
            // Чанк нулевого размера легален по RIFF: пустые LIST/ID3 /bext встречаются
            // в реальных файлах, и раньше такой файл отвергался целиком. Зацикливания это
            // не создаёт — id и size (8 байт) уже прочитаны, так что цикл всегда двигается
            // вперёд. (long) обязателен: (uint)chunkSize + 1 при 0xFFFFFFFF переполняется в 0.
            long paddedSize = (chunkSize % 2 == 0) ? chunkSize : (long)chunkSize + 1;
            if (paddedSize > 0)
                await reader.SkipBytesAsync(paddedSize, cancellationToken).ConfigureAwait(false);
        }
    }
}
