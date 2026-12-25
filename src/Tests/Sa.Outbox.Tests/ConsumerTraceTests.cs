using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Sa.Outbox.Delivery;
using Sa.Outbox.Telemetry;
using System.Diagnostics;

namespace Sa.Outbox.Tests;

public sealed class ConsumerTraceTests
{
    private static CancellationToken TestToken => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ManualBatch_ListenerFailurePreservesAmbientAndProcessesEveryMessage(bool sampling)
    {
        using var worker = new Activity("worker").Start();
        IOutboxContextOperations<string>[] messages = [Message(), Message()];
        var calls = new List<Activity?>();
        OutboxTelemetry? telemetry = null;
        await using var provider = Provider(async _ =>
        {
            foreach (var message in messages)
            {
                using var span = TestValue.Required(telemetry).StartConsume(message);
                Assert.Null(span);
                await Task.Yield();
                calls.Add(Activity.Current);
            }
        }, options => options.PropagateWithoutListener = false);
        telemetry = provider.GetRequiredService<OutboxTelemetry>();
        int failures = 0;
        using var listener = new ActivityListener
        {
            ShouldListenTo = source => source == telemetry.Source,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) =>
            {
                if (!sampling) return ActivitySamplingResult.AllData;
                failures++;
                throw new InvalidOperationException("Sampler failed");
            },
            ActivityStarted = _ =>
            {
                failures++;
                throw new InvalidOperationException("Start failed");
            },
            ActivityStopped = _ => throw new InvalidOperationException("Stop failed"),
        };
        ActivitySource.AddActivityListener(listener);

        await Invoke(provider, false, 2, messages);

        Assert.Equal(2, failures);
        Assert.Equal(2, calls.Count);
        Assert.All(calls, current => Assert.Same(worker, current));
        Assert.Same(worker, Activity.Current);
    }

    [Theory]
    [InlineData(true, true, true)]
    [InlineData(false, true, false)]
    [InlineData(false, false, false)]
    public async Task SingleMessage_PropagatesToHttpAcrossAwait(bool singleton, bool enabled, bool listen)
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        await using var app = builder.Build();
        app.MapGet("/", (HttpContext http) => http.Request.Headers["traceparent"].ToString());
        await app.StartAsync(TestToken);
        using var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
        var message = Message();
        var trace = OutboxTraceIds.ToActivityTraceId(message.TraceId);
        using var ambient = new Activity("worker").SetIdFormat(ActivityIdFormat.W3C).Start();
        await using var provider = Provider(async ct =>
        {
            await Task.Yield();
            var span = Assert.IsType<Activity>(Activity.Current);
            Assert.Equal(trace, span.TraceId);
            Assert.Equal("0123456789abcdef", span.ParentSpanId.ToHexString());
            if (listen) Assert.Equal(ActivityKind.Consumer, span.Kind);
            string header = await client.GetStringAsync("/", ct);
            Assert.True(ActivityContext.TryParse(header, null, out var remote));
            Assert.Equal(trace, remote.TraceId);
            Assert.NotEqual(default, remote.SpanId);
        }, options =>
        {
            options.Enabled = enabled;
            options.PropagateWithoutListener = !listen;
        });
        var telemetry = provider.GetRequiredService<OutboxTelemetry>();
        using var listener = new ActivityListener
        {
            ShouldListenTo = source => source == telemetry.Source,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded
        };
        if (listen) ActivitySource.AddActivityListener(listener);
        await Invoke(provider, singleton, 1, [message]);
        Assert.Same(ambient, Activity.Current);
        await app.StopAsync(TestToken);
    }

    [Theory]
    [InlineData(2, 1, true)]
    [InlineData(2, 2, true)]
    [InlineData(1, 1, false)]
    public async Task ManualScopesRemainUnderConsumerControl(int maxBatch, int count, bool auto)
    {
        using var ambient = new Activity("worker").Start();
        await using var provider = Provider(_ =>
        {
            Assert.Same(ambient, Activity.Current);
            return ValueTask.CompletedTask;
        }, options =>
        {
            options.AutoStartConsumerSpan = auto;
            options.PropagateWithoutListener = true;
        });
        await Invoke(provider, false, maxBatch, count == 1 ? [Message()] : [Message(), Message()]);
    }

    [Fact]
    public async Task FailedConsumerRestoresAmbientAndPreservesUnsampledFlag()
    {
        var message = Message(0);
        using var ambient = new Activity("worker").Start();
        await using var provider = Provider(_ =>
        {
            Assert.Equal(OutboxTraceIds.ToActivityTraceId(message.TraceId), TestValue.Required(Activity.Current).TraceId);
            Assert.False(Activity.Current.Recorded);
            throw new InvalidOperationException("consumer failed");
        }, options => options.PropagateWithoutListener = true);
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => Invoke(provider, true, 1, [message]));
        Assert.Equal("consumer failed", error.Message);
        Assert.Same(ambient, Activity.Current);
    }

    [Fact]
    public void NoListener_DefaultSkipsActivity_ManualPropagationIsOptIn()
    {
        using var telemetry = new OutboxTelemetry();
        var message = Message();
        Assert.Null(telemetry.StartConsume(message));
        telemetry.Options.PropagateWithoutListener = true;
        using var span = TestValue.Required(telemetry).StartConsume(message);
        Assert.NotNull(span);
        Assert.Equal(OutboxTraceIds.ToActivityTraceId(message.TraceId), span.TraceId);
        Assert.True(span.Recorded);
    }

    private static FakeOutboxContext<string> Message(byte flags = 1)
        => new("message") { ParentSpanId = 0x0123456789abcdef, TraceFlags = flags };

    private static ServiceProvider Provider(Func<CancellationToken, ValueTask> consume,
        Action<OutboxTelemetryOptions> configure)
    {
        var services = new ServiceCollection();
        services.AddSaOutbox();
        services.AddOutboxTelemetry(configure);
        services.AddKeyedSingleton<IBatchConsumer<string>>("group", new Consumer(consume));
        return services.BuildServiceProvider();
    }

    private static Task Invoke(IServiceProvider provider, bool singleton, int maxBatch,
        IOutboxContextOperations<string>[] messages)
    {
        var settings = new OutboxConsumerSettingsBuilder().WithConsumerGroupId("group")
            .AsSingleton(singleton).WithMaxBatchSize(maxBatch).Build();
        var filter = new OutboxMessageFilter
        {
            ConsumerGroupId = "group",
            TransactId = "test",
            Part = "part",
            TenantId = 1,
            PayloadType = "string",
            FromDate = DateTimeOffset.UnixEpoch,
            ToDate = DateTimeOffset.UnixEpoch,
            NowDate = DateTimeOffset.UnixEpoch
        };
        return provider.GetRequiredService<IDeliveryLifetimeInvoker>()
            .ConsumeInScope<string>(settings, filter, messages, TestToken);
    }

    private sealed class Consumer(Func<CancellationToken, ValueTask> consume) : IBatchConsumer<string>
    {
        public ValueTask ConsumeAsync(OutboxConsumerSettings settings, OutboxMessageFilter filter,
            ReadOnlyMemory<IOutboxContextOperations<string>> messages, CancellationToken cancellationToken)
            => consume(cancellationToken);
    }
}
