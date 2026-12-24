using Sa.HybridFileStorage.Domain;

namespace Sa.HybridFileStorage;

/// <summary>Session counters and remaining local lifetime. Null means no expiry.</summary>
public sealed record StorageAccessUsage(long BytesRead, long BytesWritten, long OperationCount, TimeSpan? RemainingTtl);

internal sealed class AccessBudget(AccessPlan plan)
{
    private readonly Lock _gate = new();
    private long _read;
    private long _written;
    private long _operations;
    private long _remaining = plan.Limits.MaxTotalReadBytes ?? long.MaxValue;

    internal StorageAccessUsage Snapshot(TimeSpan? ttl)
    {
        lock (_gate) return new(_read, _written, _operations, ttl);
    }

    internal void StartOperation()
    {
        lock (_gate)
        {
            if (_operations >= plan.Limits.MaxOperations)
                throw new UnauthorizedAccessException("Session operation limit exceeded.");
            _operations++;
        }
    }

    // Reserve before SQL. A declined route releases its reservation before streaming.
    internal async Task<StorageResult?> TryTransferAsync(FileId source, string basket, UploadFileInput input,
        long bytes, Func<Task<StorageResult?>> commit)
    {
        if (bytes > plan.Match(source.TenantId, source.Basket, source.FileName)?.MaxFileBytes
            || bytes > plan.Match(input.TenantId, basket, input.FileName)?.MaxFileBytes)
        {
            throw Limit();
        }
        bool limited = plan.Limits.MaxTotalReadBytes.HasValue;
        if (limited) Reserve(bytes);
        StorageResult? result = null;
        try
        {
            result = await commit().ConfigureAwait(false);
        }
        finally
        {
            if (limited && result == null) Interlocked.Add(ref _remaining, bytes);
        }
        if (result == null) return null;
        lock (_gate)
        {
            _read += bytes;
            _written += bytes;
        }
        return result;
    }

    internal async Task<StorageResult> StoreAsync(IFileStorage provider, UploadFileInput input, Stream source, CancellationToken ct)
    {
        var max = plan.Match(input.TenantId, provider.Basket, input.FileName)?.MaxFileBytes;
        await using var staged = max.HasValue ? OpenTemporary() : null;
        if (staged != null)
        {
            await StageAsync(source, staged, max!.Value, ct).ConfigureAwait(false);
            staged.Position = 0;
        }
        ct.ThrowIfCancellationRequested();
        using var counted = new CountingStream(staged ?? source);
        var result = await provider.UploadAsync(input, counted, ct).ConfigureAwait(false);
        lock (_gate) _written += counted.BytesRead;
        return result;
    }

    internal async Task ConsumeAsync(FileId id, Stream source, Func<Stream, CancellationToken, Task> consume, CancellationToken ct)
    {
        var max = plan.Match(id.TenantId, id.Basket, id.FileName)?.MaxFileBytes;
        if (max == null && plan.Limits.MaxTotalReadBytes == null)
        {
            await DeliverAsync(source, long.MaxValue, consume, ct).ConfigureAwait(false);
            return;
        }

        if (source.CanSeek)
        {
            long length = checked(source.Length - source.Position);
            if (length < 0 || length > max) throw Limit();
            await DeliverAsync(source, length, consume, ct).ConfigureAwait(false);
            return;
        }

        // Verify EOF before publishing any bytes or starting a destination write.
        await using var staged = OpenTemporary();
        await StageAsync(source, staged, Math.Min(max ?? long.MaxValue, Volatile.Read(ref _remaining)), ct).ConfigureAwait(false);
        staged.Position = 0;
        await DeliverAsync(staged, staged.Length, consume, ct).ConfigureAwait(false);
    }

    internal static FileStream OpenTemporary()
    {
        var options = new FileStreamOptions
        {
            Mode = FileMode.CreateNew,
            Access = FileAccess.ReadWrite,
            Share = FileShare.None,
            Options = FileOptions.Asynchronous | FileOptions.DeleteOnClose | FileOptions.SequentialScan
        };
        if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        return new FileStream(Path.Combine(Path.GetTempPath(), Path.GetRandomFileName()), options);
    }

    private static async Task StageAsync(Stream source, Stream target, long left, CancellationToken ct)
    {
        byte[] buffer = new byte[65536];
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            int size = (int)Math.Min(buffer.Length, left);
            // A private one-byte probe distinguishes an exact fit from a larger stream.
            int read = await source.ReadAsync(buffer.AsMemory(0, Math.Max(1, size)), ct).ConfigureAwait(false);
            if ((uint)read > size) throw Limit();
            if (read == 0) return;
            left -= read;
            await target.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
        }
    }

    private void Reserve(long amount)
    {
        long current;
        do
        {
            current = Volatile.Read(ref _remaining);
            if (amount > current) throw Limit();
        }
        while (Interlocked.CompareExchange(ref _remaining, current - amount, current) != current);
    }

    private static UnauthorizedAccessException Limit() => new("File or session read limit exceeded.");

    private async Task DeliverAsync(Stream source, long length, Func<Stream, CancellationToken, Task> consume, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        bool limited = plan.Limits.MaxTotalReadBytes.HasValue;
        if (limited) Reserve(length);
        using var stream = new AccessReadStream(source, length, CountRead, ct);
        try
        {
            await consume(stream, ct).ConfigureAwait(false);
        }
        finally
        {
            if (limited) Interlocked.Add(ref _remaining, stream.CloseAndGetUnused());
        }
    }

    private void CountRead(int count)
    {
        lock (_gate) _read += count;
    }
}

// Never expose the provider stream, its path, writable buffer or seek operations to a session.
internal sealed class AccessReadStream(Stream source, long length, Action<int> countRead, CancellationToken lifetime) : Stream
{
    private long _left = length;
    private int _busy;
    private volatile bool _closed;

    internal long CloseAndGetUnused()
    {
        _closed = true;
        // An outstanding read that escaped the callback retains its reservation.
        return Interlocked.CompareExchange(ref _busy, 1, 0) == 0 ? _left : 0;
    }

    public override bool CanRead => !_closed && !lifetime.IsCancellationRequested;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void Flush() { }
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    private int Begin(int count)
    {
        ObjectDisposedException.ThrowIf(_closed, this);
        lifetime.ThrowIfCancellationRequested();
        if (Interlocked.Exchange(ref _busy, 1) != 0) throw new InvalidOperationException("Concurrent stream reads.");
        return (int)Math.Min(count, _left);
    }

    public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

    public override int Read(Span<byte> buffer)
    {
        int count = Begin(buffer.Length);
        try
        {
            int read = count == 0 ? 0 : source.Read(buffer[..count]);
            _left -= read;
            countRead(read);
            return read;
        }
        finally
        {
            Volatile.Write(ref _busy, 0);
        }
    }

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        => ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        int count = Begin(buffer.Length);
        try
        {
            using var linked = cancellationToken.CanBeCanceled && cancellationToken != lifetime
                ? CancellationTokenSource.CreateLinkedTokenSource(lifetime, cancellationToken) : null;
            int read = count == 0 ? 0 : await source.ReadAsync(buffer[..count], linked?.Token ?? lifetime).ConfigureAwait(false);
            _left -= read;
            countRead(read);
            return read;
        }
        finally
        {
            Volatile.Write(ref _busy, 0);
        }
    }

    protected override void Dispose(bool disposing)
    {
        _closed = true;
        base.Dispose(disposing);
    }
}
