using Microsoft.Extensions.DependencyInjection;
using Sa.HybridFileStorage;
using Sa.HybridFileStorage.Domain;
using System.Collections.Concurrent;
using static Sa.HybridFileStorage.StoragePermissions;

namespace Sa.HybridFileStorageTests;

public sealed partial class AccessTests
{
    private static CancellationToken TestToken => TestContext.Current.CancellationToken;

    private sealed record Context(int TenantId) : ITenantContext;

    private sealed class Policy : IStorageAuthorization, IStorageAudit
    {
        public ConcurrentQueue<StorageAuditEvent> Events { get; } = new();
        public Func<int, StoragePermissions, bool> Allow { get; set; } = (_, _) => true;
        public ValueTask<bool> AuthorizeAsync(StorageAccessRule rule, StorageAccessLimits limits, CancellationToken cancellationToken)
            => ValueTask.FromResult(Allow(rule.TenantId, rule.Permissions));
        public void Record(StorageAuditEvent entry) => Events.Enqueue(entry);
    }

    private static ServiceProvider Create(Policy policy) => new ServiceCollection()
        .AddScoped<ITenantContext>(_ => new Context(42))
        .AddSingleton<IStorageAuthorization>(policy)
        .AddSingleton<IStorageAudit>(policy)
        .AddSaInMemoryFileStorage(new InMemoryFileStorageOptions { Basket = "docs" })
        .AddSaHybridFileStorage(b => b.UseTenancy(TenantMode.StrictMultiTenant).EnableAccess())
        .AddSaInMemoryFileStorage(new InMemoryFileStorageOptions { Basket = "archive" })
        .BuildServiceProvider(validateScopes: true);

    private static StorageAccessRequest MoveRequest()
        => new StorageAccessRequest().ForTenant(42, Read | List | Delete).ForTenant(100, Write);

