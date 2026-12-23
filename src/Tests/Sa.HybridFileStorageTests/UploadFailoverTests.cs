using Microsoft.Extensions.DependencyInjection;
using Sa.HybridFileStorage;
using Sa.HybridFileStorage.Domain;

namespace Sa.HybridFileStorageTests;

/// <summary>
/// Upload failover must not hand a consumed stream to the next storage: a seekable source is
/// rewound, a non-seekable one stops the chain instead of storing a truncated file.
/// </summary>
public sealed class UploadFailoverTests
{
    private static readonly byte[] Payload = [1, 2, 3, 4, 5, 6, 7, 8, 9, 10];

    [Theory]
    [InlineData(FailoverMode.OnAnyError)]
    [InlineData(FailoverMode.OnTransientError)]
    public async Task Factory_ReopensAndDisposesEachAttempt(FailoverMode mode)
    {
        var second = new CapturingStorage();
        using var provider = CreateProvider(new ConsumingFailingStorage(new TimeoutException()), second);
        var storage = provider.GetRequiredService<IHybridFileStorage>();
        List<MemoryStream> streams = [];
        await storage.UploadFromFactoryAsync("share", new UploadFileInput { FileName = "x", Failover = mode }, _ =>
        {
            var stream = new MemoryStream(Payload);
            streams.Add(stream);
            return ValueTask.FromResult<Stream>(stream);
        }, TestContext.Current.CancellationToken);

        Assert.Equal(Payload, second.Bytes);
        Assert.Equal(2, streams.Count);
        Assert.All(streams, s => Assert.False(s.CanRead));
    }

    [Theory]
    [InlineData(FailoverMode.Disabled)]
    [InlineData(FailoverMode.OnTransientError)]
    public async Task PermanentFailure_StopsBothUploadPaths(FailoverMode mode)
    {
        var second = new CapturingStorage();
        using var provider = CreateProvider(new ConsumingFailingStorage(), second);
        var storage = provider.GetRequiredService<IHybridFileStorage>();
        var input = new UploadFileInput { FileName = "x", Failover = mode };
        var ct = TestContext.Current.CancellationToken;
        using var source = new MemoryStream(Payload);
        await Assert.ThrowsAsync<IOException>(() => storage.UploadAsync("share", input, source, ct));
        await Assert.ThrowsAsync<IOException>(() => storage.UploadFromFactoryAsync("share", input,
            _ => ValueTask.FromResult<Stream>(new MemoryStream(Payload)), ct));
        Assert.Equal(0, second.Calls);
    }

    [Fact]
    public async Task SeekableStream_IsRewoundBeforeTheNextStorage()
    {
        var first = new ConsumingFailingStorage();
        var second = new CapturingStorage();

        using var provider = CreateProvider(first, second);
        var storage = provider.GetRequiredService<IHybridFileStorage>();

        using var stream = new MemoryStream(Payload);

        await storage.UploadAsync(
            "share",
            new UploadFileInput { FileName = "file.bin", TenantId = 1 },
            stream,
            TestContext.Current.CancellationToken);

        Assert.Equal(1, second.Calls);
        Assert.Equal(Payload, second.Bytes);
    }

    [Fact]
    public async Task NonSeekableStream_StopsTheChainInsteadOfStoringATruncatedFile()
    {
        var first = new ConsumingFailingStorage();
        var second = new CapturingStorage();

        using var provider = CreateProvider(first, second);
        var storage = provider.GetRequiredService<IHybridFileStorage>();

        using var inner = new MemoryStream(Payload);
        using var stream = new NonSeekableStream(inner);

        await Assert.ThrowsAsync<HybridFileStorageAggregateException>(() => storage.UploadAsync(
            "share",
            new UploadFileInput { FileName = "file.bin", TenantId = 1 },
            stream,
            TestContext.Current.CancellationToken));

        Assert.Equal(0, second.Calls);
        Assert.Null(second.Bytes);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-2)]
    public async Task Batch_InvalidParallelism_Throws(int degree)
    {
        using var provider = CreateProvider(new CapturingStorage());
        var storage = provider.GetRequiredService<IHybridFileStorage>();

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => storage.CopyToScopeBatchAsync(
            [],
            "share",
            options: new BatchOptions { MaxDegreeOfParallelism = degree },
            cancellationToken: TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task Batch_NegativeTimeout_Throws()
    {
        using var provider = CreateProvider(new CapturingStorage());
        var storage = provider.GetRequiredService<IHybridFileStorage>();

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => storage.CopyToScopeBatchAsync(
            [],
            "share",
            options: new BatchOptions { OperationTimeout = TimeSpan.FromSeconds(-1) },
            cancellationToken: TestContext.Current.CancellationToken));
    }

    private static ServiceProvider CreateProvider(params IFileStorage[] storages)
    {
        var services = new ServiceCollection();

        services.AddSaHybridFileStorage(builder => builder.ConfigureStorage((_, container) =>
        {
            foreach (IFileStorage storage in storages)
                container.AddStorage(storage);
        }));

        return services.BuildServiceProvider();
    }

    private abstract class FakeStorage : IFileStorage
    {
        public string Basket => "share";
        public abstract string StorageType { get; }
        public bool IsReadOnly => false;
        public bool CanProcess(string fileId) => false;

        public abstract Task<StorageResult> UploadAsync(
            UploadFileInput metadata,
            Stream fileStream,
            CancellationToken cancellationToken);

        public Task<bool> DownloadAsync(
            string fileId,
            Func<Stream, CancellationToken, Task> loadStream,
            CancellationToken cancellationToken)
            => Task.FromResult(false);

        public Task<bool> DeleteAsync(string fileId, CancellationToken cancellationToken)
            => Task.FromResult(false);

        public Task<FileMetadata?> GetMetadataAsync(
            string fileId,
            CancellationToken cancellationToken = default)
            => Task.FromResult<FileMetadata?>(null);
    }

    private sealed class ConsumingFailingStorage(Exception? failure = null) : FakeStorage
    {
        public override string StorageType => "consume";

        public override async Task<StorageResult> UploadAsync(
            UploadFileInput metadata,
            Stream fileStream,
            CancellationToken cancellationToken)
        {
            await fileStream.CopyToAsync(Stream.Null, cancellationToken);
            throw failure ?? new IOException("first storage failed after reading the stream");
        }
    }

    private sealed class CapturingStorage : FakeStorage
    {
        public override string StorageType => "capture";

        public int Calls { get; private set; }
        public byte[]? Bytes { get; private set; }

        public override async Task<StorageResult> UploadAsync(
            UploadFileInput metadata,
            Stream fileStream,
            CancellationToken cancellationToken)
        {
            Calls++;

            using var buffer = new MemoryStream();
            await fileStream.CopyToAsync(buffer, cancellationToken);
            Bytes = buffer.ToArray();

            return new StorageResult
            {
                FileId = $"capture://share/1/{metadata.FileName}",
                AbsoluteUrl = "capture://share/1/file",
                StorageType = StorageType,
            };
        }
    }

    private sealed class NonSeekableStream(Stream inner) : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => inner.Read(buffer, offset, count);
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
            => inner.ReadAsync(buffer, cancellationToken);
        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
            => inner.ReadAsync(buffer, offset, count, cancellationToken);
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
