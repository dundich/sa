using Microsoft.Extensions.DependencyInjection;
using Sa.HybridFileStorage;
using System.Text.Json;

namespace Sa.HybridFileStorageTests;

public sealed class FilePathTests
{
    private static CancellationToken TestToken => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData("", 0, "/0/reports/отчёт.pdf")]
    [InlineData("docs", int.MaxValue, "docs/2147483647/reports/отчёт.pdf")]
    public async Task Address_RoundTripsAcrossScopes(string basket, int tenant, string expected)
    {
        using var provider = new ServiceCollection()
            .AddSaInMemoryFileStorage(new InMemoryFileStorageOptions { Basket = basket })
            .AddSaHybridFileStorage().BuildServiceProvider();
        string saved;
        using (var scope = provider.CreateScope())
        {
            var storage = scope.ServiceProvider.GetRequiredService<IHybridFileStorage>();
            var file = storage.GetBasket(basket).ForTenant(tenant).Folder("reports").File("отчёт.pdf");
            Assert.Equal(new FilePath(basket, tenant, @"reports\отчёт.pdf"), file.Address);
            saved = file.Address.ToString();
            Assert.Equal(expected, saved);
            using var input = new MemoryStream("abc"u8.ToArray());
            await file.UploadAsync(input, TestToken);
        }

        using var next = provider.CreateScope();
        var address = FilePath.Parse(saved);
        Assert.Equal(address, JsonSerializer.Deserialize<FilePath>(JsonSerializer.Serialize(address)));
        var restored = next.ServiceProvider.GetRequiredService<IHybridFileStorage>().File(address);
        Assert.Equal(address, restored.Address);
        using var output = new MemoryStream();
        await restored.DownloadAsync(output, TestToken);
        Assert.Equal("abc"u8.ToArray(), output.ToArray());
        await restored.DeleteAsync(TestToken);
        Assert.False(await restored.ExistsAsync(TestToken));
    }

    [Theory]
    [InlineData("")]
    [InlineData("docs/42")]
    [InlineData("docs/42/")]
    [InlineData("docs//file")]
    [InlineData("docs/01/file")]
    [InlineData("docs/-1/file")]
    [InlineData("docs/2147483648/file")]
    [InlineData("docs/1\0/file")]
    [InlineData("ab/1/file")]
    [InlineData("s3://docs/42/file")]
    [InlineData("docs/1/a/../file")]
    [InlineData("docs/1/a//file")]
    [InlineData("docs/1/a./file")]
    [InlineData("docs/1/a /file")]
    [InlineData("docs/1/ file")]
    [InlineData(@"docs/1/a\file")]
    public void Parse_RejectsNonCanonicalAddresses(string value)
    {
        Assert.False(FilePath.TryParse(value, out var address));
        Assert.Equal(default, address);
        Assert.Throws<FormatException>(() => FilePath.Parse(value));
    }

    [Fact]
    public void InvalidAddresses_CannotBind()
    {
        using var provider = new ServiceCollection().AddSaInMemoryFileStorage().AddSaHybridFileStorage().BuildServiceProvider();
        var storage = provider.GetRequiredService<IHybridFileStorage>();
        Assert.False(FilePath.TryParse(null, out _));
        Assert.Throws<ArgumentException>(() => storage.File(default));
        Assert.Throws<InvalidOperationException>(() => default(FilePath).ToString());
        Assert.Throws<ArgumentException>(() => new FilePath("docs", 0, "../x"));
        Assert.Throws<ArgumentException>(() => new FilePath("bad/name", 0, "x"));
        Assert.Throws<ArgumentOutOfRangeException>(() => new FilePath("docs", -1, "x"));
    }

    [Fact]
    public void NormalizedAddress_ReusesStringsWithoutAllocating()
    {
        using var provider = new ServiceCollection().AddSaInMemoryFileStorage().AddSaHybridFileStorage().BuildServiceProvider();
        var storage = provider.GetRequiredService<IHybridFileStorage>();
        var address = new FilePath("share", 42, "a/b/c/d/e/f.txt");
        var file = storage.File(address);
        Assert.Same(address.Path, file.Address.Path);
        Assert.Same(address.Basket, file.Address.Basket);
        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 1000; i++)
        {
            var current = file.Address;
            address = new FilePath(current.Basket, current.TenantId, current.Path);
        }
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.Equal(file.Address, address);
        Assert.Equal(0, allocated);
    }
}
