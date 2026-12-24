using Microsoft.Extensions.DependencyInjection;
using Sa.HybridFileStorage;
using Sa.HybridFileStorage.Domain;

namespace Sa.HybridFileStorageTests;

public sealed class TransferTests
{
    private static CancellationToken TestToken => TestContext.Current.CancellationToken;

    private static ServiceProvider Create() => new ServiceCollection()
        .AddSaInMemoryFileStorage(new InMemoryFileStorageOptions { Basket = "docs" })
        .AddSaInMemoryFileStorage(new InMemoryFileStorageOptions { Basket = "archive" })
        .AddSaHybridFileStorage().BuildServiceProvider();

    private sealed class Reports<T> : IProgress<T>
    {
        public List<T> Values { get; } = [];
        public void Report(T value) => Values.Add(value);
    }

    [Fact]
    public async Task SingleFile_ReportsBytesAndOnlyFinishesAfterSuccess()
    {
        using var provider = Create();
        var storage = provider.GetRequiredService<IHybridFileStorage>();
        var docs = storage.GetBasket("docs").ForTenant(42);
        using var source = new MemoryStream(new byte[500000]);
        var file = await docs.UploadAsync("a/in.bin", source, TestToken);
        var progress = new Reports<int>();
        var copy = await docs.CopyAsync("a/in.bin", "b/out.bin", progress, TestToken);
        Assert.Equal(0, progress.Values.First());
        Assert.Contains(progress.Values, v => v is > 0 and < 100);
        Assert.Equal(100, progress.Values.Last());
        Assert.True(await storage.ExistsAsync(file.Id, TestToken));
        progress.Values.Clear();
        await Assert.ThrowsAsync<HybridFileStorageNoAvailableException>(() =>
            storage.MoveAsync(copy.Id, "missing", progress, TestToken));
        Assert.DoesNotContain(100, progress.Values);
        Assert.True(await storage.ExistsAsync(copy.Id, TestToken));
        var moved = await docs.MoveAsync("b/out.bin", "c/out.bin", progress, TestToken);
        Assert.True(moved.SourceDeleted);
        Assert.Equal(100, progress.Values.Last());
        Assert.False(await storage.ExistsAsync(copy.Id, TestToken));
        Assert.Equal(500000, (await storage.GetInfoAsync(moved.Destination.Id, TestToken)).Length);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(4)]
    public async Task Folder_RespectsScopeAndReportsInOrder(int parallelism)
    {
        using var provider = Create();
        var storage = provider.GetRequiredService<IHybridFileStorage>();
        var docs = storage.GetBasket("docs").ForTenant(42);
        var archive = storage.GetBasket("archive").ForTenant(7);
        var reports = new Reports<BatchOperationProgress>();
        var options = new BatchOptions { Progress = reports, MaxDegreeOfParallelism = parallelism };
        await docs.UploadAsync("drafts/a.txt", Stream.Null, TestToken);
        await docs.UploadAsync("drafts/sub/b.txt", Stream.Null, TestToken);
        await docs.UploadAsync("drafts2/x", Stream.Null, TestToken);
        await docs.ForTenant(8).UploadAsync("drafts/y", Stream.Null, TestToken);
        var copy = await docs.CopyFolderAsync("drafts/", "published", TestToken);
        Assert.Equal(2, copy.Succeeded.Count);
        var result = await docs.MoveFolderAsync("drafts", archive, "2026", options, TestToken);
        result.ThrowIfHasErrors();
        Assert.Equal([50d, 100d], reports.Values.Select(p => p.PercentComplete));
        Assert.Equal(["2026/a.txt", "2026/sub/b.txt"], result.Succeeded.Select(x => x.Id.FileName).Order());
        Assert.All(result.Succeeded, x => Assert.Equal(7, x.Id.TenantId));
        Assert.Empty(await docs.ListAsync("drafts", TestToken).ToListAsync(TestToken));
        Assert.Single(await docs.ListAsync("drafts2", TestToken).ToListAsync(TestToken));
        Assert.Single(await docs.ForTenant(8).ListAsync("drafts", TestToken).ToListAsync(TestToken));
    }

