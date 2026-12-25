using Microsoft.Extensions.DependencyInjection;
using Sa.HybridFileStorage;
using Sa.HybridFileStorage.Domain;

namespace Sa.HybridFileStorageTests;

public sealed class StorageRegistrationTests
{
    private sealed class Settings
    {
        public string Basket { get; set; } = "default";
    }

    private sealed class Probe(Settings options, TimeProvider clock) : IFileStorage, IDisposable
    {
        public string Basket => options.Basket;
        public TimeProvider Clock => clock;
        public int Disposals { get; private set; }
        public string StorageType => "probe";
        public bool IsReadOnly => true;
        public void Dispose() => Disposals++;
        public bool CanProcess(string fileId) => false;
        public Task<StorageResult> UploadAsync(UploadFileInput metadata, Stream fileStream, CancellationToken cancellationToken)
            => throw new NotSupportedException();
        public Task<bool> DownloadAsync(string fileId, Func<Stream, CancellationToken, Task> loadStream, CancellationToken cancellationToken)
            => throw new NotSupportedException();
        public Task<bool> DeleteAsync(string fileId, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<FileMetadata?> GetMetadataAsync(string fileId, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();
    }

    [Fact]
    public void MixedRegistrations_PreserveOrderAndIndependentOptions()
    {
        using var provider = new ServiceCollection()
            .AddSingleton(TimeProvider.System)
            .AddSaFileStorage<Probe, Settings>(o => o.Basket = "first")
            .AddSaHybridFileStorage(h => h
                .ConfigureServices(s => s.AddSingleton(new Settings()))
                .AddStorage<Probe>()
                .AddStorage<Probe, Settings>(o => o.Basket = "second")
                .AddStorage(_ => new InMemoryFileStorage(new() { Basket = "factory" }))
                .AddSaInMemoryFileStorage())
            .AddSaFileStorage<Probe>()
            .BuildServiceProvider(validateScopes: true);

        var storages = provider.GetRequiredService<IHybridFileStorage>().Storages.ToArray();
        Assert.Equal(["first", "default", "second", "factory", "share", "default"], storages.Select(s => s.Basket));
        Assert.Equal(provider.GetServices<IFileStorage>(), storages);
        Assert.All(storages.OfType<Probe>(), p => Assert.Same(TimeProvider.System, p.Clock));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Restricted_UsesEarlyAndLateProviders(bool keyed)
    {
        var services = new ServiceCollection();
        void Register(string basket)
        {
            IFileStorage Create(IServiceProvider _) => new InMemoryFileStorage(new() { Basket = basket });
            if (keyed) services.AddSaFileStorage(basket, Create);
            else services.AddSaFileStorage(Create);
        }

        Register("early");
        services.AddSaHybridFileStorage(h => h.UseTenancy(TenantMode.SingleTenant, 42));
        Register("late");
        using var provider = services.BuildServiceProvider();
        Assert.Empty(provider.GetServices<IFileStorage>());
        var hybrid = provider.GetRequiredService<IHybridFileStorage>();
        foreach (var basket in new[] { "early", "late" })
        {
            Assert.Null(provider.GetKeyedService<IFileStorage>(basket));
            var result = await hybrid.GetBasket(basket).UploadAsync("file.txt", Stream.Null, TestContext.Current.CancellationToken);
            Assert.Equal(42, result.Id.TenantId);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task KeyedProvider_RegisteredOnceAndDisposedOnce(bool restricted)
    {
        Probe? created = null;
        var services = new ServiceCollection().AddSaHybridFileStorage(h =>
        {
            h.AddStorage("key", _ => created = new Probe(new Settings(), TimeProvider.System));
            if (restricted) h.UseTenancy(TenantMode.SingleTenant, 42);
        });
        Assert.True(services.IsSaFileStorageRegistered("key"));
        Assert.Throws<InvalidOperationException>(() => services.AddSaFileStorage("key", _ => new InMemoryFileStorage()));
        Assert.Null(created);
        await using (var provider = services.BuildServiceProvider())
        {
            var hybrid = provider.GetRequiredService<IHybridFileStorage>();
            Assert.NotNull(created);
            if (!restricted)
            {
                Assert.Same(created, Assert.Single(hybrid.Storages));
                Assert.Same(created, provider.GetRequiredKeyedService<IFileStorage>("key"));
            }
        }
        Assert.Equal(1, created.Disposals);
    }
}
