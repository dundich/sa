using Microsoft.Extensions.DependencyInjection;
using Sa.HybridFileStorage;
using System.Runtime.CompilerServices;
using static Sa.HybridFileStorage.StoragePermissions;

namespace Sa.HybridFileStorageTests;

public sealed partial class AccessTests
{
    private sealed class Meter : IProgress<TransferProgress>
    {
        public List<TransferProgress> Updates { get; } = [];
        public void Report(TransferProgress value) => Updates.Add(value);
    }

    [Fact]
    public async Task KeyTransfers_AtomicMoveAndConflictPolicies()
    {
        using var root = Create(new Policy());
        using var scope = root.CreateScope();
        var storage = scope.ServiceProvider.GetRequiredService<IHybridFileStorage>();
        var file = storage.GetBasket("docs").File("a.txt");
        using var data = new MemoryStream([1, 2, 3]);
        var id = (await file.UploadAsync(data, TestToken)).Id;
        var meter = new Meter();
        var options = new TransferOptions { Progress = meter, RequireUnchangedSource = true };
        var first = await storage.CopyAsync(id, "archive", options, TestToken);
        Assert.Equal(3, first.BytesTransferred);
        Assert.Equal(100, meter.Updates[^1].Percent);
        Assert.Equal(3, meter.Updates[^1].TransferredBytes);
        await Assert.ThrowsAsync<IOException>(() => storage.MoveAsync(id, "archive", options with { ConflictPolicy = ConflictPolicy.Fail }, TestToken));
        var batch = await storage.CopyAsync([id], "archive", options with { ConflictPolicy = ConflictPolicy.Skip }, TestToken);
        Assert.Equal(1, batch.Summary.Skipped);
        Assert.Empty(batch.Failed);
        var skip = await storage.MoveAsync(id, "archive", options with { ConflictPolicy = ConflictPolicy.Skip }, TestToken);
        Assert.True(skip.Skipped);
        Assert.True(await file.ExistsAsync(TestToken));
        var rename = await file.MoveToAsync(storage.GetBasket("archive"), options with { ConflictPolicy = ConflictPolicy.Rename }, TestToken);
        Assert.True(rename.SourceDeleted);
        Assert.NotEqual(TestValue.Required(first.Destination).Id, TestValue.Required(rename.Destination).Id);
        Assert.False(await file.ExistsAsync(TestToken));
        Assert.Equal(new byte[] { 1, 2, 3 }, await storage.ReadAllBytesAsync(rename.Destination.Id, 3, TestToken));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(4)]
    public async Task Streaming_StopsReadingAndJoinsOnBreak(int parallelism)
    {
        using var root = Create(new Policy());
        using var scope = root.CreateScope();
        var storage = scope.ServiceProvider.GetRequiredService<IHybridFileStorage>();
        var id = (await storage.GetBasket("docs").UploadAsync("source", Stream.Null, TestToken)).Id;
        int seen = 0;
        bool disposed = false;
        async IAsyncEnumerable<FileId> Files([EnumeratorCancellation] CancellationToken ct = default)
        {
            try
            {
                while (seen < 1000)
                {
                    ct.ThrowIfCancellationRequested();
                    seen++;
                    yield return id;
                    await Task.Yield();
                }
            }
            finally
            {
                disposed = true;
            }
        }
        var options = new TransferOptions { MaxDegreeOfParallelism = parallelism, BufferCapacity = 2 };
        var first = await storage.CopyStreamAsync(Files(TestToken), "archive", options, TestToken).FirstAsync(TestToken);
        Assert.Null(first.Error);
        Assert.True(disposed);
        Assert.InRange(seen, 1, 3 + parallelism);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(TestToken);
        await using var iterator = storage.CopyStreamAsync(Files(stop.Token), "archive", options, stop.Token).GetAsyncEnumerator(stop.Token);
        Assert.True(await iterator.MoveNextAsync());
        await stop.CancelAsync();
        var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => iterator.MoveNextAsync().AsTask());
        Assert.Equal(stop.Token, error.CancellationToken);
    }

    [Fact]
    public async Task Access_RangeAndStream_RespectScopeAndBudgets()
    {
        using var root = Create(new Policy());
        using var scope = root.CreateScope();
        var sp = scope.ServiceProvider;
        var docs = sp.GetRequiredService<IHybridFileStorage>().GetBasket("docs");
        using var data = new MemoryStream([1, 2, 3, 4]);
        var id = (await docs.UploadAsync("a/test.md", data, TestToken)).Id;
        data.Position = 0;
        var big = (await docs.UploadAsync("a/big.md", data, TestToken)).Id;
        await docs.UploadAsync("a/test.exe", Stream.Null, TestToken);
        var request = new StorageAccessRequest().ForTenant(42, ReadOnly | Delete, "docs", "a", [".md"], 4)
            .ForTenant(100, CreateOnly, "archive", "b", [".md"], 4).WithLimits(maxTotalReadBytes: 6);
        await using var access = await sp.GetRequiredService<IStorageAccessFactory>().CreateAsync(request, TestToken);
        var source = access.ForTenant(42).GetBasket("docs").Folder("a");
        var target = access.ForTenant(100).GetBasket("archive").Folder("b");
        using var output = new MemoryStream();
        await access.DownloadRangeAsync(id, 1, 2, output, TestToken);
        Assert.Equal(new byte[] { 2, 3 }, output.ToArray());
        Assert.Equal(2, access.Usage.BytesRead);
        var query = new FolderQuery { Metadata = MetadataLevel.None, MinBytes = 4, PageSize = 1 };
        var page = await source.EnumeratePagesAsync(query, TestToken).FirstAsync(TestToken);
        Assert.Null(Assert.Single(page.Items).Metadata);
        await source.ReleaseContinuationAsync(TestValue.Required(page.ContinuationToken), TestToken);
        await Assert.ThrowsAsync<InvalidOperationException>(() => source.EnumeratePagesAsync(
            query with { ContinuationToken = page.ContinuationToken }, TestToken).FirstAsync(TestToken).AsTask());
        var results = await source.MoveStreamAsync(target, new TransferOptions { MaxDegreeOfParallelism = 2 }, TestToken).ToListAsync(TestToken);
        Assert.Equal(2, results.Count);
        Assert.Single(results, x => x.SourceDeleted);
        Assert.Single(results, x => x.Error is UnauthorizedAccessException);
        Assert.Equal(6, access.Usage.BytesRead);
        Assert.Equal(4, access.Usage.BytesWritten);
        await access.DisposeAsync();
        await Assert.ThrowsAsync<ObjectDisposedException>(() => access.DownloadRangeAsync(big, 0, 1, output, TestToken));
    }

    [Fact]
    public async Task ConfiguredCursors_RespectBothBoundsAndReleaseCapacity()
    {
        using var root = new ServiceCollection().AddSaInMemoryFileStorage(new InMemoryFileStorageOptions { Basket = "docs" })
            .AddSaHybridFileStorage(b => b.ConfigureCursors(new CursorOptions { MaxPending = 1, MaxPageSize = 1 }))
            .BuildServiceProvider();
        var folder = root.GetRequiredService<IHybridFileStorage>().GetBasket("docs").Folder();
        await folder.File("a").UploadAsync(Stream.Null, TestToken);
        await folder.File("b").UploadAsync(Stream.Null, TestToken);
        Assert.Throws<ArgumentOutOfRangeException>(() => folder.EnumeratePagesAsync(new FolderQuery { PageSize = 2 }, TestToken));
        var query = new FolderQuery { PageSize = 1 };
        var first = await folder.EnumeratePagesAsync(query, TestToken).FirstAsync(TestToken);
        await Assert.ThrowsAsync<InvalidOperationException>(() => folder.EnumeratePagesAsync(query, TestToken).FirstAsync(TestToken).AsTask());
        await folder.ReleaseContinuationAsync(TestValue.Required(first.ContinuationToken), TestToken);
        var again = await folder.EnumeratePagesAsync(query, TestToken).FirstAsync(TestToken);
        await folder.ReleaseContinuationAsync(TestValue.Required(again.ContinuationToken), TestToken);
    }

    [Fact]
    public async Task Range_AppliesWholeFileSizeAndDoesNotChargeUnreturnedBytes()
    {
        using var root = Create(new Policy());
        using var scope = root.CreateScope();
        var sp = scope.ServiceProvider;
        var docs = sp.GetRequiredService<IHybridFileStorage>().GetBasket("docs");
        using var data = new MemoryStream([1, 2, 3, 4]);
        var file = await docs.UploadAsync("reports/a.txt", data, TestToken);
        var request = new StorageAccessRequest().ForTenant(42, ReadOnly, "docs", "reports", maxFileBytes: 3);
        await using var access = await sp.GetRequiredService<IStorageAccessFactory>().CreateAsync(request, TestToken);
        using var output = new MemoryStream();
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => access.DownloadRangeAsync(file.Id, 0, 1, output, TestToken));
        Assert.Equal(0, output.Length);
        Assert.Equal(0, access.Usage.BytesRead);
        await docs.File("reports/a.txt").DownloadRangeAsync(long.MaxValue, 1, output, TestToken);
        Assert.Equal(0, output.Length);
    }

    [Fact]
    public async Task Snapshot_StopsAfterFailureAndReportsUnstartedItems()
    {
        using var root = Create(new Policy());
        using var scope = root.CreateScope();
        var storage = scope.ServiceProvider.GetRequiredService<IHybridFileStorage>();
        var source = storage.GetBasket("docs").Folder("draft");
        var target = storage.GetBasket("archive").Folder("saved");
        using var input = new MemoryStream([1, 2, 3]);
        await source.File("a").UploadAsync(input, TestToken);
        await source.File("b").UploadAsync(Stream.Null, TestToken);
        await source.File("c").UploadAsync(Stream.Null, TestToken);
        await target.File("b").UploadAsync(Stream.Null, TestToken);
        var options = new TransferOptions { MaxDegreeOfParallelism = 1, ContinueOnError = false, ConflictPolicy = ConflictPolicy.Fail };
        var result = await source.CopyToAsync(target, options, TestToken);
        Assert.Single(result.Failed);
        Assert.Equal(3, result.Total);
        Assert.Equal(2, result.Summary.Processed);
        Assert.Equal(1, result.Summary.Skipped);
        Assert.Equal(3, result.Summary.BytesTransferred);
        Assert.False(await target.File("c").ExistsAsync(TestToken));
    }
}
