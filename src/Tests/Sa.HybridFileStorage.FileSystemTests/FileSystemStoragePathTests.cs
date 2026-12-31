using Microsoft.Extensions.DependencyInjection;
using Sa.Data.TempFolder;
using Sa.HybridFileStorage.Domain;
using Sa.HybridFileStorage.FileSystem;

namespace Sa.HybridFileStorage.FileSystemTests;

/// <summary>
/// What this storage claims to own. A File ID is caller input, and <c>CanProcess</c> is what the
/// hybrid chain uses to pick a candidate and what gates download/delete here — so a foreign scheme,
/// a sibling basket that only shares the name prefix, and an ID the OS cannot resolve must all read
/// as "not mine" instead of being served or throwing.
/// </summary>
public sealed class FileSystemStoragePathTests : IAsyncLifetime
{
    private const string Name = "path-ownership";
    private const string Basket = FileSystemStorageOptions.DefaultBasket;

    private readonly string _root =
        Path.Combine(Path.GetTempPath(), $"fs_paths_{Path.GetRandomFileName()}");

    private ServiceProvider? _provider;

    public ValueTask InitializeAsync()
    {
        _provider = new ServiceCollection().AddFsStorage(_root, Name).BuildServiceProvider();
        return ValueTask.CompletedTask;
    }

    public ValueTask DisposeAsync()
    {
        _provider?.Dispose();
        try { Directory.Delete(_root, true); } catch { /* best effort */ }
        return ValueTask.CompletedTask;
    }

    private IFileStorage Storage => TestValue.Required(_provider).GetRequiredService<IFileStorage>();

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task ParsedPaths_RetainSourceAndDestinationThroughNativeCopy()
    {
        using var root = new ServiceCollection().AddSingleton(Storage).AddSaHybridFileStorage().BuildServiceProvider();
        var storage = root.GetRequiredService<IHybridFileStorage>();
        string key = $"{Storage.Basket}/7/reports/2026/input.bin";
        string copy = $"{Storage.Basket}/8/reports/output.bin";
        var source = storage.File(FilePath.Parse(key));
        var target = storage.File(FilePath.Parse(copy));
        using var data = new MemoryStream([1, 2, 3]);
        await source.UploadAsync(data, Token);
        Assert.Same(key, (await source.ResolveAsync(Token)).Address!.Value.ToString());
        var result = await source.CopyToAsync(target, Token);
        Assert.Same(copy, result.Id.Address!.Value.ToString());
        Assert.Equal("reports/output.bin", (await target.GetInfoAsync(Token)).FileName);
        await target.DeleteAsync(Token);
        Assert.False(await target.ExistsAsync(Token));
        Assert.True(await source.ExistsAsync(Token));
    }

