using System.Buffers;
using System.Buffers.Binary;

namespace Sa.Media.Echo.Core;

// ───────────────────────────────────────────────────────────────────
// Общие операции ввода-вывода WAV
// ───────────────────────────────────────────────────────────────────
internal static class WavIO
{
    /// <summary>
    /// Верхний предел для загрузки записи в память: 100 M кадров = 200 M float = ~800 МБ.
    /// Совпадает по порядку с HardInMemorySamples линейного режима.
    /// </summary>
    private const long MaxInMemoryFrames = 100_000_000;

    /// <summary>
    /// Читает стерео WAV в массив <see cref="float"/>, арендованный у <see cref="ArrayPool{T}"/>.
    /// Возвращает также фактическое число заполненных элементов (чётное: L,R пары).
    /// При успехе владение буфером передаётся вызывающему, который обязан вернуть его в пул:
    /// <c>ArrayPool&lt;float&gt;.Shared.Return(buffer)</c>.
    /// При ошибке/отмене метод возвращает буфер в пул сам (вызывающий ссылку не получает).
    /// </summary>
    public static async Task<(float[] Buffer, int Count)> ReadInterleavedFloatsAsync(
        AsyncWavReader reader, CancellationToken ct)
    {
        var header = await reader.GetHeaderAsync(ct).ConfigureAwait(false);
        long frameCount = header.ResolveDataSize() / header.BlockAlign;
        if (frameCount <= 0) throw new InvalidDataException("Cannot determine the size of the WAV data.");
        if (frameCount > MaxInMemoryFrames)
        {
            throw new NotSupportedException(
                $"Recording is too long for in-memory processing ({frameCount:N0} frames > {MaxInMemoryFrames:N0}). " +
                "Use EchoProcessingMode.MinimumMemory instead.");
        }

        int frames = (int)frameCount;
        float[] interleaved = ArrayPool<float>.Shared.Rent(frames * 2);

        try
        {
            int read = await reader.ReadStereoAsync(interleaved.AsMemory(0, frames * 2), ct).ConfigureAwait(false);
            return (interleaved, read * 2);
        }
        catch
        {
            ArrayPool<float>.Shared.Return(interleaved);
            throw;
        }
    }

    private const int FrameBytes = 2 * sizeof(short);
    private const int BatchBytes = EchoAnalysis.BatchFrames * FrameBytes;

    public static async Task WriteWavFileAsync(
        Stream stream, int sampleRate, ReadOnlyMemory<float> audio, CancellationToken cancellationToken)
    {
        var buffer = ArrayPool<byte>.Shared.Rent(BatchBytes);
        try
        {
            await stream.WriteAsync(Header(buffer, sampleRate, audio.Length / 2), cancellationToken).ConfigureAwait(false);
            while (!audio.IsEmpty)
            {
                int count = Math.Min(audio.Length, EchoAnalysis.BatchFrames * 2);
                await stream.WriteAsync(Encode(buffer, audio.Span[..count]), cancellationToken).ConfigureAwait(false);
                audio = audio[count..];
            }
        }
        finally { ArrayPool<byte>.Shared.Return(buffer); }
    }

    public static async Task WriteWavStreamAsync(
        Stream stream, int sampleRate, long frames, IAsyncEnumerable<ReadOnlyMemory<float>> audio, CancellationToken ct)
    {
        var buffer = ArrayPool<byte>.Shared.Rent(BatchBytes);
        try
        {
            await stream.WriteAsync(Header(buffer, sampleRate, frames), ct).ConfigureAwait(false);
            long written = 0;
            await foreach (var batch in audio.WithCancellation(ct).ConfigureAwait(false))
            {
                await stream.WriteAsync(Encode(buffer, batch.Span), ct).ConfigureAwait(false);
                written += batch.Length / 2;
            }
            if (written != frames)
                throw new InvalidDataException("WAV length changed between analysis and rendering.");
        }
        finally { ArrayPool<byte>.Shared.Return(buffer); }
    }

    private static ReadOnlyMemory<byte> Encode(byte[] buffer, ReadOnlySpan<float> samples)
    {
        for (int i = 0; i < samples.Length; i++)
        {
            short value = (short)(Math.Clamp(samples[i], -1f, 1f) * 32767);
            BinaryPrimitives.WriteInt16LittleEndian(buffer.AsSpan(i * sizeof(short)), value);
        }
        return buffer.AsMemory(0, samples.Length * sizeof(short));
    }

    private static ReadOnlyMemory<byte> Header(byte[] buffer, int sampleRate, long frames)
    {
        if (frames > (int.MaxValue - 36) / FrameBytes)
            throw new InvalidOperationException("WAV output exceeds the 2 GiB limit.");
        int dataSize = (int)frames * FrameBytes;
        "RIFF"u8.CopyTo(buffer);
        BinaryPrimitives.WriteInt32LittleEndian(buffer.AsSpan(4), 36 + dataSize);
        "WAVEfmt "u8.CopyTo(buffer.AsSpan(8));
        BinaryPrimitives.WriteInt32LittleEndian(buffer.AsSpan(16), 16);
        BinaryPrimitives.WriteInt16LittleEndian(buffer.AsSpan(20), 1);
        BinaryPrimitives.WriteInt16LittleEndian(buffer.AsSpan(22), 2);
        BinaryPrimitives.WriteInt32LittleEndian(buffer.AsSpan(24), sampleRate);
        BinaryPrimitives.WriteInt32LittleEndian(buffer.AsSpan(28), sampleRate * FrameBytes);
        BinaryPrimitives.WriteInt16LittleEndian(buffer.AsSpan(32), FrameBytes);
        BinaryPrimitives.WriteInt16LittleEndian(buffer.AsSpan(34), 16);
        "data"u8.CopyTo(buffer.AsSpan(36));
        BinaryPrimitives.WriteInt32LittleEndian(buffer.AsSpan(40), dataSize);
        return buffer.AsMemory(0, 44);
    }
}
