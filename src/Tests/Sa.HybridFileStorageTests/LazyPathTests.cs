using Microsoft.Extensions.DependencyInjection;
using Sa.HybridFileStorage;

namespace Sa.HybridFileStorageTests;

public sealed class LazyPathTests
{
    private static CancellationToken TestToken => TestContext.Current.CancellationToken;

    private static ServiceProvider Create() => new ServiceCollection()
        .AddSaInMemoryFileStorage().AddSaHybridFileStorage().BuildServiceProvider();

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(4)]
    [InlineData(5)]
    [InlineData(8)]
    [InlineData(16)]
    public async Task Chain_RoundTripsAcrossInlineCapacity(int depth)
    {
        using var provider = Create();
        var storage = provider.GetRequiredService<IHybridFileStorage>();
        var docs = storage.GetBasket("share").ForTenant(42);
        var names = Enumerable.Range(1, depth - 1).Select(i => $"part{i}").ToArray();
        var parent = docs.Folder();
        foreach (var name in names) parent = parent.Folder(name);

        var file = parent.File("report.pdf");
        var expected = string.Join('/', names.Append("report.pdf"));
        var flat = docs.File(expected);
        Assert.Equal(expected, file.Path);
        Assert.Equal(flat, file);
        Assert.Equal(flat.GetHashCode(), file.GetHashCode());
        Assert.Equal(flat.Address, file.Address);
        Assert.Equal($"share/42/{expected}", file.ToAddressString());
        var restored = storage.File(FilePath.Parse(file.ToAddressString()));
        Assert.Equal(file, restored);
        await file.UploadAsync(Stream.Null, TestToken);
        Assert.True(await restored.ExistsAsync(TestToken));
        await restored.DeleteAsync(TestToken);
    }

    [Fact]
    public void Branches_PreserveParentsValidateImmediatelyAndCompareByComponent()
    {
        using var provider = Create();
        var docs = provider.GetRequiredService<IHybridFileStorage>().GetBasket("share");
        var parent = docs.Folder("a").Folder("b").Folder("c").Folder("d");
        var first = parent.Folder("e/").File(@"f\g");
        var second = parent.Folder("other").File("file");
        Assert.Equal("a/b/c/d", parent.Path);
        Assert.Equal("a/b/c/d/other/file", second.Path);
        var grouped = docs.Folder("a/b").Folder("c/d");
        Assert.Equal(grouped, parent);
        Assert.Equal(grouped.GetHashCode(), parent.GetHashCode());
        Assert.Equal(grouped.File("e/f/g"), first);
        Assert.NotEqual(grouped.File("e/f/G"), first);
        Assert.NotEqual(docs.Folder("ab").File("c"), docs.Folder("a").File("bc"));
        Assert.Throws<ArgumentException>(() => parent.File("../file"));
        Assert.Throws<ArgumentException>(() => parent.Folder("/other"));
        Assert.Throws<ArgumentException>(() => parent.Folder(""));
        Assert.Throws<InvalidOperationException>(() => default(FileReference).ToAddressString());
    }

    [Fact]
    public void FourFragments_ConstructionEqualityAndHashingDoNotAllocate()
    {
        using var provider = Create();
        var docs = provider.GetRequiredService<IHybridFileStorage>().GetBasket("share");
        var flat = docs.File("a/b/c/file");
        var folder = docs.Folder("a/b/c");
        int expected = flat.GetHashCode();
        bool same = true;
        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 1000; i++)
        {
            var parent = docs.Folder("a").Folder("b").Folder("c");
            var file = parent.File("file");
            same &= parent == folder && file == flat && file.GetHashCode() == expected;
        }
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.True(same);
        Assert.Equal(0, allocated);
    }

    [Theory]
    [InlineData("", 0)]
    [InlineData("share", int.MaxValue)]
    public void ToAddressString_AllocatesOnlyTheResult(string basket, int tenant)
    {
        using var provider = Create();
        var docs = provider.GetRequiredService<IHybridFileStorage>().GetBasket(basket).ForTenant(tenant);
        var file = docs.Folder("reports").Folder("2026").File("отчёт.pdf");
        var expected = file.Address.ToString();
        Assert.Equal(expected, file.ToAddressString());
        long before = GC.GetAllocatedBytesForCurrentThread();
        var copy = new string(expected.AsSpan());
        long size = GC.GetAllocatedBytesForCurrentThread() - before;
        before = GC.GetAllocatedBytesForCurrentThread();
        var actual = file.ToAddressString();
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.Equal(copy, actual);
        Assert.Equal(size, allocated);
    }
}
