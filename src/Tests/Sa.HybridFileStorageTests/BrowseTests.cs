using Microsoft.Extensions.DependencyInjection;
using Sa.HybridFileStorage;
using Sa.HybridFileStorage.Domain;
using System.Runtime.CompilerServices;
using static Sa.HybridFileStorage.StoragePermissions;

namespace Sa.HybridFileStorageTests;

public sealed partial class AccessTests
{
    [Fact]
    public async Task Browse_ProjectsDirectChildrenAndSearchesLeafNamesWithStablePages()
    {
        using var root = Create(new Policy());
        using var scope = root.CreateScope();
        var storage = scope.ServiceProvider.GetRequiredService<IHybridFileStorage>();
        var docs = storage.GetBasket("docs");
        foreach (var name in new[] { "other/a.pdf", "reports/b.pdf", "reports/sub/a.pdf", "reports/sub/deep/b.pdf", "reports/a.PDF" })
        {
            using var source = new MemoryStream([1, 2]);
            await docs.UploadAsync(name, source, TestToken);
        }
        await docs.UploadAsync("reports/z.txt", Stream.Null, TestToken);
        var folder = docs.Folder("reports");
        Assert.Equal(["a.PDF", "b.pdf", "z.txt"], (await folder.EnumerateFilesAsync(TestToken).ToListAsync(TestToken)).Select(e => e.Name));
        var sub = Assert.Single(await folder.EnumerateFoldersAsync(TestToken).ToListAsync(TestToken));
        Assert.Equal(StorageEntryKind.Folder, sub.Kind);
        Assert.Equal("reports/sub", sub.Path);
        Assert.Null(sub.FileId);
        Assert.Null(sub.Metadata);
        var page = await folder.EnumeratePagesAsync(new FolderQuery { Offset = 1, PageSize = 2, IncludeTotalCount = true }, TestToken).FirstAsync(TestToken);
        Assert.Equal(4, page.TotalCount);
        Assert.Equal(3, page.NextOffset);
        Assert.Equal(["b.pdf", "sub"], page.Items.Select(e => e.Name));
        var query = new FolderQuery { Pattern = "?.pdf", Limit = 2, MinBytes = 2, MaxBytes = 2 };
        var pages = query with { View = FolderView.RecursiveFiles, PageSize = 2, Limit = null };
        var firstPage = await folder.EnumeratePagesAsync(pages, TestToken).FirstAsync(TestToken);
        var lastPage = await folder.EnumeratePagesAsync(pages with { ContinuationToken = firstPage.ContinuationToken }, TestToken).FirstAsync(TestToken);
        Assert.Null(firstPage.TotalCount);
        Assert.Null(lastPage.NextOffset);
        var first = firstPage.Items;
        var last = lastPage.Items;
        Assert.Equal(["reports/a.PDF", "reports/b.pdf", "reports/sub/a.pdf", "reports/sub/deep/b.pdf"],
            first.Concat(last).Select(e => e.Path));
        Assert.NotNull(first[0].CreatedAt);
        Assert.NotNull(first[0].LastModifiedAt);
        Assert.NotNull(first[0].ContentType);
        Assert.True(await storage.ExistsAsync(TestValue.Required(first[0].FileId), TestToken));
        Assert.Empty(await folder.SearchStreamAsync(query with { ModifiedBefore = first[0].CreatedAt?.AddDays(-1) }, TestToken).ToListAsync(TestToken));
        Assert.Empty(await folder.SearchStreamAsync(query with { ContentType = "text/plain" }, TestToken).ToListAsync(TestToken));
        Assert.Equal(4, (await folder.SearchStreamAsync("*.pdf", TestToken).ToListAsync(TestToken)).Count);
        Assert.Equal(5, (await folder.ListAsync(TestToken).ToListAsync(TestToken)).Count);
        Assert.Empty(await folder.Folder("missing").EnumerateEntriesAsync(TestToken).ToListAsync(TestToken));
        Assert.Equal(2, (await folder.EnumerateFilesAsync(query, TestToken).ToListAsync(TestToken)).Count);
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => folder.EnumerateFilesAsync(new FolderQuery { Limit = 0 }, TestToken).ToListAsync(TestToken).AsTask());
        await Assert.ThrowsAsync<ArgumentException>(() => folder.SearchStreamAsync("sub/*", TestToken).ToListAsync(TestToken).AsTask());
    }

    [Fact]
    public async Task Browse_HidesNamesMetadataAndCountsBeforePagination()
    {
        using var root = Create(new Policy());
        using var scope = root.CreateScope();
        var sp = scope.ServiceProvider;
        var docs = sp.GetRequiredService<IHybridFileStorage>().GetBasket("docs");
        foreach (var path in new[] { "a.exe", "bad/a.exe", "secret/a.txt", "secret/child/b.txt", "names/n.txt", "ok/z.txt", "z.txt" })
            await docs.UploadAsync("reports/" + path, Stream.Null, TestToken);
        using var data = new MemoryStream([1, 2, 3]);
        var large = await docs.UploadAsync("reports/large/hidden.txt", data, TestToken);
        var request = new StorageAccessRequest()
            .ForTenant(42, ReadOnly, "docs", "reports", [".txt"], 2)
            .ForTenant(42, Read, "docs", "reports/secret")
            .ForTenant(42, ReadOnly, "docs", "reports/secret/child")
            .ForTenant(42, List, "docs", "reports/names")
            .WithLimits(maxOperations: 9);
        await using var access = await sp.GetRequiredService<IStorageAccessFactory>().CreateAsync(request, TestToken);
        var folder = access.GetBasket("docs").Folder("reports");
        var first = await folder.EnumeratePagesAsync(new FolderQuery { PageSize = 1, IncludeTotalCount = true }, TestToken).FirstAsync(TestToken);
        Assert.Equal("names", Assert.Single(first.Items).Name);
        Assert.Equal(3, first.TotalCount);
        Assert.Equal(1, first.NextOffset);
        Assert.Equal(["names", "ok"], (await folder.EnumerateFoldersAsync(TestToken).ToListAsync(TestToken)).Select(e => e.Name));
        var search = await folder.SearchStreamAsync("*.txt", TestToken).ToListAsync(TestToken);
        Assert.Equal(3, search.Count);
        Assert.Null(search[0].Metadata);
        Assert.Equal(0, search[1].Length);
        Assert.Equal(2, (await folder.SearchStreamAsync(new FolderQuery { MaxBytes = 2 }, TestToken).ToListAsync(TestToken)).Count);
        Assert.Equal(3, (await folder.ListAsync(TestToken).ToListAsync(TestToken)).Count);
        var streamed = await folder.SearchStreamAsync("*", TestToken).ToListAsync(TestToken);
        Assert.Equal(search.Select(e => e.Path), streamed.Select(e => e.Path).Order(StringComparer.Ordinal));
        Assert.Single(await folder.EnumerateFilesAsync(TestToken).ToListAsync(TestToken));
        Assert.False(await folder.File("large/hidden.txt").ExistsAsync(TestToken));
        Assert.Null(await access.TryGetInfoAsync(large.Id, TestToken));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => folder.EnumerateFilesAsync(TestToken).ToListAsync(TestToken).AsTask());
        Assert.Equal(new StorageAccessUsage(0, 0, 9, null), access.Usage);
    }

    [Fact]
    public async Task Streaming_StopsBetweenResultsOnRevocationOrCallerCancellation()
    {
        using var root = Create(new Policy());
        using var scope = root.CreateScope();
        var sp = scope.ServiceProvider;
        var docs = sp.GetRequiredService<IHybridFileStorage>().GetBasket("docs");
        await docs.UploadAsync("a", Stream.Null, TestToken);
        await docs.UploadAsync("b", Stream.Null, TestToken);
        await using var access = await sp.GetRequiredService<IStorageAccessFactory>().CreateAsync(
            new StorageAccessRequest().ForTenant(42, ReadOnly), TestToken);
        var folder = access.GetBasket("docs").Folder();
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(TestToken);
        await using var first = folder.EnumerateFilesAsync(cancel.Token).GetAsyncEnumerator(cancel.Token);
        Assert.True(await first.MoveNextAsync());
        await cancel.CancelAsync();
        var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first.MoveNextAsync().AsTask());
        Assert.Equal(cancel.Token, error.CancellationToken);
        await using var second = folder.EnumerateFilesAsync(TestToken).GetAsyncEnumerator(TestToken);
        Assert.True(await second.MoveNextAsync());
        await access.DisposeAsync();
        await Assert.ThrowsAsync<ObjectDisposedException>(() => second.MoveNextAsync().AsTask());
        Assert.Equal(2, access.Usage.OperationCount);
    }

    private sealed class Probe(string type, params string[] paths) : IFileStorage, IFileBrowser
    {
        public int ReadCount { get; private set; }
        public int Disposals { get; private set; }
        public string Basket => "docs";
        public string StorageType => type;
        public bool IsReadOnly => true;
        public StorageCapabilities Capabilities => StorageCapabilities.List;
        public bool CanProcess(string fileId) => fileId.StartsWith(type + "://", StringComparison.Ordinal);

        public async IAsyncEnumerable<StorageCandidate> EnumerateAsync(StorageScan scan, [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            try
            {
                foreach (string path in paths)
                {
                    await Task.Yield();
                    cancellationToken.ThrowIfCancellationRequested();
                    ReadCount++;
                    yield return new StorageCandidate(FileId.Parse($"{type}://docs/{scan.TenantId}/{path}"));
                }
            }
            finally
            {
                Disposals++;
            }
        }

        public Task<StorageResult> UploadAsync(UploadFileInput metadata, Stream fileStream, CancellationToken cancellationToken)
            => throw new NotSupportedException();
        public Task<bool> DownloadAsync(string fileId, Func<Stream, CancellationToken, Task> loadStream, CancellationToken cancellationToken)
            => throw new NotSupportedException();
        public Task<bool> DeleteAsync(string fileId, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<FileMetadata?> GetMetadataAsync(string fileId, CancellationToken cancellationToken) => throw new NotSupportedException();
    }

    [Fact]
    public async Task Pages_ReadOneVisibleEntryAheadAndDisposeAcrossProviders()
    {
        var policy = new Policy();
        var a = new Probe("aaa", "hidden.exe", "sub/file.txt", "a.txt");
        var b = new Probe("bbb", "sub/another.txt", "hidden.exe", "b.txt", "c.txt", "d.txt");
        using var root = new ServiceCollection()
            .AddSingleton<IFileStorage>(a).AddSingleton<IFileStorage>(b)
            .AddSingleton<IStorageAuthorization>(policy).AddSingleton<IStorageAudit>(policy)
            .AddSaHybridFileStorage(o => o.EnableAccess()).BuildServiceProvider();
        using var scope = root.CreateScope();
        await using var access = await scope.ServiceProvider.GetRequiredService<IStorageAccessFactory>().CreateAsync(
            new StorageAccessRequest().ForTenant(42, ReadOnly, extensions: [".txt"]), TestToken);
        var folder = access.GetBasket("docs").Folder();
        var query = new FolderQuery { PageSize = 2 };
        var pages = folder.EnumeratePagesAsync(query, TestToken);
        Assert.Equal(0, a.ReadCount);
        var page = await pages.FirstAsync(TestToken);
        Assert.Equal(["sub", "a.txt"], page.Items.Select(e => e.Name));
        Assert.Null(page.TotalCount);
        Assert.Equal(2, page.NextOffset);
        Assert.Equal(3, a.ReadCount);
        Assert.Equal(3, b.ReadCount);
        Assert.Equal(1, a.Disposals);
        Assert.Equal(0, b.Disposals);
        Assert.NotNull(page.ContinuationToken);
        var next = query with { ContinuationToken = page.ContinuationToken };
        var rest = await folder.EnumeratePagesAsync(next, TestToken).ToListAsync(TestToken);
        Assert.Equal(3, a.ReadCount);
        Assert.Equal(5, b.ReadCount);
        Assert.Equal(1, b.Disposals);
        Assert.Null(rest[0].TotalCount);
        Assert.Equal(["b.txt", "c.txt", "d.txt"], rest.SelectMany(p => p.Items).Select(e => e.Name));
        Assert.Null(rest[^1].NextOffset);
        Assert.Equal(2, access.Usage.OperationCount);
    }

    [Fact]
    public async Task Continuation_BindsScopeAndSessionAndCanOnlyBeUsedOnce()
    {
        using var root = Create(new Policy());
        using var scope = root.CreateScope();
        var sp = scope.ServiceProvider;
        var docs = sp.GetRequiredService<IHybridFileStorage>().GetBasket("docs");
        foreach (string name in new[] { "a", "b", "c" })
            await docs.UploadAsync(name, Stream.Null, TestToken);
        var factory = sp.GetRequiredService<IStorageAccessFactory>();
        var request = new StorageAccessRequest().ForTenant(42, ReadOnly).ForTenant(100, ReadOnly);
        await using var access = await factory.CreateAsync(request, TestToken);
        await using var other = await factory.CreateAsync(request, TestToken);
        var folder = access.GetBasket("docs").Folder();
        var query = new FolderQuery { PageSize = 1 };
        var first = await folder.EnumeratePagesAsync(query, TestToken).FirstAsync(TestToken);
        Assert.NotNull(first.ContinuationToken);
        var next = query with { ContinuationToken = first.ContinuationToken };
        Task<FolderPage> ReadPage(FolderReference target, FolderQuery options)
            => target.EnumeratePagesAsync(options, TestToken).FirstAsync(TestToken).AsTask();
        await Assert.ThrowsAsync<InvalidOperationException>(() => ReadPage(folder.Folder("other"), next));
        await Assert.ThrowsAsync<InvalidOperationException>(() => ReadPage(access.GetBasket("archive").Folder(), next));
        await Assert.ThrowsAsync<InvalidOperationException>(() => ReadPage(access.ForTenant(100).GetBasket("docs").Folder(), next));
        await Assert.ThrowsAsync<InvalidOperationException>(() => ReadPage(other.GetBasket("docs").Folder(), next));
        await Assert.ThrowsAsync<InvalidOperationException>(() => ReadPage(folder, next with { Pattern = "b*" }));
        var second = await ReadPage(folder, next);
        Assert.Equal("b", Assert.Single(second.Items).Name);
        await Assert.ThrowsAsync<InvalidOperationException>(() => ReadPage(folder, next));
        await access.DisposeAsync();
        await Assert.ThrowsAsync<ObjectDisposedException>(() => ReadPage(folder, next with { ContinuationToken = second.ContinuationToken }));
    }
}
