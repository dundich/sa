using Microsoft.Extensions.DependencyInjection;
using Sa.HybridFileStorage.Domain;
using Sa.HybridFileStorage.Postgres;

namespace Sa.HybridFileStorage.PostgresTests;

public sealed class TenantLifecycleTests(TenantLifecycleTests.Fixture fixture) : IClassFixture<TenantLifecycleTests.Fixture>
{
    public sealed class Fixture : PostgresFileStorageFixture
    {
        public Fixture() : base("managed_files") { }
    }

    private sealed class Policy : ITenantStorageAuthorization, IStorageAudit, IStorageAuthorization
    {
        public List<StorageAuditEvent> Events { get; } = [];
        public ValueTask<bool> AuthorizeAsync(int tenantId, string basket, TenantStorageOperation operation, CancellationToken ct)
            => ValueTask.FromResult(tenantId == 42 && basket == "share");
        public ValueTask<bool> AuthorizeAsync(StorageAccessRule rule, StorageAccessLimits limits, CancellationToken cancellationToken)
            => ValueTask.FromResult(true);
        public void Record(StorageAuditEvent entry) => Events.Add(entry);
    }

    [Theory]
    [InlineData(FilePartitionMode.TenantOnly)]
    [InlineData(FilePartitionMode.TenantByWriteTime)]
    [InlineData(FilePartitionMode.TenantByExpiration)]
    public async Task SuspendRevokesAccessAndDropRequiresDetachedTenant(FilePartitionMode mode)
    {
        var ct = fixture.CancellationToken;
        var policy = new Policy();
        var pg = new PostgresFileStorage(fixture.DataSource, new PostgresFileStorageOptions
        {
            TableName = $"managed_{(int)mode}",
            PartitionMode = mode
        });
        await using var root = new ServiceCollection().AddSingleton<IFileStorage>(pg)
            .AddSingleton<ITenantStorageAuthorization>(policy).AddSingleton<IStorageAudit>(policy)
            .AddSingleton<IStorageAuthorization>(policy)
            .AddSaHybridFileStorage(b => b.EnableTenantManagement().EnableAccess()).BuildServiceProvider();
        Assert.Null(root.GetService<IFileStorage>());
        var manager = root.GetRequiredService<ITenantStorageManager>();
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => manager.EnsureAsync(43, "share", ct));
        await manager.EnsureAsync(42, "share", ct);
        var storage = root.GetRequiredService<IHybridFileStorage>();
        var file = storage.ForTenant(42).GetBasket("share").File("a.txt");
        using var data = new MemoryStream([1, 2]);
        var first = await file.UploadAsync(data, ct);
        Assert.Equal(new TenantStorageStatistics(1, 2), await manager.GetStatisticsAsync(42, "share", ct));
        await using var access = await root.GetRequiredService<IStorageAccessFactory>().CreateAsync(
            new StorageAccessRequest().ForTenant(42, StoragePermissions.ReadOnly), ct);
        var reference = access.ForTenant(42).GetBasket("share").File("a.txt");
        Assert.Equal(2, (await reference.GetInfoAsync(ct)).Length);
        await manager.SuspendAsync(42, "share", ct);
        await Assert.ThrowsAnyAsync<UnauthorizedAccessException>(() => storage.ExistsAsync(first.Id, ct));
        await Assert.ThrowsAsync<InvalidOperationException>(() => manager.DropAsync(42, "share", ct));
        await manager.ResumeAsync(42, "share", ct);
        await Assert.ThrowsAsync<ObjectDisposedException>(() => reference.GetInfoAsync(ct));
        Assert.True(await storage.ExistsAsync(first.Id, ct));
        await manager.SuspendAsync(42, "share", ct);
        await manager.DetachAsync(42, "share", ct);
        Assert.Equal(0, (await manager.GetStatisticsAsync(42, "share", ct)).FileCount);
        await Assert.ThrowsAsync<InvalidOperationException>(() => manager.EnsureAsync(42, "share", ct));
        await manager.DropAsync(42, "share", ct);
        await Assert.ThrowsAsync<InvalidOperationException>(() => manager.EnsureAsync(42, "share", ct));
        Assert.Contains(policy.Events, e => e.Outcome == StorageAuditOutcome.Denied);
        Assert.Contains(policy.Events, e => e.Operation == "tenant.Drop" && e.Outcome == StorageAuditOutcome.Succeeded);
    }

    private sealed class Clock : TimeProvider
    {
        internal DateTimeOffset Now { get; set; } = new(2026, 12, 31, 23, 59, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => Now;
    }

    [Fact]
    public async Task TimeWindowAndExpiryRespectMidnightAndPermanentFiles()
    {
        var ct = fixture.CancellationToken;
        var clock = new Clock();
        var options = new PostgresFileStorageOptions
        {
            TableName = "expiry_files",
            ExpireDays = 1,
            CleanupBatchSize = 1,
            PartitionByTenant = false
        };
        var pg = new PostgresFileStorage(fixture.DataSource, options, clock);
        using var root = new ServiceCollection().AddSingleton<IFileStorage>(pg).AddSaHybridFileStorage().BuildServiceProvider();
        var storage = root.GetRequiredService<IHybridFileStorage>();
        var basket = storage.ForTenant(7).GetBasket("share");
        var first = basket.File("docs/a.txt");
        using var data = new MemoryStream([1]);
        var old = await first.UploadAsync(data, ct);
        clock.Now = clock.Now.AddMinutes(2);
        data.Position = 0;
        var fresh = await first.UploadAsync(data, new UploadOptions { NeverExpire = true }, ct);
        Assert.Equal(old.Id, fresh.Id);
        foreach (var name in new[] { "docs/b.txt", "docs/c.txt" })
        {
            data.Position = 0;
            await basket.File(name).UploadAsync(data, ct);
        }
        var query = new FolderQuery { CreatedBefore = clock.Now, ModifiedFrom = clock.Now, PageSize = 1, IncludeTotalCount = true };
        var folder = basket.Folder("docs");
        var page = await folder.EnumeratePagesAsync(query, ct).FirstAsync(ct);
        Assert.Equal(1, page.TotalCount);
        Assert.Equal(old.Id, Assert.Single(await folder.SearchStreamAsync(query, ct).ToListAsync(ct)).FileId);
        Assert.Equal(2, (await folder.SearchStreamAsync(new FolderQuery { CreatedFrom = clock.Now }, ct).ToListAsync(ct)).Count);
        var other = options with { Basket = "wrong" };
        var wrong = new PostgresFileStorage(fixture.DataSource, other, clock);
        var wrongId = old.Id.ToString().Replace("/share/", "/wrong/", StringComparison.Ordinal);
        await Assert.ThrowsAsync<InvalidOperationException>(() => wrong.DeleteAsync(wrongId, ct));
        using var invalidWorker = new ExpiryWorker(fixture.DataSource, other, clock, null);
        await Assert.ThrowsAsync<InvalidOperationException>(() => invalidWorker.SweepAsync(ct));
        var after = query with { CreatedBefore = clock.Now.AddTicks(1) };
        Assert.Equal(3, (await folder.SearchStreamAsync(after, ct).ToListAsync(ct)).Count);
        using var worker = new ExpiryWorker(fixture.DataSource, options, clock, null);
        Assert.Equal(0, await worker.SweepAsync(ct));
        clock.Now = clock.Now.AddDays(1);
        Assert.Equal(1, await worker.SweepAsync(ct));
        Assert.Equal(1, await worker.SweepAsync(ct));
        Assert.Equal(0, await worker.SweepAsync(ct));
        Assert.True(await storage.ExistsAsync(old.Id, ct));
    }
}
