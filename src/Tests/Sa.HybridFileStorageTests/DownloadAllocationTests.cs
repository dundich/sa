using Microsoft.Extensions.DependencyInjection;
using Sa.HybridFileStorage;
using Sa.HybridFileStorage.Domain;

namespace Sa.HybridFileStorageTests;

// Listeners are process-wide. The allocation contract is for reads without observers.
[Collection(nameof(StorageTelemetryTests))]
public sealed class DownloadAllocationTests
{
    private static CancellationToken TestToken => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData(0)]
    [InlineData(3)]
    [InlineData(131072)]
    public async Task WarmMemoryDownloads_DoNotAllocate(int size)
    {
        using var root = new ServiceCollection().AddSaInMemoryFileStorage().AddSaHybridFileStorage().BuildServiceProvider();
        var storage = root.GetRequiredService<IHybridFileStorage>();
        const string Key = "share/42/reports/2026/report.pdf";
        var file = storage.File(FilePath.Parse(Key));
        var direct = storage.GetBasket("share").ForTenant(42).File("reports/2026/report.pdf");
        var ct = TestToken;
        byte[] bytes = new byte[size];
        Array.Fill(bytes, (byte)42);
        using var source = new MemoryStream(bytes);
        var id = (await file.UploadAsync(source, ct)).Id;
        var parsedId = FileId.Parse(id.ToString());
        using var output = new MemoryStream(size + 1);
        output.WriteByte(7);
        var options = new DownloadOptions();

        await file.DownloadAsync(Stream.Null, ct);
        await direct.DownloadAsync(output, ct);
        await storage.DownloadToAsync(id, Stream.Null, ct);
        Assert.True(await storage.TryDownloadToAsync(parsedId, options, Stream.Null, ct));
        bool valid = true;
        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 1000; i++)
        {
            output.Position = 1;
            await storage.File(FilePath.Parse(Key)).DownloadAsync(Stream.Null, ct);
            await direct.DownloadAsync(output, ct);
            await storage.DownloadToAsync(id, Stream.Null, ct);
            valid &= await storage.TryDownloadToAsync(parsedId, options, Stream.Null, ct);
            valid &= output.Position == size + 1;
        }
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.True(valid);
        Assert.Equal(0, allocated);
        Assert.Equal(7, output.GetBuffer()[0]);
        Assert.Equal(bytes, output.GetBuffer()[1..]);
    }

    [Fact]
    public async Task DirectRead_RespectsOverwriteDeletionAndCancellation()
    {
        using var root = new ServiceCollection().AddSaInMemoryFileStorage().AddSaHybridFileStorage().BuildServiceProvider();
        var storage = root.GetRequiredService<IHybridFileStorage>();
        var file = storage.File(FilePath.Parse("share/42/a"));
        using var first = new MemoryStream([1]);
        var id = (await file.UploadAsync(first, TestToken)).Id;
        using var second = new MemoryStream([2, 3]);
        await file.UploadAsync(second, TestToken);
        using var output = new MemoryStream(2);
        using var cancelled = CancellationTokenSource.CreateLinkedTokenSource(TestToken);
        await cancelled.CancelAsync();
        var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => storage.DownloadToAsync(id, output, cancelled.Token));
        Assert.Equal(cancelled.Token, error.CancellationToken);
        Assert.Equal(0, output.Length);
        await storage.DownloadToAsync(id, output, TestToken);
        Assert.Equal(new byte[] { 2, 3 }, output.ToArray());
        await file.DeleteAsync(TestToken);
        Assert.False(await storage.TryDownloadToAsync(id, output, TestToken));
        await Assert.ThrowsAsync<FileNotFoundException>(() => storage.DownloadToAsync(id, output, TestToken));
    }

    [Fact]
    public async Task SingleProvider_SeparatesProviderAndConsumerFailures()
    {
        var failure = new IOException("provider failed");
        var provider = new FakeFileStorage("docs", "probe", hasFileOnDownload: true, open: () => throw failure);
        using var root = new ServiceCollection().AddSingleton<IFileStorage>(provider)
            .AddSaHybridFileStorage().BuildServiceProvider();
        var storage = root.GetRequiredService<IHybridFileStorage>();
        var id = FileId.FromPath(provider, FilePath.Parse("docs/42/file"));
        var aggregate = await Assert.ThrowsAsync<HybridFileStorageAggregateException>(() =>
            storage.DownloadToAsync(id, Stream.Null, TestToken));
        Assert.Same(failure, Assert.Single(aggregate.InnerExceptions));

        using var memory = new ServiceCollection().AddSaInMemoryFileStorage().AddSaHybridFileStorage().BuildServiceProvider();
        var mem = memory.GetRequiredService<IHybridFileStorage>();
        var saved = await mem.File(FilePath.Parse("share/42/file")).UploadAsync(Stream.Null, TestToken);
        var consumerError = new FileExpiredException(saved.Id, DateTimeOffset.UnixEpoch);
        Assert.Same(consumerError, await Assert.ThrowsAsync<FileExpiredException>(() =>
            mem.TryDownloadAsync(saved.Id, (_, _) => Task.FromException(consumerError), TestToken)));
    }
}
