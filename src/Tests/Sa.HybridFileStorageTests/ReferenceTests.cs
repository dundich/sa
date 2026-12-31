using Microsoft.Extensions.DependencyInjection;
using Sa.HybridFileStorage;
using Sa.HybridFileStorage.Domain;

namespace Sa.HybridFileStorageTests;

public sealed class ReferenceTests
{
    private static CancellationToken TestToken => TestContext.Current.CancellationToken;

    private static ServiceProvider Create(string basket = "docs") => new ServiceCollection()
        .AddSaInMemoryFileStorage(new InMemoryFileStorageOptions { Basket = basket })
        .AddSaInMemoryFileStorage(new InMemoryFileStorageOptions { Basket = "archive" })
        .AddSaHybridFileStorage().BuildServiceProvider();

    [Fact]
    public async Task RelativePaths_AndChainedFolders_ResolveTheSameFile()
    {
        using var provider = Create();
        var storage = provider.GetRequiredService<IHybridFileStorage>();
        var docs = storage.GetBasket("docs").ForTenant(42);
        var file = docs.File("reports/2026/report.pdf");
        var year = docs.Folder("reports/2026");
        var nested = docs.Folder("reports").Folder("2026");
        Assert.Equal(year, nested);
        Assert.Equal(file, year.File("report.pdf"));
        Assert.Equal(file, nested.File("report.pdf"));
        Assert.Equal(file, docs.Folder("reports").File("2026/report.pdf"));

        await file.UploadAsync(Stream.Null, TestToken);
        Assert.True(await nested.File("report.pdf").ExistsAsync(TestToken));
        await year.File("report.pdf").DeleteAsync(TestToken);
        Assert.False(await file.ExistsAsync(TestToken));
    }

