using Microsoft.Extensions.DependencyInjection;
using Sa.HybridFileStorage;

namespace Sa.HybridFileStorageTests;

// Meter and activity listeners would switch reads to the observed pipeline.
[Collection(nameof(StorageTelemetryTests))]
public sealed class MemoryCallbackTests
{
    private static CancellationToken TestToken => TestContext.Current.CancellationToken;

    private static ServiceProvider Create() => new ServiceCollection()
        .AddSaInMemoryFileStorage().AddSaHybridFileStorage().BuildServiceProvider();

    private static async Task<FileId> SaveAsync(FileReference file, byte[] bytes, CancellationToken ct)
    {
        using var source = new MemoryStream(bytes);
        return (await file.UploadAsync(source, ct)).Id;
    }

    [Theory]
    [InlineData(0)]
    [InlineData(3)]
    [InlineData(131072)]
    public async Task CachedCallbacks_AllocateNothingAfterWarmup(int length)
    {
        using var root = Create();
        var storage = root.GetRequiredService<IHybridFileStorage>();
        var ct = TestToken;
        var id = await SaveAsync(storage.File(FilePath.Parse("share/42/data")), new byte[length], ct);
        var parsed = FileId.Parse(id.ToString());
        var provider = storage.Storages.Single();
        var address = FilePath.Parse("share/42/data");
        var bound = FileId.FromPath(provider, address);
        Func<Stream, CancellationToken, Task> read = static (stream, _) =>
        {
            if (stream.Position != 0 || stream.ReadByte() != (stream.Length == 0 ? -1 : 0))
                throw new InvalidDataException();
            return Task.CompletedTask;
        };
        Func<Stream, CancellationToken, Task> copy = static (stream, token) => stream.CopyToAsync(Stream.Null, token);
        async Task<bool> RunBatchAsync()
        {
            bool success = true;
            for (int i = 0; i < 1000; i++)
            {
                await storage.DownloadAsync(id, read, ct);
                success &= await storage.TryDownloadAsync(parsed, copy, ct);
                await storage.DownloadAsync(bound, read, ct);
                success &= await provider.DownloadAsync(address, read, ct);
                success &= await provider.DownloadAsync(parsed.ToString(), read, ct);
            }
            return success;
        }

        // Warm the same loop and every route before measuring the next 5,000 calls.
        Assert.True(await RunBatchAsync());
        long before = GC.GetAllocatedBytesForCurrentThread();
        bool found = await RunBatchAsync();
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.True(found);
        Assert.Equal(0, allocated);
    }

    [Fact]
    public async Task Reader_SupportsSeekingPartialCopiesAndEarlyDisposal()
    {
        using var root = Create();
        var storage = root.GetRequiredService<IHybridFileStorage>();
        var ct = TestToken;
        var id = await SaveAsync(storage.File(FilePath.Parse("share/42/data")), [1, 2, 3, 4], ct);
        await storage.DownloadAsync(id, async (source, token) =>
        {
            Assert.True(source.CanSeek);
            Assert.False(source.CanWrite);
            Assert.Throws<NotSupportedException>(() => source.WriteByte(9));
            Assert.Throws<IOException>(() => source.Seek(-1, SeekOrigin.Begin));
            byte[] buffer = new byte[3];
            Assert.Equal(2, await source.ReadAsync(buffer.AsMemory(1), token));
            Assert.Equal(new byte[] { 0, 1, 2 }, buffer);
            Assert.Equal(1, source.Seek(-1, SeekOrigin.Current));
            using var output = new MemoryStream();
            await source.CopyToAsync(output, token);
            Assert.Equal(new byte[] { 2, 3, 4 }, output.ToArray());
            Assert.Equal(source.Length, source.Position);
            source.Position = 9;
            Assert.Equal(0, source.Read(buffer));
            await source.DisposeAsync();

            await storage.DownloadAsync(id, (nested, _) =>
            {
                Assert.NotSame(source, nested);
                Assert.False(source.CanRead);
                Assert.Equal(1, nested.ReadByte());
                return Task.CompletedTask;
            }, token);
        }, ct);
        await storage.DownloadAsync(id, (stream, _) =>
        {
            Assert.Equal(0, stream.Position);
            Assert.Equal(1, stream.ReadByte());
            return Task.CompletedTask;
        }, ct);
    }

