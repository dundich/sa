using Microsoft.Extensions.DependencyInjection;
using Sa.Fixture;
using Sa.HybridFileStorage.Domain;

namespace Sa.HybridFileStorage.S3Tests;

public class S3FileStorageTests(S3FileStorageFixture fixture) : IClassFixture<S3FileStorageFixture>
{
    private IFileStorage Storage => fixture.Sub;

    [Fact]
    public async Task TransferAndRange_PreserveExactBytes()
    {
        var ct = fixture.CancellationToken;
        using var root = new ServiceCollection().AddSingleton(Storage).AddSaHybridFileStorage().BuildServiceProvider();
        var storage = root.GetRequiredService<IHybridFileStorage>();
        var basket = storage.GetBasket(Storage.Basket).ForTenant(621);
        var source = basket.File("native/source.bin");
        var target = basket.File("native/sub/target.bin");
        using var data = new MemoryStream([1, 2, 3, 4]);
        var uploaded = await source.UploadAsync(data, ct);
        var copy = await source.CopyToAsync(target, new TransferOptions(), ct);
        Assert.NotNull(copy.Destination);
        Assert.Equal(4, copy.BytesTransferred);
        using var output = new MemoryStream();
        await storage.DownloadRangeAsync(copy.Destination.Id, 1, 2, output, ct);
        await source.DownloadRangeAsync(3, 10, output, ct);
        Assert.Equal(new byte[] { 2, 3, 4 }, output.ToArray());
        var strict = new TransferOptions { RequireUnchangedSource = true };
        await Assert.ThrowsAsync<NotSupportedException>(() => source.MoveToAsync(target, strict, ct));
        Assert.True(await storage.ExistsAsync(uploaded.Id, ct));
        var moved = await source.MoveToAsync(basket.File("native/moved.bin"), new TransferOptions(), ct);
        Assert.True(moved.SourceDeleted);
        Assert.False(await storage.ExistsAsync(uploaded.Id, ct));
        Assert.Equal(new byte[] { 1, 2, 3, 4 }, await storage.ReadAllBytesAsync(TestValue.Required(moved.Destination).Id, 4, ct));
    }

    [Fact]
    public async Task AccessCopyBetweenTenantsPreservesObjectWithoutDownload()
    {
        var ct = fixture.CancellationToken;
        var policy = new AccessTransferTests.Policy();
        await using var root = new ServiceCollection()
            .AddSingleton(Storage)
            .AddSingleton<IStorageAuthorization>(policy)
            .AddSingleton<IStorageAudit>(policy)
            .AddSingleton<ITenantContext>(policy)
            .AddSaHybridFileStorage(b => b.UseTenancy(TenantMode.StrictMultiTenant).EnableAccess())
            .BuildServiceProvider(validateScopes: true);
        await using var scope = root.CreateAsyncScope();
        using var data = new MemoryStream([1, 2, 3]);
        var file = await Storage.UploadAsync(new UploadFileInput { TenantId = 42, FileName = "reports/copy.txt" }, data, ct);
        await using var access = await scope.ServiceProvider.GetRequiredService<IStorageAccessFactory>().CreateAsync(
            new StorageAccessRequest().ForTenant(42, StoragePermissions.Read).ForTenant(100, StoragePermissions.Write).WithLimits(3, 1), ct);
        var copy = await access.CopyToTenantAsync(file.Id, 100, Storage.Basket, ct);
        Assert.Equal(100, copy.Id.TenantId);
        Assert.Null(copy.DownloadUrl);
        Assert.DoesNotContain(policy.Events, e => e.Operation == "download");
        Assert.Equal(new StorageAccessUsage(3, 3, 1, null), access.Usage);
        using var result = new MemoryStream();
        Assert.True(await Storage.DownloadAsync(copy.Id.ToString(), (stream, token) => stream.CopyToAsync(result, token), ct));
        Assert.Equal(data.ToArray(), result.ToArray());
    }

