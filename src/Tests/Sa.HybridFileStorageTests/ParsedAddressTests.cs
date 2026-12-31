using Microsoft.Extensions.DependencyInjection;
using Sa.HybridFileStorage;
using System.Text.Json;

namespace Sa.HybridFileStorageTests;

public sealed class ParsedAddressTests
{
    private static CancellationToken TestToken => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(4)]
    [InlineData(8)]
    [InlineData(16)]
    public void ParseBindAndFormat_KeepTheInputWithoutAllocating(int depth)
    {
        using var provider = new ServiceCollection().AddSaInMemoryFileStorage().AddSaHybridFileStorage().BuildServiceProvider();
        var storage = provider.GetRequiredService<IHybridFileStorage>();
        string path = string.Join('/', Enumerable.Range(1, depth - 1).Select(i => $"part{i}").Append("report.pdf"));
        string key = $"share/42/{path}";
        var expected = new FilePath("share", 42, path);
        var original = storage.File(expected);
        int hash = expected.GetHashCode();
        int fileHash = original.GetHashCode();
        Assert.Same(key, storage.File(FilePath.Parse(key)).ToAddressString());
        bool valid = true;
        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 1000; i++)
        {
            var address = FilePath.Parse(key);
            var file = storage.File(address);
            valid &= ReferenceEquals(key, file.ToAddressString());
            valid &= ReferenceEquals(key, file.Address.ToString());
            valid &= FilePath.TryParse(key, out var parsed) && parsed == expected;
            valid &= address.BasketSpan.SequenceEqual("share") && address.PathSpan.SequenceEqual(path);
            valid &= address.GetHashCode() == hash && file.GetHashCode() == fileHash && file == original;
        }
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.True(valid);
        Assert.Equal(0, allocated);
    }

    [Theory]
    [InlineData("", 0)]
    [InlineData("документы", 2147483647)]
    [InlineData("abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789_", 100)]
    public void ParsedAndConstructedValues_ShareJsonAndEquality(string basket, int tenant)
    {
        const string Path = "2026/отчёт 📎.pdf";
        var expected = new FilePath(basket, tenant, Path);
        var key = expected.ToString();
        var parsed = FilePath.Parse(key);
        Assert.Same(key, parsed.ToString());
        Assert.Equal(expected, parsed);
        Assert.Equal(expected.GetHashCode(), parsed.GetHashCode());
        Assert.Equal(basket, parsed.Basket);
        Assert.Equal(Path, parsed.Path);
        Assert.Equal(tenant, parsed.TenantId);
        Assert.NotEqual(new FilePath(basket, tenant, "2026/другой.pdf"), parsed);
        Assert.NotEqual(new FilePath("other", tenant, Path), parsed);
        Assert.NotEqual(new FilePath(basket, tenant == 0 ? 1 : 0, Path), parsed);
        var json = JsonSerializer.Serialize(parsed);
        Assert.Equal(JsonSerializer.Serialize(expected), json);
        Assert.DoesNotContain("Span", json, StringComparison.Ordinal);
        Assert.Equal(parsed, JsonSerializer.Deserialize<FilePath>(json));
    }

    [Fact]
    public async Task ParsedReferences_PreserveRelativeNamesAndTransferAcrossTenants()
    {
        using var provider = new ServiceCollection().AddSaInMemoryFileStorage().AddSaHybridFileStorage().BuildServiceProvider();
        var storage = provider.GetRequiredService<IHybridFileStorage>();
        var source = storage.File(FilePath.Parse("share/42/reports/2026/report.pdf"));
        var target = storage.File(FilePath.Parse("share/7/backup/copy.pdf"));
        var fluent = storage.GetBasket("share").ForTenant(42).Folder("reports").Folder("2026").File("report.pdf");
        Assert.Equal(fluent, source);
        Assert.Equal(fluent.GetHashCode(), source.GetHashCode());
        Assert.Equal(fluent.Basket, source.Basket);
        Assert.Equal(fluent.Path, source.Path);
        Assert.Equal("share/8/sibling", source.Basket.ForTenant(8).File("sibling").ToAddressString());
        Assert.NotEqual(source, storage.File(FilePath.Parse("share/42/reports/2026/Report.pdf")));

        using var input = new MemoryStream("body"u8.ToArray());
        await source.UploadAsync(input, TestToken);
        await source.CopyToAsync(target, TestToken);
        using var output = new MemoryStream();
        await target.DownloadAsync(output, TestToken);
        Assert.Equal("body"u8.ToArray(), output.ToArray());
        await target.DeleteAsync(TestToken);
        Assert.True(await fluent.ExistsAsync(TestToken));
    }
}