    [Fact]
    public async Task OverlappingReads_HaveIndependentPositionsAndKeepTheirSnapshot()
    {
        using var root = Create();
        var storage = root.GetRequiredService<IHybridFileStorage>();
        var ct = TestToken;
        var file = storage.File(FilePath.Parse("share/42/data"));
        var id = await SaveAsync(file, [1, 2, 3], ct);
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Stream? held = null;
        var pending = storage.DownloadAsync(id, async (source, token) =>
        {
            held = source;
            ready.SetResult();
            Assert.Equal(1, source.ReadByte());
            await release.Task.WaitAsync(token);
            Assert.Equal(2, source.ReadByte());
            Assert.Equal(3, source.ReadByte());
            Assert.Equal(-1, source.ReadByte());
        }, ct);
        try
        {
            await ready.Task.WaitAsync(ct);
            await storage.DownloadAsync(id, (other, _) =>
            {
                Assert.NotSame(held, other);
                Assert.Equal(0, other.Position);
                Assert.Equal(2, other.Seek(-1, SeekOrigin.End));
                Assert.Equal(3, other.ReadByte());
                return Task.CompletedTask;
            }, ct);
            await SaveAsync(file, [9], ct);
            await storage.DownloadAsync(id, (current, _) =>
            {
                Assert.NotSame(held, current);
                Assert.Equal(9, current.ReadByte());
                return Task.CompletedTask;
            }, ct);
            await file.DeleteAsync(ct);
            Assert.False(pending.IsCompleted);
        }
        finally
        {
            release.TrySetResult();
            await pending;
        }
        Assert.NotNull(held);
        Assert.Throws<ObjectDisposedException>(() => held.ReadByte());
    }

    [Fact]
    public async Task Cancellation_ClosesTheLoanAndPreservesTheCallerToken()
    {
        using var root = Create();
        var storage = root.GetRequiredService<IHybridFileStorage>();
        var id = await SaveAsync(storage.File(FilePath.Parse("share/42/read")), [4, 5], TestToken);
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(TestToken);
        Stream? borrowed = null;
        var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            storage.DownloadAsync(id, async (stream, token) =>
            {
                borrowed = stream;
                Assert.Equal(4, stream.ReadByte());
                await cts.CancelAsync();
                await stream.ReadExactlyAsync(new byte[1], token);
            }, cts.Token));
        Assert.Equal(cts.Token, error.CancellationToken);
        Assert.NotNull(borrowed);
        Assert.False(borrowed.CanRead);
        int calls = 0;
        var cancelled = await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            storage.TryDownloadAsync(id, (_, _) =>
            {
                calls++;
                return Task.CompletedTask;
            }, cts.Token));
        Assert.Equal(0, calls);
        Assert.Equal(cts.Token, cancelled.CancellationToken);
        await storage.DownloadAsync(id, (stream, _) =>
        {
            Assert.Equal(4, stream.ReadByte());
            return Task.CompletedTask;
        }, TestToken);
    }

    [Fact]
    public async Task StaleReference_NeverExposesAnotherFileTenantOrVersion()
    {
        using var root = Create();
        var storage = root.GetRequiredService<IHybridFileStorage>();
        var ct = TestToken;
        var file = storage.File(FilePath.Parse("share/42/data"));
        var id = await SaveAsync(file, [1], ct);
        Stream? escaped = null;
        var failure = new IOException("consumer failed");
        Assert.Same(failure, await Assert.ThrowsAsync<IOException>(() => storage.DownloadAsync(id, (source, _) =>
        {
            escaped = source;
            throw failure;
        }, ct)));
        Assert.NotNull(escaped);
        Assert.Throws<ObjectDisposedException>(() => escaped.ReadByte());

        var copy = await file.CopyToAsync(storage.File(FilePath.Parse("share/43/data")), ct);
        var other = await SaveAsync(storage.File(FilePath.Parse("share/42/other")), [2], ct);
        var replacement = await SaveAsync(file, [3], ct);
        await CheckAsync(copy.Id, 1);
        await CheckAsync(other, 2);
        await CheckAsync(replacement, 3);

        Task CheckAsync(FileId key, int expected) => storage.DownloadAsync(key, (source, _) =>
        {
            Assert.NotSame(escaped, source);
            Assert.Throws<ObjectDisposedException>(() => escaped.ReadByte());
            Assert.Equal(expected, source.ReadByte());
            return Task.CompletedTask;
        }, ct);
    }
}