    [Fact]
    public async Task TransferAndRange_PreserveExactBytes()
    {
        var ct = Token;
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

    [Theory]
    [InlineData("pg://share/1/x.txt")]
    [InlineData("fsx://share/1/x.txt")]
    [InlineData("fs://share2/1/x.txt")]              // sibling basket that shares the prefix
    [InlineData("fs://share-evil/1/x.txt")]          // ditto, with a dash
    [InlineData("fs://share/1/../../../etc/passwd")] // resolves outside the basket
    public void CanProcess_RejectsIdsThisStorageDoesNotOwn(string fileId)
        => Assert.False(Storage.CanProcess(fileId));

    [Fact]
    public void CanProcess_RejectsNullAndBlank()
    {
        Assert.False(Storage.CanProcess(TestValue.Null<string>()));
        Assert.False(Storage.CanProcess(string.Empty));
    }

    [Fact]
    public void CanProcess_ReturnsFalse_ForAnIdTheOsCannotResolve()
    {
        // A NUL character makes Path.GetFullPath throw. The hybrid chain probes every storage with
        // CanProcess before any failover handling, so this must be "not mine", not an exception.
        Assert.False(Storage.CanProcess("fs://share/1/a\0b.txt"));
    }

    [Fact]
    public void CanProcess_AcceptsItsOwnBasket()
        => Assert.True(Storage.CanProcess($"fs://{Basket}/1/x.txt"));

    [Fact]
    public async Task Download_OfASiblingBasketId_DoesNotServeTheFile()
    {
        // The file really exists — in the sibling basket — so this is about ownership, not absence.
        var siblingDir = Path.Combine(_root, "share2", "1");
        Directory.CreateDirectory(siblingDir);
        await File.WriteAllTextAsync(Path.Combine(siblingDir, "x.txt"), "sibling", Token);

        var downloaded = await Storage.DownloadAsync(
            "fs://share2/1/x.txt",
            static (_, _) => Task.CompletedTask,
            Token);

        Assert.False(downloaded);
    }

    [Fact]
    public async Task Upload_NestedName_KeepsItsDirectories_AndProducesAPortableId()
    {
        using var content = new MemoryStream("payload"u8.ToArray());

        var result = await Storage.UploadAsync(
            new UploadFileInput { FileName = "sub/dir/file.txt", TenantId = 7 },
            content,
            Token);

        // Forward slashes on every OS: the sanitizer emits the platform separator, the ID does not.
        Assert.Equal($"fs://{Basket}/7/sub/dir/file.txt", result.Id.ToString());

        // The on-disk layout mirrors the ID, under the temp folder's resolved root.
        var root = TestValue.Required(_provider).GetRequiredKeyedService<ITempFolder>(Name).RootPath;
        Assert.Equal(
            Path.Combine(root, Basket, "7", "sub", "dir", "file.txt"),
            result.LocalPath);
    }

    [Fact]
    public async Task Upload_NestedName_RoundTrips()
    {
        var expected = "roundtrip"u8.ToArray();
        using var content = new MemoryStream(expected);

        var result = await Storage.UploadAsync(
            new UploadFileInput { FileName = "/api/files/var/www/report.bin", TenantId = 3 },
            content,
            Token);

        using var target = new MemoryStream();
        var downloaded = await Storage.DownloadAsync(
            result.Id.ToString(),
            async (stream, ct) => await stream.CopyToAsync(target, ct),
            Token);

        Assert.True(downloaded);
        Assert.Equal(expected, target.ToArray());
    }

    [Theory]
    [InlineData("fs://share")]
    [InlineData("fs://share/1")]
    public void CanProcess_AcceptsATruncatedId_ItIsStillInsideTheBasket(string fileId)
    {
        // Ownership is about the scope, not about the file: the hybrid chain routes such an ID to
        // this storage, and the operations below report "no file" instead of a directory failure.
        Assert.True(Storage.CanProcess(fileId));
    }

    [Theory]
    [InlineData("fs://share")]
    [InlineData("fs://share/1")]
    public async Task Download_TruncatedId_ReturnsFalse(string fileId)
    {
        // The path really is an existing directory — without the file-ID check the temp folder
        // would reject it with InvalidOperationException instead of the "no file" contract.
        Directory.CreateDirectory(Path.Combine(_root, Basket, "1"));

        var downloaded = await Storage.DownloadAsync(
            fileId,
            static (_, _) => Task.CompletedTask,
            Token);

        Assert.False(downloaded);
    }

    [Theory]
    [InlineData("fs://share")]
    [InlineData("fs://share/1")]
    public async Task Delete_TruncatedId_ReturnsFalse_AndLeavesTheDirectory(string fileId)
    {
        var tenantDir = Path.Combine(_root, Basket, "1");
        Directory.CreateDirectory(tenantDir);

        Assert.False(await Storage.DeleteAsync(fileId, Token));
        Assert.True(Directory.Exists(tenantDir), "a truncated ID must never delete a directory");
    }

    [Fact]
    public async Task ShallowPages_ResumeWithoutOpeningFilesOrFollowingLinks()
    {
        using var root = new ServiceCollection().AddSingleton(Storage).AddSaHybridFileStorage().BuildServiceProvider();
        var folder = root.GetRequiredService<IHybridFileStorage>().GetBasket(Basket).ForTenant(42).Folder("reports");
        var directory = Path.Combine(_root, Basket, "42", "reports");
        Directory.CreateDirectory(Path.Combine(directory, "empty"));
        Directory.CreateDirectory(Path.Combine(directory, "nested"));
        await File.WriteAllTextAsync(Path.Combine(directory, "nested", "child"), "nested", Token);
        var path = Path.Combine(directory, "locked.bin");
        await File.WriteAllBytesAsync(path, [1, 2, 3], Token);
        await using var exclusive = File.Open(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        var file = Assert.Single(await folder.EnumerateFilesAsync(Token).ToListAsync(Token));
        Assert.Equal(3, file.Length);
        Assert.Equal(3, (await Storage.GetMetadataAsync(TestValue.Required(file.FileId).ToString(), Token))?.Length);
        var options = new FolderQuery { PageSize = 1 };
        List<string> names = [];
        do
        {
            var page = await folder.EnumeratePagesAsync(options, Token).FirstAsync(Token);
            names.Add(Assert.Single(page.Items).Name);
            options = options with { ContinuationToken = page.ContinuationToken };
        } while (options.ContinuationToken != null);
        Assert.Equal(["empty", "locked.bin", "nested"], names.Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task StatAndBrowsing_RejectSymbolicLinks()
    {
        string directory = Path.Combine(_root, Basket, "42");
        Directory.CreateDirectory(directory);
        string target = Path.Combine(_root, "outside.txt");
        await File.WriteAllTextAsync(target, "outside", Token);
        try
        {
            File.CreateSymbolicLink(Path.Combine(directory, "link.txt"), target);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or PlatformNotSupportedException or IOException)
        {
            Assert.Skip("Symbolic links unavailable.");
        }
        await Assert.ThrowsAsync<System.Security.SecurityException>(() =>
            Storage.GetMetadataAsync($"fs://{Basket}/42/link.txt", Token));
        using var root = new ServiceCollection().AddSingleton(Storage).AddSaHybridFileStorage().BuildServiceProvider();
        var folder = root.GetRequiredService<IHybridFileStorage>().GetBasket(Basket).ForTenant(42).Folder();
        Assert.Empty(await folder.EnumerateEntriesAsync(Token).ToListAsync(Token));
    }
}
