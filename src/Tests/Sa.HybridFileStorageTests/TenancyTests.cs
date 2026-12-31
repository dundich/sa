using Microsoft.Extensions.DependencyInjection;
using Sa.HybridFileStorage;
using Sa.HybridFileStorage.Domain;

namespace Sa.HybridFileStorageTests;

public sealed class TenancyTests
{
    private static CancellationToken TestToken => TestContext.Current.CancellationToken;

    private sealed class Context : ITenantContext
    {
        public int TenantId { get; set; } = 42;
    }

    private static ServiceCollection Services()
    {
        var services = new ServiceCollection();
        services.AddSaInMemoryFileStorage(new InMemoryFileStorageOptions { Basket = "docs" })
            .AddSaInMemoryFileStorage(new InMemoryFileStorageOptions { Basket = "archive" });
        return services;
    }

    private static ServiceProvider Create(TenantMode mode)
        => Services().AddScoped<ITenantContext>(_ => new Context())
            .AddSaHybridFileStorage(b => b.UseTenancy(mode, mode == TenantMode.SingleTenant ? 42 : null))
            .BuildServiceProvider(validateScopes: true);

    [Fact]
    public async Task MultiTenant_AllowsExplicitRoutingAndDefaultsToZero()
    {
        using var provider = Create(TenantMode.MultiTenant);
        var storage = provider.GetRequiredService<IHybridFileStorage>();
        Assert.Equal(0, storage.GetBasket("docs").TenantId);
        var docs = storage.ForTenant(42).GetBasket("docs");
        var target = storage.ForTenant(7).GetBasket("archive");
        var source = await docs.UploadAsync("a", Stream.Null, TestToken);
        var moved = await docs.File("a").MoveToAsync(target, TestToken);
        Assert.True(moved.SourceDeleted);
        Assert.Equal(7, moved.Destination.Id.TenantId);
        Assert.False(await storage.ExistsAsync(source.Id, TestToken));
        Assert.True(await storage.ExistsAsync(moved.Destination.Id, TestToken));
        Assert.Null(provider.GetService<IStorageAccess>());
    }

    [Theory]
    [InlineData(TenantMode.StrictMultiTenant)]
    [InlineData(TenantMode.SingleTenant)]
    public async Task Restricted_UsesTenantForOmittedInputsAndPreservesIdOperations(TenantMode mode)
    {
        using var provider = Create(mode);
        using var scope = provider.CreateScope();
        var sp = scope.ServiceProvider;
        var storage = sp.GetRequiredService<IHybridFileStorage>();
        Assert.Same(storage, sp.GetRequiredService<IFileReader>());
        Assert.Same(storage, sp.GetRequiredService<IFileWriter>());
        Assert.Same(storage, sp.GetRequiredService<IFileInfoProvider>());
        Assert.Same(storage, sp.GetRequiredService<IFileCopier>());
        Assert.False(storage is IStorageAccess);
        Assert.Null(sp.GetService<IStorageAccess>());
        var docs = storage.GetBasket("docs");
        Assert.Equal(42, docs.TenantId);
        Assert.Equal(42, storage.ForTenant(42).GetBasket("archive").TenantId);
        var input = new UploadFileInput { FileName = "a" };
        using var stream = new MemoryStream("abc"u8.ToArray());
        var result = await storage.UploadAsync("docs", input, stream, TestToken);
        Assert.Equal(42, result.Id.TenantId);
        Assert.Equal(0, input.TenantId);
        var id = FileId.Parse(result.Id.ToString());
        Assert.Equal("abc", await storage.ReadAllTextAsync(id, 3, TestToken));
        var factory = await storage.UploadFromFactoryAsync("docs", input with { FileName = "b" },
            _ => ValueTask.FromResult(Stream.Null), TestToken);
        Assert.Equal(42, factory.Id.TenantId);
        var copy = await storage.CopyAsync(factory.Id, "archive", TestToken);
        Assert.Equal(42, copy.Id.TenantId);
        var move = await storage.MoveAsync(id, "archive", TestToken);
        Assert.True(move.SourceDeleted);
        Assert.Equal(42, move.Destination.Id.TenantId);
        await storage.DeleteAsync(move.Destination.Id, TestToken);
        Assert.False(await docs.File("a").ExistsAsync(TestToken));
        Assert.Single(await docs.ListAsync("", TestToken).ToListAsync(TestToken));
    }

