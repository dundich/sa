using Microsoft.Extensions.DependencyInjection;
using Sa.HybridFileStorage;
using Sa.HybridFileStorage.Domain;
using Sa.HybridFileStorage.Providers;

namespace Sa.HybridFileStorageTests;

public sealed class FileLocatorTests
{
    private static CancellationToken TestToken => TestContext.Current.CancellationToken;
    private static readonly FileId Id = FileId.Parse("hint://docs/42/file.bin");
    private static readonly FileLocator Location = new() { Key = "physical", DataPartition = "203001", MetadataPartition = "203501" };
    private static readonly DownloadOptions Options = new() { Locator = Location };
    private static readonly DateTimeOffset Deadline = DateTimeOffset.UnixEpoch;

    private sealed class Source : IFileStorage, IFileLocatorSource, IFileBrowser, IResolveCandidate
    {
        public int Hints { get; private set; }
        public int Reads { get; private set; }
        public bool Expired { get; set; }
        public bool Misreport { get; set; }
        public string Basket => "docs";
        public string StorageType => "hint";
        public bool IsReadOnly => true;
        public StorageCapabilities Capabilities => StorageCapabilities.Read | StorageCapabilities.Metadata | StorageCapabilities.List;
        public bool CanProcess(string fileId) => fileId == Id.ToString();
        public Task<StorageResult> UploadAsync(UploadFileInput metadata, Stream fileStream, CancellationToken cancellationToken)
            => throw new NotSupportedException();
        public Task<bool> DeleteAsync(string fileId, CancellationToken cancellationToken) => throw new NotSupportedException();
        public IAsyncEnumerable<StorageCandidate> EnumerateAsync(StorageScan scan, CancellationToken cancellationToken)
            => throw new NotSupportedException();

        private FileMetadata Info => new()
        {
            Basket = Basket,
            FileName = Id.FileName,
            TenantId = 42,
            StorageType = StorageType,
            Length = 1,
            ExpiresAt = Deadline,
            MetadataExpiresAt = Deadline.AddYears(1),
            IsExpired = Expired,
            Locator = Location
        };

        public Task<StorageCandidate?> ResolveAsync(int tenant, string path, CancellationToken ct)
            => Task.FromResult<StorageCandidate?>(tenant == 42 && path == Id.FileName ? new(Id, Info) : null);

        public Task<FileMetadata?> GetMetadataAsync(string fileId, CancellationToken cancellationToken)
            => Task.FromResult<FileMetadata?>(Info);

        public Task<FileMetadata?> TryGetMetadataAsync(FileId id, FileLocator locator, CancellationToken ct)
        {
            Hints++;
            Assert.Equal(Id, id);
            return Task.FromResult<FileMetadata?>(locator == Location ? Info : null);
        }

        public Task<bool> DownloadAsync(string fileId, Func<Stream, CancellationToken, Task> loadStream, CancellationToken cancellationToken)
        {
            Reads++;
            return SendAsync(loadStream, cancellationToken);
        }

        public Task<bool> TryDownloadAsync(FileId id, FileLocator locator, Func<Stream, CancellationToken, Task> consume, CancellationToken ct)
        {
            Hints++;
            Assert.Equal(Id, id);
            return locator == Location ? SendAsync(consume, ct) : Task.FromResult(false);
        }

        private async Task<bool> SendAsync(Func<Stream, CancellationToken, Task> consume, CancellationToken ct)
        {
            if (Expired) throw new FileExpiredException(Id, Deadline);
            using var stream = new MemoryStream([42]);
            await consume(stream, ct);
            return !Misreport;
        }
    }

    private static ServiceProvider Create(Source source) => new ServiceCollection()
        .AddSingleton<IFileStorage>(source)
        .AddSaInMemoryFileStorage(new InMemoryFileStorageOptions { Basket = "archive" })
        .AddSaHybridFileStorage().BuildServiceProvider();

    [Fact]
    public async Task ValidAndStaleHintsRespectTheOriginalPathAndConsumer()
    {
        var source = new Source();
        using var root = Create(source);
        var storage = root.GetRequiredService<IHybridFileStorage>();
        using var output = new MemoryStream();
        await storage.DownloadToAsync(Id, Options, output, TestToken);
        var info = await storage.GetInfoAsync(Id, Options, TestToken);
        Assert.Equal(Location, info.Locator);
        Assert.Equal(0, source.Reads);
        Assert.Equal(2, source.Hints);
        var stale = new DownloadOptions { Locator = Location with { Key = "stale" } };
        Assert.True(await storage.TryDownloadToAsync(Id, stale, output, TestToken));
        Assert.Equal(Location, (await storage.TryGetInfoAsync(Id, stale, TestToken))?.Locator);
        Assert.Equal(1, source.Reads);
        Assert.Equal(4, source.Hints);
        var file = storage.GetBasket("docs").ForTenant(42).File(Id.FileName);
        await file.DownloadAsync(output, Options, TestToken);
        Assert.Equal(Location, (await file.GetInfoAsync(Options, TestToken)).Locator);
        Assert.Equal(5, source.Hints);
        Assert.Equal(new byte[] { 42, 42, 42 }, output.ToArray());
        var copy = await storage.CopyAsync(Id, "archive", TestToken);
        Assert.Null(copy.Locator);
        Assert.Null(copy.ExpiresAt);
        Assert.Null(copy.MetadataExpiresAt);
    }