    [Fact]
    public void LogicalReferences_BindAndNavigateNormalizedPathsWithoutAllocating()
    {
        using var provider = Create();
        var storage = provider.GetRequiredService<IHybridFileStorage>();
        var address = new FilePath("docs", 42, "reports/2026/report.pdf");
        var expected = storage.File(address);
        var reports = expected.Basket.Folder("reports/2026");
        bool Navigate()
        {
            var basket = storage.GetBasket("docs").ForTenant(42);
            return basket.Folder("reports/2026") == reports
                && basket.File(address.Path) == expected
                && basket.Folder().File(address.Path) == storage.File(address);
        }

        // Exercise every comparison before counting steady-state allocations.
        bool match = Navigate();
        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 1000; i++)
        {
            match &= Navigate();
        }
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.True(match);
        Assert.Equal(0, allocated);
    }

    [Fact]
    public void Equality_IncludesStorageTenantBasketAndPath()
    {
        using var provider = Create();
        using var other = Create();
        var storage = provider.GetRequiredService<IHybridFileStorage>();
        var docs = storage.GetBasket("docs").ForTenant(42);
        var folder = docs.Folder("reports");
        var file = folder.File("a");
        var same = storage.File(file.Address);
        Assert.Equal(file, same);
        Assert.Equal(file.GetHashCode(), same.GetHashCode());
        Assert.Equal(folder, same.Basket.Folder("reports/"));
        Assert.NotEqual(docs, docs.ForTenant(7));
        Assert.NotEqual(docs, storage.GetBasket("archive").ForTenant(42));
        Assert.NotEqual(folder, docs.Folder("other"));
        Assert.NotEqual(file, folder.File("b"));
        var foreign = other.GetRequiredService<IHybridFileStorage>().File(file.Address);
        Assert.Equal(file.Address, foreign.Address);
        Assert.NotEqual(file, foreign);
        Assert.NotEqual(docs, foreign.Basket);
        Assert.NotEqual(folder, foreign.Basket.Folder("reports"));
    }

    [Fact]
    public async Task DefaultReferences_RejectUseAsSourceOrDestination()
    {
        Assert.Throws<InvalidOperationException>(() => default(FileBasket).File("file"));
        Assert.Throws<InvalidOperationException>(() => default(FileReference).Address);
        Assert.Throws<InvalidOperationException>(() => default(FolderReference).File("file"));
        using var provider = Create();
        var docs = provider.GetRequiredService<IHybridFileStorage>().GetBasket("docs");
        await Assert.ThrowsAsync<InvalidOperationException>(() => docs.File("a").CopyToAsync(default(FileReference), TestToken));
        await Assert.ThrowsAsync<InvalidOperationException>(() => docs.Folder("a").MoveToAsync(default(FolderReference), TestToken));
    }

    [Theory]
    [InlineData("")]
    [InlineData("docs")]
    public async Task BasketReferenceAndId_ShareOneFile(string basket)
    {
        using var provider = Create(basket);
        var storage = provider.GetRequiredService<IHybridFileStorage>();
        var docs = storage.GetBasket(basket).ForTenant(42);
        var file = docs.Folder().Folder("2026/").File("sub\\a.txt");
        Assert.Equal(docs, file.Basket);
        Assert.Equal(42, docs.TenantId);
        Assert.Equal(basket, docs.Name);
        Assert.Equal("2026/sub/a.txt", file.Path);
        await docs.UploadAsync(file.Path + ".bak", Stream.Null, TestToken);
        Assert.False(await file.ExistsAsync(TestToken));
        await Assert.ThrowsAsync<FileNotFoundException>(() => file.DeleteAsync(TestToken));
        await Assert.ThrowsAsync<FileNotFoundException>(() => file.ResolveAsync(TestToken));
        using var input = new MemoryStream("abc"u8.ToArray());
        var upload = await file.UploadAsync(input, TestToken);
        Assert.Equal(upload.Id, await file.ResolveAsync(TestToken));
        Assert.True(await docs.ExistsAsync(file.Path, TestToken));
        Assert.Equal(3, (await file.GetInfoAsync(TestToken)).Length);
        Assert.Equal(file.Path, (await docs.GetInfoAsync(file.Path, TestToken)).FileName);
        using var output = new MemoryStream();
        await file.DownloadAsync(output, TestToken);
        await docs.DownloadAsync(file.Path, output, TestToken);
        Assert.Equal("abcabc"u8.ToArray(), output.ToArray());
        Assert.True(output.CanWrite);
        Assert.True(input.CanRead);
        await docs.DeleteAsync(file.Path, TestToken);
        Assert.False(await storage.ExistsAsync(upload.Id, TestToken));
        Assert.True(await docs.ExistsAsync(file.Path + ".bak", TestToken));
        await Assert.ThrowsAsync<FileNotFoundException>(() => file.GetInfoAsync(TestToken));
        await Assert.ThrowsAsync<FileNotFoundException>(() => file.DownloadAsync(output, TestToken));
    }

    [Fact]
    public async Task FileTransfers_PreservePathsOrUseExplicitDestination()
    {
        using var provider = Create();
        var storage = provider.GetRequiredService<IHybridFileStorage>();
        var docs = storage.GetBasket("docs").ForTenant(42);
        var archive = storage.GetBasket("archive").ForTenant(7);
        var file = docs.File("a/x.txt");
        using var source = new MemoryStream("abc"u8.ToArray());
        await file.UploadAsync(source, TestToken);
        var copy = await file.CopyToAsync(archive, TestToken);
        Assert.Equal(archive.TenantId, copy.Id.TenantId);
        Assert.Equal(file.Path, copy.Id.FileName);
        var renamed = archive.File("y.txt");
        var moved = await file.MoveToAsync(renamed, TestToken);
        Assert.True(moved.SourceDeleted);
        Assert.False(await file.ExistsAsync(TestToken));
        Assert.Equal("abc", await storage.ReadAllTextAsync(await renamed.ResolveAsync(TestToken), 3, TestToken));
        await renamed.CopyToAsync(file, TestToken);
        await renamed.MoveToAsync(docs, TestToken);
        Assert.True(await docs.ExistsAsync("y.txt", TestToken));
        await file.DeleteAsync(TestToken);
        Assert.False(await file.ExistsAsync(TestToken));
    }

    [Fact]
    public async Task FolderReferences_PreserveNestedNamesAndRejectOverlap()
    {
        using var provider = Create();
        var storage = provider.GetRequiredService<IHybridFileStorage>();
        var docs = storage.GetBasket("docs");
        var folder = docs.Folder("a");
        var other = docs.ForTenant(8).Folder("a");
        var file = folder.Folder("sub").File("x");
        var input = await file.UploadAsync(Stream.Null, TestToken);
        Assert.Equal(input.Id, Assert.Single(await folder.ListAsync(TestToken).ToListAsync(TestToken)));
        await Assert.ThrowsAsync<InvalidOperationException>(() => folder.MoveToAsync(folder.Folder("b"), TestToken));
        await Assert.ThrowsAsync<InvalidOperationException>(() => file.MoveToAsync(docs, TestToken));
        var options = new BatchOptions { MaxDegreeOfParallelism = 2 };
        (await folder.CopyToAsync(other, options, TestToken)).ThrowIfHasErrors();
        var archive = storage.GetBasket("archive").Folder();
        (await other.MoveToAsync(archive, options, TestToken)).ThrowIfHasErrors();
        Assert.Empty(await other.ListAsync(TestToken).ToListAsync(TestToken));
        Assert.True(await archive.File("sub/x").ExistsAsync(TestToken));
        Assert.True(await file.ExistsAsync(TestToken));
    }

    [Fact]
    public async Task References_RejectUnsafePathsForeignScopesAndCancellation()
    {
        using var provider = Create();
        using var other = Create();
        var docs = provider.GetRequiredService<IHybridFileStorage>().GetBasket("docs");
        var foreign = other.GetRequiredService<IHybridFileStorage>().GetBasket("archive");
        Assert.Throws<ArgumentException>(() => docs.File("/a"));
        Assert.Throws<ArgumentException>(() => docs.Folder("a").File("../x"));
        Assert.Throws<ArgumentException>(() => docs.Folder("a").Folder("/"));
        var file = docs.File("a");
        await file.UploadAsync(Stream.Null, TestToken);
        await Assert.ThrowsAsync<ArgumentException>(() => file.MoveToAsync(foreign, TestToken));
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();
        var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => file.DeleteAsync(cts.Token));
        Assert.Equal(cts.Token, error.CancellationToken);
        Assert.True(await file.ExistsAsync(TestToken));
    }

    [Fact]
    public async Task MultipleProvidersWithSamePath_RejectDeletion()
    {
        var first = new InMemoryFileStorage(new InMemoryFileStorageOptions { Basket = "docs" });
        var second = new InMemoryFileStorage(new InMemoryFileStorageOptions { Basket = "docs" });
        using var provider = new ServiceCollection()
            .AddSingleton<IFileStorage>(first).AddSingleton<IFileStorage>(second)
            .AddSaHybridFileStorage().BuildServiceProvider();
        var input = new UploadFileInput { FileName = "a" };
        var id = (await first.UploadAsync(input, Stream.Null, TestToken)).Id;
        await second.UploadAsync(input, Stream.Null, TestToken);
        var file = provider.GetRequiredService<IHybridFileStorage>().File(FilePath.Parse("docs/0/a"));
        await Assert.ThrowsAsync<InvalidOperationException>(() => file.ExistsAsync(TestToken));
        await Assert.ThrowsAsync<InvalidOperationException>(() => file.DeleteAsync(TestToken));
        Assert.NotNull(await first.GetMetadataAsync(id.ToString(), TestToken));
        Assert.NotNull(await second.GetMetadataAsync(id.ToString(), TestToken));
    }
}
