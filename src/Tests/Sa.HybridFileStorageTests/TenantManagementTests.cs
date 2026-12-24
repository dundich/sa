using Microsoft.Extensions.DependencyInjection;
using Sa.HybridFileStorage;

namespace Sa.HybridFileStorageTests;

public sealed class TenantManagementTests
{
    private sealed class Policy : ITenantStorageAuthorization, IStorageAudit
    {
        public ValueTask<bool> AuthorizeAsync(int tenantId, string basket, TenantStorageOperation operation, CancellationToken ct)
            => ValueTask.FromResult(true);

        public void Record(StorageAuditEvent entry) { }
    }

    [Fact]
    public async Task InMemorySuspensionIsScopedAndDoesNotSimulatePartitionRemoval()
    {
        var ct = TestContext.Current.CancellationToken;
        using var root = new ServiceCollection()
            .AddSingleton<IStorageAudit, Policy>()
            .AddSingleton<ITenantStorageAuthorization, Policy>()
            .AddSaInMemoryFileStorage(new InMemoryFileStorageOptions { Basket = "docs" })
            .AddSaHybridFileStorage(b => b.EnableTenantManagement()).BuildServiceProvider();
        using var scope = root.CreateScope();
        var storage = scope.ServiceProvider.GetRequiredService<IHybridFileStorage>();
        var manager = scope.ServiceProvider.GetRequiredService<ITenantStorageManager>();
        using var stream = new MemoryStream([1, 2, 3]);
        var file = storage.ForTenant(42).GetBasket("docs").File("a.txt");
        var uploaded = await file.UploadAsync(stream, ct);
        Assert.Equal(new TenantStorageStatistics(1, 3), await manager.GetStatisticsAsync(42, "docs", ct));
        await manager.SuspendAsync(42, "docs", ct);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => storage.ExistsAsync(uploaded.Id, ct));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => file.GetInfoAsync(ct));
        Assert.False(await storage.ForTenant(43).GetBasket("docs").File("a.txt").ExistsAsync(ct));
        await Assert.ThrowsAsync<NotSupportedException>(() => manager.DetachAsync(42, "docs", ct));
        await manager.ResumeAsync(42, "docs", ct);
        Assert.True(await file.ExistsAsync(ct));
        await Assert.ThrowsAsync<NotSupportedException>(() => file.UploadAsync(stream, new UploadOptions { NeverExpire = true }, ct));
    }
}
