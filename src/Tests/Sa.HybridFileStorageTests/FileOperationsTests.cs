using Microsoft.Extensions.DependencyInjection;
using Sa.HybridFileStorage;
using Sa.HybridFileStorage.Domain;

namespace Sa.HybridFileStorageTests;

public sealed class FileOperationsTests
{
    private static CancellationToken TestToken => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData("mem://1/2024/x", "", "2024/x", null)]
    [InlineData("s3://docs/1/2024/x", "docs", "2024/x", null)]
    [InlineData("pg://docs/1/0/x", "docs", "x", 0L)]
    public void Parse_PreservesLayout(string key, string basket, string name, long? timestamp)
    {
        var id = FileId.Parse(key);
        Assert.Equal(key, id.ToString());
        Assert.Equal(basket, id.Basket);
        Assert.Equal(1, id.TenantId);
        Assert.Equal(name, id.FileName);
        Assert.Equal(timestamp, id.Timestamp);
    }

    [Fact]
    public async Task Move_DeleteVeto_ReportsCommittedDestination()
    {
        using var provider = new ServiceCollection()
            .AddSaInMemoryFileStorage(new InMemoryFileStorageOptions { Basket = "docs" })
            .AddSaInMemoryFileStorage(new InMemoryFileStorageOptions { Basket = "archive" })
            .AddSaHybridFileStorage(b => b.ConfigureInterceptors((_, c) =>
                c.AddDeleteInterceptor(new CountingDeleteInterceptor(() => { }))))
            .BuildServiceProvider();
        var storage = provider.GetRequiredService<IHybridFileStorage>();
        var first = await storage.GetBasket("docs").UploadAsync("a.txt", Stream.Null, TestToken);
        var failure = await Assert.ThrowsAsync<HybridFileStorageNoAvailableException>(() =>
            storage.MoveAsync(first.Id, "archive", TestToken));
        var copy = Assert.IsType<StorageResult>(failure.Data["Destination"]);
        Assert.True(await storage.ExistsAsync(first.Id, TestToken));
        Assert.True(await storage.ExistsAsync(copy.Id, TestToken));
    }

    [Fact]
    public async Task Move_OnlyDeletesAfterSuccessfulCopy()
    {
        using var provider = new ServiceCollection()
            .AddSaInMemoryFileStorage(new InMemoryFileStorageOptions { Basket = "docs" })
            .AddSaInMemoryFileStorage(new InMemoryFileStorageOptions { Basket = "archive" })
            .AddSaHybridFileStorage().BuildServiceProvider();
        var storage = provider.GetRequiredService<IHybridFileStorage>();
        using var source = new MemoryStream("abc"u8.ToArray());
        var first = await storage.GetBasket("docs").UploadAsync("a.txt", source, TestToken);
        await Assert.ThrowsAsync<HybridFileStorageNoAvailableException>(() => storage.MoveAsync(first.Id, "missing", TestToken));
        Assert.True(await storage.ExistsAsync(first.Id, TestToken));
        var moved = await storage.MoveAsync(first.Id, "archive", TestToken);
        Assert.True(moved.SourceDeleted);
        Assert.False(await storage.ExistsAsync(first.Id, TestToken));
        Assert.Equal("abc", await storage.ReadAllTextAsync(moved.Destination.Id, 3, TestToken));
    }

    [Fact]
    public async Task CreateNew_DuplicateDoesNotFallThroughToAnotherProvider()
    {
        using var provider = new ServiceCollection()
            .AddSaInMemoryFileStorage(new InMemoryFileStorageOptions { Basket = "docs" })
            .AddSaInMemoryFileStorage(new InMemoryFileStorageOptions { Basket = "docs" })
            .AddSaHybridFileStorage().BuildServiceProvider();
        var storage = provider.GetRequiredService<IHybridFileStorage>();
        var input = new UploadFileInput { FileName = "a.txt", Mode = FileWriteMode.CreateNew };
        using var source = new MemoryStream("abc"u8.ToArray());
        var first = await storage.UploadAsync("docs", input, source, TestToken);
        await Assert.ThrowsAsync<IOException>(() => storage.UploadAsync("docs", input, Stream.Null, TestToken));
        Assert.Equal("abc", await storage.ReadAllTextAsync(first.Id, 3, TestToken));
        await Assert.ThrowsAsync<InvalidOperationException>(() => storage.MoveAsync(first.Id, "archive", TestToken));
        var unique = await storage.UploadAsync("docs", input with { Mode = FileWriteMode.CreateUnique }, Stream.Null, TestToken);
        Assert.NotEqual(first.Id, unique.Id);
        Assert.EndsWith(".txt", unique.Id.FileName, StringComparison.Ordinal);
    }

    [Fact]
    public void Parse_ValidatesKeys()
    {
        Assert.False(FileId.TryParse("fs://docs/-1/test", out _));
        Assert.False(FileId.TryParse("pg://docs/1/file", out _));
        Assert.Throws<FormatException>(() => FileId.Parse("bad"));
        Assert.Equal(123, FileId.Parse("db://docs/1/123/x", FileIdFormat.WithTimestamp).Timestamp);
    }

    [Theory]
    [InlineData("docs")]
    [InlineData("")]
    public async Task ScopedUpload_ReadAndDelete(string basket)
    {
        using var provider = new ServiceCollection()
            .AddSaInMemoryFileStorage(new InMemoryFileStorageOptions { Basket = basket })
            .AddSaHybridFileStorage().BuildServiceProvider();
        var storage = provider.GetRequiredService<IHybridFileStorage>();
        using var stream = new MemoryStream("abc"u8.ToArray());
        var file = await storage.GetBasket(basket).ForTenant(42).UploadAsync("2024/a.txt", stream, TestToken);
        var id = file.Id;
        Assert.Equal(42, id.TenantId);
        Assert.Null(file.DownloadUrl);
        Assert.True(await storage.ExistsAsync(id, TestToken));
        Assert.Equal(3, (await storage.GetInfoAsync(id, TestToken)).Length);
        Assert.Equal("abc", await storage.ReadAllTextAsync(id, 3, TestToken));
        await Assert.ThrowsAsync<IOException>(() => storage.ReadAllBytesAsync(id, 2, TestToken));
        using var destination = new MemoryStream();
        await storage.DownloadToAsync(id, destination, TestToken);
        Assert.True(destination.CanWrite);
        Assert.Equal(stream.ToArray(), destination.ToArray());
        Assert.True(await storage.DeleteAsync(id, TestToken));
        Assert.False(await storage.ExistsAsync(id, TestToken));
        Assert.False(await storage.TryDownloadToAsync(id, destination, TestToken));
        await Assert.ThrowsAsync<FileNotFoundException>(() => storage.DownloadToAsync(id, destination, TestToken));
        await Assert.ThrowsAsync<FileNotFoundException>(() => storage.GetInfoAsync(id, TestToken));
    }
}