    [Fact]
    public async Task ExistingProvidersIgnoreUnrecognizedHints()
    {
        using var root = new ServiceCollection().AddSaInMemoryFileStorage(new InMemoryFileStorageOptions { Basket = "docs" })
            .AddSaHybridFileStorage().BuildServiceProvider();
        var storage = root.GetRequiredService<IHybridFileStorage>();
        var file = storage.GetBasket("docs").ForTenant(42).File("file.bin");
        using var data = new MemoryStream([7]);
        var write = await file.UploadAsync(data, TestToken);
        Assert.Null(write.Locator);
        Assert.Null((await storage.GetInfoAsync(write.Id, TestToken)).Locator);
        using var output = new MemoryStream();
        await file.DownloadAsync(output, TestToken);
        await file.DownloadAsync(output, Options, TestToken);
        await storage.DownloadToAsync(write.Id, Options, output, TestToken);
        Assert.Equal(new byte[] { 7, 7, 7 }, output.ToArray());
        await file.DeleteAsync(TestToken);
        Assert.False(await storage.TryDownloadToAsync(write.Id, Options, output, TestToken));
        await Assert.ThrowsAsync<FileNotFoundException>(() => storage.DownloadToAsync(write.Id, Options, output, TestToken));
    }

    [Fact]
    public async Task RelativePathPreservesConfirmedExpiry()
    {
        using var root = Create(new Source { Expired = true });
        var storage = root.GetRequiredService<IHybridFileStorage>();
        var file = storage.GetBasket("docs").ForTenant(42).File(Id.FileName);
        Assert.False(await file.ExistsAsync(TestToken));
        Assert.True((await file.GetInfoAsync(Options, TestToken)).IsExpired);
        await Assert.ThrowsAsync<FileExpiredException>(() => file.DownloadAsync(Stream.Null, Options, TestToken));
    }

    [Fact]
    public async Task ConfirmedExpiryIsTerminalAndMetadataRemainsReadable()
    {
        var first = new Source { Expired = true };
        var other = new FakeFileStorage("docs", "hint", hasFileOnDownload: true);
        using var root = new ServiceCollection().AddSingleton<IFileStorage>(first).AddSingleton<IFileStorage>(other)
            .AddSaHybridFileStorage().BuildServiceProvider();
        var storage = root.GetRequiredService<IHybridFileStorage>();
        var info = await storage.GetInfoAsync(Id, TestToken);
        Assert.True(info.IsExpired);
        Assert.Equal(Deadline.AddYears(1), info.MetadataExpiresAt);
        Assert.False(await storage.ExistsAsync(Id, TestToken));
        Assert.False(await storage.TryDownloadToAsync(Id, Options, Stream.Null, TestToken));
        Assert.False(await storage.TryDownloadToAsync(Id, Stream.Null, TestToken));
        var error = await Assert.ThrowsAsync<FileExpiredException>(() => storage.DownloadToAsync(Id, Options, Stream.Null, TestToken));
        Assert.IsAssignableFrom<FileNotFoundException>(error);
        Assert.Equal(Id.ToString(), error.FileName);
        Assert.Equal(Deadline, error.ExpiresAt);
        await Assert.ThrowsAsync<FileExpiredException>(() => storage.ReadAllBytesAsync(Id, 10, TestToken));
        await Assert.ThrowsAsync<FileExpiredException>(() => storage.CopyAsync(Id, "archive", TestToken));
        Assert.Equal(0, other.DownloadCount);
    }

    [Fact]
    public async Task NoReplayAfterDeliveryAndNoProbeAfterCancellation()
    {
        var source = new Source();
        using var root = Create(source);
        var storage = root.GetRequiredService<IHybridFileStorage>();
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(TestToken);
        await cts.CancelAsync();
        var cancelled = await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            storage.DownloadToAsync(Id, Options, Stream.Null, cts.Token));
        Assert.Equal(cts.Token, cancelled.CancellationToken);
        Assert.Equal(0, source.Hints);
        var failure = new FileExpiredException(Id, Deadline);
        Assert.Same(failure, await Assert.ThrowsAsync<FileExpiredException>(() =>
            storage.TryDownloadAsync(Id, Options, (_, _) => Task.FromException(failure), TestToken)));
        source.Misreport = true;
        await Assert.ThrowsAsync<InvalidOperationException>(() => storage.DownloadToAsync(Id, Options, Stream.Null, TestToken));
        Assert.Equal(0, source.Reads);
    }
}
