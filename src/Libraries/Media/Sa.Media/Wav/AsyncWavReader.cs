using System.Buffers;
using System.IO.Pipelines;
using System.Runtime.CompilerServices;

namespace Sa.Media;


/// <summary>
/// Async WAV file reader for .NET
/// </summary>
public sealed class AsyncWavReader : IDisposable, IAsyncDisposable
{
    private readonly Lock _headerLock = new();
    private readonly PipeReader _reader;
    private readonly Stream? _stream;
    private readonly bool _ownsReader;
    private readonly bool _ownsStream;
    private Task<WavHeader>? _headerTask;
    private int _disposed;

    /// <summary>
    /// Creates a reader over the given pipe reader. The reader is not owned by this instance.
    /// </summary>
    /// <param name="reader">The pipe reader to read WAV data from.</param>
    public AsyncWavReader(PipeReader reader)
    {
        _reader = reader ?? throw new ArgumentNullException(nameof(reader));
        _ownsReader = false;
    }

    /// <summary>
    /// Creates a reader over the given pipe reader.
    /// </summary>
    /// <param name="reader">The pipe reader to read WAV data from.</param>
    /// <param name="ownsReader">If true, the pipe reader is completed when this instance is disposed.</param>
    public AsyncWavReader(PipeReader reader, bool ownsReader)
    {
        _reader = reader ?? throw new ArgumentNullException(nameof(reader));
        _ownsReader = ownsReader;
    }

    private AsyncWavReader(PipeReader reader, Stream stream, bool ownsStream)
    {
        _reader = reader;
        _stream = stream;
        _ownsReader = true;
        _ownsStream = ownsStream;
    }

    /// <summary>
    /// Creates a reader over the given stream. The stream is left open when the reader is disposed.
    /// </summary>
    /// <param name="stream">The readable stream containing WAV data.</param>
    /// <param name="options">Optional options for the underlying pipe reader.</param>
    /// <returns>A reader over the stream.</returns>
    public static AsyncWavReader Create(Stream stream, StreamPipeReaderOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(stream);
        if (!stream.CanRead) throw new ArgumentException("Stream must be readable", nameof(stream));

        // StreamPipeReaderOptions.LeaveOpen по умолчанию false: CompleteAsync() закрыл бы поток
        // вызывающего. Ридер владеет только своим PipeReader, но не чужим Stream.
        options ??= new StreamPipeReaderOptions(leaveOpen: true);

        var reader = PipeReader.Create(stream, options);

        // Поток не наш, но seekable-поток нужен, чтобы восстановить data size потоковых WAV.
        return new AsyncWavReader(reader, stream, ownsStream: false);
    }

    /// <summary>
    /// Creates a reader over the specified file.
    /// </summary>
    /// <param name="filePath">Path to the WAV file.</param>
    /// <param name="fileOptions">Optional options used to open the file.</param>
    /// <returns>A reader over the file.</returns>
    public static AsyncWavReader CreateFromFile(string filePath, FileStreamOptions? fileOptions = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(filePath);

        fileOptions ??= new FileStreamOptions
        {
            Access = FileAccess.Read,
            Mode = FileMode.Open,
            Share = FileShare.Read,
            Options = FileOptions.Asynchronous | FileOptions.SequentialScan
        };

        var stream = new FileStream(filePath, fileOptions);

        var reader = PipeReader.Create(stream);

        return new AsyncWavReader(reader, stream, ownsStream: true);
    }

    /// <summary>
    /// Reads and caches the WAV header.
    /// </summary>
    /// <param name="cancellationToken">
    /// Cancels only this caller's wait. A token cancelled before the call takes precedence
    /// even when the header is cached.
    /// </param>
    /// <returns>The parsed WAV header.</returns>
    public Task<WavHeader> GetHeaderAsync(CancellationToken cancellationToken)
    {
        // WaitAsync returns an already completed task even for a cancelled token.
        if (cancellationToken.IsCancellationRequested)
            return Task.FromCanceled<WavHeader>(cancellationToken);

        if (_headerTask is null)
        {
            lock (_headerLock)
            {
                // Заголовок парсится без внешнего токена: отмена одного вызова не должна
                // «отравлять» закэшированную задачу для всех последующих.
                _headerTask ??= ReadHeaderAsync();
            }
        }

        return cancellationToken.CanBeCanceled
            ? _headerTask.WaitAsync(cancellationToken)
            : _headerTask;
    }

