using Microsoft.Extensions.DependencyInjection;
using Sa.Outbox.Delivery;

namespace Sa.Outbox.Tests;

public sealed class DeliveryRegistrationTests
{
    private sealed class Probe
    {
        public int Calls { get; set; }
        public int Disposals { get; set; }
    }

    private sealed class Consumer(Probe probe) : IConsumer<string>, IDisposable
    {
        public ValueTask ConsumeAsync(OutboxConsumerSettings settings, OutboxMessageFilter filter,
            ReadOnlyMemory<IOutboxContextOperations<string>> messages, CancellationToken cancellationToken)
        {
            probe.Calls++;
            return ValueTask.CompletedTask;
        }

        public void Dispose() => probe.Disposals++;
    }

    private sealed class AsyncConsumer(Probe probe) : IConsumer<string>, IAsyncDisposable
    {
        public ValueTask ConsumeAsync(OutboxConsumerSettings settings, OutboxMessageFilter filter,
            ReadOnlyMemory<IOutboxContextOperations<string>> messages, CancellationToken cancellationToken)
        {
            probe.Calls++;
            return ValueTask.CompletedTask;
        }

        public ValueTask DisposeAsync()
        {
            probe.Disposals++;
            return ValueTask.CompletedTask;
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Configure_UsesLiveProviderOnceAndCannotRedirectDelivery(bool singleton)
    {
        var services = new ServiceCollection();
        var probe = new Probe();
        services.AddSingleton(probe);
        int calls = 0;
        void Configure(IServiceProvider sp, OutboxConsumerSettingsBuilder settings)
        {
            Assert.Same(probe, sp.GetRequiredService<Probe>());
            calls++;
            settings.WithProviderKey("b").WithConsumerGroupId("other").AsSingleton(!singleton).WithMaxBatchSize(42);
        }

        services.AddSaOutbox(b => b.WithDeliveries(d =>
        {
            if (singleton) d.AddDelivery<Consumer, string>("demo", Configure);
            else d.AddDeliveryScoped<Consumer, string>("demo", Configure);
        }), "a");
        services.AddSaOutbox(b => b.WithDeliveries(d => d.AddDelivery<AsyncConsumer, string>("demo")), "b");
        Assert.Equal(0, calls);
        await using var sp = services.BuildServiceProvider(validateScopes: true);
        var manager = sp.GetRequiredService<IOutboxConsumerManager>();
        var key = new OutboxGroupKey("a", "demo");
        var settings = manager.GetSettings(key)!;
        Assert.Equal("a", settings.ProviderKey);
        Assert.Equal("demo", settings.ConsumerGroupId);
        Assert.Equal(singleton, settings.AsSingleton);
        Assert.Equal(42, settings.MaxBatchSize);
        Assert.Throws<InvalidOperationException>(() => manager.Apply(key, s => s with { ProviderKey = "b" }));
        Assert.Throws<InvalidOperationException>(() => manager.Apply(key, s => s with { ConsumerGroupId = "other" }));
        Assert.Throws<InvalidOperationException>(() => manager.Apply(key, s => s with { AsSingleton = !singleton }));
        Assert.Same(settings, manager.GetSettings(key));
        _ = sp.GetRequiredKeyedService<Sa.Schedule.IScheduler>("a");
        Assert.Equal(1, calls);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void DuplicateRegistration_WithConflictingLifetimes_FailsWhenManagerIsResolved(bool singletonFirst)
    {
        var services = new ServiceCollection();
        services.AddSaOutbox(b => b.WithDeliveries(d =>
        {
            if (singletonFirst) d.AddDelivery<Consumer, string>("demo");
            d.AddDeliveryScoped<Consumer, string>("demo");
            if (!singletonFirst) d.AddDelivery<Consumer, string>("demo");
        }));
        using var provider = services.BuildServiceProvider();
        var error = Assert.Throws<InvalidOperationException>(() => provider.GetRequiredService<IOutboxConsumerManager>());
        Assert.Contains("demo", error.Message);
    }

    [Fact]
    public void Unregister_DoesNotChangeTheConfiguredConsumerLifetime()
    {
        var services = new ServiceCollection();
        services.AddSaOutbox(b => b.WithDeliveries(d => d.AddDeliveryScoped<Consumer, string>("demo")));
        using var provider = services.BuildServiceProvider();
        var manager = provider.GetRequiredService<IOutboxConsumerManager>();
        var original = manager.GetSettings("demo")!;
        manager.Unregister("demo");
        Assert.Throws<InvalidOperationException>(() => manager.TryRegister("demo", original with { AsSingleton = true }));
        Assert.True(manager.TryRegister("demo", original));
    }

    [Fact]
    public void TryRegister_UsesTheRegistrationKeyForTheSnapshot()
    {
        var manager = new OutboxConsumerManager();
        var key = new OutboxGroupKey("a", "demo");
        var settings = new OutboxConsumerSettingsBuilder().WithConsumerGroupId("other").WithProviderKey("b").Build();
        Assert.True(manager.TryRegister(key, settings));
        Assert.Equal(settings with { ProviderKey = "a", ConsumerGroupId = "demo" }, manager.GetSettings(key));
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public async Task LegacyKey_ForwardsWithoutOwningDisposal(bool singleton, bool asyncOnly)
    {
        var services = new ServiceCollection();
        var probe = new Probe();
        services.AddSingleton(probe);
        services.AddSaOutbox(b => b.WithDeliveries(d =>
        {
            if (asyncOnly)
            {
                if (singleton) d.AddDelivery<AsyncConsumer, string>("demo");
                else d.AddDeliveryScoped<AsyncConsumer, string>("demo");
            }
            else
            {
                if (singleton) d.AddDelivery<Consumer, string>("demo");
                else d.AddDeliveryScoped<Consumer, string>("demo");
            }
        }));

        await using (var sp = services.BuildServiceProvider(validateScopes: true))
        {
            var settings = sp.GetRequiredService<IOutboxConsumerManager>().GetSettings("demo")!;
            await using (var scope = sp.CreateAsyncScope())
            {
                var alias = scope.ServiceProvider.GetRequiredKeyedService<IConsumer<string>>("demo");
                var key = new OutboxGroupKey(OutboxScope.DefaultKey, "demo");
                var direct = scope.ServiceProvider.GetRequiredKeyedService<IConsumer<string>>(key);
                var filter = new OutboxMessageFilter { TransactId = "tx", ConsumerGroupId = "demo", PayloadType = "s", Part = "root" };
                await alias.ConsumeAsync(settings, filter, default, TestContext.Current.CancellationToken);
                await direct.ConsumeAsync(settings, filter, default, TestContext.Current.CancellationToken);
                Assert.Equal(2, probe.Calls);
                Assert.Equal(0, probe.Disposals);
            }
            Assert.Equal(singleton ? 0 : 1, probe.Disposals);
        }
        Assert.Equal(1, probe.Disposals);
    }
}
