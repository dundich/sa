using Microsoft.Extensions.DependencyInjection;
using Sa.HybridFileStorage;
using Sa.HybridFileStorage.Domain;
using static Sa.HybridFileStorage.StoragePermissions;

namespace Sa.HybridFileStorageTests;

public sealed partial class AccessTests
{
    private sealed class ForwardStream(byte[] data) : MemoryStream(data)
    {
        public override bool CanSeek => false;
        public override long Length => throw new NotSupportedException();
    }

    [Fact]
    public async Task FolderRules_ApplyToListingPathsKeysAndWrites()
    {
        var policy = new Policy();
        using var root = Create(policy);
        using var scope = root.CreateScope();
        var sp = scope.ServiceProvider;
        var app = sp.GetRequiredService<IHybridFileStorage>().GetBasket("docs");
        using var data = new MemoryStream([1, 2, 3]);
        var file = await app.UploadAsync("reports/sub/a.PDF", data, TestToken);
        var hidden = await app.UploadAsync("reports/a.exe", Stream.Null, TestToken);
        var outside = await app.UploadAsync("reports-old/a.pdf", Stream.Null, TestToken);
        string[] extensions = [".pdf", ".docx", ".txt"];
        var request = new StorageAccessRequest()
            .ForTenant(42, ReadOnly, "docs", "reports", extensions, 3)
            .ForTenant(42, CreateOnly, "docs", "generated", [".json", ".md"], 2);
        extensions[0] = ".exe";
        await using var access = await sp.GetRequiredService<IStorageAccessFactory>().CreateAsync(request, TestToken);
        Assert.Null(access.ExpiresAt);
        var docs = access.ForTenant(42).GetBasket("docs");
        Assert.Equal(file.Id, Assert.Single(await docs.Folder("reports").ListAsync(TestToken).ToListAsync(TestToken)));
        Assert.Equal(new byte[] { 1, 2, 3 }, await access.ReadAllBytesAsync(file.Id, 3, TestToken));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => access.GetInfoAsync(hidden.Id, TestToken));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => access.DownloadToAsync(outside.Id, Stream.Null, TestToken));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => access.GetBasket("archive").ListAsync("reports", TestToken).ToListAsync(TestToken).AsTask());
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => docs.File("generated/a.txt").UploadAsync(Stream.Null, TestToken));
        var forged = FileId.Parse("mem://docs/42/999/reports/a.pdf", FileIdFormat.WithTimestamp);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => access.GetInfoAsync(forged, TestToken));
        var target = docs.File("generated/a.md");
        using var tooLarge = new ForwardStream([1, 2, 3]);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => target.UploadAsync(tooLarge, TestToken));
        Assert.False(await app.File("generated/a.md").ExistsAsync(TestToken));
        using var ok = new ForwardStream([4, 5]);
        var created = await target.UploadAsync(ok, TestToken);
        await Assert.ThrowsAsync<IOException>(() => target.UploadAsync(Stream.Null, TestToken));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => access.GetInfoAsync(created.Id, TestToken));
        Assert.Equal(new StorageAccessUsage(3, 2, 5, null), access.Usage);
        Assert.Contains(policy.Events, e => e.Path == "generated/a.md" && e.Permissions == CreateOnly);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(4)]
    public async Task FolderMove_EnforcesDestinationAndBudgetsPerItem(int parallelism)
    {
        using var root = Create(new Policy());
        using var scope = root.CreateScope();
        var sp = scope.ServiceProvider;
        var app = sp.GetRequiredService<IHybridFileStorage>().GetBasket("docs");
        foreach (string name in new[] { "a.md", "b.md", "hidden.exe", "big.md" })
        {
            using var stream = new MemoryStream(new byte[name == "big.md" ? 4 : 2]);
            await app.UploadAsync("reports/" + name, stream, TestToken);
        }
        var request = new StorageAccessRequest()
            .ForTenant(42, ReadOnly | Delete, "docs", "reports", maxFileBytes: 4)
            .ForTenant(100, CreateOnly, "docs", "generated", [".md"], 2)
            .WithLimits(maxTotalReadBytes: 8, maxOperations: 5);
        await using var access = await sp.GetRequiredService<IStorageAccessFactory>().CreateAsync(request, TestToken);
        var source = access.ForTenant(42).GetBasket("docs").Folder("reports");
        var target = access.ForTenant(100).GetBasket("docs").Folder("generated");
        var result = await source.MoveToAsync(target, new BatchOptions { MaxDegreeOfParallelism = parallelism }, TestToken);
        Assert.Equal(2, result.Succeeded.Count);
        Assert.Equal(2, result.Failed.Count);
        Assert.All(result.Failed, f => Assert.IsType<UnauthorizedAccessException>(f.Exception));
        Assert.Equal(2, (await app.ListAsync("reports", TestToken).ToListAsync(TestToken)).Count);
        Assert.Equal(5, access.Usage.OperationCount);
        Assert.Equal(4, access.Usage.BytesWritten);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => source.ListAsync(TestToken).ToListAsync(TestToken).AsTask());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ParallelKeys_ShareOneSessionBudget(bool bytes)
    {
        using var root = Create(new Policy());
        using var scope = root.CreateScope();
        var sp = scope.ServiceProvider;
        var app = sp.GetRequiredService<IHybridFileStorage>().GetBasket("docs");
        using var data = new MemoryStream([1, 2, 3]);
        var id = (await app.UploadAsync("a.txt", data, TestToken)).Id;
        var request = new StorageAccessRequest().ForTenant(42, Read)
            .WithLimits(maxTotalReadBytes: bytes ? 6 : null, maxOperations: bytes ? null : 2);
        await using var access = await sp.GetRequiredService<IStorageAccessFactory>().CreateAsync(request, TestToken);
        request.WithLimits();
        var errors = await Task.WhenAll(Enumerable.Range(0, 20).Select(async _ =>
        {
            await Task.Yield();
            return await Record.ExceptionAsync(() => access.DownloadToAsync(id, Stream.Null, TestToken));
        }));
        Assert.Equal(2, errors.Count(e => e == null));
        Assert.Equal(18, errors.Count(e => e is UnauthorizedAccessException));
        Assert.Equal(new StorageAccessUsage(6, 0, bytes ? 20 : 2, null), access.Usage);
    }

    [Fact]
    public async Task CreateOnly_RequiresProviderSupportBeforeOpeningSource()
    {
        var policy = new Policy();
        var fake = new FakeFileStorage("docs", "fake");
        using var root = new ServiceCollection().AddSingleton<IFileStorage>(fake)
            .AddSingleton<IStorageAuthorization>(policy).AddSingleton<IStorageAudit>(policy)
            .AddSaHybridFileStorage(b => b.EnableAccess()).BuildServiceProvider();
        using var scope = root.CreateScope();
        await using var access = await scope.ServiceProvider.GetRequiredService<IStorageAccessFactory>()
            .CreateAsync(new StorageAccessRequest().ForTenant(42, CreateOnly), TestToken);
        await Assert.ThrowsAsync<NotSupportedException>(() => access.UploadFromFactoryAsync("docs",
            new UploadFileInput { FileName = "a" }, _ => throw new InvalidOperationException(), TestToken));
        Assert.Equal(0, fake.UploadCount);
    }

    [Theory]
    [InlineData(2, false)]
    [InlineData(3, true)]
    public async Task UnknownLength_IsCheckedBeforeCallbackAndBorrowEndsWithCallback(int limit, bool fits)
    {
        var policy = new Policy();
        var fake = new FakeFileStorage("docs", "fake", hasFileOnDownload: true, open: () => new ForwardStream([1, 2, 3]));
        using var root = new ServiceCollection().AddSingleton<IFileStorage>(fake)
            .AddSingleton<IStorageAuthorization>(policy).AddSingleton<IStorageAudit>(policy)
            .AddSaHybridFileStorage(b => b.EnableAccess()).BuildServiceProvider();
        using var scope = root.CreateScope();
        await using var access = await scope.ServiceProvider.GetRequiredService<IStorageAccessFactory>()
            .CreateAsync(new StorageAccessRequest().ForTenant(42, Read, "docs", "a", maxFileBytes: limit)
                .WithLimits(maxTotalReadBytes: 4), TestToken);
        var id = FileId.Parse("fake://docs/42/a/x.txt");
        Stream? borrowed = null;
        var error = await Record.ExceptionAsync(() => access.DownloadAsync(id, (stream, _) =>
        {
            borrowed = stream;
            Assert.False(stream.CanWrite);
            Assert.Equal(1, stream.ReadByte());
            return Task.CompletedTask;
        }, TestToken));
        if (!fits)
        {
            Assert.IsType<UnauthorizedAccessException>(error);
            Assert.Null(borrowed);
            Assert.Equal(0, access.Usage.BytesRead);
            return;
        }
        Assert.Null(error);
        Assert.NotNull(borrowed);
        Assert.Throws<ObjectDisposedException>(() => borrowed.ReadByte());
        await access.DownloadToAsync(id, Stream.Null, TestToken);
        Assert.Equal(4, access.Usage.BytesRead);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => access.DownloadToAsync(id, Stream.Null, TestToken));
    }

    [Fact]
    public async Task NestedScopeOverridesBroadGrantAndCopyUsesOneSlot()
    {
        var policy = new Policy();
        using var root = Create(policy);
        using var scope = root.CreateScope();
        var sp = scope.ServiceProvider;
        var app = sp.GetRequiredService<IHybridFileStorage>().GetBasket("docs");
        using var data = new MemoryStream([1, 2, 3]);
        var file = await app.UploadAsync("reports/a.txt", data, TestToken);
        var hidden = await app.UploadAsync("reports/b.md", Stream.Null, TestToken);
        var request = new StorageAccessRequest().ForTenant(42, ReadOnly | Write)
            .ForTenant(42, ReadOnly, "docs", "reports", [".txt"], 3)
            .ForTenant(42, CreateOnly, "docs", "generated", [".md"], 3)
            .WithLimits(3, 2);
        await using var access = await sp.GetRequiredService<IStorageAccessFactory>().CreateAsync(request, TestToken);
        Assert.Contains(policy.Events, e => e.Rule?.Folder == "reports/" && e.Rule.MaxFileBytes == 3 && e.Limits?.MaxOperations == 2);
        var docs = access.GetBasket("docs");
        Assert.Equal(file.Id, Assert.Single(await docs.ListAsync(cancellationToken: TestToken).ToListAsync(TestToken)));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => access.GetInfoAsync(hidden.Id, TestToken));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => docs.UploadAsync("reports/a.txt", Stream.Null, TestToken));
        var copy = await docs.File("reports/a.txt").CopyToAsync(docs.File("generated/b.md"), TestToken);
        Assert.Equal(new StorageAccessUsage(3, 3, 2, null), access.Usage);
        Assert.True(await sp.GetRequiredService<IHybridFileStorage>().ExistsAsync(copy.Id, TestToken));
    }

    [Fact]
    public async Task ParallelCreateOnly_OneSuccessfulWriteAndNoReplacement()
    {
        using var root = Create(new Policy());
        using var scope = root.CreateScope();
        var sp = scope.ServiceProvider;
        await using var access = await sp.GetRequiredService<IStorageAccessFactory>().CreateAsync(
            new StorageAccessRequest().ForTenant(42, CreateOnly, "docs", "generated", [".md"], 1), TestToken);
        var file = access.GetBasket("docs").File("generated/x.md");
        var attempts = await Task.WhenAll(Enumerable.Range(1, 8).Select(async i =>
        {
            using var source = new MemoryStream([(byte)i]);
            var error = await Record.ExceptionAsync(() => file.UploadAsync(source, TestToken));
            return (i, error);
        }));
        var winner = Assert.Single(attempts, attempt => attempt.error == null);
        Assert.Equal(7, attempts.Count(a => a.error is IOException));
        using var output = new MemoryStream();
        await sp.GetRequiredService<IHybridFileStorage>().GetBasket("docs").DownloadAsync(file.Path, output, TestToken);
        Assert.Equal((byte)winner.i, Assert.Single(output.ToArray()));
        Assert.Equal(new StorageAccessUsage(0, 1, 8, null), access.Usage);
    }
}
