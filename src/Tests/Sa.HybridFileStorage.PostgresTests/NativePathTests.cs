using Microsoft.Extensions.DependencyInjection;
using Sa.HybridFileStorage.Domain;

namespace Sa.HybridFileStorage.PostgresTests;

public sealed class NativePathTests(NativePathTests.Fixture fixture) : IClassFixture<NativePathTests.Fixture>
{
    public sealed class Fixture() : PostgresFileStorageFixture("native_paths");

    [Theory]
    [InlineData("/reports/x.txt", 1)]
    [InlineData(@"\reports\x.txt", 2)]
    public async Task CopyToBasketStoresThePathReturnedInTheId(string name, int tenant)
    {
        var ct = TestContext.Current.CancellationToken;
        using var root = new ServiceCollection().AddSingleton(fixture.Sub).AddSaHybridFileStorage().BuildServiceProvider();
        var storage = root.GetRequiredService<IHybridFileStorage>();
        string basket = fixture.Sub.Basket;
        using var data = new MemoryStream([1, 2, 3]);
        var source = await storage.UploadAsync(basket, new UploadFileInput { TenantId = tenant, FileName = "source.bin" }, data, ct);
        var copy = await storage.CopyToBasketAsync(source.Id, basket, info => new UploadFileInput
        {
            TenantId = tenant,
            FileName = name,
            ContentType = info.ContentType
        }, ct);
        Assert.Equal("reports/x.txt", copy.Id.FileName);
        Assert.Equal(new byte[] { 1, 2, 3 }, await storage.ReadAllBytesAsync(copy.Id, 3, ct));
    }

    [Theory]
    [InlineData(@"/\/", typeof(ArgumentException))]
    [InlineData("/source.bin", typeof(InvalidOperationException))]
    public async Task CopyToBasketRejectsAnEmptyPathOrAnAliasOfTheSource(string name, Type expected)
    {
        var ct = TestContext.Current.CancellationToken;
        using var root = new ServiceCollection().AddSingleton(fixture.Sub).AddSaHybridFileStorage().BuildServiceProvider();
        var storage = root.GetRequiredService<IHybridFileStorage>();
        string basket = fixture.Sub.Basket;
        using var data = new MemoryStream([1]);
        var source = await storage.UploadAsync(basket, new UploadFileInput { TenantId = 3, FileName = "source.bin" }, data, ct);
        await Assert.ThrowsAsync(expected, () => storage.CopyToBasketAsync(source.Id, basket, info =>
            new UploadFileInput { TenantId = 3, FileName = name, ContentType = info.ContentType }, ct));
    }
}