    [Theory]
    [InlineData(TenantMode.StrictMultiTenant)]
    [InlineData(TenantMode.SingleTenant)]
    public async Task Restricted_RejectsForeignKeysAndOverridesBeforeDispatch(TenantMode mode)
    {
        using var provider = Create(mode);
        using var scope = provider.CreateScope();
        var storage = scope.ServiceProvider.GetRequiredService<IHybridFileStorage>();
        var docs = storage.GetBasket("docs");
        var foreign = FileId.Parse("mem://docs/0/a");
        Assert.Throws<UnauthorizedAccessException>(() => storage.Storages);
        Assert.Throws<UnauthorizedAccessException>(() => storage.ForTenant(0));
        Assert.Throws<UnauthorizedAccessException>(() => docs.ForTenant(7));
        Assert.Throws<UnauthorizedAccessException>(() => storage.File(new FilePath("docs", 7, "file.txt")));
        Assert.Throws<UnauthorizedAccessException>(() => storage.File(FilePath.Parse("docs/7/file.txt")));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => storage.ExistsAsync(foreign, TestToken));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => storage.TryGetInfoAsync(foreign, TestToken));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => storage.TryDownloadToAsync(foreign, Stream.Null, TestToken));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => storage.TryDeleteAsync(foreign, TestToken));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => storage.MoveAsync(foreign, "archive", TestToken));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => storage.CopyAsync(foreign, "archive", TestToken));

        var input = new UploadFileInput { FileName = "a", TenantId = 0 };
        using var stream = new MemoryStream([1]);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => storage.UploadAsync("docs", input, stream, TestToken));
        Assert.Equal(0, stream.Position);
        bool opened = false;
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            storage.UploadFromFactoryAsync("docs", input, _ =>
            {
                opened = true;
                return ValueTask.FromResult(Stream.Null);
            }, TestToken));
        Assert.False(opened);
        var source = await docs.UploadAsync("a", stream, TestToken);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            storage.CopyToBasketAsync(source.Id, "archive", _ => input, TestToken));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            storage.CopyToBasketAsync(source.Id, "docs", _ => new UploadFileInput { FileName = "a" }, TestToken));
        var alias = FileId.Parse("mem://docs/42/../0/a");
        await Assert.ThrowsAsync<ArgumentException>(() => storage.DeleteAsync(alias, TestToken));
        await Assert.ThrowsAsync<ArgumentException>(() => storage.UploadAsync("docs",
            new UploadFileInput { FileName = "../0/a" }, stream, TestToken));
        Assert.True(await storage.ExistsAsync(source.Id, TestToken));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(4)]
    public async Task Strict_ScopesShareProvidersButRejectForeignItemsInBatch(int parallelism)
    {
        using var provider = Create(TenantMode.StrictMultiTenant);
        using var first = provider.CreateScope();
        using var second = provider.CreateScope();
        var context = (Context)second.ServiceProvider.GetRequiredService<ITenantContext>();
        context.TenantId = 7;
        var a = first.ServiceProvider.GetRequiredService<IHybridFileStorage>();
        var b = second.ServiceProvider.GetRequiredService<IHybridFileStorage>();
        Assert.NotSame(a, b);
        var own = await a.GetBasket("docs").UploadAsync("a", Stream.Null, TestToken);
        var folder = b.GetBasket("docs").Folder();
        var foreign = await folder.File("a").UploadAsync(Stream.Null, TestToken);
        Assert.Equal(7, foreign.Id.TenantId);
        var options = new BatchOptions { MaxDegreeOfParallelism = parallelism };
        var result = await a.MoveAsync([own.Id, foreign.Id], "archive", options, TestToken);
        Assert.Equal(42, Assert.Single(result.Succeeded).Id.TenantId);
        Assert.IsType<UnauthorizedAccessException>(Assert.Single(result.Failed).Exception);
        Assert.Equal(foreign.Id, Assert.Single(await folder.ListAsync(TestToken).ToListAsync(TestToken)));
        Assert.Empty(await a.GetBasket("docs").ListAsync("", TestToken).ToListAsync(TestToken));
        await Assert.ThrowsAsync<ArgumentException>(() =>
            folder.CopyToAsync(a.GetBasket("archive").Folder(), TestToken));
        context.TenantId = 42;
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => folder.ListAsync(TestToken).ToListAsync(TestToken).AsTask());
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => b.ExistsAsync(foreign.Id, TestToken));
    }

    [Fact]
    public void Registration_RejectsInvalidModesAndMissingOrInvalidContexts()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => Services().AddSaHybridFileStorage(b => b.UseTenancy((TenantMode)99)));
        Assert.Throws<ArgumentOutOfRangeException>(() => Services().AddSaHybridFileStorage(b => b.UseTenancy(TenantMode.SingleTenant, -1)));
        Assert.Throws<ArgumentException>(() => Services().AddSaHybridFileStorage(b => b.UseTenancy(TenantMode.StrictMultiTenant, 42)));
        Assert.Throws<InvalidOperationException>(() => Services().AddSaHybridFileStorage(b =>
            b.UseTenancy(TenantMode.StrictMultiTenant).UseTenancy(TenantMode.MultiTenant)));
        using var missing = Services().AddSaHybridFileStorage(b => b.UseTenancy(TenantMode.StrictMultiTenant)).BuildServiceProvider();
        Assert.Throws<InvalidOperationException>(() => missing.GetRequiredService<IHybridFileStorage>());
        using var invalid = Services().AddScoped<ITenantContext>(_ => new Context { TenantId = -1 })
            .AddSaHybridFileStorage(b => b.UseTenancy(TenantMode.StrictMultiTenant)).BuildServiceProvider(validateScopes: true);
        Assert.Throws<InvalidOperationException>(() => invalid.GetRequiredService<IHybridFileStorage>());
        using var scope = invalid.CreateScope();
        Assert.Throws<ArgumentOutOfRangeException>(() => scope.ServiceProvider.GetRequiredService<IHybridFileStorage>());
    }
}
