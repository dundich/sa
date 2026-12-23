using Microsoft.Extensions.DependencyInjection;
using Sa.Outbox.Delivery;
using Sa.Outbox.Telemetry;
using System.Diagnostics;

namespace Sa.Outbox.Tests;

public sealed class ConsumerHandlerTests
{
    private static CancellationToken TestToken => TestContext.Current.CancellationToken;

    private sealed class Dependency : IAsyncDisposable
    {
        public bool Disposed { get; private set; }

        public async ValueTask DisposeAsync()
        {
            await Task.Yield();
            Disposed = true;
        }
    }

    private static FakeOutboxContext<string> Message(string payload)
        => new(payload) { Payload = payload, ParentSpanId = 1 };

    private static OutboxMessageFilter Filter(string group) => new()
    {
        ConsumerGroupId = group,
        TransactId = "test",
        Part = "part",
        TenantId = 1,
        PayloadType = "string",
        FromDate = DateTimeOffset.UnixEpoch,
        ToDate = DateTimeOffset.UnixEpoch,
        NowDate = DateTimeOffset.UnixEpoch
    };

    private static ValueTask<int> Deliver(IServiceProvider sp, string group, CancellationToken ct,
        params IOutboxContextOperations<string>[] messages)
    {
        var settings = sp.GetRequiredService<IOutboxConsumerManager>().GetSettings(group)!;
        return sp.GetRequiredService<IDeliveryCourier>().Deliver<string>(settings, Filter(group), messages, ct);
    }

    [Fact]
    public async Task InferredServices_PerMessageScopeTraceAndRetry()
    {
        var calls = new List<(string Message, Dependency Dependency, ActivityTraceId Trace)>();
        var services = new ServiceCollection();
        services.AddSaOutbox(b => b.WithDeliveries(d => d.AddConsumer<string>("orders")
            .WithMaxBatchSize(8).WithMaxDeliveryAttempts(3).WithInterval(TimeSpan.FromSeconds(2))
            .Configure((_, settings) => settings.WithMaxBatchSize(4))
            .StartImmediately()
            .Run(async (string message, Dependency dependency, CancellationToken ct) =>
            {
                await Task.Yield();
                calls.Add((message, dependency, Activity.Current!.TraceId));
                if (message == "fail") throw new InvalidOperationException();
            })), "shop");
        services.AddScoped<Dependency>();
        services.AddOutboxTelemetry(o => o.PropagateWithoutListener = true);
        await using var sp = services.BuildServiceProvider(validateScopes: true);
        var settings = sp.GetRequiredService<IOutboxConsumerManager>().GetSettings("orders")!;
        Assert.Equal(4, settings.MaxBatchSize);
        Assert.Equal(3, settings.MaxDeliveryAttempts);
        Assert.Equal(TimeSpan.FromSeconds(2), settings.Interval);
        Assert.Equal(TimeSpan.Zero, settings.InitialDelay);
        Assert.Equal(TimeSpan.Zero, settings.BatchingWindow);
        var failed = Message("fail");
        var ok = Message("ok");
        Assert.Equal(2, await Deliver(sp, "orders", TestToken, failed, ok));
        Assert.Equal(DeliveryStatusCode.Warn, failed.DeliveryResult.Code);
        Assert.Equal(DeliveryStatusCode.Ok, ok.DeliveryResult.Code);
        Assert.Equal(new[] { "fail", "ok" }, calls.Select(c => c.Message));
        Assert.Equal(OutboxTraceIds.ToActivityTraceId(failed.TraceId), calls[0].Trace);
        Assert.Equal(OutboxTraceIds.ToActivityTraceId(ok.TraceId), calls[1].Trace);
        Assert.NotSame(calls[0].Dependency, calls[1].Dependency);
        Assert.All(calls, c => Assert.True(c.Dependency.Disposed));
    }

