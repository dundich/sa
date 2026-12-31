using Sa.Media;
using System.Buffers.Binary;
using System.IO.Pipelines;

namespace Sa.MediaTests;

/// <summary>
/// Новый чанковый ридер: батч считается в сэмплах на канал, неполный кадр на
/// границе буфера не должен зацикливать PipeReader.
/// </summary>
public sealed class ReadChannelChunksTests
{
    private const int Batch = 1024;

    private static CancellationToken TestToken => TestContext.Current.CancellationToken;

    [Fact]
    public async Task ReadChannel_ReusesCallerMemoryAcrossSmallBatches()
    {
        const int batches = 1024;
        const int size = 32;
        using var reader = CreateReader(BuildWav((batches + 1) * size, 0, 0), 4096);
        var buffer = new float[size];
        var token = TestToken;
        Assert.Equal(size, await reader.ReadChannelAsync(0, buffer, token));

        // MemoryStream completes synchronously. Exclude initialization and xUnit assertions.
        long before = GC.GetAllocatedBytesForCurrentThread();
        int total = 0;
        for (int i = 0; i < batches; i++)
            total += await reader.ReadChannelAsync(0, buffer, token);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        Assert.Equal(batches * size, total);
        Assert.InRange(allocated, 0, 4096);
    }

    [Fact]
    public async Task MonoPcm16_DecodesFullVectorsAndTailIntoSlice()
    {
        const int frames = 257;
        byte[] wav = BuildWav(0, 0, frames * sizeof(short));
        BinaryPrimitives.WriteUInt16LittleEndian(wav.AsSpan(22), 1);
        BinaryPrimitives.WriteInt32LittleEndian(wav.AsSpan(28), 16000);
        BinaryPrimitives.WriteUInt16LittleEndian(wav.AsSpan(32), sizeof(short));
        for (int i = 0; i < frames; i++)
            BinaryPrimitives.WriteInt16LittleEndian(wav.AsSpan(44 + 2 * i), (short)(short.MinValue + i * 255));

        using var reader = CreateReader(wav, 4096);
        var samples = new float[frames + 2];
        Assert.Equal(frames, await reader.ReadChannelAsync(0, samples.AsMemory(1, frames), TestToken));
        Assert.Equal(0f, samples[0]);
        Assert.Equal(0f, samples[^1]);
        for (int i = 0; i < frames; i++)
            Assert.Equal((short.MinValue + i * 255) / 32768f, samples[i + 1]);
    }

    [Fact]
    public async Task ReadStereo_WritesOnlyCompletePairsAndSharesChannelCursor()
    {
        using var reader = CreateReader(BuildWav(4, 26, 2, left: short.MinValue, right: 16384, trailingChunkBytes: 16), 64);
        float[] buffer = [7, 7, 7, 7, 7, 7];
        await Assert.ThrowsAsync<ArgumentException>(async () => await reader.ReadStereoAsync(buffer.AsMemory(0, 3), TestToken));
        await Assert.ThrowsAsync<ArgumentException>(async () => await reader.ReadStereoAsync(Memory<float>.Empty, TestToken));
        Assert.Equal(2, await reader.ReadStereoAsync(buffer.AsMemory(1, 4), TestToken));
        Assert.Equal(new float[] { 7, -1, .5f, -1, .5f, 7 }, buffer);
        Assert.Equal(1, await reader.ReadChannelAsync(1, buffer.AsMemory(0, 1), TestToken));
        Array.Fill(buffer, 7f);
        Assert.Equal(1, await reader.ReadStereoAsync(buffer, TestToken));
        Assert.Equal(new float[] { -1, .5f, 7, 7, 7, 7 }, buffer);
        Assert.Equal(0, await reader.ReadStereoAsync(buffer, TestToken));
    }

