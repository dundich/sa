using Microsoft.Extensions.DependencyInjection;
using Sa.Outbox.Delivery;
using Sa.Outbox.Telemetry;
using System.Diagnostics;

namespace Sa.Outbox.Tests;

public sealed class SingleConsumerTests
{
    private static CancellationToken TestToken => TestContext.Current.CancellationToken;

    private sealed class Probe
    {
        public List<(string Payload, ActivityTraceId Trace)> Calls { get; } = [];
        public int Disposals { get; set; }
        public CancellationTokenSource? Stop { get; init; }
    }

    private sealed class Consumer(Probe probe) : IConsumer<string>, IAsyncDisposable
    {
        public async ValueTask ConsumeAsync(string message, CancellationToken cancellationToken)
        {
            await Task.Yield();
            probe.Calls.Add((message, Activity.Current?.TraceId ?? default));
            probe.Stop?.Cancel();
            cancellationToken.ThrowIfCancellationRequested();
            if (message == "timeout") throw new OperationCanceledException();
            if (message == "fail") throw new InvalidOperationException();
        }

        public ValueTask DisposeAsync()
        {
            probe.Disposals++;
            return ValueTask.CompletedTask;
        }
    }

    private static ServiceProvider Provider(Probe probe, bool singleton)
    {
        var services = new ServiceCollection();
        services.AddSingleton(probe);
        services.AddSaOutbox(b => b.WithDeliveries(d =>
        {
            if (singleton) d.AddConsumerSingleton<Consumer, string>("demo");
            else d.AddConsumer<Consumer, string>("demo");
        }), "orders");
        services.AddOutboxTelemetry(o => o.PropagateWithoutListener = true);
        return services.BuildServiceProvider(validateScopes: true);
    }

    private static OutboxConsumerSettings Settings(IServiceProvider sp)
    {
        var manager = sp.GetRequiredService<IOutboxConsumerManager>();
        var key = new OutboxGroupKey("orders", "demo");
        var defaults = manager.GetSettings(key)!;
        Assert.Equal(1, defaults.MaxBatchSize);
        Assert.Equal(TimeSpan.Zero, defaults.BatchingWindow);
        manager.Apply(key, s => s with { MaxBatchSize = 10, MaxDeliveryAttempts = 2 });
        return manager.GetSettings(key)!;
    }

    private static OutboxMessageFilter Filter => new()
    {
        ConsumerGroupId = "demo",
        TransactId = "test",
        Part = "part",
        TenantId = 1,
        PayloadType = "string",
        FromDate = DateTimeOffset.UnixEpoch,
        ToDate = DateTimeOffset.UnixEpoch,
        NowDate = DateTimeOffset.UnixEpoch
    };

    private static FakeOutboxContext<string> Message(string payload, int attempt = 0)
        => new(payload, attempt) { Payload = payload, ParentSpanId = 1 };

    [Fact]
    public async Task ReplacingSettings_PreservesSingleDelivery()
    {
        var probe = new Probe();
        await using var sp = Provider(probe, false);
        var manager = sp.GetRequiredService<IOutboxConsumerManager>();
        var key = new OutboxGroupKey("orders", "demo");
        var replacement = new OutboxConsumerSettingsBuilder()
            .WithConsumerGroupId("demo").WithProviderKey("orders").AsSingleton(false).Build();
        manager.Unregister(key);
        Assert.True(manager.TryRegister(key, replacement));
        manager.Apply(key, _ => replacement);
        var message = Message("new");
        await sp.GetRequiredService<IDeliveryCourier>().Deliver<string>(
            manager.GetSettings(key)!, Filter, new[] { message }, TestToken);
        Assert.Equal("new", Assert.Single(probe.Calls).Payload);
        Assert.Equal(DeliveryStatusCode.Ok, message.DeliveryResult.Code);
    }

    private sealed class Batch : IBatchConsumer<string>
    {
        public ValueTask ConsumeAsync(OutboxConsumerSettings settings, OutboxMessageFilter filter,
            ReadOnlyMemory<IOutboxContextOperations<string>> messages, CancellationToken cancellationToken)
            => ValueTask.CompletedTask;
    }

    [Fact]
    public void SameGroup_CannotMixContracts()
    {
        var services = new ServiceCollection();
        services.AddSaOutbox(b => b.WithDeliveries(d => d
            .AddConsumer<Consumer, string>("demo")
            .AddBatchConsumer<Batch, string>("demo")));
        using var sp = services.BuildServiceProvider();
        var error = Assert.Throws<InvalidOperationException>(() => sp.GetRequiredService<IOutboxConsumerManager>());
        Assert.Contains("Cannot mix", error.Message);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task FetchMany_IndependentTracesOutcomesAndScopes(bool singleton)
    {
        var probe = new Probe();
        using var ambient = new Activity("worker").Start();
        await using (var sp = Provider(probe, singleton))
        {
            FakeOutboxContext<string>[] items = [Message("one"), Message("timeout"), Message("fail", 2), Message("last")];
            var count = await sp.GetRequiredService<IDeliveryCourier>().Deliver<string>(
                Settings(sp), Filter, items, TestToken);
            Assert.Equal(4, count);
            Assert.Equal(items.Select(x => (x.Payload, OutboxTraceIds.ToActivityTraceId(x.TraceId))), probe.Calls);
            Assert.Same(ambient, Activity.Current);
            Assert.Equal(DeliveryStatusCode.Ok, items[0].DeliveryResult.Code);
            Assert.Equal(DeliveryStatusCode.Warn, items[1].DeliveryResult.Code);
            Assert.True(items[1].PostponeDelay > TimeSpan.Zero);
            Assert.Equal(DeliveryStatusCode.MaximumAttemptsError, items[2].DeliveryResult.Code);
            Assert.Equal(DeliveryStatusCode.Ok, items[3].DeliveryResult.Code);
            Assert.Equal(singleton ? 0 : 4, probe.Disposals);
        }
        Assert.Equal(singleton ? 1 : 4, probe.Disposals);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Shutdown_StopsWithoutMarkingRemainingMessages(bool singleton)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(TestToken);
        var probe = new Probe { Stop = stop };
        await using var sp = Provider(probe, singleton);
        FakeOutboxContext<string>[] items = [Message("one"), Message("two")];
        var ex = await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            sp.GetRequiredService<IDeliveryCourier>().Deliver<string>(Settings(sp), Filter, items, stop.Token).AsTask());
        Assert.Equal(stop.Token, ex.CancellationToken);
        Assert.Single(probe.Calls);
        Assert.All(items, item => Assert.Equal(DeliveryStatusCode.Pending, item.DeliveryResult.Code));
    }
}
