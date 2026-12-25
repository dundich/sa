using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Sa.Configuration;

namespace Sa.ConfigurationTests;

public sealed class PublicContractTests
{
    [Fact]
    public async Task ExternalLayer_InitializesOnceAndReloadsOncePerPass()
    {
        using var runtime = SaConfigurationRuntime.GetOrAdd(new ConfigurationBuilder());
        using var services = new ServiceCollection().BuildServiceProvider();
        var layer = new Layer();
        runtime.RegisterDynamicProvider(layer);
        runtime.RegisterDynamicProvider(layer);
        int calls = 0;
        var ct = TestContext.Current.CancellationToken;
        runtime.RegisterInitializer((sp, token) =>
        {
            Assert.Same(services, sp);
            Assert.Equal(ct, token);
            calls++;
            return ValueTask.CompletedTask;
        });
        await Assert.ThrowsAsync<InvalidOperationException>(() => runtime.EnsureInitializedAsync(ct).AsTask());
        runtime.AttachServices(services);
        await runtime.EnsureInitializedAsync(ct);
        await runtime.EnsureInitializedAsync(ct);
        Assert.Equal(1, calls);
        Assert.Equal(2, layer.Loads);
    }

    private sealed class Layer : ConfigurationProvider
    {
        public int Loads { get; private set; }

        public override void Load() => Loads++;
    }
}