    [Fact]
    public async Task ReadChannel_FillsCallerBufferAndStopsBeforeMetadata()
    {
        byte[] wav = BuildWav(5, 26, 2, left: short.MinValue, right: 16384, trailingChunkBytes: 16);
        using var reader = CreateReader(wav, 64);
        float[] buffer = [7, 7, 7, 7, 7];
        Assert.Equal(3, await reader.ReadChannelAsync(1, buffer.AsMemory(1, 3), TestToken));
        Assert.Equal(new float[] { 7, .5f, .5f, .5f, 7 }, buffer);
        Assert.Equal(2, await reader.ReadChannelAsync(0, buffer, TestToken));
        Assert.Equal(new float[] { -1, -1, .5f, .5f, 7 }, buffer);
        Assert.Equal(0, await reader.ReadChannelAsync(0, buffer, TestToken));
        Assert.Empty(await CollectChunksAsync(reader));
    }

    [Fact]
    public async Task ReadChannel_ValidatesAndCancelsWithoutConsumingFrames()
    {
        using var reader = CreateReader(BuildWav(1, 0, 0), 64);
        float[] buffer = new float[1];
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(async () => await reader.ReadChannelAsync(-1, buffer, TestToken));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(async () => await reader.ReadChannelAsync(2, buffer, TestToken));
        await Assert.ThrowsAsync<ArgumentException>(async () => await reader.ReadChannelAsync(0, Memory<float>.Empty, TestToken));
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(TestToken);
        stop.Cancel();
        var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await reader.ReadChannelAsync(0, buffer, stop.Token));
        Assert.Equal(stop.Token, error.CancellationToken);
        Assert.Equal(1, await reader.ReadChannelAsync(0, buffer, TestToken));
    }

    [Fact]
    public async Task BufferedFrames_AreReadableWhileProducerIsIdle()
    {
        var pipe = new Pipe();
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(TestToken);
        stop.CancelAfter(TimeSpan.FromSeconds(5));
        try
        {
            await pipe.Writer.WriteAsync(BuildWav(6, 0, 0, trailingChunkBytes: 8), stop.Token);
            await using var reader = new AsyncWavReader(pipe.Reader, ownsReader: true);
            await foreach (var chunk in reader.ReadChannelChunksAsync(0, 2, cancellationToken: stop.Token))
            {
                Assert.Equal(0, chunk.Position);
                break;
            }
            Assert.Equal(2, await reader.ReadChannelAsync(0, new float[2], stop.Token));
            await using var stereo = reader.ReadInterleavedFloatChunksAsync(2, stop.Token).GetAsyncEnumerator(stop.Token);
            Assert.True(await stereo.MoveNextAsync());
            Assert.Equal(4, stereo.Current.Length);
            Assert.False(await stereo.MoveNextAsync());
            Assert.Equal(0, await reader.ReadChannelAsync(1, new float[2], stop.Token));
        }
        finally
        {
            await pipe.Writer.CompleteAsync();
        }
    }

    [Theory]
    [InlineData(AudioEncoding.Pcm8BitUnsigned)]
    [InlineData(AudioEncoding.Pcm16BitSigned)]
    [InlineData(AudioEncoding.Pcm24BitSigned)]
    [InlineData(AudioEncoding.Pcm32BitSigned)]
    [InlineData(AudioEncoding.IeeeFloat32Bit)]
    [InlineData(AudioEncoding.IeeeFloat64Bit)]
    public async Task FragmentedInput_DecodesAllEncodings(AudioEncoding encoding)
    {
        const int frames = 37;
        int width = encoding.GetBytesPerSample();
        int stride = width * 2;
        byte[] wav = BuildWav(0, 0, frames * stride);
        var format = encoding.GetWaveFormatType();
        BinaryPrimitives.WriteUInt16LittleEndian(wav.AsSpan(20), (ushort)format);
        BinaryPrimitives.WriteInt32LittleEndian(wav.AsSpan(28), 8000 * stride);
        BinaryPrimitives.WriteUInt16LittleEndian(wav.AsSpan(32), (ushort)stride);
        BinaryPrimitives.WriteUInt16LittleEndian(wav.AsSpan(34), (ushort)(8 * width));
        var encode = SampleConverter.GetConverter(encoding);
        var normalize = SampleConverter.GetNormalizedConverter(encoding);
        var expected = new float[frames];
        for (int i = 0; i < frames; i++)
        {
            var sample = encode((i - 18) / 16.0, wav.AsMemory(44 + i * stride + width, width));
            expected[i] = (float)normalize(sample.Span);
        }

        using var reader = CreateFragmentedReader(wav);
        float[] actual = new float[frames];
        Assert.Equal(frames, await reader.ReadChannelAsync(1, actual, TestToken));
        for (int i = 0; i < frames; i++)
            Assert.Equal(expected[i], actual[i], 1e-7f);

        foreach (var target in Enum.GetValues<AudioEncoding>())
        {
            using var encoded = CreateFragmentedReader(wav);
            var data = await CollectChunksAsync(encoded, target);
            int size = target.GetBytesPerSample();
            Assert.Equal(frames * size, data.Length);
            var reference = new byte[size];
            var convert = SampleConverter.GetConverter(target);
            for (int i = 0; i < frames; i++)
            {
                var sample = wav.AsSpan(44 + i * stride + width, width);
                if (encoding == AudioEncoding.Pcm16BitSigned && target == encoding)
                    sample.CopyTo(reference);
                else
                    convert(normalize(sample), reference);
                Assert.Equal(reference.AsSpan(), data.AsSpan(i * size, size));
            }
        }
    }

    private static async Task<byte[]> CollectChunksAsync(AsyncWavReader reader, AudioEncoding format = AudioEncoding.Pcm16BitSigned)
    {
        using var result = new MemoryStream();
        await foreach (var chunk in reader.ReadChannelChunksAsync(1, 7, format, TestToken))
            result.Write(chunk.Samples.Span);
        return result.ToArray();
    }

    private static AsyncWavReader CreateFragmentedReader(byte[] wav)
        => AsyncWavReader.Create(new FragmentedStream(wav), new StreamPipeReaderOptions(bufferSize: 16, minimumReadSize: 16));

    private sealed class FragmentedStream(byte[] wav) : MemoryStream(wav)
    {
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
            => base.ReadAsync(buffer[..Math.Min(buffer.Length, 5)], cancellationToken);
    }

    // TC-1.1 | F-11
    [Fact]
    public async Task ChunkSize_IsSamplesPerChannel()
    {
        byte[] wav = BuildWav(frames: 3000, junkSize: 0, extraDataBytes: 0);

        using AsyncWavReader reader = CreateReader(wav, bufferSize: 4096);
        List<int> lengths = [];
        await foreach (AudioChunk chunk in reader
            .ReadChannelChunksAsync(channel: 1, samplesPerBatch: Batch, cancellationToken: TestContext.Current.CancellationToken))
        {
            lengths.Add(chunk.Samples.Length);
        }

        Assert.Equal(new[] { 2048, 2048, 1904 }, lengths);
    }

    // TC-1.2 | F-11
    [Fact]
    public async Task UnalignedDataOffset_ReadsWholeFileWithoutSpinning()
    {
        // dataOffset = 78, blockAlign = 4: (4096 - 78) % 4 == 2.
        // Старый ReadSamplesPerChannelAsync здесь крутился на хвосте из 2 байт.
        byte[] wav = BuildWav(frames: 3000, junkSize: 26, extraDataBytes: 0);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using AsyncWavReader reader = CreateReader(wav, bufferSize: 4096);
        var header = await reader.GetHeaderAsync(cts.Token);

        long bytes = 0;
        long lastPosition = -1;
        await foreach (AudioChunk chunk in reader
            .ReadChannelChunksAsync(channel: 1, samplesPerBatch: Batch, cancellationToken: cts.Token)
            .WithCancellation(cts.Token))
        {
            bytes += chunk.Samples.Length;
            lastPosition = chunk.Position;
        }

        Assert.Equal((uint)78, header.DataOffset);
        Assert.Equal(6000, bytes);
        Assert.Equal(8192, lastPosition);
        Assert.False(cts.IsCancellationRequested);
    }

    // TC-1.3 | F-11
    [Fact]
    public async Task ChannelSelection_ReturnsOnlyRequestedChannel()
    {
        const int frames = 8;
        byte[] wav = BuildWav(frames, junkSize: 0, extraDataBytes: 0, left: 0x0102, right: 0x0304);

        using AsyncWavReader reader = CreateReader(wav, bufferSize: 4096);
        List<short> left = [];
        List<short> right = [];
        await foreach (AudioChunk chunk in reader
            .ReadChannelChunksAsync(channel: 0, samplesPerBatch: frames, cancellationToken: TestContext.Current.CancellationToken))
        {
            for (int i = 0; i < chunk.Samples.Length; i += 2)
                left.Add(BitConverter.ToInt16(chunk.Samples.Span[i..(i + 2)]));
        }

        using AsyncWavReader reader2 = CreateReader(wav, bufferSize: 4096);
        await foreach (AudioChunk chunk in reader2
            .ReadChannelChunksAsync(channel: 1, samplesPerBatch: frames, cancellationToken: TestContext.Current.CancellationToken))
        {
            for (int i = 0; i < chunk.Samples.Length; i += 2)
                right.Add(BitConverter.ToInt16(chunk.Samples.Span[i..(i + 2)]));
        }

        Assert.All(left, value => Assert.Equal(0x0102, value));
        Assert.All(right, value => Assert.Equal(0x0304, value));
        Assert.Equal(frames, left.Count);
        Assert.Equal(frames, right.Count);
    }

    // TC-1.4 | F-11
    [Fact]
    public async Task IncompleteLastFrame_IsDroppedWithoutException()
    {
        byte[] wav = BuildWav(frames: 10, junkSize: 0, extraDataBytes: 2);

        using AsyncWavReader reader = CreateReader(wav, bufferSize: 4096);
        List<AudioChunk> chunks = [];
        await foreach (AudioChunk chunk in reader
            .ReadChannelChunksAsync(channel: 0, samplesPerBatch: Batch, cancellationToken: TestContext.Current.CancellationToken))
        {
            chunks.Add(chunk);
        }

        Assert.Single(chunks);
        Assert.Equal(20, chunks[0].Samples.Length);
        Assert.True(chunks[0].IsEof);
    }

    // TC-1.5 | F-11
    [Fact]
    public async Task Cancellation_ThrowsOperationCanceledException()
    {
        byte[] wav = BuildWav(frames: 3000, junkSize: 26, extraDataBytes: 0);
        using var cts = new CancellationTokenSource();

        using AsyncWavReader reader = CreateReader(wav, bufferSize: 4096);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
        {
            await foreach (AudioChunk _ in reader
                .ReadChannelChunksAsync(channel: 0, samplesPerBatch: Batch, cancellationToken: cts.Token)
                .WithCancellation(cts.Token))
            {
                cts.Cancel();
            }
        });
    }

    // TC-1.6 | F-11
    [Fact]
    public async Task RealFile_ReadsWholeFileWithinDeadline()
    {
        string path = Path.Combine(AppContext.BaseDirectory, "data", "12345.wav");
        Assert.True(File.Exists(path), $"test data missing: {path}");

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using AsyncWavReader reader = AsyncWavReader.CreateFromFile(path);
        var header = await reader.GetHeaderAsync(cts.Token);

        long bytes = 0;
        int chunks = 0;
        await foreach (AudioChunk chunk in reader
            .ReadChannelChunksAsync(channel: 0, samplesPerBatch: Batch, cancellationToken: cts.Token)
            .WithCancellation(cts.Token))
        {
            bytes += chunk.Samples.Length;
            chunks++;
        }

        Assert.Equal(header.DataSize, (uint)bytes);
        Assert.Equal(13, chunks);
        Assert.False(cts.IsCancellationRequested);
    }

    // TC-1.7 | F-11
    [Fact]
    public async Task NonPcm16Format_ConvertsThroughNormalizedValue()
    {
        const int frames = 8;
        byte[] wav = BuildWav(frames, junkSize: 0, extraDataBytes: 0, left: 258, right: 772);

        using AsyncWavReader reader = CreateReader(wav, bufferSize: 4096);
        List<float> values = [];
        await foreach (AudioChunk chunk in reader
            .ReadChannelChunksAsync(0, frames, AudioEncoding.IeeeFloat32Bit, TestContext.Current.CancellationToken))
        {
            for (int i = 0; i < chunk.Samples.Length; i += 4)
                values.Add(BitConverter.ToSingle(chunk.Samples.Span[i..(i + 4)]));
        }

        Assert.Equal(frames, values.Count);
        Assert.All(values, value => Assert.Equal(258 / 32768f, value, 1e-6));
    }

    // TC-1.8 | F-11
    [Fact]
    public async Task EmptyDataChunk_YieldsNoSamplesAndDoesNotReadFollowingChunks()
    {
        // Явно объявленный data size = 0 — это пустая запись, а не «размер неизвестен».
        // Раньше оба случая попадали в long.MaxValue, и байты следующего LIST-чанка
        // уходили в результат как аудио.
        byte[] wav = BuildWav(frames: 0, junkSize: 0, extraDataBytes: 0, trailingChunkBytes: 8);

        using AsyncWavReader reader = CreateReader(wav, bufferSize: 4096);
        WavHeader header = await reader.GetHeaderAsync(TestContext.Current.CancellationToken);

        Assert.True(header.HasDataSize);
        Assert.Equal(0u, header.DataSize);

        List<AudioChunk> chunks = [];
        await foreach (AudioChunk chunk in reader
            .ReadChannelChunksAsync(channel: 0, samplesPerBatch: Batch, cancellationToken: TestContext.Current.CancellationToken))
        {
            chunks.Add(chunk);
        }

        Assert.Empty(chunks);
    }

    private static AsyncWavReader CreateReader(byte[] wav, int bufferSize)
        => AsyncWavReader.Create(
            new MemoryStream(wav),
            new StreamPipeReaderOptions(bufferSize: bufferSize, leaveOpen: true));

    private static byte[] BuildWav(
        int frames,
        int junkSize,
        int extraDataBytes,
        short left = 1234,
        short right = 5678,
        int trailingChunkBytes = 0)
    {
        int dataSize = frames * 4 + extraDataBytes;

        using MemoryStream stream = new();
        using BinaryWriter writer = new(stream);

        writer.Write("RIFF"u8.ToArray());
        writer.Write(0u);
        writer.Write("WAVE"u8.ToArray());

        writer.Write("fmt "u8.ToArray());
        writer.Write(16u);
        writer.Write((ushort)1);      // PCM
        writer.Write((ushort)2);      // stereo
        writer.Write(8000u);
        writer.Write(32000u);
        writer.Write((ushort)4);      // blockAlign
        writer.Write((ushort)16);

        if (junkSize > 0)
        {
            writer.Write("JUNK"u8.ToArray());
            writer.Write((uint)junkSize);
            writer.Write(new byte[junkSize]);
        }

        writer.Write("data"u8.ToArray());
        writer.Write((uint)dataSize);

        for (int i = 0; i < frames; i++)
        {
            writer.Write(left);
            writer.Write(right);
        }

        writer.Write(new byte[extraDataBytes]);

        if (trailingChunkBytes > 0)
        {
            // Метаданные после data: если размер data объявлен честно, эти байты аудио не являются.
            writer.Write("LIST"u8.ToArray());
            writer.Write((uint)trailingChunkBytes);
            writer.Write(new byte[trailingChunkBytes]);
        }

        writer.Flush();

        // RIFF size = file size - 8
        byte[] result = stream.ToArray();
        BitConverter.GetBytes(result.Length - 8).CopyTo(result, 4);
        return result;
    }
}
