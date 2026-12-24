namespace Sa.HybridFileStorage;

/// <summary>Observes reads for telemetry or transfer progress. The source remains borrowed.</summary>
internal sealed class CountingStream(Stream source, string? operation = null, string? provider = null, Action<long>? progress = null) : Stream
{
    private long _bytes;
    private bool _reported;
    internal long BytesRead => _bytes;

    public override bool CanRead => source.CanRead;
    public override bool CanWrite => source.CanWrite;
    public override bool CanSeek => source.CanSeek;
    public override long Length => source.Length;
    public override long Position { get => source.Position; set => source.Position = value; }
    public override long Seek(long offset, SeekOrigin origin) => source.Seek(offset, origin);
    public override void Flush() => source.Flush();
    public override void SetLength(long value) => source.SetLength(value);
    public override void Write(byte[] buffer, int offset, int count) => source.Write(buffer, offset, count);
    public override int Read(byte[] buffer, int offset, int count) => Count(source.Read(buffer, offset, count));
    public override int Read(Span<byte> buffer) => Count(source.Read(buffer));

    public override async Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        => Count(await source.ReadAsync(buffer.AsMemory(offset, count), cancellationToken).ConfigureAwait(false));

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        => Count(await source.ReadAsync(buffer, cancellationToken).ConfigureAwait(false));

    private int Count(int count)
    {
        _bytes += count;
        if (count > 0) progress?.Invoke(source.CanSeek ? source.Position : _bytes);
        return count;
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing && !_reported && operation is not null && provider is not null)
        {
            _reported = true;
            HybridStorageTelemetry.RecordBytes(_bytes, operation, provider);
        }
        base.Dispose(disposing);
    }
}
