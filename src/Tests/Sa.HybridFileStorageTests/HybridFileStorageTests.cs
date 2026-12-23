using Microsoft.Extensions.DependencyInjection;
using Sa.Fixture;
using Sa.HybridFileStorage;
using Sa.HybridFileStorage.Domain;
using Sa.HybridFileStorage.FileSystem;
using Sa.HybridFileStorage.Interceptors;

namespace Sa.HybridFileStorageTests;

public class HybridFileStorageTests(HybridFileStorageTests.Fixture fixture)
    : IClassFixture<HybridFileStorageTests.Fixture>
{
    public sealed class Fixture : SaFixture<IHybridFileStorage>
    {
        private readonly string _root =
            Path.Combine(Path.GetTempPath(), $"hybrid_test_{Path.GetRandomFileName()}");

        public Fixture()
        {
            SetupServices = (services, cfg) =>
                services
                    .AddSaFileSystemFileStorage("fs-main", b => b
                        .TempFolder(tb => tb.Options(ob => ob.Configure(x => x.RootPath = _root))))
                    .AddSaInMemoryFileStorage()
                    .AddSaHybridFileStorage(b
                        => b.ConfigureInterceptors((_, c)
                            => c.AddUploadInterceptor(new MemUploadSomeInterceptor())));
        }

        public override async ValueTask DisposeAsync()
        {
            await base.DisposeAsync();
            try { Directory.Delete(_root, true); } catch { /* best effort */ }
        }
    }

    class MemUploadSomeInterceptor : IUploadInterceptor
    {
        public ValueTask AfterUploadAsync
            (IFileStorage storage, StorageResult result, CancellationToken cancellationToken) => ValueTask.CompletedTask;

        public ValueTask<bool> CanUploadAsync
            (IFileStorage storage, UploadFileInput input, Stream fileStream, CancellationToken cancellationToken)
        {
            return ValueTask.FromResult(input.FileName != "some.bin"
                || storage.StorageType == InMemoryFileStorage.DefaultStorageType);
        }

        public ValueTask OnUploadErrorAsync
            (IFileStorage storage, Exception exception, CancellationToken cancellationToken) => ValueTask.CompletedTask;
    }

    private IHybridFileStorage Storage => fixture.Sub;


    [Fact]
    public async Task Crud()
    {
        var input = new UploadFileInput { FileName = "test.bin", TenantId = 2 };
        using MemoryStream fileContent = FixtureHelper.GetByteStream();

        var result = await Storage.UploadAsync("share", input, fileContent, fixture.CancellationToken);

        Assert.NotNull(result);
        Assert.NotEmpty(result.Id.ToString());

        bool canProcessed = Storage.Storages.Any(c => c.CanProcess(result.Id.ToString()));
        Assert.True(canProcessed);

        var isSame = await EnsureFileSame(result.Id, fileContent);
        Assert.True(isSame);

        var isDeleted = await Storage.TryDeleteAsync(result.Id, fixture.CancellationToken);

        Assert.True(isDeleted);

        isSame = await EnsureFileSame(result.Id, fileContent);

        Assert.False(isSame);
    }

    [Fact]
    public async Task UploadInMemStorageBySomeInterceptor()
    {
        var input = new UploadFileInput { FileName = "some.bin", TenantId = 1 };
        using MemoryStream fileContent = FixtureHelper.GetByteStream();

        var result = await Storage.UploadAsync("share", input, fileContent, fixture.CancellationToken);

        Assert.NotNull(result);
        Assert.Equal(InMemoryFileStorage.DefaultStorageType, result.StorageType);

        var isSame = await EnsureFileSame(result.Id, fileContent);
        Assert.True(isSame);

        var isDeleted = await Storage.TryDeleteAsync(result.Id, fixture.CancellationToken);
        Assert.True(isDeleted);
    }

    [Fact]
    public void WhenStorageIsEmptyThrowsInvalidOperationException()
    {
        ServiceCollection services = new();
        services.AddSaHybridFileStorage();

        using var sp = services.BuildServiceProvider();

        // The exception surfaces when IHybridFileStorage is resolved, not on the first operation:
        // an empty container used to resolve successfully and then fail every call with
        // HybridFileStorageNoAvailableException, which says nothing about the missing registration.
        var ex = Assert.Throws<InvalidOperationException>(() => sp.GetRequiredService<IHybridFileStorage>());

        Assert.Contains("No IFileStorage provider", ex.Message, StringComparison.Ordinal);
    }


    [Fact]
    public async Task WhenStorageIsReadOnlyThrowsInvalidOperationException()
    {
        ServiceCollection services = new();
        services.AddSaHybridFileStorage(b
            => b.ConfigureStorage((_, c)
                => c.AddStorage(new InMemoryFileStorage(new InMemoryFileStorageOptions { Basket = string.Empty, IsReadOnly = true }))));

        using var sp = services.BuildServiceProvider();

        using MemoryStream fileContent = FixtureHelper.GetByteStream();

        await Assert.ThrowsAsync<HybridFileStorageWritableException>(() =>
           sp.GetRequiredService<IHybridFileStorage>().UploadAsync(
               string.Empty,
               new UploadFileInput { FileName = "", TenantId = 1 },
               fileContent,
               fixture.CancellationToken));
    }


    private async Task<bool> EnsureFileSame(FileId fileName, MemoryStream expectedBytes)
    {
        expectedBytes.Seek(0, SeekOrigin.Begin);

        using MemoryStream memoryStream = new();

        var isDownloaded = await Storage.TryDownloadAsync(fileName
            , (stream, ct) => stream.CopyToAsync(memoryStream, ct)
            , fixture.CancellationToken);

        if (isDownloaded)
        {
            Assert.Equal(expectedBytes.ToArray(), memoryStream.ToArray());
        }

        return isDownloaded;
    }
}
