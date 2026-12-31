using System.Buffers;
using System.IO.Pipelines;
using System.Runtime.CompilerServices;

namespace Sa.Media;


/// <summary>
/// Async WAV file reader for .NET
/// </summary>
public sealed class AsyncWavReader : IDisposable, IAsyncDisposable
{
    private static readonly StreamPipeReaderOptions StreamOptions = new(leaveOpen: true);
    private static readonly StreamPipeReaderOptions FileOptionsForPipe = new(bufferSize: 32768, leaveOpen: true);

    private readonly Lock _headerLock = new();
    private readonly PipeReader _reader;
    private readonly Stream? _stream;
    private readonly bool _ownsReader;
    private readonly bool _ownsStream;
    private Task<WavHeader>? _headerTask;
    private int _disposed;
    private long _position;
    private bool _endOfData;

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
        options ??= stream is FileStream ? FileOptionsForPipe : StreamOptions;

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

        var reader = PipeReader.Create(stream, FileOptionsForPipe);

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
    /// Fills the supplied buffer with one channel of normalized samples at the source rate.
    /// Returns the number of samples written, or zero at the end of the data chunk.
    /// </summary>
    /// <remarks>
    /// Channels are zero-based. The buffer must be nonempty and belongs to the caller.
    /// Reads advance the same frame cursor as ReadChannelChunksAsync. Do not overlap reads.
    /// Signed PCM is scaled by its negative full scale. IEEE values are not clipped.
    /// </remarks>
    public ValueTask<int> ReadChannelAsync(int channel, Memory<float> destination, CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(channel);
        if (destination.IsEmpty) throw new ArgumentException("Expected a nonempty sample buffer.", nameof(destination));
        return ReadFramesAsync(new WavBlock(channel, destination), destination.Length, cancellationToken);
    }

    /// <summary>
    /// Reads one channel in pooled batches. Each batch is valid until the next move or disposal.
    /// </summary>
    public async IAsyncEnumerable<AudioChunk> ReadChannelChunksAsync(
        int channel,
        int samplesPerBatch,
        AudioEncoding format = AudioEncoding.Pcm16BitSigned,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(channel);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(samplesPerBatch);
        int size = format.GetBytesPerSample();
        byte[] output = ArrayPool<byte>.Shared.Rent(checked(samplesPerBatch * size));
        try
        {
            var block = new WavBlock(channel, output, format);
            while (true)
            {
                long start = _position;
                int count = await ReadFramesAsync(block, samplesPerBatch, cancellationToken).ConfigureAwait(false);
                if (count == 0) yield break;
                yield return new AudioChunk(output.AsMemory(0, count * size), start, _endOfData);
                if (_endOfData) yield break;
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(output);
        }
    }

    // The destination contains interleaved L/R pairs. Return the number of complete frames.
    internal ValueTask<int> ReadStereoAsync(Memory<float> destination, CancellationToken cancellationToken)
    {
        if (destination.IsEmpty || destination.Length % 2 != 0)
            throw new ArgumentException("Expected a nonempty buffer of stereo pairs.", nameof(destination));
        return ReadFramesAsync(new WavBlock(null, destination), destination.Length / 2, cancellationToken);
    }

    // Echo can transform a batch in place until the next MoveNextAsync or disposal.
    internal async IAsyncEnumerable<Memory<float>> ReadInterleavedFloatChunksAsync(
        int framesPerBatch,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(framesPerBatch);
        float[] output = ArrayPool<float>.Shared.Rent(checked(framesPerBatch * 2));
        try
        {
            var batch = output.AsMemory(0, framesPerBatch * 2);
            while (true)
            {
                int count = await ReadStereoAsync(batch, cancellationToken).ConfigureAwait(false);
                if (count == 0) yield break;
                yield return output.AsMemory(0, count * 2);
                if (_endOfData) yield break;
            }
        }
        finally
        {
            ArrayPool<float>.Shared.Return(output);
        }
    }

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    private async ValueTask<int> ReadFramesAsync(WavBlock block, int capacity, CancellationToken cancellationToken)
    {
        var header = await GetHeaderAsync(cancellationToken).ConfigureAwait(false);
        block.Validate(header);
        int stride = header.BlockAlign;
        long remaining = header.HasDataSize ? (header.DataSize - _position) / stride : long.MaxValue;
        int target = (int)Math.Min(remaining, capacity);
        int written = 0;
        while (!_endOfData && written < target)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var result = await _reader.ReadAtLeastAsync(stride, cancellationToken).ConfigureAwait(false);
            var buffer = result.Buffer;
            var consumed = buffer.Start;
            try
            {
                if (result.IsCanceled) throw new OperationCanceledException(cancellationToken);
                int frames = (int)Math.Min(target - written, buffer.Length / stride);
                long bytes = (long)frames * stride;
                if (frames != 0)
                {
                    block.Decode(header, buffer.Slice(0, bytes), written);
                    consumed = buffer.GetPosition(bytes);
                    written += frames;
                    _position += bytes;
                }
                _endOfData = written == remaining || (result.IsCompleted && buffer.Length - bytes < stride);
            }
            finally
            {
                // Leave complete, unread frames available even if the producer has not yet written more.
                _reader.AdvanceTo(consumed);
            }
        }
        return written;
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