    [Fact]
    public async Task Crud()
    {
        var metadata = new UploadFileInput { FileName = "test.txt", TenantId = 1 };
        using MemoryStream fileContent = FixtureHelper.GetByteStream();

        var result = await Storage.UploadAsync(metadata, fileContent, fixture.CancellationToken);

        Assert.NotNull(result);
        Assert.NotEmpty(result.Id.ToString());

        bool canProcessed = Storage.CanProcess(result.Id.ToString());
        Assert.True(canProcessed);

        var isSame = await EnsureFileSame(result.Id.ToString(), fileContent);
        Assert.True(isSame);

        var isDeleted = await Storage.DeleteAsync(result.Id.ToString(), fixture.CancellationToken);

        Assert.True(isDeleted);

        isSame = await EnsureFileSame(result.Id.ToString(), fileContent);

        Assert.False(isSame);
    }

    private async Task<bool> EnsureFileSame(string fileName, MemoryStream expectedBytes)
    {
        expectedBytes.Seek(0, SeekOrigin.Begin);

        using MemoryStream memoryStream = new();

        var isDownloaded = await Storage.DownloadAsync(fileName
            , (stream, ct) => stream.CopyToAsync(memoryStream, ct)
            , fixture.CancellationToken);

        if (isDownloaded)
        {
            Assert.Equal(expectedBytes.ToArray(), memoryStream.ToArray());
        }

        return isDownloaded;
    }

    private sealed record Tenant(int TenantId) : ITenantContext;

    [Theory]
    [InlineData(TenantMode.MultiTenant)]
    [InlineData(TenantMode.StrictMultiTenant)]
    public async Task MoveFolder_PreservesNestedFileAndTenant(TenantMode mode)
    {
        var ct = TestContext.Current.CancellationToken;
        using var provider = new ServiceCollection()
            .AddSingleton<IFileStorage>(Storage)
            .AddScoped<ITenantContext>(_ => new Tenant(42))
            .AddSaHybridFileStorage(b => b.UseTenancy(mode)).BuildServiceProvider(validateScopes: true);
        using var scope = provider.CreateScope();
        var storage = scope.ServiceProvider.GetRequiredService<IHybridFileStorage>();
        var docs = mode == TenantMode.StrictMultiTenant
            ? storage.GetBasket(Storage.Basket)
            : storage.GetBasket(Storage.Basket).ForTenant(42);
        using var stream = new MemoryStream("abc"u8.ToArray());
        var source = await docs.UploadAsync("transfer/sub/test.txt", stream, ct);
        var file = docs.Folder("transfer").File("sub/test.txt");
        Assert.Equal(source.Id, await file.ResolveAsync(ct));
        Assert.True(await file.ExistsAsync(ct));
        var folder = docs.Folder("transfer");
        Assert.Empty(await folder.EnumerateFilesAsync(ct).ToListAsync(ct));
        Assert.Equal("sub", Assert.Single(await folder.EnumerateFoldersAsync(ct).ToListAsync(ct)).Name);
        var match = Assert.Single(await folder.SearchStreamAsync("*.txt", ct).ToListAsync(ct));
        Assert.Equal(source.Id, match.FileId);
        Assert.Equal(3, match.Length);
        Assert.Equal(source.Id, Assert.Single(await folder.SearchStreamAsync("*", ct).ToListAsync(ct)).FileId);
        var moved = await docs.Folder("transfer").MoveToAsync(docs.Folder("target"), ct);
        moved.ThrowIfHasErrors();
        var copy = Assert.Single(moved.Succeeded);
        Assert.Equal("target/sub/test.txt", copy.Id.FileName);
        Assert.Equal(42, copy.Id.TenantId);
        Assert.False(await storage.ExistsAsync(source.Id, ct));
        Assert.Equal("abc", await storage.ReadAllTextAsync(copy.Id, 3, ct));
        Assert.False(await file.ExistsAsync(ct));
        await docs.File(copy.Id.FileName).DeleteAsync(ct);
    }
}