    private async Task<WavHeader> ReadHeaderAsync()
    {
        long origin = _stream is { CanSeek: true } ? _stream.Position : 0;
        WavHeader header = await WavHeaderReader
            .ReadHeaderAsync(_reader, CancellationToken.None)
            .ConfigureAwait(false);

        // Для потоковых записей (data size == 0xFFFFFFFF) размер берём из длины файла,
        // иначе GetDuration()/обрезка по времени получают фиктивные ~13 часов.
        EnsureDataSize(header, origin);
        return header;
    }

    /// <summary>
    /// Reads PCM batches for a single channel.
    /// </summary>
    /// <remarks>
    /// В отличие от per-sample ридеров, читаем целыми кадрами и помечаем весь
    /// буфер pipe как просмотренный. Поэтому неполный кадр на границе буфера
    /// (например, <c>dataOffset = 78</c> при <c>blockAlign = 4</c>) не может
    /// зациклить <c>PipeReader.ReadAsync()</c>.
    /// </remarks>
    /// <param name="channel">Индекс канала (0-based).</param>
    /// <param name="samplesPerBatch">Число сэмплов на канал в одном чанке.</param>
    /// <param name="format">Целевой формат; PCM16 читается напрямую, без double.</param>
    /// <param name="cancellationToken">Токен отмены перечисления.</param>
    public async IAsyncEnumerable<AudioChunk> ReadChannelChunksAsync(
        int channel,
        int samplesPerBatch,
        AudioEncoding format = AudioEncoding.Pcm16BitSigned,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(channel);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(samplesPerBatch);

        WavHeader header = await GetHeaderAsync(cancellationToken).ConfigureAwait(false);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(channel, header.NumChannels);

        int frameSize = header.BlockAlign;
        int sampleSize = header.SampleSize;
        int bytesPerSample = format.GetBytesPerSample();

        // Явно объявленный размер 0 — это пустой data-чанк, а не «размер неизвестен».
        // Оба случая раньше попадали в long.MaxValue, и после пустого data-чанка читатель
        // отдавал как аудио байты следующих чанков (LIST/ID3 в конце файла).
        long remaining = header.HasDataSize ? header.DataSize : long.MaxValue;

        bool direct = format == AudioEncoding.Pcm16BitSigned
            && header.EffectiveAudioFormat == WaveFormatType.Pcm
            && header.BitsPerSample == 16;

        Func<ReadOnlySpan<byte>, double>? normalize = direct ? null : header.GetNormalizedConverter();
        Func<double, Memory<byte>, ReadOnlyMemory<byte>>? convert = direct ? null : SampleConverter.GetConverter(format);

        byte[] output = ArrayPool<byte>.Shared.Rent(samplesPerBatch * bytesPerSample);
        byte[] sample = direct ? [] : ArrayPool<byte>.Shared.Rent(sampleSize);

        try
        {
            var state = new ChannelChunkState
            {
                Remaining = remaining,
                // Нулевой data-чанк: читать нечего, и первый ReadAtLeastAsync не должен даже
                // запускаться — иначе он подхватит байты следующего чанка.
                Eof = remaining == 0
            };

            var encoder = new ChannelFrameEncoder(channel, sampleSize, bytesPerSample, direct, normalize, convert);

            while (!state.Eof)
            {
                cancellationToken.ThrowIfCancellationRequested();

                ReadResult result = await _reader
                    .ReadAtLeastAsync(frameSize, cancellationToken)
                    .ConfigureAwait(false);
                ReadOnlySequence<byte> buffer = result.Buffer;
                state.Consumed = buffer.Start;

                try
                {
                    buffer = FillChannelChunk(buffer, in encoder, output, sample, frameSize, samplesPerBatch, ref state);

                    state.Eof = state.Remaining <= 0 || (result.IsCompleted && buffer.Length < frameSize);

                    if (state.SamplesInChunk > 0 && (state.SamplesInChunk == samplesPerBatch || state.Eof))
                    {
                        yield return new AudioChunk(
                            output.AsMemory(0, state.SamplesInChunk * bytesPerSample),
                            state.Position - (long)state.SamplesInChunk * frameSize,
                            state.Eof);

                        state.SamplesInChunk = 0;
                    }
                }
                finally
                {
                    _reader.AdvanceTo(state.Consumed, buffer.End);
                }
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(output);
            if (!direct)
            {
                ArrayPool<byte>.Shared.Return(sample);
            }
        }
    }

    /// <summary>
    /// Внутренний чанковый ридер для Echo: тоже целыми кадрами, но сразу в
    /// нормализованные float и с обоими каналами в interleaved-порядке.
    /// </summary>
    internal async IAsyncEnumerable<ReadOnlyMemory<float>> ReadInterleavedFloatChunksAsync(
        int framesPerBatch,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(framesPerBatch);

        WavHeader header = await GetHeaderAsync(cancellationToken).ConfigureAwait(false);
        if (header.NumChannels != 2)
            throw new NotSupportedException($"Expected stereo WAV, found {header.NumChannels} channel(s).");

        int frameSize = header.BlockAlign;
        int sampleSize = header.SampleSize;
        Func<ReadOnlySpan<byte>, float> convert = header.GetNormalizedFloatConverter();

        // См. ReadChannelChunksAsync: размер 0 — это пустой data-чанк, а не «неизвестен».
        long remaining = header.HasDataSize ? header.DataSize : long.MaxValue;

        float[] output = ArrayPool<float>.Shared.Rent(framesPerBatch * 2);
        byte[] sample = ArrayPool<byte>.Shared.Rent(sampleSize);

        try
        {
            var state = new InterleavedChunkState
            {
                Remaining = remaining,
                // Пустой data-чанк: ни одного кадра, без обращения к пайпу (см. ReadChannelChunksAsync).
                Eof = remaining == 0
            };

            var decoder = new InterleavedFrameDecoder(sampleSize, frameSize, convert);

            while (!state.Eof)
            {
                cancellationToken.ThrowIfCancellationRequested();

                ReadResult result = await _reader
                    .ReadAtLeastAsync(frameSize, cancellationToken)
                    .ConfigureAwait(false);
                ReadOnlySequence<byte> buffer = result.Buffer;
                state.Consumed = buffer.Start;

                try
                {
                    buffer = FillInterleavedChunk(buffer, in decoder, output, sample, framesPerBatch, ref state);

                    state.Eof = state.Remaining <= 0 || (result.IsCompleted && buffer.Length < frameSize);

                    if (state.FramesInChunk > 0 && (state.FramesInChunk == framesPerBatch || state.Eof))
                    {
                        yield return output.AsMemory(0, state.FramesInChunk * 2);
                        state.FramesInChunk = 0;
                    }
                }
                finally
                {
                    _reader.AdvanceTo(state.Consumed, buffer.End);
                }
            }
        }
        finally
        {
            ArrayPool<float>.Shared.Return(output);
            ArrayPool<byte>.Shared.Return(sample);
        }
    }

    /// <summary>
    /// Копирует во <paramref name="output"/> столько целых кадров из буфера, сколько влезает
    /// в текущий чанк. Позиция чтения и остаток data-чанка живут в <paramref name="state"/>.
    /// </summary>
    private static ReadOnlySequence<byte> FillChannelChunk(
        ReadOnlySequence<byte> buffer,
        in ChannelFrameEncoder encoder,
        byte[] output,
        byte[] sample,
        int frameSize,
        int samplesPerBatch,
        ref ChannelChunkState state)
    {
        while (buffer.Length >= frameSize
               && state.SamplesInChunk < samplesPerBatch
               && state.Remaining > 0)
        {
            ReadOnlySequence<byte> frame = buffer.Slice(0, frameSize);
            encoder.WriteFrame(frame, output, sample, state.SamplesInChunk);

            buffer = buffer.Slice(frameSize);
            state.Consumed = buffer.Start;
            state.Position += frameSize;
            if (state.Remaining != long.MaxValue)
            {
                state.Remaining -= frameSize;
            }

            state.SamplesInChunk++;
        }

        return buffer;
    }

    /// <summary>
    /// То же для interleaved-ридера: кадр раскладывается в два float подряд.
    /// </summary>
    private static ReadOnlySequence<byte> FillInterleavedChunk(
        ReadOnlySequence<byte> buffer,
        in InterleavedFrameDecoder decoder,
        float[] output,
        byte[] sample,
        int framesPerBatch,
        ref InterleavedChunkState state)
    {
        while (buffer.Length >= decoder.FrameSize
               && state.FramesInChunk < framesPerBatch
               && state.Remaining > 0)
        {
            ReadOnlySequence<byte> frame = buffer.Slice(0, decoder.FrameSize);
            decoder.DecodeFrame(frame, output, sample, state.FramesInChunk);

            buffer = buffer.Slice(decoder.FrameSize);
            state.Consumed = buffer.Start;
            if (state.Remaining != long.MaxValue)
            {
                state.Remaining -= decoder.FrameSize;
            }

            state.FramesInChunk++;
        }

        return buffer;
    }

    private struct ChannelChunkState
    {
        public long Position;
        public int SamplesInChunk;
        public long Remaining;
        public bool Eof;
        public SequencePosition Consumed;
    }

    private struct InterleavedChunkState
    {
        public int FramesInChunk;
        public long Remaining;
        public bool Eof;
        public SequencePosition Consumed;
    }

    /// <summary>
    /// Извлекает из кадра сэмпл одного канала: PCM16 копируется напрямую,
    /// остальные форматы нормализуются в double и конвертируются в целевой.
    /// </summary>
    private readonly struct ChannelFrameEncoder
    {
        private readonly int _channel;
        private readonly int _sampleSize;
        private readonly int _bytesPerSample;
        private readonly bool _direct;
        private readonly Func<ReadOnlySpan<byte>, double>? _normalize;
        private readonly Func<double, Memory<byte>, ReadOnlyMemory<byte>>? _convert;

        public ChannelFrameEncoder(
            int channel,
            int sampleSize,
            int bytesPerSample,
            bool direct,
            Func<ReadOnlySpan<byte>, double>? normalize,
            Func<double, Memory<byte>, ReadOnlyMemory<byte>>? convert)
        {
            _channel = channel;
            _sampleSize = sampleSize;
            _bytesPerSample = bytesPerSample;
            _direct = direct;
            _normalize = normalize;
            _convert = convert;
        }

        public void WriteFrame(ReadOnlySequence<byte> frame, byte[] output, byte[] sample, int sampleIndex)
        {
            int written = sampleIndex * _bytesPerSample;

            if (_direct)
            {
                frame.Slice(_channel * _sampleSize, sizeof(short))
                    .CopyTo(output.AsSpan(written, sizeof(short)));
                return;
            }

            frame.Slice(_channel * _sampleSize, _sampleSize).CopyTo(sample);
            if (_normalize is null || _convert is null) throw new InvalidOperationException("Missing audio conversion delegates.");
            double value = _normalize(sample.AsSpan(0, _sampleSize));
            _convert(value, output.AsMemory(written, _bytesPerSample));
        }
    }

    private readonly struct InterleavedFrameDecoder
    {
        private readonly int _sampleSize;
        private readonly Func<ReadOnlySpan<byte>, float> _convert;

        public InterleavedFrameDecoder(int sampleSize, int frameSize, Func<ReadOnlySpan<byte>, float> convert)
        {
            _sampleSize = sampleSize;
            _convert = convert;
            FrameSize = frameSize;
        }

        public int FrameSize { get; }

        public void DecodeFrame(ReadOnlySequence<byte> frame, float[] output, byte[] sample, int frameIndex)
        {
            for (int channel = 0; channel < 2; channel++)
            {
                frame.Slice(channel * _sampleSize, _sampleSize).CopyTo(sample);
                output[frameIndex * 2 + channel] = _convert(sample.AsSpan(0, _sampleSize));
            }
        }
    }

    private void EnsureDataSize(WavHeader header, long origin)
    {
        if (header.HasDataSize || _stream is null || !_stream.CanSeek)
            return;

        long length;
        try
        {
            length = _stream.Length;
        }
        catch (NotSupportedException)
        {
            return;
        }

        long size = length - origin - header.DataOffset;

        // Отрицательное значение — заголовок длиннее файла, > uint.MaxValue — предел RIFF.
        if (size <= 0 || size > uint.MaxValue)
            return;

        header.DataSize = (uint)size;
    }

    /// <summary>
    /// Releases the resources held by the reader.
    /// </summary>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        if (_ownsReader)
        {
            _reader.Complete();
        }

        if (_ownsStream)
        {
            _stream?.Dispose();
        }
    }

    /// <summary>
    /// Asynchronously releases the resources held by the reader.
    /// </summary>
    /// <returns>A task that completes when the resources have been released.</returns>
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        if (_ownsReader)
        {
            await _reader.CompleteAsync().ConfigureAwait(false);
        }

        if (_ownsStream && _stream is not null)
        {
            await _stream.DisposeAsync().ConfigureAwait(false);
        }
    }
}