    [Fact]
    public async Task Batch_CountsFailuresAndRetainsUncopiedSource()
    {
        using var provider = Create();
        var storage = provider.GetRequiredService<IHybridFileStorage>();
        var docs = storage.GetBasket("docs");
        var first = await docs.UploadAsync("a", Stream.Null, TestToken);
        var other = await docs.UploadAsync("b", Stream.Null, TestToken);
        var copy = await storage.CopyAsync([first.Id], "archive", TestToken);
        Assert.Single(copy.Succeeded);
        var progress = new Reports<BatchOperationProgress>();
        var result = await storage.MoveAsync([first.Id, FileId.Parse("mem://docs/0/missing")],
            "archive", new BatchOptions { Progress = progress }, TestToken);
        Assert.Single(result.Failed);
        Assert.Single(result.Succeeded);
        Assert.Equal(1, progress.Values.Last().Failed);
        Assert.Equal(100d, progress.Values.Last().PercentComplete);
        var failed = await storage.MoveAsync([other.Id], "missing", TestToken);
        Assert.Single(failed.Failed);
        Assert.True(await storage.ExistsAsync(other.Id, TestToken));
    }

    [Fact]
    public async Task InvalidPlanOrCancellation_DoesNotMutateSource()
    {
        using var provider = Create();
        var storage = provider.GetRequiredService<IHybridFileStorage>();
        var docs = storage.GetBasket("docs");
        var file = await docs.UploadAsync("a/b", Stream.Null, TestToken);
        await Assert.ThrowsAsync<InvalidOperationException>(() => docs.MoveFolderAsync("a", "a/sub", TestToken));
        await Assert.ThrowsAsync<InvalidOperationException>(() => docs.MoveAsync("a/b", "a/b", TestToken));
        await Assert.ThrowsAsync<ArgumentException>(() => docs.CopyFolderAsync("a", "../x", TestToken));
        await Assert.ThrowsAsync<InvalidOperationException>(() => storage.MoveAsync([file.Id, file.Id], "archive", TestToken));
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();
        var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => docs.MoveFolderAsync("a", "b", cts.Token));
        Assert.Equal(cts.Token, error.CancellationToken);
        Assert.True(await storage.ExistsAsync(file.Id, TestToken));
    }

    [Fact]
    public async Task DeleteVeto_PreservesDestinationAndDoesNotReportMoveSuccess()
    {
        using var provider = new ServiceCollection()
            .AddSaInMemoryFileStorage(new InMemoryFileStorageOptions { Basket = "docs" })
            .AddSaHybridFileStorage(b => b.ConfigureInterceptors((_, c) =>
                c.AddDeleteInterceptor(new CountingDeleteInterceptor(() => { }))))
            .BuildServiceProvider();
        var storage = provider.GetRequiredService<IHybridFileStorage>();
        var docs = storage.GetBasket("docs");
        var file = await docs.UploadAsync("a/empty", Stream.Null, TestToken);
        var progress = new Reports<int>();
        await Assert.ThrowsAsync<HybridFileStorageNoAvailableException>(() =>
            docs.MoveAsync("a/empty", "b/empty", progress, TestToken));
        Assert.Equal([0], progress.Values);
        var batch = await docs.MoveFolderAsync("a", "c", TestToken);
        var error = Assert.Single(batch.Failed);
        var copy = Assert.IsType<StorageResult>(error.Exception.Data["Destination"]);
        Assert.True(await storage.ExistsAsync(file.Id, TestToken));
        Assert.True(await storage.ExistsAsync(copy.Id, TestToken));
        Assert.Empty(batch.Succeeded);
    }
}