    [Fact]
    public async Task Factory_IsOptInRequiresPolicyAndNeverRegistersAccessOrRawProviders()
    {
        using var disabled = new ServiceCollection().AddSaInMemoryFileStorage().AddSaHybridFileStorage().BuildServiceProvider();
        Assert.Null(disabled.GetService<IStorageAccessFactory>());
        using var unconfigured = new ServiceCollection().AddSaInMemoryFileStorage()
            .AddSaHybridFileStorage(b => b.EnableAccess()).BuildServiceProvider();
        Assert.Throws<InvalidOperationException>(() => unconfigured.GetRequiredService<IStorageAccessFactory>());
        var policy = new Policy { Allow = (id, permissions) => id == 42 && permissions == (Read | List | Delete) };
        using var provider = Create(policy);
        using var scope = provider.CreateScope();
        var sp = scope.ServiceProvider;
        Assert.Empty(sp.GetServices<IFileStorage>());
        Assert.Null(sp.GetService<IStorageAccess>());
        var factory = sp.GetRequiredService<IStorageAccessFactory>();
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => factory.CreateAsync(MoveRequest(), TestToken).AsTask());
        Assert.Contains(policy.Events, e => e.TenantId == 42 && e.Outcome == StorageAuditOutcome.Allowed);
        Assert.Contains(policy.Events, e => e.TenantId == 100 && e.Permissions == Write && e.Outcome == StorageAuditOutcome.Denied);
        Assert.DoesNotContain(policy.Events, e => e.Operation == "open");
        await Assert.ThrowsAsync<InvalidOperationException>(() => factory.CreateAsync(new StorageAccessRequest(), TestToken).AsTask());
        Assert.Throws<ArgumentException>(() => MoveRequest().ForTenant(42, Write));
        Assert.Throws<ArgumentOutOfRangeException>(() => new StorageAccessRequest().ForTenant(42, None));
        Assert.Throws<ArgumentOutOfRangeException>(() => new StorageAccessRequest().ForTenant(42, (StoragePermissions)32));
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();
        var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => factory.CreateAsync(MoveRequest(), cancelled.Token).AsTask());
        Assert.Equal(cancelled.Token, error.CancellationToken);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(4)]
    public async Task SeparateMinimumGrants_MoveFolderAndAuditBothSides(int parallelism)
    {
        var policy = new Policy();
        using var provider = Create(policy);
        using var scope = provider.CreateScope();
        var sp = scope.ServiceProvider;
        var app = sp.GetRequiredService<IHybridFileStorage>();
        var docs = app.GetBasket("docs");
        await docs.UploadAsync("reports/a", Stream.Null, TestToken);
        await docs.UploadAsync("reports/sub/b", Stream.Null, TestToken);
        var factory = sp.GetRequiredService<IStorageAccessFactory>();
        var request = MoveRequest();
        await using var access = await factory.CreateAsync(request, TestToken);
        request.ForTenant(9, Read);
        Assert.Throws<UnauthorizedAccessException>(() => access.ForTenant(9));
        Assert.Throws<UnauthorizedAccessException>(() => access.Storages);
        var source = access.ForTenant(42).GetBasket("docs").Folder("reports");
        var target = access.ForTenant(100).GetBasket("docs").Folder("reports");
        var result = await source.MoveToAsync(target, new BatchOptions { MaxDegreeOfParallelism = parallelism }, TestToken);
        result.ThrowIfHasErrors();
        Assert.Equal(2, result.Succeeded.Count);
        Assert.All(result.Succeeded, item => Assert.Equal(100, item.Id.TenantId));
        Assert.Empty(await source.ListAsync(TestToken).ToListAsync(TestToken));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => target.ListAsync(TestToken).ToListAsync(TestToken).AsTask());
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => target.File("a").ExistsAsync(TestToken));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => target.File("a").DeleteAsync(TestToken));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => source.File("x").UploadAsync(Stream.Null, TestToken));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => app.ExistsAsync(result.Succeeded[0].Id, TestToken));
        Assert.Contains(policy.Events, e => e.TenantId == 42 && e.Operation == "delete" && e.Outcome == StorageAuditOutcome.Succeeded);
        Assert.Contains(policy.Events, e => e.TenantId == 100 && e.Operation == "upload" && e.Outcome == StorageAuditOutcome.Succeeded);
        Assert.Contains(policy.Events, e => e.TenantId == 100 && e.Outcome == StorageAuditOutcome.Denied);
        Assert.Single(policy.Events.Select(e => e.SessionId).Distinct());
    }

    [Fact]
    public async Task FileIdAndBatches_EnforceSourceAndDestinationBeforeMutation()
    {
        var policy = new Policy();
        using var provider = Create(policy);
        using var scope = provider.CreateScope();
        var sp = scope.ServiceProvider;
        var app = sp.GetRequiredService<IHybridFileStorage>();
        var original = await app.GetBasket("docs").UploadAsync("a", Stream.Null, TestToken);
        var id = FileId.Parse(original.Id.ToString());
        var factory = sp.GetRequiredService<IStorageAccessFactory>();
        await using var access = await factory.CreateAsync(
            new StorageAccessRequest().ForTenant(42, Read | List).ForTenant(100, Write), TestToken);
        var source = access.ForTenant(42).GetBasket("docs");
        var target = access.ForTenant(100).GetBasket("docs");
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => source.Folder().MoveToAsync(target.Folder(), TestToken));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => access.MoveToTenantAsync(id, 100, "docs", TestToken));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => access.CopyToTenantAsync(id, 7, "docs", TestToken));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => access.CopyAsync(id, "archive", TestToken));
        var deniedMove = await access.MoveAsync([id], "archive", TestToken);
        Assert.IsType<UnauthorizedAccessException>(Assert.Single(deniedMove.Failed).Exception);
        var deniedCopy = await access.CopyToScopeBatchAsync([id], "archive",
            _ => new UploadFileInput { FileName = "a", TenantId = 7 }, cancellationToken: TestToken);
        Assert.IsType<UnauthorizedAccessException>(Assert.Single(deniedCopy.Failed).Exception);
        Assert.DoesNotContain(policy.Events, e => e.Operation == "upload" && e.Outcome == StorageAuditOutcome.Succeeded);
        Assert.True(await app.ExistsAsync(id, TestToken));
        var copy = await access.CopyToTenantAsync(id, 100, "docs", TestToken);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => access.TryDownloadToAsync(copy.Id, Stream.Null, TestToken));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => access.TryDeleteAsync(copy.Id, TestToken));
        var batch = await access.CopyToScopeBatchAsync([id, copy.Id], "archive",
            m => new UploadFileInput { FileName = m.FileName, TenantId = 100 }, cancellationToken: TestToken);
        Assert.Equal(100, Assert.Single(batch.Succeeded).Id.TenantId);
        Assert.IsType<UnauthorizedAccessException>(Assert.Single(batch.Failed).Exception);
        await using var mover = await factory.CreateAsync(MoveRequest(), TestToken);
        var moved = await mover.MoveToTenantAsync(id, 100, "archive", TestToken);
        Assert.True(moved.SourceDeleted);
        Assert.False(await app.ExistsAsync(id, TestToken));
    }

    [Fact]
    public async Task Disposal_RevokesAllPreviouslyIssuedHandlesAndBatchEntryPoints()
    {
        var policy = new Policy();
        using var provider = Create(policy);
        using var scope = provider.CreateScope();
        var sp = scope.ServiceProvider;
        var factory = sp.GetRequiredService<IStorageAccessFactory>();
        var access = await factory.CreateAsync(new StorageAccessRequest().ForTenant(42, Read | Write | Delete | List), TestToken);
        var tenant = access.ForTenant(42);
        var basket = tenant.GetBasket("docs");
        var folder = basket.Folder("reports");
        var file = folder.File("a");
        var id = (await file.UploadAsync(Stream.Null, TestToken)).Id;
        await access.DisposeAsync();
        await access.DisposeAsync();
        Assert.Throws<ObjectDisposedException>(() => tenant.GetBasket("docs"));
        Assert.Throws<ObjectDisposedException>(() => access.ForTenant(42));
        Assert.Throws<ObjectDisposedException>(() => basket.File("new"));
        await Assert.ThrowsAsync<ObjectDisposedException>(() => folder.ListAsync(TestToken).ToListAsync(TestToken).AsTask());
        await Assert.ThrowsAsync<ObjectDisposedException>(() => file.ResolveAsync(TestToken));
        await Assert.ThrowsAsync<ObjectDisposedException>(() => file.DeleteAsync(TestToken));
        await Assert.ThrowsAsync<ObjectDisposedException>(() => basket.UploadAsync("x", Stream.Null, TestToken));
        await Assert.ThrowsAsync<ObjectDisposedException>(() => access.GetInfoAsync(id, TestToken));
        await Assert.ThrowsAsync<ObjectDisposedException>(() => access.DownloadToAsync(id, Stream.Null, TestToken));
        await Assert.ThrowsAsync<ObjectDisposedException>(() => access.MoveAsync(id, "archive", TestToken));
        await Assert.ThrowsAsync<ObjectDisposedException>(() => access.CopyAsync([id], "archive", TestToken));
        await Assert.ThrowsAsync<ObjectDisposedException>(() => access.MoveAsync([id], "archive", TestToken));
        Assert.True(await sp.GetRequiredService<IHybridFileStorage>().ExistsAsync(id, TestToken));
        Assert.Single(policy.Events, e => e.Outcome == StorageAuditOutcome.Revoked);
    }

    [Theory]
    [InlineData(Read | Delete, Write)]
    [InlineData(List | Delete, Write)]
    [InlineData(Read | List | Delete, Read)]
    public async Task FolderMove_RequiresEverySourceAndTargetPermission(StoragePermissions from, StoragePermissions to)
    {
        var policy = new Policy();
        using var provider = Create(policy);
        using var scope = provider.CreateScope();
        var sp = scope.ServiceProvider;
        var app = sp.GetRequiredService<IHybridFileStorage>();
        var source = await app.GetBasket("docs").UploadAsync("reports/a", Stream.Null, TestToken);
        var factory = sp.GetRequiredService<IStorageAccessFactory>();
        await using var access = await factory.CreateAsync(new StorageAccessRequest().ForTenant(42, from).ForTenant(100, to), TestToken);
        var folder = access.ForTenant(42).GetBasket("docs").Folder("reports");
        var target = access.ForTenant(100).GetBasket("docs").Folder("reports");
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => folder.MoveToAsync(target, TestToken));
        Assert.True(await app.ExistsAsync(source.Id, TestToken));
        Assert.DoesNotContain(policy.Events, e => e.Operation == "upload" && e.Outcome == StorageAuditOutcome.Succeeded);
    }

    [Fact]
    public async Task Snapshot_PrecedesPolicyAndScopeDisposalRevokesAccess()
    {
        var request = new StorageAccessRequest().ForTenant(42, Read);
        var policy = new Policy
        {
            Allow = (_, _) =>
            {
                request.ForTenant(100, Write);
                return true;
            }
        };
        using var provider = Create(policy);
        var scope = provider.CreateScope();
        var factory = scope.ServiceProvider.GetRequiredService<IStorageAccessFactory>();
        await using var access = await factory.CreateAsync(request, TestToken);
        Assert.Throws<UnauthorizedAccessException>(() => access.ForTenant(100));
        var file = access.ForTenant(42).GetBasket("docs").File("a");
        Assert.False(await file.ExistsAsync(TestToken));
        scope.Dispose();
        await Assert.ThrowsAsync<ObjectDisposedException>(() => file.ExistsAsync(TestToken));
        await Assert.ThrowsAsync<ObjectDisposedException>(() => factory.CreateAsync(request, TestToken).AsTask());
    }

    [Fact]
    public async Task Audit_ReportsFailuresAndIndependentDeletePermission()
    {
        var policy = new Policy();
        using var provider = Create(policy);
        using var scope = provider.CreateScope();
        var sp = scope.ServiceProvider;
        var docs = sp.GetRequiredService<IHybridFileStorage>().GetBasket("docs");
        await docs.UploadAsync("a", Stream.Null, TestToken);
        var factory = sp.GetRequiredService<IStorageAccessFactory>();
        await using var access = await factory.CreateAsync(new StorageAccessRequest().ForTenant(42, Delete | Write), TestToken);
        var file = access.GetBasket("docs").File("a");
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => file.GetInfoAsync(TestToken));
        await file.DeleteAsync(TestToken);
        Assert.False(await docs.ExistsAsync("a", TestToken));
        await Assert.ThrowsAsync<HybridFileStorageNoAvailableException>(() =>
            access.GetBasket("missing").UploadAsync("a", Stream.Null, TestToken));
        Assert.Contains(policy.Events, e => e.Operation == "upload" && e.Outcome == StorageAuditOutcome.Failed);
    }
}