    [Fact]
    public async Task Batch_OneScopeAndExplicitOutcomes()
    {
        Dependency? seen = null;
        var services = new ServiceCollection();
        services.AddScoped<Dependency>();
        services.AddSaOutbox(b => b.WithDeliveries(d => d.AddBatchConsumer<string>("audit")
            .WithMaxBatchSize(10)
            .Run<Dependency, Dependency>(async (messages, first, second, ct) =>
            {
                await Task.Yield();
                Assert.Same(first, second);
                Assert.False(first.Disposed);
                seen = first;
                messages.Span[0].Postpone(TimeSpan.FromMinutes(1));
                messages.Span[1].Created();
            })));
        await using var sp = services.BuildServiceProvider(validateScopes: true);
        var a = Message("a");
        var b = Message("b");
        await Deliver(sp, "audit", TestToken, a, b);
        Assert.True(seen?.Disposed);
        Assert.Equal(DeliveryStatusCode.Postpone, a.DeliveryResult.Code);
        Assert.Equal(DeliveryStatusCode.Created, b.DeliveryResult.Code);
    }

    [Fact]
    public async Task TypedOverloads_ResolveServicesInOrderAndAllowChaining()
    {
        var services = new ServiceCollection();
        services.AddScoped<Dependency>();
        services.AddSingleton("value");
        var log = new List<string>();
        services.AddSaOutbox(b => b.WithDeliveries(d => d
            .AddConsumer<string>("zero").Run((msg, ct) => { log.Add(msg); return default; })
            .AddConsumer<string>("one").Run<string>((msg, a, ct) => { log.Add(a); return default; })
            .AddConsumer<string>("three").Run<string, Dependency, string>((msg, a, dep, c, ct) =>
            {
                log.Add(a + c);
                return default;
            })
            .AddConsumer<string>("four").Run<Dependency, string, Dependency, string>((msg, a, b, c, d, ct) =>
            {
                Assert.Same(a, c);
                log.Add(b + d);
                return default;
            })));
        await using var sp = services.BuildServiceProvider(validateScopes: true);
        foreach (var group in new[] { "zero", "one", "three", "four" })
            await Deliver(sp, group, TestToken, Message(group));
        Assert.Equal(["zero", "value", "valuevalue", "valuevalue"], log);
    }

    [Fact]
    public async Task Cancellation_PropagatesAndDisposesScope()
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(TestToken);
        Dependency? seen = null;
        var services = new ServiceCollection();
        services.AddScoped<Dependency>();
        services.AddSaOutbox(b => b.WithDeliveries(d => d.AddConsumer<string>("demo")
            .Run<Dependency>((msg, dependency, ct) =>
            {
                seen = dependency;
                stop.Cancel();
                ct.ThrowIfCancellationRequested();
                return default;
            })));
        await using var sp = services.BuildServiceProvider(validateScopes: true);
        var item = Message("cancel");
        var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            Deliver(sp, "demo", stop.Token, item).AsTask());
        Assert.Equal(stop.Token, error.CancellationToken);
        Assert.True(seen?.Disposed);
        Assert.Equal(DeliveryStatusCode.Pending, item.DeliveryResult.Code);
    }

    [Fact]
    public void MissingRunOrRepeatedRun_FailsDuringRegistration()
    {
        var services = new ServiceCollection();
        var error = Assert.Throws<InvalidOperationException>(() => services.AddSaOutbox(b =>
            b.WithDeliveries(d => d.AddBatchConsumer<string>("missing").WithMaxBatchSize(3))));
        Assert.Contains("missing", error.Message);
        services.AddSaOutbox(b => b.WithDeliveries(d =>
        {
            var handler = d.AddConsumer<string>("demo");
            Assert.Throws<ArgumentNullException>(() => handler.Run(null!));
            handler.Run(static (_, _) => default);
            Assert.Throws<InvalidOperationException>(() => handler.Run(static (_, _) => default));
            Assert.Throws<InvalidOperationException>(() => handler.StartImmediately());
        }));
    }

    [Fact]
    public void MissingDependency_FailsWhenBuildingSettings()
    {
        var services = new ServiceCollection();
        services.AddSaOutbox(b => b.WithDeliveries(d => d.AddConsumer<string>("demo")
            .Run<Dependency>(static (_, _, _) => default)));
        using var sp = services.BuildServiceProvider(validateScopes: true);
        var error = Assert.Throws<InvalidOperationException>(() => sp.GetRequiredService<IOutboxConsumerManager>());
        Assert.Contains(nameof(Dependency), error.Message);
    }
}
