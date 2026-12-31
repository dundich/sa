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
        var settings = TestValue.Required(sp.GetRequiredService<IOutboxConsumerManager>().GetSettings(group));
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
                calls.Add((message, dependency, TestValue.Required(Activity.Current).TraceId));
                if (message == "fail") throw new InvalidOperationException();
            })), "shop");
        services.AddScoped<Dependency>();
        services.AddOutboxTelemetry(o => o.PropagateWithoutListener = true);
        await using var sp = services.BuildServiceProvider(validateScopes: true);
        var settings = TestValue.Required(sp.GetRequiredService<IOutboxConsumerManager>().GetSettings("orders"));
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
            Assert.Throws<ArgumentNullException>(() => handler.Run(TestValue.Null<Func<string, CancellationToken, ValueTask>>()));
            handler.Run(static (_, _) => default);
            Assert.Throws<InvalidOperationException>(() => handler.Run(static (_, _) => default));
            Assert.Throws<InvalidOperationException>(() => handler.StartImmediately());
        }));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void SharedGroup_ValidatesEveryHandlerButConfiguresOnce(bool registerDependency)
    {
        var services = new ServiceCollection();
        int configured = 0;
        services.AddSaOutbox(b => b.WithDeliveries(d => d
            .AddConsumer<string>("shared").Configure((_, _) => configured++)
            .Run(static (_, _) => default)
            .AddConsumer<int>("shared").Configure((_, _) => configured++)
            .Run<Dependency>(static (_, _, _) => default)));
        if (registerDependency) services.AddScoped<Dependency>();
        using var sp = services.BuildServiceProvider(validateScopes: true);

        if (registerDependency)
        {
            _ = sp.GetRequiredService<IOutboxConsumerManager>();
            Assert.Equal(1, configured);
        }
        else
        {
            var error = Assert.Throws<InvalidOperationException>(() => sp.GetRequiredService<IOutboxConsumerManager>());
            Assert.Contains(nameof(Dependency), error.Message);
        }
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

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Context_PreservesExplicitOutcomesAndContinuesAfterErrors(bool pooled)
    {
        var factory = new OutboxContextFactory();
        IOutboxContextOperations<string> Create(string payload)
        {
            var part = new OutboxPartInfo(42, "orders", DateTimeOffset.UnixEpoch);
            if (!pooled)
                return new FakeOutboxContext<string>("id-" + payload, 2) { Payload = payload, PartInfo = part };

            var info = new OutboxTaskDeliveryInfo(1, 0, 2, 0, default, part);
            var delivery = new OutboxDeliveryMessage<string>(Guid.NewGuid(), "id-" + payload, payload, part, info)
            {
                TraceId = Guid.NewGuid()
            };
            return factory.Create(delivery);
        }

        string[] payloads = ["defer", "retry", "warn", "fail", "abort", "throw", "ok"];
        var items = payloads.Select(Create).ToArray();
        var seen = new List<(Guid Id, string PayloadId, Guid Trace, int Tenant, int Attempt)>();
        var failure = new InvalidOperationException("explicit");
        var delay = TimeSpan.FromMinutes(3);
        var services = new ServiceCollection();
        services.AddSaOutbox(b => b.WithDeliveries(d => d.AddConsumer<string>("orders")
            .WithMaxDeliveryAttempts(10).WithMaxBatchSize(16)
            .RunWithContext(async (payload, ctx, ct) =>
            {
                await Task.Yield();
                seen.Add((ctx.OutboxId, ctx.PayloadId, ctx.TraceId, ctx.TenantId, ctx.Attempt));
                if (pooled) Assert.Same(items[seen.Count - 1], ctx);
                switch (payload)
                {
                    case "defer": ctx.Postpone(delay); break;
                    case "retry": ctx.Retry(delay); break;
                    case "warn": ctx.Warn(failure, postpone: delay); break;
                    case "fail": ctx.Fail(failure); break;
                    case "abort": ctx.Aborted("skip"); break;
                    case "ok": return;
                }
                throw new InvalidOperationException("late failure");
            })));
        await using var sp = services.BuildServiceProvider(validateScopes: true);
        Assert.Equal(items.Length, await Deliver(sp, "orders", TestToken, items));
        Assert.Equal(items.Select(x => (x.OutboxId, x.PayloadId, x.TraceId, 42, 2)), seen);
        DeliveryStatusCode[] expected = [DeliveryStatusCode.Postpone, DeliveryStatusCode.Retry,
            DeliveryStatusCode.Warn, DeliveryStatusCode.Error, DeliveryStatusCode.Aborted,
            DeliveryStatusCode.Warn, DeliveryStatusCode.Ok];
        Assert.Equal(expected, items.Select(x => x.DeliveryResult.Code));
        Assert.All(items.Take(3), item => Assert.Equal(delay, item.PostponeDelay));
        Assert.Same(failure, items[2].Exception);
        Assert.Same(failure, items[3].Exception);
        Assert.Equal("late failure", items[5].Exception?.Message);
        foreach (var item in items)
            factory.ReturnToPool(item);
    }

    [Fact]
    public async Task Context_ResolvesTypedDependenciesInOrderAndDisposesEachScope()
    {
        var services = new ServiceCollection();
        services.AddScoped<Dependency>();
        services.AddSingleton("service");
        var calls = new List<(string Group, Dependency Service)>();
        services.AddSaOutbox(b => b.WithDeliveries(d => d
            .AddConsumer<string>("one")
            .RunWithContext(async (string msg, IDeliveryContext ctx, Dependency dep, CancellationToken ct) =>
            {
                await Task.Yield();
                calls.Add((msg, dep));
                ctx.Aborted();
            })
            .AddConsumer<string>("two")
            .RunWithContext<string, Dependency>((msg, ctx, value, dep, ct) =>
            {
                Assert.Equal("service", value);
                calls.Add((msg, dep));
                ctx.Aborted();
                return default;
            })
            .AddConsumer<string>("three")
            .RunWithContext<Dependency, string, Dependency>((msg, ctx, first, value, third, ct) =>
            {
                Assert.Same(first, third);
                calls.Add((msg, first));
                ctx.Aborted();
                return default;
            })
            .AddConsumer<string>("four")
            .RunWithContext<Dependency, string, Dependency, string>((msg, ctx, first, second, third, fourth, ct) =>
            {
                Assert.Same(first, third);
                Assert.Equal(second, fourth);
                calls.Add((msg, first));
                ctx.Aborted();
                return default;
            })), "shop");
        await using var sp = services.BuildServiceProvider(validateScopes: true);
        string[] groups = ["one", "two", "three", "four"];
        foreach (var group in groups)
        {
            var item = Message(group);
            await Deliver(sp, group, TestToken, item);
            Assert.Equal(DeliveryStatusCode.Aborted, item.DeliveryResult.Code);
        }
        Assert.Equal(groups, calls.Select(x => x.Group));
        Assert.All(calls, x => Assert.True(x.Service.Disposed));
        Assert.Equal(groups.Length, calls.Select(x => x.Service).Distinct().Count());
    }

    [Fact]
    public async Task Context_ExplicitOutcomeDoesNotSuppressCancellation()
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(TestToken);
        var services = new ServiceCollection();
        services.AddSaOutbox(b => b.WithDeliveries(d => d.AddConsumer<string>("orders")
            .RunWithContext((msg, ctx, ct) =>
            {
                ctx.Aborted();
                stop.Cancel();
                ct.ThrowIfCancellationRequested();
                return default;
            })));
        await using var sp = services.BuildServiceProvider();
        var next = Message("next");
        var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            Deliver(sp, "orders", stop.Token, Message("first"), next).AsTask());
        Assert.Equal(stop.Token, error.CancellationToken);
        Assert.Equal(DeliveryStatusCode.Pending, next.DeliveryResult.Code);
    }

    [Fact]
    public void Context_RejectsBatchOrRepeatedRegistration()
    {
        var services = new ServiceCollection();
        services.AddSaOutbox(b => b.WithDeliveries(d =>
        {
            var batch = d.AddBatchConsumer<string>("batch");
            Assert.Throws<InvalidOperationException>(() => batch.RunWithContext(static (_, _, _) => default));
            batch.Run(static (_, _) => default);
            var single = d.AddConsumer<string>("single");
            Assert.Throws<ArgumentNullException>(() => single.RunWithContext(TestValue.Null<Func<string, IDeliveryContext, CancellationToken, ValueTask>>()));
            single.RunWithContext(static (_, _, _) => default);
            Assert.Throws<InvalidOperationException>(() => single.Run(static (_, _) => default));
        }));
    }
}
