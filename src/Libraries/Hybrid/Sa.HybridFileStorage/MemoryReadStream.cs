namespace Sa.HybridFileStorage;

/// <summary>Reusable, seekable reader for a single immutable InMemory entry.</summary>
internal sealed class MemoryReadStream : Stream
{
    private byte[]? _data;
    private int _position;
    private int _lastCount;
    private Task<int>? _lastRead;

    internal void Open(byte[] data)
    {
        _position = 0;
        _data = data;
    }

    protected override void Dispose(bool disposing)
    {
        _data = null;
        base.Dispose(disposing);
    }

    private byte[] Data => _data ?? throw new ObjectDisposedException(nameof(MemoryReadStream));

    public override bool CanRead => _data != null;
    public override bool CanSeek => _data != null;
    public override bool CanWrite => false;
    public override long Length => Data.Length;

    public override long Position
    {
        get
        {
            ObjectDisposedException.ThrowIf(_data == null, this);
            return _position;
        }
        set
        {
            ObjectDisposedException.ThrowIf(_data == null, this);
            ArgumentOutOfRangeException.ThrowIfNegative(value);
            ArgumentOutOfRangeException.ThrowIfGreaterThan(value, int.MaxValue);
            _position = (int)value;
        }
    }

    public override long Seek(long offset, SeekOrigin origin)
    {
        long start = origin switch
        {
            SeekOrigin.Begin => 0,
            SeekOrigin.Current => Position,
            SeekOrigin.End => Length,
            _ => throw new ArgumentOutOfRangeException(nameof(origin))
        };
        if (offset < -start) throw new IOException("Cannot seek before the beginning of the stream.");
        ArgumentOutOfRangeException.ThrowIfGreaterThan(offset, int.MaxValue - start);
        return Position = start + offset;
    }

    public override int ReadByte()
    {
        var data = Data;
        return _position < data.Length ? data[_position++] : -1;
    }

    public override int Read(byte[] buffer, int offset, int count)
    {
        ValidateBufferArguments(buffer, offset, count);
        return Read(buffer.AsSpan(offset, count));
    }

    public override int Read(Span<byte> buffer)
    {
        var data = Data;
        if (_position >= data.Length) return 0;
        int count = Math.Min(buffer.Length, data.Length - _position);
        data.AsSpan(_position, count).CopyTo(buffer);
        _position += count;
        return count;
    }

    public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        => cancellationToken.IsCancellationRequested
            ? ValueTask.FromCanceled<int>(cancellationToken)
            : ValueTask.FromResult(Read(buffer.Span));

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
    {
        ValidateBufferArguments(buffer, offset, count);
        if (cancellationToken.IsCancellationRequested) return Task.FromCanceled<int>(cancellationToken);
        int read = Read(buffer.AsSpan(offset, count));
        if (read == 0) return Task.FromResult(0);
        if (_lastRead == null || _lastCount != read)
        {
            _lastCount = read;
            _lastRead = Task.FromResult(read);
        }
        return _lastRead;
    }

    // Never pass the backing array to user-defined streams, which could retain or mutate it.
    internal static bool CanCopyDirectly(Stream destination)
        => destination == Stream.Null || (destination.GetType() == typeof(MemoryStream) && destination.CanWrite);

    public override Task CopyToAsync(Stream destination, int bufferSize, CancellationToken cancellationToken)
    {
        ValidateCopyToArguments(destination, bufferSize);
        if (!CanCopyDirectly(destination)) return base.CopyToAsync(destination, bufferSize, cancellationToken);
        if (cancellationToken.IsCancellationRequested) return Task.FromCanceled(cancellationToken);
        var data = Data;
        if (_position >= data.Length) return Task.CompletedTask;
        var remaining = data.AsMemory(_position);
        _position = data.Length;
        return destination.WriteAsync(remaining, cancellationToken).AsTask();
    }

    public override void Flush() { }
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
}
