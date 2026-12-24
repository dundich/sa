using Microsoft.Extensions.DependencyInjection;
using Sa.Fixture;
using Sa.HybridFileStorage.Domain;

namespace Sa.HybridFileStorage.S3Tests;

public class S3FileStorageTests(S3FileStorageFixture fixture) : IClassFixture<S3FileStorageFixture>
{
    private IFileStorage Storage => fixture.Sub;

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
